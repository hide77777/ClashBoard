using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;
using Microsoft.UI.Dispatching;

namespace MC2CheckerGui.Services;

/// <summary>§6 自動監視 3層ハイブリッド死活監視・フェイルオーバーエンジン</summary>
public sealed class AutoMonitorService : IDisposable
{
    public const int DeadBlacklistMinutes = 10;
    public const int PassiveTriggerCooldownSec = 30;
    public const int MaxEvents = 300;
    public const int MaxLogs = 500;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly DispatcherQueue _dispatcher;
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<IReadOnlyList<SubscriptionProfile>> _getProfiles;
    private readonly Action<string, string>? _onRouterNodeSwitched;
    private readonly RouterApiService _routerApi = new();
    private readonly AutoMonitorMihomoService _mihomo = new();
    private readonly AutoMonitorProbeService _probe;
    private readonly SemaphoreSlim _activeCheckLock = new(1, 1);

    private CancellationTokenSource? _engineCts;
    private AutoMonitorSnapshot _snapshot = new();
    private bool _isRunning;
    private bool _isPausedForSpeedTest;

    // パッシブ監視用の直近トラフィック履歴 (グループ名 -> サンプル列)
    private sealed record TrafficSample(DateTime Utc, double DlBps, double UlBps, int ConnCount);
    private readonly Dictionary<string, List<TrafficSample>> _trafficHistory = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, long> _prevConnBytes = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, DateTime> _stallStartUtc = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, DateTime> _dropStartUtc = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, DateTime> _passiveTriggerCooldown = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, List<string>> _standbyPools = [with(StringComparer.OrdinalIgnoreCase)];

    public ObservableCollection<AutoMonitorGroupStatus> GroupStatuses { get; } = [];
    public ObservableCollection<AutoMonitorEventEntry> Events { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];

    public bool IsRunning => _isRunning;
    public bool IsPausedForSpeedTest
    {
        get => _isPausedForSpeedTest;
        set
        {
            if (_isPausedForSpeedTest == value) return;
            _isPausedForSpeedTest = value;
            NotifyUiSummary();
        }
    }

    public double TodayTrafficMb => _snapshot.TodayTrafficMb;
    public bool IsYouTubeCnDepleted => _snapshot.IsYouTubeCnDepleted;
    public event EventHandler? SummaryChanged;

    public AutoMonitorService(
        DispatcherQueue dispatcher,
        Func<AppSettings> getSettings,
        Func<IReadOnlyList<SubscriptionProfile>> getProfiles,
        Action<string, string>? onRouterNodeSwitched = null)
    {
        _dispatcher = dispatcher;
        _getSettings = getSettings;
        _getProfiles = getProfiles;
        _onRouterNodeSwitched = onRouterNodeSwitched;
        _probe = new AutoMonitorProbeService(_mihomo);

        LoadSnapshot();
    }

    public bool IsPeakHours()
    {
        var cfg = _getSettings().AutoMonitor ?? new AutoMonitorConfig();
        int h = DateTime.Now.Hour;
        int start = cfg.PeakStartHour;
        int end = cfg.PeakEndHour;
        if (start == end) return false;
        return start < end
            ? (h >= start && h < end)
            : (h >= start || h < end);
    }

    public async Task StartAsync()
    {
        if (_isRunning) return;
        _isRunning = true;

        var cts = new CancellationTokenSource();
        _engineCts = cts;
        NotifyUiSummary();

        var loc = LocalizationService.Instance;
        AppendLog(loc.Get("Log_Mon_Starting"));
        var settings = _getSettings();
        bool started = await _mihomo.StartOrReloadAsync(
            settings.MihomoPath,
            _getProfiles(),
            settings.UseRouterTestEngine,
            settings.RouterApiUrl,
            AppendLog,
            cts.Token);
        if (!started)
        {
            AppendLog(loc.Get("Log_Mon_MihomoFailed"));
        }
        else if (!_mihomo.IsRemoteRouterMode)
        {
            AppendLog(loc.Format("Log_Mon_MihomoStartedFmt", _mihomo.LocalNodes.Count));
        }

        _ = Task.Run(() => RunPassiveLoopAsync(cts.Token), cts.Token);
        _ = Task.Run(() => RunActivePingLoopAsync(cts.Token), cts.Token);
        _ = Task.Run(() => RunStandbyRefreshLoopAsync(cts.Token), cts.Token);
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _isRunning = false;
        _engineCts?.Cancel();
        _engineCts?.Dispose();
        _engineCts = null;
        _mihomo.Stop();
        AppendLog(LocalizationService.Instance.Get("Log_Mon_Stopped"));
        FlushStateSave();
        NotifyUiSummary();
    }

    public async Task ReloadProfilesAsync()
    {
        if (!_isRunning) return;
        var settings = _getSettings();
        var ct = _engineCts?.Token ?? CancellationToken.None;
        bool ok = await _mihomo.StartOrReloadAsync(
            settings.MihomoPath,
            _getProfiles(),
            settings.UseRouterTestEngine,
            settings.RouterApiUrl,
            AppendLog,
            ct);
        if (ok && !_mihomo.IsRemoteRouterMode)
            AppendLog(LocalizationService.Instance.Format("Log_Mon_ReloadedFmt", _mihomo.LocalNodes.Count));
    }

    public async Task CheckNowAsync()
    {
        if (IsPausedForSpeedTest) return;
        await RunActiveProbeCycleAsync(CancellationToken.None);
    }

    public async Task RefreshStandbyAllAsync()
    {
        if (IsPausedForSpeedTest) return;
        await RunStandbyRefreshCycleAsync(CancellationToken.None);
    }

    public void RefreshLogsLocalization()
    {
        var loc = LocalizationService.Instance;
        _dispatcher.TryEnqueue(() =>
        {
            for (int i = 0; i < Logs.Count; i++)
            {
                string translated = loc.TranslateLogLine(Logs[i]);
                if (!string.Equals(translated, Logs[i], StringComparison.Ordinal))
                    Logs[i] = translated;
            }
        });
    }

    public void ClearLogs()
    {
        _dispatcher.TryEnqueue(() =>
        {
            Logs.Clear();
            _snapshot.Logs.Clear();
        });
    }

    private async Task RunPassiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _getSettings().AutoMonitor ?? new AutoMonitorConfig();
                int delaySec = IsPeakHours() ? cfg.PassivePollPeakSec : cfg.PassivePollNormalSec;
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delaySec, 1, 60)), ct);
                await PollPassiveTrafficOnceAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppendLog(LocalizationService.Instance.Format("Log_Mon_Layer1ErrFmt", ex.Message));
            }
        }
    }

    private async Task RunActivePingLoopAsync(CancellationToken ct)
    {
        // 初回は少し待ってから実行
        try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!IsPausedForSpeedTest)
                    await RunActiveProbeCycleAsync(ct);

                var cfg = _getSettings().AutoMonitor ?? new AutoMonitorConfig();
                int sec = IsPeakHours() ? cfg.PeakPingIntervalSec : cfg.NormalPingIntervalSec;
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(sec, 10, 3600)), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppendLog(LocalizationService.Instance.Format("Log_Mon_Layer2ErrFmt", ex.Message));
            }
        }
    }

    private async Task RunStandbyRefreshLoopAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!IsPausedForSpeedTest)
                    await RunStandbyRefreshCycleAsync(ct);

                var cfg = _getSettings().AutoMonitor ?? new AutoMonitorConfig();
                int min = IsPeakHours() ? cfg.PeakRefreshIntervalMin : cfg.NormalRefreshIntervalMin;
                await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(min, 5, 1440)), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppendLog(LocalizationService.Instance.Format("Log_Mon_Layer3ErrFmt", ex.Message));
            }
        }
    }

    private async Task PollPassiveTrafficOnceAsync(CancellationToken ct)
    {
        var settings = _getSettings();
        string baseUrl = settings.RouterApiUrl ?? "";
        if (string.IsNullOrWhiteSpace(baseUrl)) return;

        var resp = await _routerApi.GetConnectionsAsync(baseUrl, settings.RouterSecret, ct);
        if (resp is null) return;

        var cfg = settings.AutoMonitor ?? new AutoMonitorConfig();
        var nowUtc = DateTime.UtcNow;
        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        var groupDl = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var groupUl = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var groupCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int intervalSec = IsPeakHours() ? cfg.PassivePollPeakSec : cfg.PassivePollNormalSec;
        double dt = Math.Max(1.0, intervalSec);

        foreach (var c in resp.Connections)
        {
            if (string.IsNullOrEmpty(c.Id) || c.Chains.Count < 2) continue;
            activeIds.Add(c.Id);

            long prevTotal = _prevConnBytes.GetValueOrDefault(c.Id, c.Download);
            long prevDl = prevTotal;
            _prevConnBytes[c.Id] = c.Download;
            double dlBps = Math.Max(0, (c.Download - prevDl) / dt);
            double ulBps = Math.Max(0, c.Upload / dt);

            // chains の末尾側がグループ名（ルーター構成に依存するため全チェーンをグループ照合）
            foreach (var ch in c.Chains)
            {
                groupDl[ch] = groupDl.GetValueOrDefault(ch) + dlBps;
                groupUl[ch] = groupUl.GetValueOrDefault(ch) + ulBps;
                groupCount[ch] = groupCount.GetValueOrDefault(ch) + 1;
            }
        }

        // 終了した接続をキャッシュから掃除
        foreach (var oldId in _prevConnBytes.Keys.Where(k => !activeIds.Contains(k)).ToList())
            _prevConnBytes.Remove(oldId);

        List<AutoMonitorGroupStatus> statuses;
        lock (GroupStatuses)
            statuses = [.. GroupStatuses];

        foreach (var st in statuses)
        {
            if (!st.Enabled || st.HealthState == "SKIPPED") continue;

            double dl = groupDl.GetValueOrDefault(st.GroupName, 0);
            double ul = groupUl.GetValueOrDefault(st.GroupName, 0);
            int cnt = groupCount.GetValueOrDefault(st.GroupName, 0);

            string speedText = dl >= 1024 ? ConnectionItem.FormatSpeed(dl) : "-";
            _dispatcher.TryEnqueue(() => st.LiveDlSpeedText = speedText);

            if (!_trafficHistory.TryGetValue(st.GroupName, out var list))
            {
                list = [];
                _trafficHistory[st.GroupName] = list;
            }
            list.Add(new TrafficSample(nowUtc, dl, ul, cnt));
            list.RemoveAll(s => (nowUtc - s.Utc).TotalSeconds > 30);

            double movingAvgDl = list.Count > 0 ? list.Average(s => s.DlBps) : 0;
            bool hasRecentHigh = list.Any(s => s.DlBps >= 1048576.0);

            // 1. ストール検知 (UL >= 1KB/s または 接続あり なのに 5秒連続 DL < 2KB/s)
            bool isStalling = (ul >= 1024 || cnt > 0) && dl < 2048 && movingAvgDl < 10240;
            if (isStalling)
            {
                if (!_stallStartUtc.ContainsKey(st.GroupName))
                    _stallStartUtc[st.GroupName] = nowUtc;
                else if ((nowUtc - _stallStartUtc[st.GroupName]).TotalSeconds >= cfg.PassiveStallSeconds)
                {
                    _stallStartUtc.Remove(st.GroupName);
                    TryTriggerPassiveCheck(st.GroupName, LocalizationService.Instance.Get("Log_Mon_StallDetected"), ct);
                }
            }
            else
            {
                _stallStartUtc.Remove(st.GroupName);
            }

            // 2. 転送中急落検知 (直近 >= 1.0 MB/s から移動平均 15% 以下かつ < 0.2 MB/s が 5秒連続)
            bool isDropping = hasRecentHigh && dl <= movingAvgDl * 0.15 && dl < 204800;
            if (isDropping)
            {
                if (!_dropStartUtc.ContainsKey(st.GroupName))
                    _dropStartUtc[st.GroupName] = nowUtc;
                else if ((nowUtc - _dropStartUtc[st.GroupName]).TotalSeconds >= cfg.PassiveStallSeconds)
                {
                    _dropStartUtc.Remove(st.GroupName);
                    TryTriggerPassiveCheck(st.GroupName, LocalizationService.Instance.Get("Log_Mon_DropDetected"), ct);
                }
            }
            else
            {
                _dropStartUtc.Remove(st.GroupName);
            }
        }
    }

    private void TryTriggerPassiveCheck(string groupName, string reason, CancellationToken ct)
    {
        if (IsPausedForSpeedTest) return;
        var now = DateTime.UtcNow;
        if (_passiveTriggerCooldown.TryGetValue(groupName, out var last)
            && (now - last).TotalSeconds < PassiveTriggerCooldownSec)
            return;

        _passiveTriggerCooldown[groupName] = now;
        AppendLog(LocalizationService.Instance.Format("Log_Mon_Layer1TriggerFmt", groupName, reason));
        RecordEvent(groupName, "Alert", "", "", reason, 0);
        _ = Task.Run(() => RunActiveProbeCycleAsync(ct), ct);
    }

    private async Task RunActiveProbeCycleAsync(CancellationToken ct)
    {
        if (!await _activeCheckLock.WaitAsync(0, ct)) return;
        try
        {
            var settings = _getSettings();
            string baseUrl = settings.RouterApiUrl ?? "";
            if (string.IsNullOrWhiteSpace(baseUrl) || !_mihomo.IsRunning) return;

            var cfg = settings.AutoMonitor ?? new AutoMonitorConfig();
            var allGroups = await _routerApi.FetchAllSelectableGroupsAsync(baseUrl, settings.RouterSecret, ct);
            var targetGroups = ResolveMonitoredGroups(allGroups, cfg);

            var probeCache = new Dictionary<string, MonitorProbeOutcome>(StringComparer.Ordinal);
            var client = MihomoHttpHelper.CreateProxyClient(
                AutoMonitorMihomoService.WorkerBasePort,
                TimeSpan.FromMilliseconds(Math.Max(3000, cfg.DeadTimeoutMs + 1000)),
                disableConnectionPooling: true,
                ignoreSslErrors: true,
                host: _mihomo.ProxyHost);

            try
            {
                ResetDailyStatsIfDateChanged();
                _snapshot.TodayCheckCount++;

                foreach (var (group, isDirectNode) in targetGroups)
                {
                    ct.ThrowIfCancellationRequested();
                    var statusRow = GetOrCreateStatusRow(group.GroupName, cfg);
                    if (!statusRow.Enabled) continue;

                    if (!isDirectNode)
                    {
                        _dispatcher.TryEnqueue(() =>
                        {
                            statusRow.CurrentNode = group.CurrentNode;
                            statusRow.HealthState = "SKIPPED";
                            statusRow.LastCheckedAt = DateTime.Now;
                        });
                        continue;
                    }

                    string? localNode = _mihomo.ResolveLocalNodeName(group.CurrentNode);
                    if (string.IsNullOrEmpty(localNode))
                    {
                        _dispatcher.TryEnqueue(() =>
                        {
                            statusRow.CurrentNode = group.CurrentNode;
                            statusRow.HealthState = "UNKNOWN";
                            statusRow.LastCheckedAt = DateTime.Now;
                        });
                        continue;
                    }

                    string cacheKey = $"{group.GroupName}::{localNode}";
                    if (!probeCache.TryGetValue(cacheKey, out var outcome))
                    {
                        outcome = await _probe.ProbeNodeViaWorkerAsync(
                            0, client, group.GroupName, localNode, cfg.DeadTimeoutMs, cfg.MaxLatencyMs, ct);
                        probeCache[cacheKey] = outcome;
                        AddTraffic(outcome.TrafficMb, isPing: true);
                    }

                    _dispatcher.TryEnqueue(() =>
                    {
                        statusRow.CurrentNode = group.CurrentNode;
                        statusRow.HealthState = outcome.HealthState;
                        statusRow.LastPingMs = outcome.LatencyMs;
                        statusRow.LastCheckedAt = DateTime.Now;
                    });

                    // スタンバイプールの鮮度維持
                    if (_standbyPools.TryGetValue(group.GroupName, out var pool) && pool.Count > 0)
                    {
                        var deadInPool = new List<string>();
                        foreach (var sbNode in pool.Take(3).ToList())
                        {
                            string? sbLocal = _mihomo.ResolveLocalNodeName(sbNode);
                            if (string.IsNullOrEmpty(sbLocal)) continue;
                            var sbOut = await _probe.ProbeNodeViaWorkerAsync(
                                0, client, group.GroupName, sbLocal, cfg.DeadTimeoutMs, cfg.MaxLatencyMs, ct);
                            AddTraffic(sbOut.TrafficMb, isPing: true);
                            if (sbOut.HealthState is "DEAD" or "SERVICE_NG")
                                deadInPool.Add(sbNode);
                        }
                        foreach (var d in deadInPool) pool.Remove(d);
                        UpdateStandbySummary(statusRow, pool);
                    }

                    // NG 時は Layer 3 緊急退避（0秒切替）
                    if (outcome.HealthState is "DEAD" or "SERVICE_NG")
                    {
                        await ExecuteFailoverAsync(group, statusRow, outcome.HealthState, cfg, ct);
                    }
                }
            }
            finally
            {
                client.Dispose();
            }

            SaveSnapshotSafe();
            NotifyUiSummary();
        }
        finally
        {
            _activeCheckLock.Release();
        }
    }

    private async Task ExecuteFailoverAsync(
        RouterProxyGroupItem group,
        AutoMonitorGroupStatus statusRow,
        string failState,
        AutoMonitorConfig cfg,
        CancellationToken ct)
    {
        var settings = _getSettings();
        string baseUrl = settings.RouterApiUrl ?? "";
        string oldNode = group.CurrentNode;

        // 10分間ブラックリスト入り
        _snapshot.BlacklistUntilUtc[oldNode] = DateTime.UtcNow.AddMinutes(DeadBlacklistMinutes);

        string? nextRouterNode = null;
        if (_standbyPools.TryGetValue(group.GroupName, out var pool) && pool.Count > 0)
        {
            nextRouterNode = pool[0];
            pool.RemoveAt(0);
            UpdateStandbySummary(statusRow, pool);
        }
        else
        {
            nextRouterNode = await FindEmergencyAliveNodeAsync(group, cfg, ct);
        }

        if (string.IsNullOrEmpty(nextRouterNode))
        {
            AppendLog(LocalizationService.Instance.Format("Log_Mon_NoAliveNodeFmt", group.GroupName));
            return;
        }

        var assignRes = await _routerApi.AssignNodeAsync(baseUrl, settings.RouterSecret, group.GroupName, nextRouterNode, ensureMasterUsesManual: true, ct);
        if (!assignRes.Success)
        {
            AppendLog(LocalizationService.Instance.Format("Log_Mon_FailoverFailedFmt", group.GroupName, nextRouterNode));
            return;
        }

        if (cfg.CloseConnectionsOnSwitch)
            await _routerApi.CloseGroupConnectionsAsync(baseUrl, settings.RouterSecret, group.GroupName, ct);

        _snapshot.TodayFailoverCount++;
        _snapshot.CooldownUntilUtc[group.GroupName] = DateTime.UtcNow.AddMinutes(cfg.CooldownMinutes);

        _dispatcher.TryEnqueue(() =>
        {
            statusRow.CurrentNode = assignRes.ResolvedNode;
            statusRow.HealthState = "OK";
            _onRouterNodeSwitched?.Invoke(group.GroupName, assignRes.ResolvedNode);
        });

        AppendLog(LocalizationService.Instance.Format("Log_Mon_FailoverDoneFmt", group.GroupName, oldNode, assignRes.ResolvedNode, failState));
        RecordEvent(group.GroupName, "Failover", oldNode, assignRes.ResolvedNode, failState, 0);

        // Step 2 & 3: 裏側品質再選定 + 快適ライン判定本切替
        await RefreshStandbyForGroupAsync(group, statusRow, assignRes.ResolvedNode, allowUpgrade: true, cfg, ct);
    }

    private async Task<string?> FindEmergencyAliveNodeAsync(
        RouterProxyGroupItem group,
        AutoMonitorConfig cfg,
        CancellationToken ct)
    {
        var conditions = GetEffectiveConditions(group.GroupName, cfg);
        var nowUtc = DateTime.UtcNow;

        foreach (var cond in conditions)
        {
            var candidates = FilterLocalCandidates(group.AllNodes, cond, nowUtc);
            if (candidates.Count == 0) continue;

            var probeMap = await _probe.BatchProbeNodesAsync(
                group.GroupName, candidates.Take(24).ToList(), cfg.DeadTimeoutMs, cfg.MaxLatencyMs, 12, ct);
            AddTraffic(probeMap.Values.Sum(v => v.TrafficMb), isPing: true);

            var best = probeMap
                .Where(kv => kv.Value.HealthState is "OK" or "HIGH_LATENCY")
                .OrderBy(kv => kv.Value.LatencyMs ?? double.MaxValue)
                .FirstOrDefault();

            if (!string.IsNullOrEmpty(best.Key))
            {
                return AutoMonitorMihomoService.ResolveRouterNodeName(best.Key, group.AllNodes);
            }
        }

        return null;
    }

    private async Task RunStandbyRefreshCycleAsync(CancellationToken ct)
    {
        if (!await _activeCheckLock.WaitAsync(0, ct)) return;
        try
        {
            var settings = _getSettings();
            string baseUrl = settings.RouterApiUrl ?? "";
            if (string.IsNullOrWhiteSpace(baseUrl) || !_mihomo.IsRunning) return;

            var cfg = settings.AutoMonitor ?? new AutoMonitorConfig();
            var allGroups = await _routerApi.FetchAllSelectableGroupsAsync(baseUrl, settings.RouterSecret, ct);
            var targetGroups = ResolveMonitoredGroups(allGroups, cfg);

            foreach (var (group, isDirectNode) in targetGroups)
            {
                ct.ThrowIfCancellationRequested();
                if (!isDirectNode) continue;
                var statusRow = GetOrCreateStatusRow(group.GroupName, cfg);
                if (!statusRow.Enabled) continue;

                await RefreshStandbyForGroupAsync(group, statusRow, group.CurrentNode, allowUpgrade: false, cfg, ct);
            }

            SaveSnapshotSafe();
            NotifyUiSummary();
        }
        finally
        {
            _activeCheckLock.Release();
        }
    }

    private async Task RefreshStandbyForGroupAsync(
        RouterProxyGroupItem group,
        AutoMonitorGroupStatus statusRow,
        string currentRouterNode,
        bool allowUpgrade,
        AutoMonitorConfig cfg,
        CancellationToken ct)
    {
        var conditions = GetEffectiveConditions(group.GroupName, cfg);
        var nowUtc = DateTime.UtcNow;
        var rankedCandidates = new List<(string RouterNode, double LatencyMs, double SpeedMbs, double Score)>();

        foreach (var cond in conditions)
        {
            var localCandidates = FilterLocalCandidates(group.AllNodes, cond, nowUtc);
            if (localCandidates.Count == 0) continue;

            var pingResults = await _probe.BatchProbeNodesAsync(
                group.GroupName, localCandidates, cfg.DeadTimeoutMs, cfg.MaxLatencyMs, 16, ct);
            AddTraffic(pingResults.Values.Sum(v => v.TrafficMb), isPing: true);

            var aliveTop = pingResults
                .Where(kv => kv.Value.HealthState == "OK" || (cfg.FallbackToBestAliveOnAllSlow && kv.Value.HealthState == "HIGH_LATENCY"))
                .OrderBy(kv => kv.Value.LatencyMs ?? double.MaxValue)
                .Take(cfg.MicroSpeedTopN)
                .ToList();

            if (aliveTop.Count == 0) continue;

            foreach (var (localNode, pingOut) in aliveTop)
            {
                ct.ThrowIfCancellationRequested();
                var micro = await _probe.MeasureMicroSpeedAsync(
                    localNode, cfg.MicroSpeedUrl, cfg.MicroSpeedMaxMb, cfg.MicroSpeedTimeoutSec, ct);
                AddTraffic(micro.TrafficMb, isPing: false);

                double lat = micro.LatencyMs ?? pingOut.LatencyMs ?? cfg.MaxLatencyMs;
                double spd = micro.Success ? micro.SpeedMbs : 0;
                double score = (spd * 100.0) - (lat * 0.15);

                string? routerNode = AutoMonitorMihomoService.ResolveRouterNodeName(localNode, group.AllNodes);
                if (!string.IsNullOrEmpty(routerNode))
                {
                    rankedCandidates.Add((routerNode, lat, spd, score));
                    _snapshot.NodeEvaluations[routerNode] = new NodeEvaluationRecord
                    {
                        NodeName = routerNode,
                        LatencyMs = lat,
                        SpeedMbs = spd,
                        Score = score,
                        EvaluatedAtUtc = DateTime.UtcNow
                    };
                }
            }

            if (rankedCandidates.Count > 0) break;
        }

        rankedCandidates.Sort((a, b) => b.Score.CompareTo(a.Score));

        // 次期スタンバイプール格納（現在ノード除く）
        var nextPool = rankedCandidates
            .Where(c => !string.Equals(c.RouterNode, currentRouterNode, StringComparison.OrdinalIgnoreCase))
            .Take(cfg.StandbyPoolSize)
            .Select(c => c.RouterNode)
            .ToList();

        _standbyPools[group.GroupName] = nextPool;
        UpdateStandbySummary(statusRow, nextPool);

        var (RouterNode, LatencyMs, SpeedMbs, Score) = rankedCandidates.FirstOrDefault(c => string.Equals(c.RouterNode, currentRouterNode, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(RouterNode))
        {
            _dispatcher.TryEnqueue(() =>
            {
                statusRow.LastPingMs = LatencyMs;
                statusRow.LastSpeedMbs = SpeedMbs;
            });
        }

        // Step 3: 快適ライン判定 & 本切替 (アップグレード)
        if (allowUpgrade && rankedCandidates.Count > 0)
        {
            var best = rankedCandidates[0];
            if (string.Equals(best.RouterNode, currentRouterNode, StringComparison.OrdinalIgnoreCase)) return;

            bool isComfort = !string.IsNullOrEmpty(RouterNode)
                && LatencyMs <= cfg.ComfortMaxLatencyMs
                && SpeedMbs >= cfg.ComfortMinSpeedMbs;

            if (isComfort) return;

            bool isBetterSpeed = !string.IsNullOrEmpty(RouterNode)
                ? (best.SpeedMbs >= SpeedMbs * 1.3 && best.SpeedMbs >= SpeedMbs + 2.0)
                : best.SpeedMbs >= cfg.ComfortMinSpeedMbs;

            bool isMuchLowerLatency = !string.IsNullOrEmpty(RouterNode)
                && (LatencyMs - best.LatencyMs >= 150)
                && (best.SpeedMbs >= SpeedMbs * 0.8);

            if (isBetterSpeed || isMuchLowerLatency)
            {
                var settings = _getSettings();
                var res = await _routerApi.AssignNodeAsync(settings.RouterApiUrl ?? "", settings.RouterSecret, group.GroupName, best.RouterNode, true, ct);
                if (res.Success)
                {
                    if (cfg.CloseConnectionsOnSwitch)
                        await _routerApi.CloseGroupConnectionsAsync(settings.RouterApiUrl ?? "", settings.RouterSecret, group.GroupName, ct);

                    _snapshot.TodayUpgradeCount++;
                    _dispatcher.TryEnqueue(() =>
                    {
                        statusRow.CurrentNode = res.ResolvedNode;
                        statusRow.LastPingMs = best.LatencyMs;
                        statusRow.LastSpeedMbs = best.SpeedMbs;
                        _onRouterNodeSwitched?.Invoke(group.GroupName, res.ResolvedNode);
                    });

                    var loc = LocalizationService.Instance;
                    AppendLog(loc.Format("Log_Mon_UpgradeDoneFmt", group.GroupName, currentRouterNode, res.ResolvedNode, best.SpeedMbs, best.LatencyMs));
                    RecordEvent(group.GroupName, "Upgrade", currentRouterNode, res.ResolvedNode, loc.Format("Log_Mon_UpgradeReasonFmt", best.SpeedMbs), 0);
                }
            }
        }
    }

    private List<string> FilterLocalCandidates(List<string> routerGroupNodes, FailoverCondition cond, DateTime nowUtc)
    {
        var result = new List<string>();
        foreach (var routerNode in routerGroupNodes)
        {
            if (routerNode is "DIRECT" or "REJECT" or "GLOBAL") continue;
            if (_snapshot.BlacklistUntilUtc.TryGetValue(routerNode, out var until) && until > nowUtc)
                continue;

            bool regionOk = cond.Regions.Count == 0 || cond.Regions.Any(r => RegionMatcher.IsMatch(routerNode, r));
            if (!regionOk) continue;

            bool hasMult = RegionMatcher.HasNonUnitMultiplier(RegionMatcher.GetTrafficMultiplier(routerNode));
            if (cond.MultiplierTag == TagFilterMode.Exclude && hasMult) continue;
            if (cond.MultiplierTag == TagFilterMode.Only && !hasMult) continue;

            bool hasIpv6 = RegionMatcher.IsMatch(routerNode, "IPV6");
            if (cond.Ipv6Tag == TagFilterMode.Exclude && hasIpv6) continue;
            if (cond.Ipv6Tag == TagFilterMode.Only && !hasIpv6) continue;

            if (!string.IsNullOrWhiteSpace(cond.IncludeKeywords))
            {
                var incTokens = cond.IncludeKeywords.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
                if (!incTokens.All(t => routerNode.Contains(t, StringComparison.OrdinalIgnoreCase))) continue;
            }
            if (!string.IsNullOrWhiteSpace(cond.ExcludeKeywords))
            {
                var excTokens = cond.ExcludeKeywords.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
                if (excTokens.Any(t => routerNode.Contains(t, StringComparison.OrdinalIgnoreCase))) continue;
            }

            string? local = _mihomo.ResolveLocalNodeName(routerNode);
            if (!string.IsNullOrEmpty(local) && !result.Contains(local, StringComparer.Ordinal))
                result.Add(local);
        }
        return result;
    }

    private static List<FailoverCondition> GetEffectiveConditions(string groupName, AutoMonitorConfig cfg)
    {
        var rule = cfg.GroupRules.FirstOrDefault(r => string.Equals(r.GroupName, groupName, StringComparison.OrdinalIgnoreCase));
        if (rule is { UseCustomConditions: true, CustomConditions.Count: > 0 })
            return rule.CustomConditions;
        return cfg.DefaultConditions;
    }

    private static List<(RouterProxyGroupItem Group, bool IsDirectNode)> ResolveMonitoredGroups(
        List<RouterProxyGroupItem> allGroups,
        AutoMonitorConfig cfg)
    {
        var groupNameSet = allGroups.Select(g => g.GroupName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetNames = RouterApiService.DefaultDisplayGroupTargets;
        var list = new List<(RouterProxyGroupItem, bool)>();

        foreach (var g in allGroups)
        {
            if (!targetNames.Any(t => RouterApiService.IsGroupMatch(g.GroupName, t))
                && !cfg.GroupRules.Any(r => string.Equals(r.GroupName, g.GroupName, StringComparison.OrdinalIgnoreCase)))
                continue;

            bool isDirect = !string.IsNullOrEmpty(g.CurrentNode)
                && g.CurrentNode is not ("DIRECT" or "REJECT" or "GLOBAL")
                && !groupNameSet.Contains(g.CurrentNode);
            list.Add((g, isDirect));
        }
        return list;
    }

    private AutoMonitorGroupStatus GetOrCreateStatusRow(string groupName, AutoMonitorConfig cfg)
    {
        lock (GroupStatuses)
        {
            var existing = GroupStatuses.FirstOrDefault(g => string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing;

            var rule = cfg.GroupRules.FirstOrDefault(r => string.Equals(r.GroupName, groupName, StringComparison.OrdinalIgnoreCase));
            var created = new AutoMonitorGroupStatus
            {
                GroupName = groupName,
                Enabled = rule?.Enabled ?? true
            };
            _dispatcher.TryEnqueue(() =>
            {
                lock (GroupStatuses)
                {
                    if (!GroupStatuses.Any(g => string.Equals(g.GroupName, groupName, StringComparison.OrdinalIgnoreCase)))
                        GroupStatuses.Add(created);
                }
            });
            return created;
        }
    }

    private void UpdateStandbySummary(AutoMonitorGroupStatus row, List<string> pool)
    {
        string summary = pool.Count > 0 ? string.Join(" / ", pool.Take(2)) : "-";
        _dispatcher.TryEnqueue(() => row.StandbyNodesSummary = summary);
    }

    private void AddTraffic(double mb, bool isPing)
    {
        if (mb <= 0) return;
        ResetDailyStatsIfDateChanged();
        _snapshot.TodayTrafficMb += mb;
        if (isPing) _snapshot.TodayPingTrafficMb += mb;
        else _snapshot.TodaySpeedTestTrafficMb += mb;
    }

    private void ResetDailyStatsIfDateChanged()
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (!string.Equals(_snapshot.StatsDate, today, StringComparison.Ordinal))
        {
            _snapshot.StatsDate = today;
            _snapshot.TodayTrafficMb = 0;
            _snapshot.TodayPingTrafficMb = 0;
            _snapshot.TodaySpeedTestTrafficMb = 0;
            _snapshot.TodayGroupTrafficMb = 0;
            _snapshot.TodayCheckCount = 0;
            _snapshot.TodayFailoverCount = 0;
            _snapshot.TodayUpgradeCount = 0;
        }
    }

    private void RecordEvent(string group, string type, string from, string to, string reason, double trafficMb)
    {
        var entry = new AutoMonitorEventEntry
        {
            Timestamp = DateTime.Now,
            GroupName = group,
            EventType = type,
            FromNode = from,
            ToNode = to,
            Reason = reason,
            TrafficMb = trafficMb
        };
        _dispatcher.TryEnqueue(() =>
        {
            Events.Insert(0, entry);
            while (Events.Count > MaxEvents)
                Events.RemoveAt(Events.Count - 1);
        });
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _dispatcher.TryEnqueue(() =>
        {
            Logs.Add(line);
            while (Logs.Count > MaxLogs)
                Logs.RemoveAt(0);
        });
    }

    private void NotifyUiSummary()
    {
        _dispatcher.TryEnqueue(() => SummaryChanged?.Invoke(this, EventArgs.Empty));
    }

    private void LoadSnapshot()
    {
        try
        {
            if (!File.Exists(AppPaths.AutoMonitorStateFile)) return;
            string json = File.ReadAllText(AppPaths.AutoMonitorStateFile, Encoding.UTF8);
            var snap = JsonSerializer.Deserialize(json, AppJsonContext.Default.AutoMonitorSnapshot);
            if (snap is null) return;

            _snapshot = snap;
            ResetDailyStatsIfDateChanged();

            if ((DateTime.UtcNow - snap.SavedAtUtc).TotalHours <= AutoMonitorSnapshot.RetentionHours)
            {
                foreach (var g in snap.Groups)
                {
                    GroupStatuses.Add(new AutoMonitorGroupStatus
                    {
                        GroupName = g.GroupName,
                        CurrentNode = g.CurrentNode,
                        HealthState = g.HealthState,
                        LastPingMs = g.LastPingMs,
                        LastSpeedMbs = g.LastSpeedMbs,
                        StandbyNodesSummary = g.StandbyNodes.Count > 0 ? string.Join(" / ", g.StandbyNodes.Take(2)) : "-",
                        LastCheckedAt = g.LastCheckedAt
                    });
                    _standbyPools[g.GroupName] = [.. g.StandbyNodes];
                }
                foreach (var ev in snap.Events.Take(MaxEvents)) Events.Add(ev);
                // 起動時に全ログへ Regex 逆引き翻訳を走らせると起動遅延の原因になるため、そのまま復元し言語切替時のみ翻訳する
                foreach (var lg in snap.Logs.Take(MaxLogs)) Logs.Add(lg);
            }
        }
        catch { }
    }

    private void SaveSnapshotSafe()
    {
        try
        {
            _snapshot.SavedAtUtc = DateTime.UtcNow;
            lock (GroupStatuses)
            {
                _snapshot.Groups = [.. GroupStatuses.Select(g => new CachedGroupSnapshot
                {
                    GroupName = g.GroupName,
                    CurrentNode = g.CurrentNode,
                    HealthState = g.HealthState,
                    LastPingMs = g.LastPingMs,
                    LastSpeedMbs = g.LastSpeedMbs,
                    StandbyNodes = _standbyPools.GetValueOrDefault(g.GroupName, []),
                    LastCheckedAt = g.LastCheckedAt
                })];
            }
            _snapshot.Events = [.. Events.Take(MaxEvents)];
            _snapshot.Logs = [.. Logs.Take(MaxLogs)];

            string json = JsonSerializer.Serialize(_snapshot, AppJsonContext.Default.AutoMonitorSnapshot);
            File.WriteAllText(AppPaths.AutoMonitorStateFile, json, Utf8NoBom);
        }
        catch { }
    }

    public void FlushStateSave() => SaveSnapshotSafe();

    public (string RouterApiUrl, string WorkDir)? DetachRemoteStopTarget()
        => _mihomo.DetachRemoteStopTarget();

    public void Dispose()
    {
        Stop();
        _probe.Dispose();
        _mihomo.Dispose();
        _routerApi.Dispose();
        _activeCheckLock.Dispose();
    }
}

