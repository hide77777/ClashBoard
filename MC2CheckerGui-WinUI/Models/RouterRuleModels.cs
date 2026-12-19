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

    [ObservableProperty] private bool _isRuleEnabled = true;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isLoadingContent;
    [ObservableProperty] private bool _isBinaryMrs;
    [ObservableProperty] private string _entryFilterText = "";
    [ObservableProperty] private string _rawFileContent = "";
    [ObservableProperty] private string _resolvedRemotePath = "";
    [ObservableProperty] private string _statusNote = "";

    public bool IsRuleSet => string.Equals(RuleType, "RuleSet", StringComparison.OrdinalIgnoreCase) && Provider is not null;
    public ObservableCollection<string> AllEntries { get; } = new();
    public ObservableCollection<string> FilteredEntries { get; } = new();
}

