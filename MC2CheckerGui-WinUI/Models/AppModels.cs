using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MC2CheckerGui.Core;
using MC2CheckerGui.Services;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MC2CheckerGui.Models;

public sealed class AppSettings
{
    public static readonly List<string> DefaultConnectionColumns =
        ["Host", "Close", "RuleDest", "Chains", "DlSpeed", "UlSpeed", "DlTotal", "UlTotal", "Duration"];

    public List<SubscriptionProfile>? Profiles { get; set; }
    public string? ActiveProfileId { get; set; }
    public List<string>? SubUrlHistory { get; set; }
    public string? MihomoPath { get; set; }
    public bool UseRouterTestEngine { get; set; } = false;
    public string? RouterApiUrl { get; set; }
    public string? RouterSecret { get; set; }
    public List<string>? RouterGroupNames { get; set; }
    public string Language { get; set; } = "ja";

    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool IsMaximized { get; set; }

    public double LeftPaneWidth { get; set; }
    public double RightPaneWidth { get; set; }
    public double TopSubWidth { get; set; }
    public double TopStartWidth { get; set; }
    public double MiddlePaneHeight { get; set; }
    public double BottomPaneHeight { get; set; }
    public double LogPaneHeight { get; set; }

    public string SelectedTestModeTag { get; set; } = "PING_204";
    public string CustomTargetUrl { get; set; } = "";
    public string NodeFilterText { get; set; } = "";
    public string NodeExcludeText { get; set; } = "×2 ipv6";
    public string ResultFilterText { get; set; } = "";
    public string ResultExcludeText { get; set; } = "";
    public Dictionary<int, double> ResultColumnWidths { get; set; } = [];
    public Dictionary<string, double> ConnectionColumnWidths { get; set; } = [];
    public double RulesetWindowWidth { get; set; }
    public double RulesetWindowHeight { get; set; }

    public int UiUpdateIntervalMs { get; set; } = 500;
    public int MeasureTimeoutMs { get; set; } = 5000;
    public int YellowThresholdMs { get; set; } = 400;
    public int RedThresholdMs { get; set; } = 800;
    public int ParallelConcurrency { get; set; } = 10;
    public string MeasureIpMode { get; set; } = "IPV4";
    public bool ShowSelectedNodesOnly { get; set; }
    public bool ShowIpv4BadgeOnly { get; set; }
    public bool ShowIpv6BadgeOnly { get; set; }
    public List<string>? ConnectionVisibleColumns { get; set; }
    public int ConnectionUpdateIntervalMs { get; set; } = 1000;
    public bool ConnectionCollectEnabled { get; set; } = true;
    public int ConnectionMaxCount { get; set; } = 0;
    public Dictionary<string, string> NodeRegions { get; set; } = [];
    public AutoMonitorConfig? AutoMonitor { get; set; }
    public RulesetScheduleConfig? RulesetSchedule { get; set; }

    public void Normalize()
    {
        if (MeasureTimeoutMs < 500) MeasureTimeoutMs = 5000;
        if (YellowThresholdMs <= 0) YellowThresholdMs = 400;
        if (RedThresholdMs <= YellowThresholdMs) RedThresholdMs = Math.Max(800, YellowThresholdMs + 100);
        ParallelConcurrency = Math.Clamp(ParallelConcurrency, 1, 100);
        if (string.IsNullOrWhiteSpace(Language)) Language = "ja";
        if (string.IsNullOrWhiteSpace(SelectedTestModeTag)) SelectedTestModeTag = "PING_204";
        if (string.IsNullOrWhiteSpace(MeasureIpMode)) MeasureIpMode = "IPV4";
        if (ConnectionUpdateIntervalMs is not (100 or 200 or 500 or 1000)) ConnectionUpdateIntervalMs = 1000;
        if (ConnectionMaxCount < 0) ConnectionMaxCount = 0;
        ResultColumnWidths ??= [];
        ConnectionColumnWidths ??= [];
        NodeRegions ??= [];
        AutoMonitor ??= new AutoMonitorConfig();
        AutoMonitor.Normalize();
        RulesetSchedule ??= new RulesetScheduleConfig();
        RulesetSchedule.Normalize();
    }
}

public sealed class RulesetScheduleConfig
{
    public bool Enabled { get; set; }
    /// <summary>Daily / Weekly / Monthly / Interval</summary>
    public string Mode { get; set; } = "Daily";
    public int Hour { get; set; } = 4;
    public int Minute { get; set; } = 0;
    /// <summary>0 = Sunday .. 6 = Saturday</summary>
    public int DayOfWeek { get; set; } = 1;
    /// <summary>1..31（該当月に存在しない日は月末に丸める）</summary>
    public int DayOfMonth { get; set; } = 1;
    public int IntervalHours { get; set; } = 6;
    public bool AutoConvertMrs { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public string LastRunSummary { get; set; } = "";

    public void Normalize()
    {
        if (Mode is not ("Daily" or "Weekly" or "Monthly" or "Interval"))
            Mode = "Daily";
        Hour = Math.Clamp(Hour, 0, 23);
        Minute = Math.Clamp(Minute, 0, 59);
        DayOfWeek = Math.Clamp(DayOfWeek, 0, 6);
        DayOfMonth = Math.Clamp(DayOfMonth, 1, 31);
        IntervalHours = Math.Clamp(IntervalHours, 1, 168);
        LastRunSummary ??= "";
    }

    public DateTimeOffset ComputeNextRun(DateTimeOffset nowLocal)
    {
        Normalize();
        if (Mode == "Interval")
        {
            if (LastRunAt is { } last)
            {
                var next = last.ToLocalTime().AddHours(IntervalHours);
                return next > nowLocal ? next : nowLocal.AddMinutes(1);
            }
            return nowLocal.AddHours(IntervalHours);
        }

        if (Mode == "Daily")
        {
            var today = new DateTimeOffset(nowLocal.Year, nowLocal.Month, nowLocal.Day, Hour, Minute, 0, nowLocal.Offset);
            return today > nowLocal ? today : today.AddDays(1);
        }

        if (Mode == "Weekly")
        {
            int diff = (DayOfWeek - (int)nowLocal.DayOfWeek + 7) % 7;
            var candidate = new DateTimeOffset(nowLocal.Year, nowLocal.Month, nowLocal.Day, Hour, Minute, 0, nowLocal.Offset).AddDays(diff);
            return candidate > nowLocal ? candidate : candidate.AddDays(7);
        }

        // Monthly
        int dayThisMonth = Math.Min(DayOfMonth, DateTime.DaysInMonth(nowLocal.Year, nowLocal.Month));
        var thisMonth = new DateTimeOffset(nowLocal.Year, nowLocal.Month, dayThisMonth, Hour, Minute, 0, nowLocal.Offset);
        if (thisMonth > nowLocal) return thisMonth;

        var nextMonthBase = new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(1);
        int dayNextMonth = Math.Min(DayOfMonth, DateTime.DaysInMonth(nextMonthBase.Year, nextMonthBase.Month));
        return new DateTimeOffset(nextMonthBase.Year, nextMonthBase.Month, dayNextMonth, Hour, Minute, 0, nowLocal.Offset);
    }
}

public sealed class SubscriptionProfile : ObservableObject
{
    private static readonly SolidColorBrush SelectedBg = new(Color.FromArgb(255, 0x1E, 0x2B, 0x3A));
    private static readonly SolidColorBrush NormalBg = new(Color.FromArgb(255, 0x25, 0x25, 0x26));
    private static readonly SolidColorBrush SelectedBorder = new(Color.FromArgb(255, 0x21, 0x96, 0xF3));
    private static readonly SolidColorBrush NormalBorder = new(Color.FromArgb(255, 0x3F, 0x3F, 0x46));
    private static readonly SolidColorBrush SelectedTitle = new(Color.FromArgb(255, 0x37, 0x94, 0xFF));
    private static readonly SolidColorBrush NormalTitle = new(Color.FromArgb(255, 0xF0, 0xF0, 0xF0));

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Url { get; set; } = "";
    public List<string>? SelectedNodes { get; set; }

    private string _name = "Profile";
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private long _uploadBytes;
    public long UploadBytes
    {
        get => _uploadBytes;
        set
        {
            if (SetProperty(ref _uploadBytes, value))
            {
                OnPropertyChanged(nameof(TrafficText));
                OnPropertyChanged(nameof(UsagePercent));
            }
        }
    }

    private long _downloadBytes;
    public long DownloadBytes
    {
        get => _downloadBytes;
        set
        {
            if (SetProperty(ref _downloadBytes, value))
            {
                OnPropertyChanged(nameof(TrafficText));
                OnPropertyChanged(nameof(UsagePercent));
            }
        }
    }

    private long _totalBytes;
    public long TotalBytes
    {
        get => _totalBytes;
        set
        {
            if (SetProperty(ref _totalBytes, value))
            {
                OnPropertyChanged(nameof(TrafficText));
                OnPropertyChanged(nameof(UsagePercent));
            }
        }
    }

    private long _expireUnix;
    public long ExpireUnix
    {
        get => _expireUnix;
        set
        {
            if (SetProperty(ref _expireUnix, value))
                OnPropertyChanged(nameof(ExpireText));
        }
    }

    private DateTime? _lastUpdated;
    public DateTime? LastUpdated
    {
        get => _lastUpdated;
        set
        {
            if (SetProperty(ref _lastUpdated, value))
                OnPropertyChanged(nameof(LastUpdatedText));
        }
    }

    private bool _isSelected;
    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(CardBackgroundBrush));
                OnPropertyChanged(nameof(CardBorderBrush));
                OnPropertyChanged(nameof(TitleBrush));
            }
        }
    }

    private bool _isUpdating;
    [JsonIgnore]
    public bool IsUpdating
    {
        get => _isUpdating;
        set => SetProperty(ref _isUpdating, value);
    }

    [JsonIgnore] public Brush CardBackgroundBrush => IsSelected ? SelectedBg : NormalBg;
    [JsonIgnore] public Brush CardBorderBrush => IsSelected ? SelectedBorder : NormalBorder;
    [JsonIgnore] public Brush TitleBrush => IsSelected ? SelectedTitle : NormalTitle;

    [JsonIgnore]
    public string TrafficText => TotalBytes > 0
        ? $"{FormatBytes(Math.Max(0, UploadBytes + DownloadBytes))} / {FormatBytes(TotalBytes)}"
        : "-";

    [JsonIgnore]
    public double UsagePercent => TotalBytes <= 0
        ? 0.0
        : Math.Clamp((double)(UploadBytes + DownloadBytes) / TotalBytes * 100.0, 0.0, 100.0);

    [JsonIgnore]
    public string ExpireText => ExpireUnix > 0
        ? DateTimeOffset.FromUnixTimeSeconds(ExpireUnix).ToLocalTime().ToString("yyyy-MM-dd")
        : "-";

    [JsonIgnore]
    public string LastUpdatedText => FormatRelativeTime(LastUpdated);

    public void RefreshRelativeTime() => OnPropertyChanged(nameof(LastUpdatedText));

    internal static string FormatRelativeTime(DateTime? dt)
    {
        if (!dt.HasValue) return "";
        return FormatRelativeTime((DateTimeOffset)dt.Value);
    }

    internal static string FormatRelativeTime(DateTimeOffset? dto)
    {
        if (!dto.HasValue) return "";
        var loc = LocalizationService.Instance;
        var diff = DateTimeOffset.Now - dto.Value.ToLocalTime();
        if (diff.TotalSeconds < 60) return loc.Get("Time_JustNow");
        if (diff.TotalMinutes < 60) return loc.Format("Time_MinutesAgoFmt", (int)diff.TotalMinutes);
        if (diff.TotalHours < 24) return loc.Format("Time_HoursAgoFmt", (int)diff.TotalHours);
        return loc.Format("Time_DaysAgoFmt", (int)diff.TotalDays);
    }

    private static string FormatBytes(long bytes)
    {
        const double tb = 1024.0 * 1024 * 1024 * 1024;
        const double gb = 1024.0 * 1024 * 1024;
        const double mb = 1024.0 * 1024;
        if (bytes >= tb) return $"{bytes / tb:F2}TB";
        if (bytes >= gb) return $"{bytes / gb:F0}GB";
        return $"{bytes / mb:F0}MB";
    }
}

public sealed class MeasureResult : ObservableObject
{
    public static int CurrentYellowThresholdMs { get; set; } = 400;
    public static int CurrentRedThresholdMs { get; set; } = 800;

    private static readonly SolidColorBrush BrushDefault = new(Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
    private static readonly SolidColorBrush BrushOk = new(Color.FromArgb(255, 0x4E, 0xC9, 0xB0));
    private static readonly SolidColorBrush BrushCn = new(Color.FromArgb(255, 0xDC, 0xDC, 0xAA));
    private static readonly SolidColorBrush BrushNg = new(Color.FromArgb(255, 0xCE, 0x91, 0x78));
    private static readonly SolidColorBrush BrushDead = new(Color.FromArgb(255, 0x85, 0x85, 0x85));
    private static readonly SolidColorBrush BrushTesting = new(Color.FromArgb(255, 0xFF, 0xD5, 0x4F));
    private static readonly SolidColorBrush BrushRed = new(Color.FromArgb(255, 0xF4, 0x47, 0x47));

    private int _index;
    public int Index
    {
        get => _index;
        set { if (SetProperty(ref _index, value)) OnPropertyChanged(nameof(IndexText)); }
    }

    private int _subOrder;
    public int SubOrder
    {
        get => _subOrder;
        set
        {
            if (SetProperty(ref _subOrder, value))
            {
                OnPropertyChanged(nameof(IsPrimaryRow));
                OnPropertyChanged(nameof(IndexText));
            }
        }
    }

    private string _node = "";
    public string Node
    {
        get => _node;
        set
        {
            if (SetProperty(ref _node, value))
            {
                OnPropertyChanged(nameof(TrafficMultiplier));
                OnPropertyChanged(nameof(BilledTotalMb));
                OnPropertyChanged(nameof(TotalMbDisplay));
            }
        }
    }

    private string _status = "";
    public string Status
    {
        get => _status;
        set { if (SetProperty(ref _status, value)) OnPropertyChanged(nameof(StatusBrush)); }
    }

    private string _regionCode = "-";
    public string RegionCode
    {
        get => _regionCode;
        set
        {
            if (SetProperty(ref _regionCode, value))
                RefreshFlag();
        }
    }

    private string _ipv4 = "-";
    public string Ipv4 { get => _ipv4; set => SetProperty(ref _ipv4, value); }

    private string _ipv6 = "-";
    public string Ipv6 { get => _ipv6; set => SetProperty(ref _ipv6, value); }

    private string _ipv4Host = "-";
    public string Ipv4Host { get => _ipv4Host; set => SetProperty(ref _ipv4Host, value); }

    private string _ipv6Host = "-";
    public string Ipv6Host { get => _ipv6Host; set => SetProperty(ref _ipv6Host, value); }

    private double? _ipv4LatencyMs;
    public double? Ipv4LatencyMs
    {
        get => _ipv4LatencyMs;
        set
        {
            if (SetProperty(ref _ipv4LatencyMs, value))
            {
                OnPropertyChanged(nameof(Ipv4LatencyText));
                OnPropertyChanged(nameof(Ipv4LatencyBrush));
            }
        }
    }

    private double? _ipv6LatencyMs;
    public double? Ipv6LatencyMs
    {
        get => _ipv6LatencyMs;
        set
        {
            if (SetProperty(ref _ipv6LatencyMs, value))
            {
                OnPropertyChanged(nameof(Ipv6LatencyText));
                OnPropertyChanged(nameof(Ipv6LatencyBrush));
            }
        }
    }

    private double? _avgSpeed;
    public double? AvgSpeed
    {
        get => _avgSpeed;
        set { if (SetProperty(ref _avgSpeed, value)) OnPropertyChanged(nameof(AvgSpeedText)); }
    }

    private double? _peakSpeed;
    public double? PeakSpeed
    {
        get => _peakSpeed;
        set { if (SetProperty(ref _peakSpeed, value)) OnPropertyChanged(nameof(PeakSpeedText)); }
    }

    private double? _totalMb;
    public double? TotalMb
    {
        get => _totalMb;
        set
        {
            if (SetProperty(ref _totalMb, value))
            {
                OnPropertyChanged(nameof(BilledTotalMb));
                OnPropertyChanged(nameof(TotalMbDisplay));
            }
        }
    }

    private double? _startupSec;
    public double? StartupSec
    {
        get => _startupSec;
        set { if (SetProperty(ref _startupSec, value)) OnPropertyChanged(nameof(StartupSecText)); }
    }

    private string _detail = "";
    public string Detail
    {
        get => _detail;
        set { if (SetProperty(ref _detail, value)) OnPropertyChanged(nameof(DetailBrush)); }
    }

    private double? _trafficMultiplierOverride;
    public double? TrafficMultiplierOverride
    {
        get => _trafficMultiplierOverride;
        set
        {
            if (SetProperty(ref _trafficMultiplierOverride, value))
            {
                OnPropertyChanged(nameof(TrafficMultiplier));
                OnPropertyChanged(nameof(BilledTotalMb));
                OnPropertyChanged(nameof(TotalMbDisplay));
            }
        }
    }

    private bool _isSelected = true;
    [JsonIgnore] public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    [JsonIgnore] public bool IsPrimaryRow => SubOrder == 0;
    [JsonIgnore] public ImageSource? FlagImageSource => IsPrimaryRow ? MC2CheckerGui.Helpers.FlagIconHelper.GetFlagSourceForNode(Node) : null;
    [JsonIgnore] public Microsoft.UI.Xaml.Visibility FlagVisibility => FlagImageSource is not null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore] public ImageSource? RegionFlagImageSource => IsPrimaryRow ? MC2CheckerGui.Helpers.FlagIconHelper.GetFlagSourceForRegion(RegionCode) : null;
    [JsonIgnore] public Microsoft.UI.Xaml.Visibility RegionFlagVisibility => RegionFlagImageSource is not null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore] public string IndexText => SubOrder == 0 ? Index.ToString(CultureInfo.InvariantCulture) : "";
    [JsonIgnore] public double TrafficMultiplier => TrafficMultiplierOverride ?? RegionMatcher.GetTrafficMultiplier(Node);
    [JsonIgnore] public double? BilledTotalMb => TotalMb.HasValue ? TotalMb.Value * TrafficMultiplier : null;
    [JsonIgnore] public string AvgSpeedText => AvgSpeed.HasValue ? $"{AvgSpeed.Value:F2} MB/s" : "-";
    [JsonIgnore] public string PeakSpeedText => PeakSpeed.HasValue ? $"{PeakSpeed.Value:F2} MB/s" : "-";
    [JsonIgnore] public string Ipv4LatencyText => Ipv4LatencyMs.HasValue ? $"{Ipv4LatencyMs.Value:F0} ms" : "-";
    [JsonIgnore] public string Ipv6LatencyText => Ipv6LatencyMs.HasValue ? $"{Ipv6LatencyMs.Value:F0} ms" : "-";
    [JsonIgnore] public string StartupSecText => StartupSec.HasValue ? $"{StartupSec.Value:F2} s" : "-";

    [JsonIgnore]
    public string TotalMbDisplay
    {
        get
        {
            if (!TotalMb.HasValue) return "-";
            double raw = TotalMb.Value;
            double mult = TrafficMultiplier;
            if (!RegionMatcher.HasNonUnitMultiplier(mult)) return $"{raw:F1} MB";
            return $"{raw:F1} MB ({raw * mult:F1} MB)";
        }
    }

    [JsonIgnore]
    public Brush StatusBrush
    {
        get
        {
            if (Status.Equals("OK", StringComparison.OrdinalIgnoreCase)) return BrushOk;
            if (Status.Equals("CN", StringComparison.OrdinalIgnoreCase)) return BrushCn;
            if (Status.Equals("NG", StringComparison.OrdinalIgnoreCase)) return BrushNg;
            if (Status.Equals("DEAD", StringComparison.OrdinalIgnoreCase)) return BrushDead;
            if (Status == LocalizationService.Instance.Get("Status_Measuring")) return BrushTesting;
            return BrushDefault;
        }
    }

    [JsonIgnore] public Brush Ipv4LatencyBrush => GetLatencyBrush(Ipv4LatencyMs);
    [JsonIgnore] public Brush Ipv6LatencyBrush => GetLatencyBrush(Ipv6LatencyMs);
    [JsonIgnore] public Brush DetailBrush => Detail == LocalizationService.Instance.Get("Status_RowCancelled") ? BrushRed : BrushDefault;

    public void RefreshThresholdColors()
    {
        OnPropertyChanged(nameof(Ipv4LatencyBrush));
        OnPropertyChanged(nameof(Ipv6LatencyBrush));
    }

    public void RefreshFlag()
    {
        OnPropertyChanged(nameof(FlagImageSource));
        OnPropertyChanged(nameof(FlagVisibility));
        OnPropertyChanged(nameof(RegionFlagImageSource));
        OnPropertyChanged(nameof(RegionFlagVisibility));
    }

    private static Brush GetLatencyBrush(double? ms)
    {
        if (!ms.HasValue || double.IsNaN(ms.Value) || ms.Value < 0) return BrushDefault;
        int yellow = CurrentYellowThresholdMs > 0 ? CurrentYellowThresholdMs : 400;
        int red = Math.Max(yellow, CurrentRedThresholdMs);
        if (ms.Value < yellow) return BrushOk;
        if (ms.Value < red) return BrushTesting;
        return BrushRed;
    }
}

public sealed class ConnectionsResponse
{
    [JsonPropertyName("downloadTotal")] public long DownloadTotal { get; set; }
    [JsonPropertyName("uploadTotal")] public long UploadTotal { get; set; }
    [JsonPropertyName("memory")] public long Memory { get; set; }
    [JsonPropertyName("connections")] public List<ConnectionItem> Connections { get; set; } = [];
}

public sealed class ConnectionMetadata
{
    [JsonPropertyName("network")] public string Network { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("sourceIP")] public string SourceIP { get; set; } = "";
    [JsonPropertyName("destinationIP")] public string DestinationIP { get; set; } = "";
    [JsonPropertyName("sourcePort")] public string SourcePort { get; set; } = "";
    [JsonPropertyName("destinationPort")] public string DestinationPort { get; set; } = "";
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonPropertyName("processPath")] public string ProcessPath { get; set; } = "";
}

public partial class ConnectionItem : ObservableObject
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("metadata")] public ConnectionMetadata Metadata { get; set; } = new();
    [JsonPropertyName("upload")] public long Upload { get; set; }
    [JsonPropertyName("download")] public long Download { get; set; }
    [JsonPropertyName("start")] public DateTimeOffset Start { get; set; }
    [JsonPropertyName("chains")] public List<string> Chains { get; set; } = [];
    [JsonPropertyName("rule")] public string Rule { get; set; } = "";
    [JsonPropertyName("rulePayload")] public string RulePayload { get; set; } = "";

    [JsonIgnore] public string HostDisplay { get; private set; } = "";
    [JsonIgnore] public string RuleDisplay { get; private set; } = "";
    [JsonIgnore] public string ChainsDisplay { get; private set; } = "";
    [JsonIgnore] public string OutboundNodeDisplay { get; private set; } = "";
    [JsonIgnore] public string SourceIpOnly { get; private set; } = "";
    [JsonIgnore] public string SourceDisplay { get; private set; } = "";
    [JsonIgnore] public string NetworkTypeDisplay { get; private set; } = "";
    [JsonIgnore] public string TypeOnlyDisplay { get; private set; } = "";
    [JsonIgnore] public string ProcessDisplay { get; private set; } = "";
    [JsonIgnore] public string RuleNameOnly { get; private set; } = "";
    [JsonIgnore] public string SourcePortOnly { get; private set; } = "";
    [JsonIgnore] public string SniffHostOnly { get; private set; } = "";
    [JsonIgnore] public string DestinationIpOnly { get; private set; } = "";
    [JsonIgnore] public string DestinationPortOnly { get; private set; } = "";
    [JsonIgnore] public int SourcePortNum { get; private set; }
    [JsonIgnore] public int DestPortNum { get; private set; }

    [JsonIgnore] public double DownloadSpeedBps { get; private set; }
    [JsonIgnore] public double UploadSpeedBps { get; private set; }
    [JsonIgnore] public bool IsActive { get; private set; } = true;

    [JsonIgnore] public string DownloadSpeedText { get; private set; } = "0 B/s";
    [JsonIgnore] public string UploadSpeedText { get; private set; } = "0 B/s";
    [JsonIgnore] public string DownloadTotalText { get; private set; } = "0 B";
    [JsonIgnore] public string UploadTotalText { get; private set; } = "0 B";
    [JsonIgnore] public string DurationText { get; private set; } = "0s";

    private string _searchTarget = "";
    private bool _searchTargetDirty = true;

    [JsonIgnore]
    public string SearchTarget
    {
        get
        {
            if (_searchTargetDirty)
            {
                RebuildSearchTarget();
                _searchTargetDirty = false;
            }
            return _searchTarget;
        }
    }

    private static readonly SolidColorBrush ActiveRowBrush = new(Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
    private static readonly SolidColorBrush ClosedRowBrush = new(Color.FromArgb(255, 0x85, 0x85, 0x85));

    [JsonIgnore] public SolidColorBrush ForegroundBrush => IsActive ? ActiveRowBrush : ClosedRowBrush;

    [Flags]
    private enum DirtyProps
    {
        None = 0,
        ActiveState = 1 << 0,
        DlSpeed = 1 << 1,
        UlSpeed = 1 << 2,
        DlTotal = 1 << 3,
        UlTotal = 1 << 4,
        Duration = 1 << 5
    }

    private DirtyProps _dirtyProps;
    private long _lastFormattedDlSpeed = -1;
    private long _lastFormattedUlSpeed = -1;
    private long _lastFormattedDlTotal = -1;
    private long _lastFormattedUlTotal = -1;
    private int _lastFormattedDurationSec = -1;

    public void InitializeStaticDisplay(double downSpeed, double upSpeed, DateTimeOffset now)
    {
        var m = Metadata ?? new ConnectionMetadata();
        string rawHost = !string.IsNullOrWhiteSpace(m.Host) ? m.Host : m.DestinationIP;
        if (!string.IsNullOrEmpty(rawHost) && rawHost.Contains(':') && !rawHost.StartsWith('['))
            rawHost = $"[{rawHost}]";
        HostDisplay = !string.IsNullOrWhiteSpace(m.DestinationPort) ? $"{rawHost}:{m.DestinationPort}" : rawHost;

        RuleDisplay = !string.IsNullOrWhiteSpace(RulePayload) ? $"{Rule} ({RulePayload})" : Rule;
        ChainsDisplay = Chains is { Count: > 0 } ? string.Join(" ◎ ", Enumerable.Reverse(Chains)) : "";
        OutboundNodeDisplay = Chains is { Count: > 0 } ? Chains[0] : "";

        SourceIpOnly = string.IsNullOrWhiteSpace(m.SourceIP) ? "Inner" : m.SourceIP;
        SourceDisplay = !string.IsNullOrWhiteSpace(m.SourcePort) ? $"{SourceIpOnly}:{m.SourcePort}" : SourceIpOnly;

        string netUpper = (m.Network ?? "").ToUpperInvariant();
        NetworkTypeDisplay = !string.IsNullOrWhiteSpace(m.Type) ? $"{netUpper} / {m.Type}" : netUpper;
        TypeOnlyDisplay = m.Type ?? "";
        ProcessDisplay = string.IsNullOrWhiteSpace(m.ProcessPath) ? "" : Path.GetFileName(m.ProcessPath);
        RuleNameOnly = Rule ?? "";
        SourcePortOnly = m.SourcePort ?? "";
        SniffHostOnly = m.Host ?? "";
        DestinationIpOnly = m.DestinationIP ?? "";
        DestinationPortOnly = m.DestinationPort ?? "";

        SourcePortNum = int.TryParse(m.SourcePort, out int sp) ? sp : 0;
        DestPortNum = int.TryParse(m.DestinationPort, out int dp) ? dp : 0;

        DownloadSpeedBps = downSpeed;
        UploadSpeedBps = upSpeed;
        IsActive = true;

        _lastFormattedDlSpeed = (long)downSpeed;
        _lastFormattedUlSpeed = (long)upSpeed;
        _lastFormattedDlTotal = Download;
        _lastFormattedUlTotal = Upload;
        _lastFormattedDurationSec = Math.Max(0, (int)(now - Start).TotalSeconds);

        DownloadSpeedText = FormatSpeed(downSpeed);
        UploadSpeedText = FormatSpeed(upSpeed);
        DownloadTotalText = FormatSize(Download);
        UploadTotalText = FormatSize(Upload);
        DurationText = FormatDuration(now - Start);

        _searchTargetDirty = true;
    }

    public void ApplyLiveUpdate(long download, long upload, double downSpeed, double upSpeed, bool isActive, DateTimeOffset now, bool notifyUi)
    {
        int durSec = Math.Max(0, (int)(now - Start).TotalSeconds);

        // クローズ済み行は接続時間（DurationText）のみ更新する
        if (!IsActive && !isActive)
        {
            if (durSec != _lastFormattedDurationSec)
            {
                _lastFormattedDurationSec = durSec;
                string closedDuration = FormatDurationSeconds(durSec);
                if (DurationText != closedDuration)
                {
                    DurationText = closedDuration;
                    _searchTargetDirty = true;
                    _dirtyProps |= DirtyProps.Duration;
                    if (notifyUi) FlushUiNotifications();
                }
            }
            return;
        }

        bool activeChanged = IsActive != isActive;
        Download = download;
        Upload = upload;
        DownloadSpeedBps = downSpeed;
        UploadSpeedBps = upSpeed;
        IsActive = isActive;

        if (activeChanged) _dirtyProps |= DirtyProps.ActiveState;

        bool anyChanged = activeChanged;

        long dlSpdKey = (long)downSpeed;
        if (dlSpdKey != _lastFormattedDlSpeed)
        {
            _lastFormattedDlSpeed = dlSpdKey;
            string newDlSpeed = FormatSpeed(downSpeed);
            if (DownloadSpeedText != newDlSpeed)
            {
                DownloadSpeedText = newDlSpeed;
                _dirtyProps |= DirtyProps.DlSpeed;
                anyChanged = true;
            }
        }

        long ulSpdKey = (long)upSpeed;
        if (ulSpdKey != _lastFormattedUlSpeed)
        {
            _lastFormattedUlSpeed = ulSpdKey;
            string newUlSpeed = FormatSpeed(upSpeed);
            if (UploadSpeedText != newUlSpeed)
            {
                UploadSpeedText = newUlSpeed;
                _dirtyProps |= DirtyProps.UlSpeed;
                anyChanged = true;
            }
        }

        if (download != _lastFormattedDlTotal)
        {
            _lastFormattedDlTotal = download;
            string newDlTotal = FormatSize(download);
            if (DownloadTotalText != newDlTotal)
            {
                DownloadTotalText = newDlTotal;
                _dirtyProps |= DirtyProps.DlTotal;
                anyChanged = true;
            }
        }

        if (upload != _lastFormattedUlTotal)
        {
            _lastFormattedUlTotal = upload;
            string newUlTotal = FormatSize(upload);
            if (UploadTotalText != newUlTotal)
            {
                UploadTotalText = newUlTotal;
                _dirtyProps |= DirtyProps.UlTotal;
                anyChanged = true;
            }
        }

        if (durSec != _lastFormattedDurationSec)
        {
            _lastFormattedDurationSec = durSec;
            string newDuration = FormatDurationSeconds(durSec);
            if (DurationText != newDuration)
            {
                DurationText = newDuration;
                _dirtyProps |= DirtyProps.Duration;
                anyChanged = true;
            }
        }

        if (anyChanged)
            _searchTargetDirty = true;

        if (notifyUi && _dirtyProps != DirtyProps.None)
            FlushUiNotifications();
    }

    public void FlushUiNotifications()
    {
        var props = _dirtyProps;
        if (props == DirtyProps.None) return;
        _dirtyProps = DirtyProps.None;

        if (props.HasFlag(DirtyProps.ActiveState))
        {
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(ForegroundBrush));
        }
        if (props.HasFlag(DirtyProps.DlSpeed)) OnPropertyChanged(nameof(DownloadSpeedText));
        if (props.HasFlag(DirtyProps.UlSpeed)) OnPropertyChanged(nameof(UploadSpeedText));
        if (props.HasFlag(DirtyProps.DlTotal)) OnPropertyChanged(nameof(DownloadTotalText));
        if (props.HasFlag(DirtyProps.UlTotal)) OnPropertyChanged(nameof(UploadTotalText));
        if (props.HasFlag(DirtyProps.Duration)) OnPropertyChanged(nameof(DurationText));
    }

    private void RebuildSearchTarget()
    {
        var m = Metadata ?? new ConnectionMetadata();
        _searchTarget = string.Join(' ',
            HostDisplay, RuleDisplay, ChainsDisplay,
            DownloadSpeedText, UploadSpeedText, DownloadTotalText, UploadTotalText, DurationText,
            NetworkTypeDisplay, m.Type, ProcessDisplay, m.ProcessPath,
            Rule, OutboundNodeDisplay, SourceDisplay, m.Host, m.DestinationIP, m.DestinationPort);
    }

    public static string FormatSpeed(double bps)
    {
        if (bps <= 0) return "0 B/s";
        if (bps >= 1024 * 1024 * 1024) return $"{bps / (1024 * 1024 * 1024):F2} GB/s";
        if (bps >= 1024 * 1024) return $"{bps / (1024 * 1024):F2} MB/s";
        if (bps >= 1024) return $"{bps / 1024:F1} KB/s";
        return $"{bps:F0} B/s";
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes >= 1024L * 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024 * 1024):F2} TB";
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private static string FormatDuration(TimeSpan span)
        => FormatDurationSeconds(Math.Max(0, (int)span.TotalSeconds));

    private static string FormatDurationSeconds(int totalSeconds)
    {
        if (totalSeconds >= 3600) return $"{totalSeconds / 3600}h {(totalSeconds % 3600) / 60}m";
        if (totalSeconds >= 60) return $"{totalSeconds / 60}m {totalSeconds % 60}s";
        return $"{totalSeconds}s";
    }
}

public sealed class NodeItem(int index, string name, bool isSelected = true) : ObservableObject
{
    private static readonly SolidColorBrush SelectedCardBg = new(Color.FromArgb(255, 0x1C, 0x33, 0x47));
    private static readonly SolidColorBrush NormalCardBg = new(Color.FromArgb(255, 0x25, 0x25, 0x26));
    private static readonly SolidColorBrush SelectedCardBorder = new(Color.FromArgb(255, 0x0E, 0x63, 0x9C));
    private static readonly SolidColorBrush NormalCardBorder = new(Color.FromArgb(255, 0x3F, 0x3F, 0x46));

    public int Index { get; } = index;
    public string Name { get; } = name;

    private bool _isSelected = isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(CardBackgroundBrush));
                OnPropertyChanged(nameof(CardBorderBrush));
            }
        }
    }

    private bool _hasIpv4;
    public bool HasIpv4 { get => _hasIpv4; set => SetProperty(ref _hasIpv4, value); }

    private bool _hasIpv6;
    public bool HasIpv6 { get => _hasIpv6; set => SetProperty(ref _hasIpv6, value); }

    public Brush CardBackgroundBrush => IsSelected ? SelectedCardBg : NormalCardBg;
    public Brush CardBorderBrush => IsSelected ? SelectedCardBorder : NormalCardBorder;
    public ImageSource? FlagImageSource => MC2CheckerGui.Helpers.FlagIconHelper.GetFlagSourceForNode(Name);
    public Microsoft.UI.Xaml.Visibility FlagVisibility => FlagImageSource is not null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public void RefreshFlag()
    {
        OnPropertyChanged(nameof(FlagImageSource));
        OnPropertyChanged(nameof(FlagVisibility));
    }
}

public partial class RouterProxyGroupItem : ObservableObject
{
    public string GroupName { get; set; } = "";
    public string DisplayIcon { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string GroupType { get; set; } = "";
    public List<string> AllNodes { get; set; } = [];
    [ObservableProperty] public partial string CurrentNode { get; set; } = "";

    public string? FlagCode => TryExtractFlagCode(DisplayIcon);

    public ImageSource? FlagImageSource => FlagCode is { } code
        ? MC2CheckerGui.Helpers.FlagIconHelper.GetCachedFlagSource(code)
        : null;

    public bool HasFlagImage => MC2CheckerGui.Helpers.FlagIconHelper.HasFlag(FlagCode);

    public bool HasDisplayIcon => !string.IsNullOrEmpty(DisplayIcon);
    public bool HasTextIcon => HasDisplayIcon && !HasFlagImage;
    public bool IsSelectable => AllNodes.Count > 0 && GroupType is "Selector" or "URLTest" or "Fallback" or "LoadBalance";
    public string DeleteButtonText => LocalizationService.Instance.Get("Btn_Delete");

    public void RefreshLocalization() => OnPropertyChanged(nameof(DeleteButtonText));

    public static string? TryExtractFlagCode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var runes = text.EnumerateRunes().ToList();
        if (runes.Count >= 2
            && runes[0].Value is >= 0x1F1E6 and <= 0x1F1FF
            && runes[1].Value is >= 0x1F1E6 and <= 0x1F1FF)
        {
            char c1 = (char)('a' + (runes[0].Value - 0x1F1E6));
            char c2 = (char)('a' + (runes[1].Value - 0x1F1E6));
            return $"{c1}{c2}";
        }
        return null;
    }

    public static (string icon, string title) SplitLeadingEmoji(string name)
    {
        if (string.IsNullOrEmpty(name)) return ("", "");
        var enumerator = StringInfo.GetTextElementEnumerator(name);
        if (!enumerator.MoveNext()) return ("", name);
        string first = enumerator.GetTextElement();
        int cp = char.ConvertToUtf32(first, 0);
        bool isSymbolOrEmoji = first.Length > 1 || (cp >= 0x2190 && cp <= 0x2BFF) || cp >= 0x1F000;
        if (isSymbolOrEmoji)
        {
            string rest = name[first.Length..].TrimStart();
            // ♻ (U+267B) などモノクロになりやすいシンボルに Variation Selector-16 を補完してカラー表示させる
            if (cp == 0x267B && !first.Contains('\uFE0F'))
                first = "\u267B\uFE0F";
            return (first, rest);
        }
        return ("", name);
    }
}

public partial class LogLineItem : ObservableObject
{
    public string BaseText { get; }
    private string _suffix = "";
    [ObservableProperty] public partial string Text { get; set; } = "";

    public LogLineItem(string baseText)
    {
        BaseText = baseText;
        RefreshLocalization();
    }

    public void SetSuffix(string suffix)
    {
        _suffix = suffix;
        RefreshLocalization();
    }

    public void RefreshLocalization()
    {
        var loc = LocalizationService.Instance;
        string localizedBase = loc.TranslateLogLine(BaseText);
        string localizedSuffix = string.IsNullOrEmpty(_suffix) ? "" : loc.TranslateLogText(_suffix);
        Text = localizedBase + localizedSuffix;
    }
}

public sealed class ResultTabItem : ObservableObject
{
    private static readonly SolidColorBrush ActiveTabBg = new(Color.FromArgb(255, 0x33, 0x33, 0x37));
    private static readonly SolidColorBrush InactiveTabBg = new(Color.FromArgb(255, 0x26, 0x26, 0x29));
    private static readonly SolidColorBrush LeftAccent = new(Color.FromArgb(255, 0x21, 0x96, 0xF3));
    private static readonly SolidColorBrush RightAccent = new(Color.FromArgb(255, 0x4E, 0xC9, 0xB0));
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    private string _title = "";
    public string Title
    {
        get => _title;
        set { if (SetProperty(ref _title, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    private string _testModeTag = "PING_204";
    public string TestModeTag { get => _testModeTag; set => SetProperty(ref _testModeTag, value); }

    private string _targetUrl = "";
    public string TargetUrl
    {
        get => _targetUrl;
        set { if (SetProperty(ref _targetUrl, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    private string _summary = "";
    public string Summary
    {
        get => _summary;
        set { if (SetProperty(ref _summary, value)) OnPropertyChanged(nameof(ToolTipText)); }
    }

    private string _filterText = "";
    public string FilterText { get => _filterText; set => SetProperty(ref _filterText, value); }

    private string _excludeText = "";
    public string ExcludeText { get => _excludeText; set => SetProperty(ref _excludeText, value); }

    private string _speedFilterKey = "AVG_SPEED";
    public string SpeedFilterKey { get => _speedFilterKey; set => SetProperty(ref _speedFilterKey, value); }

    private string _speedFilterMin = "";
    public string SpeedFilterMin { get => _speedFilterMin; set => SetProperty(ref _speedFilterMin, value); }

    private string _latencyFilterKey = "IPV4_LATENCY";
    public string LatencyFilterKey { get => _latencyFilterKey; set => SetProperty(ref _latencyFilterKey, value); }

    private string _latencyFilterMax = "";
    public string LatencyFilterMax { get => _latencyFilterMax; set => SetProperty(ref _latencyFilterMax, value); }

    private int _paneIndex;
    public int PaneIndex
    {
        get => _paneIndex;
        set { if (SetProperty(ref _paneIndex, value)) OnPropertyChanged(nameof(TabAccentBrush)); }
    }

    private bool _isActiveTab;
    [JsonIgnore]
    public bool IsActiveTab
    {
        get => _isActiveTab;
        set
        {
            if (SetProperty(ref _isActiveTab, value))
            {
                OnPropertyChanged(nameof(TabBackgroundBrush));
                OnPropertyChanged(nameof(TabAccentBrush));
            }
        }
    }

    [JsonIgnore] public Brush TabBackgroundBrush => IsActiveTab ? ActiveTabBg : InactiveTabBg;
    [JsonIgnore] public Brush TabAccentBrush => !IsActiveTab ? TransparentBrush : (PaneIndex == 1 ? RightAccent : LeftAccent);

    [JsonIgnore]
    public string ToolTipText
    {
        get
        {
            var lines = new List<string>(4) { Title, $"{CreatedAt:yyyy-MM-dd HH:mm:ss}" };
            if (!string.IsNullOrWhiteSpace(TargetUrl)) lines.Add(TargetUrl);
            if (!string.IsNullOrWhiteSpace(Summary)) lines.Add(Summary);
            return string.Join(Environment.NewLine, lines);
        }
    }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public bool IsDefaultEmpty { get; set; }
    public bool IsSaved { get; set; }
    [JsonIgnore] public bool IsRunning { get; set; }
    public ObservableCollection<MeasureResult> Results { get; set; } = [];
}

public sealed class SavedResultFile
{
    public string Format { get; set; } = "MC2CheckerResult";
    public int Version { get; set; } = 1;
    public string Title { get; set; } = "";
    public string TestModeTag { get; set; } = "";
    public string TargetUrl { get; set; } = "";
    public string Summary { get; set; } = "";
    public string SavedAt { get; set; } = "";
    public List<MeasureResult> Results { get; set; } = [];
}

public sealed class SavedTabState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string TestModeTag { get; set; } = "PING_204";
    public string TargetUrl { get; set; } = "";
    public string Summary { get; set; } = "";
    public string FilterText { get; set; } = "";
    public string ExcludeText { get; set; } = "";
    public string SpeedFilterKey { get; set; } = "AVG_SPEED";
    public string SpeedFilterMin { get; set; } = "";
    public string LatencyFilterKey { get; set; } = "IPV4_LATENCY";
    public string LatencyFilterMax { get; set; } = "";
    public int PaneIndex { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public bool IsDefaultEmpty { get; set; }
    public bool IsSaved { get; set; }
    public List<MeasureResult> Results { get; set; } = [];
}

public sealed class TabsSessionData
{
    public string? ActiveTabId { get; set; }
    public string? RightActiveTabId { get; set; }
    public bool IsSplitView { get; set; }
    public List<SavedTabState> Tabs { get; set; } = [];
}

public sealed class TelegramConfig
{
    public string ApiId { get; set; } = "";
    public string ApiHash { get; set; } = "";
    public string Phone { get; set; } = "";
}

public sealed class SshConfig
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public sealed class ToolMetadata
{
    public ToolReleaseInfo? Mihomo { get; set; }
}

public sealed class ToolReleaseInfo
{
    public string? Version { get; set; }
    public DateTimeOffset? ReleaseDate { get; set; }
}

public sealed class ProxySwitchPayload
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}