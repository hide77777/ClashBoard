using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

public static class StorageService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                string json = File.ReadAllText(AppPaths.SettingsFile, Utf8NoBom);
                var settings = JsonSerializer.Deserialize(json, AppJsonContext.Compact.AppSettings);
                if (settings is not null)
                {
                    settings.Normalize();
                    MigrateLegacyHistory(settings);
                    return settings;
                }
            }
        }
        catch { /* 読込失敗は握りつぶし */ }

        var def = new AppSettings();
        def.Normalize();
        return def;
    }

    public static void SaveSettings(AppSettings settings)
    {
        try
        {
            settings.Normalize();
            string json = JsonSerializer.Serialize(settings, AppJsonContext.Indented.AppSettings);
            File.WriteAllText(AppPaths.SettingsFile, json, Utf8NoBom);
        }
        catch { /* 保存失敗は握りつぶし */ }
    }

    public static TabsSessionData? LoadTabsSession()
    {
        try
        {
            if (!File.Exists(AppPaths.TabsSessionFile)) return null;
            string json = File.ReadAllText(AppPaths.TabsSessionFile, Utf8NoBom);
            return JsonSerializer.Deserialize(json, AppJsonContext.Compact.TabsSessionData);
        }
        catch { return null; }
    }

    public static void SaveTabsSession(TabsSessionData data)
    {
        try
        {
            string json = JsonSerializer.Serialize(data, AppJsonContext.Compact.TabsSessionData);
            File.WriteAllText(AppPaths.TabsSessionFile, json, Utf8NoBom);
        }
        catch { }
    }

    public static bool SaveResultFile(string filePath, SavedResultFile data)
    {
        try
        {
            string json = JsonSerializer.Serialize(data, AppJsonContext.Indented.SavedResultFile);
            File.WriteAllText(filePath, json, Utf8NoBom);
            return true;
        }
        catch { return false; }
    }

    public static SavedResultFile? LoadAndValidateResultFile(string filePath)
    {
        try
        {
            string json = File.ReadAllText(filePath, Utf8NoBom);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("Format", out var fmtProp) || fmtProp.ValueKind != JsonValueKind.String || fmtProp.GetString() != "MC2CheckerResult")
                return null;
            if (!root.TryGetProperty("Version", out var verProp) || verProp.ValueKind != JsonValueKind.Number || verProp.GetInt32() < 1)
                return null;
            if (!root.TryGetProperty("Results", out var resProp) || resProp.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var item in resProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return null;
                if (!item.TryGetProperty("Node", out var n) || n.ValueKind == JsonValueKind.Null) return null;
                if (!item.TryGetProperty("Status", out var s) || s.ValueKind == JsonValueKind.Null) return null;
            }

            return JsonSerializer.Deserialize(json, AppJsonContext.Compact.SavedResultFile);
        }
        catch { return null; }
    }

    private static void MigrateLegacyHistory(AppSettings settings)
    {
        if (settings.Profiles is { Count: > 0 } || settings.SubUrlHistory is not { Count: > 0 }) return;
        settings.Profiles = new List<SubscriptionProfile>();
        int idx = 1;
        foreach (var url in settings.SubUrlHistory)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            settings.Profiles.Add(new SubscriptionProfile { Name = $"Profile {idx++}", Url = url.Trim() });
        }
        if (settings.Profiles.Count > 0 && string.IsNullOrEmpty(settings.ActiveProfileId))
            settings.ActiveProfileId = settings.Profiles[0].Id;
    }
}