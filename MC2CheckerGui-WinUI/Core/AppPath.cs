using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MC2CheckerGui.Core;

public static class AppPaths
{
    public static string BaseDir => AppContext.BaseDirectory;
    public static string SettingsFile => Path.Combine(BaseDir, "settings.json");
    public static string TabsSessionFile => Path.Combine(BaseDir, "tabs_session.json");
    public static string AutoMonitorStateFile => Path.Combine(BaseDir, "auto_monitor_state.json");
    public static string YamlDir => Path.Combine(BaseDir, "yaml");
    public static string LogsDir => Path.Combine(BaseDir, "logs");
    public static string ToolsDir => Path.Combine(BaseDir, "tools");
    public static string DefaultMihomoExe => Path.Combine(ToolsDir, "mihomo.exe");
    public static string CheckerRuntimeCacheDir => Path.Combine(ToolsDir, "runtime_cache");
    public static string CheckerMihomoExe => Path.Combine(CheckerRuntimeCacheDir, "mihomo_checker.exe");
    public static string MonitorRuntimeCacheDir => Path.Combine(ToolsDir, "monitor_runtime_cache");
    public static string MonitorMihomoExe => Path.Combine(MonitorRuntimeCacheDir, "mihomo_monitor.exe");
    public static string RemoteEditDir => Path.Combine(ToolsDir, "remote_edit");
    public static string ToolsMetaFile => Path.Combine(ToolsDir, "tools_meta.json");
    public static string SshConfigFile => Path.Combine(ToolsDir, "ssh_config.json");
    public static string TgConfigFile => Path.Combine(ToolsDir, "tg_config.json");
    public static string TgSessionFile => Path.Combine(ToolsDir, "tg_session.dat");
    public static string YouTubeCookiesFile => Path.Combine(ToolsDir, "youtube_cookies.txt");
    public static string YouTubeCookiesBackupFile => Path.Combine(ToolsDir, "bak", "youtube_cookies.txt");
    public static string YouTubeWebViewProfileDir => Path.Combine(ToolsDir, "yt_webview_profile");

    public static string GetSubCacheFile(string url)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(url.Trim());
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        var hex = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        return Path.Combine(YamlDir, $"sub_{hex}.yaml");
    }
}

public static partial class NaturalSortComparer
{
    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string psz1, string psz2);

    public static int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        if (OperatingSystem.IsWindows())
        {
            return StrCmpLogicalW(a, b);
        }
        return StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }
}