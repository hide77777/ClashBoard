using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

public sealed partial class SubscriptionService
{
    [GeneratedRegex(@"(upload|download|total|expire)\s*=\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex RxUserInfo();

    [GeneratedRegex(@"filename\*=UTF-8''([^;\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RxFilenameStar();

    [GeneratedRegex(@"filename=""?([^"";\r\n]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex RxFilenamePlain();

    public async Task<byte[]> DownloadSubscriptionAsync(SubscriptionProfile profile, CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("clash-verge/v1.7.7");

        using var resp = await client.GetAsync(profile.Url.Trim(), ct);
        resp.EnsureSuccessStatusCode();

        byte[] yamlBytes = await resp.Content.ReadAsByteArrayAsync(ct);

        ParseUserInfoHeaders(resp, profile);
        string? detectedName = ExtractProfileName(resp, yamlBytes);
        if (!string.IsNullOrWhiteSpace(detectedName))
            profile.Name = detectedName;

        profile.LastUpdated = DateTime.Now;

        Directory.CreateDirectory(AppPaths.YamlDir);
        string cacheFile = AppPaths.GetSubCacheFile(profile.Url);
        await File.WriteAllBytesAsync(cacheFile, yamlBytes, ct);

        return yamlBytes;
    }

    public static async Task<byte[]?> TryLoadCachedYamlAsync(string url, CancellationToken ct = default)
    {
        string cacheFile = AppPaths.GetSubCacheFile(url);
        if (!File.Exists(cacheFile)) return null;
        return await File.ReadAllBytesAsync(cacheFile, ct);
    }

    public static (List<string> ValidNodes, int ExcludedCount) FilterValidNodes(IEnumerable<string> rawNodes)
    {
        var valid = new List<string>();
        int excluded = 0;
        foreach (var node in rawNodes)
        {
            if (string.IsNullOrWhiteSpace(node)) continue;
            if (RegionMatcher.IsInfoNode(node))
            {
                excluded++;
                continue;
            }
            valid.Add(node);
        }
        return (valid, excluded);
    }

    private static void ParseUserInfoHeaders(HttpResponseMessage resp, SubscriptionProfile profile)
    {
        IEnumerable<string>? values = null;
        if (!resp.Headers.TryGetValues("subscription-userinfo", out values)
            && !resp.Content.Headers.TryGetValues("subscription-userinfo", out values))
            return;

        string joined = string.Join("; ", values);
        foreach (Match m in RxUserInfo().Matches(joined))
        {
            if (!long.TryParse(m.Groups[2].Value, out long val)) continue;
            switch (m.Groups[1].Value.ToLowerInvariant())
            {
                case "upload": profile.UploadBytes = val; break;
                case "download": profile.DownloadBytes = val; break;
                case "total": profile.TotalBytes = val; break;
                case "expire": profile.ExpireUnix = val; break;
            }
        }
    }

    private static string? ExtractProfileName(HttpResponseMessage resp, byte[] yamlBytes)
    {
        // 1. profile-title ヘッダ
        if (resp.Headers.TryGetValues("profile-title", out var titleVals)
            || resp.Content.Headers.TryGetValues("profile-title", out titleVals))
        {
            string raw = titleVals.FirstOrDefault()?.Trim() ?? "";
            if (!string.IsNullOrEmpty(raw))
            {
                if (raw.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        byte[] decoded = Convert.FromBase64String(raw[7..].Trim());
                        string utf8 = Encoding.UTF8.GetString(decoded).Trim();
                        if (!string.IsNullOrWhiteSpace(utf8)) return utf8;
                    }
                    catch { /* デコード失敗時は次へ */ }
                }
                else
                {
                    return raw;
                }
            }
        }

        // 2. Content-Disposition
        if (resp.Content.Headers.TryGetValues("Content-Disposition", out var dispVals))
        {
            string disp = string.Join("; ", dispVals);
            var mStar = RxFilenameStar().Match(disp);
            if (mStar.Success)
            {
                string decoded = Uri.UnescapeDataString(mStar.Groups[1].Value.Trim());
                string stem = Path.GetFileNameWithoutExtension(decoded).Trim();
                if (!string.IsNullOrWhiteSpace(stem)) return stem;
            }

            var mPlain = RxFilenamePlain().Match(disp);
            if (mPlain.Success)
            {
                string decoded = Uri.UnescapeDataString(mPlain.Groups[1].Value.Trim());
                string stem = Path.GetFileNameWithoutExtension(decoded).Trim();
                if (!string.IsNullOrWhiteSpace(stem)) return stem;
            }
        }

        // 3. 本文先頭4096バイトの proxy-groups: 以降の最初の - name:
        int scanLen = Math.Min(4096, yamlBytes.Length);
        string headText = Encoding.UTF8.GetString(yamlBytes, 0, scanLen);
        int pgIdx = headText.IndexOf("proxy-groups:", StringComparison.Ordinal);
        if (pgIdx >= 0)
        {
            string afterPg = headText[(pgIdx + "proxy-groups:".Length)..];
            using var reader = new StringReader(afterPg);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("- name:", StringComparison.Ordinal))
                {
                    string val = trimmed["- name:".Length..].Trim().Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(val)) return val;
                    break;
                }
            }
        }

        return null;
    }
}