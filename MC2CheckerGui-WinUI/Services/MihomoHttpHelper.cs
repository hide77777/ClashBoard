using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

/// <summary>Mihomo API / ローカルプロキシ用 HttpClient・ペイロード・YAML 共通ヘルパー</summary>
internal static class MihomoHttpHelper
{
    public const string DefaultBrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>プロキシを経由しない Mihomo / ルーター API 用 HttpClient を生成する</summary>
    public static HttpClient CreateDirectApiClient(string? baseUrl = null, int timeoutSeconds = 5, int connectTimeoutSeconds = 3)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutSeconds)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds)
        };
        if (!string.IsNullOrWhiteSpace(baseUrl))
            client.BaseAddress = new Uri(baseUrl);
        return client;
    }

    /// <summary>プロキシ経由の HttpClient をオプション指定で生成する（ローカル / ルーター両対応）</summary>
    public static HttpClient CreateProxyClient(
        int port,
        TimeSpan timeout,
        bool disableConnectionPooling = false,
        bool enableDecompression = false,
        bool addAcceptLanguage = false,
        bool ignoreSslErrors = false,
        int? maxAutomaticRedirections = null,
        string host = "127.0.0.1")
    {
        string proxyHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://{proxyHost}:{port}"),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(timeout.TotalSeconds, 3.0, 10.0))
        };

        if (maxAutomaticRedirections.HasValue)
        {
            handler.AllowAutoRedirect = true;
            handler.MaxAutomaticRedirections = maxAutomaticRedirections.Value;
        }
        if (disableConnectionPooling)
        {
            handler.PooledConnectionLifetime = TimeSpan.Zero;
        }
        if (enableDecompression)
        {
            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;
        }
        if (ignoreSslErrors)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            };
        }

        var client = new HttpClient(handler) { Timeout = timeout };
        if (disableConnectionPooling)
        {
            client.DefaultRequestHeaders.ConnectionClose = true;
        }
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DefaultBrowserUserAgent);
        if (addAcceptLanguage)
        {
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        }
        return client;
    }

    /// <summary>プロキシノード切替 PUT 用の JSON コンテンツを生成する</summary>
    public static StringContent CreateProxySwitchContent(string nodeName)
    {
        string json = JsonSerializer.Serialize(
            new ProxySwitchPayload { Name = nodeName },
            AppJsonContext.Compact.ProxySwitchPayload);
        return new StringContent(json, Utf8NoBom, "application/json");
    }

    /// <summary>Mihomo の並列ワーカー用 mixed リスナー定義を追記する</summary>
    public static void AppendWorkerListeners(
        StringBuilder sb,
        string namePrefix,
        int workerBasePort,
        int maxWorkers,
        string proxyPrefix,
        string listenAddress = "127.0.0.1")
    {
        string listen = string.IsNullOrWhiteSpace(listenAddress) ? "127.0.0.1" : listenAddress.Trim();
        sb.AppendLine("listeners:");
        for (int w = 0; w < maxWorkers; w++)
        {
            sb.AppendLine($"  - name: {namePrefix}{w}");
            sb.AppendLine("    type: mixed");
            sb.AppendLine($"    port: {workerBasePort + w}");
            sb.AppendLine($"    listen: {listen}");
            sb.AppendLine($"    proxy: {proxyPrefix}{w}");
        }
    }

    private static readonly Regex VirtualAdapterRegex = new(
        @"(^|[^a-z0-9])(wintun|utun\d*|tun\d*|tap|clash|mihomo|meta|sing-?box|wireguard|tailscale|zerotier|openvpn|vethernet|hyper-v|vmware|virtualbox|vbox|wsl|docker|npcap|loopback|bluetooth|teredo|isatap|miniport|pseudo|flclash|nekoray|v2ray|xray|shadowsocks|nordlynx|mullvad|proton|warp|radmin|hamachi)([^a-z0-9]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ProxyEnvKeys =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy"
    ];

    /// <summary>子プロセス起動時にシステム/環境変数のプロキシ設定を引き継がないよう除去する</summary>
    public static void ClearProxyEnvironmentVariables(ProcessStartInfo psi)
    {
        foreach (string key in ProxyEnvKeys)
        {
            psi.Environment.Remove(key);
        }
    }

    /// <summary>実行ファイルを専用キャッシュパスへ同期コピーする（サイズ・更新日時一致時はスキップ）</summary>
    public static void SyncExecutableCopy(string src, string dst)
    {
        string? dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var srcInfo = new FileInfo(src);
        var dstInfo = new FileInfo(dst);
        if (dstInfo.Exists && dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
            return;
        File.Copy(src, dst, overwrite: true);
    }

    /// <summary>YAML スカラー値をダブルクォートで安全にエスケープする</summary>
    public static string QuoteYamlString(string value)
        => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Clash Verge 等の TUN / 仮想アダプターを除外し、アクティブな物理ネットワークインターフェース名を自動検出する。
    /// 適切な物理 NIC が見つからない場合は null を返す。
    /// </summary>
    public static string? DetectPhysicalNetworkInterfaceName()
    {
        try
        {
            var candidates = new List<(string Name, int Priority, long Speed)>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                if (string.IsNullOrWhiteSpace(nic.Name))
                    continue;
                if (VirtualAdapterRegex.IsMatch(nic.Name) || VirtualAdapterRegex.IsMatch(nic.Description))
                    continue;

                IPInterfaceProperties ipProps;
                try
                {
                    ipProps = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                // Fake-IP 帯 (198.18.0.0/15) を持つアダプターは TUN/VPN とみなして除外
                bool hasFakeIp = false;
                bool hasValidIpv4 = false;
                foreach (var ua in ipProps.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 198 && (b[1] == 18 || b[1] == 19))
                    {
                        hasFakeIp = true;
                        break;
                    }
                    // 127.x.x.x / 169.254.x.x (APIPA) は除外
                    if (b[0] != 127 && !(b[0] == 169 && b[1] == 254))
                    {
                        hasValidIpv4 = true;
                    }
                }
                if (hasFakeIp || !hasValidIpv4)
                    continue;

                bool hasIpv4Gateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.Any.Equals(g.Address));
                if (!hasIpv4Gateway)
                    continue;

                int priority = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => 0,
                    NetworkInterfaceType.Wireless80211 => 1,
                    _ => 2
                };

                candidates.Add((nic.Name, priority, nic.Speed));
            }

            if (candidates.Count == 0)
                return null;

            return candidates
                .OrderBy(c => c.Priority)
                .ThenByDescending(c => c.Speed)
                .First()
                .Name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// ローカル起動用に競合しないポートブロック (SerialMixedPort, WorkerBasePort, ApiPort) を確保する。
    /// 既定ポートがすべて空いていればそのまま返し、使用中なら空きブロックへ自動シフトする。
    /// </summary>
    public static (int SerialPort, int WorkerBasePort, int ApiPort) AllocateLocalPortBlock(
        int defaultSerialPort,
        int defaultApiPort,
        int maxWorkers,
        int excludeSerialStart = -1,
        int excludeSerialEnd = -1,
        int excludeApiPort = -1)
    {
        var usedPorts = new HashSet<int>();
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var ep in props.GetActiveTcpListeners())
                usedPorts.Add(ep.Port);
            foreach (var ep in props.GetActiveUdpListeners())
                usedPorts.Add(ep.Port);
        }
        catch
        {
            // 取得失敗時は既定ポートをそのまま使用
            return (defaultSerialPort, defaultSerialPort + 1, defaultApiPort);
        }

        bool IsBlockFree(int serialPort, int apiPort)
        {
            int serialEnd = serialPort + maxWorkers;
            if (serialPort < 1024 || serialEnd > 65000 || apiPort < 1024 || apiPort > 65000)
                return false;
            if (apiPort >= serialPort && apiPort <= serialEnd)
                return false;

            if (excludeApiPort > 0 && (apiPort == excludeApiPort || (excludeApiPort >= serialPort && excludeApiPort <= serialEnd)))
                return false;
            if (excludeSerialStart > 0 && excludeSerialEnd >= excludeSerialStart)
            {
                bool overlaps = serialPort <= excludeSerialEnd && serialEnd >= excludeSerialStart;
                if (overlaps || (apiPort >= excludeSerialStart && apiPort <= excludeSerialEnd))
                    return false;
            }

            if (usedPorts.Contains(apiPort))
                return false;
            for (int p = serialPort; p <= serialEnd; p++)
            {
                if (usedPorts.Contains(p))
                    return false;
            }
            return true;
        }

        if (IsBlockFree(defaultSerialPort, defaultApiPort))
            return (defaultSerialPort, defaultSerialPort + 1, defaultApiPort);

        for (int step = 1; step <= 80; step++)
        {
            int candidateSerial = defaultSerialPort + step * 100;
            int candidateApi = defaultApiPort + step * 10;
            if (IsBlockFree(candidateSerial, candidateApi))
                return (candidateSerial, candidateSerial + 1, candidateApi);
        }

        return (defaultSerialPort, defaultSerialPort + 1, defaultApiPort);
    }

    /// <summary>Mihomo のメイン＋並列ワーカー用 select プロキシグループ定義を追記する</summary>
    public static void AppendSelectProxyGroups(
        StringBuilder sb,
        string mainGroupName,
        string workerGroupPrefix,
        int maxWorkers,
        string useYaml,
        bool quoteNames)
    {
        string q = quoteNames ? "\"" : "";
        sb.AppendLine("proxy-groups:");
        sb.AppendLine($"  - name: {q}{mainGroupName}{q}");
        sb.AppendLine("    type: select");
        sb.AppendLine($"    use: {useYaml}");
        for (int w = 0; w < maxWorkers; w++)
        {
            sb.AppendLine($"  - name: {q}{workerGroupPrefix}{w}{q}");
            sb.AppendLine("    type: select");
            sb.AppendLine($"    use: {useYaml}");
        }
    }
}

