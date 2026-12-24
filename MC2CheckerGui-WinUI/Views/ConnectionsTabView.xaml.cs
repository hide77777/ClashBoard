using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using MC2CheckerGui.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Input;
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
    private int _dragColIndex = -1;
    private double _dragStartX;
    private double _dragStartWidth;
    private static readonly InputCursor ResizeWestEastCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    private ScrollViewer? _listScrollViewer;
    private bool _suppressIntervalEvent;
    private bool _suppressMaxCountEvent;
    private bool _isDragSelectingRows;
    private int _dragSelectAnchorIndex = -1;
    private int _dragSelectCurrentIndex = -1;
    private enum ScrollPinMode { Offset, Top, Bottom }

    private bool _isRestoringScroll;
    private bool _scrollEventsAttached;
    private long _scrollRestoreVersion;
    private double _pinnedScrollOffset;
    private ScrollPinMode _pinnedScrollMode = ScrollPinMode.Top;
    private long _lastUserScrollInputTick;
    private const long UserScrollWindowMs = 800;
    private int _pendingFlagRefresh;

    private static void PopulateChainsWithFlags(StackPanel panel, string text, Brush foreground)
        => FlagIconHelper.PopulateSegmentedNodesWithFlags(panel, text, " ◎ ", foreground, flagWidth: 15, flagHeight: 10, flagRightMargin: 2);

    private static void PopulateOutboundWithFlags(StackPanel panel, string text, Brush foreground)
        => FlagIconHelper.PopulateNodeWithFlag(panel, text, foreground, flagWidth: 15, flagHeight: 10, flagRightMargin: 2);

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
        Unloaded += OnUnloaded;
    }

    public void Initialize(MainViewModel mainVm, ConnectionsViewModel connVm)
    {
        _mainVm = mainVm;
        _vm = connVm;
        DataContext = connVm;

        _vm.GetVisibleItemsProvider = GetVisibleItems;
        _vm.ReplaceListPreservingView = ReplaceListPreservingView;
        _vm.PreserveScrollView = PreserveScrollView;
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

        _suppressMaxCountEvent = true;
        TxtConnMaxCount.Text = _vm.MaxConnectionCount.ToString();
        _suppressMaxCountEvent = false;

        ApplyLocalization();
        UpdateCollectButtonVisual();
        UpdateSummaryBarVisual();
        RebuildHeaderAndRows();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
                return sv;
            var found = FindScrollViewer(child);
            if (found is not null)
                return found;
        }
        return null;
    }

    private bool IsUserScrollingActive()
    {
        if (_vm?.IsPointerPressed == true) return true;
        return Environment.TickCount64 - _lastUserScrollInputTick < UserScrollWindowMs;
    }

    private void MarkUserScrollInput()
    {
        _lastUserScrollInputTick = Environment.TickCount64;
        _scrollRestoreVersion++;
        _vm?.NotifyUserScrolled();
    }

    private double ResolvePinnedTargetOffset()
    {
        if (_listScrollViewer is null) return 0;
        double maxScroll = Math.Max(0, _listScrollViewer.ScrollableHeight);
        return _pinnedScrollMode switch
        {
            ScrollPinMode.Top => 0,
            ScrollPinMode.Bottom => maxScroll,
            _ => Math.Clamp(_pinnedScrollOffset, 0, maxScroll)
        };
    }

    private void UpdatePinnedModeFromOffset(double current)
    {
        if (_listScrollViewer is null) return;
        double maxScroll = Math.Max(0, _listScrollViewer.ScrollableHeight);
        if (current <= 1.0)
        {
            _pinnedScrollMode = ScrollPinMode.Top;
            _pinnedScrollOffset = 0;
        }
        else if (maxScroll > 0 && current >= maxScroll - 1.5)
        {
            _pinnedScrollMode = ScrollPinMode.Bottom;
            _pinnedScrollOffset = maxScroll;
        }
        else
        {
            _pinnedScrollMode = ScrollPinMode.Offset;
            _pinnedScrollOffset = current;
        }
    }

    private void EnsureScrollViewer()
    {
        if (_listScrollViewer is null)
        {
            _listScrollViewer = FindScrollViewer(ConnectionsListView);
            if (_listScrollViewer is not null && !_scrollEventsAttached)
            {
                _scrollEventsAttached = true;
                UpdatePinnedModeFromOffset(_listScrollViewer.VerticalOffset);
                _listScrollViewer.ViewChanged += OnListViewScrollChanged;
            }
        }
    }

    private void OnListViewScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_listScrollViewer is null || _isRestoringScroll) return;

        double current = _listScrollViewer.VerticalOffset;
        if (IsUserScrollingActive())
        {
            UpdatePinnedModeFromOffset(current);
            _vm?.NotifyUserScrolled();
            return;
        }

        // ユーザー操作以外の勝手なスクロール（ソート・追加時のアンカー追従など）は固定位置（一番上 / 一番下 / 記録位置）へ引き戻す
        double target = ResolvePinnedTargetOffset();
        if (Math.Abs(current - target) > 0.5)
        {
            _isRestoringScroll = true;
            try
            {
                _listScrollViewer.ChangeView(null, target, null, disableAnimation: true);
            }
            finally
            {
                _isRestoringScroll = false;
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        NodeRegionStore.RegionChanged -= OnNodeRegionChanged;
        NodeRegionStore.RegionChanged += OnNodeRegionChanged;
        EnsureScrollViewer();

        ConnectionsListView.AddHandler(BringIntoViewRequestedEvent, new TypedEventHandler<UIElement, BringIntoViewRequestedEventArgs>((_, args) =>
        {
            if (!IsUserScrollingActive())
                args.Handled = true;
        }), true);
        ConnectionsListView.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) =>
        {
            MarkUserScrollInput();
        }), true);
        ConnectionsListView.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _lastUserScrollInputTick = Environment.TickCount64;
            _scrollRestoreVersion++;
            _vm?.IsPointerPressed = true;
        }), true);
        ConnectionsListView.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            _lastUserScrollInputTick = Environment.TickCount64;
            _vm?.IsPointerPressed = false;
        }), true);
        ConnectionsListView.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            _vm?.IsPointerPressed = false;
        }), true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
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
            RefreshVisibleRowFlags();
        });
    }

    private void RefreshVisibleRowFlags()
    {
        if (_vm is null) return;
        foreach (var item in _vm.DisplayedConnections)
        {
            if (ConnectionsListView.ContainerFromItem(item) is ListViewItem lvi
                && lvi.ContentTemplateRoot is Grid rowGrid)
            {
                foreach (var child in rowGrid.Children)
                {
                    if (child is StackPanel sp && sp.Tag is string key)
                    {
                        if (key == "Chains")
                            PopulateChainsWithFlags(sp, item.ChainsDisplay, item.ForegroundBrush);
                        else if (key == "Outbound")
                            PopulateOutboundWithFlags(sp, item.OutboundNodeDisplay, item.ForegroundBrush);
                    }
                }
            }
        }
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

    private void PreserveScrollView(Action updateAction)
    {
        EnsureScrollViewer();
        if (_listScrollViewer is null)
        {
            updateAction();
            return;
        }

        // ユーザー操作中でなければ直前に記録した固定位置（一番上 / 一番下 / 記録オフセット）を基準にする
        if (IsUserScrollingActive())
            UpdatePinnedModeFromOffset(_listScrollViewer.VerticalOffset);

        long version = ++_scrollRestoreVersion;

        _isRestoringScroll = true;
        try
        {
            updateAction();
            RestoreScrollOffsetImmediate(ResolvePinnedTargetOffset());
        }
        finally
        {
            _isRestoringScroll = false;
        }

        // レイアウト確定後の遅延スクロール調整（アンカー追従や ScrollableHeight 更新）後に固定位置を適用する
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_listScrollViewer is null || _scrollRestoreVersion != version) return;
            if (IsUserScrollingActive() || _vm?.IsContextMenuOpen == true) return;
            double target = ResolvePinnedTargetOffset();
            if (Math.Abs(_listScrollViewer.VerticalOffset - target) > 0.5)
            {
                _isRestoringScroll = true;
                try
                {
                    RestoreScrollOffsetImmediate(target);
                }
                finally
                {
                    _isRestoringScroll = false;
                }
            }
        });
    }

    private void RestoreScrollOffsetImmediate(double targetOffset)
    {
        if (_listScrollViewer is null) return;
        double clamped = Math.Max(0, targetOffset);
        if (Math.Abs(_listScrollViewer.VerticalOffset - clamped) > 0.5)
        {
            _listScrollViewer.ChangeView(null, clamped, null, disableAnimation: true);
        }
    }

    private void ReplaceListPreservingView(Action replaceAction)
    {
        var selectedIds = ConnectionsListView.SelectedItems
            .OfType<ConnectionItem>()
            .Select(i => i.Id)
            .ToHashSet(StringComparer.Ordinal);

        PreserveScrollView(() =>
        {
            replaceAction();

            if (selectedIds.Count > 0 && _vm is not null)
            {
                foreach (var item in _vm.DisplayedConnections)
                {
                    if (selectedIds.Contains(item.Id))
                        ConnectionsListView.SelectedItems.Add(item);
                }
            }
        });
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
        LblConnMaxCount.Text = loc.Get("Conn_MaxCountLabel");
        ToolTipService.SetToolTip(LblConnMaxCount, loc.Get("Conn_MaxCountTip"));
        ToolTipService.SetToolTip(TxtConnMaxCount, loc.Get("Conn_MaxCountTip"));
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

            if (key != "Close")
            {
                int colIndex = i;
                string colKey = key;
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
                    _dragColIndex = colIndex;
                    _dragStartX = e.GetCurrentPoint(HeaderGrid).Position.X;
                    _dragStartWidth = HeaderGrid.ColumnDefinitions[colIndex].ActualWidth;
                    thumb.CapturePointer(e.Pointer);
                };
                thumb.PointerMoved += (_, e) =>
                {
                    if (_dragColIndex != colIndex || _vm is null) return;
                    e.Handled = true;
                    double curX = e.GetCurrentPoint(HeaderGrid).Position.X;
                    double newWidth = Math.Clamp(Math.Round(_dragStartWidth + (curX - _dragStartX)), 46, 1200);
                    _vm.ColumnWidths[colKey] = newWidth;
                    ApplyColumnWidthLive(colIndex, newWidth);
                };
                void EndDrag(object _, PointerRoutedEventArgs e)
                {
                    if (_dragColIndex != colIndex) return;
                    _dragColIndex = -1;
                    thumb.ReleasePointerCapture(e.Pointer);
                    _vm?.SaveColumnWidths();
                }
                thumb.PointerReleased += EndDrag;
                thumb.PointerCaptureLost += EndDrag;
                thumb.Tapped += (_, e) => e.Handled = true;

                Grid.SetColumn(thumb, colIndex);
                HeaderGrid.Children.Add(thumb);
            }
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
                            PopulateChainsWithFlags(sp, item.ChainsDisplay, item.ForegroundBrush);
                        else if (key == "Outbound")
                            PopulateOutboundWithFlags(sp, item.OutboundNodeDisplay, item.ForegroundBrush);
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
            _vm?.IsContextMenuOpen = true;
        };
        flyout.Closed += (_, _) =>
        {
            _vm?.IsContextMenuOpen = false;
        };
    }

    private void ApplyColumnWidthLive(int colIndex, double width)
    {
        if (colIndex < 0 || colIndex >= HeaderGrid.ColumnDefinitions.Count) return;
        var gl = new GridLength(width);
        HeaderGrid.ColumnDefinitions[colIndex].Width = gl;

        if (_vm is null) return;
        foreach (var item in _vm.DisplayedConnections)
        {
            if (ConnectionsListView.ContainerFromItem(item) is ListViewItem lvi
                && lvi.ContentTemplateRoot is Grid rowGrid
                && colIndex < rowGrid.ColumnDefinitions.Count)
            {
                rowGrid.ColumnDefinitions[colIndex].Width = gl;
            }
        }
    }

    private void AutoFitColumn(string colKey)
    {
        if (_vm is null || colKey == "Close") return;
        AutoFitColumnCore(colKey);
        _vm.SaveColumnWidths();
        RebuildHeaderAndRows();
    }

    private void AutoFitAllColumns()
    {
        if (_vm is null) return;
        bool changed = false;
        foreach (var key in _vm.ActiveColumnKeys.ToList())
        {
            if (key == "Close") continue;
            AutoFitColumnCore(key);
            changed = true;
        }
        if (changed)
        {
            _vm.SaveColumnWidths();
            RebuildHeaderAndRows();
        }
    }

    private void AutoFitColumnCore(string colKey)
    {
        if (_vm is null) return;
        var def = ConnectionsViewModel.AllColumnDefs.First(d => d.Key == colKey);
        string headerText = LocalizationService.Instance.Get(def.LocKey) + " ▼";

        double maxWidth = MeasureTextWidth(headerText) + 24;
        // セルの左右 Margin="6,0" (=12px) と視認性のための余白
        double pad = def.HasEmoji ? 20 : 18;
        var measurePanel = def.HasEmoji ? new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 } : null;
        var measureBrush = new SolidColorBrush(Colors.White);

        foreach (var item in _vm.DisplayedConnections)
        {
            string val = ConnectionsViewModel.GetStringColumnValue(item, colKey);
            if (string.IsNullOrEmpty(val)) continue;

            double contentWidth = measurePanel is not null
                ? MeasureFlagPanelWidth(measurePanel, colKey, val, measureBrush)
                : MeasureTextWidth(val);
            double w = contentWidth + pad;
            if (w > maxWidth) maxWidth = w;
        }

        _vm.ColumnWidths[colKey] = Math.Clamp(Math.Ceiling(maxWidth), 46, 900);
    }

    private static double MeasureFlagPanelWidth(StackPanel panel, string colKey, string text, Brush foreground)
    {
        // 実描画と同じ要素構成（国旗 Image + Spacing + IsColorFontEnabled TextBlock）で計測する
        if (colKey == "Chains")
            PopulateChainsWithFlags(panel, text, foreground);
        else
            PopulateOutboundWithFlags(panel, text, foreground);
        panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return panel.DesiredSize.Width;
    }

    private static double MeasureTextWidth(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 12, IsColorFontEnabled = true };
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

        _mainVm?.StatusBarText = LocalizationService.Instance.Format("Conn_StatusCopiedFmt", selected.Count);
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

        _mainVm?.StatusBarText = LocalizationService.Instance.Format("Conn_StatusCopiedFmt", selected.Count);
    }

    private async System.Threading.Tasks.Task CloseSelectedItemsAsync()
    {
        if (_vm is null) return;
        var selected = ConnectionsListView.SelectedItems.OfType<ConnectionItem>().ToList();
        await _vm.CloseSelectedConnectionsAsync(selected);
    }

    private void OnListViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End or VirtualKey.Space)
        {
            MarkUserScrollInput();
        }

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

    private void OnMaxCountTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressMaxCountEvent || _vm is null) return;
        string text = TxtConnMaxCount.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _vm.SetMaxConnectionCount(0);
            return;
        }
        if (int.TryParse(text, out int maxCount) && maxCount >= 0)
        {
            _vm.SetMaxConnectionCount(maxCount);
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
        _vm?.SearchText = "";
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