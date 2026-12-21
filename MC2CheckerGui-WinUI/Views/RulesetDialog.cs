using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    private readonly List<RouterRuleEntryViewModel> _allRules = [];
    private readonly ObservableCollection<RouterRuleEntryViewModel> _visibleRules = [];
    private readonly Dictionary<string, List<string>> _mrsCache = [with(StringComparer.OrdinalIgnoreCase)];

    private string _filterCategory = "ALL"; // ALL / RULESET / RULE
    private string _searchQuery = "";
    private int _lastClickedIndex = -1;

    private readonly TextBlock _statusText;
    private readonly TextBlock _selectionSummaryText;
    private readonly ListView _rulesListView;
    private readonly Button _btnFilterAll;
    private readonly Button _btnFilterRuleset;
    private readonly Button _btnFilterRule;
    private readonly Button _btnDeselectAll;
    private readonly Button _btnEnableSel;
    private readonly Button _btnDisableSel;
    private readonly TextBox _searchBox;
    private static readonly InputCursor HandCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);

    public bool IsClosed { get; private set; }

    public RulesetDialog(
        RouterApiService routerApi,
        RouterSshService sshService,
        Func<string> getRouterUrl,
        Func<string?> getRouterSecret,
        Func<string?> getMihomoPath,
        Window? ownerWindow = null)
    {
        _routerApi = routerApi;
        _sshService = sshService;
        _getRouterUrl = getRouterUrl;
        _getRouterSecret = getRouterSecret;
        _getMihomoPath = getMihomoPath;

        var loc = LocalizationService.Instance;
        _window = new Window { Title = loc.Get("Ruleset_DialogTitle") };
        _window.Closed += (_, _) => IsClosed = true;

        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1E, 0x1E, 0x1E)),
            Padding = new Thickness(14, 12, 14, 12),
            RowSpacing = 8
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: 上段ツールバー
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: 選択操作バー
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 2: カード一覧
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 3: 下部バー

        // 0: 上段ツールバー（カプセル型セグメント + 検索 + 更新）
        var topBar = new Grid { ColumnSpacing = 12 };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _btnFilterAll = CreateSegmentButton(loc.Format("Rs_FilterAllFmt", 0));
        _btnFilterRuleset = CreateSegmentButton("RuleSet 0");
        _btnFilterRule = CreateSegmentButton(loc.Format("Rs_FilterRuleFmt", 0));
        _btnFilterAll.Click += (_, _) => { _filterCategory = "ALL"; ApplyFilter(); };
        _btnFilterRuleset.Click += (_, _) => { _filterCategory = "RULESET"; ApplyFilter(); };
        _btnFilterRule.Click += (_, _) => { _filterCategory = "RULE"; ApplyFilter(); };

        var segBorder = new Border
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
            ApplyFilter();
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

        var btnReload = new Button
        {
            Content = loc.Get("Btn_Update"),
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 12
        };
        btnReload.Click += async (_, _) => await LoadRulesAsync();

        Grid.SetColumn(segBorder, 0);
        Grid.SetColumn(searchGrid, 1);
        Grid.SetColumn(btnReload, 2);
        topBar.Children.Add(segBorder);
        topBar.Children.Add(searchGrid);
        topBar.Children.Add(btnReload);

        // 1: 選択操作バー（全選択 / 全解除 / 選択件数 ... 選択を ON / 選択を OFF）
        var selBar = new Grid();
        selBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var selLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btnSelectAll = new Button { Content = loc.Get("Btn_All"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        _btnDeselectAll = new Button { Content = loc.Get("Btn_None"), Padding = new Thickness(10, 3, 10, 3), FontSize = 12, IsEnabled = false };
        btnSelectAll.Click += (_, _) =>
        {
            foreach (var r in _visibleRules) r.IsSelected = true;
            ApplyFilter();
        };
        _btnDeselectAll.Click += (_, _) =>
        {
            foreach (var r in _allRules) r.IsSelected = false;
            ApplyFilter();
        };

        _selectionSummaryText = new TextBlock
        {
            Text = loc.Format("Rs_SelectionSummaryFmt", 0),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA8, 0xA8, 0xB0)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        selLeft.Children.Add(btnSelectAll);
        selLeft.Children.Add(_btnDeselectAll);
        selLeft.Children.Add(_selectionSummaryText);

        var selRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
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
        selRight.Children.Add(_btnEnableSel);
        selRight.Children.Add(_btnDisableSel);

        Grid.SetColumn(selLeft, 0);
        Grid.SetColumn(selRight, 1);
        selBar.Children.Add(selLeft);
        selBar.Children.Add(selRight);

        // 2: カード型ルール一覧
        _rulesListView = new ListView
        {
            ItemsSource = _visibleRules,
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

        // 3: 下部ステータス & 閉じるボタン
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

        var btnClose = new Button
        {
            Content = loc.Get("Menu_TabClose"),
            MinWidth = 88,
            Padding = new Thickness(14, 4, 14, 4),
            FontSize = 12
        };
        btnClose.Click += (_, _) => _window.Close();

        Grid.SetColumn(_statusText, 0);
        Grid.SetColumn(btnClose, 1);
        bottomBar.Children.Add(_statusText);
        bottomBar.Children.Add(btnClose);

        Grid.SetRow(topBar, 0);
        Grid.SetRow(selBar, 1);
        Grid.SetRow(listBorder, 2);
        Grid.SetRow(bottomBar, 3);
        root.Children.Add(topBar);
        root.Children.Add(selBar);
        root.Children.Add(listBorder);
        root.Children.Add(bottomBar);

        _window.Content = root;
        DarkWindowHelper.InitializeDarkWindow(_window, root, 980, 760, ownerWindow);

        root.Loaded += async (_, _) => await LoadRulesAsync();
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

    private async Task LoadRulesAsync()
    {
        var loc = LocalizationService.Instance;
        string url = _getRouterUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            _statusText.Text = loc.Get("Conn_SummaryNoUrl");
            return;
        }

        try
        {
            _statusText.Text = loc.Get("Ruleset_LoadingDefault");
            var rules = await _routerApi.FetchRulesWithProvidersAsync(url, _getRouterSecret());
            _allRules.Clear();
            _allRules.AddRange(rules);
            ApplyFilter();

            int rsCount = _allRules.Count(r => r.IsRuleSet);
            _statusText.Text = LocalizationService.Instance.Format("Rs_LoadedFmt", _allRules.Count, rsCount);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private void ApplyFilter()
    {
        Regex? rx = null;
        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            try { rx = new Regex(_searchQuery, RegexOptions.IgnoreCase); }
            catch { rx = null; }
        }

        _visibleRules.Clear();
        foreach (var r in _allRules)
        {
            if (_filterCategory == "RULESET" && !r.IsRuleSet) continue;
            if (_filterCategory == "RULE" && r.IsRuleSet) continue;

            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                string target = $"{r.RuleType} {r.Payload} {r.ProxyTarget}";
                bool match = rx is not null
                    ? rx.IsMatch(target)
                    : target.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
            }

            _visibleRules.Add(r);
        }

        int total = _allRules.Count;
        int rsCount = _allRules.Count(r => r.IsRuleSet);
        int indCount = total - rsCount;
        int selCount = _allRules.Count(r => r.IsSelected);

        var loc = LocalizationService.Instance;
        _btnFilterAll.Content = loc.Format("Rs_FilterAllFmt", total);
        _btnFilterRuleset.Content = $"RuleSet {rsCount}";
        _btnFilterRule.Content = loc.Format("Rs_FilterRuleFmt", indCount);
        UpdateSegmentVisuals();

        _selectionSummaryText.Text = loc.Format("Rs_SelectionSummaryFmt", selCount);
        _btnDeselectAll.IsEnabled = selCount > 0;
        _btnEnableSel.IsEnabled = selCount > 0;
        _btnDisableSel.IsEnabled = selCount > 0;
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

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
        {
            if (args.ItemContainer?.ContentTemplateRoot is Border recycledBorder)
                recycledBorder.Child = null;
            return;
        }
        if (args.Item is not RouterRuleEntryViewModel entry || args.ItemContainer is not ListViewItem lvi) return;
        if (lvi.ContentTemplateRoot is not Border hostBorder) return;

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

        var outerStack = new StackPanel { Spacing = 6 };

        var rowGrid = new Grid { ColumnSpacing = 8 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0: CheckBox
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) }); // 1: Index
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 2: Info
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3: Meta & Actions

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
            ApplyFilter();
        };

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
        if (entry.IsRuleSet)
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
        badgeRow.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1A, 0x1A, 0x1D)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 2, 10, 2),
            Child = new TextBlock
            {
                Text = entry.ProxyTarget,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE6, 0xE6, 0xEA)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            }
        });
        infoStack.Children.Add(badgeRow);

        // 右側: メタ情報 + 更新 + ON/OFF トグル + 展開
        var rightPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0)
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
                Content = "↻",
                Padding = new Thickness(6, 2, 6, 2),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(refreshBtn, LocalizationService.Instance.Get("Rs_RefreshTip"));
            DragCursorHelper.SetCursor(refreshBtn, HandCursor);
            refreshBtn.Click += async (_, _) => await ReloadSingleProviderAsync(entry);
            rightPanel.Children.Add(refreshBtn);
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

        Grid.SetColumn(cb, 0);
        Grid.SetColumn(idxTxt, 1);
        Grid.SetColumn(infoStack, 2);
        Grid.SetColumn(rightPanel, 3);
        rowGrid.Children.Add(cb);
        rowGrid.Children.Add(idxTxt);
        rowGrid.Children.Add(infoStack);
        rowGrid.Children.Add(rightPanel);
        outerStack.Children.Add(rowGrid);

        if (entry.IsExpanded && entry.IsRuleSet)
        {
            outerStack.Children.Add(BuildExpandedRuleSetPanel(entry));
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
        if (entry.IsBinaryMrs)
        {
            var openTxtBtn = new Button { Content = loc.Get("Btn_Open"), FontSize = 11, Padding = new Thickness(10, 2, 10, 2) };
            ToolTipService.SetToolTip(openTxtBtn, loc.Get("Ruleset_TipOpenMrsTxt"));
            openTxtBtn.Click += async (_, _) => await OpenMrsAsTempTextAsync(entry);
            headerRight.Children.Add(openTxtBtn);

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
        else
        {
            var saveApplyBtn = new Button
            {
                Content = loc.Get("Ruleset_BtnSaveApply"),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x0E, 0x63, 0x9C)),
                Foreground = new SolidColorBrush(Colors.White),
                FontSize = 11,
                Padding = new Thickness(10, 3, 10, 3)
            };
            saveApplyBtn.Click += async (_, _) => await SaveAndApplyTextRuleSetAsync(entry);
            headerRight.Children.Add(saveApplyBtn);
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

        if (entry.IsBinaryMrs)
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
                _statusText.Text = $"{items.Count:N0} 件をコピーしました";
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
                    Text = $"{lines.Length:N0} 行",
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
                            countText.Text = $"{currentLines.Length:N0} 行";
                        }
                        else
                        {
                            var matched = currentLines
                                .Where(l => l.Contains(q, StringComparison.OrdinalIgnoreCase))
                                .ToList();
                            editor.IsReadOnly = true;
                            editor.Text = string.Join('\n', matched);
                            countText.Text = $"一致: {matched.Count:N0} / {currentLines.Length:N0} 行";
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

    private async Task ReloadSingleProviderAsync(RouterRuleEntryViewModel entry)
    {
        if (entry.Provider is null) return;
        try
        {
            string url = _getRouterUrl();
            string? secret = _getRouterSecret();
            string providerName = entry.Provider.Name;

            _statusText.Text = $"[{entry.Payload}] を更新中...";
            bool ok = await _routerApi.ReloadRuleProviderAsync(url, secret, providerName);
            _mrsCache.Remove(entry.Payload);
            entry.RawFileContent = "";

            if (!ok)
            {
                _statusText.Text = $"[{entry.Payload}] の更新に失敗しました";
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
            _statusText.Text = $"[{entry.Payload}] を更新しました";
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private async Task ToggleExpandRuleSetAsync(RouterRuleEntryViewModel entry)
    {
        entry.IsExpanded = !entry.IsExpanded;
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
                entry.RawFileContent = await _sshService.ReadRemoteTextFileAsync(host, entry.ResolvedRemotePath);
            }
        }
        catch (Exception ex)
        {
            entry.StatusNote = ex.Message;
        }
    }

    private async Task OpenMrsAsTempTextAsync(RouterRuleEntryViewModel entry)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.RemoteEditDir);
            string tempFile = Path.Combine(AppPaths.RemoteEditDir, $"{entry.Payload}.mrs.txt");
            await File.WriteAllLinesAsync(tempFile, entry.AllEntries, new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });
            _statusText.Text = LocalizationService.Instance.Format("Ruleset_StatusOpenedMrsTxtFmt", entry.Payload);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private async Task SaveAndApplyTextRuleSetAsync(RouterRuleEntryViewModel entry)
    {
        if (string.IsNullOrEmpty(entry.ResolvedRemotePath) || entry.Provider is null) return;
        try
        {
            string host = RouterSshService.ExtractHostFromRouterUrl(_getRouterUrl());
            string normalized = entry.RawFileContent.Replace("\r\n", "\n").Replace("\r", "\n");
            await _sshService.WriteRemoteTextFileAsync(host, entry.ResolvedRemotePath, normalized);
            bool ok = await _routerApi.ReloadRuleProviderAsync(_getRouterUrl(), _getRouterSecret(), entry.Provider.Name);
            _statusText.Text = ok
                ? $"[{entry.Payload}] Saved & reloaded."
                : $"[{entry.Payload}] Saved (reload returned false).";
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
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

            ApplyFilter();
            _statusText.Text = enable
                ? LocalizationService.Instance.Format("Rs_BatchOnFmt", selected.Count)
                : LocalizationService.Instance.Format("Rs_BatchOffFmt", selected.Count);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
    }

    private void RefreshItemContainer(RouterRuleEntryViewModel entry)
    {
        int idx = _visibleRules.IndexOf(entry);
        if (idx >= 0)
        {
            _visibleRules.RemoveAt(idx);
            _visibleRules.Insert(idx, entry);
        }
    }
}
