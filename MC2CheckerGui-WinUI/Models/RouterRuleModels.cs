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
    public RouterRuleProviderInfo? Provider { get; set; }

    [ObservableProperty] public partial bool IsRuleEnabled { get; set; } = true;
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsLoadingContent { get; set; }
    [ObservableProperty] public partial bool IsBinaryMrs { get; set; }
    [ObservableProperty] public partial string EntryFilterText { get; set; } = "";
    [ObservableProperty] public partial string RawFileContent { get; set; } = "";
    [ObservableProperty] public partial string ResolvedRemotePath { get; set; } = "";
    [ObservableProperty] public partial string StatusNote { get; set; } = "";

    public bool IsRuleSet => string.Equals(RuleType, "RuleSet", StringComparison.OrdinalIgnoreCase) && Provider is not null;
    public ObservableCollection<string> AllEntries { get; } = [];
    public ObservableCollection<string> FilteredEntries { get; } = [];
}

