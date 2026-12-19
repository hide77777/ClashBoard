using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Helpers;
using MC2CheckerGui.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.Storage.Streams;

namespace MC2CheckerGui_WinUI.Views;

/// <summary>
/// 1 回の YouTube スピードテスト測定セッション中に不可視 WebView2 ウィンドウを再利用し、
/// 通常 GET / SABR POST リクエストの捕捉およびページ内 fetch 計測フォールバックを提供する。
/// </summary>
public sealed class YouTubeWebViewSession(Window ownerWindow) : IYouTubeWebViewSession
{
    private sealed record CapturedPostMeta(byte[] Body, string? ContentType, string? UserAgent, DateTime CapturedAtUtc);

    private const string FetchHookScript = """
        (() => {
          if (window.__mc2YtHooked) return;
          window.__mc2YtHooked = true;

          function toBase64(bytes) {
            let binary = '';
            const chunk = 8192;
            for (let i = 0; i < bytes.length; i += chunk) {
              const slice = bytes.subarray(i, Math.min(i + chunk, bytes.length));
              binary += String.fromCharCode.apply(null, slice);
            }
            return btoa(binary);
          }

          function postBodyCapture(url, body, contentType) {
            try {
              if (!url || !url.includes('googlevideo.com/videoplayback') || !body) return;
              const emit = (u8) => {
                if (!u8 || u8.byteLength === 0 || u8.byteLength > 1048576) return;
                window.chrome?.webview?.postMessage(JSON.stringify({
                  type: 'mc2_vp_post',
                  url: url,
                  contentType: contentType || '',
                  bodyB64: toBase64(u8)
                }));
              };
              if (body instanceof ArrayBuffer) {
                emit(new Uint8Array(body.slice(0)));
              } else if (ArrayBuffer.isView(body)) {
                emit(new Uint8Array(body.buffer.slice(body.byteOffset, body.byteOffset + body.byteLength)));
              } else if (typeof Blob !== 'undefined' && body instanceof Blob) {
                body.arrayBuffer().then(ab => emit(new Uint8Array(ab))).catch(() => {});
              }
            } catch {}
          }

          const origFetch = window.fetch;
          if (typeof origFetch === 'function') {
            window.fetch = function(input, init) {
              try {
                const url = typeof input === 'string' ? input : (input && input.url ? input.url : '');
                const method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
                if (method === 'POST' && url.includes('googlevideo.com/videoplayback') && init && init.body) {
                  let ct = '';
                  if (init.headers) {
                    if (typeof init.headers.get === 'function') ct = init.headers.get('content-type') || '';
                    else ct = init.headers['Content-Type'] || init.headers['content-type'] || '';
                  }
                  postBodyCapture(url, init.body, ct);
                }
              } catch {}
              return origFetch.apply(this, arguments);
            };
          }

          const origOpen = XMLHttpRequest.prototype.open;
          const origSend = XMLHttpRequest.prototype.send;
          const origSetHeader = XMLHttpRequest.prototype.setRequestHeader;
          XMLHttpRequest.prototype.open = function(method, url) {
            try {
              this.__mc2Method = (method || 'GET').toUpperCase();
              this.__mc2Url = typeof url === 'string' ? url : String(url || '');
              this.__mc2Ct = '';
            } catch {}
            return origOpen.apply(this, arguments);
          };
          XMLHttpRequest.prototype.setRequestHeader = function(name, value) {
            try {
              if (name && name.toLowerCase() === 'content-type') this.__mc2Ct = String(value || '');
            } catch {}
            return origSetHeader.apply(this, arguments);
          };
          XMLHttpRequest.prototype.send = function(body) {
            try {
              if (this.__mc2Method === 'POST' && this.__mc2Url && this.__mc2Url.includes('googlevideo.com/videoplayback') && body) {
                postBodyCapture(this.__mc2Url, body, this.__mc2Ct);
              }
            } catch {}
            return origSend.apply(this, arguments);
          };
        })();
        """;

    private const string BoostQualityAndPlayScript = """
        (() => {
          try {
            const p = document.getElementById('movie_player');
            if (p && typeof p.getAvailableQualityLevels === 'function' && typeof p.setPlaybackQualityRange === 'function') {
              const lv = p.getAvailableQualityLevels() || [];
              const target = lv.find(q => q === 'hd1080') || lv.find(q => q === 'hd720') || lv[0];
              if (target) p.setPlaybackQualityRange(target, target);
            }
          } catch {}
          try {
            const v = document.querySelector('video');
            if (v) {
              v.muted = true;
              v.play().catch(() => {});
            }
          } catch {}
        })();
        """;

    private const string PauseVideoScript = """
        (() => {
          try {
            document.querySelectorAll('video').forEach(v => {
              try { v.pause(); v.muted = true; } catch {}
            });
          } catch {}
        })();
        """;

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CapturedPostMeta> _postBodiesByUrl = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CapturedPostMeta> _postBodiesByRn = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<YouTubeWebViewFetchResult>> _pendingFetchRuns = new(StringComparer.Ordinal);

    private Window? _hiddenWin;
    private WebView2? _webView;
    private string _cachedUserAgent = "";
    private bool _disposed;

    // キャプチャ実行中のみ有効な状態
    private volatile bool _isCapturing;
    private TaskCompletionSource<YouTubeCapturedRequest?>? _captureTcs;
    private YouTubeCapturedRequest? _bestFallbackGet;
    private YouTubeCapturedRequest? _bestSabrPost;
    private CapturedPostMeta? _latestPostMeta;
    private readonly object _captureLock = new();

    private Task<T> RunOnUiAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration reg = ct.CanBeCanceled
            ? ct.Register(() => tcs.TrySetCanceled(ct))
            : default;

        bool queued = ownerWindow.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                T result = await action();
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                reg.Dispose();
            }
        });

        if (!queued)
        {
            reg.Dispose();
            tcs.TrySetException(new InvalidOperationException("DispatcherQueue is unavailable."));
        }

        return tcs.Task;
    }

    private async Task EnsureInitializedOnUiAsync(CancellationToken ct)
    {
        if (_webView?.CoreWebView2 is not null)
            return;

        CloseWindowOnUi();

        var webView = new WebView2();
        var hiddenWin = new Window { Title = "YouTube Stream Resolver", Content = webView };

        var appWin = DarkWindowHelper.GetAppWindow(hiddenWin);
        if (appWin is not null)
        {
            appWin.IsShownInSwitchers = false;
            appWin.MoveAndResize(new RectInt32(-32000, -32000, 640, 360));
            if (appWin.Presenter is OverlappedPresenter p)
                p.IsResizable = false;
        }

        var loadedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        webView.Loaded += (_, _) => loadedTcs.TrySetResult(true);
        hiddenWin.Activate();
        await Task.WhenAny(loadedTcs.Task, Task.Delay(3000, ct));
        ct.ThrowIfCancellationRequested();

        var env = await AppDialogs.CreateYouTubeWebViewEnvironmentAsync();
        await webView.EnsureCoreWebView2Async(env);

        var core = webView.CoreWebView2;
        core.IsMuted = true;
        core.Settings.AreDevToolsEnabled = false;
        core.AddWebResourceRequestedFilter("*googlevideo.com/videoplayback*", CoreWebView2WebResourceContext.All);

        core.WebResourceRequested += OnWebResourceRequested;
        core.WebResourceResponseReceived += OnResponseReceived;
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationCompleted += OnNavigationCompleted;

        await core.AddScriptToExecuteOnDocumentCreatedAsync(FetchHookScript);

        try
        {
            string uaJson = await core.ExecuteScriptAsync("navigator.userAgent");
            _cachedUserAgent = JsonSerializer.Deserialize<string>(uaJson) ?? "";
        }
        catch { }

        _hiddenWin = hiddenWin;
        _webView = webView;
    }

    public async Task<YouTubeCapturedRequest?> CaptureStreamRequestAsync(string videoUrl, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(videoUrl)) return null;

        await _opLock.WaitAsync(ct);
        await AppDialogs.YouTubeWebViewLock.WaitAsync(ct);
        try
        {
            return await RunOnUiAsync(async () =>
            {
                try
                {
                    await EnsureInitializedOnUiAsync(ct);
                    var core = _webView?.CoreWebView2;
                    if (core is null) return null;

                    // 前ページの動画再生やキャッシュ状態を軽くリセット
                    _isCapturing = false;
                    _postBodiesByUrl.Clear();
                    _postBodiesByRn.Clear();
                    lock (_captureLock)
                    {
                        _bestFallbackGet = null;
                        _bestSabrPost = null;
                        _latestPostMeta = null;
                        _captureTcs = new TaskCompletionSource<YouTubeCapturedRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    try
                    {
                        var blankTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        void OnBlankNav(CoreWebView2 s, CoreWebView2NavigationCompletedEventArgs e) => blankTcs.TrySetResult(true);
                        core.NavigationCompleted += OnBlankNav;
                        try
                        {
                            core.Navigate("about:blank");
                            await Task.WhenAny(blankTcs.Task, Task.Delay(1200, ct));
                        }
                        finally
                        {
                            core.NavigationCompleted -= OnBlankNav;
                        }
                    }
                    catch { }

                    _isCapturing = true;
                    try
                    {
                        core.Navigate(videoUrl);

                        // 最大 14 秒待機：
                        // - 非 SABR 動画 GET または 400KB+ の SABR POST が取れたら即完了
                        // - 候補 (50KB+ SABR POST や音声 GET) が取れたら、より大きい動画チャンクを最大 2.5 秒だけ待って採用
                        var deadline = DateTime.UtcNow.AddSeconds(14);
                        DateTime? candidateSeenAt = null;
                        var captureTask = _captureTcs!.Task;

                        while (!captureTask.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                        {
                            bool hasCandidate;
                            lock (_captureLock)
                            {
                                hasCandidate = _bestSabrPost is not null || _bestFallbackGet is not null;
                            }

                            if (hasCandidate)
                            {
                                candidateSeenAt ??= DateTime.UtcNow;
                                if ((DateTime.UtcNow - candidateSeenAt.Value).TotalSeconds >= 2.5)
                                    break;
                            }

                            await Task.WhenAny(captureTask, Task.Delay(200, ct));
                        }

                        YouTubeCapturedRequest? finalReq = null;
                        if (captureTask.IsCompletedSuccessfully)
                        {
                            finalReq = captureTask.Result;
                        }
                        else
                        {
                            lock (_captureLock)
                            {
                                // 大容量の SABR POST を優先し、無ければ非 SABR フォールバック GET を使う
                                finalReq = _bestSabrPost ?? _bestFallbackGet;
                            }
                        }

                        // 後続の HttpClient 計測と帯域が競合しないよう、ブラウザ側の動画再生を一時停止
                        try { await core.ExecuteScriptAsync(PauseVideoScript); } catch { }

                        // 併せてログイン済み Cookie を自動更新保存
                        try
                        {
                            var list = await core.CookieManager.GetCookiesAsync("https://www.youtube.com");
                            var raw = list.Select(c => (c.Domain, c.Path, c.IsSecure, c.Expires > 0 ? (long)c.Expires : 0L, c.Name, c.Value)).ToList();
                            if (raw.Any(c => !string.IsNullOrEmpty(c.Value) && c.Name is "LOGIN_INFO" or "SID" or "__Secure-1PSID" or "__Secure-3PSID"))
                                YouTubeSpeedService.SaveNetscapeCookies(raw);
                        }
                        catch { }

                        return finalReq;
                    }
                    finally
                    {
                        _isCapturing = false;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // CoreWebView2 が異常終了していた場合は次回再構築できるよう破棄
                    CloseWindowOnUi();
                    return null;
                }
            }, ct);
        }
        finally
        {
            AppDialogs.YouTubeWebViewLock.Release();
            _opLock.Release();
        }
    }

    public async Task<YouTubeWebViewFetchResult> MeasureViaPageFetchAsync(
        YouTubeCapturedRequest captured,
        long maxBytes,
        double maxDurationSec,
        int timeoutMs,
        CancellationToken ct)
    {
        if (_disposed)
            return new YouTubeWebViewFetchResult(false, 0, 0, 0, 0, 0, "-", "WebView2 disposed");

        await _opLock.WaitAsync(ct);
        await AppDialogs.YouTubeWebViewLock.WaitAsync(ct);
        try
        {
            string runId = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<YouTubeWebViewFetchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingFetchRuns[runId] = tcs;

            using var reg = ct.Register(() =>
            {
                tcs.TrySetCanceled(ct);
                ownerWindow.DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        if (_webView?.CoreWebView2 is not null)
                            await _webView.CoreWebView2.ExecuteScriptAsync($"window.__mc2AbortFetch && window.__mc2AbortFetch('{runId}');");
                    }
                    catch { }
                });
            });

            try
            {
                bool started = await RunOnUiAsync(async () =>
                {
                    var core = _webView?.CoreWebView2;
                    if (core is null) return false;

                    string urlJson = JsonSerializer.Serialize(captured.Url);
                    string methodJson = JsonSerializer.Serialize(captured.Method);
                    string bodyB64Json = JsonSerializer.Serialize(
                        captured.PostBody is { Length: > 0 } ? Convert.ToBase64String(captured.PostBody) : "");
                    string ctJson = JsonSerializer.Serialize(captured.ContentType ?? "application/x-protobuf");
                    int durMs = Math.Max(2000, (int)(maxDurationSec * 1000.0));
                    int tMs = Math.Max(2000, timeoutMs);

                    string script = $$"""
                        (() => {
                          const runId = '{{runId}}';
                          const baseUrl = {{urlJson}};
                          const method = {{methodJson}};
                          const bodyB64 = {{bodyB64Json}};
                          const contentType = {{ctJson}};
                          const maxBytes = {{maxBytes}};
                          const maxDurationMs = {{durMs}};
                          const timeoutMs = {{tMs}};

                          window.__mc2FetchControllers = window.__mc2FetchControllers || {};
                          window.__mc2AbortFetch = (id) => {
                            try { window.__mc2FetchControllers[id]?.abort(); } catch {}
                          };

                          const ctrl = new AbortController();
                          window.__mc2FetchControllers[runId] = ctrl;

                          function emit(payload) {
                            delete window.__mc2FetchControllers[runId];
                            try {
                              window.chrome.webview.postMessage(JSON.stringify(Object.assign({ type: 'mc2_fetch_result', runId }, payload)));
                            } catch {}
                          }

                          function decodeB64(b64) {
                            if (!b64) return null;
                            const bin = atob(b64);
                            const arr = new Uint8Array(bin.length);
                            for (let i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
                            return arr;
                          }

                          function withParam(u, k, v) {
                            const re = new RegExp('([?&])' + k + '=[^&]*', 'i');
                            if (re.test(u)) return u.replace(re, '$1' + k + '=' + v);
                            return u + (u.includes('?') ? '&' : '?') + k + '=' + v;
                          }

                          (async () => {
                            const t0 = performance.now();
                            const bodyBytes = method === 'POST' ? decodeB64(bodyB64) : null;
                            let effectiveUrl = baseUrl;
                            if (method === 'GET' && maxBytes > 0 && !/[?&]range=/i.test(effectiveUrl)) {
                              effectiveUrl = withParam(effectiveUrl, 'range', '0-' + (maxBytes - 1));
                            }

                            let seq = 200;
                            let totalBytes = 0;
                            let lastSampleBytes = 0;
                            let peakMbs = 0;
                            let dlStart = 0;
                            let lastSampleTime = 0;
                            let finalHost = '';
                            try { finalHost = new URL(effectiveUrl).hostname; } catch {}

                            const ttfbTimer = setTimeout(() => ctrl.abort(), timeoutMs);
                            let dlTimer = null;

                            async function sendOne(u) {
                              const target = method === 'POST' ? withParam(u, 'rn', String(++seq)) : u;
                              const init = {
                                method,
                                signal: ctrl.signal,
                                credentials: 'omit'
                              };
                              if (method === 'POST' && bodyBytes) {
                                init.body = bodyBytes;
                                init.headers = { 'Content-Type': contentType };
                              }
                              let resp = await fetch(target, init);
                              const ctype = (resp.headers.get('content-type') || '').toLowerCase();
                              if (resp.ok && ctype.includes('text/plain')) {
                                const redir = (await resp.text()).trim();
                                if (redir.startsWith('http://') || redir.startsWith('https://')) {
                                  effectiveUrl = redir;
                                  try { finalHost = new URL(redir).hostname; } catch {}
                                  resp = await fetch(redir, init);
                                }
                              }
                              return resp;
                            }

                            async function drain(resp) {
                              if (!resp.body) return;
                              const reader = resp.body.getReader();
                              try {
                                while (true) {
                                  const { done, value } = await reader.read();
                                  if (done) break;
                                  if (value && value.byteLength > 0) {
                                    totalBytes += value.byteLength;
                                    const now = performance.now();
                                    const dt = (now - lastSampleTime) / 1000;
                                    if (dt >= 0.2) {
                                      const sample = ((totalBytes - lastSampleBytes) / 1048576) / dt;
                                      if (sample > peakMbs) peakMbs = sample;
                                      lastSampleBytes = totalBytes;
                                      lastSampleTime = now;
                                    }
                                    if (totalBytes >= maxBytes || (now - dlStart) >= maxDurationMs) {
                                      ctrl.abort();
                                      break;
                                    }
                                  }
                                }
                              } finally {
                                try { reader.releaseLock(); } catch {}
                              }
                            }

                            try {
                              const firstResp = await sendOne(effectiveUrl);
                              clearTimeout(ttfbTimer);
                              if (!firstResp.ok) {
                                emit({ ok: false, error: 'WebView Fetch HTTP ' + firstResp.status, finalHost });
                                return;
                              }

                              const latencySec = (performance.now() - t0) / 1000;
                              dlStart = performance.now();
                              lastSampleTime = dlStart;
                              dlTimer = setTimeout(() => ctrl.abort(), maxDurationMs + 1000);

                              const runWorker = async (initial) => {
                                try {
                                  if (initial) await drain(initial);
                                  if (method !== 'POST') return;
                                  let emptyStreak = 0;
                                  for (let i = 0; i < 10 && !ctrl.signal.aborted; i++) {
                                    if (totalBytes >= maxBytes || (performance.now() - dlStart) >= maxDurationMs) break;
                                    const before = totalBytes;
                                    const r = await sendOne(effectiveUrl);
                                    if (!r.ok) break;
                                    await drain(r);
                                    if (totalBytes - before < 4096) {
                                      if (++emptyStreak >= 2) break;
                                    } else {
                                      emptyStreak = 0;
                                    }
                                  }
                                } catch {}
                              };

                              if (method === 'POST') {
                                await Promise.all([runWorker(firstResp), runWorker(null), runWorker(null)]);
                              } else {
                                await runWorker(firstResp);
                              }

                              clearTimeout(dlTimer);
                              if (totalBytes > 102400) {
                                const dlSec = Math.max((performance.now() - dlStart) / 1000, 0.05);
                                const avgMbs = (totalBytes / 1048576) / dlSec;
                                emit({
                                  ok: true,
                                  avgMbs: Math.round(avgMbs * 100) / 100,
                                  peakMbs: Math.round(Math.max(peakMbs, avgMbs) * 100) / 100,
                                  totalMb: Math.round((totalBytes / 1048576) * 10) / 10,
                                  latencySec: Math.round(latencySec * 1000) / 1000,
                                  downloadSec: Math.round(dlSec * 100) / 100,
                                  finalHost,
                                  error: ''
                                });
                              } else {
                                emit({ ok: false, error: 'WebView Fetch データ不足 (' + totalBytes + 'B)', finalHost });
                              }
                            } catch (e) {
                              clearTimeout(ttfbTimer);
                              if (dlTimer) clearTimeout(dlTimer);
                              if (totalBytes > 102400 && dlStart > 0) {
                                const dlSec = Math.max((performance.now() - dlStart) / 1000, 0.05);
                                const avgMbs = (totalBytes / 1048576) / dlSec;
                                emit({
                                  ok: true,
                                  avgMbs: Math.round(avgMbs * 100) / 100,
                                  peakMbs: Math.round(Math.max(peakMbs, avgMbs) * 100) / 100,
                                  totalMb: Math.round((totalBytes / 1048576) * 10) / 10,
                                  latencySec: Math.round(((dlStart - t0) / 1000) * 1000) / 1000,
                                  downloadSec: Math.round(dlSec * 100) / 100,
                                  finalHost,
                                  error: ''
                                });
                              } else {
                                emit({ ok: false, error: 'WebView Fetch: ' + (e && e.message ? e.message : 'failed'), finalHost });
                              }
                            }
                          })();
                        })();
                        """;

                    await core.ExecuteScriptAsync(script);
                    return true;
                }, ct);

                if (!started)
                    return new YouTubeWebViewFetchResult(false, 0, 0, 0, 0, 0, "-", "WebView2 not ready");

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(Math.Max(timeoutMs, 3000) + (int)(maxDurationSec * 1000) + 4000);
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, waitCts.Token));
                if (completed == tcs.Task && tcs.Task.IsCompletedSuccessfully)
                    return tcs.Task.Result;

                ct.ThrowIfCancellationRequested();
                return new YouTubeWebViewFetchResult(false, 0, 0, 0, 0, 0, "-", "WebView Fetch タイムアウト");
            }
            finally
            {
                _pendingFetchRuns.TryRemove(runId, out _);
            }
        }
        finally
        {
            AppDialogs.YouTubeWebViewLock.Release();
            _opLock.Release();
        }
    }

    private async void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!_isCapturing) return;
        try
        {
            await sender.ExecuteScriptAsync(BoostQualityAndPlayScript);
            // プレイヤー初期化直後に画質リストが揃う場合があるため少し後にもう一度試行
            await Task.Delay(700);
            if (_isCapturing)
                await sender.ExecuteScriptAsync(BoostQualityAndPlayScript);
        }
        catch { }
    }

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (!_isCapturing) return;

        string uri = args.Request.Uri ?? "";
        if (!uri.Contains("googlevideo.com/videoplayback", StringComparison.OrdinalIgnoreCase))
            return;

        if (!string.Equals(args.Request.Method, "POST", StringComparison.OrdinalIgnoreCase))
            return;

        IRandomAccessStream? content = args.Request.Content;
        if (content is null) return;

        var deferral = args.GetDeferral();
        try
        {
            content.Seek(0);
            ulong size = content.Size;
            byte[]? bytes = null;

            if (size is > 0 and <= 1024 * 1024)
            {
                bytes = new byte[(int)size];
                using var reader = new DataReader(content.GetInputStreamAt(0));
                uint loaded = await reader.LoadAsync((uint)size);
                if (loaded > 0)
                {
                    if (loaded < (uint)bytes.Length)
                        bytes = new byte[(int)loaded];
                    reader.ReadBytes(bytes);
                }
                else
                {
                    bytes = null;
                }
                reader.DetachStream();
            }

            content.Seek(0);

            if (bytes is { Length: > 0 })
            {
                string? ctHeader = TryGetHeader(args.Request.Headers, "Content-Type");
                string? uaHeader = TryGetHeader(args.Request.Headers, "User-Agent") ?? _cachedUserAgent;
                StoreCapturedPostBody(uri, bytes, ctHeader, uaHeader);
            }
        }
        catch { }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            string raw = args.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw)) return;

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            string? type = typeEl.GetString();

            if (type == "mc2_vp_post" && _isCapturing)
            {
                string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                string b64 = root.TryGetProperty("bodyB64", out var b) ? b.GetString() ?? "" : "";
                string ctStr = root.TryGetProperty("contentType", out var c) ? c.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(b64))
                {
                    byte[] bytes = Convert.FromBase64String(b64);
                    if (bytes.Length > 0)
                        StoreCapturedPostBody(url, bytes, string.IsNullOrWhiteSpace(ctStr) ? null : ctStr, _cachedUserAgent);
                }
            }
            else if (type == "mc2_fetch_result")
            {
                string runId = root.TryGetProperty("runId", out var r) ? r.GetString() ?? "" : "";
                if (_pendingFetchRuns.TryRemove(runId, out var tcs))
                {
                    bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                    double avg = root.TryGetProperty("avgMbs", out var aEl) ? aEl.GetDouble() : 0;
                    double peak = root.TryGetProperty("peakMbs", out var pEl) ? pEl.GetDouble() : 0;
                    double mb = root.TryGetProperty("totalMb", out var mEl) ? mEl.GetDouble() : 0;
                    double lat = root.TryGetProperty("latencySec", out var lEl) ? lEl.GetDouble() : 0;
                    double dl = root.TryGetProperty("downloadSec", out var dEl) ? dEl.GetDouble() : 0;
                    string host = root.TryGetProperty("finalHost", out var hEl) ? hEl.GetString() ?? "-" : "-";
                    string err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "" : "";
                    tcs.TrySetResult(new YouTubeWebViewFetchResult(ok, avg, peak, mb, lat, dl, host, err));
                }
            }
        }
        catch { }
    }

    private async void OnResponseReceived(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        if (!_isCapturing) return;
        try
        {
            string uri = args.Request.Uri ?? "";
            if (!uri.Contains("googlevideo.com/videoplayback", StringComparison.OrdinalIgnoreCase))
                return;

            int status = args.Response.StatusCode;
            if (status is not (200 or 206))
                return;

            string? respContentType = TryGetResponseHeader(args.Response.Headers, "Content-Type");
            if (!string.IsNullOrWhiteSpace(respContentType)
                && respContentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
            {
                // ALR リダイレクト URL 本文は動画実データではないためスキップ
                return;
            }

            string method = args.Request.Method ?? "GET";
            bool isSabr = uri.Contains("sabr=1", StringComparison.OrdinalIgnoreCase)
                          || method.Equals("POST", StringComparison.OrdinalIgnoreCase);

            if (!isSabr && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                bool hasMediaHint = uri.Contains("mime=video", StringComparison.OrdinalIgnoreCase)
                                    || uri.Contains("mime%3Dvideo", StringComparison.OrdinalIgnoreCase)
                                    || uri.Contains("itag=", StringComparison.OrdinalIgnoreCase);
                if (!hasMediaHint) return;

                string cleaned = StripVideoPlaybackRangeParams(uri);
                bool isAlr = uri.Contains("alr=yes", StringComparison.OrdinalIgnoreCase);
                bool isVideo = uri.Contains("mime=video", StringComparison.OrdinalIgnoreCase)
                               || uri.Contains("mime%3Dvideo", StringComparison.OrdinalIgnoreCase);
                string? ua = TryGetHeader(args.Request.Headers, "User-Agent") ?? _cachedUserAgent;
                var req = new YouTubeCapturedRequest(cleaned, "GET", null, null, string.IsNullOrWhiteSpace(ua) ? null : ua, 0);

                if (isVideo && !isAlr)
                {
                    _captureTcs?.TrySetResult(req);
                }
                else
                {
                    lock (_captureLock)
                    {
                        if (isVideo || _bestFallbackGet is null)
                            _bestFallbackGet = req;
                    }
                }
                return;
            }

            // SABR POST リクエストの処理：ボディと実レスポンスサイズを確認
            if (!method.Equals("POST", StringComparison.OrdinalIgnoreCase))
                return;

            var meta = TryFindPostMeta(uri);
            if (meta is null)
            {
                await Task.Delay(60);
                if (!_isCapturing) return;
                meta = TryFindPostMeta(uri);
            }
            if (meta is null || meta.Body.Length == 0)
                return;

            long respSize = 0;
            bool getContentFailed = false;
            string? clStr = TryGetResponseHeader(args.Response.Headers, "Content-Length");
            if (!string.IsNullOrWhiteSpace(clStr))
                long.TryParse(clStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out respSize);

            if (respSize <= 0)
            {
                try
                {
                    using var stream = await args.Response.GetContentAsync();
                    if (stream is not null)
                        respSize = (long)stream.Size;
                }
                catch
                {
                    getContentFailed = true;
                }
            }

            bool isLikelyUmpMedia = !string.IsNullOrWhiteSpace(respContentType)
                && (respContentType.Contains("yt-ump", StringComparison.OrdinalIgnoreCase)
                    || respContentType.Contains("octet-stream", StringComparison.OrdinalIgnoreCase)
                    || respContentType.Contains("video/", StringComparison.OrdinalIgnoreCase));

            if (!_isCapturing)
                return;

            // 実サイズが取得できた場合は 32KB 以上を採用。
            // GetContentAsync がサイズ上限等で取得不可だった場合でも UMP/メディア Content-Type なら候補として保持
            if (respSize < 32_768 && !(getContentFailed && isLikelyUmpMedia))
                return;

            long effectiveScore = respSize > 0 ? respSize : 65_536;
            string? uaFinal = !string.IsNullOrWhiteSpace(meta.UserAgent) ? meta.UserAgent : _cachedUserAgent;
            var sabrReq = new YouTubeCapturedRequest(
                uri,
                "POST",
                meta.Body,
                meta.ContentType,
                string.IsNullOrWhiteSpace(uaFinal) ? null : uaFinal,
                effectiveScore);

            bool shouldComplete = false;
            lock (_captureLock)
            {
                if (_bestSabrPost is null || effectiveScore > _bestSabrPost.ObservedBytes)
                    _bestSabrPost = sabrReq;

                // 400KB 以上返った SABR POST は動画チャンク確定として即採用
                if (respSize >= 400_000)
                    shouldComplete = true;
            }

            if (shouldComplete)
                _captureTcs?.TrySetResult(sabrReq);
        }
        catch { }
    }

    private void StoreCapturedPostBody(string uri, byte[] bytes, string? contentType, string? userAgent)
    {
        var meta = new CapturedPostMeta(bytes, contentType, userAgent, DateTime.UtcNow);
        _postBodiesByUrl[uri] = meta;
        string? rn = ExtractQueryParam(uri, "rn");
        if (!string.IsNullOrEmpty(rn))
            _postBodiesByRn[rn] = meta;
        lock (_captureLock)
        {
            _latestPostMeta = meta;
        }
    }

    private CapturedPostMeta? TryFindPostMeta(string uri)
    {
        if (_postBodiesByUrl.TryGetValue(uri, out var exact))
            return exact;

        string? rn = ExtractQueryParam(uri, "rn");
        if (!string.IsNullOrEmpty(rn) && _postBodiesByRn.TryGetValue(rn, out var byRn))
            return byRn;

        lock (_captureLock)
        {
            return _latestPostMeta;
        }
    }

    private static string? ExtractQueryParam(string url, string key)
    {
        int qIdx = url.IndexOf('?');
        if (qIdx < 0) return null;
        foreach (string part in url[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (part[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
                return part[(eq + 1)..];
        }
        return null;
    }

    private static string? TryGetHeader(CoreWebView2HttpRequestHeaders headers, string name)
    {
        try
        {
            return headers.Contains(name) ? headers.GetHeader(name) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetResponseHeader(CoreWebView2HttpResponseHeaders headers, string name)
    {
        try
        {
            return headers.Contains(name) ? headers.GetHeader(name) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string StripVideoPlaybackRangeParams(string url)
    {
        int qIdx = url.IndexOf('?');
        if (qIdx < 0) return url;

        string basePart = url[..qIdx];
        string queryPart = url[(qIdx + 1)..];
        var kept = new List<string>();
        foreach (string part in queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string key = eq >= 0 ? part[..eq] : part;
            if (key.Equals("range", StringComparison.OrdinalIgnoreCase)
                || key.Equals("rn", StringComparison.OrdinalIgnoreCase)
                || key.Equals("rbuf", StringComparison.OrdinalIgnoreCase)
                || key.Equals("alr", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ump", StringComparison.OrdinalIgnoreCase)
                || key.Equals("srfvp", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(part);
        }

        return kept.Count > 0 ? $"{basePart}?{string.Join("&", kept)}" : basePart;
    }

    private void CloseWindowOnUi()
    {
        try
        {
            if (_webView?.CoreWebView2 is { } core)
            {
                core.WebResourceRequested -= OnWebResourceRequested;
                core.WebResourceResponseReceived -= OnResponseReceived;
                core.WebMessageReceived -= OnWebMessageReceived;
                core.NavigationCompleted -= OnNavigationCompleted;
            }
        }
        catch { }

        try { _hiddenWin?.Close(); } catch { }
        _hiddenWin = null;
        _webView = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _isCapturing = false;

        foreach (var kv in _pendingFetchRuns)
            kv.Value.TrySetCanceled();
        _pendingFetchRuns.Clear();

        try
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ownerWindow.DispatcherQueue.TryEnqueue(() =>
            {
                try { CloseWindowOnUi(); } finally { done.TrySetResult(true); }
            }))
            {
                await Task.WhenAny(done.Task, Task.Delay(2000));
            }
        }
        catch { }
        finally
        {
            _opLock.Dispose();
        }
    }
}
