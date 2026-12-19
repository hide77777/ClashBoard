using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text;
using System.Text.Json;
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

    /// <summary>ローカルプロキシ経由の HttpClient をオプション指定で生成する</summary>
    public static HttpClient CreateProxyClient(
        int port,
        TimeSpan timeout,
        bool disableConnectionPooling = false,
        bool enableDecompression = false,
        bool addAcceptLanguage = false,
        bool ignoreSslErrors = false,
        int? maxAutomaticRedirections = null)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(3)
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
        string proxyPrefix)
    {
        sb.AppendLine("listeners:");
        for (int w = 0; w < maxWorkers; w++)
        {
            sb.AppendLine($"  - name: {namePrefix}{w}");
            sb.AppendLine("    type: mixed");
            sb.AppendLine($"    port: {workerBasePort + w}");
            sb.AppendLine("    listen: 127.0.0.1");
            sb.AppendLine($"    proxy: {proxyPrefix}{w}");
        }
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

