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
public sealed class AutoMonitorProbeService : IDisposable
{
    private const string BrowserUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly Regex YtCountryRegex = new("\"countryCode\"\\s*:\\s*\"([A-Z]{2})\"", RegexOptions.Compiled);
    private static readonly HashSet<string> BlockedCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "CN", "CHN", "RU", "RUS", "BY", "BLR", "KP", "PRK", "IR", "IRN", "SY", "SYR", "CU", "CUB"
    };

    private readonly AutoMonitorMihomoService _mihomo;
    private readonly HttpClient _serialClient;

    public AutoMonitorProbeService(AutoMonitorMihomoService mihomo)
    {
        _mihomo = mihomo;
        _serialClient = CreateProxyClient(AutoMonitorMihomoService.SerialMixedPort, TimeSpan.FromSeconds(10));
    }

    private static HttpClient CreateProxyClient(int port, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUa);
        return client;
    }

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
        bool switched = await _mihomo.SwitchGroupNodeAsync(group, localNodeName, ct);
        if (!switched)
            return new MonitorProbeOutcome("DEAD", null, 0);

        await Task.Delay(25, ct);
        var endpoints = GetEndpointsForGroup(groupName);
        bool isServiceSpecific = !endpoints.Any(e => e.Url.Contains("cloudflare", StringComparison.OrdinalIgnoreCase));

        var tasks = endpoints.Select(ep => ProbeSingleEndpointAsync(workerClient, ep.Method, ep.Url, timeoutMs, ct)).ToArray();
        var results = await Task.WhenAll(tasks);

        double trafficMb = results.Length * 0.0025; // 約 2.5 KB / 拠点
        bool gstaticOk = results[0].Success;
        bool anyServiceOk = results.Skip(1).Any(r => r.Success);
        bool allFailed = results.All(r => !r.Success);

        if (allFailed)
            return new MonitorProbeOutcome("DEAD", null, trafficMb);

        if (isServiceSpecific && gstaticOk && !anyServiceOk)
            return new MonitorProbeOutcome("SERVICE_NG", results[0].LatencyMs, trafficMb);

        var okLatencies = results.Where(r => r.Success && r.LatencyMs.HasValue).Select(r => r.LatencyMs!.Value).ToList();
        double avgMs = okLatencies.Count > 0 ? okLatencies.Average() : timeoutMs;

        string state = avgMs > maxLatencyMs ? "HIGH_LATENCY" : "OK";
        return new MonitorProbeOutcome(state, Math.Round(avgMs, 0), trafficMb);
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
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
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
            return new Dictionary<string, MonitorProbeOutcome>(results);

        int concurrency = Math.Clamp(Math.Min(maxConcurrency, localNodes.Count), 1, AutoMonitorMihomoService.MaxWorkers);
        var slots = new ConcurrentQueue<int>();
        var clients = new HttpClient[concurrency];
        for (int i = 0; i < concurrency; i++)
        {
            slots.Enqueue(i);
            clients[i] = CreateProxyClient(AutoMonitorMihomoService.WorkerBasePort + i, TimeSpan.FromMilliseconds(Math.Max(1500, timeoutMs + 500)));
        }

        using var sem = new SemaphoreSlim(concurrency);
        try
        {
            var tasks = localNodes.Select(async node =>
            {
                await sem.WaitAsync(ct);
                if (!slots.TryDequeue(out int slot))
                {
                    sem.Release();
                    return;
                }
                try
                {
                    var outcome = await ProbeNodeViaWorkerAsync(slot, clients[slot], groupName, node, timeoutMs, maxLatencyMs, ct);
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
            });

            await Task.WhenAll(tasks);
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
            using var resp = await _serialClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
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
            if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
            if (html.Contains("YouTube Premium is not available", StringComparison.OrdinalIgnoreCase)) return "CN";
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
        _serialClient.Dispose();
    }
}

