using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MC2CheckerGui.Models;

public enum TagFilterMode
{
    Any = 0,
    Exclude = 1,
    Only = 2
}

public sealed class FailoverCondition
{
    public List<string> Regions { get; set; } = [];
    public TagFilterMode MultiplierTag { get; set; } = TagFilterMode.Exclude;
    public TagFilterMode Ipv6Tag { get; set; } = TagFilterMode.Any;
    public string IncludeKeywords { get; set; } = "";
    public string ExcludeKeywords { get; set; } = "";

    public FailoverCondition Clone() => new()
    {
        Regions = [.. Regions],
        MultiplierTag = MultiplierTag,
        Ipv6Tag = Ipv6Tag,
        IncludeKeywords = IncludeKeywords,
        ExcludeKeywords = ExcludeKeywords
    };
}

public sealed class MonitorGroupRule
{
    public string GroupName { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool UseCustomConditions { get; set; }
    public List<FailoverCondition> CustomConditions { get; set; } = [];
}

public sealed class AutoMonitorConfig
{
    public bool Enabled { get; set; }
    public int PeakStartHour { get; set; } = 19;
    public int PeakEndHour { get; set; } = 1;
    public int NormalPingIntervalSec { get; set; } = 300;
    public int PeakPingIntervalSec { get; set; } = 60;
    public int NormalRefreshIntervalMin { get; set; } = 180;
    public int PeakRefreshIntervalMin { get; set; } = 60;
    public int YouTubeRegionCheckIntervalDays { get; set; } = 7;
    public int GeminiUnlockCheckIntervalDays { get; set; } = 7;
    public int AntigravityUnlockCheckIntervalDays { get; set; } = 7;
    public int PassivePollNormalSec { get; set; } = 3;
    public int PassivePollPeakSec { get; set; } = 2;
    public int PassiveStallSeconds { get; set; } = 5;
    public int DeadTimeoutMs { get; set; } = 3000;
    public double MaxLatencyMs { get; set; } = 1200;
    public double ComfortMaxLatencyMs { get; set; } = 800;
    public double ComfortMinSpeedMbs { get; set; } = 2.0;
    public double MicroSpeedMaxMb { get; set; } = 0.5;
    public int MicroSpeedTimeoutSec { get; set; } = 3;
    public int MicroSpeedTopN { get; set; } = 5;
    public string MicroSpeedUrl { get; set; } = "https://speed.cloudflare.com/__down?bytes=1048576";
    public int StandbyPoolSize { get; set; } = 2;
    public int CooldownMinutes { get; set; } = 15;
    public bool CloseConnectionsOnSwitch { get; set; } = true;
    public bool FallbackToBestAliveOnAllSlow { get; set; } = true;

    public List<FailoverCondition> DefaultConditions { get; set; } = CreateDefaultConditions();
    public List<MonitorGroupRule> GroupRules { get; set; } = [];

    public static List<FailoverCondition> CreateDefaultConditions() =>
    [
        new FailoverCondition
        {
            Regions = ["HK", "JP", "SG", "TW"],
            MultiplierTag = TagFilterMode.Exclude,
            Ipv6Tag = TagFilterMode.Any
        },
        new FailoverCondition
        {
            Regions = ["US", "KR", "SEA", "OTHER"],
            MultiplierTag = TagFilterMode.Exclude,
            Ipv6Tag = TagFilterMode.Any
        }
    ];

    public void Normalize()
    {
        PeakStartHour = Math.Clamp(PeakStartHour, 0, 23);
        PeakEndHour = Math.Clamp(PeakEndHour, 0, 23);
        NormalPingIntervalSec = Math.Clamp(NormalPingIntervalSec, 10, 3600);
        PeakPingIntervalSec = Math.Clamp(PeakPingIntervalSec, 10, 3600);
        NormalRefreshIntervalMin = Math.Clamp(NormalRefreshIntervalMin, 5, 1440);
        PeakRefreshIntervalMin = Math.Clamp(PeakRefreshIntervalMin, 5, 1440);
        YouTubeRegionCheckIntervalDays = Math.Clamp(YouTubeRegionCheckIntervalDays, 1, 90);
        GeminiUnlockCheckIntervalDays = Math.Clamp(GeminiUnlockCheckIntervalDays, 1, 90);
        AntigravityUnlockCheckIntervalDays = Math.Clamp(AntigravityUnlockCheckIntervalDays, 1, 90);
        PassivePollNormalSec = Math.Clamp(PassivePollNormalSec, 1, 60);
        PassivePollPeakSec = Math.Clamp(PassivePollPeakSec, 1, 60);
        PassiveStallSeconds = Math.Clamp(PassiveStallSeconds, 2, 60);
        DeadTimeoutMs = Math.Clamp(DeadTimeoutMs, 500, 15000);
        if (MaxLatencyMs <= 0) MaxLatencyMs = 1200;
        if (ComfortMaxLatencyMs <= 0) ComfortMaxLatencyMs = 800;
        if (ComfortMinSpeedMbs < 0) ComfortMinSpeedMbs = 2.0;
        MicroSpeedMaxMb = Math.Clamp(MicroSpeedMaxMb, 0.1, 10.0);
        MicroSpeedTimeoutSec = Math.Clamp(MicroSpeedTimeoutSec, 1, 30);
        MicroSpeedTopN = Math.Clamp(MicroSpeedTopN, 1, 20);
        if (string.IsNullOrWhiteSpace(MicroSpeedUrl))
            MicroSpeedUrl = "https://speed.cloudflare.com/__down?bytes=1048576";
        StandbyPoolSize = Math.Clamp(StandbyPoolSize, 1, 10);
        CooldownMinutes = Math.Clamp(CooldownMinutes, 0, 1440);
        DefaultConditions ??= CreateDefaultConditions();
        if (DefaultConditions.Count == 0)
            DefaultConditions = CreateDefaultConditions();
        GroupRules ??= [];
    }
}

public sealed partial class AutoMonitorGroupStatus : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial string GroupName { get; set; } = "";
    [ObservableProperty] public partial string CurrentNode { get; set; } = "-";
    [ObservableProperty] public partial string HealthState { get; set; } = "UNKNOWN";
    [ObservableProperty] public partial string LiveDlSpeedText { get; set; } = "-";
    [ObservableProperty] public partial double? LastPingMs { get; set; }
    [ObservableProperty] public partial double? LastSpeedMbs { get; set; }
    [ObservableProperty] public partial string StandbyNodesSummary { get; set; } = "-";
    [ObservableProperty] public partial DateTime? LastCheckedAt { get; set; }

    public string LastPingText => LastPingMs.HasValue ? $"{LastPingMs.Value:F0} ms" : "-";
    public string LastSpeedText => LastSpeedMbs.HasValue ? $"{LastSpeedMbs.Value:F2} MB/s" : "-";
    public string LastCheckedText => LastCheckedAt.HasValue ? LastCheckedAt.Value.ToString("HH:mm:ss") : "-";

    public string DisplayIcon => RouterProxyGroupItem.SplitLeadingEmoji(GroupName).icon;
    public string DisplayTitle => RouterProxyGroupItem.SplitLeadingEmoji(GroupName).title;
    public string? FlagCode => RouterProxyGroupItem.TryExtractFlagCode(DisplayIcon);
    public bool HasDisplayIcon => !string.IsNullOrEmpty(DisplayIcon);
    public bool HasFlagImage => FlagCode is not null
        && System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Flags", $"{FlagCode}.svg"));
    public bool HasTextIcon => HasDisplayIcon && !HasFlagImage;
    public Microsoft.UI.Xaml.Media.Imaging.SvgImageSource? FlagImageSource => HasFlagImage && FlagCode is not null
        ? new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Flags", $"{FlagCode}.svg")))
        : null;

    partial void OnGroupNameChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayIcon));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(FlagCode));
        OnPropertyChanged(nameof(HasDisplayIcon));
        OnPropertyChanged(nameof(HasFlagImage));
        OnPropertyChanged(nameof(HasTextIcon));
        OnPropertyChanged(nameof(FlagImageSource));
    }

    partial void OnLastPingMsChanged(double? value) => OnPropertyChanged(nameof(LastPingText));
    partial void OnLastSpeedMbsChanged(double? value) => OnPropertyChanged(nameof(LastSpeedText));
    partial void OnLastCheckedAtChanged(DateTime? value) => OnPropertyChanged(nameof(LastCheckedText));
}

public sealed class AutoMonitorEventEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string GroupName { get; set; } = "";
    public string EventType { get; set; } = "Info";
    public string FromNode { get; set; } = "";
    public string ToNode { get; set; } = "";
    public string Reason { get; set; } = "";
    public double TrafficMb { get; set; }

    public string DisplayIcon => RouterProxyGroupItem.SplitLeadingEmoji(GroupName).icon;
    public string DisplayTitle => RouterProxyGroupItem.SplitLeadingEmoji(GroupName).title;
    public string? FlagCode => RouterProxyGroupItem.TryExtractFlagCode(DisplayIcon);
    public bool HasDisplayIcon => !string.IsNullOrEmpty(DisplayIcon);
    public bool HasFlagImage => FlagCode is not null
        && System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Flags", $"{FlagCode}.svg"));
    public bool HasTextIcon => HasDisplayIcon && !HasFlagImage;
    public Microsoft.UI.Xaml.Media.Imaging.SvgImageSource? FlagImageSource => HasFlagImage && FlagCode is not null
        ? new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Flags", $"{FlagCode}.svg")))
        : null;

    public string TimestampText => Timestamp.ToString("HH:mm:ss");
    public string NodeChangeText => string.IsNullOrEmpty(FromNode) && string.IsNullOrEmpty(ToNode)
        ? "-"
        : string.IsNullOrEmpty(FromNode)
            ? ToNode
            : $"{FromNode} -> {ToNode}";
    public string TrafficText => TrafficMb > 0 ? $"{TrafficMb:F2} MB" : "-";
}

public sealed class NodeEvaluationRecord
{
    public string NodeName { get; set; } = "";
    public double? LatencyMs { get; set; }
    public double? SpeedMbs { get; set; }
    public double Score { get; set; }
    public DateTime EvaluatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class NodeCapabilityRecord
{
    public string NodeName { get; set; } = "";
    public string YouTubeRegion { get; set; } = "";
    public DateTime? YouTubeCheckedAtUtc { get; set; }
    public bool? GeminiOk { get; set; }
    public DateTime? GeminiCheckedAtUtc { get; set; }
    public bool? AntigravityOk { get; set; }
    public DateTime? AntigravityCheckedAtUtc { get; set; }
}

public sealed class CachedGroupSnapshot
{
    public string GroupName { get; set; } = "";
    public string CurrentNode { get; set; } = "";
    public string HealthState { get; set; } = "UNKNOWN";
    public double? LastPingMs { get; set; }
    public double? LastSpeedMbs { get; set; }
    public List<string> StandbyNodes { get; set; } = [];
    public DateTime? LastCheckedAt { get; set; }
}

public sealed class AutoMonitorSnapshot
{
    public const double RetentionHours = 6.0;

    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public string StatsDate { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");
    public double TodayTrafficMb { get; set; }
    public double TodayPingTrafficMb { get; set; }
    public double TodaySpeedTestTrafficMb { get; set; }
    public double TodayGroupTrafficMb { get; set; }
    public int TodayCheckCount { get; set; }
    public int TodayFailoverCount { get; set; }
    public int TodayUpgradeCount { get; set; }
    public bool IsYouTubeCnDepleted { get; set; }

    public List<CachedGroupSnapshot> Groups { get; set; } = [];
    public Dictionary<string, NodeEvaluationRecord> NodeEvaluations { get; set; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, DateTime> CooldownUntilUtc { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];
    public Dictionary<string, DateTime> BlacklistUntilUtc { get; set; } = [with(StringComparer.Ordinal)];
    public List<AutoMonitorEventEntry> Events { get; set; } = [];
    public List<string> Logs { get; set; } = [];
    public Dictionary<string, NodeCapabilityRecord> NodeCapabilities { get; set; } = [with(StringComparer.Ordinal)];
}

