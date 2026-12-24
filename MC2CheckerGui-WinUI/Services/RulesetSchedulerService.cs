using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Services;

/// <summary>
/// ルールセットの定期更新（毎日/毎週/毎月/間隔）および更新後の自動 .mrs 変換をバックグラウンドで管理するサービス。
/// </summary>
public sealed class RulesetSchedulerService : IDisposable
{
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(25) };

    private readonly RouterApiService _routerApi;
    private readonly RouterSshService _sshService;
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<string> _getRouterUrl;
    private readonly Func<string?> _getRouterSecret;
    private readonly Action _saveSettings;
    private readonly Action<string> _appendLog;

    private readonly SemaphoreSlim _runLock = new(1, 1);
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private DateTimeOffset? _nextRunAt;
    private bool _disposed;

    public bool IsRunningNow => _runLock.CurrentCount == 0;
    public DateTimeOffset? NextRunAt => _nextRunAt;

    /// <summary>定期更新または即時実行が完了した際に発火する（サマリー文字列付き）</summary>
    public event EventHandler<string>? ScheduleRunCompleted;

    public RulesetSchedulerService(
        RouterApiService routerApi,
        RouterSshService sshService,
        Func<AppSettings> getSettings,
        Func<string> getRouterUrl,
        Func<string?> getRouterSecret,
        Action saveSettings,
        Action<string> appendLog)
    {
        _routerApi = routerApi;
        _sshService = sshService;
        _getSettings = getSettings;
        _getRouterUrl = getRouterUrl;
        _getRouterSecret = getRouterSecret;
        _saveSettings = saveSettings;
        _appendLog = appendLog;
    }

    public void Start()
    {
        if (_disposed || _loopCts is not null) return;
        RecalculateNextRun();
        _loopCts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token));
    }

    public void ApplyConfigUpdated()
    {
        RecalculateNextRun();
    }

    private void RecalculateNextRun()
    {
        var cfg = _getSettings().RulesetSchedule;
        if (cfg is null || !cfg.Enabled)
        {
            _nextRunAt = null;
            return;
        }
        cfg.Normalize();
        _nextRunAt = cfg.ComputeNextRun(DateTimeOffset.Now);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var cfg = _getSettings().RulesetSchedule;
                if (cfg is null || !cfg.Enabled)
                {
                    _nextRunAt = null;
                    continue;
                }

                if (_nextRunAt is null)
                {
                    _nextRunAt = cfg.ComputeNextRun(DateTimeOffset.Now);
                    continue;
                }

                if (DateTimeOffset.Now >= _nextRunAt.Value)
                {
                    await ExecuteAsync(isManual: false, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public Task<(bool Success, string Summary)> RunNowAsync(CancellationToken ct = default)
        => ExecuteAsync(isManual: true, ct);

    private async Task<(bool Success, string Summary)> ExecuteAsync(bool isManual, CancellationToken ct)
    {
        if (!await _runLock.WaitAsync(0, ct).ConfigureAwait(false))
            return (false, LocalizationService.Instance.Get("Rs_SchedStatusAlreadyRunning"));

        var loc = LocalizationService.Instance;
        var settings = _getSettings();
        settings.RulesetSchedule ??= new RulesetScheduleConfig();
        var cfg = settings.RulesetSchedule;
        cfg.Normalize();

        try
        {
            string routerUrl = _getRouterUrl();
            string? secret = _getRouterSecret();
            if (string.IsNullOrWhiteSpace(routerUrl))
            {
                string msg = loc.Get("Dlg_MissingRouterUrl");
                RecordResult(cfg, msg);
                return (false, msg);
            }

            _appendLog(loc.Get(isManual ? "Rs_SchedLogManualStart" : "Rs_SchedLogAutoStart"));

            var rules = await _routerApi.FetchRulesWithProvidersAsync(routerUrl, secret, ct).ConfigureAwait(false);
            var providers = rules
                .Where(r => r.IsRuleSet && r.Provider is not null)
                .GroupBy(r => r.Provider!.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First().Provider!)
                .ToList();

            if (providers.Count == 0)
            {
                string msg = loc.Get("Rs_SchedLogNoProviders");
                RecordResult(cfg, msg);
                return (true, msg);
            }

            bool hasSsh = RouterSshService.HasSavedConfig();
            string host = hasSsh ? RouterSshService.ExtractHostFromRouterUrl(routerUrl) : "";
            string? mihomoPath = ToolDownloadService.ResolveMihomoPath(settings);
            bool hasMihomo = !string.IsNullOrWhiteSpace(mihomoPath) && File.Exists(mihomoPath);

            Dictionary<string, string> yamlUrls = hasSsh
                ? await _sshService.ReadAllRuleProviderUrlsFromBakYamlAsync(routerUrl, ct).ConfigureAwait(false)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int updatedOk = 0;
            int updatedFail = 0;
            int convertedMrs = 0;
            int convertFail = 0;
            bool needHotReload = false;

            // 1. HTTP プロバイダを 4 並列で更新
            var httpProviders = providers
                .Where(p => string.Equals(p.VehicleType, "HTTP", StringComparison.OrdinalIgnoreCase))
                .ToList();

            using (var sem = new SemaphoreSlim(4))
            {
                var reloadTasks = httpProviders.Select(async p =>
                {
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        bool ok = await _routerApi.ReloadRuleProviderAsync(routerUrl, secret, p.Name, ct).ConfigureAwait(false);
                        if (ok) Interlocked.Increment(ref updatedOk);
                        else Interlocked.Increment(ref updatedFail);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        Interlocked.Increment(ref updatedFail);
                    }
                    finally
                    {
                        sem.Release();
                    }
                });
                await Task.WhenAll(reloadTasks).ConfigureAwait(false);
            }

            // 2. 既に .mrs 化済み（type: file）だが YAML に元の .list / .yaml URL が残っているプロバイダを最新化・再コンパイル
            if (hasSsh && hasMihomo)
            {
                var managedMrsProviders = providers
                    .Where(p => !string.Equals(p.VehicleType, "HTTP", StringComparison.OrdinalIgnoreCase)
                                && IsMrsProvider(p)
                                && MrsConverterService.IsMrsConvertibleBehavior(p.Behavior)
                                && yamlUrls.TryGetValue(p.Name, out string? u)
                                && !string.IsNullOrWhiteSpace(u)
                                && !u.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var p in managedMrsProviders)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        string srcUrl = yamlUrls[p.Name];
                        string? remotePath = await _sshService.ResolveRuleProviderRemotePathAsync(host, p.Path, p.Name, ct).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(remotePath)) continue;

                        string text = await SharedHttpClient.GetStringAsync(srcUrl, ct).ConfigureAwait(false);
                        var (mrsBytes, _, _, _) = await MrsConverterService.ConvertRuleSetToMrsAsync(
                            mihomoPath!, text, p.Behavior, ct, inputFormatHint: srcUrl).ConfigureAwait(false);
                        await _sshService.WriteRemoteBinaryFileAsync(host, remotePath, mrsBytes, ct).ConfigureAwait(false);
                        updatedOk++;
                        needHotReload = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        updatedFail++;
                    }
                }
            }

            // 3. 自動 .mrs 変換が ON の場合、変換可能な非 .mrs プロバイダを一括変換＋YAML 書き換え
            if (cfg.AutoConvertMrs && hasSsh && hasMihomo)
            {
                var convertible = providers
                    .Where(p => !IsMrsProvider(p) && MrsConverterService.IsMrsConvertibleBehavior(p.Behavior))
                    .ToList();

                var yamlTargets = new List<(string ProviderName, string Behavior, string? FallbackRelativePath)>();
                foreach (var p in convertible)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        string? remotePath = await _sshService.ResolveRuleProviderRemotePathAsync(host, p.Path, p.Name, ct).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(remotePath))
                        {
                            convertFail++;
                            continue;
                        }

                        string content = await _sshService.ReadRemoteTextFileAsync(host, remotePath, ct).ConfigureAwait(false);
                        string fmtHint = !string.IsNullOrWhiteSpace(p.Format) ? p.Format : remotePath;
                        var (mrsBytes, resolvedBehavior, _, _) = await MrsConverterService.ConvertRuleSetToMrsAsync(
                            mihomoPath!, content, p.Behavior, ct, inputFormatHint: fmtHint, requireLosslessForClassical: true).ConfigureAwait(false);

                        string mrsRemotePath = MrsConverterService.ChangePathToMrs(remotePath);
                        await _sshService.WriteRemoteBinaryFileAsync(host, mrsRemotePath, mrsBytes, ct).ConfigureAwait(false);

                        string relPath = string.IsNullOrWhiteSpace(p.Path)
                            ? $"./Ruleset/{p.Name}.mrs"
                            : MrsConverterService.ChangePathToMrs(p.Path);
                        yamlTargets.Add((p.Name, resolvedBehavior, relPath));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        convertFail++;
                    }
                }

                if (yamlTargets.Count > 0)
                {
                    var (yamlOk, count, _) = await _sshService.ConvertRuleProvidersToMrsInBakYamlAsync(
                        routerUrl, yamlTargets, triggerHotReload: false, ct).ConfigureAwait(false);
                    if (yamlOk && count > 0)
                    {
                        convertedMrs = count;
                        needHotReload = true;
                    }
                    else
                    {
                        convertFail += yamlTargets.Count;
                    }
                }
            }

            // 4. ファイル上書き・YAML 変更があった場合のみ最後に Hot Reload を 1 回だけ実行
            if (needHotReload && hasSsh)
            {
                string? bakPath = await _sshService.ResolveActiveBakYamlPathAsync(routerUrl, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(bakPath))
                    await _sshService.HotReloadMc3ConfigAsync(host, bakPath, ct).ConfigureAwait(false);
            }

            string summary = cfg.AutoConvertMrs
                ? loc.Format("Rs_SchedLogDoneWithMrsFmt", updatedOk, updatedFail, convertedMrs, convertFail)
                : loc.Format("Rs_SchedLogDoneFmt", updatedOk, updatedFail);

            RecordResult(cfg, summary);
            _appendLog(summary);
            ScheduleRunCompleted?.Invoke(this, summary);
            return (true, summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string summary = loc.Format("Rs_SchedLogErrFmt", ex.Message);
            RecordResult(cfg, summary);
            _appendLog(summary);
            ScheduleRunCompleted?.Invoke(this, summary);
            return (false, summary);
        }
        finally
        {
            RecalculateNextRun();
            _runLock.Release();
        }
    }

    private void RecordResult(RulesetScheduleConfig cfg, string summary)
    {
        cfg.LastRunAt = DateTimeOffset.Now;
        cfg.LastRunSummary = summary;
        try { _saveSettings(); } catch { }
    }

    private static bool IsMrsProvider(RouterRuleProviderInfo p)
        => (p.Format?.Contains("mrs", StringComparison.OrdinalIgnoreCase) ?? false)
           || (p.Path?.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase) ?? false);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _loopCts?.Cancel(); } catch { }
        _loopCts?.Dispose();
        _runLock.Dispose();
    }
}

