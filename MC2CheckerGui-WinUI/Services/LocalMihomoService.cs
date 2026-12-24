using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

public sealed class LocalMihomoService : IDisposable
{
    public const int DefaultSerialMixedPort = 17890;
    public const int DefaultWorkerBasePort = 17891;
    public const int MaxWorkers = 100;
    public const int DefaultApiPort = 19090;

    public static int SerialMixedPort { get; private set; } = DefaultSerialMixedPort;
    public static int WorkerBasePort { get; private set; } = DefaultWorkerBasePort;
    public static int ApiPort { get; private set; } = DefaultApiPort;
    public static string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly ConcurrentQueue<string> _recentLogs = new();
    private HttpClient _apiClient;
    private Process? _process;
    private string _sessionSecret = "";
    private bool _remoteRunning;
    private string _remoteRouterApiUrl = "";

    public static string ActiveProxyHost { get; private set; } = "127.0.0.1";

    public bool IsRunning => IsRemoteRouterMode ? _remoteRunning : _process is { HasExited: false };
    public bool IsRemoteRouterMode { get; private set; }
    public string ProxyHost { get; private set; } = "127.0.0.1";
    public string RemoteVersionText { get; private set; } = "";
    public int RemoteRoutingMark { get; private set; }
    public string SessionSecret => _sessionSecret;
    public HttpClient ApiClient => _apiClient;

    public LocalMihomoService()
    {
        _apiClient = MihomoHttpHelper.CreateDirectApiClient(ApiBaseUrl);
    }

    private void ReplaceApiClient(string host, string secret)
    {
        var next = MihomoHttpHelper.CreateDirectApiClient($"http://{host}:{ApiPort}");
        next.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        var prev = Interlocked.Exchange(ref _apiClient, next);
        try { prev.Dispose(); } catch { }
    }

    public async Task<List<string>> StartAndFetchNodesAsync(
        string? mihomoExePath,
        byte[] subscriptionYamlBytes,
        string measureIpMode,
        bool preferRouterMode = false,
        string? routerApiUrl = null,
        Action<string>? onInfoLog = null,
        int startupTimeoutSec = 10,
        CancellationToken ct = default)
    {
        bool canUseRouter = preferRouterMode
            && !string.IsNullOrWhiteSpace(routerApiUrl)
            && RouterSshService.HasSavedConfig();

        if (canUseRouter)
        {
            StopLocalProcess();

            // 既に同一ルーター上でテスト専用 Mihomo が稼働中なら、プロセス再起動を省略し Hot Reload で爆速切替
            if (_remoteRunning
                && string.Equals(_remoteRouterApiUrl, routerApiUrl, StringComparison.OrdinalIgnoreCase)
                && RemoteRoutingMark > 0)
            {
                var hotNodes = await TryHotReloadRemoteAndFetchNodesAsync(
                    routerApiUrl!,
                    subscriptionYamlBytes,
                    measureIpMode,
                    ct).ConfigureAwait(false);
                if (hotNodes is not null)
                    return hotNodes;
            }

            // 別ルーターへ切り替える場合のみ旧ルーターを停止（同一ルーターは StartRemoteMihomoAsync 内の1回SSHで置換）
            if (_remoteRunning && !string.Equals(_remoteRouterApiUrl, routerApiUrl, StringComparison.OrdinalIgnoreCase))
            {
                await StopAsync(ct).ConfigureAwait(false);
            }

            var remoteNodes = await TryStartRemoteAndFetchNodesAsync(
                routerApiUrl!,
                subscriptionYamlBytes,
                measureIpMode,
                onInfoLog,
                Math.Max(startupTimeoutSec, 15),
                ct).ConfigureAwait(false);
            if (remoteNodes is not null)
                return remoteNodes;
        }
        else
        {
            await StopAsync(ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(mihomoExePath) || !File.Exists(mihomoExePath))
            throw new InvalidOperationException("mihomo.exe が見つかりません。");

        // 他アプリの mihomo.exe とプロセス名・終了処理が競合しないよう専用ファイル名へ同期コピーして起動する
        KillSamePathProcesses(AppPaths.CheckerMihomoExe);
        await Task.Delay(50, ct).ConfigureAwait(false);

        string workDir = AppPaths.CheckerRuntimeCacheDir;
        Directory.CreateDirectory(workDir);
        MihomoHttpHelper.SyncExecutableCopy(mihomoExePath, AppPaths.CheckerMihomoExe);

        while (_recentLogs.TryDequeue(out _)) { }

        var (serialPort, workerBasePort, apiPort) = MihomoHttpHelper.AllocateLocalPortBlock(
            DefaultSerialMixedPort,
            DefaultApiPort,
            MaxWorkers,
            excludeSerialStart: AutoMonitorMihomoService.SerialMixedPort,
            excludeSerialEnd: AutoMonitorMihomoService.WorkerBasePort + AutoMonitorMihomoService.MaxWorkers - 1,
            excludeApiPort: AutoMonitorMihomoService.ApiPort);
        SerialMixedPort = serialPort;
        WorkerBasePort = workerBasePort;
        ApiPort = apiPort;

        _sessionSecret = Guid.NewGuid().ToString("N");
        IsRemoteRouterMode = false;
        _remoteRunning = false;
        _remoteRouterApiUrl = "";
        ProxyHost = "127.0.0.1";
        ActiveProxyHost = "127.0.0.1";
        RemoteVersionText = "";
        RemoteRoutingMark = 0;
        ReplaceApiClient("127.0.0.1", _sessionSecret);

        // Clash Verge 等の TUN 仮想アダプターを回避するためアクティブな物理 NIC を自動検出
        string? physicalInterface = MihomoHttpHelper.DetectPhysicalNetworkInterfaceName();

        string subNodesFile = Path.Combine(workDir, "sub_nodes.yaml");
        string configFile = Path.Combine(workDir, "config.yaml");

        await File.WriteAllBytesAsync(subNodesFile, subscriptionYamlBytes, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(
            configFile,
            BuildConfigYaml(_sessionSecret, measureIpMode, interfaceName: physicalInterface),
            Utf8NoBom,
            ct).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = AppPaths.CheckerMihomoExe,
            Arguments = $"-d \"{workDir}\" -f \"{configFile}\"",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        MihomoHttpHelper.ClearProxyEnvironmentVariables(psi);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => EnqueueLogLine(e.Data);
        proc.ErrorDataReceived += (_, e) => EnqueueLogLine(e.Data);

        if (!proc.Start())
            throw new InvalidOperationException("Failed to start mihomo.exe process.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _process = proc;

        var sw = Stopwatch.StartNew();
        string lastError = "";
        DateTime? compatibleOnlySince = null;

        try
        {
            while (sw.Elapsed.TotalSeconds < startupTimeoutSec)
            {
                ct.ThrowIfCancellationRequested();

                if (proc.HasExited)
                {
                    string logs = string.Join(Environment.NewLine, _recentLogs);
                    throw new InvalidOperationException($"mihomo exited prematurely (Code {proc.ExitCode}).\n{logs}");
                }

                var (nodes, err) = await TryFetchNodesOnceAsync(ct).ConfigureAwait(false);
                if (nodes is not null)
                {
                    if (!IsCompatibleOnly(nodes))
                        return nodes;

                    compatibleOnlySince ??= DateTime.UtcNow;
                    if ((DateTime.UtcNow - compatibleOnlySince.Value).TotalMilliseconds >= 2500)
                        return nodes;
                }
                else
                {
                    lastError = err;
                }

                await Task.Delay(40, ct).ConfigureAwait(false);
            }

            string tailLogs = string.Join(Environment.NewLine, _recentLogs);
            throw new TimeoutException($"mihomo API startup timeout ({startupTimeoutSec}s). Last error: {lastError}\n{tailLogs}");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private async Task<List<string>?> TryHotReloadRemoteAndFetchNodesAsync(
        string routerApiUrl,
        byte[] subscriptionYamlBytes,
        string measureIpMode,
        CancellationToken ct)
    {
        string routerHost = RouterSshService.ExtractHostFromRouterUrl(routerApiUrl);
        // ファイル名を毎回変えることで Mihomo の proxy-provider ファイルキャッシュを確実に回避し強制再読込させる
        string subFileName = $"sub_{Guid.NewGuid():N}.yaml";
        string configYaml = BuildConfigYaml(
            _sessionSecret,
            measureIpMode,
            bindAddress: routerHost,
            allowLan: true,
            routingMarkPlaceholder: RemoteRoutingMark.ToString(),
            subFileName: subFileName);

        var extraFiles = new Dictionary<string, byte[]>
        {
            [subFileName] = subscriptionYamlBytes
        };

        bool updated = await RouterSshService.UpdateRemoteMihomoFilesAsync(
            routerApiUrl,
            RouterSshService.RemoteTestWorkDir,
            configYaml,
            extraFiles,
            ct).ConfigureAwait(false);
        if (!updated)
            return null;

        try
        {
            string remoteCfgPath = $"{RouterSshService.RemoteTestWorkDir}/config.yaml";
            using var content = new StringContent($"{{\"path\":\"{remoteCfgPath}\"}}", Utf8NoBom, "application/json");
            using var resp = await _apiClient.PutAsync("/configs?force=true", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        DateTime? compatibleOnlySince = null;
        while (sw.Elapsed.TotalSeconds < 6)
        {
            ct.ThrowIfCancellationRequested();
            var (nodes, _) = await TryFetchNodesOnceAsync(ct).ConfigureAwait(false);
            if (nodes is not null)
            {
                if (!IsCompatibleOnly(nodes))
                    return nodes;

                compatibleOnlySince ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - compatibleOnlySince.Value).TotalMilliseconds >= 2500)
                    return nodes;
            }
            await Task.Delay(40, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<List<string>?> TryStartRemoteAndFetchNodesAsync(
        string routerApiUrl,
        byte[] subscriptionYamlBytes,
        string measureIpMode,
        Action<string>? onInfoLog,
        int startupTimeoutSec,
        CancellationToken ct)
    {
        string routerHost = RouterSshService.ExtractHostFromRouterUrl(routerApiUrl);
        SerialMixedPort = DefaultSerialMixedPort;
        WorkerBasePort = DefaultWorkerBasePort;
        ApiPort = DefaultApiPort;
        string secret = Guid.NewGuid().ToString("N");
        string subFileName = $"sub_{Guid.NewGuid():N}.yaml";
        string configTemplate = BuildConfigYaml(
            secret,
            measureIpMode,
            bindAddress: routerHost,
            allowLan: true,
            routingMarkPlaceholder: RouterSshService.RoutingMarkPlaceholder,
            subFileName: subFileName);

        var extraFiles = new Dictionary<string, byte[]>
        {
            [subFileName] = subscriptionYamlBytes
        };

        var startRes = await RouterSshService.StartRemoteMihomoAsync(
            routerApiUrl,
            RouterSshService.RemoteTestWorkDir,
            configTemplate,
            extraFiles,
            ct).ConfigureAwait(false);

        if (!startRes.Success)
        {
            onInfoLog?.Invoke(LocalizationService.Instance.Format("Log_RouterEngineFallbackFmt", startRes.ErrorMessage ?? "SSH error"));
            return null;
        }

        _sessionSecret = secret;
        _remoteRouterApiUrl = routerApiUrl;
        ReplaceApiClient(startRes.RouterHost, secret);

        var sw = Stopwatch.StartNew();
        string lastError = "";
        DateTime? compatibleOnlySince = null;
        while (sw.Elapsed.TotalSeconds < startupTimeoutSec)
        {
            ct.ThrowIfCancellationRequested();
            var (nodes, err) = await TryFetchNodesOnceAsync(ct).ConfigureAwait(false);
            if (nodes is not null)
            {
                if (!IsCompatibleOnly(nodes)
                    || (compatibleOnlySince.HasValue && (DateTime.UtcNow - compatibleOnlySince.Value).TotalMilliseconds >= 2500))
                {
                    IsRemoteRouterMode = true;
                    _remoteRunning = true;
                    ProxyHost = startRes.RouterHost;
                    ActiveProxyHost = startRes.RouterHost;
                    RemoteVersionText = startRes.VersionText;
                    RemoteRoutingMark = startRes.RoutingMark;
                    onInfoLog?.Invoke(LocalizationService.Instance.Format(
                        "Log_RouterEngineStartedFmt",
                        startRes.RouterHost,
                        string.IsNullOrWhiteSpace(startRes.VersionText) ? "mihomo" : startRes.VersionText,
                        startRes.RoutingMark));
                    return nodes;
                }

                compatibleOnlySince ??= DateTime.UtcNow;
            }
            else
            {
                lastError = err;
            }
            await Task.Delay(40, ct).ConfigureAwait(false);
        }

        string logTail = await RouterSshService.ReadRemoteMihomoLogTailAsync(routerApiUrl, RouterSshService.RemoteTestWorkDir, 15, ct).ConfigureAwait(false);
        await RouterSshService.StopRemoteMihomoAsync(routerApiUrl, RouterSshService.RemoteTestWorkDir, CancellationToken.None).ConfigureAwait(false);
        string detail = string.IsNullOrWhiteSpace(logTail) ? lastError : $"{lastError} | {logTail.Replace('\r', ' ').Replace('\n', ' ')}";
        onInfoLog?.Invoke(LocalizationService.Instance.Format("Log_RouterEngineFallbackFmt", detail));
        return null;
    }

    private static bool IsCompatibleOnly(List<string> nodes)
        => nodes.Count == 0
           || (nodes.Count == 1 && string.Equals(nodes[0], "COMPATIBLE", StringComparison.OrdinalIgnoreCase));

    private async Task<(List<string>? Nodes, string Error)> TryFetchNodesOnceAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _apiClient.GetAsync("/proxies/TEST_GROUP", ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                var nodes = new List<string>();
                if (doc.RootElement.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in allProp.EnumerateArray())
                    {
                        string? name = item.GetString();
                        if (!string.IsNullOrEmpty(name))
                            nodes.Add(name);
                    }
                }
                return (nodes, "");
            }
            return (null, $"HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    public async Task<bool> SwitchNodeAsync(string groupName, string nodeName, int delayAfterSwitchMs = 35, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            string url = $"/proxies/{Uri.EscapeDataString(groupName)}";
            using var content = MihomoHttpHelper.CreateProxySwitchContent(nodeName);
            using var resp = await _apiClient.PutAsync(url, content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;

            if (delayAfterSwitchMs > 0)
                await Task.Delay(delayAfterSwitchMs, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>既存プロキシ接続をすべて切断する（WebView2 等の Keep-Alive 接続が前ノードに残るのを防止）</summary>
    public async Task CloseAllConnectionsAsync(CancellationToken ct = default)
    {
        if (!IsRunning) return;
        try
        {
            using var resp = await _apiClient.DeleteAsync("/connections", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 接続リセット失敗は致命的ではないため無視
        }
    }

    public static HttpClient CreateProxyHttpClient(double timeoutSeconds, int? port = null, string? host = null)
        => MihomoHttpHelper.CreateProxyClient(
            port ?? SerialMixedPort,
            TimeSpan.FromSeconds(Math.Max(0.5, timeoutSeconds)),
            disableConnectionPooling: true,
            enableDecompression: true,
            addAcceptLanguage: true,
            ignoreSslErrors: false,
            maxAutomaticRedirections: 8,
            host: host ?? ActiveProxyHost);

    /// <summary>アプリ終了時の一括 SSH 停止用にリモート稼働情報を取り出し、個別 Stop での二重 SSH を抑止する</summary>
    public (string RouterApiUrl, string WorkDir)? DetachRemoteStopTarget()
    {
        if (!_remoteRunning || string.IsNullOrWhiteSpace(_remoteRouterApiUrl))
            return null;

        string url = _remoteRouterApiUrl;
        _remoteRunning = false;
        IsRemoteRouterMode = false;
        _remoteRouterApiUrl = "";
        ProxyHost = "127.0.0.1";
        ActiveProxyHost = "127.0.0.1";
        RemoteVersionText = "";
        RemoteRoutingMark = 0;
        return (url, RouterSshService.RemoteTestWorkDir);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        StopLocalProcess();

        bool wasRemote = _remoteRunning;
        string routerUrl = _remoteRouterApiUrl;
        _remoteRunning = false;
        IsRemoteRouterMode = false;
        _remoteRouterApiUrl = "";
        ProxyHost = "127.0.0.1";
        ActiveProxyHost = "127.0.0.1";
        RemoteVersionText = "";
        RemoteRoutingMark = 0;

        if (wasRemote && !string.IsNullOrWhiteSpace(routerUrl))
        {
            await RouterSshService.StopRemoteMihomoAsync(routerUrl, RouterSshService.RemoteTestWorkDir, ct).ConfigureAwait(false);
        }
    }

    public void Stop()
    {
        StopLocalProcess();

        bool wasRemote = _remoteRunning;
        string routerUrl = _remoteRouterApiUrl;
        _remoteRunning = false;
        IsRemoteRouterMode = false;
        _remoteRouterApiUrl = "";
        ProxyHost = "127.0.0.1";
        ActiveProxyHost = "127.0.0.1";
        RemoteVersionText = "";
        RemoteRoutingMark = 0;

        if (wasRemote && !string.IsNullOrWhiteSpace(routerUrl))
        {
            RouterSshService.StopRemoteMihomoSync(routerUrl, RouterSshService.RemoteTestWorkDir);
        }
    }

    private void StopLocalProcess()
    {
        var proc = Interlocked.Exchange(ref _process, null);
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private void EnqueueLogLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        _recentLogs.Enqueue(line);
        while (_recentLogs.Count > 20)
            _recentLogs.TryDequeue(out _);
    }

    internal static void KillSamePathProcesses(string targetExePath)
    {
        try
        {
            string fullTarget = Path.GetFullPath(targetExePath);
            string procName = Path.GetFileNameWithoutExtension(fullTarget);
            foreach (var p in Process.GetProcessesByName(procName))
            {
                try
                {
                    string? modulePath = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(modulePath)
                        && string.Equals(Path.GetFullPath(modulePath), fullTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(entireProcessTree: true);
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }
    }

    private static string BuildConfigYaml(
        string secret,
        string measureIpMode,
        string bindAddress = "127.0.0.1",
        bool allowLan = false,
        string? routingMarkPlaceholder = null,
        string subFileName = "sub_nodes.yaml",
        string? interfaceName = null)
    {
        bool enableIpv6 = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase)
                       || measureIpMode.Equals("DUAL", StringComparison.OrdinalIgnoreCase);
        string ipv6Str = enableIpv6 ? "true" : "false";
        string ipVer = enableIpv6 ? "dual" : "ipv4";

        var sb = new StringBuilder(8192);
        sb.AppendLine($"mixed-port: {SerialMixedPort}");
        sb.AppendLine($"allow-lan: {(allowLan ? "true" : "false")}");
        sb.AppendLine($"bind-address: {bindAddress}");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: silent");
        sb.AppendLine($"ipv6: {ipv6Str}");
        if (!string.IsNullOrWhiteSpace(routingMarkPlaceholder))
        {
            sb.AppendLine($"routing-mark: {routingMarkPlaceholder}");
        }
        else if (!string.IsNullOrWhiteSpace(interfaceName))
        {
            sb.AppendLine($"interface-name: {MihomoHttpHelper.QuoteYamlString(interfaceName)}");
        }
        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  enhanced-mode: redir-host");
        sb.AppendLine($"  ipv6: {ipv6Str}");
        sb.AppendLine("  default-nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        sb.AppendLine("    - 8.8.8.8");
        sb.AppendLine("  proxy-server-nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        sb.AppendLine("    - 8.8.8.8");
        sb.AppendLine("    - 1.1.1.1");
        sb.AppendLine("  nameserver:");
        sb.AppendLine("    - https://1.1.1.1/dns-query");
        sb.AppendLine("    - https://dns.google/dns-query");
        sb.AppendLine($"external-controller: {bindAddress}:{ApiPort}");
        sb.AppendLine($"secret: \"{secret}\"");

        MihomoHttpHelper.AppendWorkerListeners(sb, "in_", WorkerBasePort, MaxWorkers, "TEST_GROUP_", bindAddress);

        sb.AppendLine("proxy-providers:");
        sb.AppendLine("  sub:");
        sb.AppendLine("    type: file");
        sb.AppendLine($"    path: ./{subFileName}");
        sb.AppendLine("    override:");
        sb.AppendLine($"      ip-version: {ipVer}");

        MihomoHttpHelper.AppendSelectProxyGroups(sb, "TEST_GROUP", "TEST_GROUP_", MaxWorkers, "[sub]", quoteNames: true);

        sb.AppendLine("rules:");
        for (int w = 0; w < MaxWorkers; w++)
        {
            sb.AppendLine($"  - IN-NAME,in_{w},TEST_GROUP_{w}");
        }
        sb.AppendLine("  - MATCH,TEST_GROUP");

        return sb.ToString();
    }

    public void Dispose()
    {
        Stop();
        _apiClient.Dispose();
    }
}