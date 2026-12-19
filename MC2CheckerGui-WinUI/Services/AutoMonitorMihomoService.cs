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
    public const int SerialMixedPort = 17950;
    public const int WorkerBasePort = 17951;
    public const int MaxWorkers = 48;
    public const int ApiPort = 19091;
    public static string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly HttpClient _apiClient;
    private Process? _process;
    private string _sessionSecret = "";
    private List<string> _localNodes = new();
    private Dictionary<string, string> _suffixStripMap = new(StringComparer.OrdinalIgnoreCase);

    public bool IsRunning => _process is { HasExited: false };
    public IReadOnlyList<string> LocalNodes => _localNodes;

    public AutoMonitorMihomoService()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        _apiClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(ApiBaseUrl),
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public async Task<bool> StartOrReloadAsync(
        string? sourceMihomoExe,
        IReadOnlyList<SubscriptionProfile> profiles,
        CancellationToken ct = default)
    {
        string exeSrc = !string.IsNullOrWhiteSpace(sourceMihomoExe) && File.Exists(sourceMihomoExe)
            ? sourceMihomoExe
            : AppPaths.DefaultMihomoExe;

        if (!File.Exists(exeSrc))
            return false;

        var cachedProfiles = profiles
            .Select(p => (Profile: p, Path: AppPaths.GetSubCacheFile(p.Url)))
            .Where(x => File.Exists(x.Path))
            .ToList();

        if (cachedProfiles.Count == 0)
            return false;

        Stop();
        KillSamePathProcesses(AppPaths.MonitorMihomoExe);
        await Task.Delay(50, ct);

        Directory.CreateDirectory(AppPaths.MonitorRuntimeCacheDir);
        SyncMonitorExecutable(exeSrc, AppPaths.MonitorMihomoExe);

        _sessionSecret = Guid.NewGuid().ToString("N");
        _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _sessionSecret);

        var providerEntries = new List<(string Name, string FileName, string? Suffix)>();
        bool multi = cachedProfiles.Count > 1;
        for (int i = 0; i < cachedProfiles.Count; i++)
        {
            string fileName = $"sub_{i}.yaml";
            string dst = Path.Combine(AppPaths.MonitorRuntimeCacheDir, fileName);
            File.Copy(cachedProfiles[i].Path, dst, overwrite: true);

            string? suffix = multi ? $" [{cachedProfiles[i].Profile.Name}]" : null;
            providerEntries.Add(($"sub_{i}", fileName, suffix));
        }

        string configFile = Path.Combine(AppPaths.MonitorRuntimeCacheDir, "config.yaml");
        await File.WriteAllTextAsync(configFile, BuildConfigYaml(_sessionSecret, providerEntries), Utf8NoBom, ct);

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

            try
            {
                using var resp = await _apiClient.GetAsync("/proxies/MON_GROUP", ct);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                    if (doc.RootElement.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.Array)
                    {
                        var nodes = new List<string>();
                        var stripMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var item in allEl.EnumerateArray())
                        {
                            string? name = item.GetString();
                            if (string.IsNullOrWhiteSpace(name) || RegionMatcher.IsInfoNode(name)) continue;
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
                }
            }
            catch { }

            await Task.Delay(150, ct);
        }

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
            string json = JsonSerializer.Serialize(new ProxySwitchPayload { Name = localNodeName }, AppJsonContext.Compact.ProxySwitchPayload);
            using var content = new StringContent(json, Utf8NoBom, "application/json");
            using var resp = await _apiClient.PutAsync($"/proxies/{Uri.EscapeDataString(groupName)}", content, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        var proc = _process;
        _process = null;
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

    private static void SyncMonitorExecutable(string src, string dst)
    {
        var srcInfo = new FileInfo(src);
        var dstInfo = new FileInfo(dst);
        if (dstInfo.Exists && dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
            return;
        File.Copy(src, dst, overwrite: true);
    }

    private static void KillSamePathProcesses(string exePath)
    {
        try
        {
            string fullTarget = Path.GetFullPath(exePath);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
            {
                try
                {
                    if (string.Equals(p.MainModule?.FileName, fullTarget, StringComparison.OrdinalIgnoreCase))
                        p.Kill(entireProcessTree: true);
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

    private static string BuildConfigYaml(string secret, List<(string Name, string FileName, string? Suffix)> providers)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"mixed-port: {SerialMixedPort}");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: silent");
        sb.AppendLine("ipv6: true");
        sb.AppendLine($"external-controller: 127.0.0.1:{ApiPort}");
        sb.AppendLine($"secret: \"{secret}\"");
        sb.AppendLine();

        sb.AppendLine("listeners:");
        for (int i = 0; i < MaxWorkers; i++)
        {
            sb.AppendLine($"  - name: MON_IN_{i}");
            sb.AppendLine("    type: mixed");
            sb.AppendLine($"    port: {WorkerBasePort + i}");
            sb.AppendLine("    listen: 127.0.0.1");
            sb.AppendLine($"    proxy: MON_GROUP_{i}");
        }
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
        sb.AppendLine("proxy-groups:");
        sb.AppendLine("  - name: MON_GROUP");
        sb.AppendLine("    type: select");
        sb.AppendLine($"    use: {useYaml}");
        for (int i = 0; i < MaxWorkers; i++)
        {
            sb.AppendLine($"  - name: MON_GROUP_{i}");
            sb.AppendLine("    type: select");
            sb.AppendLine($"    use: {useYaml}");
        }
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

