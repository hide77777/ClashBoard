using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.ViewModels;
using MC2CheckerGui_WinUI.Views;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace MC2CheckerGui_WinUI;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    public ConnectionsViewModel ConnectionsViewModel { get; }
    public AutoMonitorService AutoMonitorService { get; }
    public RulesetSchedulerService RulesetSchedulerService { get; }
    private readonly RouterSshService _sshService = new();
    private RulesetDialog? _rulesetDialog;
    private bool _suppressUiEvents;
    private bool _suppressRouterComboEvents;
    private ResultTabItem? _draggingResultTab;
    private TrayIconHelper? _trayIcon;
    private bool _isExplicitExit;
    private long _lastRouterAutoRefreshTick;
    private bool _isWindowInitialized;
    private bool _isRefreshingRouterOnFocus;

    private enum ActiveSplitter { None, HorizontalTop, TopSubStart, LeftTopNode, TopMiddle, MiddleBottom }
    private ActiveSplitter _draggingSplitter = ActiveSplitter.None;
    private double _dragStartPoint;
    private double _dragStartPrimarySize;
    private double _dragStartSecondarySize;

    private sealed class ListEdgeScrollPin(ListView listView, Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        private enum EdgeMode { None, Top, Bottom }

        private const long UserScrollWindowMs = 800;
        private ScrollViewer? _scrollViewer;
        private bool _eventsAttached;
        private bool _isRestoring;
        private bool _isPointerPressed;
        private long _lastUserInputTick;
        private long _restoreVersion;
        private EdgeMode _edgeMode = EdgeMode.Top;

        private bool IsUserScrollingActive()
            => _isPointerPressed || Environment.TickCount64 - _lastUserInputTick < UserScrollWindowMs;

        public void Attach()
        {
            listView.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) =>
            {
                _lastUserInputTick = Environment.TickCount64;
                _restoreVersion++;
            }), true);
            listView.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
            {
                _lastUserInputTick = Environment.TickCount64;
                _restoreVersion++;
                _isPointerPressed = true;
            }), true);
            listView.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
            {
                _lastUserInputTick = Environment.TickCount64;
                _isPointerPressed = false;
            }), true);
            listView.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
            {
                _isPointerPressed = false;
            }), true);
            EnsureScrollViewer();
        }

        private void EnsureScrollViewer()
        {
            if (_scrollViewer is not null) return;
            _scrollViewer = FindDescendantScrollViewer(listView);
            if (_scrollViewer is not null && !_eventsAttached)
            {
                _eventsAttached = true;
                UpdateEdgeMode(_scrollViewer.VerticalOffset);
                _scrollViewer.ViewChanged += OnViewChanged;
            }
        }

        private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer sv) return sv;
                var found = FindDescendantScrollViewer(child);
                if (found is not null) return found;
            }
            return null;
        }

        private void UpdateEdgeMode(double current)
        {
            if (_scrollViewer is null) return;
            double maxScroll = Math.Max(0, _scrollViewer.ScrollableHeight);
            if (current <= 1.0)
                _edgeMode = EdgeMode.Top;
            else if (maxScroll > 0 && current >= maxScroll - 1.5)
                _edgeMode = EdgeMode.Bottom;
            else
                _edgeMode = EdgeMode.None;
        }

        private double? ResolveEdgeTarget()
        {
            if (_scrollViewer is null) return null;
            return _edgeMode switch
            {
                EdgeMode.Top => 0,
                EdgeMode.Bottom => Math.Max(0, _scrollViewer.ScrollableHeight),
                _ => null
            };
        }

        private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_scrollViewer is null || _isRestoring) return;

            double current = _scrollViewer.VerticalOffset;
            if (IsUserScrollingActive())
            {
                UpdateEdgeMode(current);
                return;
            }

            if (ResolveEdgeTarget() is { } target && Math.Abs(current - target) > 0.5)
            {
                _isRestoring = true;
                try
                {
                    _scrollViewer.ChangeView(null, target, null, disableAnimation: true);
                }
                finally
                {
                    _isRestoring = false;
                }
            }
        }

        public void MaintainEdgeOnRefresh()
        {
            EnsureScrollViewer();
            if (_scrollViewer is null) return;

            if (IsUserScrollingActive())
            {
                UpdateEdgeMode(_scrollViewer.VerticalOffset);
                return;
            }

            if (_edgeMode == EdgeMode.None) return;

            long version = ++_restoreVersion;
            ApplyEdgeIfNeeded();

            // レイアウト確定（ScrollableHeight 更新・仮想化再配置）後にも固定位置を再適用
            dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_scrollViewer is null || _restoreVersion != version || IsUserScrollingActive()) return;
                ApplyEdgeIfNeeded();
            });
        }

        private void ApplyEdgeIfNeeded()
        {
            if (_scrollViewer is null) return;
            if (ResolveEdgeTarget() is not { } target) return;
            if (Math.Abs(_scrollViewer.VerticalOffset - target) <= 0.5) return;

            _isRestoring = true;
            try
            {
                _scrollViewer.ChangeView(null, target, null, disableAnimation: true);
            }
            finally
            {
                _isRestoring = false;
            }
        }
    }

    private ListEdgeScrollPin? _leftResultScrollPin;
    private ListEdgeScrollPin? _rightResultScrollPin;

    private void OnResultsViewRefreshed(object? sender, EventArgs e)
    {
        _leftResultScrollPin?.MaintainEdgeOnRefresh();
        _rightResultScrollPin?.MaintainEdgeOnRefresh();
    }

    public MainWindow()
    {
        InitializeComponent();

        ViewModel = new MainViewModel(DispatcherQueue);
        RootGrid.DataContext = ViewModel;

        ConnectionsViewModel = new ConnectionsViewModel(DispatcherQueue, ViewModel);
        ConnectionsTabControl.Initialize(ViewModel, ConnectionsViewModel);

        AutoMonitorService = new AutoMonitorService(
            DispatcherQueue,
            () => ViewModel.Settings,
            () => ViewModel.Profiles,
            (group, node) => ViewModel.SyncRouterGroupCurrentNode(group, node));
        AutoMonitorTabControl.Initialize(ViewModel, AutoMonitorService);

        RulesetSchedulerService = new RulesetSchedulerService(
            ViewModel.RouterService,
            _sshService,
            () => ViewModel.Settings,
            () => ViewModel.RouterApiUrl,
            () => ViewModel.RouterSecret,
            () => DispatcherQueue.TryEnqueue(() => ViewModel.SaveCurrentSettings()),
            msg => DispatcherQueue.TryEnqueue(() => ViewModel.AppendLog(msg)));

        DarkWindowHelper.AttachDarkChromeAndPreventFlash(this, RootGrid);
        InitializeTrayAndClosingBehavior();
        RegisterDialogCallbacks();
        SyncInitialUiState();
        ApplyLocalization();

        ViewModel.Loc.LanguageChanged += (_, _) => ApplyLocalization();
        ViewModel.ResultsViewRefreshed += OnResultsViewRefreshed;
        ViewModel.RouterTestEngineModeChanged += async (_, _) => await AutoMonitorService.ReloadProfilesAsync();
        NodeRegionStore.RegionChanged += OnGlobalNodeRegionChanged;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsSplitView))
                UpdateSplitViewLayout();
            else if (e.PropertyName is nameof(MainViewModel.IsBusy) or nameof(MainViewModel.IsRunning))
                AutoMonitorService.IsPausedForSpeedTest = ViewModel.IsBusy || ViewModel.IsRunning;
        };

        ((INotifyCollectionChanged)ViewModel.LogLines).CollectionChanged += (_, _) =>
        {
            if (ViewModel.LogLines.Count > 0)
                LogListView.ScrollIntoView(ViewModel.LogLines[^1]);
        };

        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootGridPointerPressed), handledEventsToo: true);
        FocusManager.GettingFocus += OnGlobalGettingFocus;
        Activated += OnMainWindowActivated;

        RootGrid.Loaded += async (_, _) =>
        {
            _leftResultScrollPin ??= new ListEdgeScrollPin(LeftResultListView, DispatcherQueue);
            _leftResultScrollPin.Attach();
            _rightResultScrollPin ??= new ListEdgeScrollPin(RightResultListView, DispatcherQueue);
            _rightResultScrollPin.Attach();

            // テスト用 Mihomo と自動監視用 Mihomo・ルーター情報を並列起動して起動完了までの待ち時間を短縮
            var startupTask = ViewModel.InitializeStartupAsync();
            var monitorTask = ViewModel.Settings.AutoMonitor?.Enabled == true
                ? AutoMonitorService.StartAsync()
                : Task.CompletedTask;

            await Task.WhenAll(startupTask, monitorTask);
            RulesetSchedulerService.Start();
            _isWindowInitialized = true;
            _lastRouterAutoRefreshTick = Environment.TickCount64;
        };
        Closed += (_, _) =>
        {
            ViewModel.ResultsViewRefreshed -= OnResultsViewRefreshed;
            NodeRegionStore.RegionChanged -= OnGlobalNodeRegionChanged;
            Activated -= OnMainWindowActivated;
            FocusManager.GettingFocus -= OnGlobalGettingFocus;
            _trayIcon?.Dispose();
            _trayIcon = null;
            _rulesetDialog?.Close();
            RulesetSchedulerService.Dispose();
            _sshService.Dispose();
            ConnectionsViewModel.Dispose();

            // テスト用・自動監視用のリモート Mihomo を 1 回の SSH で一括停止（ローカル設定保存と並列実行して終了を高速化）
            var remoteTargets = new List<(string RouterApiUrl, string WorkDir)>(2);
            if (AutoMonitorService.DetachRemoteStopTarget() is { } monTarget)
                remoteTargets.Add(monTarget);
            if (ViewModel.DetachRemoteStopTarget() is { } testTarget)
                remoteTargets.Add(testTarget);

            Task remoteStopTask = remoteTargets.Count > 0
                ? Task.Run(() =>
                {
                    foreach (var grp in remoteTargets.GroupBy(t => t.RouterApiUrl, StringComparer.OrdinalIgnoreCase))
                    {
                        RouterSshService.StopRemoteMihomoBatchSync(
                            grp.Key,
                            (string[])[.. grp.Select(x => x.WorkDir)],
                            timeoutMs: 2500);
                    }
                })
                : Task.CompletedTask;

            SaveWindowBounds();
            AutoMonitorService.FlushStateSave();
            AutoMonitorService.Dispose();

            // ウィンドウは Hide() 済みのため、設定保存とログフラッシュ・ルーター一括停止の完了を確実に待ってからプロセスを終了する
            ViewModel.DisposeSync();
            try { remoteStopTask.Wait(2800); } catch { }
        };
    }

    private void RegisterDialogCallbacks()
    {
        ViewModel.ShowInfoDialogAsync = (title, message) =>
            RootGrid.XamlRoot is not null
                ? AppDialogs.ShowInfoDialogAsync(RootGrid.XamlRoot, title, message)
                : Task.CompletedTask;

        ViewModel.ShowConfirmDialogAsync = (title, message) =>
            RootGrid.XamlRoot is not null
                ? AppDialogs.ShowConfirmDialogAsync(RootGrid.XamlRoot, title, message)
                : Task.FromResult(false);

        ViewModel.ShowTextInputDialogAsync = (title, prompt) =>
            RootGrid.XamlRoot is not null
                ? AppDialogs.ShowTextInputDialogAsync(RootGrid.XamlRoot, title, prompt)
                : Task.FromResult<string?>(null);

        ViewModel.ShowTelegramSetupDialogAsync = () =>
            RootGrid.XamlRoot is not null
                ? AppDialogs.ShowTelegramSetupDialogAsync(RootGrid.XamlRoot)
                : Task.FromResult<TelegramConfig?>(null);

        ViewModel.ShowYouTubeCookieRefreshDialogAsync = () =>
            AppDialogs.RefreshYouTubeCookiesWithSilentFallbackAsync(this);

        ViewModel.CreateYouTubeWebViewSession = () =>
            AppDialogs.CreateYouTubeWebViewSession(this);

        ViewModel.ShowRouterGroupPickerAsync = async candidates =>
            RootGrid.XamlRoot is not null
                ? await AppDialogs.ShowRouterGroupPickerDialogAsync(RootGrid.XamlRoot, candidates)
                : null;

        ViewModel.ShowSaveTabPromptAsync = (title, allowNoToAll) =>
            RootGrid.XamlRoot is not null
                ? AppDialogs.ShowSaveTabPromptAsync(RootGrid.XamlRoot, title, allowNoToAll)
                : Task.FromResult(TabCloseSaveChoice.No);
    }

    private void SyncInitialUiState()
    {
        _suppressUiEvents = true;
        try
        {
            foreach (ComboBoxItem item in CmbLanguage.Items)
            {
                if (string.Equals(item.Tag?.ToString(), ViewModel.SelectedLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    CmbLanguage.SelectedItem = item;
                    break;
                }
            }

            TxtMeasureTimeout.Text = ViewModel.MeasureTimeoutMs.ToString();
            TxtYellowThreshold.Text = ViewModel.YellowThresholdMs.ToString();
            TxtRedThreshold.Text = ViewModel.RedThresholdMs.ToString();

            RbIpV4.IsChecked = ViewModel.MeasureIpMode == "IPV4";
            RbIpV6.IsChecked = ViewModel.MeasureIpMode == "IPV6";
            RbIpDual.IsChecked = ViewModel.MeasureIpMode == "DUAL";

            TxtTargetUrl.IsReadOnly = !ViewModel.SelectedTestMode.IsUrlEditable;
            PanelTelegramDcButtons.Visibility = ViewModel.SelectedTestMode.Tag == "TELEGRAM"
                ? Visibility.Visible
                : Visibility.Collapsed;
            ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.SelectedTestMode))
                {
                    TxtTargetUrl.IsReadOnly = !ViewModel.SelectedTestMode.IsUrlEditable;
                    PanelTelegramDcButtons.Visibility = ViewModel.SelectedTestMode.Tag == "TELEGRAM"
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            };

            UpdateSplitViewLayout();
            RestorePaneSizes();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void RestorePaneSizes()
    {
        var s = ViewModel.Settings;
        if (s.LeftPaneWidth > 0 && s.RightPaneWidth > 0)
        {
            LeftTopCol.Width = new GridLength(s.LeftPaneWidth, GridUnitType.Star);
            RightTopCol.Width = new GridLength(s.RightPaneWidth, GridUnitType.Star);
        }

        if (s.TopSubWidth > 0 && s.TopStartWidth > 0)
        {
            ColTopSub.Width = new GridLength(s.TopSubWidth, GridUnitType.Star);
            ColTopStart.Width = new GridLength(s.TopStartWidth, GridUnitType.Star);
        }

        if (s.MiddlePaneHeight > 0 && s.BottomPaneHeight > 0)
        {
            TopPaneRow.Height = new GridLength(s.MiddlePaneHeight, GridUnitType.Star);
            MiddlePaneRow.Height = new GridLength(s.BottomPaneHeight, GridUnitType.Star);
            if (s.LogPaneHeight > 0)
                BottomPaneRow.Height = new GridLength(s.LogPaneHeight, GridUnitType.Star);
        }

        if (s.ResultColumnWidths is { Count: > 0 })
        {
            foreach (var kv in s.ResultColumnWidths)
            {
                if (kv.Key >= 1 && kv.Key < _resultColumnWidths.Length && kv.Value >= 28 && kv.Value <= 1600)
                    _resultColumnWidths[kv.Key] = new GridLength(kv.Value);
            }
            ApplyResultColumnWidths();
        }
        AttachResultColumnResizeHandles();
    }

    private void SavePaneSizes()
    {
        var s = ViewModel.Settings;
        if (LeftTopCol.ActualWidth > 0 && RightTopCol.ActualWidth > 0)
        {
            s.LeftPaneWidth = LeftTopCol.ActualWidth;
            s.RightPaneWidth = RightTopCol.ActualWidth;
        }

        if (ColTopSub.ActualWidth > 0 && ColTopStart.ActualWidth > 0)
        {
            s.TopSubWidth = ColTopSub.ActualWidth;
            s.TopStartWidth = ColTopStart.ActualWidth;
        }

        if (TopPaneRow.ActualHeight > 0 && MiddlePaneRow.ActualHeight > 0)
        {
            s.MiddlePaneHeight = TopPaneRow.ActualHeight;
            s.BottomPaneHeight = MiddlePaneRow.ActualHeight;
            if (BottomPaneRow.ActualHeight > 0)
                s.LogPaneHeight = BottomPaneRow.ActualHeight;
        }

        SaveResultColumnWidthsToSettings();
    }

    private void SaveResultColumnWidthsToSettings()
    {
        var dict = ViewModel.Settings.ResultColumnWidths ??= [];
        for (int i = 1; i < _resultColumnWidths.Length; i++)
        {
            if (_resultColumnWidths[i].IsAbsolute && _resultColumnWidths[i].Value >= 28)
                dict[i] = Math.Round(_resultColumnWidths[i].Value);
        }
    }

    private void ApplyLocalization()
    {
        DarkWindowHelper.ApplyLanguageFont(RootGrid);
        var loc = ViewModel.Loc;
        Title = loc.Get("App_Title");
        TxtTopTabSpeed.Text = loc.Get("Tab_SpeedTest");
        TxtTopTabConn.Text = loc.Get("Tab_Connections");
        TxtTopTabMonitor.Text = loc.Get("Tab_AutoMonitor");
        BtnExitApp.Content = loc.Get("Btn_Exit");
        ToolTipService.SetToolTip(BtnExitApp, loc.Get("Tip_ExitApp"));
        _trayIcon?.UpdateTooltip(loc.Get("App_Title"));
        AutoMonitorTabControl.RefreshLocalization();
        LblProfile.Text = loc.Get("Label_Profile");
        BtnImportSub.Content = loc.Get("Btn_Import");
        BtnUpdateSub.Content = loc.Get("Btn_Update");
        LblTestMode.Text = loc.Get("Label_TestMode");
        LblTestUrl.Text = loc.Get("Label_TestUrl");
        BtnStart.Content = loc.Get("Btn_Start");
        BtnCancel.Content = loc.Get("Btn_Stop");
        LblNodeFilter.Text = loc.Get("Label_Filter");
        LblNodeExclude.Text = loc.Get("Label_Exclude");
        BtnNodeAll.Content = loc.Get("Btn_All");
        BtnNodeNone.Content = loc.Get("Btn_None");
        ChkSelectedOnly.Content = loc.Get("Chk_ShowSelectedOnly");
        ChkUseRouterTestEngine.Content = loc.Get("Chk_UseRouterTestEngine");
        ToolTipService.SetToolTip(ChkUseRouterTestEngine, loc.Get("Tip_UseRouterTestEngine"));
        LblRouterGroupsTitle.Text = loc.Get("Group_RouterGroups");
        BtnRouterRefresh.Content = loc.Get("Btn_Update");
        BtnRouterAdd.Content = loc.Get("Btn_Add");
        BtnEditRouterYaml.Content = loc.Get("Btn_Edit");
        BtnRuleset.Content = loc.Get("Btn_Ruleset");
        BtnResetMc2.Content = loc.Get("Btn_ResetMc2");
        MenuResHeaderAutoFitCol.Text = loc.Get("Conn_Menu_AutoFitColumn");
        MenuResHeaderAutoFitAll.Text = loc.Get("Conn_Menu_AutoFitAllColumns");
        LblInterval.Text = loc.Get("Label_UpdateInterval");
        LblTimeout.Text = loc.Get("Label_Timeout");
        LblYellow.Text = loc.Get("Label_YellowThreshold");
        LblRed.Text = loc.Get("Label_RedThreshold");
        LblConcurrency.Text = loc.Get("Label_Concurrency");
        BtnSplitToggle.Content = loc.Get("Btn_Split");
        BtnClearResults.Content = loc.Get("Btn_Clear");
        BtnLoadResults.Content = loc.Get("Btn_LoadResults");
        BtnSaveResults.Content = loc.Get("Btn_SaveJson");
        BtnClearLog.Content = loc.Get("Btn_Clear");
        BtnUpdateMihomo.Content = loc.Get("Btn_Update");

        foreach (var group in ViewModel.RouterGroups)
            group.RefreshLocalization();

        LblResFilterLeft.Text = loc.Get("Label_Filter");
        LblResExcludeLeft.Text = loc.Get("Label_Exclude");
        LblResMinLeft.Text = loc.Get("Label_MetricMin");
        LblResMaxLeft.Text = loc.Get("Label_MetricMax");
        CbiAvgSpdLeft.Content = loc.Get("FilterMetric_AvgSpeed");
        CbiPeakSpdLeft.Content = loc.Get("FilterMetric_PeakSpeed");
        CbiLat4Left.Content = loc.Get("FilterMetric_Ipv4Latency");
        CbiLat6Left.Content = loc.Get("FilterMetric_Ipv6Latency");

        // 言語変更後に ComboBox の選択表示テキストを即時再反映する
        RefreshComboDisplay(CmbLeftSpeedFilter);
        RefreshComboDisplay(CmbLeftLatencyFilter);

        ViewModel.RefreshLeftVisibleResults();

        UpdateLeftResultColumnHeaders();
    }

    private void UpdateLeftResultColumnHeaders()
    {
        var loc = ViewModel.Loc;
        string Suffix(string colKey) => ViewModel.LeftSortColumn == colKey
            ? ViewModel.LeftSortDirection switch
            {
                SortDirectionState.Descending => " ▼",
                SortDirectionState.Ascending => " ▲",
                _ => ""
            }
            : "";

        ColHdrNode.Text = loc.Get("Col_NodeName") + Suffix("Node");
        ColHdrStatus.Text = loc.Get("Col_Status") + Suffix("Status");
        ColHdrRegion.Text = loc.Get("Col_Region") + Suffix("RegionCode");
        ColHdrAvg.Text = loc.Get("Col_Average") + Suffix("AvgSpeed");
        ColHdrPeak.Text = loc.Get("Col_Peak") + Suffix("PeakSpeed");
        ColHdrData.Text = loc.Get("Col_Received") + Suffix("TotalMb");
        ColHdrLat4.Text = $"{loc.Get("Col_Response")}(v4){Suffix("Ipv4LatencyMs")}";
        ColHdrLat6.Text = $"{loc.Get("Col_Response")}(v6){Suffix("Ipv6LatencyMs")}";
        ColHdrDetail.Text = loc.Get("Col_Details") + Suffix("Detail");
    }

    private void RefreshComboDisplay(ComboBox combo)
    {
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            int idx = combo.SelectedIndex;
            if (idx >= 0)
            {
                combo.SelectedIndex = -1;
                combo.SelectedIndex = idx;
            }
        }
        finally
        {
            _suppressUiEvents = prev;
        }
    }

    private void UpdateSplitViewLayout()
    {
        RightResultPaneCol.Width = ViewModel.IsSplitView
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
    }

    private void InitializeTrayAndClosingBehavior()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        _trayIcon = new TrayIconHelper(
            hwnd,
            onShowWindow: RestoreFromTray,
            onExitApp: ExitApplication,
            onMinimizeToTray: HideToTray,
            onSystemShutdown: () => _isExplicitExit = true);

        var appWin = DarkWindowHelper.GetAppWindow(this);
        appWin?.Closing += (_, args) =>
            {
                if (!_isExplicitExit)
                {
                    args.Cancel = true;
                    HideToTray();
                }
            };
    }

    private void HideToTray()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            SaveWindowBounds();
            DarkWindowHelper.GetAppWindow(this)?.Hide();
            _trayIcon?.ShowBalloonOnce("MC2 Checker", ViewModel.Loc.Get("Tray_MinimizedTip"));
        });
    }

    private void RestoreFromTray()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var appWin = DarkWindowHelper.GetAppWindow(this);
            if (appWin is not null)
            {
                appWin.Show();
                if (appWin.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
                {
                    presenter.Restore();
                }
            }
            TrayIconHelper.BringToForeground(WindowNative.GetWindowHandle(this));
            Activate();
        });
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        SaveWindowBounds();
        _trayIcon?.Dispose();
        _trayIcon = null;
        // 終了処理（設定保存・ルーター一括停止）を待つ前にウィンドウを即座に非表示にして体感終了速度を最大化
        DarkWindowHelper.GetAppWindow(this)?.Hide();
        Close();
    }

    private void SaveWindowBounds()
    {
        SavePaneSizes();

        var appWin = DarkWindowHelper.GetAppWindow(this);
        if (appWin is null || !appWin.IsVisible) return;

        if (appWin.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Minimized) return;
            ViewModel.Settings.IsMaximized = presenter.State == OverlappedPresenterState.Maximized;
            if (ViewModel.Settings.IsMaximized) return;
        }

        if (appWin.Size.Width > 0 && appWin.Size.Height > 0)
        {
            ViewModel.Settings.WindowWidth = appWin.Size.Width;
            ViewModel.Settings.WindowHeight = appWin.Size.Height;
            ViewModel.Settings.WindowLeft = appWin.Position.X;
            ViewModel.Settings.WindowTop = appWin.Position.Y;
        }
    }

    // タイムアウト・警告/遅延閾値の即時反映 & LostFocus 補正 (§4.5)
    private void OnTimeoutOrThresholdTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (int.TryParse(TxtMeasureTimeout.Text, out int timeout) && timeout >= 500)
            ViewModel.MeasureTimeoutMs = timeout;

        if (int.TryParse(TxtYellowThreshold.Text, out int yellow) && yellow > 0)
            ViewModel.YellowThresholdMs = yellow;

        if (int.TryParse(TxtRedThreshold.Text, out int red) && red > 0)
            ViewModel.RedThresholdMs = red;
    }

    private void OnTimeoutOrThresholdLostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        int timeout = int.TryParse(TxtMeasureTimeout.Text, out int t) && t >= 500 ? t : 5000;
        int yellow = int.TryParse(TxtYellowThreshold.Text, out int y) && y > 0 ? y : 400;
        int red = int.TryParse(TxtRedThreshold.Text, out int r) && r > yellow ? r : Math.Max(800, yellow + 100);

        ViewModel.MeasureTimeoutMs = timeout;
        ViewModel.YellowThresholdMs = yellow;
        ViewModel.RedThresholdMs = red;

        _suppressUiEvents = true;
        try
        {
            TxtMeasureTimeout.Text = timeout.ToString();
            TxtYellowThreshold.Text = yellow.ToString();
            TxtRedThreshold.Text = red.ToString();
        }
        finally
        {
            _suppressUiEvents = false;
        }
        ViewModel.SaveCurrentSettings();
    }

    private void OnSelectSpeedTabClick(object sender, RoutedEventArgs e) => SelectTopTab(0);
    private void OnSelectConnectionsTabClick(object sender, RoutedEventArgs e) => SelectTopTab(1);
    private void OnSelectAutoMonitorTabClick(object sender, RoutedEventArgs e) => SelectTopTab(2);

    private async void OnMainWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        await TryAutoRefreshRouterGroupsAsync();
    }

    private async Task TryAutoRefreshRouterGroupsAsync()
    {
        if (!_isWindowInitialized || _isRefreshingRouterOnFocus) return;
        if (ViewModel.IsRunning || ViewModel.IsLoadingRouterGroups) return;
        if (string.IsNullOrWhiteSpace(ViewModel.RouterApiUrl)) return;

        long now = Environment.TickCount64;
        if (now - _lastRouterAutoRefreshTick < 3000) return;

        _isRefreshingRouterOnFocus = true;
        _lastRouterAutoRefreshTick = now;
        try
        {
            await ViewModel.RefreshRouterGroupsAsync();
        }
        finally
        {
            _isRefreshingRouterOnFocus = false;
        }
    }

    private void SelectTopTab(int index)
    {
        SpeedTestTabContent.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsTabControl.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        AutoMonitorTabControl.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;

        ConnectionsViewModel.SetTabVisible(index == 1);
        if (index == 0)
            _ = TryAutoRefreshRouterGroupsAsync();

        var activeBg = new SolidColorBrush(Color.FromArgb(255, 0x33, 0x33, 0x37));
        var activeBorder = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
        var inactiveBg = new SolidColorBrush(Color.FromArgb(255, 0x26, 0x26, 0x29));
        var inactiveBorder = new SolidColorBrush(Colors.Transparent);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(255, 0x8A, 0x8A, 0x8A));

        (Button Btn, TextBlock Txt)[] tabs =
        [
            (BtnTopTabSpeed, TxtTopTabSpeed),
            (BtnTopTabConn, TxtTopTabConn),
            (BtnTopTabMonitor, TxtTopTabMonitor)
        ];

        for (int i = 0; i < tabs.Length; i++)
        {
            bool sel = i == index;
            tabs[i].Btn.Background = sel ? activeBg : inactiveBg;
            tabs[i].Btn.BorderBrush = sel ? activeBorder : inactiveBorder;
            tabs[i].Txt.Foreground = sel ? activeFg : inactiveFg;
        }
    }

    private void OnExitAppClick(object sender, RoutedEventArgs e) => ExitApplication();

    private long _lastNonInputPointerPressedTick;

    private void OnGlobalGettingFocus(object? sender, GettingFocusEventArgs e)
    {
        if (e.NewFocusedElement is not TextBox) return;
        if (e.FocusState == FocusState.Keyboard) return;

        // テキストボックス以外のラベル・空白をクリックした直後に ScrollViewer 等が
        // 先頭の「絞込」TextBox へ自動でフォーカスを移すのを防ぐ
        if (Environment.TickCount64 - _lastNonInputPointerPressedTick < 250)
        {
            e.TryCancel();
        }
    }

    private void OnRootGridPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (RootGrid.XamlRoot is null) return;
        var source = e.OriginalSource as DependencyObject;

        // クリック元が TextBox / ComboBox / PasswordBox / RichEditBox / Button（またはその子要素）であれば通常のフォーカス遷移に任せる
        for (var d = source; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is TextBox or ComboBox or PasswordBox or RichEditBox or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
            {
                _lastNonInputPointerPressedTick = 0;
                return;
            }
        }

        _lastNonInputPointerPressedTick = Environment.TickCount64;

        // それ以外の空白・ラベル部分をクリックした場合、現在 TextBox にフォーカスがあれば確実に外す
        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox)
        {
            FocusSink.Focus(FocusState.Programmatic);
        }
    }

    private void OnDraggableElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement ui)
            DragCursorHelper.AttachGrabCursor(ui);
    }

    private void OnHorizontalResizeSplitterLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement ui)
            DragCursorHelper.AttachResizeCursor(ui, isHorizontal: true);
    }

    private void OnVerticalResizeSplitterLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement ui)
            DragCursorHelper.AttachResizeCursor(ui, isHorizontal: false);
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (CmbLanguage.SelectedItem is ComboBoxItem item && item.Tag is string lang)
            ViewModel.SelectedLanguage = lang;
    }

    private async void OnProfileCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SubscriptionProfile profile })
            await ViewModel.ActivateProfileAsync(profile, forceDownload: false);
    }

    private void OnProfileMenuOpening(object sender, object e)
    {
        if (sender is not MenuFlyout flyout) return;
        var loc = ViewModel.Loc;
        foreach (var item in flyout.Items.OfType<MenuFlyoutItem>())
        {
            if (item.Tag?.ToString() == "UPDATE")
                item.Text = loc.Get("Btn_Update");
            else if (item.Tag?.ToString() == "DELETE")
                item.Text = loc.Get("Btn_Delete");
        }
    }

    private async void OnProfileMenuUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SubscriptionProfile profile })
            await ViewModel.ActivateProfileAsync(profile, forceDownload: true);
    }

    private sealed class ProfileSpinState
    {
        public required SubscriptionProfile Profile { get; init; }
        public required Microsoft.UI.Xaml.Media.Animation.Storyboard Storyboard { get; init; }
        public required System.ComponentModel.PropertyChangedEventHandler Handler { get; init; }
    }

    private readonly Dictionary<Button, ProfileSpinState> _profileSpinStates = [];

    private void OnProfileUpdateButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
            AttachProfileSpin(btn, btn.DataContext as SubscriptionProfile);
    }

    private void OnProfileUpdateButtonUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
            DetachProfileSpin(btn);
    }

    private void OnProfileUpdateButtonDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Button btn)
            AttachProfileSpin(btn, args.NewValue as SubscriptionProfile);
    }

    private void AttachProfileSpin(Button btn, SubscriptionProfile? profile)
    {
        DetachProfileSpin(btn);
        if (profile is null || btn.Content is not FrameworkElement icon) return;
        if (icon.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform();
            icon.RenderTransform = rotate;
        }
        icon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

        var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = new Duration(TimeSpan.FromMilliseconds(900)),
            RepeatBehavior = Microsoft.UI.Xaml.Media.Animation.RepeatBehavior.Forever
        };
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, rotate);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "Angle");
        storyboard.Children.Add(anim);

        void ApplySpin()
        {
            if (profile.IsUpdating)
            {
                storyboard.Begin();
            }
            else
            {
                storyboard.Stop();
                rotate.Angle = 0;
            }
        }

        void handler(object? _, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SubscriptionProfile.IsUpdating))
                DispatcherQueue.TryEnqueue(ApplySpin);
        }

        profile.PropertyChanged += handler;
        _profileSpinStates[btn] = new ProfileSpinState
        {
            Profile = profile,
            Storyboard = storyboard,
            Handler = handler
        };

        ApplySpin();
    }

    private void DetachProfileSpin(Button btn)
    {
        if (!_profileSpinStates.Remove(btn, out var state)) return;
        state.Profile.PropertyChanged -= state.Handler;
        state.Storyboard.Stop();
    }

    private void OnProfileMenuDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SubscriptionProfile profile })
            ViewModel.DeleteProfile(profile);
    }

    private void OnTargetUrlKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.CanStartTest)
            _ = ViewModel.StartMeasurementAsync();
    }

    private void OnClearNodeFilterClick(object sender, RoutedEventArgs e) => ViewModel.NodeFilterText = "";
    private void OnClearNodeExcludeClick(object sender, RoutedEventArgs e) => ViewModel.NodeExcludeText = "";

    private void OnTelegramDcPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
        {
            ViewModel.TargetUrlInput = url;
            ViewModel.SaveCurrentSettings();
        }
    }

    private void OnExcludeTokenToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string token }) return;
        var tokens = ViewModel.NodeExcludeText
            .Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        int existingIdx = tokens.FindIndex(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
            tokens.RemoveAt(existingIdx);
        else
            tokens.Add(token);

        ViewModel.NodeExcludeText = string.Join(" ", tokens);
    }

    private void OnRegionButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string regionKey } btn) return;
        if (btn.Content is StackPanel) return;

        var flagSrc = FlagIconHelper.GetFlagSourceForRegion(regionKey);
        if (flagSrc is null) return;

        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Image
        {
            Source = flagSrc,
            Width = 15,
            Height = 10,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        sp.Children.Add(new TextBlock
        {
            Text = regionKey,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });
        btn.Content = sp;
    }

    private void OnRegionToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string regionKey })
            ViewModel.ToggleRegionNodes(regionKey);
    }

    private void OnNodeCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideCheckBox(e.OriginalSource as DependencyObject)) return;
        if (sender is FrameworkElement { DataContext: NodeItem node })
        {
            node.IsSelected = !node.IsSelected;
            ViewModel.SyncNodeSelection(node.Name, node.IsSelected);
        }
    }

    private void OnNodeCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: NodeItem node })
            ViewModel.SyncNodeSelection(node.Name, node.IsSelected);
    }

    private void OnResultRowCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: MeasureResult row }) return;

        bool target = row.IsSelected;
        var selectedRows = LeftResultListView.SelectedItems
            .OfType<MeasureResult>()
            .Where(r => r.IsPrimaryRow)
            .ToList();

        if (selectedRows.Count > 1 && selectedRows.Contains(row))
        {
            foreach (var r in selectedRows)
            {
                r.IsSelected = target;
                ViewModel.SyncNodeSelection(r.Node, target);
            }
        }
        else
        {
            ViewModel.SyncNodeSelection(row.Node, target);
        }

        UpdateLeftResultSelectAllHeaderCheck();
    }

    private void OnLeftResultSelectAllHeaderClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleResultRowsSelection(ViewModel.LeftVisibleResults);
        UpdateLeftResultSelectAllHeaderCheck();
    }

    private void UpdateLeftResultSelectAllHeaderCheck()
    {
        var primaryRows = ViewModel.LeftVisibleResults.Where(r => r.IsPrimaryRow).ToList();
        int selectedCount = primaryRows.Count(r => r.IsSelected);
        ChkLeftResultSelectAll.IsChecked = selectedCount == 0
            ? false
            : selectedCount == primaryRows.Count
                ? true
                : null;
    }

    private sealed class RouterComboSubscription
    {
        public required RouterProxyGroupItem Group { get; init; }
        public required System.ComponentModel.PropertyChangedEventHandler Handler { get; init; }
    }

    private readonly Dictionary<ComboBox, RouterComboSubscription> _routerComboSubscriptions = [];

    private void OnRouterGroupComboLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            AttachRouterComboSubscription(combo, combo.DataContext as RouterProxyGroupItem);
            SyncRouterComboSelection(combo);
        }
    }

    private void OnRouterGroupComboUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox combo)
            DetachRouterComboSubscription(combo);
    }

    private void OnRouterGroupComboDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is ComboBox combo)
        {
            AttachRouterComboSubscription(combo, args.NewValue as RouterProxyGroupItem);
            SyncRouterComboSelection(combo);
        }
    }

    private void AttachRouterComboSubscription(ComboBox combo, RouterProxyGroupItem? group)
    {
        DetachRouterComboSubscription(combo);
        if (group is null) return;

        void handler(object? _, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(RouterProxyGroupItem.CurrentNode))
            {
                DispatcherQueue.TryEnqueue(() => SyncRouterComboSelection(combo));
            }
        }

        group.PropertyChanged += handler;
        _routerComboSubscriptions[combo] = new RouterComboSubscription
        {
            Group = group,
            Handler = handler
        };
    }

    private void DetachRouterComboSubscription(ComboBox combo)
    {
        if (_routerComboSubscriptions.Remove(combo, out var sub))
            sub.Group.PropertyChanged -= sub.Handler;
    }

    private void OnRouterGroupComboDropDownOpened(object sender, object e)
    {
        if (sender is not ComboBox combo || combo.XamlRoot is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(combo.XamlRoot))
            {
                if (popup.Child is null) continue;
                ApplyScrollBarThumbMinHeight(popup.Child, 60);
            }
        });
    }

    private static void ApplyScrollBarThumbMinHeight(DependencyObject root, double minHeight)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Microsoft.UI.Xaml.Controls.Primitives.Thumb thumb
                && thumb.Name is "VerticalThumb" or "VerticalPanningThumb")
            {
                thumb.MinHeight = minHeight;
                continue;
            }
            ApplyScrollBarThumbMinHeight(child, minHeight);
        }
    }

    private static readonly SolidColorBrush FlagTextForeground = new(Windows.UI.Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
    private readonly HashSet<StackPanel> _activeNodeFlagPanels = [];
    private int _pendingNodeFlagUiRefresh;

    private void OnFlagTextPanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
        {
            _activeNodeFlagPanels.Add(panel);
            PopulateFlagTextPanel(panel, panel.DataContext as string);
        }
    }

    private void OnFlagTextPanelUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
            _activeNodeFlagPanels.Remove(panel);
    }

    private void OnFlagTextPanelDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is StackPanel panel)
            PopulateFlagTextPanel(panel, args.NewValue as string);
    }

    private static void PopulateFlagTextPanel(StackPanel panel, string? text)
        => FlagIconHelper.PopulateNodeWithFlag(panel, text, FlagTextForeground, flagWidth: 16, flagHeight: 11, flagRightMargin: 4);

    private void OnGlobalNodeRegionChanged(string _, string __)
    {
        if (System.Threading.Interlocked.Exchange(ref _pendingNodeFlagUiRefresh, 1) != 0)
            return;

        DispatcherQueue.TryEnqueue(() =>
        {
            System.Threading.Interlocked.Exchange(ref _pendingNodeFlagUiRefresh, 0);

            foreach (var panel in _activeNodeFlagPanels)
                PopulateFlagTextPanel(panel, panel.DataContext as string);

            foreach (var (rtb, sub) in _logTextSubscriptions)
                PopulateLogRichTextBlock(rtb, sub.Item.Text);
        });
    }

    private void SyncRouterComboSelection(ComboBox? combo)
    {
        if (combo is null || combo.DataContext is not RouterProxyGroupItem group) return;
        bool prev = _suppressRouterComboEvents;
        _suppressRouterComboEvents = true;
        try
        {
            if (!ReferenceEquals(combo.ItemsSource, group.AllNodes))
                combo.ItemsSource = group.AllNodes;
            var match = group.AllNodes.FirstOrDefault(n => string.Equals(n, group.CurrentNode, StringComparison.Ordinal));
            if (match is not null && !Equals(combo.SelectedItem, match))
                combo.SelectedItem = match;
        }
        finally
        {
            _suppressRouterComboEvents = prev;
        }
    }

    private async void OnRouterGroupNodeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.IsLoadingRouterGroups || _suppressRouterComboEvents) return;
        if (sender is ComboBox { DataContext: RouterProxyGroupItem group, SelectedItem: string selectedNode }
            && !string.Equals(group.CurrentNode, selectedNode, StringComparison.Ordinal))
        {
            await ViewModel.SwitchRouterGroupNodeAsync(group, selectedNode);
        }
    }

    private bool _isRouterSecondaryButtonsWrapped;

    private void OnRouterToolbarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0) return;

        // 1行表示に必要な合計幅を計算（各要素の現在幅 + ボタン間隔 + 最小中央余白）
        double primaryW = PanelRouterPrimaryButtons.ActualWidth > 0 ? PanelRouterPrimaryButtons.ActualWidth : PanelRouterPrimaryButtons.DesiredSize.Width;
        double secondaryW = PanelRouterSecondaryButtons.ActualWidth > 0 ? PanelRouterSecondaryButtons.ActualWidth : PanelRouterSecondaryButtons.DesiredSize.Width;
        double endpointW = PanelRouterEndpoint.ActualWidth > 0 ? PanelRouterEndpoint.ActualWidth : PanelRouterEndpoint.DesiredSize.Width;

        // 折り返し切替時のちらつき防止にわずかなヒステリシスを持たせる
        double neededWidth = primaryW + secondaryW + endpointW + 16;
        bool shouldWrap = _isRouterSecondaryButtonsWrapped
            ? e.NewSize.Width < neededWidth + 8
            : e.NewSize.Width < neededWidth;

        if (shouldWrap == _isRouterSecondaryButtonsWrapped) return;
        _isRouterSecondaryButtonsWrapped = shouldWrap;

        if (shouldWrap)
        {
            Grid.SetRow(PanelRouterSecondaryButtons, 1);
            Grid.SetColumn(PanelRouterSecondaryButtons, 0);
            Grid.SetColumnSpan(PanelRouterSecondaryButtons, 4);
            PanelRouterSecondaryButtons.Margin = new Thickness(0, 6, 0, 0);
        }
        else
        {
            Grid.SetRow(PanelRouterSecondaryButtons, 0);
            Grid.SetColumn(PanelRouterSecondaryButtons, 1);
            Grid.SetColumnSpan(PanelRouterSecondaryButtons, 1);
            PanelRouterSecondaryButtons.Margin = new Thickness(5, 0, 0, 0);
        }
    }

    private void OnRemoveRouterGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RouterProxyGroupItem group })
        {
            ViewModel.RouterGroups.Remove(group);
            ViewModel.SaveCurrentSettings();
        }
    }

    private async Task<bool> EnsureSshConfigAsync()
    {
        if (RouterSshService.LoadSavedConfig() is not null)
            return true;

        if (RootGrid.XamlRoot is null)
            return false;

        var config = await AppDialogs.ShowSshSetupDialogAsync(RootGrid.XamlRoot);
        if (config is null)
            return false;

        await RouterSshService.SaveConfigAsync(config);
        return true;
    }

    private async void OnEditRouterYamlClick(object sender, RoutedEventArgs e)
    {
        var loc = ViewModel.Loc;
        if (string.IsNullOrWhiteSpace(ViewModel.RouterApiUrl))
        {
            if (ViewModel.ShowInfoDialogAsync is not null)
                await ViewModel.ShowInfoDialogAsync(loc.Get("Title_Warning"), loc.Get("Dlg_MissingRouterUrl"));
            return;
        }

        try
        {
            if (!await EnsureSshConfigAsync())
                return;

            ViewModel.RouterStatusText = loc.Get("Status_RouterSshFetching");
            await _sshService.OpenRemoteFileInDefaultEditorAsync(
                ViewModel.RouterApiUrl,
                RouterSshService.DefaultRemoteYamlPath,
                onSynced: detail => DispatcherQueue.TryEnqueue(() =>
                {
                    string msg = $"{loc.Get("Status_RouterSshSynced")}: {detail}";
                    ViewModel.RouterStatusText = msg;
                    ViewModel.AppendLog($"[SSH] {msg}");
                }),
                onSyncError: err => DispatcherQueue.TryEnqueue(() =>
                {
                    ViewModel.RouterStatusText = loc.Format("Status_RouterSshErrFmt", err);
                    ViewModel.AppendLog($"[SSH] {err}");
                }));
            ViewModel.RouterStatusText = loc.Get("Status_RouterSshOpened");
            ViewModel.AppendLog($"[SSH] {loc.Get("Status_RouterSshOpened")}");
        }
        catch (Exception ex)
        {
            ViewModel.RouterStatusText = loc.Format("Status_RouterSshErrFmt", ex.Message);
            ViewModel.AppendLog($"[SSH] {ex.Message}");
        }
    }

    private void OnOpenRulesetDialogClick(object sender, RoutedEventArgs e)
    {
        if (_rulesetDialog is not null && !_rulesetDialog.IsClosed)
        {
            _rulesetDialog.Show();
            return;
        }

        _rulesetDialog = new RulesetDialog(
            ViewModel.RouterService,
            _sshService,
            () => ViewModel.RouterApiUrl,
            () => ViewModel.RouterSecret,
            () => ToolDownloadService.ResolveMihomoPath(ViewModel.Settings),
            ownerWindow: this,
            settings: ViewModel.Settings,
            saveSettings: () => ViewModel.SaveCurrentSettings(),
            scheduler: RulesetSchedulerService);
        _rulesetDialog.Show();
    }

    private async void OnResetMc2Click(object sender, RoutedEventArgs e)
    {
        var loc = ViewModel.Loc;
        if (string.IsNullOrWhiteSpace(ViewModel.RouterApiUrl))
        {
            if (ViewModel.ShowInfoDialogAsync is not null)
                await ViewModel.ShowInfoDialogAsync(loc.Get("Title_Warning"), loc.Get("Dlg_MissingRouterUrl"));
            return;
        }

        if (ViewModel.ShowConfirmDialogAsync is not null)
        {
            bool ok = await ViewModel.ShowConfirmDialogAsync(loc.Get("Title_Confirm"), loc.Get("Dlg_ConfirmRestartMc2"));
            if (!ok) return;
        }

        try
        {
            if (!await EnsureSshConfigAsync())
                return;

            ViewModel.RouterStatusText = loc.Get("Status_RouterMc2Restarting");
            ViewModel.AppendLog($"[SSH] {loc.Get("Status_RouterMc2Restarting")}");
            await _sshService.RestartMagicCatling2Async(
                ViewModel.RouterApiUrl,
                onLogLine: line => DispatcherQueue.TryEnqueue(() => ViewModel.AppendLog($"[SSH] {line}")));
            ViewModel.RouterStatusText = loc.Get("Status_RouterMc2Restarted");
            ViewModel.AppendLog($"[SSH] {loc.Get("Status_RouterMc2Restarted")}");
            await Task.Delay(2500);
            await ViewModel.RefreshRouterGroupsAsync();
        }
        catch (Exception ex)
        {
            ViewModel.RouterStatusText = loc.Format("Status_RouterMc2RestartErrFmt", ex.Message);
            ViewModel.AppendLog($"[SSH] {ex.Message}");
        }
    }

    // MC2 ノードグループ用 GPU Composition ドラッグ並び替え状態
    private uint? _rgDragPointerId;
    private Border? _rgDragCard;
    private ListViewItem? _rgDragContainer;
    private int _rgDragStartIndex = -1;
    private int _rgDragTargetIndex = -1;
    private double _rgDragStartY;
    private double _rgDragItemStride = 44;
    private bool _rgIsDragging;
    private bool _rgIsAnimatingDrop;

    private static readonly SolidColorBrush RgCardNormalBg = new(Color.FromArgb(255, 0x25, 0x25, 0x26));
    private static readonly SolidColorBrush RgCardNormalBorder = new(Color.FromArgb(255, 0x3F, 0x3F, 0x46));
    private static readonly SolidColorBrush RgCardDraggingBg = new(Color.FromArgb(255, 0x2C, 0x2F, 0x38));
    private static readonly SolidColorBrush RgCardDraggingBorder = new(Color.FromArgb(255, 0x37, 0x94, 0xFF));

    private static bool IsInsideRouterInteractiveControl(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is ComboBox or Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnRouterGroupCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_rgIsAnimatingDrop || ViewModel.RouterGroups.Count <= 1) return;
        if (sender is not Border { DataContext: RouterProxyGroupItem group } card) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        if (IsInsideRouterInteractiveControl(e.OriginalSource as DependencyObject)) return;

        int idx = ViewModel.RouterGroups.IndexOf(group);
        if (idx < 0) return;
        if (RouterGroupsListView.ContainerFromIndex(idx) is not ListViewItem container) return;

        _rgDragPointerId = e.Pointer.PointerId;
        _rgDragCard = card;
        _rgDragContainer = container;
        _rgDragStartIndex = idx;
        _rgDragTargetIndex = idx;
        _rgDragStartY = e.GetCurrentPoint(RouterGroupsListView).Position.Y;
        _rgDragItemStride = container.ActualHeight > 10 ? container.ActualHeight : 44;
        _rgIsDragging = false;

        card.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnRouterGroupCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_rgDragPointerId != e.Pointer.PointerId || _rgDragContainer is null || _rgDragCard is null)
            return;

        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            FinishRouterGroupDrag(e.Pointer);
            return;
        }

        double currentY = e.GetCurrentPoint(RouterGroupsListView).Position.Y;
        double deltaY = currentY - _rgDragStartY;

        if (!_rgIsDragging)
        {
            if (Math.Abs(deltaY) < 4) return;
            BeginRouterGroupDragVisuals();
        }

        int count = ViewModel.RouterGroups.Count;
        double minDelta = -_rgDragStartIndex * _rgDragItemStride - 8;
        double maxDelta = (count - 1 - _rgDragStartIndex) * _rgDragItemStride + 8;
        float clampedDelta = (float)Math.Clamp(deltaY, minDelta, maxDelta);

        // ドラッグ中カードは Composition Translation.Y で遅延ゼロ・120fps 追従
        var dragVisual = ElementCompositionPreview.GetElementVisual(_rgDragContainer);
        dragVisual.StopAnimation("Translation.Y");
        dragVisual.Properties.InsertVector3("Translation", new Vector3(0f, clampedDelta, 0f));

        int newTarget = Math.Clamp(_rgDragStartIndex + (int)Math.Round(deltaY / _rgDragItemStride), 0, count - 1);
        if (newTarget != _rgDragTargetIndex)
        {
            _rgDragTargetIndex = newTarget;
            AnimateOtherRouterGroupContainers(newTarget);
        }

        e.Handled = true;
    }

    private void BeginRouterGroupDragVisuals()
    {
        _rgIsDragging = true;
        if (_rgDragContainer is null || _rgDragCard is null) return;

        int count = ViewModel.RouterGroups.Count;
        for (int i = 0; i < count; i++)
        {
            if (RouterGroupsListView.ContainerFromIndex(i) is ListViewItem item)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(item, true);
                var v = ElementCompositionPreview.GetElementVisual(item);
                v.StopAnimation("Translation");
                v.StopAnimation("Translation.Y");
                v.StopAnimation("Scale");
                v.Properties.InsertVector3("Translation", Vector3.Zero);
                v.Scale = Vector3.One;
                Canvas.SetZIndex(item, i == _rgDragStartIndex ? 100 : 0);
            }
        }

        _rgDragCard.Background = RgCardDraggingBg;
        _rgDragCard.BorderBrush = RgCardDraggingBorder;

        var dragVisual = ElementCompositionPreview.GetElementVisual(_rgDragContainer);
        dragVisual.CenterPoint = new Vector3((float)_rgDragContainer.ActualWidth / 2f, (float)_rgDragContainer.ActualHeight / 2f, 0f);
        var compositor = dragVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.016f, 1.016f, 1.0f), ease);
        scaleAnim.Duration = TimeSpan.FromMilliseconds(150);
        dragVisual.StartAnimation("Scale", scaleAnim);
    }

    private void AnimateOtherRouterGroupContainers(int targetIndex)
    {
        int count = ViewModel.RouterGroups.Count;
        float stride = (float)_rgDragItemStride;

        for (int i = 0; i < count; i++)
        {
            if (i == _rgDragStartIndex) continue;
            if (RouterGroupsListView.ContainerFromIndex(i) is not ListViewItem item) continue;

            float targetY = 0f;
            if (_rgDragStartIndex < targetIndex && i > _rgDragStartIndex && i <= targetIndex)
                targetY = -stride;
            else if (_rgDragStartIndex > targetIndex && i >= targetIndex && i < _rgDragStartIndex)
                targetY = stride;

            var visual = ElementCompositionPreview.GetElementVisual(item);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, targetY, ease);
            anim.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Translation.Y", anim);
        }
    }

    private void OnRouterGroupCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_rgDragPointerId == e.Pointer.PointerId)
        {
            FinishRouterGroupDrag(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnRouterGroupCardPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_rgDragPointerId == e.Pointer.PointerId)
            FinishRouterGroupDrag(null);
    }

    private void ResetAllRouterGroupVisuals()
    {
        int count = ViewModel.RouterGroups.Count;
        for (int i = 0; i < count; i++)
        {
            if (RouterGroupsListView.ContainerFromIndex(i) is ListViewItem item)
            {
                var v = ElementCompositionPreview.GetElementVisual(item);
                v.StopAnimation("Translation");
                v.StopAnimation("Translation.Y");
                v.StopAnimation("Scale");
                v.Properties.InsertVector3("Translation", Vector3.Zero);
                v.Scale = Vector3.One;
                Canvas.SetZIndex(item, 0);
            }
        }
    }

    private void FinishRouterGroupDrag(Pointer? pointer)
    {
        var card = _rgDragCard;
        var container = _rgDragContainer;
        var draggedGroup = card?.DataContext as RouterProxyGroupItem;
        int startIdx = _rgDragStartIndex;
        int targetIdx = _rgDragTargetIndex;
        bool wasDragging = _rgIsDragging;
        float stride = (float)_rgDragItemStride;

        if (card is not null && pointer is not null)
            card.ReleasePointerCapture(pointer);

        _rgDragPointerId = null;
        _rgDragCard = null;
        _rgDragContainer = null;
        _rgDragStartIndex = -1;
        _rgDragTargetIndex = -1;
        _rgIsDragging = false;

        if (!wasDragging || container is null || card is null)
            return;

        _rgIsAnimatingDrop = true;

        var dragVisual = ElementCompositionPreview.GetElementVisual(container);
        var compositor = dragVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
        float finalY = (targetIdx - startIdx) * stride;

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var settleAnim = compositor.CreateScalarKeyFrameAnimation();
        settleAnim.InsertKeyFrame(1.0f, finalY, ease);
        settleAnim.Duration = TimeSpan.FromMilliseconds(150);
        dragVisual.StartAnimation("Translation.Y", settleAnim);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);
        scaleAnim.Duration = TimeSpan.FromMilliseconds(150);
        dragVisual.StartAnimation("Scale", scaleAnim);

        batch.Completed += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                card.Background = RgCardNormalBg;
                card.BorderBrush = RgCardNormalBorder;

                ResetAllRouterGroupVisuals();

                if (draggedGroup is not null && targetIdx >= 0 && targetIdx < ViewModel.RouterGroups.Count)
                {
                    int actualStartIdx = ViewModel.RouterGroups.IndexOf(draggedGroup);
                    if (actualStartIdx >= 0 && actualStartIdx != targetIdx)
                    {
                        ViewModel.RouterGroups.RemoveAt(actualStartIdx);
                        ViewModel.RouterGroups.Insert(targetIdx, draggedGroup);
                        RouterGroupsListView.UpdateLayout();
                        ResetAllRouterGroupVisuals();
                        ViewModel.SaveCurrentSettings();
                    }
                }

                _rgIsAnimatingDrop = false;
            });
        };
        batch.End();
    }

    private void OnToggleAdvancedSettingsClick(object sender, RoutedEventArgs e)
    {
        bool expanded = BtnToggleAdvancedSettings.IsChecked == true;
        BtnToggleAdvancedSettings.Content = expanded ? "<<" : ">>";
        AdvancedSettingsBar.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnIpModeRadioChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (sender is RadioButton { Tag: string mode })
            ViewModel.MeasureIpMode = mode;
    }

    // 結果フィルタバー操作
    private void OnLeftResultFilterTextChanged(object sender, TextChangedEventArgs e) => ViewModel.ScheduleResultFilter(0, immediate: false);
    private void OnRightResultFilterTextChanged(object sender, TextChangedEventArgs e) => ViewModel.ScheduleResultFilter(1, immediate: false);

    private void OnLeftResultFilterKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            ViewModel.ScheduleResultFilter(0, immediate: true);
        }
    }

    private void OnLeftResultMetricComboChanged(object sender, SelectionChangedEventArgs e) => ViewModel.ScheduleResultFilter(0, immediate: true);

    private void OnClearLeftResultFilterClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveLeftTab is null) return;
        ViewModel.ActiveLeftTab.FilterText = "";
        ViewModel.ScheduleResultFilter(0, immediate: true);
    }

    private void OnClearLeftResultExcludeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveLeftTab is null) return;
        ViewModel.ActiveLeftTab.ExcludeText = "";
        ViewModel.ScheduleResultFilter(0, immediate: true);
    }

    private void OnClearLeftResultSpeedClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveLeftTab is null) return;
        ViewModel.ActiveLeftTab.SpeedFilterMin = "";
        ViewModel.ScheduleResultFilter(0, immediate: true);
    }

    private void OnClearLeftResultLatencyClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveLeftTab is null) return;
        ViewModel.ActiveLeftTab.LatencyFilterMax = "";
        ViewModel.ScheduleResultFilter(0, immediate: true);
    }

    private void OnLeftResultColumnHeaderTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string colKey })
        {
            ViewModel.CycleResultSort(0, colKey);
            UpdateLeftResultColumnHeaders();
        }
    }

    // 結果タブ操作（クリック・中クリック・右クリックメニュー・D&D移動・◁▷スクロール）
    private const double ResultTabScrollStep = 180.0;

    private static void UpdateTabScrollButtons(ScrollViewer sv, Panel buttonPanel, Button btnLeft, Button btnRight)
    {
        bool overflow = sv.ScrollableWidth > 1.0;
        buttonPanel.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        if (overflow)
        {
            btnLeft.IsEnabled = sv.HorizontalOffset > 0.5;
            btnRight.IsEnabled = sv.HorizontalOffset < sv.ScrollableWidth - 0.5;
        }
    }

    private void OnLeftTabsScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        => UpdateTabScrollButtons(LeftTabsScrollViewer, PanelLeftTabScrollButtons, BtnLeftTabsScrollLeft, BtnLeftTabsScrollRight);

    private void OnLeftTabsScrollSizeChanged(object sender, SizeChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => UpdateTabScrollButtons(LeftTabsScrollViewer, PanelLeftTabScrollButtons, BtnLeftTabsScrollLeft, BtnLeftTabsScrollRight));

    private void OnRightTabsScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        => UpdateTabScrollButtons(RightTabsScrollViewer, PanelRightTabScrollButtons, BtnRightTabsScrollLeft, BtnRightTabsScrollRight);

    private void OnRightTabsScrollSizeChanged(object sender, SizeChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() => UpdateTabScrollButtons(RightTabsScrollViewer, PanelRightTabScrollButtons, BtnRightTabsScrollLeft, BtnRightTabsScrollRight));

    private void OnLeftTabsScrollLeftClick(object sender, RoutedEventArgs e)
        => LeftTabsScrollViewer.ChangeView(Math.Max(0, LeftTabsScrollViewer.HorizontalOffset - ResultTabScrollStep), null, null);

    private void OnLeftTabsScrollRightClick(object sender, RoutedEventArgs e)
        => LeftTabsScrollViewer.ChangeView(Math.Min(LeftTabsScrollViewer.ScrollableWidth, LeftTabsScrollViewer.HorizontalOffset + ResultTabScrollStep), null, null);

    private void OnRightTabsScrollLeftClick(object sender, RoutedEventArgs e)
        => RightTabsScrollViewer.ChangeView(Math.Max(0, RightTabsScrollViewer.HorizontalOffset - ResultTabScrollStep), null, null);

    private void OnRightTabsScrollRightClick(object sender, RoutedEventArgs e)
        => RightTabsScrollViewer.ChangeView(Math.Min(RightTabsScrollViewer.ScrollableWidth, RightTabsScrollViewer.HorizontalOffset + ResultTabScrollStep), null, null);

    private void OnResultTabsPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.ScrollableWidth <= 1.0) return;
        int delta = e.GetCurrentPoint(sv).Properties.MouseWheelDelta;
        if (delta == 0) return;
        double target = Math.Clamp(sv.HorizontalOffset - (delta > 0 ? ResultTabScrollStep : -ResultTabScrollStep), 0, sv.ScrollableWidth);
        sv.ChangeView(target, null, null);
        e.Handled = true;
    }

    private void OnLeftResultTabTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultTabItem tab })
            ViewModel.ActiveLeftTab = tab;
    }

    private void OnRightResultTabTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultTabItem tab })
            ViewModel.ActiveRightTab = tab;
    }

    private async void OnResultTabPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultTabItem tab }
            && e.GetCurrentPoint(null).Properties.IsMiddleButtonPressed)
        {
            e.Handled = true;
            await ViewModel.CloseResultTabAsync(tab);
        }
    }

    private void OnResultTabMenuOpening(object sender, object e)
    {
        if (sender is not MenuFlyout flyout || flyout.Target is not FrameworkElement { DataContext: ResultTabItem tab })
            return;

        var loc = ViewModel.Loc;
        var list = tab.PaneIndex == 1 ? ViewModel.RightTabs : ViewModel.LeftTabs;
        int idx = list.IndexOf(tab);

        foreach (var item in flyout.Items.OfType<MenuFlyoutItem>())
        {
            switch (item.Tag?.ToString())
            {
                case "CLOSE":
                    item.Text = loc.Get("Menu_TabClose");
                    item.IsEnabled = !tab.IsRunning;
                    break;
                case "CLOSE_OTHERS":
                    item.Text = loc.Get("Menu_TabCloseOthers");
                    item.IsEnabled = list.Count > 1;
                    break;
                case "CLOSE_RIGHT":
                    item.Text = loc.Get("Menu_TabCloseToRight");
                    item.IsEnabled = idx >= 0 && idx < list.Count - 1;
                    break;
                case "CLOSE_ALL":
                    item.Text = loc.Get("Menu_TabCloseAll");
                    item.IsEnabled = list.Any(t => !t.IsRunning);
                    break;
                case "MOVE_PANE":
                    item.Text = loc.Get("Btn_Split") + " ⇄";
                    break;
            }
        }
    }

    private async void OnResultTabMenuActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string action, DataContext: ResultTabItem tab }) return;
        var list = tab.PaneIndex == 1 ? ViewModel.RightTabs : ViewModel.LeftTabs;

        switch (action)
        {
            case "CLOSE":
                await ViewModel.CloseResultTabAsync(tab);
                break;
            case "CLOSE_OTHERS":
                await ViewModel.CloseMultipleResultTabsAsync([.. list.Where(t => !ReferenceEquals(t, tab))], tab);
                break;
            case "CLOSE_RIGHT":
                int idx = list.IndexOf(tab);
                if (idx >= 0 && idx < list.Count - 1)
                    await ViewModel.CloseMultipleResultTabsAsync([.. list.Skip(idx + 1)], tab);
                break;
            case "CLOSE_ALL":
                await ViewModel.CloseMultipleResultTabsAsync([.. list], tab);
                break;
            case "MOVE_PANE":
                ViewModel.MoveTabToOtherPane(tab);
                break;
        }
    }

    private void OnResultTabDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ResultTabItem tab })
        {
            _draggingResultTab = tab;
            args.Data.RequestedOperation = DataPackageOperation.Move;
        }
    }

    private void OnResultTabDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Move;
    }

    private void OnResultTabDrop(object sender, DragEventArgs e)
    {
        if (_draggingResultTab is null || sender is not FrameworkElement { DataContext: ResultTabItem targetTab })
            return;

        var srcTab = _draggingResultTab;
        _draggingResultTab = null;
        if (ReferenceEquals(srcTab, targetTab)) return;

        if (srcTab.PaneIndex == targetTab.PaneIndex)
        {
            var list = srcTab.PaneIndex == 1 ? ViewModel.RightTabs : ViewModel.LeftTabs;
            int oldIdx = list.IndexOf(srcTab);
            int newIdx = list.IndexOf(targetTab);
            if (oldIdx >= 0 && newIdx >= 0 && oldIdx != newIdx)
            {
                list.Move(oldIdx, newIdx);
                ViewModel.SaveTabsSession();
            }
        }
        else
        {
            ViewModel.MoveTabToOtherPane(srcTab);
        }
    }

    private async void OnCloseLeftResultTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultTabItem tab })
            await ViewModel.CloseResultTabAsync(tab);
    }

    private async void OnCloseRightResultTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultTabItem tab })
            await ViewModel.CloseResultTabAsync(tab);
    }

    private void OnClearLeftTabResultsClick(object sender, RoutedEventArgs e)
    {
        var tab = ViewModel.ActiveLeftTab;
        if (tab is null || tab.IsRunning) return;
        tab.Results.Clear();
        tab.Summary = "";
        ViewModel.RefreshLeftVisibleResults();
        ViewModel.SaveTabsSession();
    }

    private async void OnSaveLeftResultsFileClick(object sender, RoutedEventArgs e)
    {
        var tab = ViewModel.ActiveLeftTab;
        if (tab is null || tab.Results.Count == 0) return;

        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Desktop };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        picker.SuggestedFileName = $"mc2checker_{DateTime.Now:yyyy-MM-dd}";
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSaveFileAsync();
        if (file is null) return;

        var data = new SavedResultFile
        {
            Title = tab.Title,
            TestModeTag = tab.TestModeTag,
            TargetUrl = tab.TargetUrl,
            Summary = tab.Summary,
            SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Results = [.. tab.Results]
        };

        if (StorageService.SaveResultFile(file.Path, data))
        {
            tab.IsSaved = true;
            ViewModel.StatusBarText = ViewModel.Loc.Format("Status_ResultSavedFmt", file.Name);
            ViewModel.AppendLog(ViewModel.Loc.Format("Log_ResultSavedFmt", file.Name, tab.Results.Count));
        }
    }

    private async void OnLoadResultsFileClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Desktop };
        picker.FileTypeFilter.Add(".json");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;

        foreach (var file in files)
        {
            var loaded = StorageService.LoadAndValidateResultFile(file.Path);
            if (loaded is null)
            {
                ViewModel.AppendLog(ViewModel.Loc.Format("Log_ResultLoadErrFmt", file.Name));
                continue;
            }

            var target = ViewModel.LeftTabs.FirstOrDefault(t => t.IsDefaultEmpty && !t.IsRunning);
            if (target is null)
            {
                target = new ResultTabItem { PaneIndex = 0 };
                ViewModel.LeftTabs.Add(target);
            }

            target.Title = string.IsNullOrWhiteSpace(loaded.Title) ? System.IO.Path.GetFileNameWithoutExtension(file.Name) : loaded.Title;
            target.TestModeTag = loaded.TestModeTag;
            target.TargetUrl = loaded.TargetUrl;
            target.Summary = loaded.Summary;
            target.IsDefaultEmpty = false;
            target.IsSaved = true;
            target.Results.Clear();
            foreach (var r in loaded.Results) target.Results.Add(r);

            ViewModel.ActiveLeftTab = target;
            ViewModel.StatusBarText = ViewModel.Loc.Format("Status_ResultLoadedFmt", file.Name, loaded.Results.Count);
            ViewModel.AppendLog(ViewModel.Loc.Format("Log_ResultLoadedFmt", file.Name, loaded.Results.Count));
        }
        ViewModel.SaveTabsSession();
    }

    private readonly GridLength[] _resultColumnWidths =
    [
        new(32),
        new(36),
        new(2.2, GridUnitType.Star),
        new(64),
        new(64),
        new(85),
        new(85),
        new(95),
        new(115),
        new(68),
        new(150),
        new(68),
        new(2.2, GridUnitType.Star)
    ];

    private int _lastRightClickedHeaderColIndex = 2;
    private bool _resultResizeHandlesAttached;
    private int _resDragColIndex = -1;
    private double _resDragStartX;
    private double _resDragStartWidth;
    private static readonly InputCursor ResizeWestEastCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

    private void AttachResultColumnResizeHandles()
    {
        if (_resultResizeHandlesAttached) return;
        _resultResizeHandlesAttached = true;

        int colCount = Math.Min(LeftResultHeaderGrid.ColumnDefinitions.Count, _resultColumnWidths.Length);
        for (int i = 1; i < colCount; i++)
        {
            int colIndex = i;
            var thumb = new Border
            {
                Width = 8,
                Background = new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 0, -4, 0)
            };
            Canvas.SetZIndex(thumb, 10);
            DragCursorHelper.SetCursor(thumb, ResizeWestEastCursor);

            thumb.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(thumb).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                _resDragColIndex = colIndex;
                _resDragStartX = e.GetCurrentPoint(LeftResultHeaderGrid).Position.X;
                _resDragStartWidth = LeftResultHeaderGrid.ColumnDefinitions[colIndex].ActualWidth;
                thumb.CapturePointer(e.Pointer);
            };
            thumb.PointerMoved += (_, e) =>
            {
                if (_resDragColIndex != colIndex) return;
                e.Handled = true;
                double curX = e.GetCurrentPoint(LeftResultHeaderGrid).Position.X;
                double minWidth = colIndex == 1 ? 32 : 46;
                double newWidth = Math.Clamp(_resDragStartWidth + (curX - _resDragStartX), minWidth, 1200);
                _resultColumnWidths[colIndex] = new GridLength(Math.Round(newWidth));
                ApplyResultColumnWidths();
            };
            void EndDrag(object _, PointerRoutedEventArgs e)
            {
                if (_resDragColIndex != colIndex) return;
                _resDragColIndex = -1;
                thumb.ReleasePointerCapture(e.Pointer);
                SaveResultColumnWidthsToSettings();
                ViewModel.SaveCurrentSettings();
            }
            thumb.PointerReleased += EndDrag;
            thumb.PointerCaptureLost += EndDrag;

            thumb.Tapped += (_, e) => e.Handled = true;

            Grid.SetColumn(thumb, colIndex);
            LeftResultHeaderGrid.Children.Add(thumb);
        }
    }

    private void OnResultHeaderRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        _lastRightClickedHeaderColIndex = 2;
        double x = e.GetPosition(LeftResultHeaderGrid).X;
        double acc = 0;
        for (int i = 0; i < LeftResultHeaderGrid.ColumnDefinitions.Count; i++)
        {
            acc += LeftResultHeaderGrid.ColumnDefinitions[i].ActualWidth;
            if (x <= acc)
            {
                _lastRightClickedHeaderColIndex = i;
                break;
            }
        }
    }

    private void OnResultHeaderMenuOpening(object sender, object e)
    {
        var loc = ViewModel.Loc;
        MenuResHeaderAutoFitCol.Text = loc.Get("Conn_Menu_AutoFitColumn");
        MenuResHeaderAutoFitAll.Text = loc.Get("Conn_Menu_AutoFitAllColumns");
        MenuResHeaderAutoFitCol.IsEnabled = _lastRightClickedHeaderColIndex >= 1;
    }

    private void OnResultHeaderAutoFitClick(object sender, RoutedEventArgs e)
    {
        if (_lastRightClickedHeaderColIndex < 1 || _lastRightClickedHeaderColIndex >= _resultColumnWidths.Length)
            return;

        AutoFitResultColumnCore(_lastRightClickedHeaderColIndex);
        ApplyResultColumnWidths();
        SaveResultColumnWidthsToSettings();
        ViewModel.SaveCurrentSettings();
    }

    private void OnResultHeaderAutoFitAllClick(object sender, RoutedEventArgs e)
    {
        for (int i = 1; i < _resultColumnWidths.Length; i++)
        {
            AutoFitResultColumnCore(i);
        }
        ApplyResultColumnWidths();
        SaveResultColumnWidthsToSettings();
        ViewModel.SaveCurrentSettings();
    }

    private void AutoFitResultColumnCore(int colIndex)
    {
        if (colIndex < 1 || colIndex >= _resultColumnWidths.Length) return;

        string headerText = LeftResultHeaderGrid.Children
            .OfType<TextBlock>()
            .FirstOrDefault(tb => Grid.GetColumn(tb) == colIndex)?.Text ?? string.Empty;

        double maxWidth = MeasureResultTextWidth(headerText) + 16;

        foreach (var row in ViewModel.LeftVisibleResults)
        {
            string val = GetResultColumnText(row, colIndex);
            if (string.IsNullOrEmpty(val)) continue;

            double w = MeasureResultTextWidth(val) + 14;
            if (colIndex == 2 && row.FlagVisibility == Visibility.Visible)
                w += 21; // 国旗 Image (16px) + 右マージン (5px)
            if (colIndex == 4 && row.RegionFlagVisibility == Visibility.Visible)
                w += 19; // 国旗 Image (15px) + Spacing (4px)
            if (colIndex == 1)
                w += 4; // 右寄せの Margin (0,0,4,0)

            if (w > maxWidth)
                maxWidth = w;
        }

        double minWidth = colIndex == 1 ? 32 : 46;
        _resultColumnWidths[colIndex] = new GridLength(Math.Clamp(Math.Ceiling(maxWidth), minWidth, 900));
    }

    private static string GetResultColumnText(MeasureResult row, int colIndex) => colIndex switch
    {
        1 => row.IndexText,
        2 => row.Node,
        3 => row.Status,
        4 => row.RegionCode,
        5 => row.AvgSpeedText,
        6 => row.PeakSpeedText,
        7 => row.TotalMbDisplay,
        8 => row.Ipv4,
        9 => row.Ipv4LatencyText,
        10 => row.Ipv6,
        11 => row.Ipv6LatencyText,
        12 => row.Detail,
        _ => string.Empty
    };

    private static double MeasureResultTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var tb = new TextBlock { Text = text, FontSize = 12 };
        tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return tb.DesiredSize.Width;
    }

    private void ApplyResultColumnWidths()
    {
        for (int i = 0; i < LeftResultHeaderGrid.ColumnDefinitions.Count && i < _resultColumnWidths.Length; i++)
        {
            LeftResultHeaderGrid.ColumnDefinitions[i].Width = _resultColumnWidths[i];
        }

        foreach (var item in ViewModel.LeftVisibleResults)
        {
            if (LeftResultListView.ContainerFromItem(item) is ListViewItem lvi
                && lvi.ContentTemplateRoot is Grid rowGrid)
            {
                ApplyRowColumnWidths(rowGrid);
            }
        }
    }

    private void ApplyRowColumnWidths(Grid rowGrid)
    {
        for (int i = 0; i < rowGrid.ColumnDefinitions.Count && i < _resultColumnWidths.Length; i++)
        {
            rowGrid.ColumnDefinitions[i].Width = _resultColumnWidths[i];
        }
    }

    private void OnResultListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.ItemContainer.ContentTemplateRoot is Grid rowGrid)
        {
            ApplyRowColumnWidths(rowGrid);
        }
    }

    private int _lastRightClickedResultColIndex = 2;
    private bool _isDragSelectingRows;
    private int _dragSelectAnchorIndex = -1;
    private int _dragSelectCurrentIndex = -1;

    private static bool IsInsideCheckBox(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is CheckBox) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnResultRowPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid { DataContext: MeasureResult row }) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        if (IsInsideCheckBox(e.OriginalSource as DependencyObject)) return;

        int idx = ViewModel.LeftVisibleResults.IndexOf(row);
        if (idx < 0) return;

        _isDragSelectingRows = true;
        _dragSelectAnchorIndex = idx;
        _dragSelectCurrentIndex = idx;
    }

    private void OnResultRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragSelectingRows) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            _isDragSelectingRows = false;
            return;
        }
        if (sender is not Grid { DataContext: MeasureResult row }) return;

        int idx = ViewModel.LeftVisibleResults.IndexOf(row);
        if (idx < 0 || idx == _dragSelectCurrentIndex) return;

        _dragSelectCurrentIndex = idx;
        int start = Math.Min(_dragSelectAnchorIndex, idx);
        int end = Math.Max(_dragSelectAnchorIndex, idx);

        LeftResultListView.SelectedItems.Clear();
        for (int i = start; i <= end; i++)
        {
            LeftResultListView.SelectedItems.Add(ViewModel.LeftVisibleResults[i]);
        }
    }

    private void OnResultRowPointerReleased(object sender, PointerRoutedEventArgs e)
        => EndResultDragSelection();

    private void OnResultListPointerReleased(object sender, PointerRoutedEventArgs e)
        => EndResultDragSelection();

    private void OnResultListPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => EndResultDragSelection();

    private void EndResultDragSelection()
    {
        _isDragSelectingRows = false;
        _dragSelectAnchorIndex = -1;
        _dragSelectCurrentIndex = -1;
    }

    private void OnResultRowRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        _lastRightClickedResultColIndex = 2;
        if (sender is not Grid grid) return;

        // 選択外の行を右クリックした場合は、その行へ選択を移す（複数選択内の行なら選択を維持）
        if (grid.DataContext is MeasureResult clickedRow
            && !LeftResultListView.SelectedItems.Contains(clickedRow))
        {
            LeftResultListView.SelectedItem = clickedRow;
        }

        double x = e.GetPosition(grid).X;
        double acc = 0;
        for (int i = 0; i < grid.ColumnDefinitions.Count; i++)
        {
            acc += grid.ColumnDefinitions[i].ActualWidth;
            if (x <= acc)
            {
                _lastRightClickedResultColIndex = i;
                break;
            }
        }
    }

    private void OnResultRowMenuOpening(object sender, object e)
    {
        if (sender is not MenuFlyout flyout || flyout.Target is not FrameworkElement { DataContext: MeasureResult row })
            return;

        flyout.Items.Clear();
        var loc = ViewModel.Loc;

        var groups = ViewModel.RouterGroups.Where(g => g.IsSelectable).Select(g => g.GroupName).ToList();
        if (groups.Count == 0)
            groups.AddRange(RouterApiService.DefaultDisplayGroupTargets);

        foreach (string groupName in groups)
        {
            var (icon, title) = RouterProxyGroupItem.SplitLeadingEmoji(groupName);
            string? flagCode = RouterProxyGroupItem.TryExtractFlagCode(icon);
            var flagSource = flagCode is not null
                ? FlagIconHelper.GetCachedFlagSource(flagCode)
                : null;

            var mi = new MenuFlyoutItem
            {
                Text = loc.Format("Menu_AssignToGroupFmt", title),
                Tag = groupName,
                DataContext = row
            };

            if (flagSource is not null)
            {
                mi.Icon = new ImageIcon
                {
                    Source = flagSource,
                    Width = 16,
                    Height = 12
                };
            }
            else if (!string.IsNullOrEmpty(icon))
            {
                mi.Icon = new FontIcon
                {
                    Glyph = icon,
                    FontFamily = new FontFamily("Segoe UI Emoji"),
                    FontSize = 14
                };
            }

            mi.Click += OnAssignRowToGroupClick;
            flyout.Items.Add(mi);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var copyItem = new MenuFlyoutItem
        {
            Text = loc.Get("Menu_Copy"),
            DataContext = row
        };
        copyItem.Click += OnCopyRowCellClick;
        flyout.Items.Add(copyItem);

        var copyAllItem = new MenuFlyoutItem
        {
            Text = loc.Get("Menu_CopyAll"),
            DataContext = row
        };
        copyAllItem.Click += OnCopyAllLeftRowsClick;
        flyout.Items.Add(copyAllItem);
    }

    private void OnCopyAllLeftRowsClick(object sender, RoutedEventArgs e)
    {
        var clickedRow = (sender as MenuFlyoutItem)?.DataContext as MeasureResult;
        var selectedRows = LeftResultListView.SelectedItems.OfType<MeasureResult>().ToList();

        List<MeasureResult> targets;
        if (selectedRows.Count > 0 && (clickedRow is null || selectedRows.Contains(clickedRow)))
        {
            targets = selectedRows;
        }
        else if (clickedRow is not null)
        {
            targets = [clickedRow];
        }
        else
        {
            return;
        }

        var lines = targets.Select(r =>
            string.Join('\t', r.IndexText, r.Node, r.Status, r.RegionCode, r.AvgSpeedText, r.PeakSpeedText,
                r.TotalMbDisplay, r.Ipv4, r.Ipv4LatencyText, r.Ipv6, r.Ipv6LatencyText, r.Detail));
        var dp = new DataPackage();
        dp.SetText(string.Join(Environment.NewLine, lines));
        Clipboard.SetContent(dp);
    }

    private async void OnAssignRowToGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string targetGroup, DataContext: MeasureResult row }) return;
        string nodeName = row.IsPrimaryRow
            ? row.Node
            : (ViewModel.ActiveLeftTab?.Results.FirstOrDefault(r => r.Index == row.Index && r.IsPrimaryRow)?.Node ?? row.Node);
        await ViewModel.AssignNodeToRouterGroupAsync(targetGroup, nodeName);
    }

    private void OnCopyRowCellClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { DataContext: MeasureResult row }) return;

        string text = _lastRightClickedResultColIndex switch
        {
            1 => row.IndexText,
            2 => row.Node,
            3 => row.Status,
            4 => row.RegionCode,
            5 => row.AvgSpeedText,
            6 => row.PeakSpeedText,
            7 => row.TotalMbDisplay,
            8 => row.Ipv4,
            9 => row.Ipv4LatencyText,
            10 => row.Ipv6,
            11 => row.Ipv6LatencyText,
            12 => row.Detail,
            _ => row.Node
        };

        var dp = new DataPackage();
        dp.SetText(text ?? "");
        Clipboard.SetContent(dp);
    }

    private async void OnClearLogClick(object sender, RoutedEventArgs e) => await ViewModel.ClearLogsWithConfirmAsync();

    private static readonly SolidColorBrush LogDefaultBrush = new(Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
    private static readonly SolidColorBrush LogTimestampBrush = new(Color.FromArgb(255, 0x85, 0x85, 0x85));
    private static readonly SolidColorBrush LogDeadGrayBrush = new(Color.FromArgb(255, 0x8E, 0x8E, 0x93));
    private static readonly SolidColorBrush LogCompleteGreenBrush = new(Color.FromArgb(255, 0x4E, 0xC9, 0xB0));
    private static readonly SolidColorBrush LogErrorRedBrush = new(Color.FromArgb(255, 0xF4, 0x47, 0x47));
    private static readonly SolidColorBrush LogWarnYellowBrush = new(Color.FromArgb(255, 0xFF, 0xD5, 0x4F));
    private static readonly SolidColorBrush LogInfoBlueBrush = new(Color.FromArgb(255, 0x4F, 0xC3, 0xF7));

    private static readonly FlagIconHelper.RichHighlightRule[] LogHighlightRules =
    [
        // 赤: エラー・取得失敗
        new("取得失敗", LogErrorRedBrush, true),
        new("エラー", LogErrorRedBrush, true),
        new("Error", LogErrorRedBrush, true),
        new("error", LogErrorRedBrush, true),
        new("错误", LogErrorRedBrush, true),
        new("获取失败", LogErrorRedBrush, true),

        // 緑: 成功・測定完了
        new("取得成功", LogCompleteGreenBrush, true),
        new("获取成功", LogCompleteGreenBrush, true),
        new("完了", LogCompleteGreenBrush, true),
        new("completed", LogCompleteGreenBrush, true),
        new("Completed", LogCompleteGreenBrush, true),
        new("完成", LogCompleteGreenBrush, true),

        // 灰: DEAD
        new("DEAD", LogDeadGrayBrush, true),

        // 水色: 開始・切替・タグ
        new("測定開始", LogInfoBlueBrush, true),
        new("Started", LogInfoBlueBrush, true),
        new("开始测试", LogInfoBlueBrush, true),
        new("グループ切替", LogInfoBlueBrush, false),
        new("Group switched", LogInfoBlueBrush, false),
        new("策略组切换", LogInfoBlueBrush, false),
        new("[事前解析]", LogInfoBlueBrush, false),
        new("[Pre-resolve]", LogInfoBlueBrush, false),
        new("[预解析]", LogInfoBlueBrush, false),
        new("[Cookie]", LogInfoBlueBrush, false),
        new("[SSH]", LogInfoBlueBrush, false),

        // 黄: 警告・関連語
        new("警告", LogWarnYellowBrush, true),
        new("Warning", LogWarnYellowBrush, true),
        new("warning", LogWarnYellowBrush, true),
        new("WARN", LogWarnYellowBrush, true),
        new("注意", LogWarnYellowBrush, true),
        new("Bot判定", LogWarnYellowBrush, false),
        new("Bot check", LogWarnYellowBrush, false),
        new("人机验证", LogWarnYellowBrush, false),
        new("データ不足", LogWarnYellowBrush, false),
        new("タイムアウト", LogWarnYellowBrush, false),
        new("Timeout", LogWarnYellowBrush, false),
        new("timeout", LogWarnYellowBrush, false),
        new("超时", LogWarnYellowBrush, false),
        new("キャンセル", LogWarnYellowBrush, false),
        new("Cancelled", LogWarnYellowBrush, false),
        new("Canceled", LogWarnYellowBrush, false),
        new("已取消", LogWarnYellowBrush, false),
        new("中止", LogWarnYellowBrush, false),
        new("Aborted", LogWarnYellowBrush, false),
        new("失敗", LogWarnYellowBrush, false),
        new("Failed", LogWarnYellowBrush, false),
        new("失败", LogWarnYellowBrush, false),
    ];

    private sealed class LogTextSubscription
    {
        public required LogLineItem Item { get; init; }
        public required System.ComponentModel.PropertyChangedEventHandler Handler { get; init; }
    }

    private readonly Dictionary<RichTextBlock, LogTextSubscription> _logTextSubscriptions = [];

    private void OnLogLineRichTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock rtb)
            AttachLogTextSubscription(rtb, rtb.DataContext as LogLineItem);
    }

    private void OnLogLineRichTextUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock rtb)
            DetachLogTextSubscription(rtb);
    }

    private void OnLogLineRichTextDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is RichTextBlock rtb)
            AttachLogTextSubscription(rtb, args.NewValue as LogLineItem);
    }

    private void AttachLogTextSubscription(RichTextBlock rtb, LogLineItem? item)
    {
        DetachLogTextSubscription(rtb);
        PopulateLogRichTextBlock(rtb, item?.Text);
        if (item is null) return;

        void Handler(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LogLineItem.Text))
            {
                if (rtb.DispatcherQueue.HasThreadAccess)
                    PopulateLogRichTextBlock(rtb, item.Text);
                else
                    rtb.DispatcherQueue.TryEnqueue(() => PopulateLogRichTextBlock(rtb, item.Text));
            }
        }

        item.PropertyChanged += Handler;
        _logTextSubscriptions[rtb] = new LogTextSubscription { Item = item, Handler = Handler };
    }

    private void DetachLogTextSubscription(RichTextBlock rtb)
    {
        if (!_logTextSubscriptions.Remove(rtb, out var sub)) return;
        sub.Item.PropertyChanged -= sub.Handler;
    }

    private static void PopulateLogRichTextBlock(RichTextBlock rtb, string? text)
        => FlagIconHelper.PopulateRichTextWithNodeFlags(
            rtb,
            text,
            LogDefaultBrush,
            LogTimestampBrush,
            LogHighlightRules,
            flagWidth: 15,
            flagHeight: 10,
            flagRightMargin: 3);

    // スプリッタ操作
    private void OnHorizontalSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = ActiveSplitter.HorizontalTop;
        _dragStartPoint = e.GetCurrentPoint(RootGrid).Position.X;
        _dragStartPrimarySize = LeftTopCol.ActualWidth;
        _dragStartSecondarySize = RightTopCol.ActualWidth;
        ((UIElement)sender).CapturePointer(e.Pointer);
    }

    private void OnHorizontalSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingSplitter != ActiveSplitter.HorizontalTop) return;
        double delta = e.GetCurrentPoint(RootGrid).Position.X - _dragStartPoint;
        double newLeft = Math.Max(500, _dragStartPrimarySize + delta);
        double newRight = Math.Max(320, _dragStartSecondarySize - delta);
        LeftTopCol.Width = new GridLength(newLeft, GridUnitType.Star);
        RightTopCol.Width = new GridLength(newRight, GridUnitType.Star);
    }

    private void OnTopSubStartSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = ActiveSplitter.TopSubStart;
        _dragStartPoint = e.GetCurrentPoint(RootGrid).Position.X;
        _dragStartPrimarySize = ColTopSub.ActualWidth;
        _dragStartSecondarySize = ColTopStart.ActualWidth;
        ((UIElement)sender).CapturePointer(e.Pointer);
    }

    private void OnTopSubStartSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingSplitter != ActiveSplitter.TopSubStart) return;
        double delta = e.GetCurrentPoint(RootGrid).Position.X - _dragStartPoint;
        double newSub = Math.Max(240, _dragStartPrimarySize + delta);
        double newStart = Math.Max(240, _dragStartSecondarySize - delta);
        ColTopSub.Width = new GridLength(newSub, GridUnitType.Star);
        ColTopStart.Width = new GridLength(newStart, GridUnitType.Star);
    }

    private void OnLeftTopNodeSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = ActiveSplitter.LeftTopNode;
        _dragStartPoint = e.GetCurrentPoint(RootGrid).Position.Y;
        _dragStartPrimarySize = LeftTopRow.ActualHeight;
        ((UIElement)sender).CapturePointer(e.Pointer);
    }

    private void OnTopMiddleSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = ActiveSplitter.TopMiddle;
        _dragStartPoint = e.GetCurrentPoint(RootGrid).Position.Y;
        _dragStartPrimarySize = TopPaneRow.ActualHeight;
        _dragStartSecondarySize = MiddlePaneRow.ActualHeight;
        ((UIElement)sender).CapturePointer(e.Pointer);
    }

    private void OnMiddleBottomSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = ActiveSplitter.MiddleBottom;
        _dragStartPoint = e.GetCurrentPoint(RootGrid).Position.Y;
        _dragStartPrimarySize = MiddlePaneRow.ActualHeight;
        _dragStartSecondarySize = BottomPaneRow.ActualHeight;
        ((UIElement)sender).CapturePointer(e.Pointer);
    }

    private void OnVerticalSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingSplitter == ActiveSplitter.LeftTopNode)
        {
            double delta = e.GetCurrentPoint(RootGrid).Position.Y - _dragStartPoint;
            double maxTopHeight = Math.Max(110, TopPaneRow.ActualHeight - 110);
            LeftTopRow.Height = new GridLength(Math.Clamp(_dragStartPrimarySize + delta, 110, maxTopHeight), GridUnitType.Pixel);
        }
        else if (_draggingSplitter == ActiveSplitter.TopMiddle)
        {
            double delta = e.GetCurrentPoint(RootGrid).Position.Y - _dragStartPoint;
            TopPaneRow.Height = new GridLength(Math.Max(285, _dragStartPrimarySize + delta), GridUnitType.Star);
            MiddlePaneRow.Height = new GridLength(Math.Max(145, _dragStartSecondarySize - delta), GridUnitType.Star);
        }
        else if (_draggingSplitter == ActiveSplitter.MiddleBottom)
        {
            double delta = e.GetCurrentPoint(RootGrid).Position.Y - _dragStartPoint;
            MiddlePaneRow.Height = new GridLength(Math.Max(145, _dragStartPrimarySize + delta), GridUnitType.Star);
            BottomPaneRow.Height = new GridLength(Math.Max(70, _dragStartSecondarySize - delta), GridUnitType.Star);
        }
    }

    private void OnSplitterReleased(object sender, PointerRoutedEventArgs e)
    {
        _draggingSplitter = ActiveSplitter.None;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        SavePaneSizes();
        ViewModel.SaveCurrentSettings();
    }
}