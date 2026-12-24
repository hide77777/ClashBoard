using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace MC2CheckerGui_WinUI.Views;

public sealed partial class AutoMonitorControl : UserControl
{
    private static readonly string[] AllRegions = ["HK", "JP", "TW", "SG", "KR", "US", "SEA", "OTHER"];

    private MainViewModel? _mainVm;
    private AutoMonitorService? _service;
    private bool _suppressEvents;
    private string _sortCol = "";
    private int _sortState; // 0: None, 1: Desc, 2: Asc
    private string? _selectedGroupName;

    private static readonly SolidColorBrush NodeTextForeground = new(Color.FromArgb(255, 0xE6, 0xE6, 0xE6));
    private static readonly SolidColorBrush StandbyTextForeground = new(Color.FromArgb(255, 0xB8, 0xB8, 0xBE));
    private static readonly SolidColorBrush LogTimestampForeground = new(Color.FromArgb(255, 0x85, 0x85, 0x85));

    private sealed class GroupNodePanelSub
    {
        public required AutoMonitorGroupStatus Status { get; init; }
        public required bool IsStandby { get; init; }
        public required PropertyChangedEventHandler Handler { get; init; }
    }

    private readonly Dictionary<StackPanel, GroupNodePanelSub> _groupNodePanelSubs = [];
    private readonly Dictionary<StackPanel, AutoMonitorEventEntry> _eventNodePanels = [];
    private readonly HashSet<RichTextBlock> _monitorLogBlocks = [];
    private int _pendingFlagRefresh;

    public AutoMonitorControl()
    {
        InitializeComponent();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        NodeRegionStore.RegionChanged -= OnNodeRegionChanged;
        NodeRegionStore.RegionChanged += OnNodeRegionChanged;
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        NodeRegionStore.RegionChanged -= OnNodeRegionChanged;
    }

    private void OnNodeRegionChanged(string _, string __)
    {
        if (System.Threading.Interlocked.Exchange(ref _pendingFlagRefresh, 1) != 0)
            return;

        DispatcherQueue?.TryEnqueue(() =>
        {
            System.Threading.Interlocked.Exchange(ref _pendingFlagRefresh, 0);

            foreach (var (panel, sub) in _groupNodePanelSubs)
                RenderGroupNodePanel(panel, sub.Status, sub.IsStandby);

            foreach (var (panel, entry) in _eventNodePanels)
                RenderEventNodePanel(panel, entry);

            foreach (var rtb in _monitorLogBlocks)
                RenderMonitorLogBlock(rtb, rtb.DataContext as string);
        });
    }

    private void OnMonitorCurrentNodePanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
            AttachGroupNodePanel(panel, panel.DataContext as AutoMonitorGroupStatus, isStandby: false);
    }

    private void OnMonitorCurrentNodePanelDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is StackPanel panel)
            AttachGroupNodePanel(panel, args.NewValue as AutoMonitorGroupStatus, isStandby: false);
    }

    private void OnMonitorStandbyPanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
            AttachGroupNodePanel(panel, panel.DataContext as AutoMonitorGroupStatus, isStandby: true);
    }

    private void OnMonitorStandbyPanelDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is StackPanel panel)
            AttachGroupNodePanel(panel, args.NewValue as AutoMonitorGroupStatus, isStandby: true);
    }

    private void OnMonitorGroupPanelUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
            DetachGroupNodePanel(panel);
    }

    private void AttachGroupNodePanel(StackPanel panel, AutoMonitorGroupStatus? status, bool isStandby)
    {
        DetachGroupNodePanel(panel);
        RenderGroupNodePanel(panel, status, isStandby);
        if (status is null) return;

        string targetProp = isStandby
            ? nameof(AutoMonitorGroupStatus.StandbyNodesSummary)
            : nameof(AutoMonitorGroupStatus.CurrentNode);

        void Handler(object? _, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == targetProp)
            {
                if (panel.DispatcherQueue.HasThreadAccess)
                    RenderGroupNodePanel(panel, status, isStandby);
                else
                    panel.DispatcherQueue.TryEnqueue(() => RenderGroupNodePanel(panel, status, isStandby));
            }
        }

        status.PropertyChanged += Handler;
        _groupNodePanelSubs[panel] = new GroupNodePanelSub
        {
            Status = status,
            IsStandby = isStandby,
            Handler = Handler
        };
    }

    private void DetachGroupNodePanel(StackPanel panel)
    {
        if (!_groupNodePanelSubs.Remove(panel, out var sub)) return;
        sub.Status.PropertyChanged -= sub.Handler;
    }

    private static void RenderGroupNodePanel(StackPanel panel, AutoMonitorGroupStatus? status, bool isStandby)
    {
        if (status is null)
        {
            panel.Children.Clear();
            return;
        }

        if (isStandby)
        {
            FlagIconHelper.PopulateSegmentedNodesWithFlags(
                panel,
                status.StandbyNodesSummary,
                " / ",
                StandbyTextForeground,
                flagWidth: 15,
                flagHeight: 10,
                flagRightMargin: 3,
                fontSize: 12);
        }
        else
        {
            FlagIconHelper.PopulateNodeWithFlag(
                panel,
                status.CurrentNode,
                NodeTextForeground,
                flagWidth: 16,
                flagHeight: 11,
                flagRightMargin: 4,
                fontSize: 12);
        }
    }

    private void OnMonitorEventNodePanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel && panel.DataContext is AutoMonitorEventEntry entry)
        {
            _eventNodePanels[panel] = entry;
            RenderEventNodePanel(panel, entry);
        }
    }

    private void OnMonitorEventNodePanelDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is StackPanel panel)
        {
            if (args.NewValue is AutoMonitorEventEntry entry)
            {
                _eventNodePanels[panel] = entry;
                RenderEventNodePanel(panel, entry);
            }
            else
            {
                _eventNodePanels.Remove(panel);
                panel.Children.Clear();
            }
        }
    }

    private void OnMonitorEventNodePanelUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
            _eventNodePanels.Remove(panel);
    }

    private static void RenderEventNodePanel(StackPanel panel, AutoMonitorEventEntry entry)
    {
        FlagIconHelper.PopulateSegmentedNodesWithFlags(
            panel,
            entry.NodeChangeText,
            " -> ",
            NodeTextForeground,
            flagWidth: 14,
            flagHeight: 9,
            flagRightMargin: 2,
            fontSize: 11);
    }

    private void OnMonitorLogRichTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock rtb)
        {
            _monitorLogBlocks.Add(rtb);
            RenderMonitorLogBlock(rtb, rtb.DataContext as string);
        }
    }

    private void OnMonitorLogRichTextUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock rtb)
            _monitorLogBlocks.Remove(rtb);
    }

    private void OnMonitorLogRichTextDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is RichTextBlock rtb)
            RenderMonitorLogBlock(rtb, args.NewValue as string);
    }

    private static void RenderMonitorLogBlock(RichTextBlock rtb, string? text)
    {
        FlagIconHelper.PopulateRichTextWithNodeFlags(
            rtb,
            text,
            NodeTextForeground,
            LogTimestampForeground,
            highlightRules: null,
            flagWidth: 14,
            flagHeight: 9,
            flagRightMargin: 3);
    }

    public void Initialize(MainViewModel mainVm, AutoMonitorService service)
    {
        _mainVm = mainVm;
        _service = service;

        ListMonitorGroups.ItemsSource = service.GroupStatuses;
        ListMonitorEvents.ItemsSource = service.Events;
        ListMonitorLogs.ItemsSource = service.Logs;

        ((INotifyCollectionChanged)service.Logs).CollectionChanged += (_, _) =>
        {
            if (service.Logs.Count > 0)
                ListMonitorLogs.ScrollIntoView(service.Logs[^1]);
        };
        service.SummaryChanged += (_, _) => RefreshHeaderSummary();

        LoadSettingsToUi();
        RefreshLocalization();
        RebuildConditionsUi();
        RefreshHeaderSummary();
    }

    public void RefreshLocalization()
    {
        var loc = LocalizationService.Instance;
        ToggleMonitorEnabled.OnContent = loc.Get("Mon_ToggleOn");
        ToggleMonitorEnabled.OffContent = loc.Get("Mon_ToggleOff");
        BtnCheckNow.Content = loc.Get("Mon_BtnCheckNow");
        BtnRefreshStandby.Content = loc.Get("Mon_BtnRefreshStandby");
        TxtNoYtCn.Text = loc.Get("Mon_Warn_NoYtCn");

        ColMonEnabled.Text = loc.Get("Mon_Col_Enabled");
        UpdateSortHeaderLabels();
        ColMonStandby.Text = loc.Get("Mon_Col_Standby");

        HdrMonSettings.Text = loc.Get("Mon_Group_Settings");
        HdrMonConditions.Text = loc.Get("Mon_Group_Conditions");
        HdrMonEvents.Text = loc.Get("Mon_Group_Events");
        HdrMonLogs.Text = loc.Get("Mon_Group_Logs");
        BtnClearMonitorLogs.Content = loc.Get("Btn_Clear");

        LblPeakHours.Text = loc.Get("Mon_Label_PeakHours");
        LblNormalPing.Text = loc.Get("Mon_Label_NormalPingSec");
        LblPeakPing.Text = loc.Get("Mon_Label_PeakPingSec");
        LblNormalRefresh.Text = loc.Get("Mon_Label_NormalRefreshMin");
        LblPeakRefresh.Text = loc.Get("Mon_Label_PeakRefreshMin");
        LblMaxLatency.Text = loc.Get("Mon_Label_MaxLatencyMs");
        LblComfortLatency.Text = loc.Get("Mon_Label_ComfortLatencyMs");
        LblComfortSpeed.Text = loc.Get("Mon_Label_ComfortSpeedMbs");
        LblMicroMaxMb.Text = loc.Get("Mon_Label_MicroSpeedMaxMb");
        LblStandbyCount.Text = loc.Get("Mon_Label_StandbyCount");
        LblCooldown.Text = loc.Get("Mon_Label_CooldownMin");
        LblYtDays.Text = loc.Get("Mon_Label_YtRegionDays");
        LblGeminiDays.Text = loc.Get("Mon_Label_GeminiDays");
        LblAgDays.Text = loc.Get("Mon_Label_AntigravityDays");

        ChkCloseConnOnSwitch.Content = loc.Get("Mon_Chk_CloseConnOnSwitch");
        ChkFallbackAlive.Content = loc.Get("Mon_Chk_FallbackAlive");
        ChkUseCustomCond.Content = loc.Get("Mon_Cond_UseCustom");
        BtnAddCondition.Content = loc.Get("Mon_Cond_Add");

        EvColTime.Text = loc.Get("Mon_EvCol_Time");
        EvColType.Text = loc.Get("Mon_EvCol_Type");
        EvColGroup.Text = loc.Get("Mon_EvCol_Group");
        EvColChange.Text = loc.Get("Mon_EvCol_Change");
        EvColReason.Text = loc.Get("Mon_EvCol_Reason");
        EvColTraffic.Text = loc.Get("Mon_EvCol_Traffic");

        RefreshHeaderSummary();
        RebuildConditionsUi();
        _service?.RefreshLogsLocalization();
    }

    private void RefreshHeaderSummary()
    {
        if (_service is null) return;
        var loc = LocalizationService.Instance;

        bool peak = _service.IsPeakHours();
        TxtTimeModeBadge.Text = peak ? loc.Get("Mon_ModePeak") : loc.Get("Mon_ModeNormal");
        BadgeTimeMode.Background = peak
            ? new SolidColorBrush(Color.FromArgb(255, 0x3E, 0x24, 0x4E))
            : new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x3A, 0x5F));

        TxtMonitorStatus.Text = _service.IsRunning
            ? (_service.IsPausedForSpeedTest ? loc.Get("Mon_StatusPausedForTest") : loc.Get("Mon_StatusRunning"))
            : loc.Get("Mon_StatusStopped");

        TxtTodayTraffic.Text = loc.Format("Mon_TodayTrafficFmt", _service.TodayTrafficMb);
        BadgeNoYtCn.Visibility = _service.IsYouTubeCnDepleted ? Visibility.Visible : Visibility.Collapsed;
    }

    private AutoMonitorConfig GetConfig()
    {
        var s = _mainVm!.Settings;
        s.AutoMonitor ??= new AutoMonitorConfig();
        return s.AutoMonitor;
    }

    private void LoadSettingsToUi()
    {
        if (_mainVm is null) return;
        var cfg = GetConfig();
        _suppressEvents = true;
        try
        {
            ToggleMonitorEnabled.IsOn = cfg.Enabled;
            TxtPeakStart.Text = cfg.PeakStartHour.ToString();
            TxtPeakEnd.Text = cfg.PeakEndHour.ToString();
            TxtCooldownMin.Text = cfg.CooldownMinutes.ToString();
            TxtNormalPingSec.Text = cfg.NormalPingIntervalSec.ToString();
            TxtPeakPingSec.Text = cfg.PeakPingIntervalSec.ToString();
            TxtNormalRefreshMin.Text = cfg.NormalRefreshIntervalMin.ToString();
            TxtPeakRefreshMin.Text = cfg.PeakRefreshIntervalMin.ToString();
            TxtMaxLatencyMs.Text = cfg.MaxLatencyMs.ToString("F0");
            TxtComfortLatencyMs.Text = cfg.ComfortMaxLatencyMs.ToString("F0");
            TxtComfortSpeedMbs.Text = cfg.ComfortMinSpeedMbs.ToString("F1");
            TxtMicroMaxMb.Text = cfg.MicroSpeedMaxMb.ToString("F1");
            TxtStandbySize.Text = cfg.StandbyPoolSize.ToString();
            TxtYtDays.Text = cfg.YouTubeRegionCheckIntervalDays.ToString();
            TxtGeminiDays.Text = cfg.GeminiUnlockCheckIntervalDays.ToString();
            TxtAgDays.Text = cfg.AntigravityUnlockCheckIntervalDays.ToString();
            ChkCloseConnOnSwitch.IsChecked = cfg.CloseConnectionsOnSwitch;
            ChkFallbackAlive.IsChecked = cfg.FallbackToBestAliveOnAllSlow;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void SaveSettingsFromUi()
    {
        if (_mainVm is null || _suppressEvents) return;
        var cfg = GetConfig();

        if (int.TryParse(TxtPeakStart.Text, out int ps)) cfg.PeakStartHour = ps;
        if (int.TryParse(TxtPeakEnd.Text, out int pe)) cfg.PeakEndHour = pe;
        if (int.TryParse(TxtCooldownMin.Text, out int cd)) cfg.CooldownMinutes = cd;
        if (int.TryParse(TxtNormalPingSec.Text, out int np)) cfg.NormalPingIntervalSec = np;
        if (int.TryParse(TxtPeakPingSec.Text, out int pp)) cfg.PeakPingIntervalSec = pp;
        if (int.TryParse(TxtNormalRefreshMin.Text, out int nr)) cfg.NormalRefreshIntervalMin = nr;
        if (int.TryParse(TxtPeakRefreshMin.Text, out int pr)) cfg.PeakRefreshIntervalMin = pr;
        if (double.TryParse(TxtMaxLatencyMs.Text, out double ml)) cfg.MaxLatencyMs = ml;
        if (double.TryParse(TxtComfortLatencyMs.Text, out double cl)) cfg.ComfortMaxLatencyMs = cl;
        if (double.TryParse(TxtComfortSpeedMbs.Text, out double cs)) cfg.ComfortMinSpeedMbs = cs;
        if (double.TryParse(TxtMicroMaxMb.Text, out double mm)) cfg.MicroSpeedMaxMb = mm;
        if (int.TryParse(TxtStandbySize.Text, out int ss)) cfg.StandbyPoolSize = ss;
        if (int.TryParse(TxtYtDays.Text, out int yt)) cfg.YouTubeRegionCheckIntervalDays = yt;
        if (int.TryParse(TxtGeminiDays.Text, out int gm)) cfg.GeminiUnlockCheckIntervalDays = gm;
        if (int.TryParse(TxtAgDays.Text, out int ag)) cfg.AntigravityUnlockCheckIntervalDays = ag;

        cfg.CloseConnectionsOnSwitch = ChkCloseConnOnSwitch.IsChecked == true;
        cfg.FallbackToBestAliveOnAllSlow = ChkFallbackAlive.IsChecked == true;
        cfg.Normalize();

        _mainVm.SaveCurrentSettings();
        LoadSettingsToUi();
        RefreshHeaderSummary();
    }

    private async void OnMonitorToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _mainVm is null || _service is null) return;
        var cfg = GetConfig();
        cfg.Enabled = ToggleMonitorEnabled.IsOn;
        _mainVm.SaveCurrentSettings();

        if (cfg.Enabled)
            await _service.StartAsync();
        else
            _service.Stop();

        RefreshHeaderSummary();
    }

    private async void OnCheckNowClick(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        BtnCheckNow.IsEnabled = false;
        try { await _service.CheckNowAsync(); }
        finally { BtnCheckNow.IsEnabled = true; }
    }

    private async void OnRefreshStandbyClick(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        BtnRefreshStandby.IsEnabled = false;
        try { await _service.RefreshStandbyAllAsync(); }
        finally { BtnRefreshStandby.IsEnabled = true; }
    }

    private void OnSettingTextLostFocus(object sender, RoutedEventArgs e) => SaveSettingsFromUi();
    private void OnSettingCheckClick(object sender, RoutedEventArgs e) => SaveSettingsFromUi();

    private void OnGroupEnabledCheckClick(object sender, RoutedEventArgs e)
    {
        if (_mainVm is null || sender is not CheckBox cb || cb.DataContext is not AutoMonitorGroupStatus row)
            return;
        var cfg = GetConfig();
        var rule = cfg.GroupRules.FirstOrDefault(r => string.Equals(r.GroupName, row.GroupName, StringComparison.OrdinalIgnoreCase));
        if (rule is null)
        {
            rule = new MonitorGroupRule { GroupName = row.GroupName };
            cfg.GroupRules.Add(rule);
        }
        rule.Enabled = row.Enabled;
        _mainVm.SaveCurrentSettings();
    }

    private void OnGroupHeaderSortClick(object sender, RoutedEventArgs e)
    {
        if (_service is null || sender is not Button btn || btn.Tag is not string col) return;
        if (_sortCol != col)
        {
            _sortCol = col;
            _sortState = 1; // 降順
        }
        else
        {
            _sortState = (_sortState + 1) % 3;
            if (_sortState == 0) _sortCol = "";
        }

        UpdateSortHeaderLabels();
        if (_sortState == 0) return;

        bool desc = _sortState == 1;
        var list = _service.GroupStatuses.ToList();
        list.Sort((a, b) =>
        {
            int cmp = _sortCol switch
            {
                "LastPingMs" => Nullable.Compare(a.LastPingMs, b.LastPingMs),
                "LastSpeedMbs" => Nullable.Compare(a.LastSpeedMbs, b.LastSpeedMbs),
                "LastCheckedAt" => Nullable.Compare(a.LastCheckedAt, b.LastCheckedAt),
                "CurrentNode" => StringComparer.OrdinalIgnoreCase.Compare(a.CurrentNode, b.CurrentNode),
                "HealthState" => StringComparer.OrdinalIgnoreCase.Compare(a.HealthState, b.HealthState),
                "LiveDlSpeedText" => StringComparer.OrdinalIgnoreCase.Compare(a.LiveDlSpeedText, b.LiveDlSpeedText),
                _ => StringComparer.OrdinalIgnoreCase.Compare(a.GroupName, b.GroupName)
            };
            return desc ? -cmp : cmp;
        });

        _service.GroupStatuses.Clear();
        foreach (var item in list) _service.GroupStatuses.Add(item);
    }

    private void UpdateSortHeaderLabels()
    {
        var loc = LocalizationService.Instance;
        SetHdr(ColMonGroup, "GroupName", loc.Get("Mon_Col_Group"));
        SetHdr(ColMonCurrentNode, "CurrentNode", loc.Get("Mon_Col_CurrentNode"));
        SetHdr(ColMonState, "HealthState", loc.Get("Mon_Col_State"));
        SetHdr(ColMonLiveDl, "LiveDlSpeedText", loc.Get("Mon_Col_LiveDl"));
        SetHdr(ColMonLastPing, "LastPingMs", loc.Get("Mon_Col_LastPing"));
        SetHdr(ColMonLastSpeed, "LastSpeedMbs", loc.Get("Mon_Col_LastSpeed"));
        SetHdr(ColMonLastChecked, "LastCheckedAt", loc.Get("Mon_Col_LastChecked"));
    }

    private void SetHdr(Button btn, string colKey, string baseText)
    {
        if (_sortCol == colKey && _sortState > 0)
            btn.Content = baseText + (_sortState == 1 ? " ▼" : " ▲");
        else
            btn.Content = baseText;
    }

    private void OnSelectedGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ListMonitorGroups.SelectedItem is AutoMonitorGroupStatus st)
            _selectedGroupName = st.GroupName;
        else
            _selectedGroupName = null;

        RebuildConditionsUi();
    }

    private List<FailoverCondition> GetActiveConditionList(out bool isCustom)
    {
        var cfg = GetConfig();
        if (!string.IsNullOrEmpty(_selectedGroupName))
        {
            var rule = cfg.GroupRules.FirstOrDefault(r => string.Equals(r.GroupName, _selectedGroupName, StringComparison.OrdinalIgnoreCase));
            if (rule is { UseCustomConditions: true })
            {
                isCustom = true;
                return rule.CustomConditions;
            }
        }
        isCustom = false;
        return cfg.DefaultConditions;
    }

    private void OnUseCustomConditionsClick(object sender, RoutedEventArgs e)
    {
        if (_mainVm is null || string.IsNullOrEmpty(_selectedGroupName)) return;
        var cfg = GetConfig();
        var rule = cfg.GroupRules.FirstOrDefault(r => string.Equals(r.GroupName, _selectedGroupName, StringComparison.OrdinalIgnoreCase));
        if (rule is null)
        {
            rule = new MonitorGroupRule { GroupName = _selectedGroupName };
            cfg.GroupRules.Add(rule);
        }
        rule.UseCustomConditions = ChkUseCustomCond.IsChecked == true;
        if (rule.UseCustomConditions && rule.CustomConditions.Count == 0)
            rule.CustomConditions.AddRange(cfg.DefaultConditions.Select(c => c.Clone()));

        _mainVm.SaveCurrentSettings();
        RebuildConditionsUi();
    }

    private void OnAddConditionClick(object sender, RoutedEventArgs e)
    {
        if (_mainVm is null) return;
        var list = GetActiveConditionList(out _);
        list.Add(new FailoverCondition { Regions = ["HK", "JP", "SG", "TW"] });
        _mainVm.SaveCurrentSettings();
        RebuildConditionsUi();
    }

    private void RebuildConditionsUi()
    {
        if (_mainVm is null) return;
        var loc = LocalizationService.Instance;
        var list = GetActiveConditionList(out bool isCustom);

        if (!string.IsNullOrEmpty(_selectedGroupName))
        {
            ChkUseCustomCond.Visibility = Visibility.Visible;
            ChkUseCustomCond.IsChecked = isCustom;
            TxtConditionScope.Text = isCustom ? $"[{_selectedGroupName}]" : $"({loc.Get("Mon_Cond_ScopeDefault")})";
        }
        else
        {
            ChkUseCustomCond.Visibility = Visibility.Collapsed;
            TxtConditionScope.Text = $"({loc.Get("Mon_Cond_ScopeDefault")})";
        }

        ConditionsHostPanel.Children.Clear();

        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            var cond = list[idx];

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 0x2D, 0x2D, 0x30)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6, 8, 6)
            };

            var stack = new StackPanel { Spacing = 6 };

            // 1行目: Condition N + 上下移動 + 削除
            var topRow = new Grid();
            topRow.Children.Add(new TextBlock
            {
                Text = $"Condition {idx + 1}",
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9C, 0xDC, 0xFE)),
                VerticalAlignment = VerticalAlignment.Center
            });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
            var btnUp = new Button { Content = "↑", Padding = new Thickness(6, 1, 6, 1), FontSize = 11, IsEnabled = idx > 0 };
            btnUp.Click += (_, _) =>
            {
                (list[idx - 1], list[idx]) = (list[idx], list[idx - 1]);
                _mainVm.SaveCurrentSettings();
                RebuildConditionsUi();
            };
            var btnDown = new Button { Content = "↓", Padding = new Thickness(6, 1, 6, 1), FontSize = 11, IsEnabled = idx < list.Count - 1 };
            btnDown.Click += (_, _) =>
            {
                (list[idx + 1], list[idx]) = (list[idx], list[idx + 1]);
                _mainVm.SaveCurrentSettings();
                RebuildConditionsUi();
            };
            var btnDel = new Button { Content = loc.Get("Mon_Cond_Remove"), Padding = new Thickness(8, 1, 8, 1), FontSize = 11, IsEnabled = list.Count > 1 };
            btnDel.Click += (_, _) =>
            {
                if (list.Count <= 1) return;
                list.RemoveAt(idx);
                _mainVm.SaveCurrentSettings();
                RebuildConditionsUi();
            };
            actions.Children.Add(btnUp);
            actions.Children.Add(btnDown);
            actions.Children.Add(btnDel);
            topRow.Children.Add(actions);
            stack.Children.Add(topRow);

            // 2行目: 地域トグルボタン群
            var regionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var reg in AllRegions)
            {
                bool active = cond.Regions.Contains(reg, StringComparer.OrdinalIgnoreCase);
                object btnContent = reg;
                if (FlagIconHelper.GetFlagSourceForRegion(reg) is { } flagSrc)
                {
                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                    sp.Children.Add(new Image
                    {
                        Source = flagSrc,
                        Width = 14,
                        Height = 9,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    sp.Children.Add(new TextBlock
                    {
                        Text = reg,
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    btnContent = sp;
                }

                var rBtn = new Button
                {
                    Content = btnContent,
                    Padding = new Thickness(7, 2, 7, 2),
                    FontSize = 11,
                    Background = active
                        ? new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C))
                        : new SolidColorBrush(Color.FromArgb(255, 0x25, 0x25, 0x26)),
                    Foreground = new SolidColorBrush(Colors.White)
                };
                string capturedReg = reg;
                rBtn.Click += (_, _) =>
                {
                    if (cond.Regions.Contains(capturedReg, StringComparer.OrdinalIgnoreCase))
                        cond.Regions.RemoveAll(r => string.Equals(r, capturedReg, StringComparison.OrdinalIgnoreCase));
                    else
                        cond.Regions.Add(capturedReg);
                    _mainVm.SaveCurrentSettings();
                    RebuildConditionsUi();
                };
                regionRow.Children.Add(rBtn);
            }
            stack.Children.Add(regionRow);

            // 3行目: ×2 / IPv6 3状態 + 含む / 除外キーワード
            var optRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

            string TagLabel(TagFilterMode m) => m switch
            {
                TagFilterMode.Exclude => loc.Get("Mon_Tag_Exclude"),
                TagFilterMode.Only => loc.Get("Mon_Tag_Only"),
                _ => loc.Get("Mon_Tag_Any")
            };

            var btnMult = new Button { Content = $"×2: {TagLabel(cond.MultiplierTag)}", Padding = new Thickness(8, 2, 8, 2), FontSize = 11 };
            btnMult.Click += (_, _) =>
            {
                cond.MultiplierTag = (TagFilterMode)(((int)cond.MultiplierTag + 1) % 3);
                _mainVm.SaveCurrentSettings();
                RebuildConditionsUi();
            };

            var btnV6 = new Button { Content = $"IPv6: {TagLabel(cond.Ipv6Tag)}", Padding = new Thickness(8, 2, 8, 2), FontSize = 11 };
            btnV6.Click += (_, _) =>
            {
                cond.Ipv6Tag = (TagFilterMode)(((int)cond.Ipv6Tag + 1) % 3);
                _mainVm.SaveCurrentSettings();
                RebuildConditionsUi();
            };

            var txtInc = new TextBox { PlaceholderText = loc.Get("Mon_Cond_Include"), Text = cond.IncludeKeywords, Width = 110, FontSize = 11 };
            txtInc.LostFocus += (_, _) =>
            {
                cond.IncludeKeywords = txtInc.Text.Trim();
                _mainVm.SaveCurrentSettings();
            };

            var txtExc = new TextBox { PlaceholderText = loc.Get("Mon_Cond_Exclude"), Text = cond.ExcludeKeywords, Width = 110, FontSize = 11 };
            txtExc.LostFocus += (_, _) =>
            {
                cond.ExcludeKeywords = txtExc.Text.Trim();
                _mainVm.SaveCurrentSettings();
            };

            optRow.Children.Add(btnMult);
            optRow.Children.Add(btnV6);
            optRow.Children.Add(txtInc);
            optRow.Children.Add(txtExc);
            stack.Children.Add(optRow);

            card.Child = stack;
            ConditionsHostPanel.Children.Add(card);
        }
    }

    private void OnClearLogsClick(object sender, RoutedEventArgs e) => _service?.ClearLogs();

    private void OnLogsKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if (ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) && e.Key == VirtualKey.C)
        {
            var lines = ListMonitorLogs.SelectedItems.OfType<string>().ToList();
            if (lines.Count > 0)
            {
                var dp = new DataPackage();
                dp.SetText(string.Join(Environment.NewLine, lines));
                Clipboard.SetContent(dp);
                e.Handled = true;
            }
        }
    }
}

