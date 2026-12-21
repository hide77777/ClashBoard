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

public sealed partial class NetworkProbeService
{
    private readonly record struct DohCacheEntry(string Ipv4, string Ipv6, DateTime ExpiresAtUtc);

    private static readonly ConcurrentDictionary<string, DohCacheEntry> DohCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Alpha3ToAlpha2 = BuildAlpha3ToAlpha2Map();
    private static readonly HashSet<string> AuxiliaryHosts =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "api4.ipify.org", "api6.ipify.org", "api.ipify.org",
        "ip-api.com", "ipwho.is", "1.1.1.1", "8.8.8.8", "2606:4700:4700::1111"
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

    public static async Task<string> LookupNodeExitCountryAsync(
        HttpClient proxyClient,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        int timeoutMs = Math.Clamp(measureTimeoutMs, 1500, 3500);
        string mode = measureIpMode.ToUpperInvariant();

        async Task<string> FetchTraceAsync(string url)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            try
            {
                using var resp = await proxyClient.GetAsync(url, cts.Token);
                if (!resp.IsSuccessStatusCode) return "-";
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                var m = RxTraceLoc().Match(body);
                if (!m.Success) return "-";
                string code = NormalizeCountryCode(m.Groups[1].Value);
                if (code.Length is < 2 or > 3 || code is "XX" or "T1" || !code.All(c => c is >= 'A' and <= 'Z'))
                    return "-";
                return code;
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

        if (mode == "IPV6")
            return await FetchTraceAsync("http://[2606:4700:4700::1111]/cdn-cgi/trace");

        string v4 = await FetchTraceAsync("http://1.1.1.1/cdn-cgi/trace");
        if (mode == "DUAL" && v4 == "-")
            return await FetchTraceAsync("http://[2606:4700:4700::1111]/cdn-cgi/trace");

        return v4;
    }

    public static async Task<(string Ipv4, string Ipv6)> ResolveHostIpsViaProxyAsync(
        HttpClient proxyClient,
        string? rawHost,
        string nodeName,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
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
        if (DohCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            return (cached.Ipv4, cached.Ipv6);

        int perEndpointTimeoutMs = Math.Clamp(measureTimeoutMs, 1500, 4000);

        async Task<string> QueryDohAsync(string recordType, AddressFamily expectedFamily)
        {
            string[] endpoints =
            [
                $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type={recordType}",
                $"https://8.8.8.8/dns-query?name={Uri.EscapeDataString(host)}&type={recordType}"
            ];

            int expectedTypeNum = expectedFamily == AddressFamily.InterNetwork ? 1 : 28;

            foreach (var ep in endpoints)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(perEndpointTimeoutMs);
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, ep);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
                    using var resp = await proxyClient.SendAsync(req, cts.Token);
                    if (!resp.IsSuccessStatusCode) continue;

                    await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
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
            }
            return "-";
        }

        Task<string> v4Task = needV4 ? QueryDohAsync("A", AddressFamily.InterNetwork) : Task.FromResult("-");
        Task<string> v6Task = needV6 ? QueryDohAsync("AAAA", AddressFamily.InterNetworkV6) : Task.FromResult("-");
        await Task.WhenAll(v4Task, v6Task);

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
            using var resp = await apiClient.GetAsync("/connections", ct);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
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
            var (v4, v6) = await ResolveHostIpsViaProxyAsync(proxyClient, finalHost, nodeName, measureIpMode, measureTimeoutMs, ct);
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

    public static async Task CheckGstaticPingEndpointAsync(
        MeasureResult row,
        HttpClient proxyClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string targetUrl = Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https"
            ? parsed.ToString()
            : "http://www.gstatic.com/generate_204";

        var uri = new Uri(targetUrl);
        string origHost = uri.Host;
        string hostHeader = uri.IsDefaultPort ? origHost : $"{origHost}:{uri.Port}";
        string mode = measureIpMode.ToUpperInvariant();
        int timeoutMs = Math.Max(500, measureTimeoutMs);

        var (v4Ip, v6Ip) = await ResolveHostIpsViaProxyAsync(proxyClient, origHost, row.Node, mode, measureTimeoutMs, ct);

        async Task<(bool Ok, double Ms)> ProbeIpAsync(string ipStr, bool isV6)
        {
            if (string.IsNullOrEmpty(ipStr) || ipStr == "-") return (false, 0);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            try
            {
                string reqUrl = targetUrl;
                if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
                {
                    var builder = new UriBuilder(uri) { Host = isV6 ? $"[{ipStr}]" : ipStr };
                    reqUrl = builder.Uri.ToString();
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                req.Headers.Host = hostHeader;

                var sw = Stopwatch.StartNew();
                using var resp = await proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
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

        Task<(bool Ok, double Ms)> v4Task = mode != "IPV6" ? ProbeIpAsync(v4Ip, false) : Task.FromResult((false, 0.0));
        Task<(bool Ok, double Ms)> v6Task = mode != "IPV4" ? ProbeIpAsync(v6Ip, true) : Task.FromResult((false, 0.0));
        await Task.WhenAll(v4Task, v6Task);

        var (ok4, ms4) = v4Task.Result;
        var (ok6, ms6) = v6Task.Result;

        if (!ok4 && !ok6 && v4Ip == "-" && v6Ip == "-")
        {
            // DoH 双方不可時の直接フォールバック
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            try
            {
                var sw = Stopwatch.StartNew();
                using var resp = await proxyClient.GetAsync(targetUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 0);
                if ((int)resp.StatusCode is >= 200 and <= 399)
                {
                    row.Status = "OK";
                    row.TotalMb = 0.001;
                    if (mode == "IPV6")
                    {
                        row.Ipv6Host = origHost;
                        row.Ipv6LatencyMs = ms;
                        row.Detail = $"IPv6: {ms:F0}ms";
                    }
                    else
                    {
                        row.Ipv4Host = origHost;
                        row.Ipv4LatencyMs = ms;
                        row.Detail = $"IPv4: {ms:F0}ms";
                    }
                    row.RegionCode = await LookupNodeExitCountryAsync(proxyClient, mode, measureTimeoutMs, ct);
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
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
        row.Detail = mode switch
        {
            "IPV4" => $"IPv4: {ms4:F0}ms",
            "IPV6" => $"IPv6: {ms6:F0}ms",
            _ when ok4 && ok6 => loc.Format("Detail_DualOkFmt", ms4, ms6),
            _ when ok4 => loc.Format("Detail_DualV4OnlyFmt", ms4),
            _ => loc.Format("Detail_DualV6OnlyFmt", ms6)
        };

        row.RegionCode = await LookupNodeExitCountryAsync(proxyClient, mode, measureTimeoutMs, ct);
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
        var dohTask = ResolveHostIpsViaProxyAsync(proxyClient, host, row.Node, measureIpMode, measureTimeoutMs, cts.Token);

        try
        {
            var sw = Stopwatch.StartNew();
            using var resp = await proxyClient.GetAsync(url, cts.Token);
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 0);
            int code = (int)resp.StatusCode;
            string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            byte[] bodyBytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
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

            var (v4, v6) = await dohTask;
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
        var dohTask = ResolveHostIpsViaProxyAsync(proxyClient, host, row.Node, measureIpMode, measureTimeoutMs, cts.Token);

        try
        {
            var sw = Stopwatch.StartNew();
            using var resp = await proxyClient.GetAsync(url, cts.Token);
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 0);
            int code = (int)resp.StatusCode;
            string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            byte[] bodyBytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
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

            var (v4, v6) = await dohTask;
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
        var dohTask = ResolveHostIpsViaProxyAsync(proxyClient, host, row.Node, measureIpMode, measureTimeoutMs, cts.Token);

        async Task<(bool Reachable, int Code, string FinalUrl, string Body, int Bytes, double Ms)> FetchMainAsync()
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var resp = await proxyClient.GetAsync(url, cts.Token);
                double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 0);
                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                return (true, (int)resp.StatusCode, finalUrl, System.Text.Encoding.UTF8.GetString(bytes), bytes.Length, ms);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return (false, 0, url, "", 0, 0); }
        }

        async Task<(bool Reachable, int Code, string Body)> FetchCloudCodeApiAsync(string endpointUrl)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
                };
                using var resp = await proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                int code = (int)resp.StatusCode;
                string body = code is 400 or 403 ? await resp.Content.ReadAsStringAsync(cts.Token) : "";
                return (true, code, body);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return (false, 0, ""); }
        }

        async Task<(string Country, string FinalUrl, int Bytes)> FetchGeminiCountryAsync()
        {
            try
            {
                using var resp = await proxyClient.GetAsync("https://gemini.google.com/", cts.Token);
                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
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
                using var resp = await proxyClient.GetAsync("https://www.youtube.com/premium", cts.Token);
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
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

        var t1 = FetchMainAsync();
        var t2 = FetchCloudCodeApiAsync("https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist");
        var t3 = FetchCloudCodeApiAsync("https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist");
        var t4 = FetchGeminiCountryAsync();
        var t5 = FetchGoogleGeoCountryAsync();
        var t6 = LookupNodeExitCountryAsync(proxyClient, measureIpMode, measureTimeoutMs, cts.Token);
        await Task.WhenAll(t1, t2, t3, t4, t5, t6);

        var (Reachable, Code, FinalUrl, Body, Bytes, Ms) = t1.Result;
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

        var (v4, v6) = await dohTask;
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
                row.Ipv6Host = host;
            else
                row.Ipv4Host = host;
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