using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

public sealed record MonitorProbeOutcome(
    string HealthState, // OK / HIGH_LATENCY / SERVICE_NG / DEAD
    double? LatencyMs,
    double TrafficMb);

public sealed record MicroSpeedOutcome(
    bool Success,
    double? LatencyMs,
    double SpeedMbs,
    double TrafficMb);

/// <summary>自動監視用 Layer2 / Layer3 プローブ・マイクロ速度テスト・事前判定</summary>
public sealed class AutoMonitorProbeService(AutoMonitorMihomoService mihomo) : IDisposable
{
    private static readonly Regex YtCountryRegex = new("\"countryCode\"\\s*:\\s*\"([A-Z]{2})\"", RegexOptions.Compiled);
    private static readonly HashSet<string> BlockedCountries =
    [
with(StringComparer.OrdinalIgnoreCase),         "CN", "CHN", "RU", "RUS", "BY", "BLR", "KP", "PRK", "IR", "IRN", "SY", "SYR", "CU", "CUB"
    ];

    private readonly AutoMonitorMihomoService _mihomo = mihomo;
    private readonly Lock _serialClientLock = new();
    private HttpClient? _serialClient;
    private string _serialClientHost = "";
    private int _serialClientPort;

    private HttpClient GetSerialClient()
    {
        string host = _mihomo.ProxyHost;
        int port = AutoMonitorMihomoService.SerialMixedPort;
        lock (_serialClientLock)
        {
            if (_serialClient is not null
                && _serialClientPort == port
                && string.Equals(_serialClientHost, host, StringComparison.OrdinalIgnoreCase))
                return _serialClient;

            var prev = _serialClient;
            _serialClient = CreateProxyClient(port, TimeSpan.FromSeconds(10), host);
            _serialClientHost = host;
            _serialClientPort = port;
            try { prev?.Dispose(); } catch { }
            return _serialClient;
        }
    }

    private static HttpClient CreateProxyClient(int port, TimeSpan timeout, string host)
        => MihomoHttpHelper.CreateProxyClient(
            port,
            timeout,
            disableConnectionPooling: true,
            ignoreSslErrors: true,
            host: host);

    private static List<(HttpMethod Method, string Url, bool IsBaseGstatic)> GetEndpointsForGroup(string groupName)
    {
        string g = groupName.ToLowerInvariant();
        if (g.Contains("youtube"))
        {
            return
            [
                (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
                (HttpMethod.Get, "https://www.youtube.com/generate_204", false)
            ];
        }
        if (g.Contains("google"))
        {
            return
            [
                (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
                (HttpMethod.Get, "https://www.google.com/generate_204", false)
            ];
        }
        if (g.Contains("ai"))
        {
            return
            [
                (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
                (HttpMethod.Head, "https://gemini.google.com/robots.txt", false)
            ];
        }
        if (g.Contains("github"))
        {
            return
            [
                (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
                (HttpMethod.Head, "https://github.com/robots.txt", false)
            ];
        }
        if (g.Contains("chat"))
        {
            return
            [
                (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
                (HttpMethod.Head, "https://api.telegram.org", false)
            ];
        }
        if (g.Contains("twitter") || g.Contains("(x)"))
        {
            return
            [
                (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
                (HttpMethod.Head, "https://x.com/robots.txt", false)
            ];
        }

        // Manual / 汎用グループ
        return
        [
            (HttpMethod.Get, "http://www.gstatic.com/generate_204", true),
            (HttpMethod.Get, "https://cp.cloudflare.com/generate_204", false),
            (HttpMethod.Get, "http://captive.apple.com/hotspot-detect.html", false)
        ];
    }

    public async Task<MonitorProbeOutcome> ProbeNodeViaWorkerAsync(
        int workerSlot,
        HttpClient workerClient,
        string groupName,
        string localNodeName,
        int timeoutMs,
        double maxLatencyMs,
        CancellationToken ct)
    {
        string group = $"MON_GROUP_{workerSlot}";
        bool switched = await _mihomo.SwitchGroupNodeAsync(group, localNodeName, ct).ConfigureAwait(false);
        if (!switched)
            return new MonitorProbeOutcome("DEAD", null, 0);

        await Task.Delay(15, ct).ConfigureAwait(false);
        var endpoints = GetEndpointsForGroup(groupName);
        bool isServiceSpecific = !endpoints.Any(e => e.Url.Contains("cloudflare", StringComparison.OrdinalIgnoreCase));

        // 同一ノード上で複数エンドポイントを同時発射すると帯域・接続競合で遅延が膨張するため順次計測する
        var results = new (bool Success, double? LatencyMs)[endpoints.Count];
        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            results[i] = await ProbeSingleEndpointAsync(workerClient, ep.Method, ep.Url, timeoutMs, ct).ConfigureAwait(false);
        }

        double trafficMb = results.Length * 0.0025; // 約 2.5 KB / 拠点
        bool gstaticOk = results[0].Success;
        bool anyServiceOk = results.Skip(1).Any(r => r.Success);
        bool allFailed = results.All(r => !r.Success);

        if (allFailed)
            return new MonitorProbeOutcome("DEAD", null, trafficMb);

        if (isServiceSpecific && gstaticOk && !anyServiceOk)
            return new MonitorProbeOutcome("SERVICE_NG", results[0].LatencyMs, trafficMb);

        var okLatencies = results.Where(r => r.Success && r.LatencyMs.HasValue).Select(r => r.LatencyMs!.Value).ToList();
        // gstatic（軽量 HTTP 204）とサービス HTTPS の平均だと TLS オーバーヘッドが混ざるため、実測の代表値として最小値を採用
        double repMs = okLatencies.Count > 0 ? okLatencies.Min() : timeoutMs;

        string state = repMs > maxLatencyMs ? "HIGH_LATENCY" : "OK";
        return new MonitorProbeOutcome(state, Math.Round(repMs, 0), trafficMb);
    }

    private static async Task<(bool Success, double? LatencyMs)> ProbeSingleEndpointAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        int timeoutMs,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(method, url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            sw.Stop();
            int code = (int)resp.StatusCode;
            if (code is >= 200 and < 500)
                return (true, sw.Elapsed.TotalMilliseconds);
            return (false, null);
        }
        catch
        {
            return (false, null);
        }
    }

    public async Task<Dictionary<string, MonitorProbeOutcome>> BatchProbeNodesAsync(
        string groupName,
        IReadOnlyList<string> localNodes,
        int timeoutMs,
        double maxLatencyMs,
        int maxConcurrency,
        CancellationToken ct)
    {
        var results = new ConcurrentDictionary<string, MonitorProbeOutcome>(StringComparer.Ordinal);
        if (localNodes.Count == 0 || !_mihomo.IsRunning)
            return [with(results)];

        // 監視用バッチ計測も過剰並列による遅延膨張を防ぐため上限 8 に抑制
        int cappedMax = Math.Min(maxConcurrency, 8);
        int concurrency = Math.Clamp(Math.Min(cappedMax, localNodes.Count), 1, AutoMonitorMihomoService.MaxWorkers);
        var slots = new ConcurrentQueue<int>();
        var clients = new HttpClient[concurrency];
        string proxyHost = _mihomo.ProxyHost;
        for (int i = 0; i < concurrency; i++)
        {
            slots.Enqueue(i);
            clients[i] = CreateProxyClient(AutoMonitorMihomoService.WorkerBasePort + i, TimeSpan.FromMilliseconds(Math.Max(1500, timeoutMs + 500)), proxyHost);
        }

        using var sem = new SemaphoreSlim(concurrency);
        try
        {
            var tasks = localNodes.Select(node => Task.Run(async () =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                if (!slots.TryDequeue(out int slot))
                {
                    sem.Release();
                    return;
                }
                try
                {
                    var outcome = await ProbeNodeViaWorkerAsync(slot, clients[slot], groupName, node, timeoutMs, maxLatencyMs, ct).ConfigureAwait(false);
                    results[node] = outcome;
                }
                catch
                {
                    results[node] = new MonitorProbeOutcome("DEAD", null, 0.0025);
                }
                finally
                {
                    slots.Enqueue(slot);
                    sem.Release();
                }
            }, ct));

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }

        return new Dictionary<string, MonitorProbeOutcome>(results, StringComparer.Ordinal);
    }

    public async Task<MicroSpeedOutcome> MeasureMicroSpeedAsync(
        string localNodeName,
        string url,
        double maxMb,
        int timeoutSec,
        CancellationToken ct)
    {
        if (!_mihomo.IsRunning)
            return new MicroSpeedOutcome(false, null, 0, 0);

        if (!await _mihomo.SwitchGroupNodeAsync("MON_GROUP", localNodeName, ct))
            return new MicroSpeedOutcome(false, null, 0, 0);

        await Task.Delay(30, ct);

        long maxBytes = (long)(Math.Clamp(maxMb, 0.1, 10.0) * 1024 * 1024);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 1, 30)));

        var swTotal = Stopwatch.StartNew();
        long totalBytes = 0;
        double? latencyMs = null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await GetSerialClient().SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((int)resp.StatusCode is < 200 or >= 400)
                return new MicroSpeedOutcome(false, null, 0, 0);

            latencyMs = Math.Round(swTotal.Elapsed.TotalMilliseconds, 0);
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var swDl = Stopwatch.StartNew();
            byte[] buf = new byte[32768];

            while (totalBytes < maxBytes)
            {
                int read = await stream.ReadAsync(buf, cts.Token);
                if (read <= 0) break;
                totalBytes += read;
            }

            double sec = Math.Max(0.05, swDl.Elapsed.TotalSeconds);
            double mb = totalBytes / 1048576.0;
            double speed = mb / sec;
            return new MicroSpeedOutcome(totalBytes >= 4096, latencyMs, Math.Round(speed, 2), Math.Round(mb, 3));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && totalBytes >= 4096)
        {
            double sec = Math.Max(0.05, swTotal.Elapsed.TotalSeconds - (latencyMs ?? 0) / 1000.0);
            double mb = totalBytes / 1048576.0;
            return new MicroSpeedOutcome(true, latencyMs, Math.Round(mb / sec, 2), Math.Round(mb, 3));
        }
        catch
        {
            return new MicroSpeedOutcome(false, latencyMs, 0, totalBytes / 1048576.0);
        }
    }

    public async Task<string> CheckYouTubeRegionAsync(HttpClient client, int workerSlot, string localNode, int timeoutMs, CancellationToken ct)
    {
        if (!await _mihomo.SwitchGroupNodeAsync($"MON_GROUP_{workerSlot}", localNode, ct)) return "";
        await Task.Delay(25, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Max(4000, timeoutMs));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/premium");
            using var resp = await client.SendAsync(req, cts.Token);
            string html = await resp.Content.ReadAsStringAsync(cts.Token);
            var m = YtCountryRegex.Match(html);
            if (m.Success)
            {
                string code = m.Groups[1].Value.ToUpperInvariant();
                NodeRegionStore.UpdateRegion(localNode, code);
                return code;
            }
            if (html.Contains("YouTube Premium is not available", StringComparison.OrdinalIgnoreCase))
            {
                NodeRegionStore.UpdateRegion(localNode, "CN");
                return "CN";
            }
            return "";
        }
        catch
        {
            return "";
        }
    }

    public async Task<bool?> CheckAiUnlockAsync(HttpClient client, int workerSlot, string localNode, string url, int timeoutMs, CancellationToken ct)
    {
        if (!await _mihomo.SwitchGroupNodeAsync($"MON_GROUP_{workerSlot}", localNode, ct)) return null;
        await Task.Delay(25, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Max(4000, timeoutMs));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            int code = (int)resp.StatusCode;
            if (code is >= 200 and < 400)
            {
                string finalUri = resp.RequestMessage?.RequestUri?.ToString() ?? "";
                if (finalUri.Contains("country", StringComparison.OrdinalIgnoreCase)
                    || finalUri.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_serialClientLock)
        {
            _serialClient?.Dispose();
            _serialClient = null;
        }
    }
}

