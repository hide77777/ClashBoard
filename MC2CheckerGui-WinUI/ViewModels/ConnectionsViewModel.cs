using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC2CheckerGui.Models;
using MC2CheckerGui.Services;
using Microsoft.UI.Dispatching;

namespace MC2CheckerGui.ViewModels;

public enum ConnStateFilter { Active, Closed, All }
public enum ConnSortOrder { None, Ascending, Descending }

public sealed record ConnectionColumnDef(string Key, string LocKey, double DefaultWidth, bool HasEmoji);

public sealed partial class ConnectionsViewModel : ObservableObject, IDisposable
{
    public const int MaxClosedConnections = 500;
    public const long ScrollSuppressMs = 600;
    public const long ListRebuildThrottleMs = 400;

    public static readonly IReadOnlyList<ConnectionColumnDef> AllColumnDefs =
    [
        new("Host",       "Conn_Col_Host",       250, false),
        new("Close",      "Conn_Col_Close",       50, false),
        new("RuleDest",   "Conn_Col_RuleDest",   200, false),
        new("Chains",     "Conn_Col_Chains",     270, true),
        new("DlSpeed",    "Conn_Col_DlSpeed",     95, false),
        new("UlSpeed",    "Conn_Col_UlSpeed",     95, false),
        new("DlTotal",    "Conn_Col_DlTotal",     85, false),
        new("UlTotal",    "Conn_Col_UlTotal",     85, false),
        new("Duration",   "Conn_Col_Duration",    80, false),
        new("Protocol",   "Conn_Col_Protocol",   115, false),
        new("Type",       "Conn_Col_Type",        85, false),
        new("Process",    "Conn_Col_Process",    140, false),
        new("RuleOnly",   "Conn_Col_RuleOnly",   130, false),
        new("Outbound",   "Conn_Col_Outbound",   210, true),
        new("SourceIp",   "Conn_Col_SourceIp",   130, false),
        new("SourcePort", "Conn_Col_SourcePort",  90, false),
        new("SourceFull", "Conn_Col_SourceFull", 150, false),
        new("SniffHost",  "Conn_Col_SniffHost",  200, false),
        new("DestIp",     "Conn_Col_DestIp",     135, false),
        new("DestPort",   "Conn_Col_DestPort",    85, false)
    ];

    private readonly DispatcherQueue _dispatcher;
    private readonly MainViewModel _mainVm;
    private readonly RouterApiService _routerApi = new();
    private readonly DispatcherQueueTimer _pollTimer;
    private readonly object _masterLock = new();

    private readonly List<ConnectionItem> _masterConnections = new();
    private readonly Dictionary<string, ConnectionItem> _masterMap = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectedSourceIps = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _searchDebounceCts;
    private Regex? _compiledSearchRegex;
    private long _lastPollTicks;
    private long _lastUserScrollTick;
    private long _lastListRebuildTick;
    private bool _isFetching;
    private bool _needsUiSyncOnVisible;
    private bool _hasPendingListRebuild;

    public ObservableCollection<ConnectionItem> DisplayedConnections { get; } = new();
    public List<string> ActiveColumnKeys { get; private set; } = new();
    public Dictionary<string, double> ColumnWidths { get; } = new(StringComparer.Ordinal);

    /// <summary>ビューポート内の可視アイテム集合を取得するデリゲート（UI 通知最小化用）</summary>
    public Func<IReadOnlySet<ConnectionItem>?>? GetVisibleItemsProvider { get; set; }

    /// <summary>リスト一括置換時にスクロール・選択状態を復元するためのコールバック</summary>
    public Action<Action>? ReplaceListPreservingView { get; set; }

    public bool IsTabVisible { get; private set; }
    public bool IsPointerPressed { get; set; }
    public bool IsContextMenuOpen { get; set; }

    [ObservableProperty] private ConnStateFilter _stateFilter = ConnStateFilter.Active;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isCollecting = true;
    [ObservableProperty] private int _updateIntervalMs = 1000;
    [ObservableProperty] private string _sortColumnKey = "";
    [ObservableProperty] private ConnSortOrder _sortOrder = ConnSortOrder.None;

    [ObservableProperty] private string _activeCountLabel = "";
    [ObservableProperty] private string _closedCountLabel = "";
    [ObservableProperty] private string _allCountLabel = "";
    [ObservableProperty] private string _ipFilterButtonLabel = "";
    [ObservableProperty] private string _collectButtonLabel = "";
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private bool _hasSummaryStats;
    [ObservableProperty] private string _summaryConnCountText = "";
    [ObservableProperty] private string _summaryDlSpeedText = "0 B/s";
    [ObservableProperty] private string _summaryUlSpeedText = "0 B/s";
    [ObservableProperty] private string _summaryDlTotalText = "0 B";
    [ObservableProperty] private string _summaryUlTotalText = "0 B";
    [ObservableProperty] private string _summaryMemoryText = "0 B";

    public event EventHandler? ColumnsLayoutChanged;

    public IReadOnlySet<string> SelectedSourceIps => _selectedSourceIps;

    public ConnectionsViewModel(DispatcherQueue dispatcher, MainViewModel mainVm)
    {
        _dispatcher = dispatcher;
        _mainVm = mainVm;

        foreach (var def in AllColumnDefs)
            ColumnWidths[def.Key] = def.DefaultWidth;

        _isCollecting = _mainVm.Settings.ConnectionCollectEnabled;
        _updateIntervalMs = _mainVm.Settings.ConnectionUpdateIntervalMs is 100 or 200 or 500 or 1000
            ? _mainVm.Settings.ConnectionUpdateIntervalMs
            : 1000;

        LoadVisibleColumnsFromSettings();
        RefreshLocalization();

        _pollTimer = _dispatcher.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromMilliseconds(_updateIntervalMs);
        _pollTimer.Tick += async (_, _) => await PollOnceAsync(force: false);
        if (_isCollecting)
            _pollTimer.Start();
    }

    public void SetTabVisible(bool visible)
    {
        IsTabVisible = visible;
        if (visible && (_needsUiSyncOnVisible || _hasPendingListRebuild))
        {
            _needsUiSyncOnVisible = false;
            _hasPendingListRebuild = false;
            _ = RebuildDisplayedListAsync(fullReset: true);
        }
    }

    public void SetUpdateInterval(int ms)
    {
        if (ms is not (100 or 200 or 500 or 1000)) ms = 1000;
        if (UpdateIntervalMs == ms) return;

        UpdateIntervalMs = ms;
        _pollTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _mainVm.Settings.ConnectionUpdateIntervalMs = ms;
        _mainVm.SaveCurrentSettings();
    }

    public void LoadVisibleColumnsFromSettings()
    {
        var saved = _mainVm.Settings.ConnectionVisibleColumns;
        var validKeys = AllColumnDefs.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        if (saved is { Count: > 0 })
        {
            var filtered = saved.Where(k => validKeys.Contains(k)).Distinct(StringComparer.Ordinal).ToList();
            ActiveColumnKeys = filtered.Count > 0 ? filtered : AppSettings.DefaultConnectionColumns.ToList();
        }
        else
        {
            ActiveColumnKeys = AppSettings.DefaultConnectionColumns.ToList();
        }
        ColumnsLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveVisibleColumns(List<string> newKeys)
    {
        ActiveColumnKeys = newKeys.Count > 0 ? newKeys.ToList() : AppSettings.DefaultConnectionColumns.ToList();
        _mainVm.Settings.ConnectionVisibleColumns = ActiveColumnKeys.ToList();
        _mainVm.SaveCurrentSettings();
        ColumnsLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshLocalization()
    {
        var loc = LocalizationService.Instance;
        UpdateFilterBadges();
        IpFilterButtonLabel = _selectedSourceIps.Count > 0
            ? loc.Format("Conn_IpFilterBtnFmt", _selectedSourceIps.Count)
            : loc.Get("Conn_IpFilterBtn");
        CollectButtonLabel = IsCollecting ? loc.Get("Conn_CollectOn") : loc.Get("Conn_CollectOff");
        if (string.IsNullOrEmpty(SummaryText))
            SummaryText = loc.Get("Conn_SummaryInit");
    }

    public void NotifyUserScrolled()
    {
        Volatile.Write(ref _lastUserScrollTick, Environment.TickCount64);
    }

    partial void OnStateFilterChanged(ConnStateFilter value) => _ = RebuildDisplayedListAsync(fullReset: true);

    partial void OnSearchTextChanged(string value)
    {
        _searchDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(60, cts.Token);
                _dispatcher.TryEnqueue(() =>
                {
                    CompileSearchRegex(value);
                    _ = RebuildDisplayedListAsync(fullReset: true);
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    partial void OnIsCollectingChanged(bool value)
    {
        var loc = LocalizationService.Instance;
        CollectButtonLabel = value ? loc.Get("Conn_CollectOn") : loc.Get("Conn_CollectOff");
    }

    private void CompileSearchRegex(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            _compiledSearchRegex = null;
            return;
        }
        try
        {
            _compiledSearchRegex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }
        catch
        {
            _compiledSearchRegex = null;
        }
    }

    /// <summary>3状態ソート: 1. 降順 ▼ → 2. 昇順 ▲ → 3. なし</summary>
    public void CycleColumnSort(string colKey)
    {
        if (colKey == "Close") return;
        if (SortColumnKey != colKey)
        {
            SortColumnKey = colKey;
            SortOrder = ConnSortOrder.Descending;
        }
        else
        {
            SortOrder = SortOrder switch
            {
                ConnSortOrder.None => ConnSortOrder.Descending,
                ConnSortOrder.Descending => ConnSortOrder.Ascending,
                _ => ConnSortOrder.None
            };
            if (SortOrder == ConnSortOrder.None)
                SortColumnKey = "";
        }
        _ = RebuildDisplayedListAsync(fullReset: true);
    }

    public void ApplyIpFilter(IEnumerable<string> selectedIps)
    {
        _selectedSourceIps.Clear();
        foreach (var ip in selectedIps)
        {
            if (!string.IsNullOrWhiteSpace(ip))
                _selectedSourceIps.Add(ip.Trim());
        }
        RefreshLocalization();
        _ = RebuildDisplayedListAsync(fullReset: true);
    }

    public List<string> GetCurrentDistinctSourceIps()
    {
        List<string> allIps;
        lock (_masterLock)
        {
            allIps = _masterConnections
                .Where(c => c.IsActive)
                .Select(c => c.SourceIpOnly)
                .Where(ip => !string.IsNullOrEmpty(ip))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        allIps.Sort((a, b) =>
        {
            int rankA = GetIpRank(a);
            int rankB = GetIpRank(b);
            int cmp = rankA.CompareTo(rankB);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a, b);
        });
        return allIps;
    }

    private static int GetIpRank(string ip)
    {
        if (ip.Equals("Inner", StringComparison.OrdinalIgnoreCase)) return 0;
        if (ip.Contains(':')) return 2;
        return 1;
    }

    [RelayCommand]
    public async Task ToggleCollectAsync()
    {
        IsCollecting = !IsCollecting;
        _mainVm.Settings.ConnectionCollectEnabled = IsCollecting;
        _mainVm.SaveCurrentSettings();

        if (IsCollecting)
        {
            _lastPollTicks = 0;
            _pollTimer.Start();
            await PollOnceAsync(force: true);
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    [RelayCommand]
    public async Task ForceRefreshAsync()
    {
        Volatile.Write(ref _lastUserScrollTick, 0);
        await PollOnceAsync(force: true);
    }

    [RelayCommand]
    public void ClearConnections()
    {
        lock (_masterLock)
        {
            _masterConnections.Clear();
            _masterMap.Clear();
        }
        _lastPollTicks = 0;
        DisplayedConnections.Clear();
        UpdateFilterBadges();
        HasSummaryStats = false;
        SummaryText = LocalizationService.Instance.Get("Conn_SummaryInit");
    }

    [RelayCommand]
    public async Task CloseSingleConnectionAsync(string? id)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(_mainVm.RouterApiUrl)) return;
        try
        {
            await _routerApi.CloseConnectionAsync(_mainVm.RouterApiUrl, _mainVm.RouterSecret, id);
            await PollOnceAsync(force: true);
        }
        catch (Exception ex)
        {
            _mainVm.AppendLog(LocalizationService.Instance.Format("Conn_LogCloseErrFmt", id, ex.Message));
        }
    }

    public async Task CloseSelectedConnectionsAsync(IReadOnlyList<ConnectionItem> selectedItems)
    {
        if (selectedItems.Count == 0 || string.IsNullOrWhiteSpace(_mainVm.RouterApiUrl)) return;
        foreach (var item in selectedItems.Where(i => i.IsActive).ToList())
        {
            try
            {
                await _routerApi.CloseConnectionAsync(_mainVm.RouterApiUrl, _mainVm.RouterSecret, item.Id);
            }
            catch (Exception ex)
            {
                _mainVm.AppendLog(LocalizationService.Instance.Format("Conn_LogCloseErrFmt", item.Id, ex.Message));
            }
        }
        await PollOnceAsync(force: true);
    }

    [RelayCommand]
    public async Task CloseAllConnectionsAsync()
    {
        if (string.IsNullOrWhiteSpace(_mainVm.RouterApiUrl)) return;
        try
        {
            await _routerApi.CloseAllConnectionsAsync(_mainVm.RouterApiUrl, _mainVm.RouterSecret);
            await PollOnceAsync(force: true);
        }
        catch (Exception ex)
        {
            _mainVm.AppendLog(LocalizationService.Instance.Format("Conn_LogCloseAllErrFmt", ex.Message));
        }
    }

    private bool IsUiInteractionSuppressed()
    {
        if (IsPointerPressed || IsContextMenuOpen) return true;
        return Environment.TickCount64 - Volatile.Read(ref _lastUserScrollTick) < ScrollSuppressMs;
    }

    public async Task PollOnceAsync(bool force)
    {
        if (_isFetching) return;
        if (!force && !IsCollecting) return;
        if (!force && IsUiInteractionSuppressed()) return;

        string baseUrl = _mainVm.RouterApiUrl;
        var loc = LocalizationService.Instance;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            HasSummaryStats = false;
            SummaryText = loc.Get("Conn_SummaryNoUrl");
            return;
        }

        _isFetching = true;
        try
        {
            var resp = await _routerApi.GetConnectionsAsync(baseUrl, _mainVm.RouterSecret);
            if (resp is null) return;

            long nowTicks = Stopwatch.GetTimestamp();
            double dt = _lastPollTicks == 0 ? 1.0 : Math.Max(0.2, Stopwatch.GetElapsedTime(_lastPollTicks, nowTicks).TotalSeconds);
            _lastPollTicks = nowTicks;
            var now = DateTimeOffset.Now;

            var stateFilter = StateFilter;
            var selectedIps = _selectedSourceIps.Count > 0 ? _selectedSourceIps.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            var searchText = SearchText;
            var regex = _compiledSearchRegex;
            var sortCol = SortColumnKey;
            var sortOrd = SortOrder;

            // バックグラウンドでデータ更新・整形・フィルタ・ソートを一括実行
            var result = await Task.Run(() =>
            {
                double totalDlBps = 0;
                double totalUlBps = 0;
                var activeIds = new HashSet<string>(StringComparer.Ordinal);
                int activeCount = 0;
                int totalCount = 0;
                List<ConnectionItem> filteredSorted;

                lock (_masterLock)
                {
                    foreach (var raw in resp.Connections)
                    {
                        if (string.IsNullOrEmpty(raw.Id)) continue;
                        activeIds.Add(raw.Id);

                        if (_masterMap.TryGetValue(raw.Id, out var existing))
                        {
                            double dlSpd = Math.Max(0, (raw.Download - existing.Download) / dt);
                            double ulSpd = Math.Max(0, (raw.Upload - existing.Upload) / dt);
                            totalDlBps += dlSpd;
                            totalUlBps += ulSpd;
                            existing.ApplyLiveUpdate(raw.Download, raw.Upload, dlSpd, ulSpd, isActive: true, now, notifyUi: false);
                        }
                        else
                        {
                            double dlSpd = Math.Max(0, raw.Download / dt);
                            double ulSpd = Math.Max(0, raw.Upload / dt);
                            totalDlBps += dlSpd;
                            totalUlBps += ulSpd;
                            raw.InitializeStaticDisplay(dlSpd, ulSpd, now);
                            _masterMap[raw.Id] = raw;
                            _masterConnections.Insert(0, raw);
                        }
                    }

                    // 消えた接続をクローズ済みへ遷移（すでにクローズ済みならスキップ）
                    foreach (var item in _masterConnections)
                    {
                        if (item.IsActive && !activeIds.Contains(item.Id))
                        {
                            item.ApplyLiveUpdate(item.Download, item.Upload, 0, 0, isActive: false, now, notifyUi: false);
                        }
                        else if (!item.IsActive)
                        {
                            item.ApplyLiveUpdate(item.Download, item.Upload, 0, 0, isActive: false, now, notifyUi: false);
                        }
                    }

                    // クローズ履歴上限 500 件を維持（古いものを削除）
                    int closedCount = 0;
                    for (int i = 0; i < _masterConnections.Count; i++)
                    {
                        if (!_masterConnections[i].IsActive) closedCount++;
                    }
                    if (closedCount > MaxClosedConnections)
                    {
                        int toRemove = closedCount - MaxClosedConnections;
                        for (int i = _masterConnections.Count - 1; i >= 0 && toRemove > 0; i--)
                        {
                            var item = _masterConnections[i];
                            if (!item.IsActive)
                            {
                                _masterConnections.RemoveAt(i);
                                _masterMap.Remove(item.Id);
                                toRemove--;
                            }
                        }
                    }

                    for (int i = 0; i < _masterConnections.Count; i++)
                    {
                        if (_masterConnections[i].IsActive) activeCount++;
                    }
                    totalCount = _masterConnections.Count;

                    filteredSorted = FilterAndSortCore(_masterConnections, stateFilter, selectedIps, searchText, regex, sortCol, sortOrd);
                }

                return (totalDlBps, totalUlBps, activeCount, totalCount, filteredSorted);
            });

            // バッジ・サマリー更新
            int closedCnt = result.totalCount - result.activeCount;
            ActiveCountLabel = loc.Format("Conn_FilterActiveFmt", result.activeCount);
            ClosedCountLabel = loc.Format("Conn_FilterClosedFmt", closedCnt);
            AllCountLabel = loc.Format("Conn_FilterAllFmt", result.totalCount);
            string dlSpdStr = ConnectionItem.FormatSpeed(result.totalDlBps);
            string ulSpdStr = ConnectionItem.FormatSpeed(result.totalUlBps);
            string dlTotStr = ConnectionItem.FormatSize(resp.DownloadTotal);
            string ulTotStr = ConnectionItem.FormatSize(resp.UploadTotal);
            string memStr = ConnectionItem.FormatSize(resp.Memory);

            SummaryConnCountText = $"{loc.Get("Tab_Connections")}: {resp.Connections.Count}";
            SummaryDlSpeedText = dlSpdStr;
            SummaryUlSpeedText = ulSpdStr;
            SummaryDlTotalText = dlTotStr;
            SummaryUlTotalText = ulTotStr;
            SummaryMemoryText = memStr;
            HasSummaryStats = true;
            SummaryText = loc.Format("Conn_SummaryFmt",
                resp.Connections.Count,
                dlSpdStr,
                ulSpdStr,
                dlTotStr,
                ulTotStr,
                memStr);

            if (!IsTabVisible)
            {
                _needsUiSyncOnVisible = true;
                return;
            }

            if (!force && IsUiInteractionSuppressed())
            {
                _hasPendingListRebuild = true;
                return;
            }

            // ビューポート内の可視行のみ UI 通知を発火
            var visibleSet = GetVisibleItemsProvider?.Invoke();
            if (visibleSet is not null)
            {
                foreach (var visItem in visibleSet)
                    visItem.FlushUiNotifications();
            }

            // リスト再構築・動的ソートは 400ms 間隔に間引く
            long nowTickMs = Environment.TickCount64;
            bool isDynamicSort = sortOrd != ConnSortOrder.None
                && sortCol is "DlSpeed" or "UlSpeed" or "DlTotal" or "UlTotal" or "Duration";

            if (!force && (nowTickMs - _lastListRebuildTick < ListRebuildThrottleMs) && isDynamicSort)
            {
                _hasPendingListRebuild = true;
                return;
            }

            _lastListRebuildTick = nowTickMs;
            _hasPendingListRebuild = false;
            ApplyDisplayedListDiff(result.filteredSorted, fullReset: false);
        }
        catch (Exception ex)
        {
            HasSummaryStats = false;
            SummaryText = loc.Format("Conn_SummaryErrFmt", ex.Message);
        }
        finally
        {
            _isFetching = false;
        }
    }

    private void UpdateFilterBadges()
    {
        var loc = LocalizationService.Instance;
        int active, total;
        lock (_masterLock)
        {
            active = _masterConnections.Count(c => c.IsActive);
            total = _masterConnections.Count;
        }
        ActiveCountLabel = loc.Format("Conn_FilterActiveFmt", active);
        ClosedCountLabel = loc.Format("Conn_FilterClosedFmt", total - active);
        AllCountLabel = loc.Format("Conn_FilterAllFmt", total);
    }

    private async Task RebuildDisplayedListAsync(bool fullReset)
    {
        var stateFilter = StateFilter;
        var selectedIps = _selectedSourceIps.Count > 0 ? _selectedSourceIps.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var searchText = SearchText;
        var regex = _compiledSearchRegex;
        var sortCol = SortColumnKey;
        var sortOrd = SortOrder;

        var nextList = await Task.Run(() =>
        {
            lock (_masterLock)
            {
                return FilterAndSortCore(_masterConnections, stateFilter, selectedIps, searchText, regex, sortCol, sortOrd);
            }
        });

        _lastListRebuildTick = Environment.TickCount64;
        ApplyDisplayedListDiff(nextList, fullReset);
    }

    private void ApplyDisplayedListDiff(List<ConnectionItem> nextList, bool fullReset)
    {
        if (fullReset || Math.Abs(DisplayedConnections.Count - nextList.Count) > 25)
        {
            ReplaceListAll(nextList);
            return;
        }

        // O(N) 差分同期（Move 多発時は一括置換へフォールバック）
        var nextSet = nextList.ToHashSet();
        for (int i = DisplayedConnections.Count - 1; i >= 0; i--)
        {
            if (!nextSet.Contains(DisplayedConnections[i]))
                DisplayedConnections.RemoveAt(i);
        }

        var indexMap = new Dictionary<ConnectionItem, int>(DisplayedConnections.Count);
        for (int i = 0; i < DisplayedConnections.Count; i++)
            indexMap[DisplayedConnections[i]] = i;

        int moveCount = 0;
        for (int i = 0; i < nextList.Count; i++)
        {
            var desired = nextList[i];
            if (i >= DisplayedConnections.Count)
            {
                DisplayedConnections.Add(desired);
                indexMap[desired] = i;
            }
            else if (!ReferenceEquals(DisplayedConnections[i], desired))
            {
                if (indexMap.TryGetValue(desired, out int existingIdx) && existingIdx > i)
                {
                    moveCount++;
                    if (moveCount > 25)
                    {
                        ReplaceListAll(nextList);
                        return;
                    }
                    DisplayedConnections.Move(existingIdx, i);
                    for (int k = i; k <= existingIdx; k++)
                        indexMap[DisplayedConnections[k]] = k;
                }
                else
                {
                    DisplayedConnections.Insert(i, desired);
                    for (int k = i; k < DisplayedConnections.Count; k++)
                        indexMap[DisplayedConnections[k]] = k;
                }
            }
        }
    }

    private void ReplaceListAll(List<ConnectionItem> nextList)
    {
        void DoReplace()
        {
            DisplayedConnections.Clear();
            foreach (var item in nextList)
                DisplayedConnections.Add(item);
        }

        if (ReplaceListPreservingView is not null)
            ReplaceListPreservingView(DoReplace);
        else
            DoReplace();
    }

    private static List<ConnectionItem> FilterAndSortCore(
        List<ConnectionItem> master,
        ConnStateFilter stateFilter,
        HashSet<string>? selectedIps,
        string searchText,
        Regex? regex,
        string sortCol,
        ConnSortOrder sortOrd)
    {
        IEnumerable<ConnectionItem> query = master;

        query = stateFilter switch
        {
            ConnStateFilter.Active => query.Where(c => c.IsActive),
            ConnStateFilter.Closed => query.Where(c => !c.IsActive),
            _ => query
        };

        if (selectedIps is { Count: > 0 })
        {
            query = query.Where(c => selectedIps.Contains(c.SourceIpOnly));
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            if (regex is not null)
                query = query.Where(c => regex.IsMatch(c.SearchTarget));
            else
                query = query.Where(c => c.SearchTarget.Contains(searchText, StringComparison.OrdinalIgnoreCase));
        }

        return ApplySort(query, sortCol, sortOrd).ToList();
    }

    private static IEnumerable<ConnectionItem> ApplySort(IEnumerable<ConnectionItem> source, string sortCol, ConnSortOrder sortOrd)
    {
        if (sortOrd == ConnSortOrder.None || string.IsNullOrEmpty(sortCol))
            return source;

        bool asc = sortOrd == ConnSortOrder.Ascending;
        return sortCol switch
        {
            "DlSpeed" => asc ? source.OrderBy(c => c.DownloadSpeedBps) : source.OrderByDescending(c => c.DownloadSpeedBps),
            "UlSpeed" => asc ? source.OrderBy(c => c.UploadSpeedBps) : source.OrderByDescending(c => c.UploadSpeedBps),
            "DlTotal" => asc ? source.OrderBy(c => c.Download) : source.OrderByDescending(c => c.Download),
            "UlTotal" => asc ? source.OrderBy(c => c.Upload) : source.OrderByDescending(c => c.Upload),
            "SourcePort" => asc ? source.OrderBy(c => c.SourcePortNum) : source.OrderByDescending(c => c.SourcePortNum),
            "DestPort" => asc ? source.OrderBy(c => c.DestPortNum) : source.OrderByDescending(c => c.DestPortNum),
            // 接続時間: 開始時刻が古いほど接続時間が長い
            "Duration" => asc ? source.OrderByDescending(c => c.Start) : source.OrderBy(c => c.Start),
            _ => asc
                ? source.OrderBy(c => GetStringColumnValue(c, sortCol), StringComparer.OrdinalIgnoreCase)
                : source.OrderByDescending(c => GetStringColumnValue(c, sortCol), StringComparer.OrdinalIgnoreCase)
        };
    }

    public static string GetStringColumnValue(ConnectionItem c, string key) => key switch
    {
        "Host" => c.HostDisplay,
        "RuleDest" => c.RuleDisplay,
        "Chains" => c.ChainsDisplay,
        "DlSpeed" => c.DownloadSpeedText,
        "UlSpeed" => c.UploadSpeedText,
        "DlTotal" => c.DownloadTotalText,
        "UlTotal" => c.UploadTotalText,
        "Duration" => c.DurationText,
        "Protocol" => c.NetworkTypeDisplay,
        "Type" => c.TypeOnlyDisplay,
        "Process" => c.ProcessDisplay,
        "RuleOnly" => c.RuleNameOnly,
        "Outbound" => c.OutboundNodeDisplay,
        "SourceIp" => c.SourceIpOnly,
        "SourcePort" => c.SourcePortOnly,
        "SourceFull" => c.SourceDisplay,
        "SniffHost" => c.SniffHostOnly,
        "DestIp" => c.DestinationIpOnly,
        "DestPort" => c.DestinationPortOnly,
        _ => ""
    };

    public void Dispose()
    {
        _searchDebounceCts?.Cancel();
        _pollTimer.Stop();
        _routerApi.Dispose();
    }
}