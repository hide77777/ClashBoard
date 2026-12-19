using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace MC2CheckerGui_WinUI.Views;

public sealed partial class ConnectionsTabView : UserControl
{
    private ConnectionsViewModel? _vm;
    private MainViewModel? _mainVm;
    private string _rightClickedColumnKey = "Host";
    private int _layoutVersion = 1;
    private ScrollViewer? _listScrollViewer;
    private bool _suppressIntervalEvent;
    private bool _isDragSelectingRows;
    private int _dragSelectAnchorIndex = -1;
    private int _dragSelectCurrentIndex = -1;
    private static readonly Dictionary<string, Microsoft.UI.Xaml.Media.Imaging.SvgImageSource?> FlagSourceCache = new(StringComparer.OrdinalIgnoreCase);

    private static Microsoft.UI.Xaml.Media.Imaging.SvgImageSource? GetCachedFlagSource(string code)
    {
        if (FlagSourceCache.TryGetValue(code, out var cached))
            return cached;

        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Flags", $"{code}.svg");
        var src = System.IO.File.Exists(path)
            ? new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri(path))
            : null;
        FlagSourceCache[code] = src;
        return src;
    }

    private static void PopulateTextWithFlags(StackPanel panel, string text, Brush foreground)
    {
        panel.Children.Clear();
        if (string.IsNullOrEmpty(text)) return;

        var runes = text.EnumerateRunes().ToArray();
        var sb = new System.Text.StringBuilder();

        void FlushText()
        {
            if (sb.Length == 0) return;
            panel.Children.Add(new TextBlock
            {
                Text = sb.ToString(),
                Foreground = foreground,
                FontSize = 12,
                IsColorFontEnabled = true,
                VerticalAlignment = VerticalAlignment.Center
            });
            sb.Clear();
        }

        for (int i = 0; i < runes.Length; i++)
        {
            int v = runes[i].Value;
            if (v is >= 0x1F1E6 and <= 0x1F1FF
                && i + 1 < runes.Length
                && runes[i + 1].Value is >= 0x1F1E6 and <= 0x1F1FF)
            {
                char c1 = (char)('a' + (v - 0x1F1E6));
                char c2 = (char)('a' + (runes[i + 1].Value - 0x1F1E6));
                string code = $"{c1}{c2}";
                var flagSrc = GetCachedFlagSource(code);
                if (flagSrc is not null)
                {
                    FlushText();
                    panel.Children.Add(new Image
                    {
                        Source = flagSrc,
                        Width = 15,
                        Height = 10,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 2, 0)
                    });
                    i++;
                    continue;
                }
            }

            if (v == 0x267B && (i + 1 >= runes.Length || runes[i + 1].Value != 0xFE0F))
            {
                sb.Append("\u267B\uFE0F");
                continue;
            }

            sb.Append(runes[i].ToString());
        }

        FlushText();
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnRowPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_vm is null || sender is not Grid { DataContext: ConnectionItem item }) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;

        int idx = _vm.DisplayedConnections.IndexOf(item);
        if (idx < 0) return;

        _isDragSelectingRows = true;
        _dragSelectAnchorIndex = idx;
        _dragSelectCurrentIndex = idx;
    }

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragSelectingRows || _vm is null) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            EndDragSelection();
            return;
        }
        if (sender is not Grid { DataContext: ConnectionItem item }) return;

        int idx = _vm.DisplayedConnections.IndexOf(item);
        if (idx < 0 || idx == _dragSelectCurrentIndex) return;

        _dragSelectCurrentIndex = idx;
        int start = Math.Min(_dragSelectAnchorIndex, idx);
        int end = Math.Max(_dragSelectAnchorIndex, idx);

        ConnectionsListView.SelectedItems.Clear();
        for (int i = start; i <= end; i++)
        {
            ConnectionsListView.SelectedItems.Add(_vm.DisplayedConnections[i]);
        }
    }

    private void OnRowPointerReleased(object sender, PointerRoutedEventArgs e) => EndDragSelection();
    private void OnListPointerReleased(object sender, PointerRoutedEventArgs e) => EndDragSelection();
    private void OnListPointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndDragSelection();

    private void EndDragSelection()
    {
        _isDragSelectingRows = false;
        _dragSelectAnchorIndex = -1;
        _dragSelectCurrentIndex = -1;
    }

    public ConnectionsTabView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public void Initialize(MainViewModel mainVm, ConnectionsViewModel connVm)
    {
        _mainVm = mainVm;
        _vm = connVm;
        DataContext = connVm;

        _vm.GetVisibleItemsProvider = GetVisibleItems;
        _vm.ReplaceListPreservingView = ReplaceListPreservingView;
        _vm.ColumnsLayoutChanged += (_, _) => RebuildHeaderAndRows();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionsViewModel.IsCollecting))
                UpdateCollectButtonVisual();
            else if (e.PropertyName == nameof(ConnectionsViewModel.HasSummaryStats))
                UpdateSummaryBarVisual();
        };
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            ApplyLocalization();
            RebuildHeaderAndRows();
        };

        _suppressIntervalEvent = true;
        foreach (ComboBoxItem item in CmbConnUpdateInterval.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int ms) && ms == _vm.UpdateIntervalMs)
            {
                CmbConnUpdateInterval.SelectedItem = item;
                break;
            }
        }
        _suppressIntervalEvent = false;

        ApplyLocalization();
        UpdateCollectButtonVisual();
        UpdateSummaryBarVisual();
        RebuildHeaderAndRows();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (VisualTreeHelper.GetChildrenCount(ConnectionsListView) > 0
            && VisualTreeHelper.GetChild(ConnectionsListView, 0) is Border border
            && border.Child is ScrollViewer sv)
        {
            _listScrollViewer = sv;
            sv.ViewChanged += (_, _) => _vm?.NotifyUserScrolled();
        }

        ConnectionsListView.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => _vm?.NotifyUserScrolled()), true);
        ConnectionsListView.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            if (_vm is not null) _vm.IsPointerPressed = true;
        }), true);
        ConnectionsListView.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            if (_vm is not null) _vm.IsPointerPressed = false;
        }), true);
        ConnectionsListView.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            if (_vm is not null) _vm.IsPointerPressed = false;
        }), true);
    }

    private IReadOnlySet<ConnectionItem>? GetVisibleItems()
    {
        if (_vm is null || ConnectionsListView.ItemsPanelRoot is not ItemsStackPanel panel)
            return null;

        int first = panel.FirstVisibleIndex;
        int last = panel.LastVisibleIndex;
        if (first < 0 || last < first || _vm.DisplayedConnections.Count == 0)
            return null;

        last = Math.Min(last, _vm.DisplayedConnections.Count - 1);
        var set = new HashSet<ConnectionItem>();
        for (int i = first; i <= last; i++)
            set.Add(_vm.DisplayedConnections[i]);
        return set;
    }

    private void ReplaceListPreservingView(Action replaceAction)
    {
        double? offset = _listScrollViewer?.VerticalOffset;
        var selectedIds = ConnectionsListView.SelectedItems
            .OfType<ConnectionItem>()
            .Select(i => i.Id)
            .ToHashSet(StringComparer.Ordinal);

        replaceAction();

        if (selectedIds.Count > 0 && _vm is not null)
        {
            foreach (var item in _vm.DisplayedConnections)
            {
                if (selectedIds.Contains(item.Id))
                    ConnectionsListView.SelectedItems.Add(item);
            }
        }

        if (offset.HasValue && _listScrollViewer is not null)
        {
            _listScrollViewer.ChangeView(null, offset.Value, null, true);
        }
    }

    private void UpdateCollectButtonVisual()
    {
        bool isCollecting = _vm?.IsCollecting == true;
        BtnConnCollectOn.Visibility = isCollecting ? Visibility.Visible : Visibility.Collapsed;
        BtnConnCollectOff.Visibility = isCollecting ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateSummaryBarVisual()
    {
        bool hasStats = _vm?.HasSummaryStats == true;
        TxtFallbackSummary.Visibility = hasStats ? Visibility.Collapsed : Visibility.Visible;
        PanelSummaryStats.Visibility = hasStats ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyLocalization()
    {
        var loc = LocalizationService.Instance;
        _vm?.RefreshLocalization();
        ToolTipService.SetToolTip(BtnConnCollectOn, loc.Get("Conn_CollectTip"));
        ToolTipService.SetToolTip(BtnConnCollectOff, loc.Get("Conn_CollectTip"));
        TxtConnSearch.PlaceholderText = loc.Get("Conn_SearchTip");
        LblConnUpdateInterval.Text = loc.Get("Label_UpdateInterval");
        BtnOpenMc2.Content = loc.Get("Conn_OpenMc2");
        ToolTipService.SetToolTip(BtnOpenMc2, loc.Get("Conn_OpenMc2Tip"));
        TxtConnSettings.Text = loc.Get("Conn_SettingsBtn");
        ToolTipService.SetToolTip(BtnConnSettings, loc.Get("Conn_SettingsTip"));
        BtnConnRefresh.Content = loc.Get("Btn_Update");
        BtnConnClear.Content = loc.Get("Btn_Clear");
        BtnConnCloseSelected.Content = loc.Get("Conn_CloseSelected");
        BtnConnCloseAll.Content = loc.Get("Conn_CloseAll");
    }

    private void RebuildHeaderAndRows()
    {
        if (_vm is null) return;
        var loc = LocalizationService.Instance;
        _layoutVersion++;

        HeaderGrid.Children.Clear();
        HeaderGrid.ColumnDefinitions.Clear();

        for (int i = 0; i < _vm.ActiveColumnKeys.Count; i++)
        {
            string key = _vm.ActiveColumnKeys[i];
            var def = ConnectionsViewModel.AllColumnDefs.First(d => d.Key == key);
            double w = _vm.ColumnWidths.GetValueOrDefault(key, def.DefaultWidth);
            HeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });

            string title = loc.Get(def.LocKey);
            if (_vm.SortColumnKey == key)
            {
                title += _vm.SortOrder switch
                {
                    ConnSortOrder.Descending => " ▼",
                    ConnSortOrder.Ascending => " ▲",
                    _ => ""
                };
            }

            var hdrBtn = new Button
            {
                Content = title,
                Tag = key,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = key is "DlSpeed" or "UlSpeed" or "DlTotal" or "UlTotal" or "Duration" or "SourcePort" or "DestPort"
                    ? HorizontalAlignment.Right
                    : HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0, 0, 1, 0),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3F, 0x3F, 0x46)),
                Padding = new Thickness(6, 0, 6, 0),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            };
            hdrBtn.Click += (_, _) =>
            {
                _vm.CycleColumnSort(key);
                UpdateHeaderSortIndicators();
            };
            hdrBtn.RightTapped += (_, e) =>
            {
                e.Handled = true;
                _rightClickedColumnKey = key;
                ShowHeaderContextMenu(hdrBtn, e.GetPosition(hdrBtn));
            };

            Grid.SetColumn(hdrBtn, i);
            HeaderGrid.Children.Add(hdrBtn);
        }

        // 既に生成済みの行コンテナにも新レイアウトを適用
        foreach (var item in _vm.DisplayedConnections)
        {
            if (ConnectionsListView.ContainerFromItem(item) is ListViewItem lvi
                && lvi.ContentTemplateRoot is Grid rowGrid)
            {
                ApplyRowLayout(rowGrid);
            }
        }
    }

    private void UpdateHeaderSortIndicators()
    {
        if (_vm is null) return;
        var loc = LocalizationService.Instance;
        foreach (var child in HeaderGrid.Children)
        {
            if (child is Button btn && btn.Tag is string key)
            {
                var def = ConnectionsViewModel.AllColumnDefs.First(d => d.Key == key);
                string title = loc.Get(def.LocKey);
                if (_vm.SortColumnKey == key)
                {
                    title += _vm.SortOrder switch
                    {
                        ConnSortOrder.Descending => " ▼",
                        ConnSortOrder.Ascending => " ▲",
                        _ => ""
                    };
                }
                btn.Content = title;
            }
        }
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        if (args.ItemContainer is ListViewItem lvi && lvi.ContentTemplateRoot is Grid rowGrid)
        {
            if (rowGrid.Tag is not int ver || ver != _layoutVersion)
            {
                ApplyRowLayout(rowGrid);
            }

            if (args.Item is ConnectionItem item)
            {
                foreach (var child in rowGrid.Children)
                {
                    if (child is StackPanel sp && sp.Tag is string key)
                    {
                        if (key == "Chains")
                            PopulateTextWithFlags(sp, item.ChainsDisplay, item.ForegroundBrush);
                        else if (key == "Outbound")
                            PopulateTextWithFlags(sp, item.OutboundNodeDisplay, item.ForegroundBrush);
                    }
                }
            }
        }
    }

    private void ApplyRowLayout(Grid rowGrid)
    {
        if (_vm is null) return;
        rowGrid.Tag = _layoutVersion;
        rowGrid.ColumnDefinitions.Clear();

        var activeMap = new Dictionary<string, int>(_vm.ActiveColumnKeys.Count, StringComparer.Ordinal);
        for (int i = 0; i < _vm.ActiveColumnKeys.Count; i++)
        {
            string key = _vm.ActiveColumnKeys[i];
            activeMap[key] = i;
            var def = ConnectionsViewModel.AllColumnDefs.First(d => d.Key == key);
            double w = _vm.ColumnWidths.GetValueOrDefault(key, def.DefaultWidth);
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        }

        foreach (var child in rowGrid.Children)
        {
            if (child is FrameworkElement fe && fe.Tag is string cellKey)
            {
                if (activeMap.TryGetValue(cellKey, out int colIdx))
                {
                    fe.Visibility = Visibility.Visible;
                    Grid.SetColumn(fe, colIdx);
                }
                else
                {
                    fe.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    private void OnRowCloseClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not FrameworkElement fe) return;
        if (fe.DataContext is ConnectionItem item)
            _ = _vm.CloseSingleConnectionAsync(item.Id);
    }

    private void OnCellRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_vm is null || sender is not FrameworkElement fe || fe.DataContext is not ConnectionItem item)
            return;

        e.Handled = true;
        _rightClickedColumnKey = fe.Tag as string ?? "Host";

        if (!ConnectionsListView.SelectedItems.Contains(item))
        {
            ConnectionsListView.SelectedItems.Clear();
            ConnectionsListView.SelectedItems.Add(item);
        }

        ShowRowContextMenu(fe, e.GetPosition(fe));
    }

    /// <summary>列ヘッダ専用右クリックメニュー（列幅自動調整のみ）</summary>
    private void ShowHeaderContextMenu(FrameworkElement target, Point pos)
    {
        if (_vm is null) return;
        var loc = LocalizationService.Instance;
        var flyout = new MenuFlyout();

        var mAutoFitCol = new MenuFlyoutItem { Text = loc.Get("Conn_Menu_AutoFitColumn") };
        mAutoFitCol.Click += (_, _) => AutoFitColumn(_rightClickedColumnKey);

        var mAutoFitAll = new MenuFlyoutItem { Text = loc.Get("Conn_Menu_AutoFitAllColumns") };
        mAutoFitAll.Click += (_, _) => AutoFitAllColumns();

        flyout.Items.Add(mAutoFitCol);
        flyout.Items.Add(mAutoFitAll);

        BindFlyoutOpenCloseEvents(flyout);
        flyout.ShowAt(target, pos);
    }

    /// <summary>データ行専用右クリックメニュー</summary>
    private void ShowRowContextMenu(FrameworkElement target, Point pos)
    {
        if (_vm is null) return;
        var loc = LocalizationService.Instance;
        var flyout = new MenuFlyout();

        var mCopyCell = new MenuFlyoutItem { Text = loc.Get("Menu_Copy") };
        mCopyCell.Click += (_, _) => CopySelectedColumnCellsToClipboard(_rightClickedColumnKey);

        var mCopyRows = new MenuFlyoutItem { Text = loc.Get("Conn_Menu_CopyRows") };
        mCopyRows.Click += (_, _) => CopySelectedRowsToClipboard();

        var mSelectAll = new MenuFlyoutItem { Text = loc.Get("Conn_Menu_SelectAll") };
        mSelectAll.Click += (_, _) => ConnectionsListView.SelectAll();

        var mCloseSel = new MenuFlyoutItem { Text = loc.Get("Conn_Menu_CloseSelected") };
        mCloseSel.Click += async (_, _) => await CloseSelectedItemsAsync();

        flyout.Items.Add(mCopyCell);
        flyout.Items.Add(mCopyRows);
        flyout.Items.Add(mSelectAll);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(mCloseSel);

        BindFlyoutOpenCloseEvents(flyout);
        flyout.ShowAt(target, pos);
    }

    private void BindFlyoutOpenCloseEvents(MenuFlyout flyout)
    {
        flyout.Opened += (_, _) =>
        {
            if (_vm is not null) _vm.IsContextMenuOpen = true;
        };
        flyout.Closed += (_, _) =>
        {
            if (_vm is not null) _vm.IsContextMenuOpen = false;
        };
    }

    private void AutoFitColumn(string colKey)
    {
        if (_vm is null || colKey == "Close") return;
        var def = ConnectionsViewModel.AllColumnDefs.First(d => d.Key == colKey);
        string headerText = LocalizationService.Instance.Get(def.LocKey) + " ▼";

        double maxWidth = MeasureTextWidth(headerText) + 24;
        double pad = def.HasEmoji ? 28 : 18;

        foreach (var item in _vm.DisplayedConnections)
        {
            string val = ConnectionsViewModel.GetStringColumnValue(item, colKey);
            if (string.IsNullOrEmpty(val)) continue;
            double w = MeasureTextWidth(val) + pad;
            if (w > maxWidth) maxWidth = w;
        }

        _vm.ColumnWidths[colKey] = Math.Clamp(Math.Ceiling(maxWidth), 46, 900);
        RebuildHeaderAndRows();
    }

    private void AutoFitAllColumns()
    {
        if (_vm is null) return;
        foreach (var key in _vm.ActiveColumnKeys.ToList())
        {
            if (key != "Close")
                AutoFitColumn(key);
        }
    }

    private static double MeasureTextWidth(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 12 };
        tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return tb.DesiredSize.Width;
    }

    private void CopySelectedColumnCellsToClipboard(string colKey)
    {
        if (colKey == "Close") return;
        var selected = ConnectionsListView.SelectedItems.OfType<ConnectionItem>().ToList();
        if (selected.Count == 0) return;

        var dp = new DataPackage();
        dp.SetText(string.Join(Environment.NewLine, selected.Select(i => ConnectionsViewModel.GetStringColumnValue(i, colKey))));
        Clipboard.SetContent(dp);

        if (_mainVm is not null)
            _mainVm.StatusBarText = LocalizationService.Instance.Format("Conn_StatusCopiedFmt", selected.Count);
    }

    private void CopySelectedRowsToClipboard()
    {
        if (_vm is null) return;
        var selected = ConnectionsListView.SelectedItems.OfType<ConnectionItem>().ToList();
        if (selected.Count == 0) return;

        var textCols = _vm.ActiveColumnKeys.Where(k => k != "Close").ToList();
        var lines = selected.Select(item =>
            string.Join('\t', textCols.Select(k => ConnectionsViewModel.GetStringColumnValue(item, k))));

        var dp = new DataPackage();
        dp.SetText(string.Join(Environment.NewLine, lines));
        Clipboard.SetContent(dp);

        if (_mainVm is not null)
            _mainVm.StatusBarText = LocalizationService.Instance.Format("Conn_StatusCopiedFmt", selected.Count);
    }

    private async System.Threading.Tasks.Task CloseSelectedItemsAsync()
    {
        if (_vm is null) return;
        var selected = ConnectionsListView.SelectedItems.OfType<ConnectionItem>().ToList();
        await _vm.CloseSelectedConnectionsAsync(selected);
    }

    private void OnListViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        bool isCtrl = ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (isCtrl && e.Key == VirtualKey.C)
        {
            CopySelectedRowsToClipboard();
            e.Handled = true;
        }
        else if (isCtrl && e.Key == VirtualKey.A)
        {
            ConnectionsListView.SelectAll();
            e.Handled = true;
        }
    }

    private void OnUpdateIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressIntervalEvent || _vm is null) return;
        if (CmbConnUpdateInterval.SelectedItem is ComboBoxItem item
            && int.TryParse(item.Tag?.ToString(), out int ms))
        {
            _vm.SetUpdateInterval(ms);
        }
    }

    private void OnSegActiveClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.StateFilter = ConnStateFilter.Active;
        UpdateSegmentVisuals(BtnSegActive, BtnSegClosed, BtnSegAll);
    }

    private void OnSegClosedClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.StateFilter = ConnStateFilter.Closed;
        UpdateSegmentVisuals(BtnSegClosed, BtnSegActive, BtnSegAll);
    }

    private void OnSegAllClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.StateFilter = ConnStateFilter.All;
        UpdateSegmentVisuals(BtnSegAll, BtnSegActive, BtnSegClosed);
    }

    private static void UpdateSegmentVisuals(Button active, Button inactive1, Button inactive2)
    {
        active.Background = new SolidColorBrush(Color.FromArgb(255, 0xED, 0xED, 0xEF));
        active.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x14, 0x14, 0x16));
        active.FontWeight = FontWeights.SemiBold;

        foreach (var btn in new[] { inactive1, inactive2 })
        {
            btn.Background = new SolidColorBrush(Colors.Transparent);
            btn.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA6));
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.SearchText = "";
    }

    private void OnOpenMc2BrowserClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "http://192.168.50.1:9990/ui/zashboard/#/",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private async void OnOpenIpFilterClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        var selected = await AppDialogs.ShowIpFilterDialogAsync(XamlRoot, _vm);
        if (selected is not null)
            _vm.ApplyIpFilter(selected);
    }

    private async void OnOpenColumnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || XamlRoot is null) return;
        var updatedCols = await AppDialogs.ShowConnectionColumnsDialogAsync(
            XamlRoot,
            _vm.ActiveColumnKeys,
            cols => _vm.SaveVisibleColumns(cols));
        if (updatedCols is not null)
            _vm.SaveVisibleColumns(updatedCols);
    }

    private async void OnCloseSelectedClick(object sender, RoutedEventArgs e) => await CloseSelectedItemsAsync();
}