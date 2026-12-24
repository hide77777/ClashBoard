using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace MC2CheckerGui_WinUI.Views;

public sealed class RulesetDialog
{
    private readonly Window _window;
    private readonly RouterApiService _routerApi;
    private readonly RouterSshService _sshService;
    private readonly Func<string> _getRouterUrl;
    private readonly Func<string?> _getRouterSecret;
    private readonly Func<string?> _getMihomoPath;
    private readonly AppSettings? _settings;
    private readonly Action? _saveSettings;
    private readonly RulesetSchedulerService? _scheduler;

    private sealed record RuleSectionHeader(
        string Title,
        int Count,
        bool IsFirst,
        bool IsEditable = true,
        bool IsProxyGroup = false,
        bool IsExpanded = false);

    private static readonly string[] SupportedRuleTypes =
    [
        "DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "DOMAIN-REGEX", "DOMAIN-WILDCARD",
        "IP-CIDR", "IP-CIDR6", "IP-ASN", "GEOIP", "GEOSITE",
        "SRC-IP-CIDR", "SRC-GEOIP", "SRC-IP-ASN",
        "DST-PORT", "SRC-PORT", "IN-PORT",
        "PROCESS-NAME", "PROCESS-PATH", "PROCESS-PATH-REGEX",
        "RULE-SET", "AND", "OR", "NOT"
    ];

    private readonly List<RouterRuleEntryViewModel> _allRules = [];
    private readonly List<RouterRuleEntryViewModel> _visibleRules = [];
    private readonly ObservableCollection<object> _visibleItems = [];
    private readonly List<string> _yamlProxyGroupOrder = [];
    private readonly List<string> _yamlSectionNames = [];
    private readonly Dictionary<string, List<string>> _mrsCache = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly HashSet<string> _expandedProxyGroups = [with(StringComparer.Ordinal)];
    private readonly List<string> _visibleExpandableProxyGroups = [];

    private string _activeTopTab = "RULES"; // RULES / PROXY_GROUPS
    private string _filterCategory = "ALL"; // ALL / RULESET / RULE
    private string _searchQuery = "";
    private int _lastClickedIndex = -1;
    private bool _isSortMode;
    private List<(RouterRuleEntryViewModel Rule, string SectionName)> _sortSnapshot = [];
    private ScrollViewer? _listScrollViewer;
    private RouterRuleEntryViewModel? _editingRuleEntry;

    // GPU Composition ドラッグ並び替え状態（ノードグループ同等 120fps アニメーション）
    private uint? _dragPointerId;
    private Border? _dragCard;
    private ListViewItem? _dragContainer;
    private RouterRuleEntryViewModel? _dragEntry;
    private int _dragStartIndex = -1;
    private int _dragTargetIndex = -1;
    private double _dragStartPointerY;
    private double _dragStartScrollOffset;
    private double _dragCurrentPointerY;
    private double _dragCardHeight = 66;
    private double[] _itemHeights = [];
    private bool _isDraggingCard;
    private bool _isAnimatingDrop;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _autoScrollTimer;
    private double _autoScrollVelocity;

    private static readonly SolidColorBrush SortCardNormalBg = new(Color.FromArgb(255, 0x25, 0x25, 0x26));
    private static readonly SolidColorBrush SortCardNormalBorder = new(Color.FromArgb(255, 0x3F, 0x3F, 0x46));
    private static readonly SolidColorBrush SortCardDraggingBg = new(Color.FromArgb(255, 0x2C, 0x2F, 0x38));
    private static readonly SolidColorBrush SortCardDraggingBorder = new(Color.FromArgb(255, 0x37, 0x94, 0xFF));
    private static readonly InputCursor SizeAllCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);

    private readonly TextBlock _statusText;
    private readonly TextBlock _selectionSummaryText;
    private readonly ListView _rulesListView;
    private readonly Button _btnTabRules;
    private readonly TextBlock _txtTabRules;
    private readonly Button _btnTabProxyGroups;
    private readonly TextBlock _txtTabProxyGroups;
    private readonly Border _segBorder;
    private readonly Button _btnFilterAll;
    private readonly Button _btnFilterRuleset;
    private readonly Button _btnFilterRule;
    private readonly Button _btnExpandAllGroups;
    private readonly Button _btnCollapseAllGroups;
    private readonly Button _btnAddProxyGroup;
    private readonly Button _btnReload;
    private readonly Button _btnSelectAll;
    private readonly Button _btnDeselectAll;
    private readonly Button _btnEnableSel;
    private readonly Button _btnDisableSel;
    private readonly Button _btnSchedule;
    private readonly TextBlock _scheduleBtnLabel;
    private readonly Button _btnReloadAllProviders;
    private readonly Button _btnToggleAddRule;
    private readonly Button _btnConfirmAdd;
    private readonly Button _btnClose;
    private readonly Button _btnSortMode;
    private readonly Button _btnDeleteSel;
    private readonly Button _btnSortSave;
    private readonly Button _btnSortCancel;
    private readonly Border _addRuleBar;
    private readonly ComboBox _cbAddRuleType;
    private readonly TextBox _tbAddRulePayload;
    private readonly ComboBox _cbAddRuleTarget;
    private readonly ComboBox _cbAddRuleSection;
    private readonly TextBox _searchBox;
    private static readonly InputCursor HandCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);

    public bool IsClosed { get; private set; }

    public RulesetDialog(
        RouterApiService routerApi,
        RouterSshService sshService,
        Func<string> getRouterUrl,
        Func<string?> getRouterSecret,
        Func<string?> getMihomoPath,
        Window? ownerWindow = null,
        AppSettings? settings = null,
        Action? saveSettings = null,
        RulesetSchedulerService? scheduler = null)
    {
        _routerApi = routerApi;
        _sshService = sshService;
        _getRouterUrl = getRouterUrl;
        _getRouterSecret = getRouterSecret;
        _getMihomoPath = getMihomoPath;
        _settings = settings;
        _saveSettings = saveSettings;
        _scheduler = scheduler;

        var loc = LocalizationService.Instance;
        _window = new Window { Title = loc.Get("Ruleset_DialogTitle") };
        _autoScrollTimer = _window.DispatcherQueue.CreateTimer();
        _autoScrollTimer.Interval = TimeSpan.FromMilliseconds(16);
        _autoScrollTimer.Tick += OnAutoScrollTick;
        double lastWidth = settings?.RulesetWindowWidth ?? 0;
        double lastHeight = settings?.RulesetWindowHeight ?? 0;
        _window.AppWindow.Changed += (aw, args) =>
        {
            if (args.DidSizeChange && aw.Size.Width >= 480 && aw.Size.Height >= 360)
            {
                lastWidth = aw.Size.Width;
                lastHeight = aw.Size.Height;
            }
        };
        _window.Closed += (_, _) =>
        {
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            if (_scheduler is not null)
                _scheduler.ScheduleRunCompleted -= OnScheduleRunCompleted;
            _autoScrollTimer.Stop();
            IsClosed = true;
            if (settings is not null && lastWidth >= 480 && lastHeight >= 360)
            {
                settings.RulesetWindowWidth = lastWidth;
                settings.RulesetWindowHeight = lastHeight;
                saveSettings?.Invoke();
            }
        };

        // 最上位外枠（メイン画面「スピードテスト / コネクション / 自動監視」と同デザインのタブバー帯 + コンテンツ枠）
        var outerRoot = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x1E, 0x1E)),
            Padding = new Thickness(10, 8, 10, 10)
        };
        outerRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // タブバー帯
        outerRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // コンテンツ枠

        _txtTabRules = new TextBlock
        {
            Text = loc.Get("Rs_TabRules"),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xF0, 0xF0)),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        };
        _btnTabRules = new Button
        {
            Content = _txtTabRules,
            MinWidth = 130,
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Background = new SolidColorBrush(Color.FromArgb(255, 0x33, 0x33, 0x37)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3)),
            BorderThickness = new Thickness(0, 2, 0, 0),
            CornerRadius = new CornerRadius(6, 6, 0, 0)
        };
        DragCursorHelper.SetCursor(_btnTabRules, HandCursor);
        _btnTabRules.Click += (_, _) => SwitchTopTab("RULES");

        _txtTabProxyGroups = new TextBlock
        {
            Text = loc.Get("Rs_TabProxyGroups"),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA6)),
            FontWeight = FontWeights.Normal,
            FontSize = 13
        };
        _btnTabProxyGroups = new Button
        {
            Content = _txtTabProxyGroups,
            MinWidth = 130,
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Background = new SolidColorBrush(Color.FromArgb(255, 0x26, 0x26, 0x29)),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0, 2, 0, 0),
            CornerRadius = new CornerRadius(6, 6, 0, 0)
        };
        DragCursorHelper.SetCursor(_btnTabProxyGroups, HandCursor);
        _btnTabProxyGroups.Click += (_, _) => SwitchTopTab("PROXY_GROUPS");

        var tabStripBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1B, 0x1B, 0x1D)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1, 1, 1, 0),
            Padding = new Thickness(4, 4, 4, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { _btnTabRules, _btnTabProxyGroups }
            }
        };

        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x1E, 0x1E)),
            Padding = new Thickness(12, 10, 12, 10),
            RowSpacing = 8
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: 上段ツールバー
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: 選択操作バー
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: ルール追加バー
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3: カード一覧
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4: 下部バー

        // 0: 上段ツールバー（カプセル型セグメント + 検索 + 更新）
        var topBar = new Grid { ColumnSpacing = 12 };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _btnFilterAll = CreateSegmentButton(loc.Format("Rs_FilterAllFmt", 0));
        _btnFilterRuleset = CreateSegmentButton("RuleSet 0");
        _btnFilterRule = CreateSegmentButton(loc.Format("Rs_FilterRuleFmt", 0));
        _btnFilterAll.Click += (_, _) => { _filterCategory = "ALL"; ApplyFilter(preserveScroll: false); };
        _btnFilterRuleset.Click += (_, _) => { _filterCategory = "RULESET"; ApplyFilter(preserveScroll: false); };
        _btnFilterRule.Click += (_, _) => { _filterCategory = "RULE"; ApplyFilter(preserveScroll: false); };

        _segBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x16, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x34, 0x34, 0x3A)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(3),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Children = { _btnFilterAll, _btnFilterRuleset, _btnFilterRule }
            }
        };

        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _searchBox = new TextBox
        {
            PlaceholderText = "Regex / Keyword...",
            FontSize = 12,
            Height = 30,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _searchBox.TextChanged += (_, _) =>
        {
            _searchQuery = _searchBox.Text;
            ApplyFilter(preserveScroll: false);
        };

        var btnClearSearch = new Button
        {
            Content = "×",
            Height = 30,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(3, 0, 0, 0),
            FontSize = 12
        };
        btnClearSearch.Click += (_, _) => _searchBox.Text = "";

        Grid.SetColumn(_searchBox, 0);
        Grid.SetColumn(btnClearSearch, 1);
        searchGrid.Children.Add(_searchBox);
        searchGrid.Children.Add(btnClearSearch);

        _btnReload = new Button
        {
            Content = loc.Get("Btn_Update"),
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12
        };
        _btnReload.Click += async (_, _) => await LoadRulesAsync();

        Grid.SetColumn(_segBorder, 0);
        Grid.SetColumn(searchGrid, 1);
        Grid.SetColumn(_btnReload, 2);
        topBar.Children.Add(_segBorder);
        topBar.Children.Add(searchGrid);
        topBar.Children.Add(_btnReload);

        // 1: 選択操作バー（全選択 / 全解除 / 選択件数 ... ルール追加 / ソート / 保存 / キャンセル / 選択を ON / 選択を OFF）
        var selBar = new Grid();
        selBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var selLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        _btnSelectAll = new Button { Content = loc.Get("Btn_All"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        _btnDeselectAll = new Button { Content = loc.Get("Btn_None"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12, IsEnabled = false };
        _btnSelectAll.Click += (_, _) =>
        {
            foreach (var r in _visibleRules) r.IsSelected = true;
            ApplyFilter(preserveScroll: true, forceRefresh: true);
        };
        _btnDeselectAll.Click += (_, _) =>
        {
            foreach (var r in _allRules) r.IsSelected = false;
            ApplyFilter(preserveScroll: true, forceRefresh: true);
        };

        _selectionSummaryText = new TextBlock
        {
            Text = loc.Format("Rs_SelectionSummaryFmt", 0),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        selLeft.Children.Add(_btnSelectAll);
        selLeft.Children.Add(_btnDeselectAll);
        selLeft.Children.Add(_selectionSummaryText);

        var selRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        _btnExpandAllGroups = new Button
        {
            Content = loc.Get("Rs_BtnExpandAll"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            IsEnabled = false,
            Visibility = Visibility.Collapsed
        };
        _btnExpandAllGroups.Click += (_, _) =>
        {
            foreach (string g in _visibleExpandableProxyGroups)
                _expandedProxyGroups.Add(g);
            ApplyFilter(preserveScroll: true);
        };

        _btnCollapseAllGroups = new Button
        {
            Content = loc.Get("Rs_BtnCollapseAll"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            IsEnabled = false,
            Visibility = Visibility.Collapsed
        };
        _btnCollapseAllGroups.Click += (_, _) =>
        {
            _expandedProxyGroups.Clear();
            ApplyFilter(preserveScroll: true);
        };

        _btnAddProxyGroup = new Button
        {
            Content = loc.Get("Rs_BtnAddProxyGroup"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };
        _btnAddProxyGroup.Click += async (_, _) => await ShowAddProxyGroupDialogAsync();

        _btnToggleAddRule = new Button
        {
            Content = loc.Get("Rs_BtnAddRule"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12
        };

        _btnSortMode = new Button
        {
            Content = loc.Get("Rs_BtnSort"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12
        };
        _btnSortMode.Click += (_, _) => EnterSortMode();

        _btnDeleteSel = new Button
        {
            Content = loc.Get("Rs_BtnDelete"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            IsEnabled = false
        };
        _btnDeleteSel.Click += async (_, _) => await DeleteSelectedRulesAsync();

        _btnSortSave = new Button
        {
            Content = loc.Get("Rs_BtnSave"),
            Padding = new Thickness(14, 3, 14, 3),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Colors.White),
            Visibility = Visibility.Collapsed
        };
        _btnSortSave.Click += async (_, _) => await SaveSortModeAsync();

        _btnSortCancel = new Button
        {
            Content = loc.Get("Rs_BtnCancel"),
            Padding = new Thickness(12, 3, 12, 3),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };
        _btnSortCancel.Click += (_, _) => CancelSortMode();

        _btnEnableSel = new Button
        {
            Content = loc.Get("Ruleset_BtnEnableSelected"),
            Padding = new Thickness(12, 3, 12, 3),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x4D, 0x2B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x2E, 0x9E, 0x44)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Colors.White),
            IsEnabled = false
        };
        _btnEnableSel.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Color.FromArgb(255, 0x28, 0x6E, 0x3B));
        _btnEnableSel.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x3D, 0x22));
        _btnEnableSel.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(Colors.White);
        _btnEnableSel.Resources["ButtonForegroundPressed"] = new SolidColorBrush(Colors.White);

        _btnDisableSel = new Button
        {
            Content = loc.Get("Ruleset_BtnDisableSelected"),
            Padding = new Thickness(12, 3, 12, 3),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x5C, 0x20, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xA9, 0x44, 0x42)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Colors.White),
            IsEnabled = false
        };
        _btnDisableSel.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Color.FromArgb(255, 0x7A, 0x2B, 0x2B));
        _btnDisableSel.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Color.FromArgb(255, 0x4A, 0x18, 0x18));
        _btnDisableSel.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(Colors.White);
        _btnDisableSel.Resources["ButtonForegroundPressed"] = new SolidColorBrush(Colors.White);
        _btnEnableSel.Click += async (_, _) => await SetSelectedRulesEnabledAsync(true);
        _btnDisableSel.Click += async (_, _) => await SetSelectedRulesEnabledAsync(false);

        _scheduleBtnLabel = new TextBlock
        {
            Text = loc.Get("Rs_BtnSchedule"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _btnSchedule = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "\uE823", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    _scheduleBtnLabel
                }
            },
            Padding = new Thickness(10, 3, 10, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(_btnSchedule, loc.Get("Rs_BtnScheduleTip"));
        DragCursorHelper.SetCursor(_btnSchedule, HandCursor);
        _btnSchedule.Click += async (_, _) => await ShowScheduleDialogAsync();
        UpdateScheduleButtonVisual();

        _btnReloadAllProviders = new Button
        {
            Content = new FontIcon { Glyph = "\uE72C", FontSize = 12 },
            Padding = new Thickness(8, 4, 8, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(_btnReloadAllProviders, loc.Get("Rs_RefreshAllTip"));
        DragCursorHelper.SetCursor(_btnReloadAllProviders, HandCursor);
        _btnReloadAllProviders.Click += async (_, _) => await ReloadAllProvidersAsync();

        selRight.Children.Add(_btnExpandAllGroups);
        selRight.Children.Add(_btnCollapseAllGroups);
        selRight.Children.Add(_btnAddProxyGroup);
        selRight.Children.Add(_btnToggleAddRule);
        selRight.Children.Add(_btnSortMode);
        selRight.Children.Add(_btnDeleteSel);
        selRight.Children.Add(_btnSortSave);
        selRight.Children.Add(_btnSortCancel);
        selRight.Children.Add(_btnEnableSel);
        selRight.Children.Add(_btnDisableSel);
        selRight.Children.Add(_btnSchedule);
        selRight.Children.Add(_btnReloadAllProviders);

        Grid.SetColumn(selLeft, 0);
        Grid.SetColumn(selRight, 1);
        selBar.Children.Add(selLeft);
        selBar.Children.Add(selRight);

        // 2: ルール追加バー（スクショ準拠の角丸ダークカード）
        _cbAddRuleType = new ComboBox
        {
            ItemsSource = SupportedRuleTypes,
            SelectedIndex = 1, // DOMAIN-SUFFIX
            MinWidth = 175,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tbAddRulePayload = new TextBox
        {
            PlaceholderText = loc.Get("Rs_AddPayloadPlaceholder"),
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _cbAddRuleTarget = new ComboBox
        {
            MinWidth = 150,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _cbAddRuleSection = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 240,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            PlaceholderText = loc.Get("Rs_AddSectionPlaceholder"),
            VerticalAlignment = VerticalAlignment.Center
        };
        _btnConfirmAdd = new Button
        {
            Content = loc.Get("Rs_BtnAdd"),
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Colors.White)
        };
        _btnConfirmAdd.Click += async (_, _) => await AddRuleAsync();

        var btnHideAdd = new Button
        {
            Content = "×",
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 12
        };
        btnHideAdd.Click += (_, _) =>
        {
            if (_addRuleBar is not null)
                _addRuleBar.Visibility = Visibility.Collapsed;
        };

        var addGrid = new Grid { ColumnSpacing = 8 };
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Type
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Payload
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Target
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Section
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Add
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Close
        Grid.SetColumn(_cbAddRuleType, 0);
        Grid.SetColumn(_tbAddRulePayload, 1);
        Grid.SetColumn(_cbAddRuleTarget, 2);
        Grid.SetColumn(_cbAddRuleSection, 3);
        Grid.SetColumn(_btnConfirmAdd, 4);
        Grid.SetColumn(btnHideAdd, 5);
        addGrid.Children.Add(_cbAddRuleType);
        addGrid.Children.Add(_tbAddRulePayload);
        addGrid.Children.Add(_cbAddRuleTarget);
        addGrid.Children.Add(_cbAddRuleSection);
        addGrid.Children.Add(_btnConfirmAdd);
        addGrid.Children.Add(btnHideAdd);

        _addRuleBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x26, 0x33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x33, 0x41, 0x55)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8, 10, 8),
            Visibility = Visibility.Collapsed,
            Child = addGrid
        };
        _btnToggleAddRule.Click += (_, _) =>
        {
            bool show = _addRuleBar.Visibility != Visibility.Visible;
            _addRuleBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) RefreshAddRuleOptions();
        };

        // 3: カード型ルール一覧
        _rulesListView = new ListView
        {
            ItemsSource = _visibleItems,
            SelectionMode = ListViewSelectionMode.None,
            ItemTemplate = (DataTemplate)XamlReader.Load(
                """<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"><Border HorizontalAlignment="Stretch" /></DataTemplate>""")
        };
        _rulesListView.ContainerContentChanging += OnContainerContentChanging;

        var listBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1A, 0x1A, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 6, 2, 6),
            Child = _rulesListView
        };

        // 4: 下部ステータス & 閉じるボタン
        var bottomBar = new Grid();
        bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statusText = new TextBlock
        {
            Text = loc.Get("Ruleset_LoadingDefault"),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB8, 0xB8, 0xBE)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        _btnClose = new Button
        {
            Content = loc.Get("Menu_TabClose"),
            MinWidth = 88,
            Padding = new Thickness(14, 4, 14, 4),
            FontSize = 12
        };
        _btnClose.Click += (_, _) => _window.Close();

        Grid.SetColumn(_statusText, 0);
        Grid.SetColumn(_btnClose, 1);
        bottomBar.Children.Add(_statusText);
        bottomBar.Children.Add(_btnClose);

        Grid.SetRow(topBar, 0);
        Grid.SetRow(selBar, 1);
        Grid.SetRow(_addRuleBar, 2);
        Grid.SetRow(listBorder, 3);
        Grid.SetRow(bottomBar, 4);
        root.Children.Add(topBar);
        root.Children.Add(selBar);
        root.Children.Add(_addRuleBar);
        root.Children.Add(listBorder);
        root.Children.Add(bottomBar);

        var contentFrame = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x1E, 0x1E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1),
            Child = root
        };
        Grid.SetRow(tabStripBorder, 0);
        Grid.SetRow(contentFrame, 1);
        outerRoot.Children.Add(tabStripBorder);
        outerRoot.Children.Add(contentFrame);

        _window.Content = outerRoot;
        int initWidth = settings is { RulesetWindowWidth: >= 480 and <= 4096 } ? (int)Math.Round(settings.RulesetWindowWidth) : 980;
        int initHeight = settings is { RulesetWindowHeight: >= 360 and <= 4096 } ? (int)Math.Round(settings.RulesetWindowHeight) : 760;
        DarkWindowHelper.InitializeDarkWindow(_window, outerRoot, initWidth, initHeight, ownerWindow);
        if (_window.AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = true;

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        if (_scheduler is not null)
            _scheduler.ScheduleRunCompleted += OnScheduleRunCompleted;
        outerRoot.Loaded += async (_, _) => await LoadRulesAsync();
    }

    private void SwitchTopTab(string tab)
    {
        if (string.Equals(_activeTopTab, tab, StringComparison.Ordinal)) return;
        if (_isSortMode) CancelSortMode();
        _activeTopTab = tab;
        UpdateTopTabVisuals();
        ApplyFilter(preserveScroll: false);
    }

    private void UpdateTopTabVisuals()
    {
        bool isProxyTab = _activeTopTab == "PROXY_GROUPS";
        var activeBg = new SolidColorBrush(Color.FromArgb(255, 0x33, 0x33, 0x37));
        var activeBorder = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xF0, 0xF0));
        var inactiveBg = new SolidColorBrush(Color.FromArgb(255, 0x26, 0x26, 0x29));
        var inactiveBorder = new SolidColorBrush(Colors.Transparent);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA6));

        _btnTabRules.Background = !isProxyTab ? activeBg : inactiveBg;
        _btnTabRules.BorderBrush = !isProxyTab ? activeBorder : inactiveBorder;
        _txtTabRules.Foreground = !isProxyTab ? activeFg : inactiveFg;
        _txtTabRules.FontWeight = !isProxyTab ? FontWeights.SemiBold : FontWeights.Normal;

        _btnTabProxyGroups.Background = isProxyTab ? activeBg : inactiveBg;
        _btnTabProxyGroups.BorderBrush = isProxyTab ? activeBorder : inactiveBorder;
        _txtTabProxyGroups.Foreground = isProxyTab ? activeFg : inactiveFg;
        _txtTabProxyGroups.FontWeight = isProxyTab ? FontWeights.SemiBold : FontWeights.Normal;

        _segBorder.Visibility = isProxyTab ? Visibility.Collapsed : Visibility.Visible;
        _btnExpandAllGroups.Visibility = isProxyTab && !_isSortMode ? Visibility.Visible : Visibility.Collapsed;
        _btnCollapseAllGroups.Visibility = isProxyTab && !_isSortMode ? Visibility.Visible : Visibility.Collapsed;
        _btnAddProxyGroup.Visibility = isProxyTab && !_isSortMode ? Visibility.Visible : Visibility.Collapsed;
        _btnSortMode.Visibility = !isProxyTab && !_isSortMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleProxyGroupExpanded(string groupName)
    {
        if (!_expandedProxyGroups.Add(groupName))
            _expandedProxyGroups.Remove(groupName);
        ApplyFilter(preserveScroll: true);
    }

    private static Button CreateSegmentButton(string text) => new()
    {
        Content = text,
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(12, 4, 12, 4),
        FontSize = 12,
        BorderThickness = new Thickness(0),
        Background = new SolidColorBrush(Colors.Transparent),
        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA6))
    };

    public void Show() => _window.Activate();
    public void Close() => _window.Close();

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (IsClosed) return;
        _window.DispatcherQueue.TryEnqueue(ApplyLocalization);
    }

    private void ApplyLocalization()
    {
        if (_window.Content is FrameworkElement root)
            DarkWindowHelper.ApplyLanguageFont(root);
        var loc = LocalizationService.Instance;
        _window.Title = loc.Get("Ruleset_DialogTitle");
        _btnReload.Content = loc.Get("Btn_Update");
        _btnSelectAll.Content = loc.Get("Btn_All");
        _btnDeselectAll.Content = loc.Get("Btn_None");
        _btnToggleAddRule.Content = loc.Get("Rs_BtnAddRule");
        _btnSortMode.Content = loc.Get("Rs_BtnSort");
        _btnDeleteSel.Content = loc.Get("Rs_BtnDelete");
        _btnSortSave.Content = loc.Get("Rs_BtnSave");
        _btnSortCancel.Content = loc.Get("Rs_BtnCancel");
        _btnEnableSel.Content = loc.Get("Ruleset_BtnEnableSelected");
        _btnDisableSel.Content = loc.Get("Ruleset_BtnDisableSelected");
        _btnConfirmAdd.Content = loc.Get("Rs_BtnAdd");
        _btnClose.Content = loc.Get("Menu_TabClose");
        _tbAddRulePayload.PlaceholderText = loc.Get("Rs_AddPayloadPlaceholder");
        _cbAddRuleSection.PlaceholderText = loc.Get("Rs_AddSectionPlaceholder");
        _btnExpandAllGroups.Content = loc.Get("Rs_BtnExpandAll");
        _btnCollapseAllGroups.Content = loc.Get("Rs_BtnCollapseAll");
        _btnAddProxyGroup.Content = loc.Get("Rs_BtnAddProxyGroup");
        _scheduleBtnLabel.Text = loc.Get("Rs_BtnSchedule");
        ToolTipService.SetToolTip(_btnSchedule, loc.Get("Rs_BtnScheduleTip"));
        ToolTipService.SetToolTip(_btnReloadAllProviders, loc.Get("Rs_RefreshAllTip"));

        ApplyFilter(preserveScroll: true, forceRefresh: true);
        if (_allRules.Count > 0)
        {
            int rsCount = _allRules.Count(r => r.IsRuleSet);
            _statusText.Text = loc.Format("Rs_LoadedFmt", _allRules.Count, rsCount);
        }
    }

    private ScrollViewer? GetListScrollViewer()
    {
        if (_listScrollViewer is not null) return _listScrollViewer;
        _listScrollViewer = FindChildScrollViewer(_rulesListView);
        return _listScrollViewer;
    }

    private static ScrollViewer? FindChildScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var found = FindChildScrollViewer(child);
            if (found is not null) return found;
        }
        return null;
    }

    private async Task LoadRulesAsync()
    {
        var loc = LocalizationService.Instance;
        string url = _getRouterUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            _statusText.Text = loc.Get("Conn_SummaryNoUrl");
            return;
        }

        double savedOffset = GetListScrollViewer()?.VerticalOffset ?? 0;

        try
        {
            _statusText.Text = loc.Get("Ruleset_LoadingDefault");
            var rules = await _routerApi.FetchRulesWithProvidersAsync(url, _getRouterSecret());

            _yamlProxyGroupOrder.Clear();
            _yamlSectionNames.Clear();
            if (RouterSshService.HasSavedConfig())
            {
                try
                {
                    var (meta, groupNames) = await _sshService.ReadActiveRulesAndGroupsMetaAsync(url);
                    foreach (var m in meta)
                    {
                        if (!string.IsNullOrWhiteSpace(m.SectionName) && !_yamlSectionNames.Contains(m.SectionName, StringComparer.Ordinal))
                            _yamlSectionNames.Add(m.SectionName);
                    }

                    if (meta.Count == rules.Count)
                    {
                        for (int i = 0; i < rules.Count; i++)
                        {
                            rules[i].SectionName = meta[i].SectionName;
                            rules[i].RawRuleLine = meta[i].RawRuleLine;
                        }
                    }
                    else if (meta.Count > 0)
                    {
                        // 件数が一時的にズレている場合でもペイロード照合で可能な限りセクション名を復元する
                        int metaIdx = 0;
                        for (int i = 0; i < rules.Count; i++)
                        {
                            string p = rules[i].Payload;
                            for (int j = metaIdx; j < meta.Count; j++)
                            {
                                if (string.IsNullOrEmpty(p) || meta[j].RawRuleLine.Contains(p, StringComparison.OrdinalIgnoreCase))
                                {
                                    rules[i].SectionName = meta[j].SectionName;
                                    rules[i].RawRuleLine = meta[j].RawRuleLine;
                                    metaIdx = j + 1;
                                    break;
                                }
                            }
                        }
                    }
                    _yamlProxyGroupOrder.AddRange(groupNames);
                }
                catch
                {
                    // セクション見出し・プロキシグループ順の取得失敗時は分類なしで一覧を表示
                }
            }

            _allRules.Clear();
            _allRules.AddRange(rules);
            ApplyFilter(preserveScroll: true, restoreOffset: savedOffset);

            if (_addRuleBar.Visibility == Visibility.Visible)
                RefreshAddRuleOptions();

            int rsCount = _allRules.Count(r => r.IsRuleSet);
            _statusText.Text = LocalizationService.Instance.Format("Rs_LoadedFmt", _allRules.Count, rsCount);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private List<string> GetAvailableTargetProxies()
    {
        var targets = new List<string> { "DIRECT", "REJECT", "REJECT-DROP", "PASS" };
        foreach (string g in _yamlProxyGroupOrder)
        {
            if (!string.IsNullOrWhiteSpace(g)
                && !targets.Contains(g, StringComparer.Ordinal))
            {
                targets.Add(g);
            }
        }
        foreach (var r in _allRules)
        {
            if (!string.IsNullOrWhiteSpace(r.ProxyTarget)
                && !targets.Contains(r.ProxyTarget, StringComparer.Ordinal))
            {
                targets.Add(r.ProxyTarget);
            }
        }
        return targets;
    }

    private void RefreshAddRuleOptions()
    {
        string? prevTarget = _cbAddRuleTarget.SelectedItem as string;
        var targets = GetAvailableTargetProxies();
        _cbAddRuleTarget.ItemsSource = targets;
        _cbAddRuleTarget.SelectedItem = prevTarget is not null && targets.Contains(prevTarget)
            ? prevTarget
            : targets[0];

        string? prevSec = _cbAddRuleSection.SelectedItem as string;
        var sections = new List<string>();
        var seenSec = new HashSet<string>(StringComparer.Ordinal);
        foreach (string s in _yamlSectionNames)
        {
            if (!string.IsNullOrWhiteSpace(s) && seenSec.Add(s))
                sections.Add(s);
        }
        foreach (var r in _allRules)
        {
            if (!string.IsNullOrWhiteSpace(r.SectionName) && seenSec.Add(r.SectionName))
                sections.Add(r.SectionName);
        }
        _cbAddRuleSection.ItemsSource = sections;
        _cbAddRuleSection.SelectedItem = prevSec is not null && sections.Contains(prevSec)
            ? prevSec
            : (sections.Count > 0 ? sections[0] : null);
    }

    private async Task AddRuleAsync()
    {
        if (!RouterSshService.HasSavedConfig())
        {
            _statusText.Text = LocalizationService.Instance.Get("Ssh_ConfigMissing");
            return;
        }

        string ruleType = _cbAddRuleType.SelectedItem as string ?? "DOMAIN-SUFFIX";
        string payload = _tbAddRulePayload.Text.Trim();
        string target = _cbAddRuleTarget.SelectedItem as string ?? "DIRECT";
        string? section = _cbAddRuleSection.SelectedItem as string;

        var loc = LocalizationService.Instance;
        if (string.IsNullOrWhiteSpace(payload))
        {
            _statusText.Text = loc.Get("Rs_StatusEnterPayload");
            return;
        }

        string ruleLine = $"{ruleType},{payload},{target}";
        try
        {
            // RULE-SET のペイロードに URL が直接入力された場合は、rule-providers への自動登録＋RULE-SET 追加を行う
            if (string.Equals(ruleType, "RULE-SET", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(payload, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                string suggestedName = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
                if (string.IsNullOrWhiteSpace(suggestedName)) suggestedName = "CustomRuleSet";

                string format = uri.AbsolutePath.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase)
                    ? "mrs"
                    : (uri.AbsolutePath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                       || uri.AbsolutePath.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                        ? "yaml"
                        : "text";

                string behavior = await DetectBehaviorFromUrlAsync(payload, format);
                _statusText.Text = loc.Format("Rs_StatusAddingRuleFmt", $"RULE-SET,{suggestedName},{target}");

                var (okUrl, createdName, msgUrl) = await _sshService.AddRuleSetWithProviderToBakYamlAsync(
                    _getRouterUrl(), suggestedName, payload, behavior, format, target, section);
                if (!okUrl)
                {
                    _statusText.Text = loc.Format("Rs_StatusAddRuleErrFmt", msgUrl);
                    return;
                }

                _tbAddRulePayload.Text = "";
                await LoadRulesAsync();
                _statusText.Text = loc.Format("Rs_StatusAddedRuleFmt", $"RULE-SET,{createdName},{target}");
                return;
            }

            _statusText.Text = loc.Format("Rs_StatusAddingRuleFmt", ruleLine);
            var (ok, msg) = await _sshService.AddRuleToBakYamlAsync(_getRouterUrl(), ruleLine, section);
            if (!ok)
            {
                _statusText.Text = loc.Format("Rs_StatusAddRuleErrFmt", msg);
                return;
            }

            _tbAddRulePayload.Text = "";
            await LoadRulesAsync();
            _statusText.Text = loc.Format("Rs_StatusAddedRuleFmt", ruleLine);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private static async Task<string> DetectBehaviorFromUrlAsync(string url, string format)
    {
        if (format == "mrs")
        {
            return url.Contains("ip", StringComparison.OrdinalIgnoreCase) || url.Contains("cidr", StringComparison.OrdinalIgnoreCase)
                ? "ipcidr"
                : "domain";
        }

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(stream);
                int checkedLines = 0;
                int classicalHits = 0;
                int ipHits = 0;
                while (checkedLines < 20 && await reader.ReadLineAsync() is { } line)
                {
                    string t = line.Trim().TrimStart('-').Trim().Trim('"', '\'');
                    if (string.IsNullOrEmpty(t) || t.StartsWith('#') || t.StartsWith("payload:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    checkedLines++;
                    if (t.Contains(','))
                    {
                        classicalHits++;
                        continue;
                    }
                    int slash = t.IndexOf('/');
                    string hostPart = slash > 0 ? t[..slash] : t;
                    if (System.Net.IPAddress.TryParse(hostPart, out _))
                        ipHits++;
                }

                if (checkedLines > 0)
                {
                    if (classicalHits > 0) return "classical";
                    if (ipHits * 2 >= checkedLines) return "ipcidr";
                    return "domain";
                }
            }
        }
        catch { /* プレビュー取得失敗時はフォールバック */ }

        return "classical";
    }

    private void EnterSortMode()
    {
        if (_allRules.Count == 0) return;
        if (!RouterSshService.HasSavedConfig())
        {
            _statusText.Text = LocalizationService.Instance.Get("Ssh_ConfigMissing");
            return;
        }
        var loc = LocalizationService.Instance;
        if (_allRules.Any(r => string.IsNullOrWhiteSpace(r.RawRuleLine)))
        {
            _statusText.Text = loc.Get("Rs_StatusSortNoRaw");
            return;
        }

        double savedOffset = GetListScrollViewer()?.VerticalOffset ?? 0;
        _sortSnapshot = _allRules.Select(r => (r, r.SectionName)).ToList();
        _isSortMode = true;

        _filterCategory = "ALL";
        _searchQuery = "";
        _searchBox.Text = "";
        _addRuleBar.Visibility = Visibility.Collapsed;

        SetSortModeControls(true);

        ApplyFilter(preserveScroll: true, forceRefresh: true);
        _statusText.Text = loc.Get("Rs_StatusSortHint");
    }

    private void CancelSortMode()
    {
        _allRules.Clear();
        foreach (var (rule, sectionName) in _sortSnapshot)
        {
            rule.SectionName = sectionName;
            _allRules.Add(rule);
        }
        _sortSnapshot.Clear();
        ExitSortModeUi();
        ApplyFilter(preserveScroll: true, forceRefresh: true);
        _statusText.Text = LocalizationService.Instance.Get("Rs_StatusSortCancelled");
    }

    private async Task SaveSortModeAsync()
    {
        var loc = LocalizationService.Instance;
        var ordered = new List<(string SectionName, string RawRuleLine)>(_allRules.Count);
        string currentSection = "";
        foreach (var item in _visibleItems)
        {
            if (item is RuleSectionHeader h)
                currentSection = h.Title;
            else if (item is RouterRuleEntryViewModel r)
            {
                r.SectionName = currentSection;
                ordered.Add((currentSection, r.RawRuleLine));
            }
        }

        try
        {
            _statusText.Text = loc.Get("Rs_StatusSortSaving");
            var (ok, msg) = await _sshService.SaveReorderedRulesToBakYamlAsync(_getRouterUrl(), ordered);
            if (!ok)
            {
                _statusText.Text = loc.Format("Rs_StatusSortSaveErrFmt", msg);
                return;
            }

            _sortSnapshot.Clear();
            ExitSortModeUi();
            await LoadRulesAsync();
            _statusText.Text = loc.Get("Rs_StatusSortSaved");
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private void ExitSortModeUi()
    {
        _autoScrollTimer.Stop();
        _isSortMode = false;
        _isDraggingCard = false;
        _isAnimatingDrop = false;
        _dragPointerId = null;
        _dragCard = null;
        _dragContainer = null;
        _dragEntry = null;
        ResetAllSortVisuals();
        SetSortModeControls(false);
    }

    private void SetSortModeControls(bool sorting)
    {
        _btnSortMode.Visibility = (!sorting && _activeTopTab != "PROXY_GROUPS") ? Visibility.Visible : Visibility.Collapsed;
        _btnExpandAllGroups.Visibility = (!sorting && _activeTopTab == "PROXY_GROUPS") ? Visibility.Visible : Visibility.Collapsed;
        _btnCollapseAllGroups.Visibility = (!sorting && _activeTopTab == "PROXY_GROUPS") ? Visibility.Visible : Visibility.Collapsed;
        _btnAddProxyGroup.Visibility = (!sorting && _activeTopTab == "PROXY_GROUPS") ? Visibility.Visible : Visibility.Collapsed;
        _btnDeleteSel.Visibility = sorting ? Visibility.Collapsed : Visibility.Visible;
        _btnToggleAddRule.Visibility = sorting ? Visibility.Collapsed : Visibility.Visible;
        _btnEnableSel.Visibility = sorting ? Visibility.Collapsed : Visibility.Visible;
        _btnDisableSel.Visibility = sorting ? Visibility.Collapsed : Visibility.Visible;
        _btnSchedule.Visibility = sorting ? Visibility.Collapsed : Visibility.Visible;
        _btnReloadAllProviders.Visibility = sorting ? Visibility.Collapsed : Visibility.Visible;
        _btnSortSave.Visibility = sorting ? Visibility.Visible : Visibility.Collapsed;
        _btnSortCancel.Visibility = sorting ? Visibility.Visible : Visibility.Collapsed;

        _btnTabRules.IsEnabled = !sorting;
        _btnTabProxyGroups.IsEnabled = !sorting;
        _btnFilterAll.IsEnabled = !sorting;
        _btnFilterRuleset.IsEnabled = !sorting;
        _btnFilterRule.IsEnabled = !sorting;
        _searchBox.IsEnabled = !sorting;
        _btnReload.IsEnabled = !sorting;
        _btnSelectAll.IsEnabled = !sorting;
        if (sorting) _btnDeselectAll.IsEnabled = false;
    }

    private void SyncOrderFromVisibleItems()
    {
        string currentSection = "";
        int newIdx = 1;
        _allRules.Clear();
        foreach (var item in _visibleItems)
        {
            if (item is RuleSectionHeader h)
                currentSection = h.Title;
            else if (item is RouterRuleEntryViewModel r)
            {
                r.SectionName = currentSection;
                r.Index = newIdx++;
                _allRules.Add(r);
            }
        }
        _visibleRules.Clear();
        _visibleRules.AddRange(_allRules);
    }

    private void OnSortCardPointerPressed(Border card, RouterRuleEntryViewModel entry, PointerRoutedEventArgs e)
    {
        if (!_isSortMode || _isAnimatingDrop || _visibleItems.Count <= 1) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;

        int idx = _visibleItems.IndexOf(entry);
        if (idx < 0) return;
        if (_rulesListView.ContainerFromIndex(idx) is not ListViewItem container) return;

        _dragPointerId = e.Pointer.PointerId;
        _dragCard = card;
        _dragContainer = container;
        _dragEntry = entry;
        _dragStartIndex = idx;
        _dragTargetIndex = idx;
        _dragStartPointerY = e.GetCurrentPoint(_rulesListView).Position.Y;
        _dragCurrentPointerY = _dragStartPointerY;
        _dragStartScrollOffset = GetListScrollViewer()?.VerticalOffset ?? 0;
        _dragCardHeight = container.ActualHeight > 10 ? container.ActualHeight : 66;
        _isDraggingCard = false;

        card.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSortCardPointerMoved(PointerRoutedEventArgs e)
    {
        if (_dragPointerId != e.Pointer.PointerId || _dragContainer is null || _dragCard is null)
            return;

        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            FinishSortDrag(e.Pointer);
            return;
        }

        _dragCurrentPointerY = e.GetCurrentPoint(_rulesListView).Position.Y;
        double currentScroll = GetListScrollViewer()?.VerticalOffset ?? 0;
        double deltaY = (_dragCurrentPointerY - _dragStartPointerY) + (currentScroll - _dragStartScrollOffset);

        if (!_isDraggingCard)
        {
            if (Math.Abs(deltaY) < 4) return;
            BeginSortDragVisuals();
        }

        // 上下端 48px ゾーンでのスムーズ自動スクロール
        const double edgeZone = 48.0;
        double listH = _rulesListView.ActualHeight;
        if (_dragCurrentPointerY < edgeZone)
        {
            double ratio = Math.Clamp((edgeZone - _dragCurrentPointerY) / edgeZone, 0, 1);
            _autoScrollVelocity = -(4.0 + ratio * 14.0);
            if (!_autoScrollTimer.IsRunning) _autoScrollTimer.Start();
        }
        else if (listH > edgeZone * 2 && _dragCurrentPointerY > listH - edgeZone)
        {
            double ratio = Math.Clamp((_dragCurrentPointerY - (listH - edgeZone)) / edgeZone, 0, 1);
            _autoScrollVelocity = 4.0 + ratio * 14.0;
            if (!_autoScrollTimer.IsRunning) _autoScrollTimer.Start();
        }
        else
        {
            _autoScrollVelocity = 0;
            if (_autoScrollTimer.IsRunning) _autoScrollTimer.Stop();
        }

        UpdateSortDragPosition();
        e.Handled = true;
    }

    private void OnAutoScrollTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_isDraggingCard || Math.Abs(_autoScrollVelocity) < 0.1)
        {
            sender.Stop();
            return;
        }

        var sv = GetListScrollViewer();
        if (sv is null)
        {
            sender.Stop();
            return;
        }

        double next = Math.Clamp(sv.VerticalOffset + _autoScrollVelocity, 0, sv.ScrollableHeight);
        if (Math.Abs(next - sv.VerticalOffset) < 0.5)
            return;

        sv.ChangeView(null, next, null, disableAnimation: true);
        UpdateSortDragPosition();
    }

    private void UpdateSortDragPosition()
    {
        if (_dragContainer is null || _itemHeights.Length != _visibleItems.Count) return;

        double currentScroll = GetListScrollViewer()?.VerticalOffset ?? 0;
        double deltaY = (_dragCurrentPointerY - _dragStartPointerY) + (currentScroll - _dragStartScrollOffset);

        int minTarget = _visibleItems.Count > 0 && _visibleItems[0] is RuleSectionHeader ? 1 : 0;
        double minDelta = -SumHeights(minTarget, _dragStartIndex) - 8;
        double maxDelta = SumHeights(_dragStartIndex + 1, _visibleItems.Count) + 8;
        float clampedDelta = (float)Math.Clamp(deltaY, minDelta, maxDelta);

        var dragVisual = ElementCompositionPreview.GetElementVisual(_dragContainer);
        dragVisual.StopAnimation("Translation.Y");
        dragVisual.Properties.InsertVector3("Translation", new Vector3(0f, clampedDelta, 0f));

        int newTarget = ComputeSortTargetIndex(deltaY, minTarget);
        if (newTarget != _dragTargetIndex)
        {
            _dragTargetIndex = newTarget;
            AnimateOtherSortContainers(newTarget);
        }
    }

    private double SumHeights(int fromInclusive, int toExclusive)
    {
        double sum = 0;
        int start = Math.Max(0, fromInclusive);
        int end = Math.Min(_itemHeights.Length, toExclusive);
        for (int i = start; i < end; i++)
            sum += _itemHeights[i];
        return sum;
    }

    private int ComputeSortTargetIndex(double deltaY, int minTarget)
    {
        int count = _visibleItems.Count;
        int target = _dragStartIndex;

        if (deltaY > 0)
        {
            double acc = 0;
            for (int i = _dragStartIndex + 1; i < count; i++)
            {
                double h = _itemHeights[i];
                if (deltaY > acc + h * 0.5)
                {
                    acc += h;
                    target = i;
                }
                else
                {
                    break;
                }
            }
        }
        else if (deltaY < 0)
        {
            double absDelta = -deltaY;
            double acc = 0;
            for (int i = _dragStartIndex - 1; i >= minTarget; i--)
            {
                double h = _itemHeights[i];
                if (absDelta > acc + h * 0.5)
                {
                    acc += h;
                    target = i;
                }
                else
                {
                    break;
                }
            }
        }

        return Math.Clamp(target, minTarget, count - 1);
    }

    private void BeginSortDragVisuals()
    {
        _isDraggingCard = true;
        if (_dragContainer is null || _dragCard is null) return;

        int count = _visibleItems.Count;
        _itemHeights = new double[count];
        for (int i = 0; i < count; i++)
        {
            if (_rulesListView.ContainerFromIndex(i) is ListViewItem item)
            {
                _itemHeights[i] = item.ActualHeight > 8
                    ? item.ActualHeight
                    : (_visibleItems[i] is RuleSectionHeader ? 34 : _dragCardHeight);

                ElementCompositionPreview.SetIsTranslationEnabled(item, true);
                var v = ElementCompositionPreview.GetElementVisual(item);
                v.StopAnimation("Translation");
                v.StopAnimation("Translation.Y");
                v.StopAnimation("Scale");
                v.Properties.InsertVector3("Translation", Vector3.Zero);
                v.Scale = Vector3.One;
                Canvas.SetZIndex(item, i == _dragStartIndex ? 100 : 0);
            }
            else
            {
                _itemHeights[i] = _visibleItems[i] is RuleSectionHeader ? 34 : _dragCardHeight;
            }
        }

        _dragCard.Background = SortCardDraggingBg;
        _dragCard.BorderBrush = SortCardDraggingBorder;

        var dragVisual = ElementCompositionPreview.GetElementVisual(_dragContainer);
        dragVisual.CenterPoint = new Vector3((float)_dragContainer.ActualWidth / 2f, (float)_dragContainer.ActualHeight / 2f, 0f);
        var compositor = dragVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.016f, 1.016f, 1.0f), ease);
        scaleAnim.Duration = TimeSpan.FromMilliseconds(150);
        dragVisual.StartAnimation("Scale", scaleAnim);
    }

    private void AnimateOtherSortContainers(int targetIndex)
    {
        int count = _visibleItems.Count;
        float shift = (float)_dragCardHeight;

        for (int i = 0; i < count; i++)
        {
            if (i == _dragStartIndex) continue;
            if (_rulesListView.ContainerFromIndex(i) is not ListViewItem item) continue;

            ElementCompositionPreview.SetIsTranslationEnabled(item, true);
            float targetY = 0f;
            if (_dragStartIndex < targetIndex && i > _dragStartIndex && i <= targetIndex)
                targetY = -shift;
            else if (_dragStartIndex > targetIndex && i >= targetIndex && i < _dragStartIndex)
                targetY = shift;

            var visual = ElementCompositionPreview.GetElementVisual(item);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, targetY, ease);
            anim.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Translation.Y", anim);
        }
    }

    private void OnSortCardPointerReleased(PointerRoutedEventArgs e)
    {
        if (_dragPointerId == e.Pointer.PointerId)
        {
            FinishSortDrag(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnSortCardPointerCaptureLost(PointerRoutedEventArgs e)
    {
        if (_dragPointerId == e.Pointer.PointerId)
            FinishSortDrag(null);
    }

    private void ResetAllSortVisuals()
    {
        int count = _visibleItems.Count;
        for (int i = 0; i < count; i++)
        {
            if (_rulesListView.ContainerFromIndex(i) is ListViewItem item)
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

    private void FinishSortDrag(Pointer? pointer)
    {
        _autoScrollTimer.Stop();
        _autoScrollVelocity = 0;

        var card = _dragCard;
        var container = _dragContainer;
        var draggedEntry = _dragEntry;
        int startIdx = _dragStartIndex;
        int targetIdx = _dragTargetIndex;
        bool wasDragging = _isDraggingCard;

        if (card is not null && pointer is not null)
            card.ReleasePointerCapture(pointer);

        _dragPointerId = null;
        _dragCard = null;
        _dragContainer = null;
        _dragEntry = null;
        _dragStartIndex = -1;
        _dragTargetIndex = -1;
        _isDraggingCard = false;

        if (!wasDragging || container is null || card is null || draggedEntry is null)
            return;

        _isAnimatingDrop = true;

        float finalY = targetIdx > startIdx
            ? (float)SumHeights(startIdx + 1, targetIdx + 1)
            : targetIdx < startIdx
                ? -(float)SumHeights(targetIdx, startIdx)
                : 0f;

        var dragVisual = ElementCompositionPreview.GetElementVisual(container);
        var compositor = dragVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.2f, 1.0f));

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
            _window.DispatcherQueue.TryEnqueue(() =>
            {
                card.Background = SortCardNormalBg;
                card.BorderBrush = SortCardNormalBorder;

                ResetAllSortVisuals();

                if (targetIdx >= 0 && targetIdx < _visibleItems.Count)
                {
                    int actualStartIdx = _visibleItems.IndexOf(draggedEntry);
                    if (actualStartIdx >= 0 && actualStartIdx != targetIdx)
                    {
                        double savedOffset = GetListScrollViewer()?.VerticalOffset ?? 0;
                        _visibleItems.RemoveAt(actualStartIdx);
                        _visibleItems.Insert(targetIdx, draggedEntry);
                        SyncOrderFromVisibleItems();
                        ApplyFilter(preserveScroll: true, forceRefresh: true);
                    }
                }

                _isAnimatingDrop = false;
            });
        };

        batch.End();
    }

    private static string BuildRuleSearchTarget(RouterRuleEntryViewModel r)
    {
        if (r.Provider is not { } p)
            return $"{r.SectionName} {r.RuleType} {r.Payload} {r.ProxyTarget}";

        string normalizedFmt = p.Format?.Trim().ToLowerInvariant() switch
        {
            "textrule" or "text" or "list" => "list text",
            "mrsrule" or "mrs" => "mrs",
            "yamlrule" or "yaml" or "yml" => "yaml yml",
            string other when !string.IsNullOrEmpty(other) => other,
            _ => ""
        };
        return $"{r.SectionName} {r.RuleType} {r.Payload} {r.ProxyTarget} {normalizedFmt} {p.Behavior} {p.VehicleType} {p.Path} {r.ResolvedRemotePath}";
    }

    private void ApplyFilter(bool preserveScroll = true, double? restoreOffset = null, bool forceRefresh = false)
    {
        Regex? rx = null;
        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            try { rx = new Regex(_searchQuery, RegexOptions.IgnoreCase); }
            catch { rx = null; }
        }

        _visibleRules.Clear();
        _visibleExpandableProxyGroups.Clear();
        var newItems = new List<object>(_allRules.Count + 24);

        if (_activeTopTab == "PROXY_GROUPS")
        {
            var allByGroup = new Dictionary<string, List<RouterRuleEntryViewModel>>(StringComparer.Ordinal);
            var appearanceOrder = new List<string>();
            foreach (var r in _allRules)
            {
                string key = string.IsNullOrWhiteSpace(r.ProxyTarget) ? "(Unknown)" : r.ProxyTarget;
                if (!allByGroup.TryGetValue(key, out var list))
                {
                    list = [];
                    allByGroup[key] = list;
                    appearanceOrder.Add(key);
                }
                list.Add(r);
            }

            // .yaml の proxy-groups 定義順を優先（ルール 0 件のグループも含める）し、
            // proxy-groups に含まれないターゲット（DIRECT / REJECT 等）をルール出現順で末尾に追加
            var orderedGroups = new List<string>(_yamlProxyGroupOrder.Count + appearanceOrder.Count);
            var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (string g in _yamlProxyGroupOrder)
            {
                if (!string.IsNullOrWhiteSpace(g) && added.Add(g))
                    orderedGroups.Add(g);
            }
            foreach (string g in appearanceOrder)
            {
                if (added.Add(g))
                    orderedGroups.Add(g);
            }

            bool hasQuery = !string.IsNullOrWhiteSpace(_searchQuery);
            bool isFirstHeader = true;
            foreach (string g in orderedGroups)
            {
                var groupRules = allByGroup.TryGetValue(g, out var gl) ? gl : [];
                List<RouterRuleEntryViewModel> matchedRules;
                if (!hasQuery)
                {
                    matchedRules = groupRules;
                }
                else
                {
                    bool groupNameMatch = rx is not null
                        ? rx.IsMatch(g)
                        : g.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);

                    if (groupNameMatch)
                    {
                        matchedRules = groupRules;
                    }
                    else
                    {
                        matchedRules = groupRules.Where(r =>
                        {
                            string target = BuildRuleSearchTarget(r);
                            return rx is not null
                                ? rx.IsMatch(target)
                                : target.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                        }).ToList();
                        if (matchedRules.Count == 0) continue;
                    }
                }

                if (matchedRules.Count > 0)
                    _visibleExpandableProxyGroups.Add(g);

                bool isExpanded = matchedRules.Count > 0 && _expandedProxyGroups.Contains(g);
                newItems.Add(new RuleSectionHeader(g, matchedRules.Count, isFirstHeader, IsEditable: false, IsProxyGroup: true, IsExpanded: isExpanded));
                isFirstHeader = false;

                if (isExpanded)
                {
                    foreach (var r in matchedRules)
                    {
                        newItems.Add(r);
                        _visibleRules.Add(r);
                    }
                }
            }
        }
        else
        {
            foreach (var r in _allRules)
            {
                if (_filterCategory == "RULESET" && !r.IsRuleSet) continue;
                if (_filterCategory == "RULE" && r.IsRuleSet) continue;

                if (!string.IsNullOrWhiteSpace(_searchQuery))
                {
                    string target = BuildRuleSearchTarget(r);
                    bool match = rx is not null
                        ? rx.IsMatch(target)
                        : target.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                    if (!match) continue;
                }

                _visibleRules.Add(r);
            }

            bool hasSections = _visibleRules.Any(r => !string.IsNullOrWhiteSpace(r.SectionName));
            if (!hasSections)
            {
                foreach (var r in _visibleRules)
                    newItems.Add(r);
            }
            else
            {
                bool isFirstHeader = true;
                int i = 0;
                while (i < _visibleRules.Count)
                {
                    string sec = _visibleRules[i].SectionName;
                    int j = i + 1;
                    while (j < _visibleRules.Count && string.Equals(_visibleRules[j].SectionName, sec, StringComparison.Ordinal))
                        j++;

                    int count = j - i;
                    if (!string.IsNullOrWhiteSpace(sec))
                    {
                        newItems.Add(new RuleSectionHeader(sec, count, isFirstHeader));
                        isFirstHeader = false;
                    }

                    for (int k = i; k < j; k++)
                        newItems.Add(_visibleRules[k]);

                    i = j;
                }
            }
        }

        if (!preserveScroll || _visibleItems.Count == 0)
        {
            _visibleItems.Clear();
            foreach (var item in newItems)
                _visibleItems.Add(item);
        }
        else
        {
            // Clear() を呼ばず差分パッチすることで ListView のスクロール位置リセット（一瞬先頭に戻る現象）を完全に防ぐ
            int common = Math.Min(_visibleItems.Count, newItems.Count);
            for (int idx = 0; idx < common; idx++)
            {
                bool different = !Equals(_visibleItems[idx], newItems[idx]);
                if (different || (forceRefresh && _rulesListView.ContainerFromIndex(idx) is not null))
                    _visibleItems[idx] = newItems[idx];
            }
            for (int idx = _visibleItems.Count - 1; idx >= newItems.Count; idx--)
                _visibleItems.RemoveAt(idx);
            for (int idx = common; idx < newItems.Count; idx++)
                _visibleItems.Add(newItems[idx]);
        }

        int total = _allRules.Count;
        int rsCount = _allRules.Count(r => r.IsRuleSet);
        int indCount = total - rsCount;
        var allGroupSet = new HashSet<string>(_yamlProxyGroupOrder.Where(g => !string.IsNullOrWhiteSpace(g)), StringComparer.Ordinal);
        foreach (var r in _allRules)
            allGroupSet.Add(string.IsNullOrWhiteSpace(r.ProxyTarget) ? "(Unknown)" : r.ProxyTarget);
        int groupCount = allGroupSet.Count;
        int selCount = _allRules.Count(r => r.IsSelected);

        var loc = LocalizationService.Instance;
        _txtTabRules.Text = $"{loc.Get("Rs_TabRules")} ({total})";
        _txtTabProxyGroups.Text = $"{loc.Get("Rs_TabProxyGroups")} ({groupCount})";
        _btnFilterAll.Content = loc.Format("Rs_FilterAllFmt", total);
        _btnFilterRuleset.Content = $"RuleSet {rsCount}";
        _btnFilterRule.Content = loc.Format("Rs_FilterRuleFmt", indCount);
        UpdateSegmentVisuals();
        UpdateTopTabVisuals();

        // プロキシグループタブの「すべて展開」「すべて折りたたむ」ボタン活性状態
        int expandableCount = _visibleExpandableProxyGroups.Count;
        int expandedCount = _visibleExpandableProxyGroups.Count(g => _expandedProxyGroups.Contains(g));
        _btnExpandAllGroups.IsEnabled = expandableCount > 0 && expandedCount < expandableCount;
        _btnCollapseAllGroups.IsEnabled = expandedCount > 0;

        _selectionSummaryText.Text = loc.Format("Rs_SelectionSummaryFmt", selCount);
        _btnDeselectAll.IsEnabled = selCount > 0;
        _btnDeleteSel.IsEnabled = selCount > 0;
        _btnEnableSel.IsEnabled = selCount > 0;
        _btnDisableSel.IsEnabled = selCount > 0;

        if (preserveScroll && restoreOffset is > 0)
        {
            double targetOffset = restoreOffset.Value;
            var sv = GetListScrollViewer();
            if (sv is not null && Math.Abs(sv.VerticalOffset - targetOffset) > 1.0)
                sv.ChangeView(null, targetOffset, null, disableAnimation: true);
        }
    }

    private void UpdateSegmentVisuals()
    {
        var activeBg = new SolidColorBrush(Color.FromArgb(255, 0xED, 0xED, 0xEF));
        var activeFg = new SolidColorBrush(Color.FromArgb(255, 0x14, 0x14, 0x16));
        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA6));

        (Button Btn, string Cat)[] items =
        [
            (_btnFilterAll, "ALL"),
            (_btnFilterRuleset, "RULESET"),
            (_btnFilterRule, "RULE")
        ];

        foreach (var (btn, cat) in items)
        {
            bool active = _filterCategory == cat;
            btn.Background = active ? activeBg : inactiveBg;
            btn.Foreground = active ? activeFg : inactiveFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private static UIElement CreateProxyTargetDisplay(
        string targetText,
        double fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        Brush foreground)
    {
        var (leadEmoji, cleanName) = RouterProxyGroupItem.SplitLeadingEmoji(targetText);
        string? flagCode = RouterProxyGroupItem.TryExtractFlagCode(leadEmoji);
        var flagSrc = flagCode is not null ? FlagIconHelper.GetCachedFlagSource(flagCode) : null;
        if (flagSrc is not null)
        {
            return new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Image
                    {
                        Source = flagSrc,
                        Width = 15,
                        Height = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = cleanName,
                        Foreground = foreground,
                        FontSize = fontSize,
                        FontWeight = fontWeight,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
        }

        return new TextBlock
        {
            Text = targetText,
            Foreground = foreground,
            FontSize = fontSize,
            FontWeight = fontWeight,
            IsColorFontEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
        {
            if (args.ItemContainer?.ContentTemplateRoot is Border recycledBorder)
                recycledBorder.Child = null;
            return;
        }
        if (args.ItemContainer is not ListViewItem lvi || lvi.ContentTemplateRoot is not Border hostBorder) return;

        if (args.Item is RuleSectionHeader header)
        {
            if (header.IsProxyGroup)
            {
                var normalBg = new SolidColorBrush(Color.FromArgb(255, 0x24, 0x24, 0x28));
                var hoverBg = new SolidColorBrush(Color.FromArgb(255, 0x2D, 0x2D, 0x33));
                var expandedBg = new SolidColorBrush(Color.FromArgb(255, 0x27, 0x2A, 0x32));

                var pgCard = new Border
                {
                    Background = header.IsExpanded ? expandedBg : normalBg,
                    BorderBrush = new SolidColorBrush(header.IsExpanded
                        ? Color.FromArgb(255, 0x35, 0x62, 0x88)
                        : Color.FromArgb(255, 0x36, 0x36, 0x3E)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 12, 7),
                    Margin = new Thickness(0, header.IsFirst ? 2 : 6, 4, header.IsExpanded ? 4 : 2)
                };

                var pgGrid = new Grid { ColumnSpacing = 8 };
                pgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0: Accent
                pgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1: Icon + Title
                pgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 2: Count badge
                pgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 3: Spacer
                pgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 4: Chevron

                var pgAccent = new Border
                {
                    Width = 3,
                    Height = 16,
                    CornerRadius = new CornerRadius(1.5),
                    Background = new SolidColorBrush(header.IsExpanded
                        ? Color.FromArgb(255, 0x4F, 0xC3, 0xF7)
                        : Color.FromArgb(255, 0x3A, 0x7C, 0xA5)),
                    VerticalAlignment = VerticalAlignment.Center
                };

                var titlePanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var (leadEmoji, cleanName) = RouterProxyGroupItem.SplitLeadingEmoji(header.Title);
                string? flagCode = RouterProxyGroupItem.TryExtractFlagCode(leadEmoji);
                var flagSrc = flagCode is not null ? FlagIconHelper.GetCachedFlagSource(flagCode) : null;
                if (flagSrc is not null)
                {
                    titlePanel.Children.Add(new Image
                    {
                        Source = flagSrc,
                        Width = 16,
                        Height = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    titlePanel.Children.Add(new TextBlock
                    {
                        Text = cleanName,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xEE, 0xEE, 0xF2)),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                else
                {
                    titlePanel.Children.Add(new TextBlock
                    {
                        Text = header.Title,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xEE, 0xEE, 0xF2)),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        IsColorFontEnabled = true,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                var pgCountBadge = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x1B, 0x1B, 0x1E)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3C, 0x3C, 0x44)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(8, 1, 8, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = $"{header.Count}",
                        Foreground = new SolidColorBrush(header.Count > 0
                            ? Color.FromArgb(255, 0x81, 0xD4, 0xFA)
                            : Color.FromArgb(255, 0x7A, 0x7A, 0x82)),
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold
                    }
                };

                var chevron = new TextBlock
                {
                    Text = header.IsExpanded ? "▼" : "▶",
                    Foreground = new SolidColorBrush(header.IsExpanded
                        ? Color.FromArgb(255, 0x81, 0xD4, 0xFA)
                        : Color.FromArgb(255, 0x9E, 0x9E, 0xA6)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = header.Count > 0 ? Visibility.Visible : Visibility.Collapsed
                };

                Grid.SetColumn(pgAccent, 0);
                Grid.SetColumn(titlePanel, 1);
                Grid.SetColumn(pgCountBadge, 2);
                Grid.SetColumn(chevron, 4);
                pgGrid.Children.Add(pgAccent);
                pgGrid.Children.Add(titlePanel);
                pgGrid.Children.Add(pgCountBadge);
                pgGrid.Children.Add(chevron);
                pgCard.Child = pgGrid;

                if (header.Count > 0)
                {
                    DragCursorHelper.SetCursor(pgCard, HandCursor);
                    pgCard.PointerEntered += (_, _) => pgCard.Background = hoverBg;
                    pgCard.PointerExited += (_, _) => pgCard.Background = header.IsExpanded ? expandedBg : normalBg;
                    pgCard.Tapped += (_, e) =>
                    {
                        ToggleProxyGroupExpanded(header.Title);
                        e.Handled = true;
                    };
                }

                hostBorder.Child = pgCard;
                lvi.Padding = new Thickness(0);
                lvi.MinHeight = 0;
                lvi.IsHitTestVisible = true;
                lvi.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                args.Handled = true;
                return;
            }

            var headerGrid = new Grid
            {
                ColumnSpacing = 8,
                Margin = new Thickness(2, header.IsFirst ? 2 : 12, 6, 6)
            };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0: Accent
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1: Title
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 2: Count badge
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3: Edit button
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 4: Line

            var accent = new Border
            {
                Width = 3,
                Height = 14,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x4F, 0xC3, 0xF7)),
                VerticalAlignment = VerticalAlignment.Center
            };
            var title = new TextBlock
            {
                Text = header.Title,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xD4, 0xD4, 0xD8)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var countBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 0x26, 0x26, 0x2A)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x42)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 1, 7, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"{header.Count}",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9E, 0x9E, 0xA6)),
                    FontSize = 11
                }
            };
            var editBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE70F", FontSize = 11 },
                Padding = new Thickness(5, 2, 5, 2),
                MinWidth = 0,
                MinHeight = 0,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9E, 0x9E, 0xA6)),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = (!_isSortMode && header.IsEditable) ? Visibility.Visible : Visibility.Collapsed
            };
            ToolTipService.SetToolTip(editBtn, LocalizationService.Instance.Get("Rs_EditSectionTip"));
            DragCursorHelper.SetCursor(editBtn, HandCursor);
            editBtn.Click += async (_, _) => await EditSectionCommentAsync(header.Title);

            var line = new Border
            {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(255, 0x32, 0x32, 0x38)),
                VerticalAlignment = VerticalAlignment.Center
            };

            Grid.SetColumn(accent, 0);
            Grid.SetColumn(title, 1);
            Grid.SetColumn(countBadge, 2);
            Grid.SetColumn(editBtn, 3);
            Grid.SetColumn(line, 4);
            headerGrid.Children.Add(accent);
            headerGrid.Children.Add(title);
            headerGrid.Children.Add(countBadge);
            headerGrid.Children.Add(editBtn);
            headerGrid.Children.Add(line);

            hostBorder.Child = headerGrid;
            lvi.Padding = new Thickness(0);
            lvi.MinHeight = 0;
            lvi.IsHitTestVisible = true;
            lvi.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            args.Handled = true;
            return;
        }

        if (args.Item is not RouterRuleEntryViewModel entry) return;
        lvi.IsHitTestVisible = true;

        var cardBorder = new Border
        {
            Background = new SolidColorBrush(entry.IsRuleEnabled
                ? Color.FromArgb(255, 0x25, 0x25, 0x26)
                : Color.FromArgb(255, 0x20, 0x20, 0x22)),
            BorderBrush = new SolidColorBrush(entry.IsSelected
                ? Color.FromArgb(255, 0x21, 0x96, 0xF3)
                : Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 4, 6),
            Opacity = entry.IsRuleEnabled ? 1.0 : 0.65
        };

        if (_isSortMode)
        {
            DragCursorHelper.SetCursor(cardBorder, SizeAllCursor);
            cardBorder.PointerPressed += (_, e) => OnSortCardPointerPressed(cardBorder, entry, e);
            cardBorder.PointerMoved += (_, e) => OnSortCardPointerMoved(e);
            cardBorder.PointerReleased += (_, e) => OnSortCardPointerReleased(e);
            cardBorder.PointerCaptureLost += (_, e) => OnSortCardPointerCaptureLost(e);
        }

        var outerStack = new StackPanel { Spacing = 6 };

        var rowGrid = new Grid { ColumnSpacing = 8 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0: CheckBox
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) }); // 1: Index
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 2: Info
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3: Meta & Actions

        FrameworkElement leadingControl;
        if (_isSortMode)
        {
            var grip = new FontIcon
            {
                Glyph = "\uE784",
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x4F, 0xC3, 0xF7)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 2, 0)
            };
            DragCursorHelper.SetCursor(grip, SizeAllCursor);
            leadingControl = grip;
        }
        else
        {
            var cb = new CheckBox
            {
                IsChecked = entry.IsSelected,
                MinWidth = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 0, 0)
            };
            cb.Click += (_, _) =>
            {
                bool newState = cb.IsChecked == true;
                int visIdx = _visibleRules.IndexOf(entry);
                bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                              & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
                if (shift && _lastClickedIndex >= 0 && visIdx >= 0)
                {
                    int start = Math.Min(_lastClickedIndex, visIdx);
                    int end = Math.Max(_lastClickedIndex, visIdx);
                    for (int i = start; i <= end; i++)
                        _visibleRules[i].IsSelected = newState;
                }
                else
                {
                    entry.IsSelected = newState;
                }
                _lastClickedIndex = visIdx;
                ApplyFilter(preserveScroll: true, forceRefresh: true);
            };
            leadingControl = cb;
        }

        var idxTxt = new TextBlock
        {
            Text = entry.Index.ToString(),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x8A, 0x8A, 0x8E)),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };

        // 2行構成のメイン領域（クリックで展開 / 折りたたみ）
        var infoStack = new StackPanel
        {
            Spacing = 5,
            Background = new SolidColorBrush(Colors.Transparent)
        };
        if (entry.IsRuleSet && !_isSortMode)
        {
            DragCursorHelper.SetCursor(infoStack, HandCursor);
            infoStack.Tapped += async (_, _) => await ToggleExpandRuleSetAsync(entry);
        }
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        titleRow.Children.Add(new TextBlock
        {
            Text = $"{entry.RuleType} : ",
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA6)),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = entry.Payload,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xF0, 0xF2)),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (entry.RuleCount > 0)
        {
            titleRow.Children.Add(new TextBlock
            {
                Text = LocalizationService.Instance.Format("Rs_RuleCountFmt", entry.RuleCount),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x4F, 0xC3, 0xF7)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        infoStack.Children.Add(titleRow);

        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var targetBadgeBtn = new Button
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1A, 0x1A, 0x1D)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 2, 10, 2),
            MinWidth = 0,
            MinHeight = 0,
            Content = CreateProxyTargetDisplay(
                entry.ProxyTarget,
                fontSize: 12,
                fontWeight: FontWeights.SemiBold,
                foreground: new SolidColorBrush(Color.FromArgb(255, 0xE6, 0xE6, 0xEA)))
        };
        if (!_isSortMode)
        {
            ToolTipService.SetToolTip(targetBadgeBtn, LocalizationService.Instance.Get("Rs_ChangeTargetTip"));
            DragCursorHelper.SetCursor(targetBadgeBtn, HandCursor);
            targetBadgeBtn.Tapped += (_, e) => e.Handled = true;
            targetBadgeBtn.Click += (_, _) => ShowTargetSelectorFlyout(targetBadgeBtn, entry);
        }
        badgeRow.Children.Add(targetBadgeBtn);
        infoStack.Children.Add(badgeRow);

        // 右側: メタ情報 + 更新（RuleSet）or 編集ペン（個別ルール） + ON/OFF トグル + 展開
        var rightPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            Visibility = _isSortMode ? Visibility.Collapsed : Visibility.Visible
        };

        if (entry.IsRuleSet && entry.Provider is not null)
        {
            string meta = BuildProviderMetaText(entry.Provider);
            if (!string.IsNullOrEmpty(meta))
            {
                rightPanel.Children.Add(new TextBlock
                {
                    Text = meta,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9E, 0x9E, 0xA6)),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var refreshBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                Padding = new Thickness(6, 4, 6, 4),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(refreshBtn, LocalizationService.Instance.Get("Rs_RefreshTip"));
            DragCursorHelper.SetCursor(refreshBtn, HandCursor);
            refreshBtn.Click += async (_, _) => await ReloadSingleProviderAsync(entry);
            rightPanel.Children.Add(refreshBtn);
        }
        else if (!entry.IsRuleSet)
        {
            bool isEditingThis = ReferenceEquals(_editingRuleEntry, entry);
            var editRuleBtn = new Button
            {
                Content = new FontIcon
                {
                    Glyph = "\uE70F",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(isEditingThis
                        ? Color.FromArgb(255, 0x4F, 0xC3, 0xF7)
                        : Color.FromArgb(255, 0xC8, 0xC8, 0xD0))
                },
                Padding = new Thickness(6, 4, 6, 4),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(editRuleBtn, LocalizationService.Instance.Get("Rs_EditRuleTip"));
            DragCursorHelper.SetCursor(editRuleBtn, HandCursor);
            editRuleBtn.Click += (_, _) =>
            {
                var prev = _editingRuleEntry;
                _editingRuleEntry = ReferenceEquals(prev, entry) ? null : entry;
                if (prev is not null && !ReferenceEquals(prev, entry))
                    RefreshItemContainer(prev);
                RefreshItemContainer(entry);
            };
            rightPanel.Children.Add(editRuleBtn);
        }

        // カスタム丸型 ON/OFF トグルボタン（WPF版準拠）
        var toggleBtn = CreatePillToggleButton(entry.IsRuleEnabled);
        DragCursorHelper.SetCursor(toggleBtn, HandCursor);
        toggleBtn.Click += async (_, _) => await SetSingleRuleEnabledAsync(entry, !entry.IsRuleEnabled);
        rightPanel.Children.Add(toggleBtn);

        var expandBtn = new Button
        {
            Content = entry.IsExpanded ? "▼" : "▶",
            Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(entry.IsRuleSet
                ? Color.FromArgb(255, 0xC8, 0xC8, 0xD0)
                : Color.FromArgb(255, 0x55, 0x55, 0x5A)),
            FontSize = 11,
            IsEnabled = entry.IsRuleSet,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (entry.IsRuleSet)
            DragCursorHelper.SetCursor(expandBtn, HandCursor);
        expandBtn.Click += async (_, _) => await ToggleExpandRuleSetAsync(entry);
        rightPanel.Children.Add(expandBtn);

        Grid.SetColumn(leadingControl, 0);
        Grid.SetColumn(idxTxt, 1);
        Grid.SetColumn(infoStack, 2);
        Grid.SetColumn(rightPanel, 3);
        rowGrid.Children.Add(leadingControl);
        rowGrid.Children.Add(idxTxt);
        rowGrid.Children.Add(infoStack);
        rowGrid.Children.Add(rightPanel);
        outerStack.Children.Add(rowGrid);

        if (entry.IsExpanded && entry.IsRuleSet && !_isSortMode)
        {
            outerStack.Children.Add(BuildExpandedRuleSetPanel(entry));
        }
        else if (!entry.IsRuleSet && ReferenceEquals(_editingRuleEntry, entry) && !_isSortMode)
        {
            outerStack.Children.Add(BuildInlineRuleEditPanel(entry));
        }

        cardBorder.Child = outerStack;
        hostBorder.Child = cardBorder;

        lvi.Padding = new Thickness(0);
        lvi.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        args.Handled = true;
    }

    private static Button CreatePillToggleButton(bool isOn)
    {
        var track = new Border
        {
            Width = 42,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(isOn
                ? Color.FromArgb(255, 0x2E, 0xC1, 0x62)
                : Color.FromArgb(255, 0x4E, 0x4E, 0x54)),
            Padding = new Thickness(2),
            Child = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Colors.White),
                HorizontalAlignment = isOn ? HorizontalAlignment.Right : HorizontalAlignment.Left
            }
        };

        return new Button
        {
            Content = track,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static string BuildProviderMetaText(RouterRuleProviderInfo p)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(p.Format))
        {
            string fmt = p.Format.Trim().ToLowerInvariant() switch
            {
                "textrule" or "text" or "list" => "list",
                "mrsrule" or "mrs" => "mrs",
                "yamlrule" or "yaml" => "yaml",
                var other => other
            };
            parts.Add(fmt);
        }
        if (!string.IsNullOrWhiteSpace(p.Behavior))
            parts.Add(p.Behavior);
        if (!string.IsNullOrWhiteSpace(p.VehicleType))
            parts.Add(p.VehicleType);
        string rel = FormatRelativeTime(p.UpdatedAt);
        if (!string.IsNullOrEmpty(rel))
            parts.Add(rel);
        return string.Join(" · ", parts);
    }

    private static bool IsMrsFormat(RouterRuleEntryViewModel entry) =>
        (entry.Provider?.Format?.Contains("mrs", StringComparison.OrdinalIgnoreCase) ?? false)
        || entry.ResolvedRemotePath.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase)
        || (entry.Provider?.Path?.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase) ?? false);

    private static string FormatRelativeTime(string iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (!DateTimeOffset.TryParse(iso, out var dto)) return "";
        return SubscriptionProfile.FormatRelativeTime(dto);
    }

    private UIElement BuildExpandedRuleSetPanel(RouterRuleEntryViewModel entry)
    {
        var loc = LocalizationService.Instance;
        var panel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1B, 0x1B, 0x1D)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x40)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8),
            Margin = new Thickness(68, 2, 0, 0)
        };

        var stack = new StackPanel { Spacing = 6 };

        // サブスク URL 行（ファイルパスの上: テキストボックス + 保存 / キャンセル）
        string originalUrl = (entry.Provider?.Url ?? "").Trim();
        var urlRow = new Grid { ColumnSpacing = 6 };
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var urlLabel = new TextBlock
        {
            Text = "URL:",
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        var urlBox = new TextBox
        {
            Text = originalUrl,
            PlaceholderText = loc.Get("Ruleset_SubUrlPlaceholder"),
            FontSize = 11,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(8, 3, 8, 3),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var saveUrlBtn = new Button
        {
            Content = loc.Get("Rs_BtnSave"),
            IsEnabled = false,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 11,
            Height = 28,
            Padding = new Thickness(10, 2, 10, 2)
        };
        var cancelUrlBtn = new Button
        {
            Content = loc.Get("Rs_BtnCancel"),
            IsEnabled = false,
            FontSize = 11,
            Height = 28,
            Padding = new Thickness(10, 2, 10, 2)
        };

        urlBox.TextChanged += (_, _) =>
        {
            bool dirty = !string.Equals(urlBox.Text.Trim(), originalUrl, StringComparison.Ordinal);
            saveUrlBtn.IsEnabled = dirty;
            cancelUrlBtn.IsEnabled = dirty;
        };
        cancelUrlBtn.Click += (_, _) =>
        {
            urlBox.Text = originalUrl;
            saveUrlBtn.IsEnabled = false;
            cancelUrlBtn.IsEnabled = false;
        };
        saveUrlBtn.Click += async (_, _) =>
        {
            string candidateUrl = urlBox.Text.Trim();
            saveUrlBtn.IsEnabled = false;
            cancelUrlBtn.IsEnabled = false;
            urlBox.IsEnabled = false;
            bool ok = await SaveRuleProviderUrlAsync(entry, candidateUrl);
            urlBox.IsEnabled = true;
            if (ok)
            {
                originalUrl = candidateUrl;
                saveUrlBtn.IsEnabled = false;
                cancelUrlBtn.IsEnabled = false;
            }
            else
            {
                bool dirty = !string.Equals(urlBox.Text.Trim(), originalUrl, StringComparison.Ordinal);
                saveUrlBtn.IsEnabled = dirty;
                cancelUrlBtn.IsEnabled = dirty;
            }
        };

        Grid.SetColumn(urlLabel, 0);
        Grid.SetColumn(urlBox, 1);
        Grid.SetColumn(saveUrlBtn, 2);
        Grid.SetColumn(cancelUrlBtn, 3);
        urlRow.Children.Add(urlLabel);
        urlRow.Children.Add(urlBox);
        urlRow.Children.Add(saveUrlBtn);
        urlRow.Children.Add(cancelUrlBtn);
        stack.Children.Add(urlRow);

        // ヘッダ行（左: リモートパス / 右: 操作ボタン & バッジ）
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pathText = new TextBlock
        {
            Text = string.IsNullOrEmpty(entry.ResolvedRemotePath) ? (entry.Provider?.Path ?? "") : entry.ResolvedRemotePath,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(pathText, 0);
        header.Children.Add(pathText);

        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        Button? saveMrsBtn = null;
        Button? saveTextBtn = null;

        if (entry.IsBinaryMrs)
        {
            if (entry.IsEditingMrs)
            {
                saveMrsBtn = new Button
                {
                    Content = loc.Get("Rs_BtnSave"),
                    IsEnabled = false,
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
                    Foreground = new SolidColorBrush(Colors.White),
                    FontSize = 11,
                    Padding = new Thickness(10, 2, 10, 2)
                };
                var cancelMrsBtn = new Button
                {
                    Content = loc.Get("Rs_BtnCancel"),
                    FontSize = 11,
                    Padding = new Thickness(10, 2, 10, 2)
                };
                cancelMrsBtn.Click += (_, _) =>
                {
                    entry.IsEditingMrs = false;
                    entry.MrsEditText = "";
                    RefreshItemContainer(entry);
                };
                saveMrsBtn.Click += async (_, _) =>
                {
                    saveMrsBtn.IsEnabled = false;
                    cancelMrsBtn.IsEnabled = false;
                    bool saved = await SaveAndApplyMrsRuleSetAsync(entry);
                    if (!saved)
                    {
                        cancelMrsBtn.IsEnabled = true;
                        saveMrsBtn.IsEnabled = true;
                    }
                };

                headerRight.Children.Add(saveMrsBtn);
                headerRight.Children.Add(cancelMrsBtn);
                headerRight.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x4A, 0x32, 0x16)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xB7, 0x4D)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(10, 2, 10, 2),
                    Child = new TextBlock
                    {
                        Text = loc.Get("Ruleset_MrsEditingBadge"),
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xCC, 0x80)),
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold
                    }
                });
            }
            else
            {
                var editMrsBtn = new Button { Content = loc.Get("Btn_Edit"), FontSize = 11, Padding = new Thickness(10, 2, 10, 2) };
                editMrsBtn.Click += (_, _) =>
                {
                    entry.MrsEditText = string.Join('\n', entry.AllEntries);
                    entry.IsEditingMrs = true;
                    RefreshItemContainer(entry);
                };
                headerRight.Children.Add(editMrsBtn);

                var convListBtn = new Button { Content = loc.Get("Ruleset_BtnConvertList"), FontSize = 11, Padding = new Thickness(10, 2, 10, 2) };
                var convYamlBtn = new Button { Content = loc.Get("Ruleset_BtnConvertYaml"), FontSize = 11, Padding = new Thickness(10, 2, 10, 2) };
                convListBtn.Click += async (_, _) =>
                {
                    convListBtn.IsEnabled = false;
                    convYamlBtn.IsEnabled = false;
                    bool ok = await ConvertMrsToTextOrYamlAsync(entry, asYaml: false);
                    if (!ok) { convListBtn.IsEnabled = true; convYamlBtn.IsEnabled = true; }
                };
                convYamlBtn.Click += async (_, _) =>
                {
                    convListBtn.IsEnabled = false;
                    convYamlBtn.IsEnabled = false;
                    bool ok = await ConvertMrsToTextOrYamlAsync(entry, asYaml: true);
                    if (!ok) { convListBtn.IsEnabled = true; convYamlBtn.IsEnabled = true; }
                };
                headerRight.Children.Add(convListBtn);
                headerRight.Children.Add(convYamlBtn);

                headerRight.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x3A, 0x5F)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(10, 2, 10, 2),
                    Child = new TextBlock
                    {
                        Text = loc.Format("Ruleset_MrsReadOnlyCountFmt", entry.AllEntries.Count),
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0x81, 0xD4, 0xFA)),
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold
                    }
                });
            }
        }
        else
        {
            saveTextBtn = new Button
            {
                Content = loc.Get("Rs_BtnSave"),
                IsEnabled = !string.Equals(entry.RawFileContent, entry.OriginalRawFileContent, StringComparison.Ordinal),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
                Foreground = new SolidColorBrush(Colors.White),
                FontSize = 11,
                Padding = new Thickness(10, 3, 10, 3)
            };
            saveTextBtn.Click += async (_, _) =>
            {
                saveTextBtn.IsEnabled = false;
                bool ok = await SaveAndApplyTextRuleSetAsync(entry);
                saveTextBtn.IsEnabled = !ok && !string.Equals(entry.RawFileContent, entry.OriginalRawFileContent, StringComparison.Ordinal);
            };
            headerRight.Children.Add(saveTextBtn);

            bool canConvertMrs = MrsConverterService.IsMrsConvertibleBehavior(entry.Provider?.Behavior);
            var convertMrsBtn = new Button
            {
                Content = loc.Get("Ruleset_BtnConvertMrs"),
                IsEnabled = canConvertMrs,
                FontSize = 11,
                Padding = new Thickness(10, 3, 10, 3)
            };
            ToolTipService.SetToolTip(convertMrsBtn, loc.Get("Ruleset_TipConvertMrs"));
            convertMrsBtn.Click += async (_, _) =>
            {
                convertMrsBtn.IsEnabled = false;
                saveTextBtn.IsEnabled = false;
                bool ok = await ConvertTextRuleSetToMrsAsync(entry);
                if (!ok)
                {
                    convertMrsBtn.IsEnabled = canConvertMrs;
                    saveTextBtn.IsEnabled = !string.Equals(entry.RawFileContent, entry.OriginalRawFileContent, StringComparison.Ordinal);
                }
            };
            headerRight.Children.Add(convertMrsBtn);
        }

        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerRight);
        stack.Children.Add(header);

        if (!string.IsNullOrEmpty(entry.StatusNote))
        {
            stack.Children.Add(new TextBlock
            {
                Text = entry.StatusNote,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF4, 0x87, 0x71)),
                FontSize = 11
            });
        }

        if (entry.IsBinaryMrs && entry.IsEditingMrs)
        {
            string originalMrsText = string.Join('\n', entry.AllEntries);
            string normalizedEdit = (string.IsNullOrEmpty(entry.MrsEditText) ? originalMrsText : entry.MrsEditText)
                .Replace("\r\n", "\n").Replace("\r", "\n");
            entry.MrsEditText = normalizedEdit;

            var mrsEditor = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                MinHeight = 140,
                MaxHeight = 280
            };
            ScrollViewer.SetVerticalScrollBarVisibility(mrsEditor, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(mrsEditor, ScrollBarVisibility.Auto);
            mrsEditor.Text = normalizedEdit;

            if (saveMrsBtn is not null)
                saveMrsBtn.IsEnabled = !string.Equals(normalizedEdit, originalMrsText, StringComparison.Ordinal);

            mrsEditor.TextChanged += (_, _) =>
            {
                string current = mrsEditor.Text.Replace("\r\n", "\n").Replace("\r", "\n");
                entry.MrsEditText = current;
                if (saveMrsBtn is not null)
                    saveMrsBtn.IsEnabled = !string.Equals(current, originalMrsText, StringComparison.Ordinal);
            };

            stack.Children.Add(mrsEditor);
        }
        else if (entry.IsBinaryMrs)
        {
            var filterCountText = new TextBlock
            {
                Text = LocalizationService.Instance.Format("Rs_EntryCountFmt", entry.AllEntries.Count),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            var filterBar = new Grid { ColumnSpacing = 4 };
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var filterBox = new TextBox
            {
                PlaceholderText = loc.Get("Ruleset_EntryFilterTip"),
                Text = entry.EntryFilterText,
                FontSize = 12,
                Height = 28
            };
            var clearBtn = new Button { Content = "×", Height = 28, Padding = new Thickness(8, 0, 8, 0), FontSize = 11 };
            clearBtn.Click += (_, _) => filterBox.Text = "";

            var listBox = new ListView
            {
                MaxHeight = 280,
                ItemsSource = entry.FilteredEntries,
                SelectionMode = ListViewSelectionMode.Extended,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Background = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x16, 0x18)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x33, 0x33, 0x38)),
                BorderThickness = new Thickness(1)
            };

            string? rightClickedItem = null;

            List<string> GetOrderedSelectedEntries()
            {
                var selectedSet = new HashSet<string>(listBox.SelectedItems.OfType<string>(), StringComparer.Ordinal);
                if (selectedSet.Count == 0)
                    return [];

                // クリック順ではなく一覧の表示順でコピーする
                var ordered = new List<string>(selectedSet.Count);
                foreach (var item in entry.FilteredEntries)
                {
                    if (selectedSet.Contains(item))
                        ordered.Add(item);
                }
                return ordered;
            }

            void CopyEntriesToClipboard(IReadOnlyList<string> items)
            {
                if (items.Count == 0) return;
                var dp = new DataPackage();
                dp.SetText(string.Join(Environment.NewLine, items));
                Clipboard.SetContent(dp);
                _statusText.Text = LocalizationService.Instance.Format("Rs_CopiedCountFmt", items.Count);
            }

            listBox.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.C) return;
                bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                             & CoreVirtualKeyStates.Down) != 0;
                if (!ctrl) return;

                var selected = GetOrderedSelectedEntries();
                if (selected.Count > 0)
                {
                    CopyEntriesToClipboard(selected);
                    e.Handled = true;
                }
            };

            listBox.RightTapped += (_, e) =>
            {
                rightClickedItem = (e.OriginalSource as FrameworkElement)?.DataContext as string;
                if (rightClickedItem is not null && !listBox.SelectedItems.Contains(rightClickedItem))
                {
                    listBox.SelectedItems.Clear();
                    listBox.SelectedItems.Add(rightClickedItem);
                }
            };

            var copyItem = new MenuFlyoutItem { Text = $"{loc.Get("Menu_Copy")} (Ctrl+C)" };
            copyItem.Click += (_, _) =>
            {
                var selected = GetOrderedSelectedEntries();
                if (selected.Count > 0)
                {
                    CopyEntriesToClipboard(selected);
                }
                else if (rightClickedItem is not null)
                {
                    CopyEntriesToClipboard((string[])[rightClickedItem]);
                }
            };

            var copyAllItem = new MenuFlyoutItem { Text = loc.Get("Menu_CopyAll") };
            copyAllItem.Click += (_, _) => CopyEntriesToClipboard(entry.FilteredEntries);

            var menuFlyout = new MenuFlyout();
            menuFlyout.Items.Add(copyItem);
            menuFlyout.Items.Add(copyAllItem);
            menuFlyout.Opening += (_, _) =>
            {
                copyItem.IsEnabled = listBox.SelectedItems.Count > 0 || rightClickedItem is not null;
                copyAllItem.IsEnabled = entry.FilteredEntries.Count > 0;
            };
            listBox.ContextFlyout = menuFlyout;

            filterBox.TextChanged += (_, _) =>
            {
                entry.EntryFilterText = filterBox.Text;
                int matched = FilterMrsEntries(entry);
                filterCountText.Text = string.IsNullOrWhiteSpace(entry.EntryFilterText)
                    ? LocalizationService.Instance.Format("Rs_EntryCountFmt", entry.AllEntries.Count)
                    : LocalizationService.Instance.Format("Rs_EntryMatchFmt", matched, entry.AllEntries.Count);
            };

            Grid.SetColumn(filterBox, 0);
            Grid.SetColumn(clearBtn, 1);
            Grid.SetColumn(filterCountText, 2);
            filterBar.Children.Add(filterBox);
            filterBar.Children.Add(clearBtn);
            filterBar.Children.Add(filterCountText);

            stack.Children.Add(filterBar);
            stack.Children.Add(listBox);
        }
        else
        {
            string normalizedContent = entry.RawFileContent.Replace("\r\n", "\n").Replace("\r", "\n");
            entry.RawFileContent = normalizedContent;

            // WinUI 3 の TextBox は AcceptsReturn=false の状態で Text を設定すると
            // 最初の改行以降を切り捨てるため、必ず AcceptsReturn=true の後に Text を設定する。
            var editor = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                MinHeight = 140,
                MaxHeight = 280
            };
            ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
            editor.Text = normalizedContent;

            bool suppressEditorChanged = false;
            editor.TextChanged += (_, _) =>
            {
                if (suppressEditorChanged || editor.IsReadOnly) return;
                entry.RawFileContent = editor.Text.Replace("\r\n", "\n").Replace("\r", "\n");
                if (saveTextBtn is not null)
                    saveTextBtn.IsEnabled = !string.Equals(entry.RawFileContent, entry.OriginalRawFileContent, StringComparison.Ordinal);
            };

            var lines = normalizedContent.Split('\n');
            if (lines.Length >= 20)
            {
                var filterBar = new Grid { ColumnSpacing = 4 };
                filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var filterBox = new TextBox
                {
                    PlaceholderText = loc.Get("Ruleset_EntryFilterTip"),
                    FontSize = 12,
                    Height = 28
                };
                var clearBtn = new Button { Content = "×", Height = 28, Padding = new Thickness(8, 0, 8, 0), FontSize = 11 };
                var countText = new TextBlock
                {
                    Text = loc.Format("Rs_LinesCountFmt", lines.Length),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                clearBtn.Click += (_, _) => filterBox.Text = "";
                filterBox.TextChanged += (_, _) =>
                {
                    string q = filterBox.Text.Trim();
                    var currentLines = entry.RawFileContent.Split('\n');
                    suppressEditorChanged = true;
                    try
                    {
                        if (string.IsNullOrEmpty(q))
                        {
                            editor.IsReadOnly = false;
                            editor.Text = entry.RawFileContent;
                            countText.Text = loc.Format("Rs_LinesCountFmt", currentLines.Length);
                        }
                        else
                        {
                            var matched = currentLines
                                .Where(l => l.Contains(q, StringComparison.OrdinalIgnoreCase))
                                .ToList();
                            editor.IsReadOnly = true;
                            editor.Text = string.Join('\n', matched);
                            countText.Text = loc.Format("Rs_LinesMatchFmt", matched.Count, currentLines.Length);
                        }
                    }
                    finally
                    {
                        suppressEditorChanged = false;
                    }
                };

                Grid.SetColumn(filterBox, 0);
                Grid.SetColumn(clearBtn, 1);
                Grid.SetColumn(countText, 2);
                filterBar.Children.Add(filterBox);
                filterBar.Children.Add(clearBtn);
                filterBar.Children.Add(countText);
                stack.Children.Add(filterBar);
            }

            stack.Children.Add(editor);
        }

        panel.Child = stack;
        return panel;
    }

    private static int FilterMrsEntries(RouterRuleEntryViewModel entry)
    {
        entry.FilteredEntries.Clear();
        string q = entry.EntryFilterText.Trim();
        int matched = 0;
        foreach (string line in entry.AllEntries)
        {
            if (string.IsNullOrEmpty(q) || line.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matched++;
                if (entry.FilteredEntries.Count < 500)
                    entry.FilteredEntries.Add(line);
            }
        }
        return matched;
    }

    private async Task ReloadAllProvidersAsync()
    {
        var providers = _allRules
            .Where(r => r.IsRuleSet && r.Provider is not null)
            .GroupBy(r => r.Provider!.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (providers.Count == 0) return;

        var loc = LocalizationService.Instance;
        string url = _getRouterUrl();
        string? secret = _getRouterSecret();

        _btnReloadAllProviders.IsEnabled = false;
        int okCount = 0;
        int failCount = 0;
        int done = 0;

        try
        {
            _statusText.Text = loc.Format("Rs_StatusRefreshingAllFmt", 0, providers.Count);
            using var sem = new System.Threading.SemaphoreSlim(4);
            var tasks = providers.Select(async entry =>
            {
                await sem.WaitAsync();
                try
                {
                    string providerName = entry.Provider!.Name;
                    bool ok = await _routerApi.ReloadRuleProviderAsync(url, secret, providerName);
                    if (ok)
                    {
                        System.Threading.Interlocked.Increment(ref okCount);
                        var updated = await _routerApi.FetchRuleProviderAsync(url, secret, providerName);
                        _window.DispatcherQueue.TryEnqueue(() =>
                        {
                            _mrsCache.Remove(entry.Payload);
                            entry.RawFileContent = "";
                            if (updated is not null)
                            {
                                entry.Provider = updated;
                                entry.RuleCount = updated.RuleCount;
                                entry.IsBinaryMrs = IsMrsFormat(entry);
                            }
                            RefreshItemContainer(entry);
                        });
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref failCount);
                    }
                }
                catch
                {
                    System.Threading.Interlocked.Increment(ref failCount);
                }
                finally
                {
                    int cur = System.Threading.Interlocked.Increment(ref done);
                    _window.DispatcherQueue.TryEnqueue(() =>
                        _statusText.Text = loc.Format("Rs_StatusRefreshingAllFmt", cur, providers.Count));
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);
            _statusText.Text = loc.Format("Rs_StatusRefreshedAllFmt", okCount, failCount);
        }
        finally
        {
            _btnReloadAllProviders.IsEnabled = true;
        }
    }

    private async Task ReloadSingleProviderAsync(RouterRuleEntryViewModel entry)
    {
        if (entry.Provider is null) return;
        var loc = LocalizationService.Instance;
        try
        {
            string url = _getRouterUrl();
            string? secret = _getRouterSecret();
            string providerName = entry.Provider.Name;

            _statusText.Text = loc.Format("Rs_StatusRefreshingSingleFmt", entry.Payload);
            bool ok = await _routerApi.ReloadRuleProviderAsync(url, secret, providerName);
            _mrsCache.Remove(entry.Payload);
            entry.RawFileContent = "";

            if (!ok)
            {
                _statusText.Text = loc.Format("Rs_StatusRefreshSingleFailFmt", entry.Payload);
                return;
            }

            // 全件再読み込み(_visibleRules.Clear)を行うとスクロール位置が先頭に戻るため、
            // 該当プロバイダのメタ情報のみを取得してその場で更新する。
            var updatedProvider = await _routerApi.FetchRuleProviderAsync(url, secret, providerName);
            if (updatedProvider is not null)
            {
                entry.Provider = updatedProvider;
                entry.RuleCount = updatedProvider.RuleCount;
                entry.IsBinaryMrs = IsMrsFormat(entry);
            }

            if (entry.IsExpanded)
            {
                await LoadExpandedContentAsync(entry);
            }

            RefreshItemContainer(entry);
            _statusText.Text = loc.Format("Rs_StatusRefreshedSingleFmt", entry.Payload);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private async Task ToggleExpandRuleSetAsync(RouterRuleEntryViewModel entry)
    {
        entry.IsExpanded = !entry.IsExpanded;
        if (!entry.IsExpanded)
        {
            entry.IsEditingMrs = false;
            entry.MrsEditText = "";
        }
        entry.IsBinaryMrs = IsMrsFormat(entry);
        if (!entry.IsExpanded || entry.Provider is null)
        {
            RefreshItemContainer(entry);
            return;
        }

        await LoadExpandedContentAsync(entry);
        RefreshItemContainer(entry);
    }

    private async Task LoadExpandedContentAsync(RouterRuleEntryViewModel entry)
    {
        if (entry.Provider is null) return;

        var loc = LocalizationService.Instance;
        string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());

        try
        {
            // /providers/rules API が url を返さない場合は稼働中の YAML から補完する
            if (string.IsNullOrWhiteSpace(entry.Provider.Url) && !entry.IsProviderUrlLoaded)
            {
                entry.IsProviderUrlLoaded = true;
                try
                {
                    string? yamlUrl = await _sshService.ReadRuleProviderUrlFromBakYamlAsync(_getRouterUrl(), entry.Provider.Name);
                    if (!string.IsNullOrWhiteSpace(yamlUrl))
                        entry.Provider.Url = yamlUrl;
                }
                catch { /* YAML 読取失敗時は空欄のまま継続 */ }
            }

            if (string.IsNullOrEmpty(entry.ResolvedRemotePath))
            {
                string? resolved = await _sshService.ResolveRuleProviderRemotePathAsync(host, entry.Provider.Path, entry.Provider.Name);
                if (string.IsNullOrEmpty(resolved))
                {
                    entry.StatusNote = $"{loc.Get("Ruleset_ErrPathNotFound")} (path='{entry.Provider.Path}', name='{entry.Provider.Name}')";
                    return;
                }
                entry.ResolvedRemotePath = resolved;
            }

            entry.IsBinaryMrs = IsMrsFormat(entry);
            entry.StatusNote = "";

            if (entry.IsBinaryMrs)
            {
                if (_mrsCache.TryGetValue(entry.Payload, out var cached))
                {
                    entry.AllEntries.Clear();
                    foreach (var l in cached) entry.AllEntries.Add(l);
                    FilterMrsEntries(entry);
                    _statusText.Text = loc.Format("Ruleset_StatusMrsFromCacheFmt", entry.Payload, cached.Count);
                }
                else
                {
                    string? mihomoPath = _getMihomoPath();
                    if (string.IsNullOrWhiteSpace(mihomoPath) || !File.Exists(mihomoPath))
                    {
                        entry.StatusNote = loc.Get("Ruleset_ErrMihomoNotFound");
                        return;
                    }

                    _statusText.Text = loc.Format("Ruleset_StatusConvertingMrsFmt", entry.Payload);
                    byte[] mrsBytes = await _sshService.ReadRemoteBinaryFileAsync(host, entry.ResolvedRemotePath);
                    var lines = await MrsConverterService.ConvertMrsToEntriesAsync(mihomoPath, mrsBytes, entry.Provider.Behavior);
                    _mrsCache[entry.Payload] = lines;
                    entry.AllEntries.Clear();
                    foreach (var l in lines) entry.AllEntries.Add(l);
                    FilterMrsEntries(entry);
                    _statusText.Text = loc.Format("Ruleset_StatusConvertedMrsFmt", entry.Payload, lines.Count);
                }
            }
            else if (string.IsNullOrEmpty(entry.RawFileContent))
            {
                string text = await _sshService.ReadRemoteTextFileAsync(host, entry.ResolvedRemotePath);
                string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
                entry.RawFileContent = normalized;
                entry.OriginalRawFileContent = normalized;
            }
        }
        catch (Exception ex)
        {
            entry.StatusNote = ex.Message;
        }
    }

    private async Task<bool> SaveRuleProviderUrlAsync(RouterRuleEntryViewModel entry, string newUrl)
    {
        if (entry.Provider is null) return false;
        var loc = LocalizationService.Instance;
        try
        {
            _statusText.Text = loc.Format("Ruleset_StatusSavingUrlFmt", entry.Payload);
            var (ok, msg) = await _sshService.UpdateRuleProviderUrlInBakYamlAsync(_getRouterUrl(), entry.Provider.Name, newUrl);
            if (!ok)
            {
                _statusText.Text = loc.Format("Ruleset_StatusUrlSaveErrFmt", entry.Payload, msg);
                return false;
            }

            entry.Provider.Url = newUrl;
            entry.IsProviderUrlLoaded = true;
            _statusText.Text = loc.Format("Ruleset_StatusUrlSavedFmt", entry.Payload);
            return true;
        }
        catch (Exception ex)
        {
            _statusText.Text = loc.Format("Ruleset_StatusUrlSaveErrFmt", entry.Payload, ex.Message);
            return false;
        }
    }

    private async Task<bool> ApplyLocalRulesetChangesAsync(RouterRuleEntryViewModel entry)
    {
        if (entry.Provider is null) return false;

        // HTTP プロバイダに ReloadRuleProviderAsync を呼ぶと URL から再ダウンロードして上書きが消えるため Hot Reload を使用する
        if (string.Equals(entry.Provider.VehicleType, "HTTP", StringComparison.OrdinalIgnoreCase))
        {
            string? bakPath = await _sshService.ResolveActiveBakYamlPathAsync(_getRouterUrl());
            if (!string.IsNullOrEmpty(bakPath))
            {
                string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());
                var (ok, _) = await _sshService.HotReloadMc3ConfigAsync(host, bakPath);
                return ok;
            }
            return false;
        }

        return await _routerApi.ReloadRuleProviderAsync(_getRouterUrl(), _getRouterSecret(), entry.Provider.Name);
    }

    private async Task<bool> SaveAndApplyMrsRuleSetAsync(RouterRuleEntryViewModel entry)
    {
        if (string.IsNullOrEmpty(entry.ResolvedRemotePath) || entry.Provider is null) return false;
        var loc = LocalizationService.Instance;
        try
        {
            string? mihomoPath = _getMihomoPath();
            if (string.IsNullOrWhiteSpace(mihomoPath) || !File.Exists(mihomoPath))
            {
                entry.StatusNote = loc.Get("Ruleset_ErrMihomoNotFound");
                _statusText.Text = entry.StatusNote;
                return false;
            }

            _statusText.Text = loc.Format("Ruleset_StatusSavingMrsFmt", entry.Payload);
            string normalized = entry.MrsEditText.Replace("\r\n", "\n").Replace("\r", "\n");
            byte[] mrsBytes = await MrsConverterService.ConvertEntriesToMrsAsync(mihomoPath, normalized, entry.Provider.Behavior);

            string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());
            await _sshService.WriteRemoteBinaryFileAsync(host, entry.ResolvedRemotePath, mrsBytes);

            var updatedLines = new List<string>();
            foreach (string raw in normalized.Split('\n'))
            {
                string t = raw.Trim();
                if (!string.IsNullOrEmpty(t) && !t.StartsWith('#'))
                    updatedLines.Add(t);
            }

            _mrsCache[entry.Payload] = updatedLines;
            entry.AllEntries.Clear();
            foreach (var l in updatedLines) entry.AllEntries.Add(l);
            entry.RuleCount = updatedLines.Count;
            entry.Provider.RuleCount = updatedLines.Count;
            FilterMrsEntries(entry);
            entry.IsEditingMrs = false;
            entry.MrsEditText = "";
            entry.StatusNote = "";

            await ApplyLocalRulesetChangesAsync(entry);
            RefreshItemContainer(entry);
            _statusText.Text = loc.Format("Ruleset_StatusMrsSavedFmt", entry.Payload, updatedLines.Count);
            return true;
        }
        catch (Exception ex)
        {
            _statusText.Text = loc.Format("Ruleset_StatusMrsSaveErrFmt", entry.Payload, ex.Message);
            return false;
        }
    }

    private async Task<bool> SaveAndApplyTextRuleSetAsync(RouterRuleEntryViewModel entry)
    {
        if (string.IsNullOrEmpty(entry.ResolvedRemotePath) || entry.Provider is null) return false;
        try
        {
            string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());
            string normalized = entry.RawFileContent.Replace("\r\n", "\n").Replace("\r", "\n");
            await _sshService.WriteRemoteTextFileAsync(host, entry.ResolvedRemotePath, normalized);
            entry.RawFileContent = normalized;
            entry.OriginalRawFileContent = normalized;

            bool ok = await ApplyLocalRulesetChangesAsync(entry);
            _statusText.Text = ok
                ? $"[{entry.Payload}] Saved & reloaded."
                : $"[{entry.Payload}] Saved (reload returned false).";
            return true;
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
            return false;
        }
    }

    private async Task<bool> ConvertTextRuleSetToMrsAsync(RouterRuleEntryViewModel entry)
    {
        if (entry.Provider is null || !MrsConverterService.IsMrsConvertibleBehavior(entry.Provider.Behavior))
            return false;

        var loc = LocalizationService.Instance;
        try
        {
            string? mihomoPath = _getMihomoPath();
            if (string.IsNullOrWhiteSpace(mihomoPath) || !File.Exists(mihomoPath))
            {
                entry.StatusNote = loc.Get("Ruleset_ErrMihomoNotFound");
                _statusText.Text = entry.StatusNote;
                return false;
            }

            string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());
            if (string.IsNullOrEmpty(entry.ResolvedRemotePath))
            {
                string? resolved = await _sshService.ResolveRuleProviderRemotePathAsync(host, entry.Provider.Path, entry.Provider.Name);
                if (string.IsNullOrEmpty(resolved))
                {
                    entry.StatusNote = loc.Get("Ruleset_ErrPathNotFound");
                    _statusText.Text = entry.StatusNote;
                    return false;
                }
                entry.ResolvedRemotePath = resolved;
            }

            _statusText.Text = loc.Format("Ruleset_StatusConvertingToMrsFmt", entry.Payload);

            string sourceContent = string.IsNullOrEmpty(entry.RawFileContent)
                ? await _sshService.ReadRemoteTextFileAsync(host, entry.ResolvedRemotePath)
                : entry.RawFileContent;

            string fmtHint = !string.IsNullOrWhiteSpace(entry.Provider.Format)
                ? entry.Provider.Format
                : entry.ResolvedRemotePath;

            var (mrsBytes, resolvedBehavior, convertedCount, skippedCount) = await MrsConverterService.ConvertRuleSetToMrsAsync(
                mihomoPath, sourceContent, entry.Provider.Behavior, inputFormatHint: fmtHint);

            string newRemoteMrsPath = MrsConverterService.ChangePathToMrs(entry.ResolvedRemotePath);
            await _sshService.WriteRemoteBinaryFileAsync(host, newRemoteMrsPath, mrsBytes);

            string fallbackRelPath = string.IsNullOrWhiteSpace(entry.Provider.Path)
                ? $"./Ruleset/{entry.Provider.Name}.mrs"
                : MrsConverterService.ChangePathToMrs(entry.Provider.Path);

            var (yamlOk, _, yamlMsg) = await _sshService.ConvertRuleProvidersToMrsInBakYamlAsync(
                _getRouterUrl(),
                ((string, string, string?)[])[(entry.Provider.Name, resolvedBehavior, fallbackRelPath)],
                triggerHotReload: true);

            if (!yamlOk)
            {
                _statusText.Text = loc.Format("Ruleset_StatusConvertToMrsErrFmt", entry.Payload, yamlMsg);
                return false;
            }

            // 変換済み .mrs から表示用エントリ一覧を復元してキャッシュへ格納
            var decodedEntries = await MrsConverterService.ConvertMrsToEntriesAsync(mihomoPath, mrsBytes, resolvedBehavior);
            _mrsCache[entry.Payload] = decodedEntries;

            entry.ResolvedRemotePath = newRemoteMrsPath;
            entry.Provider.Path = fallbackRelPath;
            entry.Provider.Format = "mrs";
            entry.Provider.Behavior = resolvedBehavior;
            if (!string.IsNullOrWhiteSpace(entry.Provider.Url)
                && !entry.Provider.Url.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase))
            {
                entry.Provider.VehicleType = "File";
            }
            entry.IsBinaryMrs = true;
            entry.IsEditingMrs = false;
            entry.RawFileContent = "";
            entry.OriginalRawFileContent = "";
            entry.MrsEditText = "";
            entry.StatusNote = "";
            entry.AllEntries.Clear();
            foreach (var l in decodedEntries) entry.AllEntries.Add(l);
            entry.RuleCount = decodedEntries.Count;
            entry.Provider.RuleCount = decodedEntries.Count;
            FilterMrsEntries(entry);

            RefreshItemContainer(entry);
            string baseDone = loc.Format("Ruleset_StatusConvertedToMrsFmt", entry.Payload);
            _statusText.Text = skippedCount > 0
                ? $"{baseDone} ({resolvedBehavior}: {convertedCount}, skipped: {skippedCount})"
                : $"{baseDone} ({resolvedBehavior}: {convertedCount})";
            return true;
        }
        catch (Exception ex)
        {
            _statusText.Text = loc.Format("Ruleset_StatusConvertToMrsErrFmt", entry.Payload, ex.Message);
            return false;
        }
    }

    private async Task<bool> ConvertMrsToTextOrYamlAsync(RouterRuleEntryViewModel entry, bool asYaml)
    {
        if (entry.Provider is null || _window.Content?.XamlRoot is null) return false;

        var loc = LocalizationService.Instance;
        string ext = asYaml ? ".yaml" : ".list";
        string formatName = asYaml ? "yaml" : "text";
        bool isIpCidrSource = string.Equals(entry.Provider.Behavior, "ipcidr", StringComparison.OrdinalIgnoreCase);
        string secondBehavior = isIpCidrSource ? "ipcidr" : "domain";

        var dlg = new ContentDialog
        {
            Title = loc.Format("Ruleset_DlgFromMrsTitleFmt", ext),
            Content = new TextBlock
            {
                Text = loc.Format("Ruleset_DlgFromMrsPromptFmt", entry.Payload, ext),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13
            },
            PrimaryButtonText = "classical",
            SecondaryButtonText = secondBehavior,
            CloseButtonText = loc.Get("Rs_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _window.Content.XamlRoot,
            RequestedTheme = ElementTheme.Dark
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.None)
            return false;

        string targetBehavior = result == ContentDialogResult.Primary ? "classical" : secondBehavior;

        try
        {
            string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());
            if (string.IsNullOrEmpty(entry.ResolvedRemotePath))
            {
                string? resolved = await _sshService.ResolveRuleProviderRemotePathAsync(host, entry.Provider.Path, entry.Provider.Name);
                if (string.IsNullOrEmpty(resolved))
                {
                    _statusText.Text = loc.Get("Ruleset_ErrPathNotFound");
                    return false;
                }
                entry.ResolvedRemotePath = resolved;
            }

            _statusText.Text = loc.Format("Ruleset_StatusConvertingFromMrsFmt", entry.Payload, ext, targetBehavior);

            string convertedText = MrsConverterService.FormatEntriesToRuleSetText(entry.AllEntries, targetBehavior, asYaml);
            string newRemotePath = MrsConverterService.ChangePathExtension(entry.ResolvedRemotePath, ext);
            await _sshService.WriteRemoteTextFileAsync(host, newRemotePath, convertedText);

            string fallbackRelPath = string.IsNullOrWhiteSpace(entry.Provider.Path)
                ? $"./Ruleset/{entry.Provider.Name}{ext}"
                : MrsConverterService.ChangePathExtension(entry.Provider.Path, ext);

            var (ok, msg) = await _sshService.ConvertRuleProviderFromMrsInBakYamlAsync(
                _getRouterUrl(),
                entry.Provider.Name,
                targetBehavior,
                formatName,
                ext,
                fallbackRelPath);

            if (!ok)
            {
                _statusText.Text = loc.Format("Ruleset_StatusConvertFromMrsErrFmt", entry.Payload, ext, msg);
                return false;
            }

            _mrsCache.Remove(entry.Payload);
            entry.ResolvedRemotePath = newRemotePath;
            entry.Provider.Path = fallbackRelPath;
            entry.Provider.Format = formatName;
            entry.Provider.Behavior = targetBehavior;
            if (!string.IsNullOrWhiteSpace(entry.Provider.Url)
                && entry.Provider.Url.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase))
            {
                entry.Provider.VehicleType = "File";
            }
            entry.IsBinaryMrs = false;
            entry.IsEditingMrs = false;
            entry.RawFileContent = convertedText;
            entry.OriginalRawFileContent = convertedText;
            entry.StatusNote = "";

            RefreshItemContainer(entry);
            _statusText.Text = loc.Format("Ruleset_StatusConvertedFromMrsFmt", entry.Payload, ext, targetBehavior);
            return true;
        }
        catch (Exception ex)
        {
            _statusText.Text = loc.Format("Ruleset_StatusConvertFromMrsErrFmt", entry.Payload, ext, ex.Message);
            return false;
        }
    }

    private void UpdateScheduleButtonVisual()
    {
        bool enabled = _settings?.RulesetSchedule?.Enabled == true;
        if (enabled)
        {
            _btnSchedule.Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x3A, 0x5F));
            _btnSchedule.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3));
            _btnSchedule.BorderThickness = new Thickness(1);
            _btnSchedule.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x90, 0xCA, 0xF9));
        }
        else
        {
            _btnSchedule.ClearValue(Control.BackgroundProperty);
            _btnSchedule.ClearValue(Control.BorderBrushProperty);
            _btnSchedule.ClearValue(Control.BorderThicknessProperty);
            _btnSchedule.ClearValue(Control.ForegroundProperty);
        }
    }

    private void OnScheduleRunCompleted(object? sender, string summary)
    {
        if (IsClosed) return;
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            if (IsClosed) return;
            _statusText.Text = summary;
            _mrsCache.Clear();
            await LoadRulesAsync();
        });
    }

    private async Task ShowScheduleDialogAsync()
    {
        if (_window.Content?.XamlRoot is null) return;

        var loc = LocalizationService.Instance;
        var cfg = _settings?.RulesetSchedule ?? new RulesetScheduleConfig();
        cfg.Normalize();

        var toggleEnable = new ToggleSwitch
        {
            Header = loc.Get("Rs_SchedEnable"),
            IsOn = cfg.Enabled
        };

        var cbMode = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12
        };
        cbMode.Items.Add(new ComboBoxItem { Content = loc.Get("Rs_SchedModeDaily"), Tag = "Daily" });
        cbMode.Items.Add(new ComboBoxItem { Content = loc.Get("Rs_SchedModeWeekly"), Tag = "Weekly" });
        cbMode.Items.Add(new ComboBoxItem { Content = loc.Get("Rs_SchedModeMonthly"), Tag = "Monthly" });
        cbMode.Items.Add(new ComboBoxItem { Content = loc.Get("Rs_SchedModeInterval"), Tag = "Interval" });
        cbMode.SelectedIndex = cfg.Mode switch
        {
            "Weekly" => 1,
            "Monthly" => 2,
            "Interval" => 3,
            _ => 0
        };

        var cbWeekday = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
        for (int d = 0; d <= 6; d++)
            cbWeekday.Items.Add(new ComboBoxItem { Content = loc.Get($"Rs_Day_{d}"), Tag = d });
        cbWeekday.SelectedIndex = Math.Clamp(cfg.DayOfWeek, 0, 6);

        var cbDayOfMonth = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
        string daySuffix = loc.Get("Rs_SchedDaySuffix");
        for (int day = 1; day <= 31; day++)
            cbDayOfMonth.Items.Add(new ComboBoxItem { Content = $"{day}{daySuffix}", Tag = day });
        cbDayOfMonth.SelectedIndex = Math.Clamp(cfg.DayOfMonth, 1, 31) - 1;

        var cbHour = new ComboBox { Width = 84, FontSize = 12 };
        for (int h = 0; h < 24; h++)
            cbHour.Items.Add(new ComboBoxItem { Content = h.ToString("00"), Tag = h });
        cbHour.SelectedIndex = Math.Clamp(cfg.Hour, 0, 23);

        var cbMinute = new ComboBox { Width = 84, FontSize = 12 };
        for (int m = 0; m < 60; m += 5)
            cbMinute.Items.Add(new ComboBoxItem { Content = m.ToString("00"), Tag = m });
        int nearestMinIdx = Math.Clamp(cfg.Minute / 5, 0, cbMinute.Items.Count - 1);
        cbMinute.SelectedIndex = nearestMinIdx;

        var nbIntervalHours = new NumberBox
        {
            Value = Math.Clamp(cfg.IntervalHours, 1, 168),
            Minimum = 1,
            Maximum = 168,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 130,
            FontSize = 12
        };

        var rowWeekday = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = loc.Get("Rs_SchedWeekday"), FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)) },
                cbWeekday
            }
        };

        var rowDayOfMonth = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = loc.Get("Rs_SchedDayOfMonth"), FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)) },
                cbDayOfMonth
            }
        };

        var rowTime = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = loc.Get("Rs_SchedTime"), FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)) },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        cbHour,
                        new TextBlock { Text = ":", FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                        cbMinute
                    }
                }
            }
        };

        var rowInterval = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = loc.Get("Rs_SchedInterval"), FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)) },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        nbIntervalHours,
                        new TextBlock { Text = loc.Get("Rs_SchedHoursSuffix"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)) }
                    }
                }
            }
        };

        var toggleAutoMrs = new ToggleSwitch
        {
            Header = loc.Get("Rs_SchedAutoMrs"),
            IsOn = cfg.AutoConvertMrs
        };
        var txtAutoMrsDesc = new TextBlock
        {
            Text = loc.Get("Rs_SchedAutoMrsDesc"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9E, 0x9E, 0xA8))
        };

        var txtNextRun = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x81, 0xD4, 0xFA))
        };
        var txtLastRun = new TextBlock
        {
            Text = cfg.LastRunAt is { } lr
                ? $"{loc.Format("Rs_SchedLastRunFmt", lr.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}{(string.IsNullOrWhiteSpace(cfg.LastRunSummary) ? "" : $"\n{cfg.LastRunSummary}")}"
                : loc.Get("Rs_SchedLastRunNone"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0))
        };

        RulesetScheduleConfig BuildPreviewConfig()
        {
            string mode = (cbMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "Daily";
            int hour = (cbHour.SelectedItem as ComboBoxItem)?.Tag is int h ? h : 4;
            int min = (cbMinute.SelectedItem as ComboBoxItem)?.Tag is int m ? m : 0;
            int dow = (cbWeekday.SelectedItem as ComboBoxItem)?.Tag is int d ? d : 1;
            int dom = (cbDayOfMonth.SelectedItem as ComboBoxItem)?.Tag is int dm ? dm : 1;
            int hours = double.IsNaN(nbIntervalHours.Value) ? 6 : Math.Clamp((int)Math.Round(nbIntervalHours.Value), 1, 168);
            return new RulesetScheduleConfig
            {
                Enabled = toggleEnable.IsOn,
                Mode = mode,
                Hour = hour,
                Minute = min,
                DayOfWeek = dow,
                DayOfMonth = dom,
                IntervalHours = hours,
                AutoConvertMrs = toggleAutoMrs.IsOn,
                LastRunAt = cfg.LastRunAt,
                LastRunSummary = cfg.LastRunSummary
            };
        }

        void RefreshScheduleUi()
        {
            string mode = (cbMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "Daily";
            rowWeekday.Visibility = mode == "Weekly" ? Visibility.Visible : Visibility.Collapsed;
            rowDayOfMonth.Visibility = mode == "Monthly" ? Visibility.Visible : Visibility.Collapsed;
            rowTime.Visibility = mode == "Interval" ? Visibility.Collapsed : Visibility.Visible;
            rowInterval.Visibility = mode == "Interval" ? Visibility.Visible : Visibility.Collapsed;

            var preview = BuildPreviewConfig();
            txtNextRun.Text = preview.Enabled
                ? loc.Format("Rs_SchedNextRunFmt", preview.ComputeNextRun(DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm"))
                : loc.Get("Rs_SchedNextRunDisabled");
        }

        toggleEnable.Toggled += (_, _) => RefreshScheduleUi();
        cbMode.SelectionChanged += (_, _) => RefreshScheduleUi();
        cbWeekday.SelectionChanged += (_, _) => RefreshScheduleUi();
        cbDayOfMonth.SelectionChanged += (_, _) => RefreshScheduleUi();
        cbHour.SelectionChanged += (_, _) => RefreshScheduleUi();
        cbMinute.SelectionChanged += (_, _) => RefreshScheduleUi();
        nbIntervalHours.ValueChanged += (_, _) => RefreshScheduleUi();
        RefreshScheduleUi();

        var btnRunNow = new Button
        {
            Content = loc.Get("Rs_SchedBtnRunNow"),
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 4),
            IsEnabled = _scheduler is not null && !_scheduler.IsRunningNow
        };
        var txtRunNowStatus = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x9C, 0xDC, 0xFE)),
            Visibility = Visibility.Collapsed
        };

        btnRunNow.Click += async (_, _) =>
        {
            if (_scheduler is null) return;
            // 今すぐ実行時は現在の「自動mrs変換」設定を先に反映してから実行する
            if (_settings is not null)
            {
                var updated = BuildPreviewConfig();
                _settings.RulesetSchedule = updated;
                _saveSettings?.Invoke();
                _scheduler.ApplyConfigUpdated();
                UpdateScheduleButtonVisual();
            }

            btnRunNow.IsEnabled = false;
            txtRunNowStatus.Text = loc.Get("Rs_SchedStatusRunning");
            txtRunNowStatus.Visibility = Visibility.Visible;
            try
            {
                var (_, summary) = await _scheduler.RunNowAsync();
                txtRunNowStatus.Text = summary;
                if (_settings?.RulesetSchedule?.LastRunAt is { } lr2)
                {
                    txtLastRun.Text = $"{loc.Format("Rs_SchedLastRunFmt", lr2.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}\n{summary}";
                }
            }
            finally
            {
                btnRunNow.IsEnabled = true;
            }
        };

        var contentPanel = new StackPanel
        {
            Spacing = 10,
            MinWidth = 400,
            Children =
            {
                toggleEnable,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = loc.Get("Rs_SchedMode"), FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)) },
                        cbMode
                    }
                },
                rowWeekday,
                rowDayOfMonth,
                rowTime,
                rowInterval,
                new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x40)), Margin = new Thickness(0, 2, 0, 2) },
                toggleAutoMrs,
                txtAutoMrsDesc,
                new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x40)), Margin = new Thickness(0, 2, 0, 2) },
                txtNextRun,
                txtLastRun,
                btnRunNow,
                txtRunNowStatus
            }
        };

        var dlg = new ContentDialog
        {
            Title = loc.Get("Rs_SchedTitle"),
            Content = contentPanel,
            PrimaryButtonText = loc.Get("Rs_BtnSave"),
            CloseButtonText = loc.Get("Rs_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _window.Content.XamlRoot,
            RequestedTheme = ElementTheme.Dark
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary && _settings is not null)
        {
            _settings.RulesetSchedule = BuildPreviewConfig();
            _saveSettings?.Invoke();
            _scheduler?.ApplyConfigUpdated();
            UpdateScheduleButtonVisual();
        }
    }

    private async Task ShowAddProxyGroupDialogAsync()
    {
        if (_window.Content?.XamlRoot is null) return;

        var loc = LocalizationService.Instance;
        var labelBrush = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC));
        var secBrush = new SolidColorBrush(Color.FromArgb(255, 0x81, 0xD4, 0xFA));
        var reqBrush = new SolidColorBrush(Color.FromArgb(255, 0xF4, 0x87, 0x71));

        StackPanel MakeLabel(string text, bool required = false)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            sp.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = labelBrush });
            if (required)
                sp.Children.Add(new TextBlock { Text = "*", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = reqBrush });
            return sp;
        }

        Border MakeSectionHeader(string title) => new()
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x36, 0x36, 0x3E)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 4, 0, 4),
            Margin = new Thickness(0, 6, 0, 2),
            Child = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = secBrush }
        };

        ComboBox MakeTriBoolCombo()
        {
            var cb = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
            cb.Items.Add(new ComboBoxItem { Content = loc.Get("Rs_PgOptDefault"), Tag = "" });
            cb.Items.Add(new ComboBoxItem { Content = "true", Tag = "true" });
            cb.Items.Add(new ComboBoxItem { Content = "false", Tag = "false" });
            cb.SelectedIndex = 0;
            return cb;
        }

        static bool? ReadTriBool(ComboBox cb) => ((cb.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "true" => true,
            "false" => false,
            _ => null
        };

        static List<string> SplitEntries(string raw)
        {
            var list = new List<string>();
            foreach (string part in raw.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries))
            {
                string t = part.Trim();
                if (!string.IsNullOrEmpty(t))
                    list.Add(t);
            }
            return list;
        }

        // 1. 基本設定
        var tbName = new TextBox { PlaceholderText = loc.Get("Rs_PgPhName"), FontSize = 12 };
        var cbType = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
        foreach (string t in (string[])["select", "url-test", "fallback", "load-balance", "relay", "smart"])
            cbType.Items.Add(t);
        cbType.SelectedIndex = 0;

        // 2. ノード・プロバイダ指定
        var tbProxies = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            PlaceholderText = loc.Get("Rs_PgPhProxies"),
            FontSize = 12,
            MinHeight = 68,
            MaxHeight = 110
        };
        ScrollViewer.SetVerticalScrollBarVisibility(tbProxies, ScrollBarVisibility.Auto);

        var quickInsertCombo = new ComboBox
        {
            PlaceholderText = loc.Get("Rs_PgQuickAddHint"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 11
        };
        var quickTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (string g in (string[])["DIRECT", "REJECT"])
        {
            if (quickTargets.Add(g)) quickInsertCombo.Items.Add(g);
        }
        foreach (string g in _yamlProxyGroupOrder)
        {
            if (!string.IsNullOrWhiteSpace(g) && quickTargets.Add(g))
                quickInsertCombo.Items.Add(g);
        }
        quickInsertCombo.SelectionChanged += (_, _) =>
        {
            if (quickInsertCombo.SelectedItem is string picked && !string.IsNullOrWhiteSpace(picked))
            {
                string cur = tbProxies.Text.TrimEnd();
                tbProxies.Text = string.IsNullOrEmpty(cur) ? picked : $"{cur}\n{picked}";
                quickInsertCombo.SelectedIndex = -1;
            }
        };

        var tbUse = new TextBox { PlaceholderText = loc.Get("Rs_PgPhUse"), FontSize = 12 };
        var chkIncludeAll = new CheckBox { Content = loc.Get("Rs_PgLblIncludeAll"), FontSize = 12, MinHeight = 28 };
        var chkIncludeAllProxies = new CheckBox { Content = loc.Get("Rs_PgLblIncludeAllProxies"), FontSize = 12, MinHeight = 28 };
        var chkIncludeAllProviders = new CheckBox { Content = loc.Get("Rs_PgLblIncludeAllProviders"), FontSize = 12, MinHeight = 28 };
        var tbFilter = new TextBox { PlaceholderText = loc.Get("Rs_PgPhFilter"), FontSize = 12 };
        var tbExcludeFilter = new TextBox { PlaceholderText = loc.Get("Rs_PgPhExcludeFilter"), FontSize = 12 };
        var tbExcludeType = new TextBox { PlaceholderText = loc.Get("Rs_PgPhExcludeType"), FontSize = 12 };

        // 3. 疎通・遅延テスト設定
        var tbUrl = new TextBox { PlaceholderText = loc.Get("Rs_PgPhUrl"), FontSize = 12 };
        var tbInterval = new TextBox { PlaceholderText = "300", FontSize = 12 };
        var tbTimeout = new TextBox { PlaceholderText = "5000", FontSize = 12 };
        var tbTolerance = new TextBox { PlaceholderText = "150", FontSize = 12 };
        var tbMaxFailed = new TextBox { PlaceholderText = "5", FontSize = 12 };
        var tbExpectedStatus = new TextBox { PlaceholderText = loc.Get("Rs_PgPhExpectedStatus"), FontSize = 12 };
        var cbLazy = MakeTriBoolCombo();

        // 4. 負荷分散・Smart 設定
        var cbStrategy = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
        cbStrategy.Items.Add(new ComboBoxItem { Content = loc.Get("Rs_PgOptDefault"), Tag = "" });
        cbStrategy.Items.Add(new ComboBoxItem { Content = "consistent-hashing", Tag = "consistent-hashing" });
        cbStrategy.Items.Add(new ComboBoxItem { Content = "round-robin", Tag = "round-robin" });
        cbStrategy.Items.Add(new ComboBoxItem { Content = "sticky-sessions", Tag = "sticky-sessions" });
        cbStrategy.SelectedIndex = 0;

        var cbUseLightGbm = MakeTriBoolCombo();
        var cbCollectData = MakeTriBoolCombo();
        var tbPolicyPriority = new TextBox { PlaceholderText = loc.Get("Rs_PgPhPolicyPriority"), FontSize = 12 };

        // 5. 表示・ネットワーク設定
        var tbIcon = new TextBox { PlaceholderText = loc.Get("Rs_PgPhIcon"), FontSize = 12 };
        var chkHidden = new CheckBox { Content = loc.Get("Rs_PgLblHidden"), FontSize = 12, MinHeight = 28 };
        var chkDisableUdp = new CheckBox { Content = loc.Get("Rs_PgLblDisableUdp"), FontSize = 12, MinHeight = 28 };
        var tbInterfaceName = new TextBox { PlaceholderText = "eth0", FontSize = 12 };
        var tbRoutingMark = new TextBox { PlaceholderText = "6666", FontSize = 12 };

        Grid MakeTwoCol(UIElement left, UIElement right)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn((FrameworkElement)left, 0);
            Grid.SetColumn((FrameworkElement)right, 1);
            g.Children.Add(left);
            g.Children.Add(right);
            return g;
        }

        StackPanel MakeField(string label, UIElement input, bool required = false) => new()
        {
            Spacing = 3,
            Children = { MakeLabel(label, required), input }
        };

        var errText = new TextBlock
        {
            Foreground = reqBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var formStack = new StackPanel
        {
            Spacing = 8,
            Padding = new Thickness(0, 0, 10, 4),
            Children =
            {
                errText,

                MakeSectionHeader(loc.Get("Rs_PgSecBasic")),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblName"), tbName, required: true),
                    MakeField(loc.Get("Rs_PgLblType"), cbType, required: true)),

                MakeSectionHeader(loc.Get("Rs_PgSecMembers")),
                MakeField(loc.Get("Rs_PgLblProxies"), tbProxies),
                quickInsertCombo,
                MakeField(loc.Get("Rs_PgLblUse"), tbUse),
                chkIncludeAll,
                MakeTwoCol(chkIncludeAllProxies, chkIncludeAllProviders),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblFilter"), tbFilter),
                    MakeField(loc.Get("Rs_PgLblExcludeFilter"), tbExcludeFilter)),
                MakeField(loc.Get("Rs_PgLblExcludeType"), tbExcludeType),

                MakeSectionHeader(loc.Get("Rs_PgSecHealth")),
                MakeField(loc.Get("Rs_PgLblUrl"), tbUrl),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblInterval"), tbInterval),
                    MakeField(loc.Get("Rs_PgLblTimeout"), tbTimeout)),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblTolerance"), tbTolerance),
                    MakeField(loc.Get("Rs_PgLblMaxFailed"), tbMaxFailed)),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblExpectedStatus"), tbExpectedStatus),
                    MakeField(loc.Get("Rs_PgLblLazy"), cbLazy)),

                MakeSectionHeader(loc.Get("Rs_PgSecBalance")),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblStrategy"), cbStrategy),
                    MakeField(loc.Get("Rs_PgLblPolicyPriority"), tbPolicyPriority)),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblUseLightGbm"), cbUseLightGbm),
                    MakeField(loc.Get("Rs_PgLblCollectData"), cbCollectData)),

                MakeSectionHeader(loc.Get("Rs_PgSecAdvanced")),
                MakeField(loc.Get("Rs_PgLblIcon"), tbIcon),
                MakeTwoCol(chkHidden, chkDisableUdp),
                MakeTwoCol(
                    MakeField(loc.Get("Rs_PgLblInterfaceName"), tbInterfaceName),
                    MakeField(loc.Get("Rs_PgLblRoutingMark"), tbRoutingMark))
            }
        };

        var scroll = new ScrollViewer
        {
            Content = formStack,
            MaxHeight = 520,
            MinWidth = 480,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        ProxyGroupDraft? validatedDraft = null;
        bool addToTopSelected = true;

        bool TryValidateAndBuild(out ProxyGroupDraft? draft, out string error)
        {
            draft = null;
            error = "";

            string name = tbName.Text.Trim();
            if (string.IsNullOrEmpty(name))
            {
                error = loc.Get("Rs_PgErrNameRequired");
                return false;
            }

            string type = cbType.SelectedItem as string ?? "select";
            var proxies = SplitEntries(tbProxies.Text);
            var uses = SplitEntries(tbUse.Text);
            bool incAll = chkIncludeAll.IsChecked == true;
            bool incProxies = chkIncludeAllProxies.IsChecked == true;
            bool incProviders = chkIncludeAllProviders.IsChecked == true;

            if (proxies.Count == 0 && uses.Count == 0 && !incAll && !incProxies && !incProviders)
            {
                error = loc.Get("Rs_PgErrMemberRequired");
                return false;
            }

            static bool TryParseOptInt(string raw, bool allowZero, out int? val)
            {
                val = null;
                string t = raw.Trim();
                if (string.IsNullOrEmpty(t)) return true;
                if (!int.TryParse(t, out int n)) return false;
                if (allowZero ? n < 0 : n <= 0) return false;
                val = n;
                return true;
            }

            if (!TryParseOptInt(tbInterval.Text, false, out int? interval))
            {
                error = loc.Format("Rs_PgErrInvalidNumberFmt", loc.Get("Rs_PgLblInterval"));
                return false;
            }
            if (!TryParseOptInt(tbTimeout.Text, false, out int? timeout))
            {
                error = loc.Format("Rs_PgErrInvalidNumberFmt", loc.Get("Rs_PgLblTimeout"));
                return false;
            }
            if (!TryParseOptInt(tbTolerance.Text, true, out int? tolerance))
            {
                error = loc.Format("Rs_PgErrInvalidNumberFmt", loc.Get("Rs_PgLblTolerance"));
                return false;
            }
            if (!TryParseOptInt(tbMaxFailed.Text, false, out int? maxFailed))
            {
                error = loc.Format("Rs_PgErrInvalidNumberFmt", loc.Get("Rs_PgLblMaxFailed"));
                return false;
            }
            if (!TryParseOptInt(tbRoutingMark.Text, false, out int? routingMark))
            {
                error = loc.Format("Rs_PgErrInvalidNumberFmt", loc.Get("Rs_PgLblRoutingMark"));
                return false;
            }

            draft = new ProxyGroupDraft
            {
                Name = name,
                Type = type,
                Proxies = proxies,
                UseProviders = uses,
                IncludeAll = incAll,
                IncludeAllProxies = incProxies,
                IncludeAllProviders = incProviders,
                Filter = tbFilter.Text.Trim(),
                ExcludeFilter = tbExcludeFilter.Text.Trim(),
                ExcludeType = tbExcludeType.Text.Trim(),
                Url = tbUrl.Text.Trim(),
                Interval = interval,
                Timeout = timeout,
                Tolerance = tolerance,
                MaxFailedTimes = maxFailed,
                ExpectedStatus = tbExpectedStatus.Text.Trim(),
                Lazy = ReadTriBool(cbLazy),
                Strategy = (cbStrategy.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
                UseLightGbm = ReadTriBool(cbUseLightGbm),
                CollectData = ReadTriBool(cbCollectData),
                PolicyPriority = tbPolicyPriority.Text.Trim(),
                Icon = tbIcon.Text.Trim(),
                Hidden = chkHidden.IsChecked == true,
                DisableUdp = chkDisableUdp.IsChecked == true,
                InterfaceName = tbInterfaceName.Text.Trim(),
                RoutingMark = routingMark
            };
            return true;
        }

        var dlg = new ContentDialog
        {
            Title = loc.Get("Rs_PgDlgTitle"),
            Content = scroll,
            PrimaryButtonText = loc.Get("Rs_PgDlgAddTop"),
            SecondaryButtonText = loc.Get("Rs_PgDlgAddBottom"),
            CloseButtonText = loc.Get("Rs_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _window.Content.XamlRoot,
            RequestedTheme = ElementTheme.Dark
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (!TryValidateAndBuild(out var d, out string err))
            {
                errText.Text = err;
                errText.Visibility = Visibility.Visible;
                scroll.ChangeView(null, 0, null);
                args.Cancel = true;
                return;
            }
            validatedDraft = d;
            addToTopSelected = true;
        };

        dlg.SecondaryButtonClick += (_, args) =>
        {
            if (!TryValidateAndBuild(out var d, out string err))
            {
                errText.Text = err;
                errText.Visibility = Visibility.Visible;
                scroll.ChangeView(null, 0, null);
                args.Cancel = true;
                return;
            }
            validatedDraft = d;
            addToTopSelected = false;
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.None || validatedDraft is null)
            return;

        try
        {
            _statusText.Text = loc.Format("Rs_PgStatusAddingFmt", validatedDraft.Name);
            var (ok, msg) = await _sshService.AddProxyGroupToBakYamlAsync(_getRouterUrl(), validatedDraft, addToTopSelected);
            if (!ok)
            {
                _statusText.Text = loc.Format("Rs_PgStatusAddErrFmt", msg);
                return;
            }

            await LoadRulesAsync();
            _statusText.Text = loc.Format("Rs_PgStatusAddedFmt", validatedDraft.Name);
        }
        catch (Exception ex)
        {
            _statusText.Text = loc.Format("Rs_PgStatusAddErrFmt", ex.Message);
        }
    }

    private async Task SetSingleRuleEnabledAsync(RouterRuleEntryViewModel entry, bool enable)
    {
        var map = new Dictionary<int, bool> { [entry.ApiIndex] = !enable };
        try
        {
            var (supported, err) = await _routerApi.SetRulesDisabledAsync(_getRouterUrl(), _getRouterSecret(), map);
            if (!supported)
            {
                _statusText.Text = err ?? "Not supported";
                return;
            }
            if (err is not null)
            {
                _statusText.Text = err;
                return;
            }

            entry.IsRuleEnabled = enable;
            RefreshItemContainer(entry);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private async Task DeleteSelectedRulesAsync()
    {
        var selected = _allRules.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return;

        var loc = LocalizationService.Instance;
        if (!RouterSshService.HasSavedConfig())
        {
            _statusText.Text = loc.Get("Ssh_ConfigMissing");
            return;
        }

        var listStack = new StackPanel { Spacing = 4 };
        foreach (var r in selected)
        {
            string summary = string.IsNullOrWhiteSpace(r.Payload)
                ? $"{r.Index}. {r.RuleType} → {r.ProxyTarget}"
                : $"{r.Index}. {r.RuleType} : {r.Payload} → {r.ProxyTarget}";
            listStack.Children.Add(new TextBlock
            {
                Text = summary,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE6, 0xE6, 0xEA)),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        var listBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x16, 0x16, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x42)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            MaxHeight = 280,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listStack
            }
        };

        var dialog = new ContentDialog
        {
            Title = loc.Get("Rs_DeleteConfirmTitle"),
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 420,
                Children =
                {
                    new TextBlock
                    {
                        Text = loc.Format("Rs_DeleteConfirmDescFmt", selected.Count),
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xD4, 0xD4, 0xD8)),
                        FontSize = 13,
                        TextWrapping = TextWrapping.Wrap
                    },
                    listBorder
                }
            },
            PrimaryButtonText = loc.Get("Rs_BtnYes"),
            CloseButtonText = loc.Get("Rs_BtnCancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _window.Content.XamlRoot
        };
        DarkWindowHelper.ApplyLanguageFont(dialog);

        var res = await dialog.ShowAsync();
        if (res != ContentDialogResult.Primary)
            return;

        try
        {
            _statusText.Text = loc.Format("Rs_StatusDeletingRulesFmt", selected.Count);
            var indices = selected.Select(r => r.Index - 1).ToHashSet();
            var (ok, msg) = await _sshService.DeleteRuleLinesInBakYamlAsync(_getRouterUrl(), indices);
            if (!ok)
            {
                _statusText.Text = loc.Format("Rs_StatusDeleteRulesErrFmt", msg);
                return;
            }

            _editingRuleEntry = null;
            await LoadRulesAsync();
            _statusText.Text = loc.Format("Rs_StatusDeletedRulesFmt", selected.Count);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private async Task SetSelectedRulesEnabledAsync(bool enable)
    {
        var selected = _allRules.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return;

        var map = selected.ToDictionary(r => r.ApiIndex, _ => !enable);
        try
        {
            var (supported, err) = await _routerApi.SetRulesDisabledAsync(_getRouterUrl(), _getRouterSecret(), map);
            if (!supported)
            {
                _statusText.Text = err ?? "Not supported";
                return;
            }
            if (err is not null)
            {
                _statusText.Text = err;
                return;
            }

            foreach (var r in selected)
            {
                r.IsRuleEnabled = enable;
            }

            ApplyFilter(preserveScroll: true, forceRefresh: true);
            _statusText.Text = enable
                ? LocalizationService.Instance.Format("Rs_BatchOnFmt", selected.Count)
                : LocalizationService.Instance.Format("Rs_BatchOffFmt", selected.Count);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private async Task EditSectionCommentAsync(string oldTitle)
    {
        if (!RouterSshService.HasSavedConfig())
        {
            _statusText.Text = LocalizationService.Instance.Get("Ssh_ConfigMissing");
            return;
        }

        var tb = new TextBox
        {
            Text = oldTitle,
            FontSize = 13,
            MinWidth = 380
        };
        tb.SelectAll();

        var loc = LocalizationService.Instance;
        var dialog = new ContentDialog
        {
            Title = loc.Get("Rs_EditSectionTitle"),
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = loc.Get("Rs_EditSectionDesc"),
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    },
                    tb
                }
            },
            PrimaryButtonText = loc.Get("Rs_BtnSave"),
            CloseButtonText = loc.Get("Rs_BtnCancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = _window.Content.XamlRoot
        };
        DarkWindowHelper.ApplyLanguageFont(dialog);

        var res = await dialog.ShowAsync();
        if (res != ContentDialogResult.Primary)
            return;

        string newTitle = tb.Text.Trim();
        if (string.IsNullOrWhiteSpace(newTitle))
            return;

        try
        {
            _statusText.Text = loc.Format("Rs_StatusSectionUpdatingFmt", newTitle);
            int updatedFiles = await _sshService.UpdateSectionCommentAsync(_getRouterUrl(), oldTitle, newTitle);

            foreach (var r in _allRules)
            {
                if (string.Equals(r.SectionName, oldTitle, StringComparison.Ordinal))
                    r.SectionName = newTitle;
            }
            ApplyFilter();

            _statusText.Text = loc.Format("Rs_StatusSectionUpdatedFmt", updatedFiles, newTitle);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private void ShowTargetSelectorFlyout(FrameworkElement anchor, RouterRuleEntryViewModel entry)
    {
        if (!RouterSshService.HasSavedConfig())
        {
            _statusText.Text = LocalizationService.Instance.Get("Ssh_ConfigMissing");
            return;
        }

        var targets = GetAvailableTargetProxies();
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };

        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 380,
            MinWidth = 190,
            Padding = new Thickness(0)
        };

        foreach (string target in targets)
        {
            bool isCurrent = string.Equals(target, entry.ProxyTarget, StringComparison.Ordinal);
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(2, 4, 8, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var indicator = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(isCurrent ? Color.FromArgb(255, 0x37, 0x94, 0xFF) : Colors.Transparent),
                VerticalAlignment = VerticalAlignment.Center
            };
            var txt = CreateProxyTargetDisplay(
                target,
                fontSize: 13,
                fontWeight: isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                foreground: new SolidColorBrush(Color.FromArgb(255, 0xF0, 0xF0, 0xF2)));

            Grid.SetColumn(indicator, 0);
            Grid.SetColumn((FrameworkElement)txt, 1);
            row.Children.Add(indicator);
            row.Children.Add(txt);

            var lvi = new ListViewItem
            {
                Tag = target,
                Content = row,
                Padding = new Thickness(4, 2, 4, 2),
                MinHeight = 30,
                Background = isCurrent
                    ? new SolidColorBrush(Color.FromArgb(255, 0x2D, 0x2D, 0x32))
                    : new SolidColorBrush(Colors.Transparent)
            };
            string capturedTarget = target;
            lvi.Tapped += async (_, _) =>
            {
                flyout.Hide();
                if (!string.Equals(capturedTarget, entry.ProxyTarget, StringComparison.Ordinal))
                    await ChangeRuleTargetAsync(entry, capturedTarget);
            };
            list.Items.Add(lvi);
        }

        flyout.Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x23, 0x23, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            Child = list
        };

        flyout.ShowAt(anchor);
    }

    private async Task ChangeRuleTargetAsync(RouterRuleEntryViewModel entry, string newTarget)
    {
        var loc = LocalizationService.Instance;
        string raw = string.IsNullOrWhiteSpace(entry.RawRuleLine)
            ? BuildFallbackRawRuleLine(entry)
            : entry.RawRuleLine;

        string updatedLine = ReplaceRuleTargetInRawLine(raw, newTarget);
        try
        {
            _statusText.Text = loc.Format("Rs_StatusUpdatingRuleFmt", updatedLine);
            var (ok, msg) = await _sshService.UpdateRuleLineInBakYamlAsync(_getRouterUrl(), entry.Index - 1, updatedLine);
            if (!ok)
            {
                _statusText.Text = loc.Format("Rs_StatusUpdateRuleErrFmt", msg);
                return;
            }

            await LoadRulesAsync();
            _statusText.Text = loc.Format("Rs_StatusUpdatedRuleFmt", updatedLine);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private UIElement BuildInlineRuleEditPanel(RouterRuleEntryViewModel entry)
    {
        var loc = LocalizationService.Instance;
        string raw = string.IsNullOrWhiteSpace(entry.RawRuleLine)
            ? BuildFallbackRawRuleLine(entry)
            : entry.RawRuleLine;
        var (parsedType, parsedPayload, parsedTarget, extraTail) = ParseRawRuleLine(raw);

        var types = SupportedRuleTypes.ToList();
        if (!string.IsNullOrWhiteSpace(parsedType) && !types.Contains(parsedType, StringComparer.OrdinalIgnoreCase))
            types.Add(parsedType);

        var cbType = new ComboBox
        {
            ItemsSource = types,
            SelectedItem = types.FirstOrDefault(t => string.Equals(t, parsedType, StringComparison.OrdinalIgnoreCase)) ?? types[1],
            MinWidth = 165,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        var tbPayload = new TextBox
        {
            Text = parsedPayload,
            PlaceholderText = loc.Get("Rs_AddPayloadPlaceholder"),
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            Visibility = string.Equals(parsedType, "MATCH", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed
                : Visibility.Visible
        };

        cbType.SelectionChanged += (_, _) =>
        {
            string sel = cbType.SelectedItem as string ?? "";
            tbPayload.Visibility = string.Equals(sel, "MATCH", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Collapsed
                : Visibility.Visible;
        };

        var targets = GetAvailableTargetProxies();
        if (!string.IsNullOrWhiteSpace(parsedTarget) && !targets.Contains(parsedTarget, StringComparer.Ordinal))
            targets.Add(parsedTarget);

        var cbTarget = new ComboBox
        {
            ItemsSource = targets,
            SelectedItem = parsedTarget,
            MinWidth = 150,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btnSave = new Button
        {
            Content = loc.Get("Rs_BtnSave"),
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x21, 0x96, 0xF3)),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(Colors.White)
        };
        btnSave.Click += async (_, _) =>
        {
            string newType = cbType.SelectedItem as string ?? "DOMAIN-SUFFIX";
            string newPayload = tbPayload.Text.Trim();
            string newTarget = cbTarget.SelectedItem as string ?? "DIRECT";
            bool isMatch = string.Equals(newType, "MATCH", StringComparison.OrdinalIgnoreCase);

            if (!isMatch && string.IsNullOrWhiteSpace(newPayload))
            {
                _statusText.Text = loc.Get("Rs_StatusEnterPayload");
                return;
            }

            string newRuleLine = isMatch
                ? $"- MATCH,{newTarget}"
                : string.IsNullOrWhiteSpace(extraTail)
                    ? $"- {newType},{newPayload},{newTarget}"
                    : $"- {newType},{newPayload},{newTarget},{extraTail}";

            try
            {
                _statusText.Text = loc.Format("Rs_StatusUpdatingRuleFmt", newRuleLine);
                var (ok, msg) = await _sshService.UpdateRuleLineInBakYamlAsync(_getRouterUrl(), entry.Index - 1, newRuleLine);
                if (!ok)
                {
                    _statusText.Text = loc.Format("Rs_StatusUpdateRuleErrFmt", msg);
                    return;
                }

                _editingRuleEntry = null;
                await LoadRulesAsync();
                _statusText.Text = loc.Format("Rs_StatusUpdatedRuleFmt", newRuleLine);
            }
            catch (Exception ex)
            {
                _statusText.Text = ex.Message;
            }
        };

        var btnCancel = new Button
        {
            Content = loc.Get("Rs_BtnCancel"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 12
        };
        btnCancel.Click += (_, _) =>
        {
            _editingRuleEntry = null;
            RefreshItemContainer(entry);
        };

        var editGrid = new Grid { ColumnSpacing = 8 };
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(cbType, 0);
        Grid.SetColumn(tbPayload, 1);
        Grid.SetColumn(cbTarget, 2);
        Grid.SetColumn(btnSave, 3);
        Grid.SetColumn(btnCancel, 4);
        editGrid.Children.Add(cbType);
        editGrid.Children.Add(tbPayload);
        editGrid.Children.Add(cbTarget);
        editGrid.Children.Add(btnSave);
        editGrid.Children.Add(btnCancel);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x26, 0x33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x33, 0x41, 0x55)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(58, 2, 0, 0),
            Child = editGrid
        };
    }

    private static string BuildFallbackRawRuleLine(RouterRuleEntryViewModel entry)
    {
        string type = entry.RuleType switch
        {
            "RuleSet" => "RULE-SET",
            "DomainSuffix" => "DOMAIN-SUFFIX",
            "DomainKeyword" => "DOMAIN-KEYWORD",
            "DomainRegex" => "DOMAIN-REGEX",
            "DomainWildcard" => "DOMAIN-WILDCARD",
            "Domain" => "DOMAIN",
            "Match" => "MATCH",
            var other => other.ToUpperInvariant()
        };
        return string.Equals(type, "MATCH", StringComparison.OrdinalIgnoreCase)
            ? $"- MATCH,{entry.ProxyTarget}"
            : $"- {type},{entry.Payload},{entry.ProxyTarget}";
    }

    private static (string RuleType, string Payload, string Target, string ExtraTail) ParseRawRuleLine(string rawLine)
    {
        string body = rawLine.Trim();
        if (body.StartsWith('-'))
            body = body[1..].Trim();
        if ((body.StartsWith('"') && body.EndsWith('"')) || (body.StartsWith('\'') && body.EndsWith('\'')))
            body = body[1..^1];

        var parts = SplitRulePartsTopLevel(body);
        if (parts.Count == 0) return ("DOMAIN-SUFFIX", "", "DIRECT", "");
        if (string.Equals(parts[0].Trim(), "MATCH", StringComparison.OrdinalIgnoreCase))
            return ("MATCH", "", parts.Count > 1 ? parts[1].Trim() : "DIRECT", "");

        string type = parts[0].Trim();
        string payload = parts.Count > 1 ? parts[1].Trim() : "";
        string target = parts.Count > 2 ? parts[2].Trim() : "DIRECT";
        string extra = parts.Count > 3 ? string.Join(",", parts.Skip(3).Select(p => p.Trim())) : "";
        return (type, payload, target, extra);
    }

    private static string ReplaceRuleTargetInRawLine(string rawLine, string newTarget)
    {
        var (type, payload, _, extra) = ParseRawRuleLine(rawLine);
        if (string.Equals(type, "MATCH", StringComparison.OrdinalIgnoreCase))
            return $"- MATCH,{newTarget}";
        return string.IsNullOrWhiteSpace(extra)
            ? $"- {type},{payload},{newTarget}"
            : $"- {type},{payload},{newTarget},{extra}";
    }

    private static List<string> SplitRulePartsTopLevel(string input)
    {
        var result = new List<string>(4);
        int depth = 0;
        int start = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                result.Add(input[start..i]);
                start = i + 1;
            }
        }
        result.Add(input[start..]);
        return result;
    }

    private void RefreshItemContainer(RouterRuleEntryViewModel entry)
    {
        int idx = _visibleItems.IndexOf(entry);
        if (idx >= 0)
        {
            _visibleItems.RemoveAt(idx);
            _visibleItems.Insert(idx, entry);
        }
    }
}
