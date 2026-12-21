using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui_WinUI.Views;
using Microsoft.UI.Dispatching;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.ViewModels;

public enum SortDirectionState { None, Descending, Ascending }

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly LogFileService _logFileService;
    private readonly ToolDownloadService _toolService = new();
    private readonly LocalMihomoService _mihomoService = new();
    private readonly SubscriptionService _subService = new();
    private readonly RouterApiService _routerService = new();
    private readonly AsyncPauseGate _pauseGate = new();

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _nodeFilterDebounceCts;
    private CancellationTokenSource? _leftResultFilterDebounceCts;
    private CancellationTokenSource? _leftResultSelSyncCts;
    private CancellationTokenSource? _rightResultFilterDebounceCts;
    private MihomoReleaseInfo? _latestMihomoRelease;
    private bool _suppressIpModeReload;
    private Dictionary<string, string>? _deferredTestGroupRestoreNodes;
    private readonly HashSet<string> _deferredTestGroupReassigned = [with(StringComparer.OrdinalIgnoreCase)];

    public bool IsLoadingRouterGroups { get; private set; }
    public RouterApiService RouterService => _routerService;
    public AppSettings Settings { get; }
    public LocalizationService Loc => LocalizationService.Instance;

    public ObservableCollection<SubscriptionProfile> Profiles { get; } = [];
    public ObservableCollection<NodeItem> AllNodes { get; } = [];
    public ObservableCollection<NodeItem> FilteredNodes { get; } = [];
    public ObservableCollection<RouterProxyGroupItem> RouterGroups { get; } = [];
    public ObservableCollection<ResultTabItem> LeftTabs { get; } = [];
    public ObservableCollection<ResultTabItem> RightTabs { get; } = [];
    public ObservableCollection<MeasureResult> LeftVisibleResults { get; } = [];
    public ObservableCollection<MeasureResult> RightVisibleResults { get; } = [];
    public ObservableCollection<LogLineItem> LogLines { get; } = [];

    public IReadOnlyList<TestModeOption> TestModes => TestModeOption.All;
    public int[] UpdateIntervalOptions { get; } = [100, 200, 500, 1000];
    public int[] ConcurrencyOptions { get; } = [8, 12, 16, 24, 32, 48];

    [ObservableProperty] public partial SubscriptionProfile? ActiveProfile { get; set; }
    [ObservableProperty] public partial string SubUrlInput { get; set; } = "";
    [ObservableProperty] public partial TestModeOption SelectedTestMode { get; set; } = TestModeOption.All[0];
    [ObservableProperty] public partial string TargetUrlInput { get; set; } = TestModeOption.All[0].DefaultUrl;

    [ObservableProperty] public partial string NodeFilterText { get; set; } = "";
    [ObservableProperty] public partial string NodeExcludeText { get; set; } = "×2 ipv6";
    [ObservableProperty] public partial bool ShowSelectedNodesOnly { get; set; }
    [ObservableProperty] public partial bool ShowIpv4BadgeOnly { get; set; }
    [ObservableProperty] public partial bool ShowIpv6BadgeOnly { get; set; }
    [ObservableProperty] public partial string SelectedCountText { get; set; } = "";

    [ObservableProperty] public partial string RouterApiUrl { get; set; } = "http://192.168.50.1:9990";
    [ObservableProperty] public partial string RouterSecret { get; set; } = "";
    [ObservableProperty] public partial string RouterStatusText { get; set; } = "";

    [ObservableProperty] public partial int UiUpdateIntervalMs { get; set; } = 500;
    [ObservableProperty] public partial int MeasureTimeoutMs { get; set; } = 5000;
    [ObservableProperty] public partial int YellowThresholdMs { get; set; } = 400;
    [ObservableProperty] public partial int RedThresholdMs { get; set; } = 800;
    [ObservableProperty] public partial int ParallelConcurrency { get; set; } = 12;
    [ObservableProperty] public partial string MeasureIpMode { get; set; } = "IPV4";

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsMihomoReady { get; set; }
    [ObservableProperty] public partial bool IsSplitView { get; set; }
    [ObservableProperty] public partial ResultTabItem? ActiveLeftTab { get; set; }
    [ObservableProperty] public partial ResultTabItem? ActiveRightTab { get; set; }

    [ObservableProperty] public partial string LeftFilterCountText { get; set; } = "";
    [ObservableProperty] public partial string RightFilterCountText { get; set; } = "";
    [ObservableProperty] public partial string LeftSortColumn { get; set; } = "";
    [ObservableProperty] public partial SortDirectionState LeftSortDirection { get; set; } = SortDirectionState.None;
    [ObservableProperty] public partial string RightSortColumn { get; set; } = "";
    [ObservableProperty] public partial SortDirectionState RightSortDirection { get; set; } = SortDirectionState.None;

    [ObservableProperty] public partial string StatusBarText { get; set; } = "";
    [ObservableProperty] public partial string StatusBarSummaryText { get; set; } = "";
    [ObservableProperty] public partial string MihomoStatusText { get; set; } = "";
    [ObservableProperty] public partial bool HasNewMihomoVersion { get; set; }
    [ObservableProperty] public partial string SelectedLanguage { get; set; } = "ja";

    public Func<string, string, Task>? ShowInfoDialogAsync { get; set; }
    public Func<string, string, Task<bool>>? ShowConfirmDialogAsync { get; set; }
    public Func<Task<TelegramConfig?>>? ShowTelegramSetupDialogAsync { get; set; }
    public Func<string, string, Task<string?>>? ShowTextInputDialogAsync { get; set; }
    public Func<Task<bool>>? ShowYouTubeCookieRefreshDialogAsync { get; set; }
    public Func<IYouTubeWebViewSession>? CreateYouTubeWebViewSession { get; set; }
    public Func<List<RouterProxyGroupItem>, Task<List<RouterProxyGroupItem>?>>? ShowRouterGroupPickerAsync { get; set; }
    public Func<ResultTabItem, bool>? SaveTabToFileWithDialog { get; set; }
    public Func<string, bool, Task<TabCloseSaveChoice>>? ShowSaveTabPromptAsync { get; set; }
    public event EventHandler? ResultsViewRefreshed;

    public bool CanStartTest => !IsBusy && !IsRunning && IsMihomoReady && GetFilteredSelectedCount() > 0;
    public bool CanStopTest => IsRunning;

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _logFileService = new LogFileService();
        Settings = StorageService.LoadSettings();

        Loc.SetLanguage(Settings.Language);
        SelectedLanguage = Loc.CurrentLanguage;

        LoadFromSettings();
        RestoreStartupLogs();
        RestoreTabsSession();
        UpdateMihomoVersionLabel();
    }

    private void LoadFromSettings()
    {
        _suppressIpModeReload = true;
        try
        {
            if (Settings.Profiles is { Count: > 0 })
            {
                foreach (var p in Settings.Profiles)
                {
                    p.IsSelected = false;
                    Profiles.Add(p);
                }
                ActiveProfile = Profiles.FirstOrDefault(p => p.Id == Settings.ActiveProfileId) ?? Profiles[0];
                ActiveProfile?.IsSelected = true;
            }

            SelectedTestMode = TestModeOption.FindByTag(Settings.SelectedTestModeTag);
            TargetUrlInput = !string.IsNullOrEmpty(Settings.CustomTargetUrl)
                ? Settings.CustomTargetUrl
                : SelectedTestMode.DefaultUrl;

            NodeFilterText = Settings.NodeFilterText;
            NodeExcludeText = Settings.NodeExcludeText;
            ShowSelectedNodesOnly = Settings.ShowSelectedNodesOnly;
            ShowIpv4BadgeOnly = Settings.ShowIpv4BadgeOnly;
            ShowIpv6BadgeOnly = Settings.ShowIpv6BadgeOnly;

            RouterApiUrl = !string.IsNullOrWhiteSpace(Settings.RouterApiUrl)
                ? Settings.RouterApiUrl!
                : "http://192.168.50.1:9990";
            RouterSecret = Settings.RouterSecret ?? "";

            UiUpdateIntervalMs = Settings.UiUpdateIntervalMs;
            MeasureTimeoutMs = Settings.MeasureTimeoutMs;
            YellowThresholdMs = Settings.YellowThresholdMs;
            RedThresholdMs = Settings.RedThresholdMs;
            MeasureResult.CurrentYellowThresholdMs = YellowThresholdMs;
            MeasureResult.CurrentRedThresholdMs = RedThresholdMs;

            ParallelConcurrency = Settings.ParallelConcurrency;
            MeasureIpMode = Settings.MeasureIpMode;

            StatusBarText = Loc.Get("Status_Init");
            RouterStatusText = Loc.Get("Label_RouterStatusInit");
            UpdateSelectedCountLabel();
        }
        finally
        {
            _suppressIpModeReload = false;
        }
    }

    public async Task InitializeStartupAsync()
    {
        var routerTask = RefreshRouterGroupsAsync();
        var mihomoCheckTask = CheckMihomoUpdateSilentAsync();

        if (ActiveProfile is not null)
        {
            await ActivateProfileAsync(ActiveProfile, forceDownload: false);
        }
        else if (ToolDownloadService.ResolveMihomoPath(Settings) is null)
        {
            await EnsureMihomoInstalledAsync();
        }

        await Task.WhenAll(routerTask, mihomoCheckTask);
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        Loc.SetLanguage(value);
        Settings.Language = Loc.CurrentLanguage;
        SaveCurrentSettings();
        OnPropertyChanged(nameof(Loc));
        foreach (var p in Profiles) p.RefreshRelativeTime();
        UpdateSelectedCountLabel();
        UpdateMihomoVersionLabel();
    }

    partial void OnSelectedTestModeChanged(TestModeOption value)
    {
        bool wasDefaultUrl = string.IsNullOrWhiteSpace(TargetUrlInput)
            || TestModeOption.All.Any(m => string.Equals(m.DefaultUrl, TargetUrlInput.Trim(), StringComparison.OrdinalIgnoreCase));
        if (wasDefaultUrl)
            TargetUrlInput = value.DefaultUrl;

        bool curAllowed = MeasureIpMode switch
        {
            "IPV4" => value.AllowIpv4,
            "IPV6" => value.AllowIpv6,
            _ => value.AllowDual
        };
        if (!curAllowed)
        {
            if (value.AllowDual) MeasureIpMode = "DUAL";
            else if (value.AllowIpv4) MeasureIpMode = "IPV4";
            else if (value.AllowIpv6) MeasureIpMode = "IPV6";
        }
    }

    partial void OnMeasureIpModeChanged(string value)
    {
        if (_suppressIpModeReload || IsBusy || IsRunning || ActiveProfile is null) return;
        _ = ActivateProfileAsync(ActiveProfile, forceDownload: false);
    }

    partial void OnYellowThresholdMsChanged(int value)
    {
        if (value <= 0) return;
        MeasureResult.CurrentYellowThresholdMs = value;
        RefreshResultThresholdColors();
    }

    partial void OnRedThresholdMsChanged(int value)
    {
        if (value <= 0) return;
        MeasureResult.CurrentRedThresholdMs = value;
        RefreshResultThresholdColors();
    }

    private void RefreshResultThresholdColors()
    {
        foreach (var r in LeftVisibleResults) r.RefreshThresholdColors();
        foreach (var r in RightVisibleResults) r.RefreshThresholdColors();
    }

    partial void OnNodeFilterTextChanged(string value) => ScheduleNodeFilter();
    partial void OnNodeExcludeTextChanged(string value) => ScheduleNodeFilter();
    partial void OnShowSelectedNodesOnlyChanged(bool value) => ApplyNodeFilterImmediate();
    partial void OnShowIpv4BadgeOnlyChanged(bool value) => ApplyNodeFilterImmediate();
    partial void OnShowIpv6BadgeOnlyChanged(bool value) => ApplyNodeFilterImmediate();

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartTest));
        OnPropertyChanged(nameof(CanStopTest));
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartTest));
        OnPropertyChanged(nameof(CanStopTest));
    }

    partial void OnIsMihomoReadyChanged(bool value) => OnPropertyChanged(nameof(CanStartTest));

    partial void OnActiveLeftTabChanged(ResultTabItem? value)
    {
        foreach (var t in LeftTabs) t.IsActiveTab = t == value;
        StatusBarSummaryText = value?.Summary ?? "";
        RefreshLeftVisibleResults();
    }

    partial void OnActiveRightTabChanged(ResultTabItem? value)
    {
        foreach (var t in RightTabs) t.IsActiveTab = t == value;
        RefreshRightVisibleResults();
    }

    partial void OnIsSplitViewChanged(bool value)
    {
        if (value)
        {
            if (RightTabs.Count == 0)
            {
                if (LeftTabs.Count > 1)
                {
                    var moveTab = LeftTabs[^1] == ActiveLeftTab ? LeftTabs[^2] : LeftTabs[^1];
                    LeftTabs.Remove(moveTab);
                    moveTab.PaneIndex = 1;
                    RightTabs.Add(moveTab);
                    ActiveRightTab = moveTab;
                }
                else
                {
                    var empty = CreateDefaultEmptyTab(1);
                    RightTabs.Add(empty);
                    ActiveRightTab = empty;
                }
            }
            ActiveRightTab ??= RightTabs[0];
        }
        else
        {
            while (RightTabs.Count > 0)
            {
                var t = RightTabs[0];
                RightTabs.RemoveAt(0);
                t.PaneIndex = 0;
                t.IsActiveTab = false;
                LeftTabs.Add(t);
            }
            ActiveRightTab = null;
        }
        SaveTabsSession();
    }

    private void ScheduleNodeFilter()
    {
        _nodeFilterDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _nodeFilterDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(80, cts.Token);
                _dispatcher.TryEnqueue(ApplyNodeFilterImmediate);
            }
            catch (OperationCanceledException) { }
        });
    }

    private bool MatchesNodeTextAndBadgeFilter(NodeItem node, bool anyHasIpv4)
    {
        string[] includeTokens = SplitFilterTokens(NodeFilterText);
        string[] excludeTokens = SplitFilterTokens(NodeExcludeText);

        if (ShowIpv4BadgeOnly)
        {
            bool treatAsIpv4 = anyHasIpv4 ? node.HasIpv4 : !node.HasIpv6;
            if (!treatAsIpv4) return false;
        }
        if (ShowIpv6BadgeOnly && !node.HasIpv6) return false;
        if (includeTokens.Length > 0 && !includeTokens.All(t => node.Name.Contains(t, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (excludeTokens.Length > 0 && excludeTokens.Any(t => node.Name.Contains(t, StringComparison.OrdinalIgnoreCase)))
            return false;

        return true;
    }

    public void ApplyNodeFilterImmediate()
    {
        bool anyHasIpv4 = AllNodes.Any(n => n.HasIpv4);
        FilteredNodes.Clear();
        foreach (var node in AllNodes)
        {
            if (ShowSelectedNodesOnly && !node.IsSelected) continue;
            if (!MatchesNodeTextAndBadgeFilter(node, anyHasIpv4)) continue;
            FilteredNodes.Add(node);
        }
        UpdateSelectedCountLabel();
    }

    private static string[] SplitFilterTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([' ', '\u3000'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private int GetFilteredSelectedCount()
    {
        bool anyHasIpv4 = AllNodes.Any(n => n.HasIpv4);
        int selected = 0;
        foreach (var n in AllNodes)
        {
            if (!MatchesNodeTextAndBadgeFilter(n, anyHasIpv4)) continue;
            if (n.IsSelected) selected++;
        }
        return selected;
    }

    public void UpdateSelectedCountLabel()
    {
        // §4.3(c) 厳密仕様: 分母 m = フィルタ合致総数、分子 n = そのうち IsSelected == true
        bool anyHasIpv4 = AllNodes.Any(n => n.HasIpv4);
        int visibleTotal = 0;
        int selectedInVisible = 0;
        foreach (var n in AllNodes)
        {
            if (!MatchesNodeTextAndBadgeFilter(n, anyHasIpv4)) continue;
            visibleTotal++;
            if (n.IsSelected) selectedInVisible++;
        }

        SelectedCountText = Loc.Format("Label_SelectedCountFmt", selectedInVisible, visibleTotal);
        OnPropertyChanged(nameof(CanStartTest));
        UpdateResultFilterCountLabels();
    }

    public void SyncNodeSelection(string nodeName, bool isSelected)
    {
        foreach (var n in AllNodes)
        {
            if (n.Name == nodeName && n.IsSelected != isSelected)
                n.IsSelected = isSelected;
        }
        foreach (var tab in LeftTabs.Concat(RightTabs))
        {
            foreach (var r in tab.Results)
            {
                if (r.Node == nodeName && r.IsSelected != isSelected)
                    r.IsSelected = isSelected;
            }
        }
        ActiveProfile?.SelectedNodes = [.. AllNodes.Where(n => n.IsSelected).Select(n => n.Name)];
        if (ShowSelectedNodesOnly)
            ApplyNodeFilterImmediate();
        else
            UpdateSelectedCountLabel();
    }

    public void ToggleResultRowsSelection(IEnumerable<MeasureResult> rows)
    {
        var primaryRows = rows.Where(r => r.IsPrimaryRow).ToList();
        if (primaryRows.Count == 0) return;

        bool targetSelected = !primaryRows.All(r => r.IsSelected);
        var nodeNames = primaryRows.Select(r => r.Node).ToHashSet(StringComparer.Ordinal);

        foreach (var n in AllNodes)
        {
            if (nodeNames.Contains(n.Name) && n.IsSelected != targetSelected)
                n.IsSelected = targetSelected;
        }
        foreach (var tab in LeftTabs.Concat(RightTabs))
        {
            foreach (var r in tab.Results)
            {
                if (nodeNames.Contains(r.Node) && r.IsSelected != targetSelected)
                    r.IsSelected = targetSelected;
            }
        }
        ActiveProfile?.SelectedNodes = [.. AllNodes.Where(n => n.IsSelected).Select(n => n.Name)];
        if (ShowSelectedNodesOnly)
            ApplyNodeFilterImmediate();
        else
            UpdateSelectedCountLabel();
    }

    [RelayCommand]
    public void SelectAllFilteredNodes()
    {
        foreach (var n in FilteredNodes) n.IsSelected = true;
        SyncResultRowsFromAllNodes();
        PersistNodeSelectionsToProfile();
        if (ShowSelectedNodesOnly) ApplyNodeFilterImmediate();
        else UpdateSelectedCountLabel();
    }

    [RelayCommand]
    public void DeselectAllFilteredNodes()
    {
        foreach (var n in FilteredNodes) n.IsSelected = false;
        SyncResultRowsFromAllNodes();
        PersistNodeSelectionsToProfile();
        if (ShowSelectedNodesOnly) ApplyNodeFilterImmediate();
        else UpdateSelectedCountLabel();
    }

    [RelayCommand]
    public void ToggleRegionNodes(string regionKey)
    {
        var matched = FilteredNodes.Where(n => RegionMatcher.IsMatch(n.Name, regionKey)).ToList();
        if (matched.Count == 0) return;
        bool allSelected = matched.All(n => n.IsSelected);
        foreach (var n in matched)
            n.IsSelected = !allSelected;
        SyncResultRowsFromAllNodes();
        PersistNodeSelectionsToProfile();
        if (ShowSelectedNodesOnly) ApplyNodeFilterImmediate();
        else UpdateSelectedCountLabel();
    }

    private void SyncResultRowsFromAllNodes()
    {
        var selectedSet = AllNodes
            .Where(n => n.IsSelected)
            .Select(n => n.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var tab in LeftTabs.Concat(RightTabs))
        {
            foreach (var r in tab.Results)
            {
                bool shouldSelect = selectedSet.Contains(r.Node);
                if (r.IsSelected != shouldSelect)
                    r.IsSelected = shouldSelect;
            }
        }
    }

    private void PersistNodeSelectionsToProfile()
    {
        if (ActiveProfile is not null)
        {
            ActiveProfile.SelectedNodes = [.. AllNodes.Where(n => n.IsSelected).Select(n => n.Name)];
            SaveCurrentSettings();
        }
    }

    [RelayCommand]
    public async Task ImportOrReloadProfileAsync()
    {
        if (IsBusy || IsRunning) return;
        string url = SubUrlInput.Trim();
        if (string.IsNullOrEmpty(url))
        {
            if (ActiveProfile is not null)
                await ActivateProfileAsync(ActiveProfile, forceDownload: false);
            else if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_MissingSubUrl"));
            return;
        }

        SubUrlInput = "";
        var existing = Profiles.FirstOrDefault(p => string.Equals(p.Url.Trim(), url, StringComparison.Ordinal));
        if (existing is not null)
        {
            await ActivateProfileAsync(existing, forceDownload: true);
        }
        else
        {
            var profile = new SubscriptionProfile
            {
                Name = $"Profile {Profiles.Count + 1}",
                Url = url
            };
            Profiles.Add(profile);
            await ActivateProfileAsync(profile, forceDownload: true);
        }
    }

    [RelayCommand]
    public async Task UpdateAllProfilesAsync()
    {
        if (IsBusy || IsRunning) return;
        if (Profiles.Count == 0)
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_MissingSubUrl"));
            return;
        }

        IsBusy = true;
        try
        {
            StatusBarText = Loc.Get("Status_UpdatingSub");
            var tasks = Profiles.ToList().Select(async p =>
            {
                p.IsUpdating = true;
                try
                {
                    AppendLog(Loc.Format("Log_DownloadSubscription", p.Name));
                    byte[] bytes = await _subService.DownloadSubscriptionAsync(p);
                    AppendLog(Loc.Format("Log_SubscriptionDownloaded", p.Name, bytes.Length / 1024.0));
                }
                catch (Exception ex)
                {
                    AppendLog(Loc.Format("Log_SubLoadErrorFmt", ex.Message));
                }
                finally
                {
                    p.IsUpdating = false;
                }
            });

            await Task.WhenAll(tasks);

            SaveCurrentSettings();
            if (ActiveProfile is not null)
                await ActivateProfileInternalAsync(ActiveProfile, forceDownload: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ActivateProfileAsync(SubscriptionProfile profile, bool forceDownload)
    {
        if (IsBusy || IsRunning) return;
        IsBusy = true;
        try
        {
            await ActivateProfileInternalAsync(profile, forceDownload);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ActivateProfileInternalAsync(SubscriptionProfile profile, bool forceDownload)
    {
        bool isSwitching = !ReferenceEquals(ActiveProfile, profile);
        foreach (var p in Profiles) p.IsSelected = ReferenceEquals(p, profile);
        ActiveProfile = profile;
        if (isSwitching) ShowSelectedNodesOnly = false;

        string? mihomoExe = await EnsureMihomoInstalledAsync();
        if (string.IsNullOrEmpty(mihomoExe))
        {
            StatusBarText = Loc.Get("Status_ToolError");
            return;
        }

        try
        {
            byte[]? yamlBytes = null;
            string sourceLabel;

            if (!forceDownload)
            {
                StatusBarText = Loc.Get("Status_LoadingLocalYaml");
                yamlBytes = await SubscriptionService.TryLoadCachedYamlAsync(profile.Url);
                sourceLabel = Loc.Get("Source_LocalYaml");
            }
            else
            {
                sourceLabel = Loc.Get("Source_Updated");
            }

            if (yamlBytes is null)
            {
                profile.IsUpdating = true;
                try
                {
                    StatusBarText = Loc.Get("Status_UpdatingSub");
                    AppendLog(Loc.Format("Log_DownloadSubscription", profile.Url));
                    yamlBytes = await _subService.DownloadSubscriptionAsync(profile);
                    AppendLog(Loc.Format("Log_SubscriptionDownloaded", profile.Name, yamlBytes.Length / 1024.0));
                    sourceLabel = forceDownload ? Loc.Get("Source_Updated") : Loc.Get("Source_Downloaded");
                }
                finally
                {
                    profile.IsUpdating = false;
                }
            }
            else
            {
                AppendLog(Loc.Format("Log_LocalYamlLoaded", profile.Name, yamlBytes.Length / 1024.0, sourceLabel));
            }

            StatusBarText = Loc.Get("Status_StartingMihomo");
            var rawNodes = await _mihomoService.StartAndFetchNodesAsync(mihomoExe, yamlBytes, MeasureIpMode);
            var (validNodes, excludedCount) = SubscriptionService.FilterValidNodes(rawNodes);

            AllNodes.Clear();
            var savedSelection = profile.SelectedNodes is not null
                ? new HashSet<string>(profile.SelectedNodes, StringComparer.Ordinal)
                : null;

            for (int i = 0; i < validNodes.Count; i++)
            {
                string name = validNodes[i];
                bool isSel = savedSelection is null || savedSelection.Contains(name);
                AllNodes.Add(new NodeItem(i + 1, name, isSel));
            }

            IsMihomoReady = true;
            ApplyNodeFilterImmediate();
            SaveCurrentSettings();

            AppendLog(Loc.Format("Log_NodesLoaded", profile.Name, validNodes.Count, excludedCount));
            StatusBarText = Loc.Format("Status_LoadedFmt", profile.Name, validNodes.Count);
        }
        catch (Exception ex)
        {
            IsMihomoReady = false;
            _mihomoService.Stop();
            StatusBarText = Loc.Get("Status_LoadError");
            AppendLog(Loc.Format("Log_SubLoadErrorFmt", ex.Message));
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Error"), ex.Message);
        }
        finally
        {
            profile.IsUpdating = false;
        }
    }

    public void DeleteProfile(SubscriptionProfile profile)
    {
        if (IsBusy || IsRunning) return;
        bool wasActive = ReferenceEquals(ActiveProfile, profile);
        Profiles.Remove(profile);
        if (wasActive)
        {
            ActiveProfile = null;
            IsMihomoReady = false;
            _mihomoService.Stop();
            AllNodes.Clear();
            FilteredNodes.Clear();
            UpdateSelectedCountLabel();
        }
        SaveCurrentSettings();
    }

    private async Task<string?> EnsureMihomoInstalledAsync()
    {
        string? existing = ToolDownloadService.ResolveMihomoPath(Settings);
        if (!string.IsNullOrEmpty(existing))
        {
            UpdateMihomoVersionLabel();
            return existing;
        }

        try
        {
            AppendLog(Loc.Get("Log_AutoDownloadMihomo"));
            var release = await _toolService.FetchLatestReleaseAsync();
            if (release is null) return null;

            int logIdx = AppendLogWithIndex(Loc.Format("Log_DownloadingToolFmt", release.AssetName));
            string path = await _toolService.DownloadAndInstallMihomoAsync(
                release,
                UiUpdateIntervalMs,
                p => _dispatcher.TryEnqueue(() => UpdateLogSuffix(logIdx, ToolDownloadService.FormatProgressText(p))));

            _dispatcher.TryEnqueue(() => UpdateLogSuffix(logIdx, Loc.Format("Log_DownloadToolDoneFmt", new FileInfo(path).Length / 1048576.0)));
            Settings.MihomoPath = path;
            SaveCurrentSettings();
            UpdateMihomoVersionLabel();
            return path;
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Format("Log_ToolErrorFmt", ex.Message));
            return null;
        }
    }

    private async Task CheckMihomoUpdateSilentAsync()
    {
        try
        {
            var latest = await _toolService.FetchLatestReleaseAsync();
            _latestMihomoRelease = latest;
            string? local = ToolDownloadService.ResolveMihomoPath(Settings);
            bool hasNew = ToolDownloadService.IsUpdateAvailable(local, latest);
            _dispatcher.TryEnqueue(() => HasNewMihomoVersion = hasNew);
        }
        catch { }
    }

    [RelayCommand]
    public async Task UpdateMihomoAsync()
    {
        if (IsBusy || IsRunning) return;
        IsBusy = true;
        try
        {
            _mihomoService.Stop();
            IsMihomoReady = false;

            var release = _latestMihomoRelease ?? await _toolService.FetchLatestReleaseAsync();
            if (release is null) return;

            int logIdx = AppendLogWithIndex(Loc.Format("Log_DownloadingToolFmt", release.AssetName));
            string path = await _toolService.DownloadAndInstallMihomoAsync(
                release,
                UiUpdateIntervalMs,
                p => _dispatcher.TryEnqueue(() => UpdateLogSuffix(logIdx, ToolDownloadService.FormatProgressText(p))));

            UpdateLogSuffix(logIdx, Loc.Format("Log_DownloadToolDoneFmt", new FileInfo(path).Length / 1048576.0));
            AppendLog(Loc.Get("Log_MihomoUpdated"));
            StatusBarText = Loc.Get("Status_MihomoUpdated");

            Settings.MihomoPath = path;
            HasNewMihomoVersion = false;
            SaveCurrentSettings();
            UpdateMihomoVersionLabel();

            if (ActiveProfile is not null)
                await ActivateProfileInternalAsync(ActiveProfile, forceDownload: false);
        }
        catch (Exception ex)
        {
            StatusBarText = Loc.Get("Status_ToolError");
            AppendLog(Loc.Format("Log_ToolErrorFmt", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void UpdateMihomoVersionLabel()
    {
        string? exe = ToolDownloadService.ResolveMihomoPath(Settings);
        if (string.IsNullOrEmpty(exe))
        {
            MihomoStatusText = $"mihomo: {Loc.Get("Tool_NotFetched")}";
            return;
        }
        var meta = ToolDownloadService.LoadToolMetadata();
        MihomoStatusText = !string.IsNullOrWhiteSpace(meta?.Mihomo?.Version)
            ? $"mihomo: {meta.Mihomo.Version}"
            : $"mihomo: {File.GetLastWriteTime(exe):yyyy-MM-dd}";
    }

    [RelayCommand]
    public async Task StartMeasurementAsync()
    {
        if (IsBusy || IsRunning) return;

        if (!IsMihomoReady || !_mihomoService.IsRunning)
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_NoSubLoaded"));
            return;
        }

        // 表示対象フィルタに合致し、かつ選択されているノードのみ測定対象とする
        bool anyHasIpv4 = AllNodes.Any(n => n.HasIpv4);
        var selectedNodes = AllNodes
            .Where(n => MatchesNodeTextAndBadgeFilter(n, anyHasIpv4) && n.IsSelected)
            .ToList();

        if (selectedNodes.Count == 0)
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_NoNodeSelected"));
            return;
        }

        string modeTag = SelectedTestMode.Tag;
        string targetUrl = TargetUrlInput.Trim();
        if (modeTag is "YT_SPEED" or "GITHUB" or "CLOUDFLARE" or "CUSTOM_URL" && string.IsNullOrEmpty(targetUrl))
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_MissingTargetUrl"));
            return;
        }

        TelegramConfig? tgConfig = null;
        if (modeTag == "TELEGRAM")
        {
            tgConfig = TelegramSpeedService.LoadTelegramConfig();
            if (tgConfig is null && ShowTelegramSetupDialogAsync is not null)
            {
                tgConfig = await ShowTelegramSetupDialogAsync();
                if (tgConfig is null)
                {
                    StatusBarText = Loc.Get("Status_TgSetupCancelled");
                    AppendLog(Loc.Get("Log_TgSetupCancelled"));
                    return;
                }
                TelegramSpeedService.SaveTelegramConfig(tgConfig);
            }
            if (tgConfig is null) return;
        }

        SaveCurrentSettings();

        var tab = PrepareTabForNewMeasurement(SelectedTestMode, targetUrl);
        IsRunning = true;
        _pauseGate.Resume();
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;

        _deferredTestGroupRestoreNodes = null;
        _deferredTestGroupReassigned.Clear();
        try
        {
            AppendLog(Loc.Format("Log_TestStartedFmt", SelectedTestMode.DisplayName, selectedNodes.Count));

            if (!string.IsNullOrWhiteSpace(RouterApiUrl))
            {
                _deferredTestGroupRestoreNodes = await _routerService.TrySwitchProtectedGroupsToDirectAsync(
                    RouterApiUrl,
                    RouterSecret,
                    (g, n) => _dispatcher.TryEnqueue(() => SyncRouterGroupCurrentNode(g, n)),
                    warn => AppendLog(warn),
                    ct);
                foreach (var kv in _deferredTestGroupRestoreNodes)
                {
                    AppendLog(Loc.Format("Log_RouterGroupSwitchFmt", kv.Key, "DIRECT"));
                }
            }

            if (SelectedTestMode.IsParallel)
                await RunParallelCheckModeAsync(tab, selectedNodes, modeTag, targetUrl, ct);
            else
                await RunSerialSpeedModeAsync(tab, selectedNodes, modeTag, targetUrl, tgConfig, ct);

            if (!ct.IsCancellationRequested)
            {
                StatusBarText = Loc.Get("Status_Ready");
                AppendLog(FormatCompletionLog(Loc.Get("Log_AllTestsDone"), tab.Results));
            }
        }
        catch (OperationCanceledException)
        {
            MarkIncompleteRowsCancelled(tab.Results);
            StatusBarText = Loc.Get("Status_Cancelled");
            AppendLog(FormatCompletionLog(Loc.Get("Log_CancelledByUser"), tab.Results));
        }
        catch (Exception ex)
        {
            StatusBarText = Loc.Get("Status_ErrorExit");
            AppendLog(Loc.Format("Log_ExecErrorFmt", ex.Message));
        }
        finally
        {
            if (_deferredTestGroupRestoreNodes is { Count: > 0 } restoreMap)
            {
                bool anyReassigned = false;
                foreach (var kv in restoreMap)
                {
                    bool reassigned = _deferredTestGroupReassigned.Contains(kv.Key);
                    if (reassigned)
                    {
                        var res = await _routerService.AssignNodeAsync(
                            RouterApiUrl,
                            RouterSecret,
                            kv.Key,
                            kv.Value,
                            ensureMasterUsesManual: RouterApiService.IsGroupMatch(kv.Key, "Manual"));
                        if (res.Success)
                        {
                            anyReassigned = true;
                            string resolvedNode = string.IsNullOrWhiteSpace(res.ResolvedNode) ? kv.Value : res.ResolvedNode;
                            SyncRouterGroupCurrentNode(res.ResolvedGroup, resolvedNode);
                            await _routerService.CloseGroupConnectionsAsync(RouterApiUrl, RouterSecret, res.ResolvedGroup);
                            AppendLog(Loc.Format("Log_RouterGroupSwitchFmt", res.ResolvedGroup, resolvedNode));
                        }
                        else
                        {
                            AppendLog(Loc.Format("Status_RouterSwitchFailFmt", kv.Key));
                        }
                    }
                    else
                    {
                        await _routerService.RestoreGroupNodeAsync(RouterApiUrl, RouterSecret, kv.Key, kv.Value);
                        SyncRouterGroupCurrentNode(kv.Key, kv.Value);
                        AppendLog(Loc.Format("Log_RouterGroupSwitchFmt", kv.Key, kv.Value));
                    }
                }

                // 測定中の再割当があった場合は、Main Proxy の連動切替も含めて最新表示に同期する
                if (anyReassigned)
                {
                    await RefreshRouterGroupsAsync();
                }
            }
            _deferredTestGroupRestoreNodes = null;
            _deferredTestGroupReassigned.Clear();

            tab.IsRunning = false;
            UpdateTabSummary(tab);
            UpdateNodeIpBadges(tab.Results);
            RefreshLeftVisibleResults();
            RefreshRightVisibleResults();
            SaveTabsSession();

            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    [RelayCommand]
    public async Task StopMeasurementAsync()
    {
        if (!IsRunning || _runCts is null || _runCts.IsCancellationRequested) return;
        _pauseGate.Pause();
        try
        {
            bool confirmed = ShowConfirmDialogAsync is null
                || await ShowConfirmDialogAsync(Loc.Get("Title_Confirm"), Loc.Get("Dlg_AbortConfirm"));
            if (confirmed)
            {
                StatusBarText = Loc.Get("Status_Cancelling");
                _runCts?.Cancel();
            }
        }
        finally
        {
            _pauseGate.Resume();
        }
    }

    private async Task RunParallelCheckModeAsync(
        ResultTabItem tab,
        List<NodeItem> nodes,
        string modeTag,
        string targetUrl,
        CancellationToken ct)
    {
        int concurrency = Math.Min(Math.Clamp(ParallelConcurrency, 1, 48), nodes.Count);
        double timeoutSec = Math.Max(0.5, MeasureTimeoutMs / 1000.0);

        AppendLog(Loc.Format("Log_ParallelRunningFmt", concurrency, SelectedTestMode.DisplayName));

        var clients = new HttpClient[concurrency];
        var freeSlots = new ConcurrentQueue<int>();
        for (int s = 0; s < concurrency; s++)
        {
            clients[s] = LocalMihomoService.CreateProxyHttpClient(timeoutSec, LocalMihomoService.WorkerBasePort + s);
            freeSlots.Enqueue(s);
        }

        using var sem = new SemaphoreSlim(concurrency);
        int completed = 0;
        int total = nodes.Count;

        try
        {
            var tasks = nodes.Select(async (nodeItem, idx) =>
            {
                await _pauseGate.WaitAsync(ct);
                await sem.WaitAsync(ct);
                if (!freeSlots.TryDequeue(out int slot))
                    slot = 0;

                try
                {
                    await _pauseGate.WaitAsync(ct);
                    ct.ThrowIfCancellationRequested();

                    string groupName = $"TEST_GROUP_{slot}";
                    bool switched = await _mihomoService.SwitchNodeAsync(groupName, nodeItem.Name, 30, ct);
                    if (!switched)
                    {
                        _dispatcher.TryEnqueue(() => AppendLog(Loc.Format("Log_SwitchFailedFmt", nodeItem.Name)));
                        return;
                    }

                    var row = new MeasureResult
                    {
                        Index = idx + 1,
                        SubOrder = 0,
                        Node = nodeItem.Name,
                        Status = Loc.Get("Status_Measuring"),
                        IsSelected = nodeItem.IsSelected
                    };

                    var client = clients[slot];
                    switch (modeTag)
                    {
                        case "PING_204":
                            await NetworkProbeService.CheckGstaticPingEndpointAsync(row, client, targetUrl, MeasureIpMode, MeasureTimeoutMs, ct);
                            break;
                        case "YT_REGION":
                            await NetworkProbeService.CheckYouTubeRegionAsync(row, client, targetUrl, MeasureIpMode, MeasureTimeoutMs, ct);
                            break;
                        case "GEMINI":
                            await NetworkProbeService.CheckGeminiUnlockAsync(row, client, targetUrl, MeasureIpMode, MeasureTimeoutMs, ct);
                            break;
                        case "ANTIGRAVITY":
                            await NetworkProbeService.CheckAntigravityUnlockAsync(row, client, targetUrl, MeasureIpMode, MeasureTimeoutMs, ct);
                            break;
                    }

                    if (ct.IsCancellationRequested) return;

                    int doneNow = Interlocked.Increment(ref completed);
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        tab.Results.Add(row);
                        UpdateTabSummary(tab);
                        string statusFmtKey = modeTag == "PING_204" ? "Status_ParallelPing" : "Status_ParallelCheck";
                        StatusBarText = Loc.Format(statusFmtKey, doneNow, total);
                        if (ActiveLeftTab == tab) RefreshLeftVisibleResults();
                        if (ActiveRightTab == tab) RefreshRightVisibleResults();
                    });
                }
                finally
                {
                    freeSlots.Enqueue(slot);
                    sem.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);
            AppendLog(Loc.Format("Log_ParallelDoneFmt", completed));
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    private async Task RunSerialSpeedModeAsync(
        ResultTabItem tab,
        List<NodeItem> nodes,
        string modeTag,
        string targetUrl,
        TelegramConfig? tgConfig,
        CancellationToken ct)
    {
        double checkTimeoutSec = Math.Max(0.5, MeasureTimeoutMs / 1000.0);
        double speedTimeoutSec = SpeedTestService.DirectMaxTimeSeconds + 2.0;

        using var checkClient = LocalMihomoService.CreateProxyHttpClient(checkTimeoutSec, LocalMihomoService.SerialMixedPort);
        using var speedClient = LocalMihomoService.CreateProxyHttpClient(speedTimeoutSec, LocalMihomoService.SerialMixedPort);

        YouTubeCapturedRequest? preResolvedYtRequest = null;
        var ytCookieState = new YouTubeCookieSessionState();
        await using IYouTubeWebViewSession? ytWebViewSession =
            modeTag == "YT_SPEED" ? CreateYouTubeWebViewSession?.Invoke() : null;

        if (modeTag == "YT_SPEED")
        {
            preResolvedYtRequest = await YouTubeSpeedService.TryPreResolveStreamAsync(
                _mihomoService,
                (List<string>)[.. nodes.Select(n => n.Name)],
                targetUrl,
                MeasureTimeoutMs,
                ShowYouTubeCookieRefreshDialogAsync,
                ytWebViewSession,
                ytCookieState,
                msg => _dispatcher.TryEnqueue(() => AppendLog(msg)),
                ct);
        }

        if (modeTag == "TELEGRAM" && tgConfig is not null && nodes.Count > 0)
        {
            await _mihomoService.SwitchNodeAsync("TEST_GROUP", nodes[0].Name, 40, ct);
            await TelegramSpeedService.EnsureAuthorizedAsync(
                tgConfig,
                MeasureIpMode,
                MeasureTimeoutMs,
                (title, prompt) => ShowTextInputDialogAsync is not null
                    ? ShowTextInputDialogAsync(title, prompt)
                    : Task.FromResult<string?>(null),
                ct);
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            await _pauseGate.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();

            var nodeItem = nodes[i];
            int rowIndex = i + 1;

            if (!await _mihomoService.SwitchNodeAsync("TEST_GROUP", nodeItem.Name, 40, ct))
            {
                AppendLog(Loc.Format("Log_SwitchFailedFmt", nodeItem.Name));
                continue;
            }
            if (modeTag == "YT_SPEED")
            {
                await _mihomoService.CloseAllConnectionsAsync(ct);
            }

            string statusKey = modeTag switch
            {
                "YT_SPEED" => "Status_YtSpeedNode",
                "GOOGLE_SPEED" => "Status_GoogleNode",
                "TWITTER" => "Status_TwitterNode",
                _ => "Status_TestingNode"
            };
            StatusBarText = Loc.Format(statusKey, rowIndex, nodes.Count, nodeItem.Name);

            var primaryRow = new MeasureResult
            {
                Index = rowIndex,
                SubOrder = 0,
                Node = nodeItem.Name,
                Status = Loc.Get("Status_Measuring"),
                IsSelected = nodeItem.IsSelected
            };

            MeasureResult? imgRow = null;
            MeasureResult? vidRow = null;

            if (modeTag == "TWITTER")
            {
                double mult = RegionMatcher.GetTrafficMultiplier(nodeItem.Name);
                double? multOverride = RegionMatcher.HasNonUnitMultiplier(mult) ? mult : null;

                imgRow = new MeasureResult
                {
                    Index = rowIndex,
                    SubOrder = 1,
                    Node = Loc.Get("Row_TwitterImg"),
                    Status = Loc.Get("Status_Waiting"),
                    TrafficMultiplierOverride = multOverride,
                    IsSelected = nodeItem.IsSelected
                };
                vidRow = new MeasureResult
                {
                    Index = rowIndex,
                    SubOrder = 2,
                    Node = Loc.Get("Row_TwitterVid"),
                    Status = Loc.Get("Status_Waiting"),
                    TrafficMultiplierOverride = multOverride,
                    IsSelected = nodeItem.IsSelected
                };
            }

            _dispatcher.TryEnqueue(() =>
            {
                tab.Results.Add(primaryRow);
                if (imgRow is not null) tab.Results.Add(imgRow);
                if (vidRow is not null) tab.Results.Add(vidRow);
                if (ActiveLeftTab == tab) RefreshLeftVisibleResults();
                if (ActiveRightTab == tab) RefreshRightVisibleResults();
            });

            _ = Task.Run(async () =>
            {
                string country = await NetworkProbeService.LookupNodeExitCountryAsync(checkClient, MeasureIpMode, MeasureTimeoutMs, ct);
                if (country != "-" && primaryRow.RegionCode == "-")
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (primaryRow.RegionCode == "-")
                            primaryRow.RegionCode = country;
                    });
                }
            }, ct);

            string currentStage = Loc.Get("Stage_DirectDownloading");
            int nodeRunActive = 1;
            var swNode = Stopwatch.StartNew();
            using var stageTimerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stageTimerTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try
                {
                    while (await timer.WaitForNextTickAsync(stageTimerCts.Token))
                    {
                        if (Volatile.Read(ref nodeRunActive) == 0) break;
                        int sec = (int)swNode.Elapsed.TotalSeconds;
                        string stageText = $"{Volatile.Read(ref currentStage)} ({sec}s)";
                        _dispatcher.TryEnqueue(() =>
                        {
                            if (Volatile.Read(ref nodeRunActive) == 1)
                                primaryRow.Detail = stageText;
                        });
                    }
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);

            int logLineIdx = AppendLogWithIndex($"[{rowIndex}/{nodes.Count}] {nodeItem.Name} ...");

            try
            {
                void NotifyUi() => _dispatcher.TryEnqueue(() =>
                {
                    if (ActiveLeftTab == tab) RefreshLeftVisibleResults();
                    if (ActiveRightTab == tab) RefreshRightVisibleResults();
                });

                switch (modeTag)
                {
                    case "GOOGLE_SPEED":
                        Volatile.Write(ref currentStage, Loc.Get("Stage_GoogleMeasuring"));
                        await SpeedTestService.MeasureGoogleSpeedAsync(
                            primaryRow, speedClient, _mihomoService.ApiClient, targetUrl,
                            MeasureIpMode, MeasureTimeoutMs, UiUpdateIntervalMs, NotifyUi, ct);
                        break;

                    case "TWITTER":
                        await SpeedTestService.MeasureTwitterThreeTierAsync(
                            primaryRow, imgRow!, vidRow!, checkClient, speedClient, _mihomoService.ApiClient,
                            targetUrl, MeasureTimeoutMs, UiUpdateIntervalMs,
                            st => Volatile.Write(ref currentStage, st), NotifyUi, ct);
                        break;

                    case "GITHUB":
                    case "CLOUDFLARE":
                    case "CUSTOM_URL":
                        await SpeedTestService.MeasureDirectModeAsync(
                            primaryRow, modeTag, speedClient, _mihomoService.ApiClient, targetUrl,
                            MeasureIpMode, MeasureTimeoutMs, UiUpdateIntervalMs, NotifyUi, ct);
                        break;

                    case "YT_SPEED":
                        await YouTubeSpeedService.MeasureYouTubeNodeAsync(
                            primaryRow, targetUrl, preResolvedYtRequest, speedClient, _mihomoService.ApiClient,
                            MeasureIpMode, MeasureTimeoutMs, UiUpdateIntervalMs,
                            ShowYouTubeCookieRefreshDialogAsync, ytWebViewSession, ytCookieState,
                            st => Volatile.Write(ref currentStage, st),
                            msg => _dispatcher.TryEnqueue(() => AppendLog(msg)),
                            NotifyUi, ct);
                        break;

                    case "TELEGRAM":
                        await TelegramSpeedService.MeasureMediaAsync(
                            primaryRow, tgConfig!, targetUrl, _mihomoService.ApiClient,
                            MeasureIpMode, MeasureTimeoutMs, UiUpdateIntervalMs,
                            st => Volatile.Write(ref currentStage, st),
                            suffix => _dispatcher.TryEnqueue(() => UpdateLogSuffix(logLineIdx, suffix)),
                            NotifyUi, ct);
                        break;
                }
            }
            finally
            {
                Volatile.Write(ref nodeRunActive, 0);
                stageTimerCts.Cancel();
                await stageTimerTask;
            }

            if (primaryRow.Status == "OK" && primaryRow.AvgSpeed.HasValue && primaryRow.TotalMb.HasValue)
            {
                UpdateLogSuffix(logLineIdx, " -> " + Loc.Format("Log_SpeedDoneFmt", primaryRow.AvgSpeed.Value, primaryRow.TotalMb.Value));
            }
            else
            {
                UpdateLogSuffix(logLineIdx, $" -> {primaryRow.Status} ({primaryRow.Detail})");
            }

            UpdateTabSummary(tab);
            if (ActiveLeftTab == tab) RefreshLeftVisibleResults();
            if (ActiveRightTab == tab) RefreshRightVisibleResults();
        }
    }

    private ResultTabItem PrepareTabForNewMeasurement(TestModeOption mode, string targetUrl)
    {
        string title = $"{mode.DisplayName} ({DateTime.Now:HH:mm})";
        var target = LeftTabs.FirstOrDefault(t => t.IsDefaultEmpty && !t.IsRunning);
        if (target is null)
        {
            target = new ResultTabItem { PaneIndex = 0 };
            LeftTabs.Add(target);
        }

        target.Title = title;
        target.TestModeTag = mode.Tag;
        target.TargetUrl = targetUrl;
        target.Summary = "";
        target.CreatedAt = DateTime.Now;
        target.IsDefaultEmpty = false;
        target.IsSaved = false;
        target.IsRunning = true;
        target.Results.Clear();

        ActiveLeftTab = target;
        return target;
    }

    public void UpdateTabSummary(ResultTabItem tab)
    {
        var primary = tab.Results.Where(r => r.IsPrimaryRow).ToList();
        int ok = primary.Count(r => r.Status == "OK");
        int cn = primary.Count(r => r.Status == "CN");
        int ng = primary.Count(r => r.Status == "NG");
        int dead = primary.Count(r => r.Status == "DEAD");

        tab.Summary = tab.TestModeTag switch
        {
            "PING_204" => Loc.Format("Summary_PingFmt", ok, dead),
            "YT_REGION" => Loc.Format("Summary_RegionFmt", ok, cn, dead),
            "GEMINI" or "ANTIGRAVITY" => Loc.Format("Summary_GeminiFmt", ok, ng, dead),
            _ => Loc.Format("Summary_SpeedFmt", ok, cn + ng + dead)
        };

        if (ActiveLeftTab == tab)
            StatusBarSummaryText = tab.Summary;
    }

    private string FormatCompletionLog(string baseMsg, IEnumerable<MeasureResult> rows)
    {
        double totalBilledMb = rows.Where(r => r.BilledTotalMb.HasValue).Sum(r => r.BilledTotalMb!.Value);
        if (totalBilledMb >= 1024.0)
            return Loc.Format("Log_TotalTrafficGbFmt", baseMsg, totalBilledMb, totalBilledMb / 1024.0);
        if (totalBilledMb > 0)
            return Loc.Format("Log_TotalTrafficMbFmt", baseMsg, totalBilledMb);
        return baseMsg;
    }

    private void MarkIncompleteRowsCancelled(IEnumerable<MeasureResult> rows)
    {
        string testingText = Loc.Get("Status_Measuring");
        string waitingText = Loc.Get("Status_Waiting");
        string cancelledText = Loc.Get("Status_RowCancelled");
        foreach (var r in rows)
        {
            if (r.Status == testingText || r.Status == waitingText)
            {
                r.Status = "-";
                r.Detail = cancelledText;
            }
        }
    }

    private void UpdateNodeIpBadges(IEnumerable<MeasureResult> rows)
    {
        var byNode = rows.Where(r => r.IsPrimaryRow).ToDictionary(r => r.Node, r => r, StringComparer.Ordinal);
        foreach (var node in AllNodes)
        {
            if (byNode.TryGetValue(node.Name, out var r))
            {
                if (r.Ipv4.Contains('.')) node.HasIpv4 = true;
                if (r.Ipv6.Contains(':')) node.HasIpv6 = true;
            }
        }
    }

    // §4.6 ソート循環 (降順 -> 昇順 -> 解除)
    public void CycleResultSort(int paneIndex, string colKey)
    {
        if (paneIndex == 0)
        {
            if (LeftSortColumn != colKey)
            {
                LeftSortColumn = colKey;
                LeftSortDirection = SortDirectionState.Descending;
            }
            else
            {
                LeftSortDirection = LeftSortDirection switch
                {
                    SortDirectionState.None => SortDirectionState.Descending,
                    SortDirectionState.Descending => SortDirectionState.Ascending,
                    _ => SortDirectionState.None
                };
                if (LeftSortDirection == SortDirectionState.None) LeftSortColumn = "";
            }
            RefreshLeftVisibleResults();
        }
        else
        {
            if (RightSortColumn != colKey)
            {
                RightSortColumn = colKey;
                RightSortDirection = SortDirectionState.Descending;
            }
            else
            {
                RightSortDirection = RightSortDirection switch
                {
                    SortDirectionState.None => SortDirectionState.Descending,
                    SortDirectionState.Descending => SortDirectionState.Ascending,
                    _ => SortDirectionState.None
                };
                if (RightSortDirection == SortDirectionState.None) RightSortColumn = "";
            }
            RefreshRightVisibleResults();
        }
    }

    public void ScheduleResultFilter(int paneIndex, bool immediate)
    {
        if (paneIndex == 0)
        {
            _leftResultFilterDebounceCts?.Cancel();
            if (immediate)
            {
                RefreshLeftVisibleResults(syncSelectionImmediately: true);
                return;
            }
            var cts = new CancellationTokenSource();
            _leftResultFilterDebounceCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(60, cts.Token);
                    _dispatcher.TryEnqueue(() => RefreshLeftVisibleResults(syncSelectionImmediately: false));
                }
                catch (OperationCanceledException) { }
            });
        }
        else
        {
            _rightResultFilterDebounceCts?.Cancel();
            if (immediate)
            {
                RefreshRightVisibleResults();
                return;
            }
            var cts = new CancellationTokenSource();
            _rightResultFilterDebounceCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(60, cts.Token);
                    _dispatcher.TryEnqueue(RefreshRightVisibleResults);
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    public void RefreshLeftVisibleResults(bool syncSelectionImmediately = false)
    {
        bool hasFilter = ApplyResultFilterAndSort(ActiveLeftTab, LeftVisibleResults, LeftSortColumn, LeftSortDirection, out _);
        UpdateResultFilterCountLabels();

        // §4.6 左ペインのみ: フィルタで非表示になったノードを 400ms デバウンス後に選択解除
        _leftResultSelSyncCts?.Cancel();
        if (hasFilter && ActiveLeftTab is { Results.Count: > 0 })
        {
            if (syncSelectionImmediately)
            {
                SyncFilteredOutNodesFromLeftTab();
            }
            else
            {
                var cts = new CancellationTokenSource();
                _leftResultSelSyncCts = cts;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(400, cts.Token);
                        _dispatcher.TryEnqueue(SyncFilteredOutNodesFromLeftTab);
                    }
                    catch (OperationCanceledException) { }
                });
            }
        }

        ResultsViewRefreshed?.Invoke(this, EventArgs.Empty);
    }

    private void SyncFilteredOutNodesFromLeftTab()
    {
        if (ActiveLeftTab is null || ActiveLeftTab.Results.Count == 0) return;
        var visibleNodeNames = LeftVisibleResults.Select(r => r.Node).ToHashSet(StringComparer.Ordinal);
        bool changed = false;

        foreach (var r in ActiveLeftTab.Results)
        {
            if (!visibleNodeNames.Contains(r.Node) && r.IsSelected)
            {
                r.IsSelected = false;
                var n = AllNodes.FirstOrDefault(x => x.Name == r.Node);
                if (n is not null && n.IsSelected)
                {
                    n.IsSelected = false;
                    changed = true;
                }
            }
        }
        if (changed)
        {
            PersistNodeSelectionsToProfile();
            UpdateSelectedCountLabel();
        }
    }

    public void RefreshRightVisibleResults()
    {
        ApplyResultFilterAndSort(ActiveRightTab, RightVisibleResults, RightSortColumn, RightSortDirection, out _);
        UpdateResultFilterCountLabels();
        ResultsViewRefreshed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateResultFilterCountLabels()
    {
        var leftPrimary = ActiveLeftTab?.Results.Where(r => r.IsPrimaryRow).ToList();
        int leftTotal = leftPrimary?.Count ?? 0;
        int leftSelected = leftPrimary?.Count(r => r.IsSelected) ?? 0;
        LeftFilterCountText = Loc.Format("Label_FilterShowingFmt", leftSelected, leftTotal);

        var rightPrimary = ActiveRightTab?.Results.Where(r => r.IsPrimaryRow).ToList();
        int rightTotal = rightPrimary?.Count ?? 0;
        int rightSelected = rightPrimary?.Count(r => r.IsSelected) ?? 0;
        RightFilterCountText = Loc.Format("Label_FilterShowingFmt", rightSelected, rightTotal);
    }

    private static bool ApplyResultFilterAndSort(
        ResultTabItem? tab,
        ObservableCollection<MeasureResult> target,
        string sortCol,
        SortDirectionState sortDir,
        out int totalRows)
    {
        totalRows = tab?.Results.Count ?? 0;
        if (tab is null || tab.Results.Count == 0)
        {
            if (target.Count > 0) target.Clear();
            return false;
        }

        string[] incTokens = SplitFilterTokens(tab.FilterText);
        string[] excTokens = SplitFilterTokens(tab.ExcludeText);
        bool hasSpeedMin = double.TryParse(tab.SpeedFilterMin, NumberStyles.Float, CultureInfo.InvariantCulture, out double speedMin);
        bool hasLatencyMax = double.TryParse(tab.LatencyFilterMax, NumberStyles.Float, CultureInfo.InvariantCulture, out double latencyMax);
        bool hasAnyFilter = incTokens.Length > 0 || excTokens.Length > 0 || hasSpeedMin || hasLatencyMax;

        var matchedGroups = new List<List<MeasureResult>>();

        foreach (var grp in tab.Results.GroupBy(r => r.Index))
        {
            var rows = grp.OrderBy(r => r.SubOrder).ToList();
            if (hasAnyFilter)
            {
                string combined = string.Join(' ', rows.Select(r =>
                    $"{r.Node} {r.Status} {r.RegionCode} {r.Ipv4} {r.Ipv4Host} {r.Ipv6} {r.Ipv6Host} " +
                    $"{(r.AvgSpeed.HasValue ? r.AvgSpeed.Value.ToString("F2", CultureInfo.InvariantCulture) : "")} " +
                    $"{(r.PeakSpeed.HasValue ? r.PeakSpeed.Value.ToString("F2", CultureInfo.InvariantCulture) : "")} " +
                    $"{(r.TotalMb.HasValue ? r.TotalMb.Value.ToString("F1", CultureInfo.InvariantCulture) : "")} " +
                    $"{(r.Ipv4LatencyMs.HasValue ? r.Ipv4LatencyMs.Value.ToString("F0", CultureInfo.InvariantCulture) : "")} " +
                    $"{(r.Ipv6LatencyMs.HasValue ? r.Ipv6LatencyMs.Value.ToString("F0", CultureInfo.InvariantCulture) : "")}"));

                if (excTokens.Length > 0 && excTokens.Any(t => combined.Contains(t, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (incTokens.Length > 0 && !incTokens.All(t => combined.Contains(t, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (hasSpeedMin)
                {
                    double? maxSpd = rows
                        .Select(r => tab.SpeedFilterKey == "PEAK_SPEED" ? r.PeakSpeed : r.AvgSpeed)
                        .Where(v => v.HasValue)
                        .Select(v => v!.Value)
                        .DefaultIfEmpty(double.NaN)
                        .Max();
                    if (!double.IsFinite(maxSpd.Value) || maxSpd.Value < speedMin) continue;
                }

                if (hasLatencyMax)
                {
                    double? minLat = rows
                        .Select(r => tab.LatencyFilterKey == "IPV6_LATENCY" ? r.Ipv6LatencyMs : r.Ipv4LatencyMs)
                        .Where(v => v.HasValue)
                        .Select(v => v!.Value)
                        .DefaultIfEmpty(double.NaN)
                        .Min();
                    if (!double.IsFinite(minLat.Value) || minLat.Value > latencyMax) continue;
                }
            }

            matchedGroups.Add(rows);
        }

        // §4.6 グループ単位ソート
        if (sortDir != SortDirectionState.None && !string.IsNullOrEmpty(sortCol))
        {
            bool asc = sortDir == SortDirectionState.Ascending;
            matchedGroups.Sort((gx, gy) => CompareResultGroups(gx, gy, sortCol, asc));
        }
        else
        {
            matchedGroups.Sort((gx, gy) => gx[0].Index.CompareTo(gy[0].Index));
        }

        var desired = new List<MeasureResult>();
        foreach (var rows in matchedGroups)
        {
            foreach (var r in rows)
                desired.Add(r);
        }

        // スクロール位置・選択状態を保持するため Clear() せず差分のみ反映する
        if (target.Count == desired.Count)
        {
            bool identical = true;
            for (int i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(target[i], desired[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return hasAnyFilter;
        }

        var desiredSet = new HashSet<MeasureResult>(desired);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i]))
                target.RemoveAt(i);
        }

        for (int i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < target.Count && ReferenceEquals(target[i], item))
                continue;

            int existingIdx = -1;
            for (int j = i + 1; j < target.Count; j++)
            {
                if (ReferenceEquals(target[j], item))
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx >= 0)
                target.Move(existingIdx, i);
            else
                target.Insert(i, item);
        }

        return hasAnyFilter;
    }

    private static int CompareResultGroups(List<MeasureResult> gx, List<MeasureResult> gy, string col, bool asc)
    {
        var px = gx[0];
        var py = gy[0];

        bool isNumeric = col is "AvgSpeed" or "PeakSpeed" or "TotalMb" or "Ipv4LatencyMs" or "Ipv6LatencyMs" or "StartupSec";
        if (isNumeric)
        {
            double? GetGroupNum(List<MeasureResult> g)
            {
                var vals = g.Select(r => col switch
                {
                    "AvgSpeed" => r.AvgSpeed,
                    "PeakSpeed" => r.PeakSpeed,
                    "TotalMb" => r.TotalMb,
                    "Ipv4LatencyMs" => r.Ipv4LatencyMs,
                    "Ipv6LatencyMs" => r.Ipv6LatencyMs,
                    "StartupSec" => r.StartupSec,
                    _ => null
                }).Where(v => v.HasValue).Select(v => v!.Value).ToList();

                if (vals.Count == 0) return null;
                return asc ? vals.Min() : vals.Max();
            }

            double? nx = GetGroupNum(gx);
            double? ny = GetGroupNum(gy);
            if (!nx.HasValue && !ny.HasValue) return px.Index.CompareTo(py.Index);
            if (!nx.HasValue) return 1;
            if (!ny.HasValue) return -1;

            int cmp = nx.Value.CompareTo(ny.Value);
            return cmp == 0 ? px.Index.CompareTo(py.Index) : (asc ? cmp : -cmp);
        }

        if (col == "Node")
        {
            int cmp = NaturalSortComparer.Compare(px.Node, py.Node);
            return cmp == 0 ? px.Index.CompareTo(py.Index) : (asc ? cmp : -cmp);
        }

        if (col == "Index")
        {
            int cmp = px.Index.CompareTo(py.Index);
            return asc ? cmp : -cmp;
        }

        if (col == "Status")
        {
            static int Rank(string s) => s switch { "OK" => 1, "CN" => 2, "NG" => 3, _ => 4 };
            string bx = gx.OrderBy(r => Rank(r.Status)).First().Status;
            string by = gy.OrderBy(r => Rank(r.Status)).First().Status;
            int cmp = string.Compare(bx, by, StringComparison.OrdinalIgnoreCase);
            return cmp == 0 ? px.Index.CompareTo(py.Index) : (asc ? cmp : -cmp);
        }

        string sx = col switch
        {
            "RegionCode" => px.RegionCode,
            "Ipv4" => px.Ipv4,
            "Ipv6" => px.Ipv6,
            "Detail" => px.Detail,
            _ => ""
        };
        string sy = col switch
        {
            "RegionCode" => py.RegionCode,
            "Ipv4" => py.Ipv4,
            "Ipv6" => py.Ipv6,
            "Detail" => py.Detail,
            _ => ""
        };

        bool ex = string.IsNullOrEmpty(sx) || sx == "-";
        bool ey = string.IsNullOrEmpty(sy) || sy == "-";
        if (ex && ey) return px.Index.CompareTo(py.Index);
        if (ex) return 1;
        if (ey) return -1;

        int sCmp = string.Compare(sx, sy, StringComparison.OrdinalIgnoreCase);
        return sCmp == 0 ? px.Index.CompareTo(py.Index) : (asc ? sCmp : -sCmp);
    }

    // §4.5 タブ閉じる / 他を閉じる / 右側を閉じる / ペイン移動
    public async Task<bool> CloseResultTabAsync(ResultTabItem tab, bool skipSavePrompt = false, bool allowNoToAll = false, Action? onNoToAll = null)
    {
        if (tab.IsRunning)
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_TabMeasuringCannotClose"));
            return false;
        }

        if (!skipSavePrompt && tab.Results.Count > 0 && !tab.IsSaved && ShowSaveTabPromptAsync is not null)
        {
            var choice = await ShowSaveTabPromptAsync(tab.Title, allowNoToAll);
            if (choice == TabCloseSaveChoice.Cancel) return false;
            if (choice == TabCloseSaveChoice.NoToAll) onNoToAll?.Invoke();
            else if (choice == TabCloseSaveChoice.Yes && SaveTabToFileWithDialog is not null && !SaveTabToFileWithDialog(tab))
                return false;
        }

        var list = tab.PaneIndex == 1 ? RightTabs : LeftTabs;
        int oldIdx = list.IndexOf(tab);
        if (oldIdx < 0) return true;

        bool wasActive = tab.PaneIndex == 1 ? ReferenceEquals(ActiveRightTab, tab) : ReferenceEquals(ActiveLeftTab, tab);
        list.RemoveAt(oldIdx);

        if (tab.PaneIndex == 0)
        {
            if (LeftTabs.Count == 0)
            {
                var fresh = CreateDefaultEmptyTab(0);
                LeftTabs.Add(fresh);
                ActiveLeftTab = fresh;
            }
            else if (wasActive)
            {
                ActiveLeftTab = LeftTabs[Math.Min(oldIdx, LeftTabs.Count - 1)];
            }
        }
        else
        {
            if (RightTabs.Count == 0)
                IsSplitView = false;
            else if (wasActive)
                ActiveRightTab = RightTabs[Math.Min(oldIdx, RightTabs.Count - 1)];
        }

        SaveTabsSession();
        return true;
    }

    public async Task CloseMultipleResultTabsAsync(List<ResultTabItem> targets, ResultTabItem keepTab)
    {
        int unsavedCount = targets.Count(t => !t.IsRunning && t.Results.Count > 0 && !t.IsSaved);
        bool skipPrompts = false;

        foreach (var target in targets)
        {
            bool allowNoToAll = !skipPrompts && unsavedCount > 1;
            bool ok = await CloseResultTabAsync(target, skipPrompts, allowNoToAll, () => skipPrompts = true);
            if (!ok) break;
            if (target.Results.Count > 0 && !target.IsSaved) unsavedCount--;
        }

        if (keepTab.PaneIndex == 1 && RightTabs.Contains(keepTab))
            ActiveRightTab = keepTab;
        else if (LeftTabs.Contains(keepTab))
            ActiveLeftTab = keepTab;

        SaveTabsSession();
    }

    public void MoveTabToOtherPane(ResultTabItem tab)
    {
        if (tab.PaneIndex == 0)
        {
            if (!LeftTabs.Remove(tab)) return;
            if (LeftTabs.Count == 0)
            {
                var empty = CreateDefaultEmptyTab(0);
                LeftTabs.Add(empty);
                ActiveLeftTab = empty;
            }
            else if (ActiveLeftTab == tab)
            {
                ActiveLeftTab = LeftTabs[^1];
            }

            if (RightTabs.Count == 1 && RightTabs[0].IsDefaultEmpty && RightTabs[0].Results.Count == 0)
                RightTabs.Clear();

            tab.PaneIndex = 1;
            RightTabs.Add(tab);
            if (!IsSplitView) IsSplitView = true;
            ActiveRightTab = tab;
        }
        else
        {
            if (!RightTabs.Remove(tab)) return;
            if (LeftTabs.Count == 1 && LeftTabs[0].IsDefaultEmpty && LeftTabs[0].Results.Count == 0)
                LeftTabs.Clear();

            tab.PaneIndex = 0;
            LeftTabs.Add(tab);
            ActiveLeftTab = tab;

            if (RightTabs.Count == 0)
                IsSplitView = false;
            else if (ActiveRightTab == tab)
                ActiveRightTab = RightTabs[^1];
        }
        SaveTabsSession();
    }

    [RelayCommand]
    public async Task RefreshRouterGroupsAsync()
    {
        if (string.IsNullOrWhiteSpace(RouterApiUrl))
        {
            RouterStatusText = Loc.Get("Status_RouterNoUrl");
            return;
        }

        RouterStatusText = Loc.Get("Status_RouterFetching");
        try
        {
            var all = await _routerService.FetchAllSelectableGroupsAsync(RouterApiUrl, RouterSecret);
            var display = RouterApiService.FilterDisplayGroups(all, Settings.RouterGroupNames);
            IsLoadingRouterGroups = true;
            try
            {
                RouterGroups.Clear();
                foreach (var g in display) RouterGroups.Add(g);
            }
            finally
            {
                IsLoadingRouterGroups = false;
            }
            RouterStatusText = Loc.Format("Status_RouterFetched", display.Count);
            SaveCurrentSettings();
        }
        catch (Exception ex)
        {
            RouterStatusText = Loc.Format("Status_RouterFetchFailFmt", ex.Message);
        }
    }

    [RelayCommand]
    public async Task AddRouterGroupAsync()
    {
        if (string.IsNullOrWhiteSpace(RouterApiUrl))
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Info"), Loc.Get("Dlg_MissingRouterUrl"));
            return;
        }

        try
        {
            var allGroups = await _routerService.FetchAllSelectableGroupsAsync(RouterApiUrl, RouterSecret);
            var existing = RouterGroups.Select(g => g.GroupName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = allGroups
                .Where(g => !existing.Contains(g.GroupName))
                .OrderBy(g => g.GroupName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidates.Count == 0)
            {
                if (ShowInfoDialogAsync is not null)
                    await ShowInfoDialogAsync(Loc.Get("Title_Info"), Loc.Get("Dlg_NoMoreRouterGroups"));
                return;
            }

            if (ShowRouterGroupPickerAsync is null) return;
            var picked = await ShowRouterGroupPickerAsync(candidates);
            if (picked is null || picked.Count == 0) return;

            foreach (var g in picked)
                RouterGroups.Add(g);

            RouterStatusText = Loc.Format("Status_RouterFetched", RouterGroups.Count);
            SaveCurrentSettings();
        }
        catch (Exception ex)
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Error"), Loc.Format("Dlg_RouterConnErrFmt", ex.Message));
        }
    }

    public void SyncRouterGroupCurrentNode(string groupName, string newNode)
    {
        var item = RouterGroups.FirstOrDefault(g => string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;
        IsLoadingRouterGroups = true;
        try
        {
            item.CurrentNode = newNode;
        }
        finally
        {
            IsLoadingRouterGroups = false;
        }
    }

    private static bool IsProtectedTestGroup(string groupName)
        => RouterApiService.ProtectedTestGroups.Any(t => RouterApiService.IsGroupMatch(groupName, t));

    public async Task SwitchRouterGroupNodeAsync(RouterProxyGroupItem group, string newNode)
    {
        if (string.IsNullOrWhiteSpace(RouterApiUrl) || string.IsNullOrWhiteSpace(newNode)) return;
        if (IsRunning && _deferredTestGroupRestoreNodes is not null && IsProtectedTestGroup(group.GroupName))
        {
            _deferredTestGroupRestoreNodes[group.GroupName] = newNode;
            _deferredTestGroupReassigned.Add(group.GroupName);
            RouterStatusText = Loc.Format("Status_RouterSwitchedFmt", group.GroupName, newNode);
            return;
        }
        try
        {
            bool ok = await _routerService.SwitchGroupNodeAsync(RouterApiUrl, RouterSecret, group.GroupName, newNode);
            if (ok)
            {
                group.CurrentNode = newNode;
                int closed = await _routerService.CloseGroupConnectionsAsync(RouterApiUrl, RouterSecret, group.GroupName);
                string status = Loc.Format("Status_RouterSwitchedFmt", group.GroupName, newNode);
                if (closed > 0) status += Loc.Format("Status_ClosedConnSuffixFmt", closed);
                RouterStatusText = status;
                AppendLog(Loc.Format("Log_RouterGroupSwitchFmt", group.GroupName, newNode));
            }
            else
            {
                RouterStatusText = Loc.Format("Status_RouterSwitchFailFmt", group.GroupName);
            }
        }
        catch (Exception ex)
        {
            RouterStatusText = Loc.Format("Status_RouterSwitchFailFmt", ex.Message);
        }
    }

    public async Task AssignNodeToRouterGroupAsync(string groupTarget, string nodeName)
    {
        if (string.IsNullOrWhiteSpace(RouterApiUrl))
        {
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Warning"), Loc.Get("Dlg_MissingRouterUrl"));
            return;
        }

        if (IsRunning && _deferredTestGroupRestoreNodes is not null && IsProtectedTestGroup(groupTarget))
        {
            var matched = RouterGroups.FirstOrDefault(g => RouterApiService.IsGroupMatch(g.GroupName, groupTarget));
            string resolvedGroup = matched?.GroupName ?? groupTarget;
            _deferredTestGroupRestoreNodes[resolvedGroup] = nodeName;
            _deferredTestGroupReassigned.Add(resolvedGroup);
            StatusBarText = Loc.Format("Status_RouterAssignDoneFmt", resolvedGroup, nodeName, nodeName);
            return;
        }

        try
        {
            var res = await _routerService.AssignNodeAsync(RouterApiUrl, RouterSecret, groupTarget, nodeName);
            if (res.Success)
            {
                int closed = await _routerService.CloseGroupConnectionsAsync(RouterApiUrl, RouterSecret, res.ResolvedGroup);
                string status = Loc.Format("Status_RouterAssignDoneFmt", res.ResolvedGroup, nodeName, res.ResolvedNode);
                if (closed > 0) status += Loc.Format("Status_ClosedConnSuffixFmt", closed);
                StatusBarText = status;
                AppendLog(Loc.Format("Log_RouterAssignFmt", res.ResolvedGroup, nodeName, res.ResolvedNode));
                await RefreshRouterGroupsAsync();
            }
            else if (res.StatusCode == 401 && ShowInfoDialogAsync is not null)
            {
                await ShowInfoDialogAsync(Loc.Get("Title_Error"), Loc.Get("Dlg_RouterAuth401"));
            }
            else if (res.StatusCode == 404 && ShowInfoDialogAsync is not null)
            {
                await ShowInfoDialogAsync(Loc.Get("Title_Error"), Loc.Format("Dlg_RouterGroupNotFoundFmt", groupTarget));
            }
            else if (ShowInfoDialogAsync is not null)
            {
                string sample = res.SampleNodes.Count > 0
                    ? Loc.Format("Dlg_RouterNodeSampleHeaderFmt", groupTarget, res.TotalNodesInGroup) + string.Join("\n• ", res.SampleNodes)
                    : "";
                await ShowInfoDialogAsync(Loc.Get("Title_Error"),
                    Loc.Format("Dlg_RouterNodeNotFoundFmt", groupTarget, nodeName, res.ErrorMessage ?? $"HTTP {res.StatusCode}", sample));
            }
        }
        catch (Exception ex)
        {
            AppendLog(Loc.Format("Log_RouterAssignErrFmt", groupTarget, ex.Message));
            if (ShowInfoDialogAsync is not null)
                await ShowInfoDialogAsync(Loc.Get("Title_Error"), Loc.Format("Dlg_RouterConnErrFmt", ex.Message));
        }
    }

    public void AppendLog(string message) => _ = AppendLogWithIndex(message);

    public int AppendLogWithIndex(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogLines.Add(new LogLineItem(line));
        _logFileService.EnqueueAppend(line);

        if (LogLines.Count > 3300)
        {
            while (LogLines.Count > 3000)
                LogLines.RemoveAt(0);
        }
        return LogLines.Count - 1;
    }

    public void UpdateLogSuffix(int index, string suffix)
    {
        if (index < 0 || index >= LogLines.Count) return;
        var item = LogLines[index];
        item.Text = item.BaseText + suffix;
        if (index == LogLines.Count - 1)
            _logFileService.EnqueueReplaceLastLine(item.Text);
    }

    public async Task ClearLogsWithConfirmAsync()
    {
        if (ShowConfirmDialogAsync is not null)
        {
            bool ok = await ShowConfirmDialogAsync(Loc.Get("Dlg_ClearLogTitle"), Loc.Get("Dlg_ClearLogConfirm"));
            if (!ok) return;
        }
        LogLines.Clear();
        _logFileService.ClearAllLogs();
    }

    private void RestoreStartupLogs()
    {
        foreach (var line in _logFileService.LoadRecentLines(3000))
            LogLines.Add(new LogLineItem(line));
    }

    private ResultTabItem CreateDefaultEmptyTab(int paneIndex) => new()
    {
        Title = Loc.Get("Tab_DefaultTitle"),
        PaneIndex = paneIndex,
        IsDefaultEmpty = true,
        IsSaved = true
    };

    private void RestoreTabsSession()
    {
        var session = StorageService.LoadTabsSession();
        if (session is { Tabs.Count: > 0 })
        {
            foreach (var st in session.Tabs)
            {
                var tab = new ResultTabItem
                {
                    Id = st.Id,
                    Title = st.Title,
                    TestModeTag = st.TestModeTag,
                    TargetUrl = st.TargetUrl,
                    Summary = st.Summary,
                    FilterText = st.FilterText,
                    ExcludeText = st.ExcludeText,
                    SpeedFilterKey = st.SpeedFilterKey,
                    SpeedFilterMin = st.SpeedFilterMin,
                    LatencyFilterKey = st.LatencyFilterKey,
                    LatencyFilterMax = st.LatencyFilterMax,
                    PaneIndex = st.PaneIndex,
                    CreatedAt = st.CreatedAt,
                    IsDefaultEmpty = st.IsDefaultEmpty,
                    IsSaved = st.IsSaved
                };
                foreach (var r in st.Results) tab.Results.Add(r);

                if (tab.PaneIndex == 1) RightTabs.Add(tab);
                else LeftTabs.Add(tab);
            }

            if (LeftTabs.Count == 0)
                LeftTabs.Add(CreateDefaultEmptyTab(0));

            ActiveLeftTab = LeftTabs.FirstOrDefault(t => t.Id == session.ActiveTabId) ?? LeftTabs[0];
            if (session.IsSplitView || RightTabs.Count > 0)
            {
                IsSplitView = true;
                if (RightTabs.Count == 0) RightTabs.Add(CreateDefaultEmptyTab(1));
                ActiveRightTab = RightTabs.FirstOrDefault(t => t.Id == session.RightActiveTabId) ?? RightTabs[0];
            }
        }
        else
        {
            var def = CreateDefaultEmptyTab(0);
            LeftTabs.Add(def);
            ActiveLeftTab = def;
        }
    }

    public void SaveTabsSession()
    {
        var data = new TabsSessionData
        {
            ActiveTabId = ActiveLeftTab?.Id,
            RightActiveTabId = ActiveRightTab?.Id,
            IsSplitView = IsSplitView,
            Tabs = [.. LeftTabs.Concat(RightTabs).Select(t => new SavedTabState
            {
                Id = t.Id,
                Title = t.Title,
                TestModeTag = t.TestModeTag,
                TargetUrl = t.TargetUrl,
                Summary = t.Summary,
                FilterText = t.FilterText,
                ExcludeText = t.ExcludeText,
                SpeedFilterKey = t.SpeedFilterKey,
                SpeedFilterMin = t.SpeedFilterMin,
                LatencyFilterKey = t.LatencyFilterKey,
                LatencyFilterMax = t.LatencyFilterMax,
                PaneIndex = t.PaneIndex,
                CreatedAt = t.CreatedAt,
                IsDefaultEmpty = t.IsDefaultEmpty,
                IsSaved = t.IsSaved,
                Results = [.. t.Results]
            })]
        };
        StorageService.SaveTabsSession(data);
    }

    public void SaveCurrentSettings()
    {
        Settings.Profiles = [.. Profiles];
        Settings.ActiveProfileId = ActiveProfile?.Id;
        Settings.RouterApiUrl = RouterApiUrl;
        Settings.RouterSecret = RouterSecret;
        Settings.RouterGroupNames = [.. RouterGroups.Select(g => g.GroupName)];
        Settings.SelectedTestModeTag = SelectedTestMode.Tag;
        Settings.CustomTargetUrl = TargetUrlInput;
        Settings.NodeFilterText = NodeFilterText;
        Settings.NodeExcludeText = NodeExcludeText;
        Settings.UiUpdateIntervalMs = UiUpdateIntervalMs;
        Settings.MeasureTimeoutMs = MeasureTimeoutMs;
        Settings.YellowThresholdMs = YellowThresholdMs;
        Settings.RedThresholdMs = RedThresholdMs;
        Settings.ParallelConcurrency = ParallelConcurrency;
        Settings.MeasureIpMode = MeasureIpMode;
        Settings.ShowSelectedNodesOnly = ShowSelectedNodesOnly;
        Settings.ShowIpv4BadgeOnly = ShowIpv4BadgeOnly;
        Settings.ShowIpv6BadgeOnly = ShowIpv6BadgeOnly;
        StorageService.SaveSettings(Settings);
    }

    public void WriteFatalLogSync(Exception ex)
    {
        _logFileService.WriteFatalSync($"[{DateTime.Now:HH:mm:ss}] [FATAL] {ex}");
    }

    public async ValueTask DisposeAsync()
    {
        _runCts?.Cancel();
        SaveTabsSession();
        SaveCurrentSettings();
        _mihomoService.Dispose();
        _routerService.Dispose();
        await _logFileService.DisposeAsync();
    }
}