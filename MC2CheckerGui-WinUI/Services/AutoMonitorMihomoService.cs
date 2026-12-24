using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

/// <summary>自動監視専用の統合 mihomo プロセス管理（複数プロファイルをマージ起動）</summary>
public sealed class AutoMonitorMihomoService : IDisposable
{
    public const int DefaultSerialMixedPort = 18100;
    public const int DefaultWorkerBasePort = 18101;
    public const int MaxWorkers = 48;
    public const int DefaultApiPort = 19091;

    public static int SerialMixedPort { get; private set; } = DefaultSerialMixedPort;
    public static int WorkerBasePort { get; private set; } = DefaultWorkerBasePort;
    public static int ApiPort { get; private set; } = DefaultApiPort;
    public static string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private HttpClient _apiClient;
    private Process? _process;
    private string _sessionSecret = "";
    private bool _remoteRunning;
    private string _remoteRouterApiUrl = "";
    private List<string> _localNodes = [];
    private Dictionary<string, string> _suffixStripMap = [with(StringComparer.OrdinalIgnoreCase)];

    public bool IsRunning => IsRemoteRouterMode ? _remoteRunning : _process is { HasExited: false };
    public bool IsRemoteRouterMode { get; private set; }
    public string ProxyHost { get; private set; } = "127.0.0.1";
    public string RemoteVersionText { get; private set; } = "";
    public int RemoteRoutingMark { get; private set; }
    public IReadOnlyList<string> LocalNodes => _localNodes;

    public AutoMonitorMihomoService()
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

    public async Task<bool> StartOrReloadAsync(
        string? sourceMihomoExe,
        IReadOnlyList<SubscriptionProfile> profiles,
        bool preferRouterMode = false,
        string? routerApiUrl = null,
        Action<string>? onInfoLog = null,
        CancellationToken ct = default)
    {
        var cachedProfiles = profiles
            .Select(p => (Profile: p, Path: AppPaths.GetSubCacheFile(p.Url)))
            .Where(x => File.Exists(x.Path))
            .ToList();

        if (cachedProfiles.Count == 0)
            return false;

        bool canUseRouter = preferRouterMode
            && !string.IsNullOrWhiteSpace(routerApiUrl)
            && RouterSshService.HasSavedConfig();

        var providerEntries = new List<(string Name, string FileName, string? Suffix)>();
        bool multi = cachedProfiles.Count > 1;
        string rev = Guid.NewGuid().ToString("N")[..8];
        for (int i = 0; i < cachedProfiles.Count; i++)
        {
            string fileName = $"sub_{rev}_{i}.yaml";
            string? suffix = multi ? $" [{cachedProfiles[i].Profile.Name}]" : null;
            providerEntries.Add(($"sub_{i}", fileName, suffix));
        }

        if (canUseRouter)
        {
            StopLocalProcess();
            if (_remoteRunning
                && string.Equals(_remoteRouterApiUrl, routerApiUrl, StringComparison.OrdinalIgnoreCase)
                && RemoteRoutingMark > 0)
            {
                bool hotOk = await TryHotReloadRemoteAsync(routerApiUrl!, cachedProfiles, providerEntries, ct).ConfigureAwait(false);
                if (hotOk)
                    return true;
            }

            if (_remoteRunning && !string.Equals(_remoteRouterApiUrl, routerApiUrl, StringComparison.OrdinalIgnoreCase))
            {
                await StopAsync(ct).ConfigureAwait(false);
            }

            bool remoteOk = await TryStartRemoteAsync(routerApiUrl!, cachedProfiles, providerEntries, onInfoLog, ct).ConfigureAwait(false);
            if (remoteOk)
                return true;
        }
        else
        {
            await StopAsync(ct).ConfigureAwait(false);
        }

        string exeSrc = !string.IsNullOrWhiteSpace(sourceMihomoExe) && File.Exists(sourceMihomoExe)
            ? sourceMihomoExe
            : AppPaths.DefaultMihomoExe;

        if (!File.Exists(exeSrc))
            return false;

        LocalMihomoService.KillSamePathProcesses(AppPaths.MonitorMihomoExe);
        await Task.Delay(50, ct).ConfigureAwait(false);

        Directory.CreateDirectory(AppPaths.MonitorRuntimeCacheDir);
        MihomoHttpHelper.SyncExecutableCopy(exeSrc, AppPaths.MonitorMihomoExe);

        var (serialPort, workerBasePort, apiPort) = MihomoHttpHelper.AllocateLocalPortBlock(
            DefaultSerialMixedPort,
            DefaultApiPort,
            MaxWorkers,
            excludeSerialStart: LocalMihomoService.SerialMixedPort,
            excludeSerialEnd: LocalMihomoService.WorkerBasePort + LocalMihomoService.MaxWorkers - 1,
            excludeApiPort: LocalMihomoService.ApiPort);
        SerialMixedPort = serialPort;
        WorkerBasePort = workerBasePort;
        ApiPort = apiPort;

        _sessionSecret = Guid.NewGuid().ToString("N");
        IsRemoteRouterMode = false;
        _remoteRunning = false;
        _remoteRouterApiUrl = "";
        ProxyHost = "127.0.0.1";
        RemoteVersionText = "";
        RemoteRoutingMark = 0;
        ReplaceApiClient("127.0.0.1", _sessionSecret);

        foreach (string oldSub in Directory.EnumerateFiles(AppPaths.MonitorRuntimeCacheDir, "sub_*.yaml"))
        {
            try { File.Delete(oldSub); } catch { }
        }
        for (int i = 0; i < cachedProfiles.Count; i++)
        {
            string dst = Path.Combine(AppPaths.MonitorRuntimeCacheDir, providerEntries[i].FileName);
            File.Copy(cachedProfiles[i].Path, dst, overwrite: true);
        }

        string? physicalInterface = MihomoHttpHelper.DetectPhysicalNetworkInterfaceName();

        string configFile = Path.Combine(AppPaths.MonitorRuntimeCacheDir, "config.yaml");
        await File.WriteAllTextAsync(
            configFile,
            BuildConfigYaml(_sessionSecret, providerEntries, interfaceName: physicalInterface),
            Utf8NoBom,
            ct).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = AppPaths.MonitorMihomoExe,
            Arguments = $"-d \"{AppPaths.MonitorRuntimeCacheDir}\" -f \"{configFile}\"",
            WorkingDirectory = AppPaths.MonitorRuntimeCacheDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        MihomoHttpHelper.ClearProxyEnvironmentVariables(psi);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };

        if (!proc.Start())
            return false;

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _process = proc;

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 12)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited) return false;

            if (await TryFetchMonitorNodesOnceAsync(ct).ConfigureAwait(false))
                return true;

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> TryHotReloadRemoteAsync(
        string routerApiUrl,
        List<(SubscriptionProfile Profile, string Path)> cachedProfiles,
        List<(string Name, string FileName, string? Suffix)> providerEntries,
        CancellationToken ct)
    {
        string routerHost = RouterSshService.ExtractHostFromRouterUrl(routerApiUrl);
        string configYaml = BuildConfigYaml(
            _sessionSecret,
            providerEntries,
            bindAddress: routerHost,
            allowLan: true,
            routingMarkPlaceholder: RemoteRoutingMark.ToString());

        var extraFiles = new Dictionary<string, byte[]>();
        for (int i = 0; i < cachedProfiles.Count; i++)
        {
            extraFiles[providerEntries[i].FileName] = await File.ReadAllBytesAsync(cachedProfiles[i].Path, ct).ConfigureAwait(false);
        }

        bool updated = await RouterSshService.UpdateRemoteMihomoFilesAsync(
            routerApiUrl,
            RouterSshService.RemoteMonitorWorkDir,
            configYaml,
            extraFiles,
            ct).ConfigureAwait(false);
        if (!updated) return false;

        try
        {
            string remoteCfgPath = $"{RouterSshService.RemoteMonitorWorkDir}/config.yaml";
            using var content = new StringContent($"{{\"path\":\"{remoteCfgPath}\"}}", Utf8NoBom, "application/json");
            using var resp = await _apiClient.PutAsync("/configs?force=true", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 6)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryFetchMonitorNodesOnceAsync(ct).ConfigureAwait(false))
                return true;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> TryStartRemoteAsync(
        string routerApiUrl,
        List<(SubscriptionProfile Profile, string Path)> cachedProfiles,
        List<(string Name, string FileName, string? Suffix)> providerEntries,
        Action<string>? onInfoLog,
        CancellationToken ct)
    {
        string routerHost = RouterSshService.ExtractHostFromRouterUrl(routerApiUrl);
        SerialMixedPort = DefaultSerialMixedPort;
        WorkerBasePort = DefaultWorkerBasePort;
        ApiPort = DefaultApiPort;
        string secret = Guid.NewGuid().ToString("N");
        string configTemplate = BuildConfigYaml(
            secret,
            providerEntries,
            bindAddress: routerHost,
            allowLan: true,
            routingMarkPlaceholder: RouterSshService.RoutingMarkPlaceholder);

        var extraFiles = new Dictionary<string, byte[]>();
        for (int i = 0; i < cachedProfiles.Count; i++)
        {
            extraFiles[providerEntries[i].FileName] = await File.ReadAllBytesAsync(cachedProfiles[i].Path, ct).ConfigureAwait(false);
        }

        var startRes = await RouterSshService.StartRemoteMihomoAsync(
            routerApiUrl,
            RouterSshService.RemoteMonitorWorkDir,
            configTemplate,
            extraFiles,
            ct).ConfigureAwait(false);

        if (!startRes.Success)
        {
            onInfoLog?.Invoke(LocalizationService.Instance.Format("Log_Mon_RouterFallbackFmt", startRes.ErrorMessage ?? "SSH error"));
            return false;
        }

        _sessionSecret = secret;
        _remoteRouterApiUrl = routerApiUrl;
        ReplaceApiClient(startRes.RouterHost, secret);

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 15)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryFetchMonitorNodesOnceAsync(ct).ConfigureAwait(false))
            {
                IsRemoteRouterMode = true;
                _remoteRunning = true;
                ProxyHost = startRes.RouterHost;
                RemoteVersionText = startRes.VersionText;
                RemoteRoutingMark = startRes.RoutingMark;
                onInfoLog?.Invoke(LocalizationService.Instance.Format(
                    "Log_Mon_RouterStartedFmt",
                    startRes.RouterHost,
                    _localNodes.Count,
                    startRes.RoutingMark));
                return true;
            }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        string logTail = await RouterSshService.ReadRemoteMihomoLogTailAsync(routerApiUrl, RouterSshService.RemoteMonitorWorkDir, 10, ct).ConfigureAwait(false);
        await RouterSshService.StopRemoteMihomoAsync(routerApiUrl, RouterSshService.RemoteMonitorWorkDir, CancellationToken.None).ConfigureAwait(false);
        onInfoLog?.Invoke(LocalizationService.Instance.Format(
            "Log_Mon_RouterFallbackFmt",
            string.IsNullOrWhiteSpace(logTail) ? "API startup timeout" : logTail.Replace('\r', ' ').Replace('\n', ' ')));
        return false;
    }

    private async Task<bool> TryFetchMonitorNodesOnceAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _apiClient.GetAsync("/proxies/MON_GROUP", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("all", out var allEl) || allEl.ValueKind != JsonValueKind.Array)
                return false;

            var nodes = new List<string>();
            var stripMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in allEl.EnumerateArray())
            {
                string? name = item.GetString();
                if (string.IsNullOrWhiteSpace(name)
                    || string.Equals(name, "COMPATIBLE", StringComparison.OrdinalIgnoreCase)
                    || RegionMatcher.IsInfoNode(name))
                    continue;
                nodes.Add(name);

                int idx = name.LastIndexOf(" [", StringComparison.Ordinal);
                if (idx > 0 && name.EndsWith(']'))
                {
                    string baseName = name[..idx];
                    stripMap.TryAdd(baseName, name);
                }
            }

            if (nodes.Count > 0)
            {
                _localNodes = nodes;
                _suffixStripMap = stripMap;
                return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        return false;
    }

    public string? ResolveLocalNodeName(string routerNodeName)
    {
        if (string.IsNullOrWhiteSpace(routerNodeName)) return null;
        if (_localNodes.Contains(routerNodeName, StringComparer.OrdinalIgnoreCase))
            return _localNodes.First(n => string.Equals(n, routerNodeName, StringComparison.OrdinalIgnoreCase));

        if (_suffixStripMap.TryGetValue(routerNodeName, out var matched))
            return matched;

        return _localNodes.FirstOrDefault(n =>
            n.Contains(routerNodeName, StringComparison.OrdinalIgnoreCase)
            || routerNodeName.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ResolveRouterNodeName(string localNodeName, IReadOnlyList<string> routerNodes)
    {
        if (string.IsNullOrWhiteSpace(localNodeName) || routerNodes.Count == 0) return null;

        var exact = routerNodes.FirstOrDefault(r => string.Equals(r, localNodeName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        int idx = localNodeName.LastIndexOf(" [", StringComparison.Ordinal);
        if (idx > 0 && localNodeName.EndsWith(']'))
        {
            string stripped = localNodeName[..idx];
            var byStripped = routerNodes.FirstOrDefault(r => string.Equals(r, stripped, StringComparison.OrdinalIgnoreCase));
            if (byStripped is not null) return byStripped;
        }

        return routerNodes.FirstOrDefault(r =>
            localNodeName.Contains(r, StringComparison.OrdinalIgnoreCase)
            || r.Contains(localNodeName, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> SwitchGroupNodeAsync(string groupName, string localNodeName, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            using var content = MihomoHttpHelper.CreateProxySwitchContent(localNodeName);
            using var resp = await _apiClient.PutAsync($"/proxies/{Uri.EscapeDataString(groupName)}", content, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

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
        RemoteVersionText = "";
        RemoteRoutingMark = 0;
        return (url, RouterSshService.RemoteMonitorWorkDir);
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
        RemoteVersionText = "";
        RemoteRoutingMark = 0;

        if (wasRemote && !string.IsNullOrWhiteSpace(routerUrl))
        {
            await RouterSshService.StopRemoteMihomoAsync(routerUrl, RouterSshService.RemoteMonitorWorkDir, ct).ConfigureAwait(false);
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
        RemoteVersionText = "";
        RemoteRoutingMark = 0;

        if (wasRemote && !string.IsNullOrWhiteSpace(routerUrl))
        {
            RouterSshService.StopRemoteMihomoSync(routerUrl, RouterSshService.RemoteMonitorWorkDir);
        }
    }

    private void StopLocalProcess()
    {
        var proc = Interlocked.Exchange(ref _process, null);
        if (proc is not null)
        {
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
    }

    private static string BuildConfigYaml(
        string secret,
        List<(string Name, string FileName, string? Suffix)> providers,
        string bindAddress = "127.0.0.1",
        bool allowLan = false,
        string? routingMarkPlaceholder = null,
        string? interfaceName = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"mixed-port: {SerialMixedPort}");
        sb.AppendLine($"allow-lan: {(allowLan ? "true" : "false")}");
        sb.AppendLine($"bind-address: {bindAddress}");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: silent");
        sb.AppendLine("ipv6: true");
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
        sb.AppendLine("  ipv6: true");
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
        sb.AppendLine();

        MihomoHttpHelper.AppendWorkerListeners(sb, "MON_IN_", WorkerBasePort, MaxWorkers, "MON_GROUP_", bindAddress);
        sb.AppendLine();

        sb.AppendLine("proxy-providers:");
        var useList = new List<string>();
        foreach (var (name, fileName, suffix) in providers)
        {
            useList.Add(name);
            sb.AppendLine($"  {name}:");
            sb.AppendLine("    type: file");
            sb.AppendLine($"    path: ./{fileName}");
            if (!string.IsNullOrEmpty(suffix))
            {
                sb.AppendLine("    override:");
                sb.AppendLine($"      additional-suffix: \"{suffix}\"");
            }
        }
        sb.AppendLine();

        string useYaml = "[" + string.Join(", ", useList) + "]";
        MihomoHttpHelper.AppendSelectProxyGroups(sb, "MON_GROUP", "MON_GROUP_", MaxWorkers, useYaml, quoteNames: false);
        sb.AppendLine();

        sb.AppendLine("rules:");
        sb.AppendLine("  - MATCH,MON_GROUP");
        return sb.ToString();
    }

    public void Dispose()
    {
        Stop();
        _apiClient.Dispose();
    }
}

