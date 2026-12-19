using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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

public sealed record MihomoReleaseInfo(string TagName, DateTimeOffset? PublishedAt, string AssetName, string DownloadUrl);
public sealed record DownloadProgressInfo(double SpeedBytesPerSec, double TotalMb, double ElapsedSeconds);

public sealed class ToolDownloadService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/MetaCubeX/mihomo/releases/latest";

    public static string? ResolveMihomoPath(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.MihomoPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(settings.MihomoPath.Trim());
            string full = Path.IsPathRooted(expanded) ? expanded : Path.GetFullPath(Path.Combine(AppPaths.BaseDir, expanded));
            if (File.Exists(full)) return full;
        }

        if (File.Exists(AppPaths.DefaultMihomoExe))
            return AppPaths.DefaultMihomoExe;

        return null;
    }

    public static ToolMetadata? LoadToolMetadata()
    {
        try
        {
            if (!File.Exists(AppPaths.ToolsMetaFile)) return null;
            string json = File.ReadAllText(AppPaths.ToolsMetaFile, Utf8NoBom);
            return JsonSerializer.Deserialize(json, AppJsonContext.Compact.ToolMetadata);
        }
        catch { return null; }
    }

    public static void SaveToolMetadata(ToolMetadata meta)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ToolsDir);
            string json = JsonSerializer.Serialize(meta, AppJsonContext.Indented.ToolMetadata);
            File.WriteAllText(AppPaths.ToolsMetaFile, json, Utf8NoBom);
        }
        catch { }
    }

    public async Task<MihomoReleaseInfo?> FetchLatestReleaseAsync(CancellationToken ct = default)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var resp = await client.GetAsync(LatestReleaseApiUrl, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(pubProp.GetString(), out var dt))
        {
            publishedAt = dt;
        }

        if (!root.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("GitHub release assets not found.");

        foreach (var asset in assetsProp.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            string url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

            if (name.Contains("windows", StringComparison.OrdinalIgnoreCase)
                && name.Contains("amd64", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("compatible", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return new MihomoReleaseInfo(tag, publishedAt, name, url);
            }
        }

        throw new InvalidOperationException("Compatible windows-amd64 asset not found in latest release.");
    }

    public static bool IsUpdateAvailable(string? localExePath, MihomoReleaseInfo? latest)
    {
        if (latest is null || string.IsNullOrEmpty(localExePath) || !File.Exists(localExePath))
            return false;

        var meta = LoadToolMetadata();
        if (!string.IsNullOrWhiteSpace(meta?.Mihomo?.Version) && !string.IsNullOrWhiteSpace(latest.TagName))
        {
            string localVer = meta.Mihomo.Version.Trim().TrimStart('v', 'V');
            string remoteVer = latest.TagName.Trim().TrimStart('v', 'V');
            return !string.Equals(localVer, remoteVer, StringComparison.OrdinalIgnoreCase);
        }

        if (latest.PublishedAt.HasValue)
        {
            var localWriteUtc = File.GetLastWriteTimeUtc(localExePath);
            return latest.PublishedAt.Value.UtcDateTime > localWriteUtc.AddMinutes(5);
        }

        return false;
    }

    public async Task<string> DownloadAndInstallMihomoAsync(
        MihomoReleaseInfo release,
        int uiIntervalMs,
        Action<DownloadProgressInfo>? onProgress,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        string zipPath = Path.Combine(AppPaths.ToolsDir, release.AssetName);
        string extractDir = Path.Combine(AppPaths.ToolsDir, "_mihomo_extract");
        string targetExe = AppPaths.DefaultMihomoExe;

        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MC2CheckerGui/1.0");

        using var resp = await client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
        await using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            byte[] buffer = new byte[65536];
            long totalRead = 0;
            long intervalBytes = 0;
            var swTotal = Stopwatch.StartNew();
            var swInterval = Stopwatch.StartNew();
            double intervalSecThreshold = Math.Max(0.1, uiIntervalMs / 1000.0);

            while (true)
            {
                int n = await remoteStream.ReadAsync(buffer, ct);
                if (n == 0) break;

                await fileStream.WriteAsync(buffer.AsMemory(0, n), ct);
                totalRead += n;
                intervalBytes += n;

                if (swInterval.Elapsed.TotalSeconds >= intervalSecThreshold)
                {
                    double dt = swInterval.Elapsed.TotalSeconds;
                    double speed = intervalBytes / dt;
                    double totalMb = totalRead / 1048576.0;
                    onProgress?.Invoke(new DownloadProgressInfo(speed, totalMb, swTotal.Elapsed.TotalSeconds));
                    intervalBytes = 0;
                    swInterval.Restart();
                }
            }

            if (totalRead > 0)
            {
                double totalSec = Math.Max(0.05, swTotal.Elapsed.TotalSeconds);
                onProgress?.Invoke(new DownloadProgressInfo(totalRead / totalSec, totalRead / 1048576.0, totalSec));
            }
        }

        try
        {
            if (Directory.Exists(extractDir))
                Directory.Delete(extractDir, recursive: true);

            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            string? extractedExe = Directory.EnumerateFiles(extractDir, "*.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrEmpty(extractedExe))
                throw new FileNotFoundException("No .exe found inside downloaded mihomo archive.");

            File.Copy(extractedExe, targetExe, overwrite: true);

            if (release.PublishedAt.HasValue)
            {
                File.SetLastWriteTimeUtc(targetExe, release.PublishedAt.Value.UtcDateTime);
            }

            SaveToolMetadata(new ToolMetadata
            {
                Mihomo = new ToolReleaseInfo
                {
                    Version = release.TagName,
                    ReleaseDate = release.PublishedAt
                }
            });
        }
        finally
        {
            try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true); } catch { }
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
        }

        return targetExe;
    }

    public static string FormatProgressText(DownloadProgressInfo p)
    {
        string speedStr = p.SpeedBytesPerSec >= 1048576.0
            ? $"{p.SpeedBytesPerSec / 1048576.0:F2} MB/s"
            : $"{p.SpeedBytesPerSec / 1024.0:F1} KB/s";
        return $"{speedStr} ({p.TotalMb:F1} MB / {p.ElapsedSeconds:F1}s)";
    }
}