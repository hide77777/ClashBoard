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
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

public sealed class LocalMihomoService : IDisposable
{
    public const int SerialMixedPort = 17890;
    public const int WorkerBasePort = 17891;
    public const int MaxWorkers = 48;
    public const int ApiPort = 19090;
    public static string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly ConcurrentQueue<string> _recentLogs = new();
    private readonly HttpClient _apiClient;
    private Process? _process;
    private string _sessionSecret = "";

    public bool IsRunning => _process is { HasExited: false };
    public string SessionSecret => _sessionSecret;
    public HttpClient ApiClient => _apiClient;

    public LocalMihomoService()
    {
        _apiClient = MihomoHttpHelper.CreateDirectApiClient(ApiBaseUrl);
    }

    public async Task<List<string>> StartAndFetchNodesAsync(
        string mihomoExePath,
        byte[] subscriptionYamlBytes,
        string measureIpMode,
        int startupTimeoutSec = 10,
        CancellationToken ct = default)
    {
        Stop();
        KillSamePathProcesses(mihomoExePath);
        await Task.Delay(50, ct);

        while (_recentLogs.TryDequeue(out _)) { }

        _sessionSecret = Guid.NewGuid().ToString("N");
        _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _sessionSecret);

        string exeDir = Path.GetDirectoryName(Path.GetFullPath(mihomoExePath)) ?? AppContext.BaseDirectory;
        string workDir = Path.Combine(exeDir, "runtime_cache");
        Directory.CreateDirectory(workDir);

        string subNodesFile = Path.Combine(workDir, "sub_nodes.yaml");
        string configFile = Path.Combine(workDir, "config.yaml");

        await File.WriteAllBytesAsync(subNodesFile, subscriptionYamlBytes, ct);
        await File.WriteAllTextAsync(configFile, BuildConfigYaml(_sessionSecret, measureIpMode), Utf8NoBom, ct);

        var psi = new ProcessStartInfo
        {
            FileName = mihomoExePath,
            Arguments = $"-d \"{workDir}\" -f \"{configFile}\"",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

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

                try
                {
                    using var resp = await _apiClient.GetAsync("/proxies/TEST_GROUP", ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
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
                        return nodes;
                    }
                    lastError = $"HTTP {(int)resp.StatusCode}";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }

                await Task.Delay(50, ct);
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

    public async Task<bool> SwitchNodeAsync(string groupName, string nodeName, int delayAfterSwitchMs = 35, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        try
        {
            string url = $"/proxies/{Uri.EscapeDataString(groupName)}";
            using var content = MihomoHttpHelper.CreateProxySwitchContent(nodeName);
            using var resp = await _apiClient.PutAsync(url, content, ct);
            if (!resp.IsSuccessStatusCode) return false;

            if (delayAfterSwitchMs > 0)
                await Task.Delay(delayAfterSwitchMs, ct);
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
            using var resp = await _apiClient.DeleteAsync("/connections", ct);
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

    public static HttpClient CreateProxyHttpClient(double timeoutSeconds, int port = SerialMixedPort)
        => MihomoHttpHelper.CreateProxyClient(
            port,
            TimeSpan.FromSeconds(Math.Max(0.5, timeoutSeconds)),
            disableConnectionPooling: true,
            enableDecompression: true,
            addAcceptLanguage: true,
            ignoreSslErrors: false,
            maxAutomaticRedirections: 8);

    public void Stop()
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

    private static string BuildConfigYaml(string secret, string measureIpMode)
    {
        bool enableIpv6 = measureIpMode.Equals("IPV6", StringComparison.OrdinalIgnoreCase)
                       || measureIpMode.Equals("DUAL", StringComparison.OrdinalIgnoreCase);
        string ipv6Str = enableIpv6 ? "true" : "false";
        string ipVer = enableIpv6 ? "dual" : "ipv4";

        var sb = new StringBuilder(8192);
        sb.AppendLine($"mixed-port: {SerialMixedPort}");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("bind-address: 127.0.0.1");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: silent");
        sb.AppendLine($"ipv6: {ipv6Str}");
        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  enhanced-mode: redir-host");
        sb.AppendLine($"  ipv6: {ipv6Str}");
        sb.AppendLine("  default-nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        sb.AppendLine("  proxy-server-nameserver:");
        sb.AppendLine("    - 223.5.5.5");
        sb.AppendLine("    - 119.29.29.29");
        sb.AppendLine("    - system");
        sb.AppendLine("  nameserver:");
        sb.AppendLine("    - https://1.1.1.1/dns-query");
        sb.AppendLine("    - https://dns.google/dns-query");
        sb.AppendLine($"external-controller: 127.0.0.1:{ApiPort}");
        sb.AppendLine($"secret: \"{secret}\"");

        MihomoHttpHelper.AppendWorkerListeners(sb, "in_", WorkerBasePort, MaxWorkers, "TEST_GROUP_");

        sb.AppendLine("proxy-providers:");
        sb.AppendLine("  sub:");
        sb.AppendLine("    type: file");
        sb.AppendLine("    path: ./sub_nodes.yaml");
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