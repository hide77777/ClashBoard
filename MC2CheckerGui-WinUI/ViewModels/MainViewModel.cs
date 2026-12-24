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
    private CancellationTokenSource? _regionSaveDebounceCts;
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
    public BulkObservableCollection<NodeItem> FilteredNodes { get; } = [];
    public ObservableCollection<RouterProxyGroupItem> RouterGroups { get; } = [];
    public ObservableCollection<ResultTabItem> LeftTabs { get; } = [];
    public ObservableCollection<ResultTabItem> RightTabs { get; } = [];
    public BulkObservableCollection<MeasureResult> LeftVisibleResults { get; } = [];
    public BulkObservableCollection<MeasureResult> RightVisibleResults { get; } = [];
    public BulkObservableCollection<LogLineItem> LogLines { get; } = [];

    public IReadOnlyList<TestModeOption> TestModes => TestModeOption.All;
    public int[] UpdateIntervalOptions { get; } = [100, 200, 500, 1000];
    public int[] ConcurrencyOptions { get; } = [5, 10, 20, 30, 50, 100];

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
    [ObservableProperty] public partial int ParallelConcurrency { get; set; } = 10;
    [ObservableProperty] public partial string MeasureIpMode { get; set; } = "IPV4";
    [ObservableProperty] public partial bool UseRouterTestEngine { get; set; } = false;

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
    public event EventHandler? RouterTestEngineModeChanged;

    public bool CanStartTest => !IsBusy && !IsRunning && IsMihomoReady && GetFilteredSelectedCount() > 0;
    public bool CanStopTest => IsRunning;
    public bool CanToggleRouterEngine => !IsBusy && !IsRunning;
    public bool IsUsingRouterEngine => _mihomoService.IsRemoteRouterMode;

    private bool _isInitializing = true;

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _logFileService = new LogFileService();
        Settings = StorageService.LoadSettings();
        NodeRegionStore.Initialize(Settings.NodeRegions);
        NodeRegionStore.RegionChanged += OnNodeRegionChanged;

        try
        {
            Loc.SetLanguage(Settings.Language);
            SelectedLanguage = Loc.CurrentLanguage;

            LoadFromSettings();
            RestoreTabsSession();
            UpdateMihomoVersionLabel();
        }
        finally
        {
            _isInitializing = false;
        }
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

            ParallelConcurrency = ConcurrencyOptions.Contains(Settings.ParallelConcurrency)
                ? Settings.ParallelConcurrency
                : ConcurrencyOptions.MinBy(opt => Math.Abs(opt - Settings.ParallelConcurrency));
            MeasureIpMode = Settings.MeasureIpMode;
            UseRouterTestEngine = Settings.UseRouterTestEngine;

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
        // 起動時ログ読込・GitHub 更新確認はウィンドウ表示やプロファイル読込をブロックしないよう完全非同期で並列実行する
        _ = RestoreStartupLogsAsync();
        _ = CheckMihomoUpdateSilentAsync();

        var routerTask = RefreshRouterGroupsAsync();

        // 起動時に SSH 接続を確認し、成功時は「ルーター実行」ON、失敗時は OFF に自動切替
        if (!string.IsNullOrWhiteSpace(RouterApiUrl) && RouterSshService.HasSavedConfig())
        {
            bool sshOk = await RouterSshService.CheckConnectionAsync(RouterApiUrl, connectTimeoutSeconds: 3);
            SetUseRouterTestEngineSilently(sshOk);
        }
        else if (UseRouterTestEngine)
        {
            SetUseRouterTestEngineSilently(false);
        }

        if (ActiveProfile is not null)
        {
            await ActivateProfileAsync(ActiveProfile, forceDownload: false);
        }
        else if (!UseRouterTestEngine && ToolDownloadService.ResolveMihomoPath(Settings) is null)
        {
            await EnsureMihomoInstalledAsync();
        }

        await routerTask;
    }

    private void SetUseRouterTestEngineSilently(bool value)
    {
        if (UseRouterTestEngine == value && Settings.UseRouterTestEngine == value)
            return;

        bool prev = _suppressIpModeReload;
        _suppressIpModeReload = true;
        try
        {
            UseRouterTestEngine = value;
            Settings.UseRouterTestEngine = value;
        }
        finally
        {
            _suppressIpModeReload = prev;
        }
        SaveCurrentSettings();
        RouterTestEngineModeChanged?.Invoke(this, EventArgs.Empty);
    }

    public (string RouterApiUrl, string WorkDir)? DetachRemoteStopTarget()
        => _mihomoService.DetachRemoteStopTarget();

    partial void OnSelectedLanguageChanged(string value)
    {
        Loc.SetLanguage(value);
        Settings.Language = Loc.CurrentLanguage;
        SaveCurrentSettings();
        OnPropertyChanged(nameof(Loc));
        foreach (var p in Profiles) p.RefreshRelativeTime();
        foreach (var log in LogLines) log.RefreshLocalization();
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

    partial void OnUseRouterTestEngineChanged(bool value)
    {
        if (_suppressIpModeReload) return;
        Settings.UseRouterTestEngine = value;
        SaveCurrentSettings();
        RouterTestEngineModeChanged?.Invoke(this, EventArgs.Empty);
        if (IsBusy || IsRunning || ActiveProfile is null) return;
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
        OnPropertyChanged(nameof(CanToggleRouterEngine));
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStartTest));
        OnPropertyChanged(nameof(CanStopTest));
        OnPropertyChanged(nameof(CanToggleRouterEngine));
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

    private bool MatchesNodeTextAndBadgeFilter(NodeItem node, bool anyHasIpv4, string[] includeTokens, string[] excludeTokens)
    {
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
        string[] incTokens = SplitFilterTokens(NodeFilterText);
        string[] excTokens = SplitFilterTokens(NodeExcludeText);

        var next = new List<NodeItem>(AllNodes.Count);
        foreach (var node in AllNodes)
        {
            if (ShowSelectedNodesOnly && !node.IsSelected) continue;
            if (!MatchesNodeTextAndBadgeFilter(node, anyHasIpv4, incTokens, excTokens)) continue;
            next.Add(node);
        }
        FilteredNodes.ReplaceAll(next);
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
        string[] incTokens = SplitFilterTokens(NodeFilterText);
        string[] excTokens = SplitFilterTokens(NodeExcludeText);
        int selected = 0;
        foreach (var n in AllNodes)
        {
            if (!MatchesNodeTextAndBadgeFilter(n, anyHasIpv4, incTokens, excTokens)) continue;
            if (n.IsSelected) selected++;
        }
        return selected;
    }

    public void UpdateSelectedCountLabel()
    {
        // §4.3(c) 厳密仕様: 分母 m = フィルタ合致総数、分子 n = そのうち IsSelected == true
        bool anyHasIpv4 = AllNodes.Any(n => n.HasIpv4);
        string[] incTokens = SplitFilterTokens(NodeFilterText);
        string[] excTokens = SplitFilterTokens(NodeExcludeText);
        int visibleTotal = 0;
        int selectedInVisible = 0;
        foreach (var n in AllNodes)
        {
            if (!MatchesNodeTextAndBadgeFilter(n, anyHasIpv4, incTokens, excTokens)) continue;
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

        bool preferRouter = UseRouterTestEngine
            && !string.IsNullOrWhiteSpace(RouterApiUrl)
            && RouterSshService.HasSavedConfig();

        string? mihomoExe = preferRouter
            ? ToolDownloadService.ResolveMihomoPath(Settings)
            : await EnsureMihomoInstalledAsync();

        if (!preferRouter && string.IsNullOrEmpty(mihomoExe))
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
            List<string> rawNodes;
            try
            {
                rawNodes = await _mihomoService.StartAndFetchNodesAsync(
                    mihomoExe,
                    yamlBytes,
                    MeasureIpMode,
                    preferRouterMode: preferRouter,
                    routerApiUrl: RouterApiUrl,
                    onInfoLog: msg => _dispatcher.TryEnqueue(() => AppendLog(msg)));
            }
            catch when (preferRouter && string.IsNullOrEmpty(mihomoExe))
            {
                // ルーター起動に失敗し、かつローカル mihomo.exe が未取得だった場合は取得してフォールバック起動する
                SetUseRouterTestEngineSilently(false);
                mihomoExe = await EnsureMihomoInstalledAsync();
                if (string.IsNullOrEmpty(mihomoExe))
                {
                    StatusBarText = Loc.Get("Status_ToolError");
                    return;
                }
                rawNodes = await _mihomoService.StartAndFetchNodesAsync(
                    mihomoExe,
                    yamlBytes,
                    MeasureIpMode,
                    preferRouterMode: false);
            }

            if (preferRouter && !_mihomoService.IsRemoteRouterMode)
            {
                // SSH 接続・リモート起動失敗によりローカルへフォールバックしたためチェックを外す
                SetUseRouterTestEngineSilently(false);
            }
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
            OnPropertyChanged(nameof(IsUsingRouterEngine));
            UpdateMihomoVersionLabel();
            ApplyNodeFilterImmediate();
            SaveCurrentSettings();

            AppendLog(Loc.Format("Log_NodesLoaded", profile.Name, validNodes.Count, excludedCount));
            StatusBarText = Loc.Format("Status_LoadedFmt", profile.Name, validNodes.Count);
        }
        catch (Exception ex)
        {
            IsMihomoReady = false;
            _mihomoService.Stop();
            OnPropertyChanged(nameof(IsUsingRouterEngine));
            UpdateMihomoVersionLabel();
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
        if (_mihomoService.IsRemoteRouterMode)
        {
            string ver = !string.IsNullOrWhiteSpace(_mihomoService.RemoteVersionText)
                ? _mihomoService.RemoteVersionText
                : "ready";
            MihomoStatusText = $"mihomo (Router {_mihomoService.ProxyHost}): {ver}";
            return;
        }

        string? exe = ToolDownloadService.ResolveMihomoPath(Settings);
        if (string.IsNullOrEmpty(exe))
        {
            MihomoStatusText = $"mihomo: {Loc.Get("Tool_NotFetched")}";
            return;
        }
        var meta = ToolDownloadService.LoadToolMetadata();
        MihomoStatusText = !string.IsNullOrWhiteSpace(meta?.Mihomo?.Version)
            ? $"mihomo (Local): {meta.Mihomo.Version}"
            : $"mihomo (Local): {File.GetLastWriteTime(exe):yyyy-MM-dd}";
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
        string[] incTokens = SplitFilterTokens(NodeFilterText);
        string[] excTokens = SplitFilterTokens(NodeExcludeText);
        var selectedNodes = AllNodes
            .Where(n => MatchesNodeTextAndBadgeFilter(n, anyHasIpv4, incTokens, excTokens) && n.IsSelected)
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

            if (_mihomoService.IsRemoteRouterMode)
            {
                AppendLog(Loc.Get("Log_RouterDirectSwitchSkipped"));
            }
            else if (!string.IsNullOrWhiteSpace(RouterApiUrl))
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

                // 測定中の再割当があった場合は、🎯 Proxy の連動切替も含めて最新表示に同期する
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

    private sealed record CalibrationPlan(
        MeasureResult Row,
        string NodeName,
        bool RecalibrateV4,
        bool RecalibrateV6,
        bool IsDeadRetry = false);

    /// <summary>
    /// フェーズ 1 の結果から、高並列輻輳・初動オーバーヘッド・一時スパイク・タイムアウトで上振れ/欠損した項目だけを抽出する。
    /// 1) 同一ノード内の v4 / v6 乖離、2) 同一国・地域グループの基準値比較、3) 類似路線グループの基準値比較、
    /// 4) 絶対値スパイク安全網、5) DUAL 片側タイムアウト(v4/v6不可)、6) 並列チェック系の DEAD タイムアウト救済
    /// </summary>
    private List<CalibrationPlan> SelectLatencyCalibrationTargets(
        IEnumerable<MeasureResult> completedRows,
        string modeTag,
        string ipMode,
        bool isSpeedMode = false)
    {
        var allRows = completedRows as IList<MeasureResult> ?? completedRows.ToList();

        // TWITTER 等の子行（SubOrder > 0）から親ノード名を逆引きできるようにする
        var primaryNodeByIndex = new Dictionary<int, string>();
        foreach (var r in allRows)
        {
            if (r.SubOrder == 0 && !string.IsNullOrWhiteSpace(r.Node))
                primaryNodeByIndex[r.Index] = r.Node;
        }

        var alive = allRows
            .Where(r => r.Status != "DEAD" && (r.Ipv4LatencyMs.HasValue || r.Ipv6LatencyMs.HasValue))
            .OrderBy(r => r.Index)
            .ThenBy(r => r.SubOrder)
            .ToList();

        // 並列チェック系でフェーズ 1 が DEAD（タイムアウト）になったノードも 1 回だけ静穏再計測対象に含める
        var deadRows = !isSpeedMode
            ? allRows.Where(r => r.Status == "DEAD" && r.SubOrder == 0).OrderBy(r => r.Index).ToList()
            : [];

        if (alive.Count == 0 && deadRows.Count == 0) return [];

        static string ResolveRegionKey(MeasureResult r, string actualNodeName)
        {
            if (NodeRegionStore.TryExtractValidCountryCode(r.RegionCode, out string? code) && code is not null)
                return code;
            if (NodeRegionStore.TryGetRegionCode(actualNodeName, out string? stored) && stored is not null)
                return stored;
            foreach (string rk in (string[])["HK", "JP", "TW", "SG", "KR", "US", "SEA"])
            {
                if (RegionMatcher.IsMatch(actualNodeName, rk))
                    return rk;
            }
            return "";
        }

        // ノード名から連番・数字・倍率タグ等を除いた「路線グループキー」を生成（例: "香港 A11 IPLC" と "香港 A15 IPLC" を同一群へ）
        static string BuildRouteGroupKey(string nodeName)
        {
            string s = NodeRegionStore.NormalizeNodeKey(nodeName);
            var sb = new System.Text.StringBuilder(s.Length);
            bool prevSpace = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsDigit(c) || c is '×' or '*' or '-' or '_' or '[' or ']' or '(' or ')')
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
            string key = sb.ToString().Trim();
            return key.Length >= 2 ? key : "";
        }

        // 極端なスパイクに引っ張られない堅牢基準値（中央値と下位 75% 平均の小さい方）
        static double? ComputeRobustBaseline(List<double> values)
        {
            int n = values.Count;
            if (n < 2) return null;
            values.Sort();
            double median = (n & 1) == 1
                ? values[n / 2]
                : (values[n / 2 - 1] + values[n / 2]) * 0.5;
            int trimCount = Math.Max(1, (int)Math.Ceiling(n * 0.75));
            double sum = 0;
            for (int i = 0; i < trimCount; i++) sum += values[i];
            double trimmedMean = sum / trimCount;
            return Math.Min(median, trimmedMean);
        }

        var regionV4 = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        var regionV6 = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        var routeV4 = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        var routeV6 = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        var rowMeta = new (MeasureResult Row, string NodeName, string RegionKey, string RouteKey)[alive.Count];

        static void AddSample(Dictionary<string, List<double>> map, string key, double val)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            list.Add(val);
        }

        for (int i = 0; i < alive.Count; i++)
        {
            var r = alive[i];
            string actualNode = r.SubOrder == 0
                ? r.Node
                : (primaryNodeByIndex.TryGetValue(r.Index, out string? pNode) ? pNode : r.Node);
            string baseReg = ResolveRegionKey(r, actualNode);
            string baseRte = BuildRouteGroupKey(actualNode);
            string regKey = string.IsNullOrEmpty(baseReg) ? "" : $"{r.SubOrder}:{baseReg}";
            string rteKey = string.IsNullOrEmpty(baseRte) ? "" : $"{r.SubOrder}:{baseRte}";
            rowMeta[i] = (r, actualNode, regKey, rteKey);

            if (r.Ipv4LatencyMs.HasValue)
            {
                AddSample(regionV4, regKey, r.Ipv4LatencyMs.Value);
                AddSample(routeV4, rteKey, r.Ipv4LatencyMs.Value);
            }
            if (r.Ipv6LatencyMs.HasValue)
            {
                AddSample(regionV6, regKey, r.Ipv6LatencyMs.Value);
                AddSample(routeV6, rteKey, r.Ipv6LatencyMs.Value);
            }
        }

        static Dictionary<string, double> BuildBaselineMap(Dictionary<string, List<double>> src)
        {
            var map = new Dictionary<string, double>(src.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, vals) in src)
            {
                if (ComputeRobustBaseline(vals) is { } b)
                    map[k] = b;
            }
            return map;
        }

        var regionV4Base = BuildBaselineMap(regionV4);
        var regionV6Base = BuildBaselineMap(regionV6);
        var routeV4Base = BuildBaselineMap(routeV4);
        var routeV6Base = BuildBaselineMap(routeV6);

        // 速度測定系は SABR/バースト起動・初回認証等の初動遅延が乗りやすいため、黄色しきい値付近から再計測対象にする
        double absoluteSpikeFloorMs = isSpeedMode
            ? Math.Max(450.0, YellowThresholdMs)
            : Math.Max(650.0, YellowThresholdMs * 1.5);
        var plans = new List<CalibrationPlan>();

        foreach (var (row, nodeName, regKey, rteKey) in rowMeta)
        {
            bool recalV4 = false;
            bool recalV6 = false;
            double? v4 = row.Ipv4LatencyMs;
            double? v6 = row.Ipv6LatencyMs;

            // 基準 1: 同一ノード内の v4 / v6 乖離（明らかに遅い方のみ再計測）
            if (v4.HasValue && v6.HasValue)
            {
                if (v4.Value >= v6.Value * 1.35 && (v4.Value - v6.Value) >= 80.0)
                    recalV4 = true;
                else if (v6.Value >= v4.Value * 1.35 && (v6.Value - v4.Value) >= 80.0)
                    recalV6 = true;
            }

            // 基準 2: 同一国・地域グループの基準値より明らかに遅い項目
            if (v4.HasValue && !recalV4 && regionV4Base.TryGetValue(regKey, out double rv4)
                && v4.Value >= rv4 * 1.35 && (v4.Value - rv4) >= 80.0)
            {
                recalV4 = true;
            }
            if (v6.HasValue && !recalV6 && regionV6Base.TryGetValue(regKey, out double rv6)
                && v6.Value >= rv6 * 1.35 && (v6.Value - rv6) >= 80.0)
            {
                recalV6 = true;
            }

            // 基準 3: 類似路線グループ（近隣ノード）の基準値より明らかに遅い項目
            if (v4.HasValue && !recalV4 && routeV4Base.TryGetValue(rteKey, out double tv4)
                && v4.Value >= tv4 * 1.30 && (v4.Value - tv4) >= 70.0)
            {
                recalV4 = true;
            }
            if (v6.HasValue && !recalV6 && routeV6Base.TryGetValue(rteKey, out double tv6)
                && v6.Value >= tv6 * 1.30 && (v6.Value - tv6) >= 70.0)
            {
                recalV6 = true;
            }

            // 基準 4: 孤立ノード・全体上振れ向けの絶対値スパイク安全網
            if (v4.HasValue && !recalV4 && v4.Value >= absoluteSpikeFloorMs)
                recalV4 = true;
            if (v6.HasValue && !recalV6 && v6.Value >= absoluteSpikeFloorMs)
                recalV6 = true;

            // 基準 5: PING_204 (DUAL) で片側のみタイムアウト（v4不可 / v6不可）した項目も 1 回は再計測する
            if (modeTag == "PING_204" && ipMode.Equals("DUAL", StringComparison.OrdinalIgnoreCase))
            {
                if (!v4.HasValue) recalV4 = true;
                if (!v6.HasValue) recalV6 = true;
            }

            if (recalV4 || recalV6)
                plans.Add(new CalibrationPlan(row, nodeName, recalV4, recalV6, IsDeadRetry: false));
        }

        // 基準 6: 並列チェック系でたまたまタイムアウト(DEAD)になったノードも 1 回だけ静穏再計測する
        if (deadRows.Count > 0)
        {
            string modeUpper = ipMode.ToUpperInvariant();
            bool tryV4 = modeUpper != "IPV6";
            bool tryV6 = modeUpper != "IPV4";
            foreach (var dr in deadRows)
            {
                plans.Add(new CalibrationPlan(dr, dr.Node, tryV4, tryV6, IsDeadRetry: true));
            }
        }

        return plans;
    }

    /// <summary>
    /// フェーズ 2 共通処理: 異常値・高遅延と判定された項目だけを静穏環境で並列（最大 12 並列）ピンポイント再計測する。
    /// 直列速度測定モード後もワーカーポートを用いて高速に完了させる。
    /// </summary>
    private async Task RunLatencyCalibrationPhaseAsync(
        ResultTabItem tab,
        IEnumerable<MeasureResult> completedRows,
        string modeTag,
        string targetUrl,
        bool isSpeedMode,
        HttpClient[]? reusableClients,
        CancellationToken ct)
    {
        const int QuietCalibrationMaxConcurrency = 12;

        if (ct.IsCancellationRequested) return;

        string ipMode = MeasureIpMode;
        int measureTimeoutMs = MeasureTimeoutMs;
        int uiFlushMs = Math.Clamp(UiUpdateIntervalMs, 150, 500);
        double timeoutSec = Math.Max(0.5, measureTimeoutMs / 1000.0);

        var calibrationPlans = SelectLatencyCalibrationTargets(completedRows, modeTag, ipMode, isSpeedMode);
        if (calibrationPlans.Count == 0) return;

        // 同一ノードの複数行（TWITTER 3段階など）は 1 回のノード切替でまとめて再計測する。
        // また、DEAD / タイムアウト / 高遅延ノードから先に並列スロットへ投入（LPT）し、末尾のテール待ち時間を最小化する。
        var nodeGroups = calibrationPlans
            .GroupBy(p => p.NodeName, StringComparer.Ordinal)
            .Select(g => (NodeName: g.Key, Plans: g.ToList()))
            .OrderByDescending(g => g.Plans.Any(p => p.IsDeadRetry) ? 2 : g.Plans.Any(p => (p.RecalibrateV4 && !p.Row.Ipv4LatencyMs.HasValue) || (p.RecalibrateV6 && !p.Row.Ipv6LatencyMs.HasValue)) ? 1 : 0)
            .ThenByDescending(g => g.Plans.Max(p => Math.Max(p.Row.Ipv4LatencyMs ?? 0, p.Row.Ipv6LatencyMs ?? 0)))
            .ToList();

        int maxParallel = Math.Clamp(ParallelConcurrency, 1, LocalMihomoService.MaxWorkers);
        int calConcurrency = Math.Min(QuietCalibrationMaxConcurrency, Math.Min(maxParallel, nodeGroups.Count));
        if (reusableClients is not null && reusableClients.Length > 0)
            calConcurrency = Math.Min(calConcurrency, reusableClients.Length);

        AppendLog(Loc.Format("Log_LatencyCalibratingFmt", calConcurrency, calibrationPlans.Count));

        HttpClient[] clients;
        bool ownsClients = false;
        if (reusableClients is not null && reusableClients.Length >= calConcurrency)
        {
            clients = reusableClients;
        }
        else
        {
            clients = new HttpClient[calConcurrency];
            for (int s = 0; s < calConcurrency; s++)
                clients[s] = LocalMihomoService.CreateProxyHttpClient(timeoutSec, LocalMihomoService.WorkerBasePort + s);
            ownsClients = true;
        }

        try
        {
            var calSlots = new ConcurrentQueue<int>();
            for (int s = 0; s < calConcurrency; s++)
                calSlots.Enqueue(s);

            using var calSem = new SemaphoreSlim(calConcurrency);
            var pendingUpdates = new ConcurrentQueue<(MeasureResult Row, LatencyCalibrationUpdate Update)>();
            int calDone = 0;
            int calImproved = 0;
            int calTotal = calibrationPlans.Count;

            Task FlushCalibrationOnUiAsync(int doneNow)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        bool updatedAny = false;
                        bool statusChanged = false;
                        while (pendingUpdates.TryDequeue(out var item))
                        {
                            var (row, upd) = item;
                            if (!string.IsNullOrEmpty(upd.UpdatedStatus) && row.Status != upd.UpdatedStatus)
                            {
                                row.Status = upd.UpdatedStatus;
                                statusChanged = true;
                            }
                            if (!string.IsNullOrEmpty(upd.UpdatedRegionCode))
                            {
                                row.RegionCode = upd.UpdatedRegionCode;
                                if (row.SubOrder == 0)
                                    NodeRegionStore.UpdateRegion(row.Node, upd.UpdatedRegionCode);
                            }
                            if (upd.UpdatedTotalMb.HasValue)
                                row.TotalMb = upd.UpdatedTotalMb.Value;
                            if (!string.IsNullOrEmpty(upd.Ipv4))
                                row.Ipv4 = upd.Ipv4;
                            if (!string.IsNullOrEmpty(upd.Ipv6))
                                row.Ipv6 = upd.Ipv6;
                            if (!string.IsNullOrEmpty(upd.Ipv4Host))
                                row.Ipv4Host = upd.Ipv4Host;
                            if (!string.IsNullOrEmpty(upd.Ipv6Host))
                                row.Ipv6Host = upd.Ipv6Host;
                            if (upd.Ipv4LatencyMs.HasValue)
                                row.Ipv4LatencyMs = upd.Ipv4LatencyMs.Value;
                            if (upd.Ipv6LatencyMs.HasValue)
                                row.Ipv6LatencyMs = upd.Ipv6LatencyMs.Value;
                            if (!string.IsNullOrEmpty(upd.UpdatedDetail))
                                row.Detail = upd.UpdatedDetail;
                            updatedAny = true;
                        }

                        if (updatedAny)
                        {
                            if (statusChanged) UpdateTabSummary(tab);
                            if (ActiveLeftTab == tab) RefreshLeftVisibleResults();
                            if (ActiveRightTab == tab) RefreshRightVisibleResults();
                        }

                        if (!ct.IsCancellationRequested)
                            StatusBarText = Loc.Format("Status_CalibratingLatency", doneNow, calTotal);
                    }
                    finally
                    {
                        tcs.TrySetResult();
                    }
                }))
                {
                    tcs.TrySetResult();
                }
                return tcs.Task;
            }

            using var calFlushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var calFlushLoop = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(uiFlushMs));
                try
                {
                    while (await timer.WaitForNextTickAsync(calFlushCts.Token).ConfigureAwait(false))
                    {
                        if (!pendingUpdates.IsEmpty)
                            await FlushCalibrationOnUiAsync(Volatile.Read(ref calDone)).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);

            try
            {
                var calTasks = nodeGroups.Select(group =>
                {
                    string nodeName = group.NodeName;
                    var snapshots = group.Plans.Select(plan =>
                    {
                        var row = plan.Row;
                        string host = (plan.RecalibrateV6 && !plan.RecalibrateV4)
                            ? row.Ipv6Host
                            : (row.Ipv4Host is not ("" or "-") ? row.Ipv4Host : row.Ipv6Host);
                        return (
                            Row: row,
                            plan.RecalibrateV4,
                            plan.RecalibrateV6,
                            plan.IsDeadRetry,
                            ExistingV4: row.Ipv4,
                            ExistingV4Ms: row.Ipv4LatencyMs,
                            ExistingV6: row.Ipv6,
                            ExistingV6Ms: row.Ipv6LatencyMs,
                            ExistingHost: host,
                            SubOrder: row.SubOrder
                        );
                    }).ToList();

                    return Task.Run(async () =>
                    {
                        await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                        await calSem.WaitAsync(ct).ConfigureAwait(false);
                        int slot = -1;
                        try
                        {
                            if (!calSlots.TryDequeue(out slot))
                                return;

                            await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();

                            string groupName = $"TEST_GROUP_{slot}";
                            if (!await _mihomoService.SwitchNodeAsync(groupName, nodeName, 5, ct).ConfigureAwait(false))
                            {
                                Interlocked.Add(ref calDone, snapshots.Count);
                                return;
                            }

                            foreach (var snap in snapshots)
                            {
                                try
                                {
                                    await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                                    ct.ThrowIfCancellationRequested();

                                    var upd = await NetworkProbeService.RecalibrateLatencyAsync(
                                        modeTag,
                                        targetUrl,
                                        ipMode,
                                        measureTimeoutMs,
                                        snap.ExistingV4,
                                        snap.ExistingV4Ms,
                                        snap.ExistingV6,
                                        snap.ExistingV6Ms,
                                        clients[slot],
                                        ct,
                                        recalibrateV4: snap.RecalibrateV4,
                                        recalibrateV6: snap.RecalibrateV6,
                                        existingHost: snap.ExistingHost,
                                        subOrder: snap.SubOrder,
                                        nodeName: nodeName,
                                        isDeadRetry: snap.IsDeadRetry).ConfigureAwait(false);

                                    if (upd is not null && !ct.IsCancellationRequested)
                                    {
                                        Interlocked.Increment(ref calImproved);
                                        pendingUpdates.Enqueue((snap.Row, upd));
                                    }
                                }
                                finally
                                {
                                    Interlocked.Increment(ref calDone);
                                }
                            }
                        }
                        finally
                        {
                            if (slot >= 0)
                                calSlots.Enqueue(slot);
                            calSem.Release();
                        }
                    }, ct);
                }).ToArray();

                await Task.WhenAll(calTasks);
            }
            finally
            {
                await calFlushCts.CancelAsync();
                await calFlushLoop;
            }

            if (!ct.IsCancellationRequested)
            {
                await FlushCalibrationOnUiAsync(calDone);

                // 追加のピンポイント再テスト: フェーズ 2 後も赤しきい値以上の高遅延が残る上位最大 5 件だけ、
                // 極小並列（最大 4 並列）でさらにもう 1 回だけ再計測してスパイク・輻輳の取りこぼしを防ぐ。
                const int WorstOutlierMaxCount = 5;
                const int WorstOutlierMaxConcurrency = 4;
                double outlierFloorMs = Math.Max(500.0, RedThresholdMs);
                int retryRecovered = 0;

                var primaryNodeByIndex = new Dictionary<int, string>();
                var allCompleted = completedRows as IList<MeasureResult> ?? completedRows.ToList();
                foreach (var r in allCompleted)
                {
                    if (r.SubOrder == 0 && !string.IsNullOrWhiteSpace(r.Node))
                        primaryNodeByIndex[r.Index] = r.Node;
                }

                var worstOutliers = allCompleted
                    .Where(r => r.Status != "DEAD")
                    .Select(r =>
                    {
                        bool badV4 = r.Ipv4LatencyMs is { } v4 && v4 >= outlierFloorMs;
                        bool badV6 = r.Ipv6LatencyMs is { } v6 && v6 >= outlierFloorMs;
                        double maxMs = Math.Max(badV4 ? r.Ipv4LatencyMs!.Value : 0, badV6 ? r.Ipv6LatencyMs!.Value : 0);
                        string actualNode = r.SubOrder == 0
                            ? r.Node
                            : (primaryNodeByIndex.TryGetValue(r.Index, out string? pNode) ? pNode : r.Node);
                        return (Row: r, NodeName: actualNode, BadV4: badV4, BadV6: badV6, MaxMs: maxMs);
                    })
                    .Where(x => x.BadV4 || x.BadV6)
                    .OrderByDescending(x => x.MaxMs)
                    .Take(WorstOutlierMaxCount)
                    .ToList();

                if (worstOutliers.Count > 0)
                {
                    int retryConcurrency = Math.Min(WorstOutlierMaxConcurrency, Math.Min(calConcurrency, worstOutliers.Count));
                    var retrySlots = new ConcurrentQueue<int>();
                    for (int s = 0; s < retryConcurrency; s++)
                        retrySlots.Enqueue(s);

                    using var retrySem = new SemaphoreSlim(retryConcurrency);

                    var retryTasks = worstOutliers.Select(item =>
                    {
                        var row = item.Row;
                        string host = (item.BadV6 && !item.BadV4)
                            ? row.Ipv6Host
                            : (row.Ipv4Host is not ("" or "-") ? row.Ipv4Host : row.Ipv6Host);
                        string exV4 = row.Ipv4;
                        double? exV4Ms = row.Ipv4LatencyMs;
                        string exV6 = row.Ipv6;
                        double? exV6Ms = row.Ipv6LatencyMs;
                        int subOrder = row.SubOrder;
                        string nodeName = item.NodeName;
                        bool recalV4 = item.BadV4;
                        bool recalV6 = item.BadV6;

                        return Task.Run(async () =>
                        {
                            await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                            await retrySem.WaitAsync(ct).ConfigureAwait(false);
                            int slot = -1;
                            try
                            {
                                if (!retrySlots.TryDequeue(out slot))
                                    return;

                                await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                                ct.ThrowIfCancellationRequested();

                                string groupName = $"TEST_GROUP_{slot}";
                                if (!await _mihomoService.SwitchNodeAsync(groupName, nodeName, 5, ct).ConfigureAwait(false))
                                    return;

                                var upd = await NetworkProbeService.RecalibrateLatencyAsync(
                                    modeTag,
                                    targetUrl,
                                    ipMode,
                                    measureTimeoutMs,
                                    exV4,
                                    exV4Ms,
                                    exV6,
                                    exV6Ms,
                                    clients[slot],
                                    ct,
                                    recalibrateV4: recalV4,
                                    recalibrateV6: recalV6,
                                    existingHost: host,
                                    subOrder: subOrder,
                                    nodeName: nodeName,
                                    isDeadRetry: false).ConfigureAwait(false);

                                if (upd is not null && !ct.IsCancellationRequested)
                                {
                                    Interlocked.Increment(ref retryRecovered);
                                    pendingUpdates.Enqueue((row, upd));
                                }
                            }
                            finally
                            {
                                if (slot >= 0)
                                    retrySlots.Enqueue(slot);
                                retrySem.Release();
                            }
                        }, ct);
                    }).ToArray();

                    await Task.WhenAll(retryTasks);

                    if (!ct.IsCancellationRequested && retryRecovered > 0)
                        await FlushCalibrationOnUiAsync(calDone);
                }

                int totalImproved = Volatile.Read(ref calImproved) + Volatile.Read(ref retryRecovered);
                AppendLog($"{Loc.Format("Log_LatencyCalibratedFmt", calDone)} (改善: {totalImproved} 件)");
            }
        }
        finally
        {
            if (ownsClients)
            {
                foreach (var c in clients) c.Dispose();
            }
        }
    }

    private async Task RunParallelCheckModeAsync(
        ResultTabItem tab,
        List<NodeItem> nodes,
        string modeTag,
        string targetUrl,
        CancellationToken ct)
    {
        int concurrency = Math.Min(Math.Clamp(ParallelConcurrency, 1, LocalMihomoService.MaxWorkers), nodes.Count);
        double timeoutSec = Math.Max(0.5, MeasureTimeoutMs / 1000.0);
        string ipMode = MeasureIpMode;
        int measureTimeoutMs = MeasureTimeoutMs;
        int uiFlushMs = Math.Clamp(UiUpdateIntervalMs, 150, 500);
        string measuringStatusText = Loc.Get("Status_Measuring");
        string statusFmtKey = modeTag == "PING_204" ? "Status_ParallelPing" : "Status_ParallelCheck";

        AppendLog(Loc.Format("Log_ParallelRunningFmt", concurrency, SelectedTestMode.DisplayName));

        var clients = new HttpClient[concurrency];
        var freeSlots = new ConcurrentQueue<int>();
        for (int s = 0; s < concurrency; s++)
        {
            clients[s] = LocalMihomoService.CreateProxyHttpClient(timeoutSec, LocalMihomoService.WorkerBasePort + s);
            freeSlots.Enqueue(s);
        }

        using var sem = new SemaphoreSlim(concurrency);
        var pendingRows = new ConcurrentQueue<MeasureResult>();
        var completedRows = new ConcurrentBag<MeasureResult>();
        int completed = 0;
        int total = nodes.Count;
        var slotFirstUseFlags = new int[concurrency];

        Task FlushPendingRowsOnUiAsync(bool updateStatus, int doneCount)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
                    bool addedAny = false;
                    while (pendingRows.TryDequeue(out var row))
                    {
                        tab.Results.Add(row);
                        addedAny = true;
                    }

                    if (addedAny)
                    {
                        UpdateTabSummary(tab);
                        if (ActiveLeftTab == tab) RefreshLeftVisibleResults();
                        if (ActiveRightTab == tab) RefreshRightVisibleResults();
                    }

                    if (updateStatus && !ct.IsCancellationRequested)
                        StatusBarText = Loc.Format(statusFmtKey, doneCount, total);
                }
                finally
                {
                    tcs.TrySetResult();
                }
            }))
            {
                tcs.TrySetResult();
            }
            return tcs.Task;
        }

        try
        {
            // UI スレッド負荷とソート再計算による計測遅延を防ぐため、一定間隔でまとめて反映する
            using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var flushLoopTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(uiFlushMs));
                try
                {
                    while (await timer.WaitForNextTickAsync(flushCts.Token).ConfigureAwait(false))
                    {
                        if (!pendingRows.IsEmpty)
                            await FlushPendingRowsOnUiAsync(updateStatus: true, Volatile.Read(ref completed)).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);

            try
            {
                // WinUI の UI スレッド SynchronizationContext を完全に切り離し、バックグラウンドスレッド上で計測を実行する
                var tasks = nodes.Select((nodeItem, idx) => Task.Run(async () =>
                {
                    await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    int slot = -1;
                    try
                    {
                        if (!freeSlots.TryDequeue(out slot))
                            return;

                        // 高並列時の起動バースト（サンダリングハード）を抑えるため初回スロット起動のみ微分散
                        if (concurrency > 8 && Interlocked.Exchange(ref slotFirstUseFlags[slot], 1) == 0 && slot > 0)
                        {
                            await Task.Delay(slot * 12, ct).ConfigureAwait(false);
                        }

                        await _pauseGate.WaitAsync(ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();

                        string groupName = $"TEST_GROUP_{slot}";
                        bool switched = await _mihomoService.SwitchNodeAsync(groupName, nodeItem.Name, 5, ct).ConfigureAwait(false);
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
                            Status = measuringStatusText,
                            IsSelected = nodeItem.IsSelected
                        };

                        var client = clients[slot];
                        switch (modeTag)
                        {
                            case "PING_204":
                                await NetworkProbeService.CheckGstaticPingEndpointAsync(row, client, targetUrl, ipMode, measureTimeoutMs, ct).ConfigureAwait(false);
                                break;
                            case "YT_REGION":
                                await NetworkProbeService.CheckYouTubeRegionAsync(row, client, targetUrl, ipMode, measureTimeoutMs, ct).ConfigureAwait(false);
                                break;
                            case "GEMINI":
                                await NetworkProbeService.CheckGeminiUnlockAsync(row, client, targetUrl, ipMode, measureTimeoutMs, ct).ConfigureAwait(false);
                                break;
                            case "ANTIGRAVITY":
                                await NetworkProbeService.CheckAntigravityUnlockAsync(row, client, targetUrl, ipMode, measureTimeoutMs, ct).ConfigureAwait(false);
                                break;
                        }

                        if (ct.IsCancellationRequested) return;

                        // 測定で有効な地域が確定した場合は記憶・最新地域へ更新する
                        NodeRegionStore.UpdateRegion(nodeItem.Name, row.RegionCode);

                        Interlocked.Increment(ref completed);
                        completedRows.Add(row);
                        pendingRows.Enqueue(row);
                    }
                    finally
                    {
                        if (slot >= 0)
                            freeSlots.Enqueue(slot);
                        sem.Release();
                    }
                }, ct)).ToArray();

                await Task.WhenAll(tasks);
            }
            finally
            {
                await flushCts.CancelAsync();
                await flushLoopTask;
            }

            if (!ct.IsCancellationRequested)
                await FlushPendingRowsOnUiAsync(updateStatus: true, completed);

            AppendLog(Loc.Format("Log_ParallelDoneFmt", completed));

            // フェーズ 2: 同一ノード内 v4/v6 乖離・同地域基準値・類似路線基準値・高遅延スパイクに基づき、
            // 明らかに上振れした項目（v4 のみ / v6 のみ / 両方）だけをピンポイントで並列再計測する
            await RunLatencyCalibrationPhaseAsync(
                tab,
                completedRows,
                modeTag,
                targetUrl,
                isSpeedMode: false,
                reusableClients: clients,
                ct);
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
                if (country != "-")
                {
                    NodeRegionStore.UpdateRegion(nodeItem.Name, country);
                    if (primaryRow.RegionCode == "-")
                    {
                        _dispatcher.TryEnqueue(() =>
                        {
                            if (primaryRow.RegionCode == "-")
                                primaryRow.RegionCode = country;
                        });
                    }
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

            NodeRegionStore.UpdateRegion(nodeItem.Name, primaryRow.RegionCode);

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

        // フェーズ 2: 速度測定でも初動オーバーヘッドや一時スパイクで上振れした応答時間だけを
        // 静穏環境で並列（最大 12 並列）ピンポイント再計測する
        if (!ct.IsCancellationRequested)
        {
            await RunLatencyCalibrationPhaseAsync(
                tab,
                tab.Results,
                modeTag,
                targetUrl,
                isSpeedMode: true,
                reusableClients: null,
                ct);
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
        (int leftSelected, int leftTotal) = CountPrimarySelection(ActiveLeftTab);
        LeftFilterCountText = Loc.Format("Label_FilterShowingFmt", leftSelected, leftTotal);

        (int rightSelected, int rightTotal) = CountPrimarySelection(ActiveRightTab);
        RightFilterCountText = Loc.Format("Label_FilterShowingFmt", rightSelected, rightTotal);
    }

    private static (int Selected, int Total) CountPrimarySelection(ResultTabItem? tab)
    {
        if (tab is null || tab.Results.Count == 0) return (0, 0);
        int total = 0;
        int selected = 0;
        foreach (var r in tab.Results)
        {
            if (!r.IsPrimaryRow) continue;
            total++;
            if (r.IsSelected) selected++;
        }
        return (selected, total);
    }

    private static bool ApplyResultFilterAndSort(
        ResultTabItem? tab,
        BulkObservableCollection<MeasureResult> target,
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
        bool hasTextFilter = incTokens.Length > 0 || excTokens.Length > 0;
        bool hasSpeedMin = double.TryParse(tab.SpeedFilterMin, NumberStyles.Float, CultureInfo.InvariantCulture, out double speedMin);
        bool hasLatencyMax = double.TryParse(tab.LatencyFilterMax, NumberStyles.Float, CultureInfo.InvariantCulture, out double latencyMax);
        bool hasAnyFilter = hasTextFilter || hasSpeedMin || hasLatencyMax;

        // 1 パスで Index ごとにグルーピングし、LINQ の GroupBy / OrderBy オーバーヘッドを削減
        var groupMap = new Dictionary<int, List<MeasureResult>>(tab.Results.Count);
        var allGroups = new List<List<MeasureResult>>(tab.Results.Count);
        foreach (var r in tab.Results)
        {
            if (!groupMap.TryGetValue(r.Index, out var list))
            {
                list = new List<MeasureResult>(1);
                groupMap[r.Index] = list;
                allGroups.Add(list);
            }
            list.Add(r);
        }

        var matchedGroups = new List<List<MeasureResult>>(allGroups.Count);
        bool usePeakSpeed = tab.SpeedFilterKey == "PEAK_SPEED";
        bool useIpv6Lat = tab.LatencyFilterKey == "IPV6_LATENCY";

        foreach (var rows in allGroups)
        {
            if (rows.Count > 1)
                rows.Sort((a, b) => a.SubOrder.CompareTo(b.SubOrder));

            if (hasAnyFilter)
            {
                if (hasTextFilter)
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
                }

                if (hasSpeedMin)
                {
                    double maxSpd = double.NegativeInfinity;
                    foreach (var r in rows)
                    {
                        double? v = usePeakSpeed ? r.PeakSpeed : r.AvgSpeed;
                        if (v.HasValue && v.Value > maxSpd) maxSpd = v.Value;
                    }
                    if (!double.IsFinite(maxSpd) || maxSpd < speedMin) continue;
                }

                if (hasLatencyMax)
                {
                    double minLat = double.PositiveInfinity;
                    foreach (var r in rows)
                    {
                        double? v = useIpv6Lat ? r.Ipv6LatencyMs : r.Ipv4LatencyMs;
                        if (v.HasValue && v.Value < minLat) minLat = v.Value;
                    }
                    if (!double.IsFinite(minLat) || minLat > latencyMax) continue;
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

        var desired = new List<MeasureResult>(tab.Results.Count);
        foreach (var rows in matchedGroups)
        {
            foreach (var r in rows)
                desired.Add(r);
        }

        // 初回投入やタブ切替など、既存要素が空／全く重ならない場合は ReplaceAll で 1 回通知にまとめる
        if (target.Count == 0)
        {
            if (desired.Count > 0)
                target.ReplaceAll(desired);
            return hasAnyFilter;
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
        bool anyShared = false;
        for (int i = 0; i < target.Count; i++)
        {
            if (desiredSet.Contains(target[i]))
            {
                anyShared = true;
                break;
            }
        }
        if (!anyShared)
        {
            target.ReplaceAll(desired);
            return hasAnyFilter;
        }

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
                double? best = null;
                foreach (var r in g)
                {
                    double? v = col switch
                    {
                        "AvgSpeed" => r.AvgSpeed,
                        "PeakSpeed" => r.PeakSpeed,
                        "TotalMb" => r.TotalMb,
                        "Ipv4LatencyMs" => r.Ipv4LatencyMs,
                        "Ipv6LatencyMs" => r.Ipv6LatencyMs,
                        "StartupSec" => r.StartupSec,
                        _ => null
                    };
                    if (!v.HasValue) continue;
                    if (!best.HasValue || (asc ? v.Value < best.Value : v.Value > best.Value))
                        best = v.Value;
                }
                return best;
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
        item.SetSuffix(suffix);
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

    private async Task RestoreStartupLogsAsync()
    {
        var lines = await Task.Run(() => _logFileService.LoadRecentLines(3000)).ConfigureAwait(false);
        if (lines.Count == 0) return;

        var restored = new List<LogLineItem>(lines.Count);
        foreach (var line in lines)
            restored.Add(new LogLineItem(line));

        _dispatcher.TryEnqueue(() =>
        {
            // 起動直後に追記済みのログがあれば末尾へ結合し、1回の Reset 通知で反映する
            if (LogLines.Count > 0)
            {
                foreach (var existing in LogLines)
                    restored.Add(existing);
            }
            if (restored.Count > 3000)
                restored.RemoveRange(0, restored.Count - 3000);
            LogLines.ReplaceAll(restored);
        });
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
        if (_isInitializing) return;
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
        Settings.UseRouterTestEngine = UseRouterTestEngine;
        Settings.ShowSelectedNodesOnly = ShowSelectedNodesOnly;
        Settings.ShowIpv4BadgeOnly = ShowIpv4BadgeOnly;
        Settings.ShowIpv6BadgeOnly = ShowIpv6BadgeOnly;
        Settings.NodeRegions = NodeRegionStore.ExportDictionary();
        StorageService.SaveSettings(Settings);
    }

    private void OnNodeRegionChanged(string nodeName, string _)
    {
        string targetNorm = NodeRegionStore.NormalizeNodeKey(nodeName);
        _dispatcher.TryEnqueue(() =>
        {
            foreach (var n in AllNodes)
            {
                if (string.Equals(n.Name, nodeName, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(targetNorm)
                        && string.Equals(NodeRegionStore.NormalizeNodeKey(n.Name), targetNorm, StringComparison.OrdinalIgnoreCase)))
                {
                    n.RefreshFlag();
                }
            }

            foreach (var tab in LeftTabs.Concat(RightTabs))
            {
                foreach (var r in tab.Results)
                {
                    if (!r.IsPrimaryRow) continue;
                    if (string.Equals(r.Node, nodeName, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrEmpty(targetNorm)
                            && string.Equals(NodeRegionStore.NormalizeNodeKey(r.Node), targetNorm, StringComparison.OrdinalIgnoreCase)))
                    {
                        r.RefreshFlag();
                    }
                }
            }
        });

        ScheduleSaveNodeRegions();
    }

    private void ScheduleSaveNodeRegions()
    {
        _regionSaveDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _regionSaveDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800, cts.Token);
                _dispatcher.TryEnqueue(SaveCurrentSettings);
            }
            catch (OperationCanceledException) { }
        });
    }

    public void WriteFatalLogSync(Exception ex)
    {
        _logFileService.WriteFatalSync($"[{DateTime.Now:HH:mm:ss}] [FATAL] {ex}");
    }

    public void DisposeSync()
    {
        NodeRegionStore.RegionChanged -= OnNodeRegionChanged;
        _regionSaveDebounceCts?.Cancel();
        _runCts?.Cancel();
        SaveTabsSession();
        SaveCurrentSettings();
        _mihomoService.Dispose();
        _routerService.Dispose();
        try { Task.Run(() => _logFileService.DisposeAsync().AsTask()).Wait(800); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        NodeRegionStore.RegionChanged -= OnNodeRegionChanged;
        _regionSaveDebounceCts?.Cancel();
        _runCts?.Cancel();
        SaveTabsSession();
        SaveCurrentSettings();
        _mihomoService.Dispose();
        _routerService.Dispose();
        await _logFileService.DisposeAsync().ConfigureAwait(false);
    }
}