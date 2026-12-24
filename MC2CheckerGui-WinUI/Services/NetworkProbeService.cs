using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

public sealed class AsyncPauseGate
{
    private volatile TaskCompletionSource<bool>? _tcs;

    public void Pause()
    {
        var current = _tcs;
        if (current is null || current.Task.IsCompleted)
        {
            var next = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.CompareExchange(ref _tcs, next, current);
        }
    }

    public void Resume()
    {
        var current = Interlocked.Exchange(ref _tcs, null);
        current?.TrySetResult(true);
    }

    public Task WaitAsync(CancellationToken ct = default)
    {
        var current = _tcs;
        if (current is null || current.Task.IsCompleted)
            return Task.CompletedTask;
        return current.Task.WaitAsync(ct);
    }
}

public sealed record LatencyCalibrationUpdate(
    double? Ipv4LatencyMs,
    double? Ipv6LatencyMs,
    string? UpdatedDetail,
    string? Ipv4 = null,
    string? Ipv6 = null,
    string? Ipv4Host = null,
    string? Ipv6Host = null,
    string? UpdatedStatus = null,
    string? UpdatedRegionCode = null,
    double? UpdatedTotalMb = null);

public sealed partial class NetworkProbeService
{
    private readonly record struct DohCacheEntry(string Ipv4, string Ipv6, DateTime ExpiresAtUtc);

    private static readonly ConcurrentDictionary<string, DohCacheEntry> DohCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Alpha3ToAlpha2 = BuildAlpha3ToAlpha2Map();
    private static readonly HashSet<string> AuxiliaryHosts =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "api4.ipify.org", "api6.ipify.org", "api.ipify.org",
        "api.country.is", "ip-api.com", "ipwho.is",
        "1.1.1.1", "8.8.8.8", "2606:4700:4700::1111",
        "cp.cloudflare.com", "www.cloudflare.com", "cloudflare-dns.com", "dns.google"
    ];

    private static readonly HashSet<string> BlockedCountryCodes =
    [
with(StringComparer.OrdinalIgnoreCase),         "CN", "CHN", "RU", "RUS", "BY", "BLR", "KP", "PRK", "IR", "IRN", "SY", "SYR", "CU", "CUB"
    ];

    [GeneratedRegex(@"^loc=([A-Za-z]{2,3})\r?$", RegexOptions.Multiline)]
    private static partial Regex RxTraceLoc();

    [GeneratedRegex(@"""INNERTUBE_CONTEXT_GL""\s*:\s*""([A-Z]{2})""")]
    private static partial Regex RxYtInnerGl();

    [GeneratedRegex(@"""gl""\s*:\s*""([A-Z]{2})""")]
    private static partial Regex RxYtGl();

    [GeneratedRegex(@",2,1,200,""([A-Z]{2,3})""")]
    private static partial Regex RxGemCountry1();

    [GeneratedRegex(@"""countryCode""\s*:\s*""([A-Z]{2,3})""")]
    private static partial Regex RxGemCountry2();

    private static bool IsValidCountryCode(string? code) =>
        !string.IsNullOrEmpty(code)
        && code.Length == 2
        && code is not ("XX" or "T1")
        && code[0] is >= 'A' and <= 'Z'
        && code[1] is >= 'A' and <= 'Z';

    private static string ValidateAndNormalizeCountry(string? raw)
    {
        string code = NormalizeCountryCode(raw);
        return IsValidCountryCode(code) ? code : "-";
    }

    private static async Task<string> RaceFirstValidAsync(
        Func<CancellationToken, Task<string>>[] probes,
        Func<string, bool> isValid,
        CancellationToken ct,
        int staggerMs = 600)
    {
        if (probes.Length == 0) return "-";

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task<string>>(probes.Length);
        int nextIdx = 0;

        void LaunchNext()
        {
            if (nextIdx < probes.Length)
                pending.Add(probes[nextIdx++](raceCts.Token));
        }

        // Hedged Request: 正常ノードでは 1 本目のみで完結させて同時接続爆発を抑え、
        // 遅延・失敗時のみ段階的にフォールバックを並列起動する
        LaunchNext();

        while (pending.Count > 0)
        {
            Task<string>? finished = null;
            if (nextIdx < probes.Length && staggerMs > 0)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(raceCts.Token);
                var delayTask = Task.Delay(staggerMs, delayCts.Token);
                var allWait = new List<Task>(pending.Count + 1);
                allWait.AddRange(pending);
                allWait.Add(delayTask);

                var completed = await Task.WhenAny(allWait).ConfigureAwait(false);
                if (ReferenceEquals(completed, delayTask))
                {
                    ct.ThrowIfCancellationRequested();
                    LaunchNext();
                    continue;
                }

                await delayCts.CancelAsync().ConfigureAwait(false);
                finished = (Task<string>)completed;
            }
            else
            {
                finished = await Task.WhenAny(pending).ConfigureAwait(false);
            }

            pending.Remove(finished);
            try
            {
                string result = await finished.ConfigureAwait(false);
                if (isValid(result))
                {
                    await raceCts.CancelAsync().ConfigureAwait(false);
                    if (pending.Count > 0)
                        _ = Task.WhenAll(pending).ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return result;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 他のプローブにフォールバック
            }

            if (pending.Count == 0 && nextIdx < probes.Length)
                LaunchNext();
        }

        return "-";
    }

    public static async Task<string> LookupNodeExitCountryAsync(
        HttpClient proxyClient,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        // ユーザーが設定したタイムアウトを尊重（高遅延ノードでも 3.5 秒で打ち切られないようにする）
        int stageTimeoutMs = Math.Clamp(measureTimeoutMs, 2000, 10000);
        string mode = measureIpMode.ToUpperInvariant();

        async Task<string> FetchTraceAsync(string url, CancellationToken token)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(stageTimeoutMs);
            try
            {
                using var resp = await proxyClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return "-";
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var m = RxTraceLoc().Match(body);
                return m.Success ? ValidateAndNormalizeCountry(m.Groups[1].Value) : "-";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return "-";
            }
        }

        async Task<string> FetchJsonCountryAsync(string url, string propertyName, CancellationToken token)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(stageTimeoutMs);
            try
            {
                using var resp = await proxyClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return "-";
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
                    return ValidateAndNormalizeCountry(prop.GetString());
                return "-";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return "-";
            }
        }

        async Task<string> FetchGoogleFallbackCountryAsync(CancellationToken token)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(stageTimeoutMs);
            try
            {
                using var resp = await proxyClient.GetAsync("https://music.youtube.com/", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return "-";
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                byte[] buf = new byte[65536];
                int totalRead = 0;
                while (totalRead < buf.Length)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(totalRead, buf.Length - totalRead), cts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    totalRead += n;
                    if (totalRead >= 16384)
                    {
                        string partial = System.Text.Encoding.UTF8.GetString(buf, 0, totalRead);
                        var mp = RxYtInnerGl().Match(partial);
                        if (mp.Success)
                        {
                            string c = ValidateAndNormalizeCountry(mp.Groups[1].Value);
                            if (c != "-") return c;
                        }
                    }
                }
                string head = System.Text.Encoding.UTF8.GetString(buf, 0, totalRead);
                var m1 = RxYtInnerGl().Match(head);
                if (m1.Success)
                {
                    string c = ValidateAndNormalizeCountry(m1.Groups[1].Value);
                    if (c != "-") return c;
                }
                var m2 = RxYtGl().Match(head);
                return m2.Success ? ValidateAndNormalizeCountry(m2.Groups[1].Value) : "-";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return "-";
            }
        }

        // Stage 1: 最速の Cloudflare Trace を段階的フォールバック実行（IP リテラル規制・port 80 規制を回避するため HTTPS & ドメインも併用）
        Func<CancellationToken, Task<string>>[] stage1 = mode switch
        {
            "IPV6" =>
            [
                t => FetchTraceAsync("http://[2606:4700:4700::1111]/cdn-cgi/trace", t),
                t => FetchTraceAsync("https://[2606:4700:4700::1111]/cdn-cgi/trace", t),
                t => FetchTraceAsync("https://cp.cloudflare.com/cdn-cgi/trace", t)
            ],
            "DUAL" =>
            [
                t => FetchTraceAsync("http://1.1.1.1/cdn-cgi/trace", t),
                t => FetchTraceAsync("http://[2606:4700:4700::1111]/cdn-cgi/trace", t),
                t => FetchTraceAsync("https://cp.cloudflare.com/cdn-cgi/trace", t)
            ],
            _ =>
            [
                t => FetchTraceAsync("http://1.1.1.1/cdn-cgi/trace", t),
                t => FetchTraceAsync("https://1.1.1.1/cdn-cgi/trace", t),
                t => FetchTraceAsync("https://cp.cloudflare.com/cdn-cgi/trace", t)
            ]
        };

        string code = await RaceFirstValidAsync(stage1, IsValidCountryCode, ct, staggerMs: 350).ConfigureAwait(false);
        if (code != "-") return code;

        // Stage 2: Cloudflare 不可または loc=XX の場合に他プロバイダ GeoIP API（+ IPv6 時は IPv4 出口）を段階的フォールバック実行
        var stage2 = new List<Func<CancellationToken, Task<string>>>
        {
            t => FetchJsonCountryAsync("https://api.country.is/", "country", t),
            t => FetchJsonCountryAsync("https://ipwho.is/?fields=success,country_code", "country_code", t),
            t => FetchJsonCountryAsync("http://ip-api.com/json/?fields=status,countryCode", "countryCode", t),
            t => FetchTraceAsync("https://www.cloudflare.com/cdn-cgi/trace", t)
        };
        if (mode == "IPV6")
            stage2.Add(t => FetchTraceAsync("http://1.1.1.1/cdn-cgi/trace", t));

        code = await RaceFirstValidAsync([.. stage2], IsValidCountryCode, ct, staggerMs: 350).ConfigureAwait(false);
        if (code != "-") return code;

        // Stage 3: Cloudflare / サードパーティ GeoIP が全滅した場合の最終フォールバック（Gstatic OK なら Google 経路は到達可能）
        return await FetchGoogleFallbackCountryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(string Ipv4, string Ipv6)> ResolveHostIpsViaProxyAsync(
        HttpClient proxyClient,
        string? rawHost,
        string nodeName,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct,
        bool bypassCache = false)
    {
        string host = ExtractPureHost(rawHost);
        if (string.IsNullOrEmpty(host) || host == "-")
            return ("-", "-");

        if (IPAddress.TryParse(host, out var literalIp))
        {
            return literalIp.AddressFamily == AddressFamily.InterNetwork
                ? (literalIp.ToString(), "-")
                : ("-", literalIp.ToString());
        }

        string mode = measureIpMode.ToUpperInvariant();
        bool needV4 = mode != "IPV6";
        bool needV6 = mode != "IPV4";

        string cacheKey = $"{nodeName}|{mode}|{host}";
        if (!bypassCache && DohCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            return (cached.Ipv4, cached.Ipv6);

        int primaryTimeoutMs = Math.Clamp(measureTimeoutMs, 1200, 3000);
        int fallbackTimeoutMs = Math.Clamp(measureTimeoutMs / 2, 1000, 2000);

        async Task<string> QueryDohAsync(string recordType, AddressFamily expectedFamily)
        {
            string encodedHost = Uri.EscapeDataString(host);
            string[] primaryEndpoints = mode == "IPV6"
                ?
                [
                    $"https://[2606:4700:4700::1111]/dns-query?name={encodedHost}&type={recordType}",
                    $"https://dns.google/dns-query?name={encodedHost}&type={recordType}"
                ]
                :
                [
                    $"https://1.1.1.1/dns-query?name={encodedHost}&type={recordType}",
                    $"https://8.8.8.8/dns-query?name={encodedHost}&type={recordType}"
                ];

            string[] fallbackEndpoints = mode == "IPV6"
                ?
                [
                    $"https://cloudflare-dns.com/dns-query?name={encodedHost}&type={recordType}",
                    $"https://1.1.1.1/dns-query?name={encodedHost}&type={recordType}",
                    $"https://8.8.8.8/dns-query?name={encodedHost}&type={recordType}"
                ]
                :
                [
                    $"https://cloudflare-dns.com/dns-query?name={encodedHost}&type={recordType}",
                    $"https://dns.google/dns-query?name={encodedHost}&type={recordType}"
                ];

            int expectedTypeNum = expectedFamily == AddressFamily.InterNetwork ? 1 : 28;

            async Task<string> QuerySingleEndpointAsync(string ep, int epTimeoutMs, CancellationToken token)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(epTimeoutMs);
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, ep);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
                    using var resp = await proxyClient.SendAsync(req, cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return "-";

                    await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("Answer", out var ansProp) && ansProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ans in ansProp.EnumerateArray())
                        {
                            int t = ans.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.Number
                                ? tProp.GetInt32()
                                : 0;
                            if (t != expectedTypeNum) continue;

                            string? data = ans.TryGetProperty("data", out var dProp) ? dProp.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(data)
                                && IPAddress.TryParse(data.Trim(), out var ip)
                                && ip.AddressFamily == expectedFamily)
                            {
                                return ip.ToString();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 次のエンドポイントへフォールバック
                }
                return "-";
            }

            string primaryRes = await RaceFirstValidAsync(
                [.. primaryEndpoints.Select<string, Func<CancellationToken, Task<string>>>(ep => t => QuerySingleEndpointAsync(ep, primaryTimeoutMs, t))],
                static r => !string.IsNullOrEmpty(r) && r != "-",
                ct,
                staggerMs: 250).ConfigureAwait(false);
            if (primaryRes != "-") return primaryRes;

            return await RaceFirstValidAsync(
                [.. fallbackEndpoints.Select<string, Func<CancellationToken, Task<string>>>(ep => t => QuerySingleEndpointAsync(ep, fallbackTimeoutMs, t))],
                static r => !string.IsNullOrEmpty(r) && r != "-",
                ct,
                staggerMs: 250).ConfigureAwait(false);
        }

        Task<string> v4Task = needV4 ? QueryDohAsync("A", AddressFamily.InterNetwork) : Task.FromResult("-");
        Task<string> v6Task = needV6 ? QueryDohAsync("AAAA", AddressFamily.InterNetworkV6) : Task.FromResult("-");
        await Task.WhenAll(v4Task, v6Task).ConfigureAwait(false);

        string resV4 = v4Task.Result;
        string resV6 = v6Task.Result;

        if (resV4 != "-" || resV6 != "-")
        {
            if (DohCache.Count > 2048) DohCache.Clear();
            DohCache[cacheKey] = new DohCacheEntry(resV4, resV6, DateTime.UtcNow.AddMinutes(5));
        }

        return (resV4, resV6);
    }

    public static async Task<(string IpVersion, string IpAddress, string Host)> DetectTestedIpInfoAsync(
        HttpClient apiClient,
        string nodeName,
        CancellationToken ct,
        bool isDead = false,
        HttpClient? proxyClient = null,
        string? expectedHost = null,
        string measureIpMode = "IPV4",
        int measureTimeoutMs = 5000)
    {
        if (isDead) return ("-", "-", "-");

        string cleanExpectedHost = ExtractPureHost(expectedHost);
        string foundHost = "";
        string foundDestIp = "";

        try
        {
            using var resp = await apiClient.GetAsync("/connections", ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("connections", out var connsProp) && connsProp.ValueKind == JsonValueKind.Array)
                {
                    int len = connsProp.GetArrayLength();
                    for (int i = len - 1; i >= 0; i--)
                    {
                        var conn = connsProp[i];
                        if (!conn.TryGetProperty("chains", out var chainsProp) || chainsProp.ValueKind != JsonValueKind.Array)
                            continue;

                        bool hasNode = false;
                        foreach (var ch in chainsProp.EnumerateArray())
                        {
                            if (string.Equals(ch.GetString(), nodeName, StringComparison.Ordinal))
                            {
                                hasNode = true;
                                break;
                            }
                        }
                        if (!hasNode) continue;

                        if (!conn.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                            continue;

                        string rawHost = meta.TryGetProperty("host", out var hProp) ? hProp.GetString() ?? "" : "";
                        string destIp = meta.TryGetProperty("destinationIP", out var dProp) ? dProp.GetString() ?? "" : "";

                        if (IPAddress.TryParse(rawHost, out _))
                            rawHost = "";

                        if ((!string.IsNullOrEmpty(rawHost) && AuxiliaryHosts.Contains(rawHost))
                            || (!string.IsNullOrEmpty(destIp) && AuxiliaryHosts.Contains(destIp)))
                            continue;

                        if (!string.IsNullOrEmpty(cleanExpectedHost))
                        {
                            bool hostMatches = !string.IsNullOrEmpty(rawHost)
                                && (string.Equals(rawHost, cleanExpectedHost, StringComparison.OrdinalIgnoreCase)
                                    || rawHost.EndsWith("." + cleanExpectedHost, StringComparison.OrdinalIgnoreCase));

                            if (!hostMatches)
                            {
                                if (string.IsNullOrEmpty(foundHost) && (!string.IsNullOrEmpty(rawHost) || !string.IsNullOrEmpty(destIp)))
                                {
                                    foundHost = rawHost;
                                    foundDestIp = destIp;
                                }
                                continue;
                            }

                            foundHost = rawHost;
                            foundDestIp = destIp;
                            break;
                        }
                        else if (!string.IsNullOrEmpty(rawHost) || !string.IsNullOrEmpty(destIp))
                        {
                            foundHost = rawHost;
                            foundDestIp = destIp;
                            break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        string finalHost = !string.IsNullOrEmpty(foundHost) ? foundHost : (!string.IsNullOrEmpty(cleanExpectedHost) ? cleanExpectedHost : "-");

        if (!string.IsNullOrEmpty(foundDestIp) && IPAddress.TryParse(foundDestIp, out var parsedIp))
        {
            string ver = parsedIp.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            return (ver, parsedIp.ToString(), finalHost);
        }

        if (proxyClient is not null && finalHost != "-")
        {
            var (v4, v6) = await ResolveHostIpsViaProxyAsync(proxyClient, finalHost, nodeName, measureIpMode, measureTimeoutMs, ct).ConfigureAwait(false);
            bool preferV6 = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase);
            if (preferV6)
            {
                if (v6 != "-") return ("IPv6", v6, finalHost);
                if (v4 != "-") return ("IPv4", v4, finalHost);
            }
            else
            {
                if (v4 != "-") return ("IPv4", v4, finalHost);
                if (v6 != "-") return ("IPv6", v6, finalHost);
            }
        }

        string fallbackVer = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase) ? "IPv6" : "IPv4";
        return (fallbackVer, "-", finalHost);
    }

    private static string ResolvePingTargetUrl(string? rawUrl) =>
        Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https"
            ? parsed.ToString()
            : "http://www.gstatic.com/generate_204";

    private static string FormatPingDetail(string mode, bool ok4, double ms4, bool ok6, double ms6)
    {
        var loc = LocalizationService.Instance;
        return mode switch
        {
            "IPV4" => $"IPv4: {ms4:F0}ms",
            "IPV6" => $"IPv6: {ms6:F0}ms",
            _ when ok4 && ok6 => loc.Format("Detail_DualOkFmt", ms4, ms6),
            _ when ok4 => loc.Format("Detail_DualV4OnlyFmt", ms4),
            _ => loc.Format("Detail_DualV6OnlyFmt", ms6)
        };
    }

    private static async Task<(bool Ok, double Ms)> ProbePingTargetAsync(
        HttpClient proxyClient,
        Uri uri,
        string hostHeader,
        string? ipStr,
        bool isV6,
        int timeoutMs,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            string reqUrl = uri.ToString();
            if (!string.IsNullOrEmpty(ipStr) && ipStr != "-"
                && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(uri) { Host = isV6 ? $"[{ipStr}]" : ipStr };
                reqUrl = builder.Uri.ToString();
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
            req.Headers.Host = hostHeader;

            var sw = Stopwatch.StartNew();
            using var resp = await proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            double ms = sw.Elapsed.TotalMilliseconds;
            int code = (int)resp.StatusCode;
            return (code is >= 200 and <= 399, Math.Round(ms, 0));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, 0);
        }
    }

    private static async Task<(bool Ok, double Ms)> ProbeHeadersLatencyAsync(
        HttpClient proxyClient,
        string url,
        int timeoutMs,
        CancellationToken ct,
        bool useHead = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            using var req = new HttpRequestMessage(useHead ? HttpMethod.Head : HttpMethod.Get, url);
            var sw = Stopwatch.StartNew();
            using var resp = await proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            double ms = sw.Elapsed.TotalMilliseconds;
            int code = (int)resp.StatusCode;
            return (code is >= 200 and < 500, Math.Round(ms, 0));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, 0);
        }
    }

    private static bool IsValidProbeHost(string? host)
        => !string.IsNullOrWhiteSpace(host)
           && host != "-"
           && !host.Contains(' ')
           && Uri.CheckHostName(host.Trim('[', ']')) != UriHostNameType.Unknown;

    private static (string Url, bool UseHead) ResolveCalibrationProbeTarget(
        string modeTag,
        string? rawUrl,
        string? existingHost,
        int subOrder)
    {
        string trimmed = rawUrl?.Trim() ?? "";
        string? cleanHost = IsValidProbeHost(existingHost) ? existingHost!.Trim() : null;

        switch (modeTag)
        {
            case "YT_REGION":
                return (string.IsNullOrEmpty(trimmed) ? "https://music.youtube.com/" : trimmed, false);

            case "GEMINI":
                return (string.IsNullOrEmpty(trimmed) ? "https://gemini.google.com/" : trimmed, false);

            case "ANTIGRAVITY":
                return (string.IsNullOrEmpty(trimmed) ? "https://antigravity.google/" : trimmed, false);

            case "YT_SPEED":
                // SABR/WebView の起動遅延を除外し、実測した YouTube CDN（または youtube.com）の純粋な応答時間を 0B の /generate_204 で計測
                return (cleanHost is not null ? $"https://{cleanHost}/generate_204" : "https://www.youtube.com/generate_204", false);

            case "GOOGLE_SPEED":
                if (string.IsNullOrEmpty(trimmed) || trimmed.TrimEnd('/').Equals("https://www.google.com", StringComparison.OrdinalIgnoreCase))
                    return ("https://dl.google.com/chrome/install/ChromeStandaloneSetup64.exe", true);
                return (trimmed, true);

            case "GITHUB":
                // リダイレクトによる二重 RTT を避けるため、実測済み最終ホスト（release-assets 等）があればそこへ直接 HEAD
                if (cleanHost is not null)
                    return ($"https://{cleanHost}/", true);
                return (string.IsNullOrEmpty(trimmed) ? "https://github.com/" : trimmed, true);

            case "CLOUDFLARE":
                if (string.IsNullOrEmpty(trimmed) || trimmed.Contains("speed.cloudflare.com/__down", StringComparison.OrdinalIgnoreCase))
                    return ("https://speed.cloudflare.com/__down?bytes=0", false);
                return (trimmed, true);

            case "TWITTER":
                return subOrder switch
                {
                    1 => (cleanHost is not null ? $"https://{cleanHost}/" : "https://pbs.twimg.com/", true),
                    2 => (cleanHost is not null ? $"https://{cleanHost}/" : "https://video.twimg.com/", true),
                    _ => ("https://x.com/robots.txt", true)
                };

            case "TELEGRAM":
                // MTProto ログイン時間を除外し、Telegram 公式エンドポイントへの軽量 HEAD で応答時間を再計測
                return ("https://api.telegram.org/", true);

            case "CUSTOM_URL":
                if (Uri.TryCreate(trimmed, UriKind.Absolute, out var customUri)
                    && (customUri.Scheme == Uri.UriSchemeHttp || customUri.Scheme == Uri.UriSchemeHttps))
                {
                    if (cleanHost is not null && !cleanHost.Equals(customUri.Host, StringComparison.OrdinalIgnoreCase))
                        return ($"{customUri.Scheme}://{cleanHost}/", true);
                    return (trimmed, true);
                }
                return cleanHost is not null ? ($"https://{cleanHost}/", true) : ("", true);

            default:
                return ("", false);
        }
    }

    /// <summary>
    /// フェーズ 2: 異常値・高遅延・片側タイムアウト・DEAD と判定された項目だけを静穏環境で 1 回だけピンポイント再計測する。
    /// 1 回の再計測でも高遅延またはタイムアウトの場合はリトライせず即スキップして時間を節約する。
    /// </summary>
    public static async Task<LatencyCalibrationUpdate?> RecalibrateLatencyAsync(
        string modeTag,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        string existingIpv4,
        double? existingIpv4Ms,
        string existingIpv6,
        double? existingIpv6Ms,
        HttpClient proxyClient,
        CancellationToken ct,
        bool recalibrateV4 = true,
        bool recalibrateV6 = true,
        string? existingHost = null,
        int subOrder = 0,
        string? nodeName = null,
        bool isDeadRetry = false)
    {
        int maxTimeoutMs = Math.Max(500, measureTimeoutMs);
        string mode = measureIpMode.ToUpperInvariant();

        // 既存値がある場合は「既存値より改善するか」の確認のみが目的なため、既存値+200ms（上限 2.5 秒）を超えたら即見切る。
        // 既存値がない場合（片側タイムアウト / DEAD 救済）も上限 2.5 秒で 1 回だけ試行し、ダメなら即スキップ。
        int ComputeCalTimeout(double? existingMs)
        {
            int capMs = Math.Min(2500, maxTimeoutMs);
            if (!existingMs.HasValue) return Math.Clamp(capMs, 1000, maxTimeoutMs);
            int adaptive = (int)Math.Ceiling(existingMs.Value) + 200;
            return Math.Clamp(Math.Min(adaptive, capMs), 1000, maxTimeoutMs);
        }

        if (modeTag == "PING_204")
        {
            string targetUrl = ResolvePingTargetUrl(rawUrl);
            var uri = new Uri(targetUrl);
            string origHost = uri.Host;
            string hostHeader = uri.IsDefaultPort ? origHost : $"{origHost}:{uri.Port}";

            string? v4IpArg = existingIpv4 is not ("" or "-") ? existingIpv4 : null;
            string? v6IpArg = existingIpv6 is not ("" or "-") ? existingIpv6 : null;

            // 片側タイムアウトや DEAD 救済で IP が未解決の場合、キャッシュ確認→必要なら短縮タイムアウトで DoH 再解決する
            bool needResolveV4 = recalibrateV4 && v4IpArg is null;
            bool needResolveV6 = recalibrateV6 && v6IpArg is null;
            if ((needResolveV4 || needResolveV6) && !string.IsNullOrEmpty(nodeName))
            {
                string resolveMode = (needResolveV4, needResolveV6) switch
                {
                    (true, true) => mode,
                    (true, false) => "IPV4",
                    _ => "IPV6"
                };
                int dohTimeout = Math.Min(maxTimeoutMs, 2000);
                var (resolvedV4, resolvedV6) = await ResolveHostIpsViaProxyAsync(
                    proxyClient, origHost, nodeName, mode, dohTimeout, ct, bypassCache: false).ConfigureAwait(false);

                if (needResolveV4 && resolvedV4 is not ("" or "-")) v4IpArg = resolvedV4;
                if (needResolveV6 && resolvedV6 is not ("" or "-")) v6IpArg = resolvedV6;

                // キャッシュに "-" が残っていた場合のみバイパスして 1 回だけ再解決を試みる
                bool stillMissingV4 = needResolveV4 && v4IpArg is null;
                bool stillMissingV6 = needResolveV6 && v6IpArg is null;
                if (stillMissingV4 || stillMissingV6)
                {
                    string retryMode = (stillMissingV4, stillMissingV6) switch
                    {
                        (true, true) => resolveMode,
                        (true, false) => "IPV4",
                        _ => "IPV6"
                    };
                    var (r4, r6) = await ResolveHostIpsViaProxyAsync(
                        proxyClient, origHost, nodeName, retryMode, dohTimeout, ct, bypassCache: true).ConfigureAwait(false);
                    if (stillMissingV4 && r4 is not ("" or "-")) v4IpArg = r4;
                    if (stillMissingV6 && r6 is not ("" or "-")) v6IpArg = r6;
                }
            }

            double? bestV4 = existingIpv4Ms;
            double? bestV6 = existingIpv6Ms;
            string? updatedV4Ip = null;
            string? updatedV6Ip = null;
            string? updatedV4Host = null;
            string? updatedV6Host = null;
            bool updated = false;

            if (recalibrateV4 && (v4IpArg is not null || !existingIpv4Ms.HasValue))
            {
                int v4Timeout = ComputeCalTimeout(existingIpv4Ms);
                var (ok, ms) = await ProbePingTargetAsync(proxyClient, uri, hostHeader, v4IpArg, isV6: false, v4Timeout, ct).ConfigureAwait(false);
                if (ok && (!existingIpv4Ms.HasValue || ms < existingIpv4Ms.Value))
                {
                    bestV4 = ms;
                    if (v4IpArg is not null && existingIpv4 is "" or "-") updatedV4Ip = v4IpArg;
                    if (!existingIpv4Ms.HasValue) updatedV4Host = origHost;
                    updated = true;
                }
            }

            if (recalibrateV6 && (v6IpArg is not null || !existingIpv6Ms.HasValue))
            {
                int v6Timeout = ComputeCalTimeout(existingIpv6Ms);
                var (ok, ms) = await ProbePingTargetAsync(proxyClient, uri, hostHeader, v6IpArg, isV6: true, v6Timeout, ct).ConfigureAwait(false);
                if (ok && (!existingIpv6Ms.HasValue || ms < existingIpv6Ms.Value))
                {
                    bestV6 = ms;
                    if (v6IpArg is not null && existingIpv6 is "" or "-") updatedV6Ip = v6IpArg;
                    if (!existingIpv6Ms.HasValue) updatedV6Host = origHost;
                    updated = true;
                }
            }

            if (!updated) return null;

            string? recoveredRegion = null;
            if (isDeadRetry)
            {
                if (!string.IsNullOrEmpty(nodeName) && NodeRegionStore.TryGetRegionCode(nodeName, out string? storedReg) && storedReg is not null)
                {
                    recoveredRegion = storedReg;
                }
                else
                {
                    using var regCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    regCts.CancelAfter(Math.Min(maxTimeoutMs, 1800));
                    try
                    {
                        string reg = await LookupNodeExitCountryAsync(proxyClient, mode, 1800, regCts.Token).ConfigureAwait(false);
                        if (reg != "-") recoveredRegion = reg;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                }
            }

            string detail = FormatPingDetail(
                mode,
                bestV4.HasValue, bestV4 ?? 0,
                bestV6.HasValue, bestV6 ?? 0);
            return new LatencyCalibrationUpdate(
                bestV4,
                bestV6,
                detail,
                Ipv4: updatedV4Ip,
                Ipv6: updatedV6Ip,
                Ipv4Host: updatedV4Host,
                Ipv6Host: updatedV6Host,
                UpdatedStatus: isDeadRetry ? "OK" : null,
                UpdatedRegionCode: recoveredRegion,
                UpdatedTotalMb: isDeadRetry ? 0.001 : null);
        }

        // 並列チェック系（YT_REGION / GEMINI / ANTIGRAVITY）で DEAD だった行は 1 回だけ短縮タイムアウトで再チェックし、復旧時のみ反映
        if (isDeadRetry && modeTag is "YT_REGION" or "GEMINI" or "ANTIGRAVITY")
        {
            int retryTimeoutMs = Math.Clamp(Math.Min(maxTimeoutMs, 3000), 1200, maxTimeoutMs);
            var tempRow = new MeasureResult
            {
                Node = nodeName ?? "",
                Status = "DEAD"
            };
            switch (modeTag)
            {
                case "YT_REGION":
                    await CheckYouTubeRegionAsync(tempRow, proxyClient, rawUrl, measureIpMode, retryTimeoutMs, ct).ConfigureAwait(false);
                    break;
                case "GEMINI":
                    await CheckGeminiUnlockAsync(tempRow, proxyClient, rawUrl, measureIpMode, retryTimeoutMs, ct).ConfigureAwait(false);
                    break;
                case "ANTIGRAVITY":
                    await CheckAntigravityUnlockAsync(tempRow, proxyClient, rawUrl, measureIpMode, retryTimeoutMs, ct).ConfigureAwait(false);
                    break;
            }

            if (tempRow.Status == "DEAD") return null;

            return new LatencyCalibrationUpdate(
                tempRow.Ipv4LatencyMs,
                tempRow.Ipv6LatencyMs,
                tempRow.Detail,
                Ipv4: tempRow.Ipv4 is not ("" or "-") ? tempRow.Ipv4 : null,
                Ipv6: tempRow.Ipv6 is not ("" or "-") ? tempRow.Ipv6 : null,
                Ipv4Host: tempRow.Ipv4Host is not ("" or "-") ? tempRow.Ipv4Host : null,
                Ipv6Host: tempRow.Ipv6Host is not ("" or "-") ? tempRow.Ipv6Host : null,
                UpdatedStatus: tempRow.Status,
                UpdatedRegionCode: tempRow.RegionCode is not ("" or "-") ? tempRow.RegionCode : null,
                UpdatedTotalMb: tempRow.TotalMb);
        }

        var (url, useHead) = ResolveCalibrationProbeTarget(modeTag, rawUrl, existingHost, subOrder);
        if (string.IsNullOrEmpty(url)) return null;

        double? refExisting = (recalibrateV4 ? existingIpv4Ms : null) ?? (recalibrateV6 ? existingIpv6Ms : null) ?? existingIpv4Ms ?? existingIpv6Ms;
        int probeTimeout = ComputeCalTimeout(refExisting);
        var (probeOk, quietMs) = await ProbeHeadersLatencyAsync(proxyClient, url, probeTimeout, ct, useHead).ConfigureAwait(false);
        if (!probeOk) return null;

        double? newV4 = recalibrateV4 && existingIpv4Ms.HasValue && quietMs < existingIpv4Ms.Value ? quietMs : null;
        double? newV6 = recalibrateV6 && existingIpv6Ms.HasValue && quietMs < existingIpv6Ms.Value ? quietMs : null;
        if (!newV4.HasValue && !newV6.HasValue)
            return null;

        return new LatencyCalibrationUpdate(newV4, newV6, UpdatedDetail: null);
    }

    public static async Task CheckGstaticPingEndpointAsync(
        MeasureResult row,
        HttpClient proxyClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string targetUrl = ResolvePingTargetUrl(rawUrl);

        var uri = new Uri(targetUrl);
        string origHost = uri.Host;
        string hostHeader = uri.IsDefaultPort ? origHost : $"{origHost}:{uri.Port}";
        string mode = measureIpMode.ToUpperInvariant();
        int timeoutMs = Math.Max(500, measureTimeoutMs);

        // DoH 解決と出口国取得を Ping 計測前に並列実行して待ち時間を重複解消する（出口国取得は全体上限 2.5 秒でキャップし Ping 本体の開始遅延を防ぐ）
        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int exitTimeoutMs = Math.Min(timeoutMs, 2500);
        exitCts.CancelAfter(exitTimeoutMs);
        Task<string> exitCountryTask = LookupNodeExitCountryAsync(proxyClient, mode, exitTimeoutMs, exitCts.Token);

        var (v4Ip, v6Ip) = await ResolveHostIpsViaProxyAsync(proxyClient, origHost, row.Node, mode, measureTimeoutMs, ct).ConfigureAwait(false);

        string preFetchedCountry = "-";
        if (v4Ip != "-" || v6Ip != "-")
        {
            try
            {
                preFetchedCountry = await exitCountryTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { preFetchedCountry = "-"; }
        }
        else
        {
            // DoH 双方失敗時は出口国取得の長時間フォールバック待ちを打ち切る
            await exitCts.CancelAsync().ConfigureAwait(false);
            try { preFetchedCountry = await exitCountryTask.ConfigureAwait(false); } catch { }
        }

        // DUAL モードでも同一ノード内の同時競合による遅延膨張を避けるため IPv4 -> IPv6 を順次計測
        bool ok4 = false;
        double ms4 = 0;
        if (mode != "IPV6" && v4Ip is not ("" or "-"))
            (ok4, ms4) = await ProbePingTargetAsync(proxyClient, uri, hostHeader, v4Ip, isV6: false, timeoutMs, ct).ConfigureAwait(false);

        bool ok6 = false;
        double ms6 = 0;
        if (mode != "IPV4" && v6Ip is not ("" or "-"))
            (ok6, ms6) = await ProbePingTargetAsync(proxyClient, uri, hostHeader, v6Ip, isV6: true, timeoutMs, ct).ConfigureAwait(false);

        if (!ok4 && !ok6 && v4Ip == "-" && v6Ip == "-")
        {
            // DoH 双方不可時の直接フォールバック
            var (fbOk, fbMs) = await ProbePingTargetAsync(proxyClient, uri, hostHeader, ipStr: null, isV6: mode == "IPV6", timeoutMs, ct).ConfigureAwait(false);
            if (fbOk)
            {
                row.Status = "OK";
                row.TotalMb = 0.001;
                if (mode == "IPV6")
                {
                    row.Ipv6Host = origHost;
                    row.Ipv6LatencyMs = fbMs;
                    row.Detail = $"IPv6: {fbMs:F0}ms";
                }
                else
                {
                    row.Ipv4Host = origHost;
                    row.Ipv4LatencyMs = fbMs;
                    row.Detail = $"IPv4: {fbMs:F0}ms";
                }
                row.RegionCode = preFetchedCountry != "-"
                    ? preFetchedCountry
                    : await LookupNodeExitCountryAsync(proxyClient, mode, exitTimeoutMs, ct).ConfigureAwait(false);
                return;
            }
        }

        if (ok4)
        {
            row.Ipv4 = v4Ip;
            row.Ipv4Host = origHost;
            row.Ipv4LatencyMs = ms4;
        }
        if (ok6)
        {
            row.Ipv6 = v6Ip;
            row.Ipv6Host = origHost;
            row.Ipv6LatencyMs = ms6;
        }

        bool overallOk = mode switch
        {
            "IPV4" => ok4,
            "IPV6" => ok6,
            _ => ok4 || ok6
        };

        if (!overallOk)
        {
            row.Status = "DEAD";
            row.Detail = mode == "DUAL" ? loc.Get("Detail_DualDead") : loc.Get("Detail_ConnTimeout");
            return;
        }

        row.Status = "OK";
        row.TotalMb = 0.001;
        row.Detail = FormatPingDetail(mode, ok4, ms4, ok6, ms6);
        row.RegionCode = preFetchedCountry;
    }

    public static async Task CheckYouTubeRegionAsync(
        MeasureResult row,
        HttpClient proxyClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string url = string.IsNullOrWhiteSpace(rawUrl) ? "https://music.youtube.com/" : rawUrl.Trim();
        int timeoutMs = Math.Max(500, measureTimeoutMs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        string host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "music.youtube.com";

        try
        {
            // ヘッダ受信時点（TTFB）を DoH 等の補助通信と競合させずに正確に計測
            var sw = Stopwatch.StartNew();
            using var resp = await proxyClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 0);

            // 応答時間計測完了後に本文取得と DoH を並列実行
            var dohTask = ResolveHostIpsViaProxyAsync(proxyClient, host, row.Node, measureIpMode, measureTimeoutMs, cts.Token);
            int code = (int)resp.StatusCode;
            string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            byte[] bodyBytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            string body = System.Text.Encoding.UTF8.GetString(bodyBytes);

            row.TotalMb = Math.Round(bodyBytes.Length / 1048576.0, 2);

            string gl = "";
            var m1 = RxYtInnerGl().Match(body);
            if (m1.Success) gl = m1.Groups[1].Value;
            else
            {
                var m2 = RxYtGl().Match(body);
                if (m2.Success) gl = m2.Groups[1].Value;
            }

            string glDisplay = string.IsNullOrEmpty(gl) ? loc.Get("Detail_Unknown") : gl;
            row.RegionCode = string.IsNullOrEmpty(gl) ? "-" : gl;

            bool isCn = gl.Equals("CN", StringComparison.OrdinalIgnoreCase)
                        || body.Contains("not available in your area", StringComparison.OrdinalIgnoreCase)
                        || body.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                        || body.Contains("YouTube Music is not available", StringComparison.OrdinalIgnoreCase)
                        || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                        || code == 403;

            if (isCn)
            {
                row.Status = "CN";
                row.Detail = loc.Format("Detail_YtCnFmt", glDisplay);
            }
            else if (!string.IsNullOrEmpty(gl) && code == 200)
            {
                row.Status = "OK";
                row.Detail = loc.Format("Detail_YtOkFmt", gl);
            }
            else
            {
                row.Status = "CN";
                row.Detail = loc.Format("Detail_YtRestrictedFmt", code, glDisplay);
            }

            var (v4, v6) = await dohTask.ConfigureAwait(false);
            ApplyProbeIpsAndLatency(row, v4, v6, host, ms, measureIpMode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            row.Status = "DEAD";
            row.Detail = loc.Get("Detail_ConnTimeout");
        }
    }

    public static async Task CheckGeminiUnlockAsync(
        MeasureResult row,
        HttpClient proxyClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string url = string.IsNullOrWhiteSpace(rawUrl) ? "https://gemini.google.com/" : rawUrl.Trim();
        int timeoutMs = Math.Max(500, measureTimeoutMs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        string host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "gemini.google.com";

        try
        {
            // ヘッダ受信時点（TTFB）を DoH 等の補助通信と競合させずに正確に計測
            var sw = Stopwatch.StartNew();
            using var resp = await proxyClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 0);

            var dohTask = ResolveHostIpsViaProxyAsync(proxyClient, host, row.Node, measureIpMode, measureTimeoutMs, cts.Token);
            int code = (int)resp.StatusCode;
            string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            byte[] bodyBytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            string body = System.Text.Encoding.UTF8.GetString(bodyBytes);

            row.TotalMb = Math.Round(bodyBytes.Length / 1048576.0, 2);

            string country = ExtractGeminiCountryCode(body);
            string countryDisplay = string.IsNullOrEmpty(country) ? loc.Get("Detail_Unknown") : country;
            row.RegionCode = string.IsNullOrEmpty(country) ? "-" : country;

            if (finalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
            {
                row.Status = "OK";
                row.Detail = loc.Format("Detail_GemConsentFmt", countryDisplay, code);
            }
            else if ((!string.IsNullOrEmpty(country) && BlockedCountryCodes.Contains(country))
                     || finalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                     || finalUrl.Contains("google.com/gemini/faq", StringComparison.OrdinalIgnoreCase)
                     || body.Contains("Gemini isn't currently supported", StringComparison.OrdinalIgnoreCase)
                     || body.Contains("isn't available in your country", StringComparison.OrdinalIgnoreCase)
                     || body.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                     || code == 403)
            {
                row.Status = "NG";
                row.Detail = loc.Format("Detail_GemUnsupportedFmt", countryDisplay, code);
            }
            else if (code == 200 && !string.IsNullOrEmpty(country))
            {
                row.Status = "OK";
                row.Detail = loc.Format("Detail_GemUnlockedFmt", country);
            }
            else
            {
                row.Status = "NG";
                row.Detail = loc.Format("Detail_GemUndeterminedFmt", countryDisplay, code);
            }

            var (v4, v6) = await dohTask.ConfigureAwait(false);
            ApplyProbeIpsAndLatency(row, v4, v6, host, ms, measureIpMode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            row.Status = "DEAD";
            row.Detail = loc.Get("Detail_ConnTimeout");
        }
    }

    public static async Task CheckAntigravityUnlockAsync(
        MeasureResult row,
        HttpClient proxyClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string url = string.IsNullOrWhiteSpace(rawUrl) ? "https://antigravity.google/" : rawUrl.Trim();
        int timeoutMs = Math.Max(500, measureTimeoutMs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        string host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "antigravity.google";

        // まずメインエンドポイントのヘッダ応答時間（TTFB）を他タスクと競合させずに単独計測
        HttpResponseMessage? mainResp = null;
        double mainMs = 0;
        try
        {
            var sw = Stopwatch.StartNew();
            mainResp = await proxyClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            mainMs = Math.Round(sw.Elapsed.TotalMilliseconds, 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            row.Status = "DEAD";
            row.Detail = loc.Get("Detail_ConnTimeout");
            return;
        }

        var dohTask = ResolveHostIpsViaProxyAsync(proxyClient, host, row.Node, measureIpMode, measureTimeoutMs, cts.Token);

        async Task<(bool Reachable, int Code, string FinalUrl, string Body, int Bytes)> ReadMainBodyAsync(HttpResponseMessage resp)
        {
            using (resp)
            {
                try
                {
                    string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                    return (true, (int)resp.StatusCode, finalUrl, System.Text.Encoding.UTF8.GetString(bytes), bytes.Length);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { return (false, 0, url, "", 0); }
            }
        }

        async Task<(bool Reachable, int Code, string Body)> FetchCloudCodeApiAsync(string endpointUrl)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
                };
                using var resp = await proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                string body = code is 400 or 403 ? await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false) : "";
                return (true, code, body);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return (false, 0, ""); }
        }

        async Task<(string Country, string FinalUrl, int Bytes)> FetchGeminiCountryAsync()
        {
            try
            {
                using var resp = await proxyClient.GetAsync("https://gemini.google.com/", cts.Token).ConfigureAwait(false);
                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                string body = System.Text.Encoding.UTF8.GetString(bytes);
                return (ExtractGeminiCountryCode(body), finalUrl, bytes.Length);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return ("", "", 0); }
        }

        // gemini.google.com だけ別国へ DNS 解鎖されていても、Google 本来の GeoIP 判定（送中 CN 等）を検出するため YouTube Premium を確認
        async Task<(string Country, bool Restricted, int Bytes)> FetchGoogleGeoCountryAsync()
        {
            try
            {
                using var resp = await proxyClient.GetAsync("https://www.youtube.com/premium", cts.Token).ConfigureAwait(false);
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                string body = System.Text.Encoding.UTF8.GetString(bytes);

                // countryCode を最優先（INNERTUBE_CONTEXT_GL は非対応時にフォールバック "US" になりやすい）
                string explicitCountry = "";
                var mCountry = RxGemCountry2().Match(body);
                if (mCountry.Success) explicitCountry = NormalizeCountryCode(mCountry.Groups[1].Value);

                string gl = explicitCountry;
                if (string.IsNullOrEmpty(gl))
                {
                    var m1 = RxYtInnerGl().Match(body);
                    if (m1.Success) gl = NormalizeCountryCode(m1.Groups[1].Value);
                    else
                    {
                        var m3 = RxYtGl().Match(body);
                        if (m3.Success) gl = NormalizeCountryCode(m3.Groups[1].Value);
                    }
                }

                bool restricted = body.Contains("YouTube Premium is not available", StringComparison.OrdinalIgnoreCase)
                                  || body.Contains("not available in your country", StringComparison.OrdinalIgnoreCase);

                // 非対応ページ検出時、明示的な countryCode が取れずフォールバック "US" だけの場合は決め打ちせず不明扱いとする
                if (restricted && string.IsNullOrEmpty(explicitCountry) && gl.Equals("US", StringComparison.OrdinalIgnoreCase))
                    gl = "";

                return (gl.ToUpperInvariant(), restricted, bytes.Length);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return ("", false, 0); }
        }

        var t1 = ReadMainBodyAsync(mainResp);
        var t2 = FetchCloudCodeApiAsync("https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist");
        var t3 = FetchCloudCodeApiAsync("https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist");
        var t4 = FetchGeminiCountryAsync();
        var t5 = FetchGoogleGeoCountryAsync();
        var t6 = LookupNodeExitCountryAsync(proxyClient, measureIpMode, measureTimeoutMs, cts.Token);
        await Task.WhenAll(t1, t2, t3, t4, t5, t6).ConfigureAwait(false);

        var (Reachable, Code, FinalUrl, Body, Bytes) = t1.Result;
        double Ms = mainMs;
        var dailyApi = t2.Result;
        var prodApi = t3.Result;
        var gem = t4.Result;
        var gGeo = t5.Result;
        string exitCountry = t6.Result;

        if (!Reachable)
        {
            row.Status = "DEAD";
            row.Detail = loc.Get("Detail_ConnTimeout");
            return;
        }

        row.TotalMb = Math.Round((Bytes + gem.Bytes + gGeo.Bytes) / 1048576.0, 2);
        string gemCountry = gem.Country;
        string googleGeo = gGeo.Country;
        bool hasExit = !string.IsNullOrEmpty(exitCountry) && exitCountry != "-";

        static bool IsApiGeoBlocked(int code, string body) =>
            code is 400 or 403 && (
                body.Contains("User location is not supported", StringComparison.OrdinalIgnoreCase)
                || body.Contains("UNSUPPORTED_LOCATION", StringComparison.OrdinalIgnoreCase)
                || body.Contains("FAILED_PRECONDITION", StringComparison.OrdinalIgnoreCase)
                || body.Contains("not supported for the API", StringComparison.OrdinalIgnoreCase)
                || body.Contains("not available in your", StringComparison.OrdinalIgnoreCase));

        static bool IsApiHardFailed(bool reachable, int code, string body)
        {
            if (!reachable) return true;
            if (code is 429 or >= 500) return true;
            if (code == 403 && !body.Contains("unregistered", StringComparison.OrdinalIgnoreCase)
                && !body.Contains("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase)
                && !body.Contains("API key", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        // HK / MO は公式対応地域のため一律除外せず、CN 等の非対応地域・Google 送中判定で NG とする
        bool exitBlocked = hasExit && BlockedCountryCodes.Contains(exitCountry);
        bool googleGeoBlocked = gGeo.Restricted || (!string.IsNullOrEmpty(googleGeo) && BlockedCountryCodes.Contains(googleGeo));
        bool gemBlocked = !string.IsNullOrEmpty(gemCountry) && BlockedCountryCodes.Contains(gemCountry);
        bool apiGeoBlocked = (dailyApi.Reachable && IsApiGeoBlocked(dailyApi.Code, dailyApi.Body))
                             || (prodApi.Reachable && IsApiGeoBlocked(prodApi.Code, prodApi.Body));
        bool apiFailed = IsApiHardFailed(dailyApi.Reachable, dailyApi.Code, dailyApi.Body)
                         || IsApiHardFailed(prodApi.Reachable, prodApi.Code, prodApi.Body);
        int failedApiCode = IsApiHardFailed(dailyApi.Reachable, dailyApi.Code, dailyApi.Body) ? dailyApi.Code : prodApi.Code;

        string primaryRegion = googleGeoBlocked
            ? googleGeo
            : !string.IsNullOrEmpty(googleGeo)
                ? googleGeo
                : !string.IsNullOrEmpty(gemCountry)
                    ? gemCountry
                    : hasExit ? exitCountry : "";
        string countryDisplay = string.IsNullOrEmpty(primaryRegion) ? loc.Get("Detail_Unknown") : primaryRegion;
        row.RegionCode = string.IsNullOrEmpty(primaryRegion) ? "-" : primaryRegion;

        string BuildRegionDetailLabel()
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(googleGeo)) parts.Add($"Google:{googleGeo}");
            else if (gGeo.Restricted) parts.Add("Google:Restricted");
            if (hasExit && !string.Equals(exitCountry, googleGeo, StringComparison.OrdinalIgnoreCase))
                parts.Add($"Exit:{exitCountry}");
            if (!string.IsNullOrEmpty(gemCountry) && !string.Equals(gemCountry, googleGeo, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(gemCountry, exitCountry, StringComparison.OrdinalIgnoreCase))
                parts.Add($"Gemini:{gemCountry}");
            return parts.Count > 1 ? string.Join(" / ", parts) : (parts.Count == 1 ? parts[0] : countryDisplay);
        }

        bool blocked = exitBlocked
                       || googleGeoBlocked
                       || gemBlocked
                       || apiGeoBlocked
                       || FinalUrl.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                       || Body.Contains("not available in your country", StringComparison.OrdinalIgnoreCase)
                       || Body.Contains("not currently available in your location", StringComparison.OrdinalIgnoreCase)
                       || Body.Contains("UNSUPPORTED_LOCATION", StringComparison.OrdinalIgnoreCase)
                       || Code == 403;

        if (blocked)
        {
            row.Status = "NG";
            int reasonCode = apiGeoBlocked
                ? (IsApiGeoBlocked(dailyApi.Code, dailyApi.Body) ? dailyApi.Code : prodApi.Code)
                : Code;
            row.Detail = loc.Format("Detail_AgUnsupportedFmt", BuildRegionDetailLabel(), reasonCode);
        }
        else if (apiFailed)
        {
            row.Status = "NG";
            row.Detail = loc.Format("Detail_AgApiFailFmt", BuildRegionDetailLabel(), failedApiCode);
        }
        else if (Code is >= 200 and <= 399 && !string.IsNullOrEmpty(primaryRegion))
        {
            row.Status = "OK";
            row.Detail = loc.Format("Detail_AgOkFmt", BuildRegionDetailLabel());
        }
        else if (Code is >= 200 and <= 399 && gem.FinalUrl.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase))
        {
            row.Status = "OK";
            row.Detail = loc.Format("Detail_AgConsentFmt", countryDisplay);
        }
        else
        {
            row.Status = "NG";
            row.Detail = loc.Format("Detail_AgUndeterminedFmt", BuildRegionDetailLabel(), Code);
        }

        var (v4, v6) = await dohTask.ConfigureAwait(false);
        ApplyProbeIpsAndLatency(row, v4, v6, host, Ms, measureIpMode);
    }

    private static string ExtractGeminiCountryCode(string body)
    {
        var m1 = RxGemCountry1().Match(body);
        if (m1.Success) return NormalizeCountryCode(m1.Groups[1].Value);
        var m2 = RxGemCountry2().Match(body);
        return m2.Success ? NormalizeCountryCode(m2.Groups[1].Value) : "";
    }

    private static Dictionary<string, string> BuildAlpha3ToAlpha2Map()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var ri = new RegionInfo(culture.Name);
                if (ri.ThreeLetterISORegionName.Length == 3 && ri.TwoLetterISORegionName.Length == 2)
                    map.TryAdd(ri.ThreeLetterISORegionName, ri.TwoLetterISORegionName.ToUpperInvariant());
            }
            catch
            {
                // 一部の未対応カルチャは無視
            }
        }

        map.TryAdd("PRK", "KP");
        map.TryAdd("ATA", "AQ");
        map.TryAdd("PSE", "PS");
        map.TryAdd("ESH", "EH");
        map.TryAdd("MAC", "MO");
        map.TryAdd("TWN", "TW");
        map.TryAdd("HKG", "HK");
        return map;
    }

    /// <summary>ISO 3166-1 alpha-3（例: JPN）を alpha-2（例: JP）に正規化する。</summary>
    public static string NormalizeCountryCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string code = raw.Trim().ToUpperInvariant();
        if (code.Length == 3 && Alpha3ToAlpha2.TryGetValue(code, out var alpha2))
            return alpha2;
        return code;
    }

    private static void ApplyProbeIpsAndLatency(MeasureResult row, string v4, string v6, string host, double ms, string measureIpMode)
    {
        if (v4 == "-" && v6 == "-")
        {
            if (measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase))
            {
                row.Ipv6Host = host;
                if (ms > 0) row.Ipv6LatencyMs = ms;
            }
            else
            {
                row.Ipv4Host = host;
                if (ms > 0) row.Ipv4LatencyMs = ms;
            }
            return;
        }

        if (v4 != "-")
        {
            row.Ipv4 = v4;
            row.Ipv4Host = host;
            row.Ipv4LatencyMs = ms;
        }
        if (v6 != "-")
        {
            row.Ipv6 = v6;
            row.Ipv6Host = host;
            row.Ipv6LatencyMs = ms;
        }
    }

    public static string ExtractPureHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "-") return "";
        string s = raw.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var u))
            return u.Host;

        if (s.StartsWith('['))
        {
            int close = s.IndexOf(']');
            return close > 1 ? s[1..close] : s.Trim('[', ']');
        }

        int colonCount = s.Count(c => c == ':');
        if (colonCount == 1)
        {
            int idx = s.IndexOf(':');
            return s[..idx];
        }
        return s;
    }
}