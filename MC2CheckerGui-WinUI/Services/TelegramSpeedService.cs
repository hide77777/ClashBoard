using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;
using TL;
using WTelegram;

namespace MC2CheckerGui.Services;

public sealed partial class TelegramSpeedService
{
    public const long TargetMaxBytes = 10L * 1024 * 1024;
    public const double MaxDownloadSeconds = 12.0;
    public const int FilePartSize = 512 * 1024;
    public const int ParallelChunkWorkers = 4;
    public const double PeakWindowSeconds = 1.0;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"t\.me/([A-Za-z0-9_]+)/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex RxTelegramUrl();

    private sealed class BurstCompletedException : Exception;

    private sealed class BurstSpeedTracker
    {
        private readonly Lock _lock = new();
        private readonly Queue<(double Sec, long Bytes)> _window = new();
        private long _startTicks;
        private long _totalBytes;
        private double _peakMbs;

        public bool HasStarted => Volatile.Read(ref _startTicks) != 0;
        public long TotalBytes => Interlocked.Read(ref _totalBytes);

        public double ElapsedSeconds
        {
            get
            {
                long st = Volatile.Read(ref _startTicks);
                return st == 0 ? 0 : Stopwatch.GetElapsedTime(st).TotalSeconds;
            }
        }

        public void RecordBytes(int count)
        {
            if (count <= 0) return;
            long nowTicks = Stopwatch.GetTimestamp();
            Interlocked.CompareExchange(ref _startTicks, nowTicks, 0);
            long total = Interlocked.Add(ref _totalBytes, count);
            double elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref _startTicks), nowTicks).TotalSeconds;

            lock (_lock)
            {
                _window.Enqueue((elapsed, total));
                while (_window.Count > 2 && elapsed - _window.Peek().Sec > PeakWindowSeconds)
                    _window.Dequeue();

                if (_window.Count >= 2)
                {
                    var (Sec, Bytes) = _window.Peek();
                    double dt = elapsed - Sec;
                    if (dt >= 0.35)
                    {
                        double winMbs = ((total - Bytes) / 1048576.0) / dt;
                        if (winMbs > _peakMbs) _peakMbs = winMbs;
                    }
                }
            }
        }

        public (double AvgMbs, double PeakMbs, double TotalMb) GetSnapshot()
        {
            long total = TotalBytes;
            double elapsed = ElapsedSeconds;
            double avg = elapsed > 0.1 ? Math.Round((total / 1048576.0) / elapsed, 2) : 0;
            double peak;
            lock (_lock)
            {
                if (avg > _peakMbs) _peakMbs = avg;
                peak = Math.Round(_peakMbs, 2);
            }
            return (avg, peak, Math.Round(total / 1048576.0, 2));
        }
    }

    private sealed class BurstMeasureStream(BurstSpeedTracker tracker, CancellationToken ct) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => tracker.TotalBytes;
        public override long Position { get => tracker.TotalBytes; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            tracker.RecordBytes(count);
            if (tracker.TotalBytes >= TargetMaxBytes || tracker.ElapsedSeconds >= MaxDownloadSeconds)
                throw new BurstCompletedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            tracker.RecordBytes(buffer.Length);
            if (tracker.TotalBytes >= TargetMaxBytes || tracker.ElapsedSeconds >= MaxDownloadSeconds)
                throw new BurstCompletedException();
            return ValueTask.CompletedTask;
        }
    }

    public static TelegramConfig? LoadTelegramConfig()
    {
        try
        {
            if (!File.Exists(AppPaths.TgConfigFile)) return null;
            string json = File.ReadAllText(AppPaths.TgConfigFile, Utf8NoBom);
            var cfg = JsonSerializer.Deserialize(json, AppJsonContext.Compact.TelegramConfig);
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.ApiId) || string.IsNullOrWhiteSpace(cfg.ApiHash) || string.IsNullOrWhiteSpace(cfg.Phone))
                return null;
            return cfg;
        }
        catch { return null; }
    }

    public static void SaveTelegramConfig(TelegramConfig cfg)
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string json = JsonSerializer.Serialize(cfg, AppJsonContext.Indented.TelegramConfig);
        File.WriteAllText(AppPaths.TgConfigFile, json, Utf8NoBom);
    }

    public static int InferTelegramDcFromIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return 0;
        string s = ip.Trim();

        // 評価順厳守（DC4 の 149.154.167.9 を DC2 の 149.154.167. より先に判定）
        if (s.StartsWith("91.108.56.", StringComparison.Ordinal)
            || s.StartsWith("91.108.57.", StringComparison.Ordinal)
            || s.StartsWith("91.108.58.", StringComparison.Ordinal)
            || s.StartsWith("91.108.59.", StringComparison.Ordinal)
            || s.StartsWith("2001:b28:f23f:f005:", StringComparison.OrdinalIgnoreCase))
            return 5;

        if (s.StartsWith("149.154.175.5", StringComparison.Ordinal)
            || s.StartsWith("2001:b28:f23d:f001:", StringComparison.OrdinalIgnoreCase))
            return 1;

        if (s.StartsWith("149.154.175.1", StringComparison.Ordinal)
            || s.StartsWith("2001:b28:f23d:f003:", StringComparison.OrdinalIgnoreCase))
            return 3;

        if (s.StartsWith("149.154.167.9", StringComparison.Ordinal)
            || s.StartsWith("91.108.4.", StringComparison.Ordinal)
            || s.StartsWith("2001:67c:4e8:f004:", StringComparison.OrdinalIgnoreCase))
            return 4;

        if (s.StartsWith("149.154.167.", StringComparison.Ordinal)
            || s.StartsWith("149.154.164.", StringComparison.Ordinal)
            || s.StartsWith("149.154.165.", StringComparison.Ordinal)
            || s.StartsWith("149.154.166.", StringComparison.Ordinal)
            || s.StartsWith("2001:67c:4e8:f002:", StringComparison.OrdinalIgnoreCase))
            return 2;

        return 0;
    }

    private static string? MapDcToFixedIpv6(int dc) => dc switch
    {
        1 => "2001:b28:f23d:f001::a",
        2 => "2001:67c:4e8:f002::a",
        3 => "2001:b28:f23d:f003::a",
        4 => "2001:67c:4e8:f004::a",
        5 => "2001:b28:f23f:f005::a",
        _ => null
    };

    private static Client CreateWTelegramClient(
        TelegramConfig cfg,
        string measureIpMode,
        int measureTimeoutMs,
        Action<string>? onConnectedEndpoint)
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string? ConfigProvider(string what) => what switch
        {
            "api_id" => cfg.ApiId.Trim(),
            "api_hash" => cfg.ApiHash.Trim(),
            "phone_number" => cfg.Phone.Trim(),
            "session_pathname" => AppPaths.TgSessionFile,
            "device_model" => "Desktop",
            "application_version" => "1.0",
            "system_lang_code" => "en",
            "lang_code" => "en",
            _ => null
        };

        var client = new Client(ConfigProvider)
        {
            MaxAutoReconnects = 2,
            FilePartSize = FilePartSize
        };

        client.TcpHandler = async (host, port) =>
        {
            int connectTimeoutMs = Math.Max(3000, measureTimeoutMs);
            string targetHost = host;

            if (measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase)
                && IPAddress.TryParse(host, out var parsed)
                && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                int dc = InferTelegramDcFromIp(host);
                string? v6 = MapDcToFixedIpv6(dc);
                if (!string.IsNullOrEmpty(v6))
                {
                    try
                    {
                        var tcpV6 = await ConnectViaLocalProxyAsync(v6, port, connectTimeoutMs);
                        onConnectedEndpoint?.Invoke($"{v6}:{port}");
                        return tcpV6;
                    }
                    catch { /* 失敗時は元の宛先で再試行 */ }
                }
            }

            var tcp = await ConnectViaLocalProxyAsync(targetHost, port, connectTimeoutMs);
            onConnectedEndpoint?.Invoke($"{targetHost}:{port}");
            return tcp;
        };

        return client;
    }

    private static async Task<TcpClient> ConnectViaLocalProxyAsync(string destHost, int destPort, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            return await ConnectSocks5Async(destHost, destPort, cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            using var httpCts = new CancellationTokenSource(timeoutMs);
            return await ConnectHttpTunnelAsync(destHost, destPort, httpCts.Token);
        }
    }

    private static async Task<TcpClient> ConnectSocks5Async(string destHost, int destPort, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(LocalMihomoService.ActiveProxyHost, LocalMihomoService.SerialMixedPort, ct);
            var stream = tcp.GetStream();

            // Greeting: NO AUTH (0x00)
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
            byte[] greetResp = new byte[2];
            await stream.ReadExactlyAsync(greetResp, ct);
            if (greetResp[0] != 0x05 || greetResp[1] != 0x00)
                throw new InvalidOperationException("SOCKS5 greeting rejected");

            // CONNECT request (RFC1928)
            byte[] req;
            if (IPAddress.TryParse(destHost, out var ip))
            {
                byte[] addrBytes = ip.GetAddressBytes();
                byte atyp = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04;
                req = new byte[4 + addrBytes.Length + 2];
                req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = atyp;
                addrBytes.CopyTo(req, 4);
                req[^2] = (byte)(destPort >> 8);
                req[^1] = (byte)(destPort & 0xFF);
            }
            else
            {
                byte[] hostBytes = Encoding.ASCII.GetBytes(destHost);
                req = new byte[4 + 1 + hostBytes.Length + 2];
                req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x03;
                req[4] = (byte)hostBytes.Length;
                hostBytes.CopyTo(req, 5);
                req[^2] = (byte)(destPort >> 8);
                req[^1] = (byte)(destPort & 0xFF);
            }

            await stream.WriteAsync(req, ct);

            byte[] head = new byte[4];
            await stream.ReadExactlyAsync(head, ct);
            if (head[0] != 0x05 || head[1] != 0x00)
                throw new InvalidOperationException($"SOCKS5 connect failed: 0x{head[1]:X2}");

            int skipLen = head[3] switch
            {
                0x01 => 4 + 2,
                0x04 => 16 + 2,
                0x03 => 1, // domain length byte
                _ => throw new InvalidOperationException("Unsupported SOCKS5 ATYP")
            };
            if (head[3] == 0x03)
            {
                byte[] lenByte = new byte[1];
                await stream.ReadExactlyAsync(lenByte, ct);
                skipLen = lenByte[0] + 2;
            }
            byte[] discard = new byte[skipLen];
            await stream.ReadExactlyAsync(discard, ct);

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<TcpClient> ConnectHttpTunnelAsync(string destHost, int destPort, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(LocalMihomoService.ActiveProxyHost, LocalMihomoService.SerialMixedPort, ct);
            var stream = tcp.GetStream();

            string hostPort = destHost.Contains(':') && !destHost.StartsWith('[')
                ? $"[{destHost}]:{destPort}"
                : $"{destHost}:{destPort}";
            string reqStr = $"CONNECT {hostPort} HTTP/1.1\r\nHost: {hostPort}\r\nProxy-Connection: Keep-Alive\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reqStr), ct);

            var headerBytes = new List<byte>(256);
            byte[] one = new byte[1];
            while (headerBytes.Count < 8192)
            {
                int n = await stream.ReadAsync(one, ct);
                if (n == 0) throw new EndOfStreamException();
                headerBytes.Add(one[0]);
                int c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n'
                           && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    break;
            }

            string headerText = Encoding.ASCII.GetString([.. headerBytes]);
            string statusLine = headerText.Split("\r\n", 2)[0];
            if (!statusLine.Contains(" 200", StringComparison.Ordinal))
                throw new InvalidOperationException($"HTTP CONNECT failed: {statusLine}");

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static async Task EnsureAuthorizedAsync(
        TelegramConfig cfg,
        string measureIpMode,
        int measureTimeoutMs,
        Func<string, string, Task<string?>> promptUserInputAsync,
        CancellationToken ct)
    {
        using var client = CreateWTelegramClient(cfg, measureIpMode, measureTimeoutMs, null);
        string? arg = cfg.Phone.Trim();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stepCts.CancelAfter(Math.Max(30000, measureTimeoutMs));

            string needed = await client.Login(arg).WaitAsync(stepCts.Token);
            if (string.IsNullOrEmpty(needed)) break;

            var loc = LocalizationService.Instance;
            (string title, string prompt) = needed switch
            {
                "verification_code" => (loc.Get("Tg_CodeTitle"), loc.Get("Tg_CodePrompt")),
                "password" => (loc.Get("Tg_2faTitle"), loc.Get("Tg_2faPrompt")),
                "name" => ("Telegram Name", "Enter First Last name:"),
                "email" => ("Telegram Email", "Enter email address:"),
                "email_verification_code" => ("Telegram Email Code", "Enter email verification code:"),
                _ => throw new NotSupportedException($"Unsupported Telegram login step: {needed}")
            };

            string? input = await promptUserInputAsync(title, prompt);
            if (string.IsNullOrWhiteSpace(input))
                throw new OperationCanceledException("Telegram verification input cancelled.");

            arg = input.Trim();
        }
    }

    public static async Task MeasureMediaAsync(
        MeasureResult row,
        TelegramConfig cfg,
        string? rawUrl,
        HttpClient apiClient,
        string measureIpMode,
        int measureTimeoutMs,
        int monitorIntervalMs,
        Action<string> setStageText,
        Action<string> updateLiveLogSuffix,
        Action onUiUpdate,
        CancellationToken ct)
    {
        var loc = LocalizationService.Instance;
        var match = RxTelegramUrl().Match(rawUrl ?? "");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out int msgId))
        {
            row.Status = "DEAD";
            row.Detail = loc.Get("Detail_TgUrlInvalid");
            return;
        }

        string channelUsername = match.Groups[1].Value;
        int tcpDetectedDc = 0;
        string tcpDetectedIp = "-";

        using var client = CreateWTelegramClient(cfg, measureIpMode, measureTimeoutMs, endpoint =>
        {
            string pureIp = NetworkProbeService.ExtractPureHost(endpoint);
            if (!string.IsNullOrEmpty(pureIp))
            {
                tcpDetectedIp = pureIp;
                int dc = InferTelegramDcFromIp(pureIp);
                if (dc > 0) tcpDetectedDc = dc;
            }
        });

        try
        {
            // 1. ログイン確認（接続レイテンシ計測）
            setStageText(loc.Get("Status_TgCheckingLogin"));
            var swConnect = Stopwatch.StartNew();
            using (var loginCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                loginCts.CancelAfter(Math.Max(5000, measureTimeoutMs));
                string step = await client.Login(cfg.Phone.Trim()).WaitAsync(loginCts.Token);
                if (!string.IsNullOrEmpty(step))
                    throw new InvalidOperationException($"Login required ({step})");
            }
            double latencySec = Math.Round(swConnect.Elapsed.TotalSeconds, 2);

            // 2. メッセージ・メディア解決
            setStageText(loc.Format("Status_TgFetchingMsgFmt", channelUsername, msgId));
            Document? targetDoc = null;
            Photo? targetPhoto = null;
            int mediaDcId = 0;

            using (var msgCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                msgCts.CancelAfter(Math.Max(5000, measureTimeoutMs));
                var resolved = await client.Contacts_ResolveUsername(channelUsername).WaitAsync(msgCts.Token);
                if (resolved.Chat is not Channel channel)
                {
                    row.Status = "DEAD";
                    row.Detail = loc.Get("Detail_TgNoMedia");
                    return;
                }

                var msgsBase = await client.Channels_GetMessages(channel, [new InputMessageID { id = msgId }]).WaitAsync(msgCts.Token);
                var msg = msgsBase.Messages.OfType<Message>().FirstOrDefault(m => m.id == msgId)
                          ?? msgsBase.Messages.OfType<Message>().FirstOrDefault();

                if (msg?.media is MessageMediaDocument { document: Document doc })
                {
                    targetDoc = doc;
                    mediaDcId = doc.dc_id;
                }
                else if (msg?.media is MessageMediaPhoto { photo: Photo photo })
                {
                    targetPhoto = photo;
                    mediaDcId = photo.dc_id;
                }
                else
                {
                    row.Status = "DEAD";
                    row.Detail = loc.Get("Detail_TgNoMedia");
                    return;
                }
            }

            int initialDc = mediaDcId > 0 ? mediaDcId : tcpDetectedDc;
            setStageText(initialDc > 0 ? $"DC{initialDc}ダウンロード計測中..." : loc.Get("Stage_TgConnecting"));

            // 3. バーストダウンロード計測
            int firstByteTimeoutSec = Math.Max(5, measureTimeoutMs / 1000);
            using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dlCts.CancelAfter(TimeSpan.FromSeconds(firstByteTimeoutSec + MaxDownloadSeconds + 2.0));

            var tracker = new BurstSpeedTracker();
            double[] workerSpeeds = new double[ParallelChunkWorkers];
            bool usedParallelWorkers = false;

            // 初回バイト待ち監視タスク
            var firstByteWatchTask = Task.Run(async () =>
            {
                var swWait = Stopwatch.StartNew();
                while (!dlCts.IsCancellationRequested && !tracker.HasStarted)
                {
                    if (swWait.Elapsed.TotalSeconds >= firstByteTimeoutSec)
                    {
                        dlCts.Cancel();
                        break;
                    }
                    await Task.Delay(150, dlCts.Token);
                }
            }, CancellationToken.None);

            // /connections 統計サンプラ（300ms 毎）
            int samplerDc = 0;
            int maxActiveStreams = 1;
            bool sawV4 = false;
            bool sawV6 = false;
            string samplerIp = "-";
            var connLastBytes = new Dictionary<string, long>(StringComparer.Ordinal);
            var connThreadIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            var connSpeeds = new Dictionary<int, double>();
            long lastSamplerTicks = Stopwatch.GetTimestamp();

            var samplerTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
                try
                {
                    while (await timer.WaitForNextTickAsync(dlCts.Token))
                    {
                        using var resp = await apiClient.GetAsync("/connections", dlCts.Token);
                        if (!resp.IsSuccessStatusCode) continue;

                        await using var stream = await resp.Content.ReadAsStreamAsync(dlCts.Token);
                        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: dlCts.Token);
                        if (!doc.RootElement.TryGetProperty("connections", out var connsProp) || connsProp.ValueKind != JsonValueKind.Array)
                            continue;

                        long nowTicks = Stopwatch.GetTimestamp();
                        double dt = Math.Max(0.25, Stopwatch.GetElapsedTime(lastSamplerTicks, nowTicks).TotalSeconds);
                        lastSamplerTicks = nowTicks;

                        int activeNow = 0;
                        foreach (var c in connsProp.EnumerateArray())
                        {
                            if (!c.TryGetProperty("chains", out var chProp) || chProp.ValueKind != JsonValueKind.Array)
                                continue;
                            bool hasNode = false;
                            foreach (var ch in chProp.EnumerateArray())
                            {
                                if (string.Equals(ch.GetString(), row.Node, StringComparison.Ordinal)) { hasNode = true; break; }
                            }
                            if (!hasNode) continue;

                            string id = c.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                            long dl = c.TryGetProperty("download", out var dlP) ? dlP.GetInt64() : 0;
                            string destIp = c.TryGetProperty("metadata", out var mP) && mP.TryGetProperty("destinationIP", out var ipP)
                                ? ipP.GetString() ?? ""
                                : "";

                            if (!IPAddress.TryParse(destIp, out var parsedIp)) continue;
                            if (parsedIp.AddressFamily == AddressFamily.InterNetworkV6) sawV6 = true;
                            else sawV4 = true;

                            if (samplerIp == "-") samplerIp = parsedIp.ToString();
                            int dc = InferTelegramDcFromIp(destIp);
                            if (dc > 0 && samplerDc == 0) samplerDc = dc;

                            if (dl >= 32768)
                            {
                                activeNow++;
                                if (!connThreadIdx.TryGetValue(id, out int tIdx))
                                {
                                    tIdx = connThreadIdx.Count + 1;
                                    connThreadIdx[id] = tIdx;
                                }
                                long prev = connLastBytes.GetValueOrDefault(id, 0);
                                double mbs = prev > 0 ? ((dl - prev) / 1048576.0) / dt : (dl / 1048576.0) / dt;
                                connLastBytes[id] = dl;
                                connSpeeds[tIdx] = Math.Round(mbs, 2);
                            }
                        }
                        if (activeNow > maxActiveStreams) maxActiveStreams = activeNow;
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
            }, CancellationToken.None);

            // UI 更新ループ（WinUI バインディングへのクロススレッド例外を防ぐため呼び出し元の SynchronizationContext 上で実行）
            async Task RunUiUpdateLoopAsync()
            {
                int uiMs = Math.Max(monitorIntervalMs, 250);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(uiMs));
                try
                {
                    while (await timer.WaitForNextTickAsync(dlCts.Token))
                    {
                        if (!tracker.HasStarted) continue;
                        var (avg, peak, mb) = tracker.GetSnapshot();
                        row.AvgSpeed = avg;
                        row.PeakSpeed = peak;
                        row.TotalMb = mb;

                        if (usedParallelWorkers)
                        {
                            var parts = Enumerable.Range(0, ParallelChunkWorkers)
                                .Select(idx => loc.Format("Log_Tg_ThreadFmt", idx + 1, Volatile.Read(ref workerSpeeds[idx])));
                            updateLiveLogSuffix($" ({string.Join(" | ", parts)} | {loc.Format("Log_Tg_TotalFmt", avg)})");
                        }
                        else if (connSpeeds.Count > 0)
                        {
                            var parts = connSpeeds.OrderBy(kv => kv.Key)
                                .Select(kv => loc.Format("Log_Tg_ThreadFmt", kv.Key, kv.Value));
                            updateLiveLogSuffix($" ({string.Join(" | ", parts)} | {loc.Format("Log_Tg_TotalFmt", avg)})");
                        }

                        onUiUpdate();
                    }
                }
                catch (OperationCanceledException) { }
            }

            var uiTask = RunUiUpdateLoopAsync();

            // ダウンロード実行（並列チャンク or 標準方式）
            bool parallelSucceeded = false;
            if (targetDoc is not null && targetDoc.size >= FilePartSize * 2)
            {
                try
                {
                    Client dcClient = client;
                    if (targetDoc.dc_id > 0)
                    {
                        try { dcClient = await client.GetClientForDC(-targetDoc.dc_id).WaitAsync(dlCts.Token); }
                        catch { dcClient = client; }
                    }

                    long maxOffset = Math.Min(targetDoc.size, TargetMaxBytes + (long)FilePartSize * ParallelChunkWorkers);
                    long nextOffset = -FilePartSize;
                    var location = new InputDocumentFileLocation
                    {
                        id = targetDoc.id,
                        access_hash = targetDoc.access_hash,
                        file_reference = targetDoc.file_reference,
                        thumb_size = ""
                    };

                    usedParallelWorkers = true;
                    var chunkWorkers = Enumerable.Range(0, ParallelChunkWorkers).Select(async workerIdx =>
                    {
                        while (!dlCts.IsCancellationRequested)
                        {
                            long offset = Interlocked.Add(ref nextOffset, FilePartSize);
                            if (offset >= maxOffset) break;

                            var swChunk = Stopwatch.StartNew();
                            var fileBase = await dcClient.Upload_GetFile(location, offset, FilePartSize, precise: true, cdn_supported: false)
                                .WaitAsync(dlCts.Token);

                            if (fileBase is not Upload_File { bytes: { Length: > 0 } chunkBytes })
                            {
                                if (fileBase is Upload_File { bytes.Length: 0 }) break;
                                throw new InvalidOperationException("CDN redirect or non-direct Upload_File");
                            }

                            tracker.RecordBytes(chunkBytes.Length);
                            double cSec = Math.Max(0.01, swChunk.Elapsed.TotalSeconds);
                            Volatile.Write(ref workerSpeeds[workerIdx], (chunkBytes.Length / 1048576.0) / cSec);

                            if (tracker.TotalBytes >= TargetMaxBytes || tracker.ElapsedSeconds >= MaxDownloadSeconds)
                            {
                                dlCts.Cancel();
                                break;
                            }
                        }
                    }).ToArray();

                    await Task.WhenAll(chunkWorkers);
                    parallelSucceeded = true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && tracker.TotalBytes > 102400)
                {
                    parallelSucceeded = true;
                }
                catch (Exception) when (!ct.IsCancellationRequested && tracker.TotalBytes == 0)
                {
                    // データ0受信前のエラーは標準方式へフォールバック
                    usedParallelWorkers = false;
                }
            }

            if (!parallelSucceeded)
            {
                try
                {
                    await using var dummyStream = new BurstMeasureStream(tracker, dlCts.Token);
                    if (targetDoc is not null)
                        await client.DownloadFileAsync(targetDoc, dummyStream).WaitAsync(dlCts.Token);
                    else if (targetPhoto is not null)
                        await client.DownloadFileAsync(targetPhoto, dummyStream).WaitAsync(dlCts.Token);
                }
                catch (BurstCompletedException) { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }

            dlCts.Cancel();
            await Task.WhenAll(firstByteWatchTask, samplerTask, uiTask);
            ct.ThrowIfCancellationRequested();

            long finalBytes = tracker.TotalBytes;
            double rawElapsed = tracker.ElapsedSeconds;
            if (finalBytes > 102400 && rawElapsed > 0.05)
            {
                double elapsed = Math.Max(rawElapsed, 0.2);
                double avgMbs = Math.Round((finalBytes / elapsed) / 1048576.0, 2);
                var (_, snapPeak, _) = tracker.GetSnapshot();
                double peakMbs = Math.Round(Math.Max(snapPeak, avgMbs), 2);
                double totalMb = Math.Round(finalBytes / 1048576.0, 1);

                int finalDc = samplerDc > 0 ? samplerDc : (mediaDcId > 0 ? mediaDcId : tcpDetectedDc);
                string dcLabel = finalDc > 0 ? $"DC{finalDc}" : "DC?";
                string finalIp = samplerIp != "-" ? samplerIp : tcpDetectedIp;

                string ipVer = (sawV4 && sawV6) ? "IPv4+IPv6"
                    : sawV6 ? "IPv6"
                    : sawV4 ? "IPv4"
                    : (finalIp.Contains(':') ? "IPv6" : (finalIp != "-" ? "IPv4" : "-"));

                int streamsCount = usedParallelWorkers ? ParallelChunkWorkers : Math.Max(1, maxActiveStreams);

                row.Status = "OK";
                row.AvgSpeed = avgMbs;
                row.PeakSpeed = peakMbs;
                row.TotalMb = totalMb;

                // RegionCode は出口国が既に取れていれば併記
                row.RegionCode = row.RegionCode is not ("-" or "")
                    ? $"{dcLabel} ({row.RegionCode})"
                    : dcLabel;

                double ms = Math.Round(latencySec * 1000.0, 0);
                if (finalIp.Contains(':'))
                {
                    row.Ipv6 = finalIp;
                    row.Ipv6Host = $"Telegram {dcLabel}";
                    row.Ipv6LatencyMs = ms;
                }
                else
                {
                    row.Ipv4 = finalIp;
                    row.Ipv4Host = $"Telegram {dcLabel}";
                    row.Ipv4LatencyMs = ms;
                }

                string trafficText = RegionMatcher.FormatDetailTraffic(totalMb, row.Node, loc.Get("Detail_TrafficWithActualFmt"));
                row.Detail = $"[{ipVer} x{streamsCount}] {dcLabel} | {trafficText} | 接続 {latencySec:F2}s";
            }
            else
            {
                row.Status = "DEAD";
                row.AvgSpeed = null;
                row.PeakSpeed = null;
                row.TotalMb = null;
                row.Detail = loc.Get("Detail_TgRecvTimeout");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            row.Status = "DEAD";
            row.Detail = loc.Get("Detail_TgConnTimeout");
        }
        catch (Exception ex)
        {
            row.Status = "DEAD";
            row.Detail = loc.Format("Detail_TgMtprotoErrFmt", ex.Message);
        }
    }
}