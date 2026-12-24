using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MC2CheckerGui.Models;

public sealed class RouterRuleProviderInfo
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string VehicleType { get; set; } = "";
    public string Behavior { get; set; } = "";
    public string Format { get; set; } = "";
    public int RuleCount { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string Path { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed partial class RouterRuleEntryViewModel : ObservableObject
{
    public int Index { get; set; }
    public int ApiIndex { get; set; }
    public string RuleType { get; set; } = "";
    public string Payload { get; set; } = "";
    public string ProxyTarget { get; set; } = "";
    public int RuleCount { get; set; }
    public string SectionName { get; set; } = "";
    public string RawRuleLine { get; set; } = "";
    public RouterRuleProviderInfo? Provider { get; set; }

    [ObservableProperty] public partial bool IsRuleEnabled { get; set; } = true;
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsLoadingContent { get; set; }
    [ObservableProperty] public partial bool IsBinaryMrs { get; set; }
    [ObservableProperty] public partial bool IsEditingMrs { get; set; }
    [ObservableProperty] public partial string EntryFilterText { get; set; } = "";
    [ObservableProperty] public partial string RawFileContent { get; set; } = "";
    [ObservableProperty] public partial string OriginalRawFileContent { get; set; } = "";
    [ObservableProperty] public partial string MrsEditText { get; set; } = "";
    [ObservableProperty] public partial string ResolvedRemotePath { get; set; } = "";
    [ObservableProperty] public partial string StatusNote { get; set; } = "";
    public bool IsProviderUrlLoaded { get; set; }

    public bool IsRuleSet => string.Equals(RuleType, "RuleSet", StringComparison.OrdinalIgnoreCase) && Provider is not null;
    public ObservableCollection<string> AllEntries { get; } = [];
    public ObservableCollection<string> FilteredEntries { get; } = [];
}

/// <summary>新規プロキシグループ追加ダイアログの入力内容（Mihomo proxy-groups 全オプション対応）</summary>
public sealed class ProxyGroupDraft
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "select";
    public List<string> Proxies { get; set; } = [];
    public List<string> UseProviders { get; set; } = [];
    public bool IncludeAll { get; set; }
    public bool IncludeAllProxies { get; set; }
    public bool IncludeAllProviders { get; set; }
    public string Filter { get; set; } = "";
    public string ExcludeFilter { get; set; } = "";
    public string ExcludeType { get; set; } = "";

    public string Url { get; set; } = "";
    public int? Interval { get; set; }
    public int? Timeout { get; set; }
    public int? Tolerance { get; set; }
    public int? MaxFailedTimes { get; set; }
    public string ExpectedStatus { get; set; } = "";
    public bool? Lazy { get; set; }

    public string Strategy { get; set; } = "";
    public bool? UseLightGbm { get; set; }
    public bool? CollectData { get; set; }
    public string PolicyPriority { get; set; } = "";

    public string Icon { get; set; } = "";
    public bool Hidden { get; set; }
    public bool DisableUdp { get; set; }
    public string InterfaceName { get; set; } = "";
    public int? RoutingMark { get; set; }
}

