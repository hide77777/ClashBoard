using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

public sealed record BurstMeasureResult(
    bool Ok,
    double AvgMbs,
    double PeakMbs,
    double TotalMb,
    double? TtfbMs,
    string IpVersion,
    string IpAddress,
    string Host,
    string ErrorText);

public sealed record DirectDownloadResult(
    bool Ok,
    double AvgMbs,
    double PeakMbs,
    double TotalMb,
    double LatencySec,
    double DownloadSec,
    string IpVersion,
    string IpAddress,
    string FinalHost,
    string ErrorText);

public sealed class SpeedTestService
{
    public const double DirectMaxTimeSeconds = 12.0;
    public const long GitHubMaxBytes = 5L * 1024 * 1024;
    public const long CloudflareMaxBytes = 3L * 1024 * 1024;

    private static readonly string[] TwitterImageUrls =
    [
        "https://pbs.twimg.com/media/HW8EzXvbsAI8r_o?format=png&name=4096x4096",
        "https://pbs.twimg.com/media/HW8EzXrbsAcohRR?format=png&name=4096x4096",
        "https://pbs.twimg.com/media/HYfzftub0AAtzUC?format=png&name=4096x4096"
    ];

    private static readonly string[] TwitterVideoUrls =
    [
        "https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/45000/48000/3840x2160/MosYI3ZbZzfdOyTd.m4s",
        "https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/48000/51000/3840x2160/ovdSqTKEC_68V5TT.m4s",
        "https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/24000/27000/3840x2160/OpsmOIAcdAVOsgZq.m4s"
    ];

    public static async Task<BurstMeasureResult> MeasureHttpBurstAsync(
        HttpClient proxyClient,
        HttpClient apiClient,
        string nodeName,
        string[] urls,
        long targetMaxBytes,
        double maxSampleSec,
        double warmupSec,
        double hardTimeoutSec,
        long minValidBytes,
        int monitorIntervalMs,
        long perStreamRangeBytes,
        string measureIpMode,
        int measureTimeoutMs,
        Action<double, double, double>? onProgress,
        CancellationToken ct)
    {
        using var hardCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hardCts.CancelAfter(TimeSpan.FromSeconds(hardTimeoutSec));
        using var burstCts = CancellationTokenSource.CreateLinkedTokenSource(hardCts.Token);

        var swTotal = Stopwatch.StartNew();
        long startTicks = 0;
        long totalBytes = 0;
        long warmupBytes = 0;
        int firstHttpError = 0;
        string detectedIpVer = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase) ? "IPv6" : "IPv4";
        string detectedIp = "-";
        string detectedHost = Uri.TryCreate(urls[0], UriKind.Absolute, out var u0) ? u0.Host : "-";
        Task<(string IpVersion, string IpAddress, string Host)>? ipTask = null;

        var workerTasks = urls.Select(async url =>
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (perStreamRangeBytes > 0)
                    req.Headers.Range = new RangeHeaderValue(0, perStreamRangeBytes - 1);

                using var resp = await proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, burstCts.Token);
                int code = (int)resp.StatusCode;
                if (code is < 200 or >= 300)
                {
                    Interlocked.CompareExchange(ref firstHttpError, code, 0);
                    return;
                }

                long nowTicks = Stopwatch.GetTimestamp();
                if (Interlocked.CompareExchange(ref startTicks, nowTicks, 0) == 0)
                {
                    string expectedHost = resp.RequestMessage?.RequestUri?.Host ?? detectedHost;
                    ipTask = NetworkProbeService.DetectTestedIpInfoAsync(
                        apiClient, nodeName, hardCts.Token, false, proxyClient, expectedHost, measureIpMode, measureTimeoutMs);
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(burstCts.Token);
                while (!burstCts.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buf, burstCts.Token);
                    if (n == 0) break;

                    long curTotal = Interlocked.Add(ref totalBytes, n);
                    double elapsedFromStart = Stopwatch.GetElapsedTime(Volatile.Read(ref startTicks)).TotalSeconds;
                    if (elapsedFromStart <= warmupSec)
                        Interlocked.Add(ref warmupBytes, n);

                    if (elapsedFromStart >= maxSampleSec || curTotal >= targetMaxBytes)
                    {
                        burstCts.Cancel();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch
            {
                if (!ct.IsCancellationRequested && !burstCts.IsCancellationRequested)
                    Interlocked.CompareExchange(ref firstHttpError, -1, 0);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }).ToArray();

        double peak = 0;
        long lastBytes = 0;
        double lastElapsed = 0;

        var uiContext = SynchronizationContext.Current;
        int monitorActive = 1;
        var monitorTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(100, monitorIntervalMs)));
            try
            {
                while (await timer.WaitForNextTickAsync(burstCts.Token))
                {
                    long st = Volatile.Read(ref startTicks);
                    if (st == 0) continue;

                    double curSec = Stopwatch.GetElapsedTime(st).TotalSeconds;
                    long curBytes = Interlocked.Read(ref totalBytes);
                    double dt = curSec - lastElapsed;
                    if (dt >= 0.05)
                    {
                        double intervalMbs = ((curBytes - lastBytes) / 1048576.0) / dt;
                        if (intervalMbs > peak) peak = intervalMbs;
                        lastBytes = curBytes;
                        lastElapsed = curSec;
                    }

                    if (curSec > 0.05 && curBytes > 0)
                    {
                        long wBytes = Interlocked.Read(ref warmupBytes);
                        double curAvg = (curSec > warmupSec + 0.12 && curBytes > wBytes)
                            ? ((curBytes - wBytes) / 1048576.0) / (curSec - warmupSec)
                            : (curBytes / 1048576.0) / curSec;
                        if (curAvg > peak) peak = curAvg;
                        if (onProgress is not null)
                        {
                            double rAvg = Math.Round(curAvg, 2);
                            double rPeak = Math.Round(peak, 2);
                            double rMb = Math.Round(curBytes / 1048576.0, 2);
                            if (uiContext is not null)
                            {
                                uiContext.Post(_ =>
                                {
                                    if (Volatile.Read(ref monitorActive) == 1)
                                        onProgress(rAvg, rPeak, rMb);
                                }, null);
                            }
                            else
                            {
                                onProgress(rAvg, rPeak, rMb);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        await Task.WhenAll(workerTasks);
        Volatile.Write(ref monitorActive, 0);
        burstCts.Cancel();
        await monitorTask;

        ct.ThrowIfCancellationRequested();

        if (ipTask is not null)
        {
            try
            {
                var (IpVersion, IpAddress, Host) = await ipTask;
                detectedIpVer = IpVersion;
                detectedIp = IpAddress;
                detectedHost = Host;
            }
            catch { }
        }

        long finalBytes = Interlocked.Read(ref totalBytes);
        long stFinal = Volatile.Read(ref startTicks);
        if (stFinal > 0 && finalBytes > minValidBytes)
        {
            double dlSec = Math.Max(Stopwatch.GetElapsedTime(stFinal).TotalSeconds, 0.05);
            double totalWallSec = swTotal.Elapsed.TotalSeconds;
            double calcTtfb = Math.Round(Math.Max(0, (totalWallSec - dlSec) * 1000.0), 0);

            long wBytes = Interlocked.Read(ref warmupBytes);
            double avgMbs = (dlSec > warmupSec + 0.12 && finalBytes > wBytes)
                ? ((finalBytes - wBytes) / 1048576.0) / (dlSec - warmupSec)
                : (finalBytes / 1048576.0) / dlSec;

            double avgOut = Math.Round(avgMbs, 2);
            double peakOut = Math.Round(Math.Max(peak, avgOut), 2);
            double totalMb = Math.Round(finalBytes / 1048576.0, 2);

            return new BurstMeasureResult(true, avgOut, peakOut, totalMb, calcTtfb, detectedIpVer, detectedIp, detectedHost, "");
        }

        string err = firstHttpError > 0
            ? $"HTTP {firstHttpError}"
            : LocalizationService.Instance.Get("Detail_ConnTimeout");
        return new BurstMeasureResult(false, 0, 0, 0, null, detectedIpVer, detectedIp, detectedHost, err);
    }

    public static string AppendOrReplaceQueryParam(string url, string key, string value)
    {
        int qIdx = url.IndexOf('?');
        if (qIdx < 0)
            return $"{url}?{key}={value}";

        string basePart = url[..qIdx];
        string queryPart = url[(qIdx + 1)..];
        string[] parts = queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var updated = new List<string>(parts.Length + 1);
        bool replaced = false;
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            string k = eq >= 0 ? part[..eq] : part;
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                if (!replaced)
                {
                    updated.Add($"{key}={value}");
                    replaced = true;
                }
                continue;
            }
            updated.Add(part);
        }
        if (!replaced)
            updated.Add($"{key}={value}");

        return $"{basePart}?{string.Join("&", updated)}";
    }

    public static async Task<DirectDownloadResult> MeasureDirectDownloadAsync(
        HttpClient speedClient,
        HttpClient apiClient,
        string nodeName,
        string url,
        long maxBytes,
        string measureIpMode,
        int measureTimeoutMs,
        int monitorIntervalMs,
        Action<double, double, double>? onProgress,
        CancellationToken ct,
        string? userAgentOverride = null)
    {
        var loc = LocalizationService.Instance;
        using var ttfbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ttfbCts.CancelAfter(Math.Max(500, measureTimeoutMs));

        var sw = Stopwatch.StartNew();
        try
        {
            HttpRequestMessage BuildDownloadRequest(string targetUrl, long rangeMaxBytes)
            {
                bool isGoogleVideo = targetUrl.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase);
                string reqUrl = targetUrl;
                if (isGoogleVideo && rangeMaxBytes > 0
                    && !targetUrl.Contains("range=", StringComparison.OrdinalIgnoreCase))
                {
                    // YouTube CDN は HTTP Range ヘッダよりクエリパラメータ range= の方が安定
                    reqUrl = AppendOrReplaceQueryParam(targetUrl, "range", $"0-{rangeMaxBytes - 1}");
                }

                var r = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                if (!isGoogleVideo && rangeMaxBytes > 0)
                    r.Headers.Range = new RangeHeaderValue(0, rangeMaxBytes - 1);
                if (isGoogleVideo)
                {
                    r.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
                    r.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");
                }
                if (!string.IsNullOrWhiteSpace(userAgentOverride))
                {
                    r.Headers.UserAgent.Clear();
                    r.Headers.TryAddWithoutValidation("User-Agent", userAgentOverride);
                }
                return r;
            }

            string effectiveUrl = url;
            HttpResponseMessage resp;
            using (var req = BuildDownloadRequest(effectiveUrl, maxBytes))
            {
                resp = await speedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ttfbCts.Token);
            }

            // YouTube ALR (text/plain リダイレクト URL 本文) が返った場合は 1 回自動追従する
            if (resp.IsSuccessStatusCode
                && string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase)
                && effectiveUrl.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
            {
                string redirectBody = (await resp.Content.ReadAsStringAsync(ttfbCts.Token)).Trim();
                resp.Dispose();
                if (redirectBody.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || redirectBody.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    effectiveUrl = redirectBody;
                    using var req2 = BuildDownloadRequest(effectiveUrl, maxBytes);
                    resp = await speedClient.SendAsync(req2, HttpCompletionOption.ResponseHeadersRead, ttfbCts.Token);
                }
                else
                {
                    return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", "YouTube ALR redirect empty");
                }
            }

            using var respScope = resp;
            int code = (int)resp.StatusCode;
            if (code is not (200 or 206))
            {
                return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", $"HTTP {code}");
            }

            string respMediaType = resp.Content.Headers.ContentType?.MediaType ?? "-";
            double latencySec = sw.Elapsed.TotalSeconds;
            string finalHost = resp.RequestMessage?.RequestUri?.Host ?? NetworkProbeService.ExtractPureHost(effectiveUrl);

            using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dlCts.CancelAfter(TimeSpan.FromSeconds(DirectMaxTimeSeconds));

            var ipTask = NetworkProbeService.DetectTestedIpInfoAsync(
                apiClient, nodeName, dlCts.Token, false, speedClient, finalHost, measureIpMode, measureTimeoutMs);

            long totalBytes = 0;
            double peak = 0;
            long lastSampleBytes = 0;
            bool dlTimedOut = false;
            var swDl = Stopwatch.StartNew();
            var swSample = Stopwatch.StartNew();
            var swUi = Stopwatch.StartNew();
            double uiIntervalSec = Math.Max(0.1, monitorIntervalMs / 1000.0);

            byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(dlCts.Token);
                while (totalBytes < maxBytes)
                {
                    int n = await stream.ReadAsync(buf, dlCts.Token);
                    if (n == 0) break;
                    totalBytes += n;

                    if (swSample.Elapsed.TotalSeconds >= 0.2)
                    {
                        double sample = ((totalBytes - lastSampleBytes) / 1048576.0) / swSample.Elapsed.TotalSeconds;
                        if (sample > peak) peak = sample;
                        lastSampleBytes = totalBytes;
                        swSample.Restart();
                    }

                    if (swUi.Elapsed.TotalSeconds >= uiIntervalSec)
                    {
                        double curSec = Math.Max(0.05, swDl.Elapsed.TotalSeconds);
                        double curAvg = (totalBytes / 1048576.0) / curSec;
                        onProgress?.Invoke(Math.Round(curAvg, 2), Math.Round(Math.Max(peak, curAvg), 2), Math.Round(totalBytes / 1048576.0, 1));
                        swUi.Restart();
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 12秒上限到達は正常終了扱い（100KB超えていれば成功）
                dlTimedOut = true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            ct.ThrowIfCancellationRequested();

            string ipVer = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase) ? "IPv6" : "IPv4";
            string ipAddr = "-";
            try
            {
                var (IpVersion, IpAddress, Host) = await ipTask;
                ipVer = IpVersion;
                ipAddr = IpAddress;
                finalHost = Host;
            }
            catch { }

            if (totalBytes > 102400)
            {
                double dlSec = Math.Max(swDl.Elapsed.TotalSeconds, 0.05);
                double avg = Math.Round((totalBytes / dlSec) / 1048576.0, 2);
                double peakOut = Math.Round(Math.Max(peak, avg), 2);
                double totalMb = Math.Round(totalBytes / 1048576.0, 1);
                return new DirectDownloadResult(true, avg, peakOut, totalMb, Math.Round(latencySec, 3), Math.Round(dlSec, 2), ipVer, ipAddr, finalHost, "");
            }

            string errDetail = dlTimedOut
                ? loc.Get("Detail_DirectTimeout")
                : $"データ不足 ({totalBytes}B / HTTP {code} / {respMediaType})";
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, ipVer, ipAddr, finalHost, errDetail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", loc.Get("Detail_DirectTimeout"));
        }
        catch (Exception ex)
        {
            string msg = ex.InnerException?.Message ?? ex.Message;
            if (msg.Length > 80) msg = msg[..80];
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", string.IsNullOrWhiteSpace(msg) ? loc.Get("Detail_DirectTimeout") : msg);
        }
    }

    /// <summary>WebView2 で捕捉した YouTube SABR (POST + Protobuf) リクエストを並列バースト再生して実効速度を計測する</summary>
    public static async Task<DirectDownloadResult> MeasureYouTubeSabrPostBurstAsync(
        HttpClient speedClient,
        HttpClient apiClient,
        string nodeName,
        YouTubeCapturedRequest captured,
        long maxBytes,
        double maxDurationSec,
        string measureIpMode,
        int measureTimeoutMs,
        int monitorIntervalMs,
        Action<double, double, double>? onProgress,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        if (captured.PostBody is not { Length: > 0 })
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", "SABR POST body empty");

        string contentType = string.IsNullOrWhiteSpace(captured.ContentType)
            ? "application/x-protobuf"
            : captured.ContentType;

        HttpRequestMessage BuildSabrPostRequest(string targetUrl)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, targetUrl);
            var body = new ByteArrayContent(captured.PostBody);
            body.Headers.TryAddWithoutValidation("Content-Type", contentType);
            r.Content = body;
            r.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
            r.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");
            if (!string.IsNullOrWhiteSpace(captured.UserAgent))
            {
                r.Headers.UserAgent.Clear();
                r.Headers.TryAddWithoutValidation("User-Agent", captured.UserAgent);
            }
            return r;
        }

        async Task<(HttpResponseMessage? Resp, string EffectiveUrl, int StatusCode, string Error)> SendOnePostAsync(
            string baseUrl, int rnSeq, CancellationToken token)
        {
            string reqUrl = AppendOrReplaceQueryParam(baseUrl, "rn", rnSeq.ToString(System.Globalization.CultureInfo.InvariantCulture));
            HttpResponseMessage resp;
            using (var req = BuildSabrPostRequest(reqUrl))
            {
                resp = await speedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            }

            // ALR (text/plain リダイレクト URL) が返った場合は 1 回追従
            if (resp.IsSuccessStatusCode
                && string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase))
            {
                string redirectBody = (await resp.Content.ReadAsStringAsync(token)).Trim();
                resp.Dispose();
                if (redirectBody.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || redirectBody.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    using var req2 = BuildSabrPostRequest(redirectBody);
                    resp = await speedClient.SendAsync(req2, HttpCompletionOption.ResponseHeadersRead, token);
                    int code2 = (int)resp.StatusCode;
                    if (code2 is not (200 or 206))
                    {
                        resp.Dispose();
                        return (null, redirectBody, code2, $"HTTP {code2}");
                    }
                    return (resp, redirectBody, code2, "");
                }
                return (null, reqUrl, 200, "SABR ALR redirect empty");
            }

            int code = (int)resp.StatusCode;
            if (code is not (200 or 206))
            {
                resp.Dispose();
                return (null, reqUrl, code, $"HTTP {code}");
            }
            return (resp, reqUrl, code, "");
        }

        using var ttfbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ttfbCts.CancelAfter(Math.Max(1000, measureTimeoutMs));

        var swTtfb = Stopwatch.StartNew();
        int rnCounter = 100;
        HttpResponseMessage? firstResp = null;
        string effectiveBaseUrl = captured.Url;

        try
        {
            var (resp1, effUrl1, _, err1) = await SendOnePostAsync(effectiveBaseUrl, Interlocked.Increment(ref rnCounter), ttfbCts.Token);
            if (resp1 is null)
                return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", string.IsNullOrWhiteSpace(err1) ? "SABR POST 失敗" : err1);

            firstResp = resp1;
            effectiveBaseUrl = effUrl1;
            double latencySec = swTtfb.Elapsed.TotalSeconds;
            string finalHost = firstResp.RequestMessage?.RequestUri?.Host ?? NetworkProbeService.ExtractPureHost(effectiveBaseUrl);

            using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dlCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(2.0, maxDurationSec) + 1.5));

            var ipTask = NetworkProbeService.DetectTestedIpInfoAsync(
                apiClient, nodeName, dlCts.Token, false, speedClient, finalHost, measureIpMode, measureTimeoutMs);

            long totalBytes = 0;
            long lastSampleBytes = 0;
            double peak = 0;
            int firstHttpErr = 0;
            var swDl = Stopwatch.StartNew();
            var swSample = Stopwatch.StartNew();
            var swUi = Stopwatch.StartNew();
            double uiIntervalSec = Math.Max(0.1, monitorIntervalMs / 1000.0);
            object metricsLock = new();

            void RecordBytes(int n)
            {
                long curTotal = Interlocked.Add(ref totalBytes, n);
                lock (metricsLock)
                {
                    if (swSample.Elapsed.TotalSeconds >= 0.2)
                    {
                        double sample = ((curTotal - lastSampleBytes) / 1048576.0) / swSample.Elapsed.TotalSeconds;
                        if (sample > peak) peak = sample;
                        lastSampleBytes = curTotal;
                        swSample.Restart();
                    }

                    if (swUi.Elapsed.TotalSeconds >= uiIntervalSec)
                    {
                        double curSec = Math.Max(0.05, swDl.Elapsed.TotalSeconds);
                        double curAvg = (curTotal / 1048576.0) / curSec;
                        onProgress?.Invoke(Math.Round(curAvg, 2), Math.Round(Math.Max(peak, curAvg), 2), Math.Round(curTotal / 1048576.0, 1));
                        swUi.Restart();
                    }
                }

                if (curTotal >= maxBytes || swDl.Elapsed.TotalSeconds >= maxDurationSec)
                {
                    try { dlCts.Cancel(); } catch { }
                }
            }

            async Task DrainResponseAsync(HttpResponseMessage resp, CancellationToken token)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(token);
                    while (!token.IsCancellationRequested)
                    {
                        int n = await stream.ReadAsync(buf, token);
                        if (n == 0) break;
                        RecordBytes(n);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }

            async Task RunWorkerAsync(HttpResponseMessage? initialResp)
            {
                try
                {
                    if (initialResp is not null)
                    {
                        using (initialResp)
                        {
                            await DrainResponseAsync(initialResp, dlCts.Token);
                        }
                    }

                    int consecutiveEmpty = 0;
                    for (int iter = 0; iter < 12 && !dlCts.IsCancellationRequested; iter++)
                    {
                        if (Volatile.Read(ref totalBytes) >= maxBytes || swDl.Elapsed.TotalSeconds >= maxDurationSec)
                            break;

                        long before = Volatile.Read(ref totalBytes);
                        var (resp, _, code, _) = await SendOnePostAsync(effectiveBaseUrl, Interlocked.Increment(ref rnCounter), dlCts.Token);
                        if (resp is null)
                        {
                            if (code > 0) Interlocked.CompareExchange(ref firstHttpErr, code, 0);
                            break;
                        }

                        using (resp)
                        {
                            await DrainResponseAsync(resp, dlCts.Token);
                        }

                        if (Volatile.Read(ref totalBytes) - before < 4096)
                        {
                            if (++consecutiveEmpty >= 2) break;
                        }
                        else
                        {
                            consecutiveEmpty = 0;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
            }

            // 初回レスポンスを読みつつ追加 2 ワーカー（計 3 並列）で SABR バースト計測
            var w0 = RunWorkerAsync(firstResp);
            firstResp = null;
            var w1 = RunWorkerAsync(null);
            var w2 = RunWorkerAsync(null);
            await Task.WhenAll(w0, w1, w2);

            ct.ThrowIfCancellationRequested();

            string ipVer = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase) ? "IPv6" : "IPv4";
            string ipAddr = "-";
            try
            {
                var (IpVersion, IpAddress, Host) = await ipTask;
                ipVer = IpVersion;
                ipAddr = IpAddress;
                finalHost = Host;
            }
            catch { }

            long finalBytes = Volatile.Read(ref totalBytes);
            if (finalBytes > 102400)
            {
                double dlSec = Math.Max(swDl.Elapsed.TotalSeconds, 0.05);
                double avg = Math.Round((finalBytes / dlSec) / 1048576.0, 2);
                double peakOut = Math.Round(Math.Max(peak, avg), 2);
                double totalMb = Math.Round(finalBytes / 1048576.0, 1);
                return new DirectDownloadResult(true, avg, peakOut, totalMb, Math.Round(latencySec, 3), Math.Round(dlSec, 2), ipVer, ipAddr, finalHost, "");
            }

            string errMsg = firstHttpErr > 0
                ? $"SABR HTTP {firstHttpErr} ({finalBytes}B)"
                : $"SABR データ不足 ({finalBytes}B)";
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, ipVer, ipAddr, finalHost, errMsg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            firstResp?.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            firstResp?.Dispose();
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", loc.Get("Detail_DirectTimeout"));
        }
        catch (Exception ex)
        {
            firstResp?.Dispose();
            string msg = ex.InnerException?.Message ?? ex.Message;
            if (msg.Length > 80) msg = msg[..80];
            return new DirectDownloadResult(false, 0, 0, 0, 0, 0, "-", "-", "-", string.IsNullOrWhiteSpace(msg) ? loc.Get("Detail_DirectTimeout") : msg);
        }
    }

    public static async Task MeasureGoogleSpeedAsync(
        MeasureResult row,
        HttpClient speedClient,
        HttpClient apiClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        int monitorIntervalMs,
        Action onUiUpdate,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string targetUrl = string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Trim().TrimEnd('/').Equals("https://www.google.com", StringComparison.OrdinalIgnoreCase)
            ? "https://dl.google.com/chrome/install/ChromeStandaloneSetup64.exe"
            : rawUrl.Trim();

        string[] urls = [targetUrl, targetUrl, targetUrl];
        var res = await MeasureHttpBurstAsync(
            speedClient, apiClient, row.Node, urls,
            targetMaxBytes: 10L * 1024 * 1024,
            maxSampleSec: 3.0,
            warmupSec: 0.45,
            hardTimeoutSec: 8.0,
            minValidBytes: 65536,
            monitorIntervalMs: monitorIntervalMs,
            perStreamRangeBytes: 4L * 1024 * 1024,
            measureIpMode: measureIpMode,
            measureTimeoutMs: measureTimeoutMs,
            onProgress: (avg, peak, mb) =>
            {
                row.AvgSpeed = avg;
                row.PeakSpeed = peak;
                row.TotalMb = mb;
                onUiUpdate();
            },
            ct: ct);

        if (!res.Ok)
        {
            row.Status = "DEAD";
            row.AvgSpeed = null;
            row.PeakSpeed = null;
            row.TotalMb = null;
            row.Detail = res.ErrorText;
            return;
        }

        row.Status = "OK";
        row.AvgSpeed = res.AvgMbs;
        row.PeakSpeed = res.PeakMbs;
        row.TotalMb = res.TotalMb;

        if (res.IpVersion == "IPv6")
        {
            row.Ipv6 = res.IpAddress;
            row.Ipv6Host = res.Host;
            row.Ipv6LatencyMs = res.TtfbMs;
        }
        else
        {
            row.Ipv4 = res.IpAddress;
            row.Ipv4Host = res.Host;
            row.Ipv4LatencyMs = res.TtfbMs;
        }

        double dlSec = res.AvgMbs > 0 ? res.TotalMb / res.AvgMbs : 0;
        string trafficText = RegionMatcher.FormatDetailTraffic(res.TotalMb, row.Node, loc.Get("Detail_TrafficWithActualFmt"));
        row.Detail = loc.Format("Detail_GoogleSpeedFmt", res.TtfbMs ?? 0, dlSec, trafficText);
    }

    public static async Task MeasureDirectModeAsync(
        MeasureResult row,
        string modeTag,
        HttpClient speedClient,
        HttpClient apiClient,
        string? rawUrl,
        string measureIpMode,
        int measureTimeoutMs,
        int monitorIntervalMs,
        Action onUiUpdate,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        string url = rawUrl?.Trim() ?? "";
        long maxBytes = modeTag == "GITHUB" ? GitHubMaxBytes : CloudflareMaxBytes;

        if (modeTag == "GITHUB" && url.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headCts.CancelAfter(Math.Max(1500, measureTimeoutMs));
                using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
                using var headResp = await speedClient.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
                if (headResp.RequestMessage?.RequestUri is { } redirected)
                    url = redirected.ToString();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* HEAD 失敗は無視 */ }
        }

        var res = await MeasureDirectDownloadAsync(
            speedClient, apiClient, row.Node, url, maxBytes, measureIpMode, measureTimeoutMs, monitorIntervalMs,
            (avg, peak, mb) =>
            {
                row.AvgSpeed = avg;
                row.PeakSpeed = peak;
                row.TotalMb = mb;
                onUiUpdate();
            },
            ct);

        if (!res.Ok)
        {
            row.Status = "DEAD";
            row.AvgSpeed = null;
            row.PeakSpeed = null;
            row.TotalMb = null;
            row.Detail = res.ErrorText;
            return;
        }

        row.Status = "OK";
        row.AvgSpeed = res.AvgMbs;
        row.PeakSpeed = res.PeakMbs;
        row.TotalMb = res.TotalMb;

        double ms = Math.Round(res.LatencySec * 1000.0, 0);
        if (res.IpVersion == "IPv6")
        {
            row.Ipv6 = res.IpAddress;
            row.Ipv6Host = res.FinalHost;
            row.Ipv6LatencyMs = ms;
        }
        else
        {
            row.Ipv4 = res.IpAddress;
            row.Ipv4Host = res.FinalHost;
            row.Ipv4LatencyMs = ms;
        }

        string baseDetail = $"[{res.IpVersion}] TTFB {res.LatencySec:F2}s / DL {res.DownloadSec:F2}s";
        double mult = row.TrafficMultiplier;
        if (RegionMatcher.HasNonUnitMultiplier(mult))
        {
            string tInfo = RegionMatcher.FormatDetailTraffic(res.TotalMb, row.Node, loc.Get("Detail_TrafficWithActualFmt"));
            row.Detail = $"{baseDetail} ({tInfo})";
        }
        else
        {
            row.Detail = baseDetail;
        }
    }

    public static async Task MeasureTwitterThreeTierAsync(
        MeasureResult siteRow,
        MeasureResult imgRow,
        MeasureResult vidRow,
        HttpClient checkClient,
        HttpClient speedClient,
        HttpClient apiClient,
        string? rawUrl,
        int measureTimeoutMs,
        int monitorIntervalMs,
        Action<string> setStageText,
        Action onUiUpdate,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;

        // 1. サイト段 (x.com/robots.txt)
        setStageText(loc.Get("Stage_TwConnecting"));
        siteRow.Status = loc.Get("Status_Measuring");
        onUiUpdate();

        bool siteOk = false;
        try
        {
            using var siteCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            siteCts.CancelAfter(Math.Max(500, measureTimeoutMs));
            var dohTask = NetworkProbeService.ResolveHostIpsViaProxyAsync(checkClient, "x.com", siteRow.Node, "IPV4", measureTimeoutMs, siteCts.Token);

            var sw = Stopwatch.StartNew();
            using var resp = await checkClient.GetAsync("https://x.com/robots.txt", HttpCompletionOption.ResponseHeadersRead, siteCts.Token);
            double ttfbMs = Math.Round(sw.Elapsed.TotalMilliseconds, 0);
            int code = (int)resp.StatusCode;
            var (v4, _) = await dohTask;

            siteRow.Ipv4 = v4;
            siteRow.Ipv4Host = "x.com";
            siteRow.Ipv4LatencyMs = ttfbMs;

            if (code is >= 200 and < 400)
            {
                var swDl = Stopwatch.StartNew();
                long total = 0;
                byte[] buf = new byte[4096];
                await using var stream = await resp.Content.ReadAsStreamAsync(siteCts.Token);
                while (true)
                {
                    int n = await stream.ReadAsync(buf, siteCts.Token);
                    if (n == 0) break;
                    total += n;
                }
                double dlSec = Math.Max(swDl.Elapsed.TotalSeconds, 0.01);
                double avg = Math.Round((total / 1048576.0) / dlSec, 2);

                siteOk = true;
                siteRow.Status = "OK";
                siteRow.AvgSpeed = avg;
                siteRow.PeakSpeed = avg;
                siteRow.TotalMb = Math.Round(total / 1048576.0, 2);
                siteRow.Detail = loc.Format("Detail_TwSiteOkFmt", code, ttfbMs);
            }
            else
            {
                siteRow.Status = "NG";
                siteRow.Detail = loc.Format("Detail_TwSiteNgFmt", code);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            siteRow.Status = "DEAD";
            siteRow.Detail = loc.Get("Detail_ConnTimeout");
        }

        // 2. 画像 CDN 段
        setStageText(loc.Get("Stage_TwMeasuringImg"));
        imgRow.Status = loc.Get("Status_Measuring");
        onUiUpdate();

        var imgRes = await MeasureHttpBurstAsync(
            speedClient, apiClient, siteRow.Node, TwitterImageUrls,
            targetMaxBytes: 4L * 1024 * 1024,
            maxSampleSec: 1.3,
            warmupSec: 0.25,
            hardTimeoutSec: 3.5,
            minValidBytes: 1024,
            monitorIntervalMs: monitorIntervalMs,
            perStreamRangeBytes: 2L * 1024 * 1024,
            measureIpMode: "IPV4",
            measureTimeoutMs: measureTimeoutMs,
            onProgress: (avg, peak, mb) =>
            {
                imgRow.AvgSpeed = avg;
                imgRow.PeakSpeed = peak;
                imgRow.TotalMb = mb;
                onUiUpdate();
            },
            ct: ct);

        if (imgRes.Ok)
        {
            imgRow.Status = "OK";
            imgRow.AvgSpeed = imgRes.AvgMbs;
            imgRow.PeakSpeed = imgRes.PeakMbs;
            imgRow.TotalMb = imgRes.TotalMb;
            imgRow.Ipv4 = imgRes.IpAddress;
            imgRow.Ipv4Host = imgRes.Host;
            imgRow.Ipv4LatencyMs = imgRes.TtfbMs;
            double dlSec = imgRes.AvgMbs > 0 ? imgRes.TotalMb / imgRes.AvgMbs : 0;
            imgRow.Detail = loc.Format("Detail_TwImgOkFmt", imgRes.TtfbMs ?? 0, dlSec);
        }
        else
        {
            imgRow.Status = "DEAD";
            imgRow.AvgSpeed = null;
            imgRow.PeakSpeed = null;
            imgRow.TotalMb = null;
            imgRow.Detail = imgRes.ErrorText;
        }

        // 3. 動画 CDN 段
        setStageText(loc.Get("Stage_TwMeasuringVid"));
        vidRow.Status = loc.Get("Status_Measuring");
        onUiUpdate();

        string[] vidUrls = (!string.IsNullOrWhiteSpace(rawUrl) && rawUrl.Contains("video.twimg.com", StringComparison.OrdinalIgnoreCase))
            ? [rawUrl.Trim(), rawUrl.Trim(), rawUrl.Trim()]
            : TwitterVideoUrls;

        var vidRes = await MeasureHttpBurstAsync(
            speedClient, apiClient, siteRow.Node, vidUrls,
            targetMaxBytes: 6L * 1024 * 1024,
            maxSampleSec: 1.5,
            warmupSec: 0.30,
            hardTimeoutSec: 3.5,
            minValidBytes: 1024,
            monitorIntervalMs: monitorIntervalMs,
            perStreamRangeBytes: 3L * 1024 * 1024,
            measureIpMode: "IPV4",
            measureTimeoutMs: measureTimeoutMs,
            onProgress: (avg, peak, mb) =>
            {
                vidRow.AvgSpeed = avg;
                vidRow.PeakSpeed = peak;
                vidRow.TotalMb = mb;
                onUiUpdate();
            },
            ct: ct);

        if (vidRes.Ok)
        {
            vidRow.Status = "OK";
            vidRow.AvgSpeed = vidRes.AvgMbs;
            vidRow.PeakSpeed = vidRes.PeakMbs;
            vidRow.TotalMb = vidRes.TotalMb;
            vidRow.Ipv4 = vidRes.IpAddress;
            vidRow.Ipv4Host = vidRes.Host;
            vidRow.Ipv4LatencyMs = vidRes.TtfbMs;
            double dlSec = vidRes.AvgMbs > 0 ? vidRes.TotalMb / vidRes.AvgMbs : 0;
            vidRow.Detail = loc.Format("Detail_TwVidOkFmt", vidRes.TtfbMs ?? 0, dlSec);
        }
        else
        {
            vidRow.Status = "DEAD";
            vidRow.AvgSpeed = null;
            vidRow.PeakSpeed = null;
            vidRow.TotalMb = null;
            vidRow.Detail = vidRes.ErrorText;
        }

        if (!siteOk && (imgRes.Ok || vidRes.Ok))
        {
            siteRow.Status = "OK";
        }
        onUiUpdate();
    }
}