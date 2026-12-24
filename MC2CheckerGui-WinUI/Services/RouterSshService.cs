using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

public sealed record RemoteMihomoStartResult(
    bool Success,
    string RouterHost,
    string BinaryPath,
    string VersionText,
    int RoutingMark,
    int Pid,
    string? ErrorMessage);

public sealed class RouterSshService : IDisposable
{
    public const string DefaultRemoteYamlPath = "/koolshare/mc3/yaml_bak/Airports.yaml";
    public const string RemoteTestWorkDir = "/tmp/mc2checker_test";
    public const string RemoteMonitorWorkDir = "/tmp/mc2checker_monitor";
    public const string RoutingMarkPlaceholder = "__MC2_ROUTING_MARK__";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private FileSystemWatcher? _watcher;
    private string _watchedLocalFile = "";
    private string _watchedRemotePath = "";
    private string _watchedRouterHost = "";
    private string _lastUploadedHash = "";
    private Action<string>? _onSynced;
    private Action<string>? _onSyncError;
    private long _lastSyncTick;

    private sealed record CachedRouterEnv(string BinaryPath, string VersionText, int RoutingMark);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedRouterEnv> RouterEnvCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool HasSavedConfig() => LoadSavedConfig() is not null;

    public static SshConfig? LoadSavedConfig()
    {
        try
        {
            if (!File.Exists(AppPaths.SshConfigFile))
                return null;

            string json = File.ReadAllText(AppPaths.SshConfigFile, Utf8NoBom);
            var cfg = JsonSerializer.Deserialize(json, AppJsonContext.Indented.SshConfig);
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.Username) || string.IsNullOrEmpty(cfg.Password))
                return null;

            return new SshConfig
            {
                Username = cfg.Username.Trim(),
                Password = cfg.Password
            };
        }
        catch
        {
            return null;
        }
    }

    public static async Task SaveConfigAsync(SshConfig config, CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppPaths.ToolsDir);
        var normalized = new SshConfig
        {
            Username = config.Username.Trim(),
            Password = config.Password
        };
        string json = JsonSerializer.Serialize(normalized, AppJsonContext.Indented.SshConfig);
        await File.WriteAllTextAsync(AppPaths.SshConfigFile, json, Utf8NoBom, ct);
    }

    public static string ExtractHostFromRouterUrl(string routerApiUrl)
    {
        if (Uri.TryCreate(routerApiUrl.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            return uri.Host;
        return "192.168.50.1";
    }

    public async Task<string> OpenRemoteFileInDefaultEditorAsync(
        string routerApiUrl,
        string remotePath,
        Action<string>? onSynced = null,
        Action<string>? onSyncError = null,
        CancellationToken ct = default)
    {
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);

        Directory.CreateDirectory(AppPaths.RemoteEditDir);
        string fileName = Path.GetFileName(remotePath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "MMU_Airports.yaml";
        string localPath = Path.Combine(AppPaths.RemoteEditDir, fileName);

        await File.WriteAllTextAsync(localPath, content, Utf8NoBom, ct);
        _lastUploadedHash = ComputeSha256Hex(localPath);
        _watchedLocalFile = localPath;
        _watchedRemotePath = remotePath;
        _watchedRouterHost = host;
        _onSynced = onSynced;
        _onSyncError = onSyncError;

        StartFileWatcher(AppPaths.RemoteEditDir, fileName);

        Process.Start(new ProcessStartInfo
        {
            FileName = localPath,
            UseShellExecute = true
        });

        return localPath;
    }

    private void StartFileWatcher(string dir, string filter)
    {
        _watcher?.Dispose();
        _watcher = new FileSystemWatcher(dir, filter)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            EnableRaisingEvents = true
        };
        _watcher.Changed += OnWatchedFileChanged;
        _watcher.Created += OnWatchedFileChanged;
    }

    private void OnWatchedFileChanged(object sender, FileSystemEventArgs e)
    {
        if (!string.Equals(e.FullPath, _watchedLocalFile, StringComparison.OrdinalIgnoreCase))
            return;

        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastSyncTick) < 600)
            return;
        Interlocked.Exchange(ref _lastSyncTick, now);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250);
                if (!File.Exists(_watchedLocalFile)) return;
                string newHash = ComputeSha256Hex(_watchedLocalFile);
                if (string.Equals(newHash, _lastUploadedHash, StringComparison.Ordinal)) return;

                string text = await File.ReadAllTextAsync(_watchedLocalFile, Utf8NoBom);
                await WriteRemoteTextFileAsync(_watchedRouterHost, _watchedRemotePath, text, CancellationToken.None);
                _lastUploadedHash = newHash;

                var (ok, reloadMsg) = await HotReloadMc3ConfigAsync(_watchedRouterHost, _watchedRemotePath, CancellationToken.None);
                if (!ok)
                {
                    _onSyncError?.Invoke($"Hot Reload エラー: {reloadMsg}");
                    return;
                }

                string suffix = reloadMsg switch
                {
                    "HOTOK:reloaded" => " (Hot Reload 完了)",
                    "HOTOK:skip" => " (保存完了 / 非アクティブ設定)",
                    _ => ""
                };
                _onSynced?.Invoke($"{_watchedRemotePath}{suffix}");
            }
            catch (Exception ex)
            {
                _onSyncError?.Invoke(ex.Message);
            }
        });
    }

    public async Task<string?> ResolveRuleProviderRemotePathAsync(string host, string providerPath, string providerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerPath) && string.IsNullOrWhiteSpace(providerName))
            return null;

        string escapedPath = EscapeShellSingleQuote(providerPath.Trim());
        string baseName = Path.GetFileName(string.IsNullOrWhiteSpace(providerPath) ? providerName : providerPath).Trim();
        string escapedName = EscapeShellSingleQuote(baseName);
        string escapedProvName = EscapeShellSingleQuote(providerName.Trim());

        string script = $$"""
            PROV_PATH='{{escapedPath}}'
            BASE_NAME='{{escapedName}}'
            PROV_NAME='{{escapedProvName}}'
            BASE_DIRS="/koolshare/mc3 /koolshare/merlinclash /koolshare/merlinclash2 /tmp/etc/merlinclash"

            # 稼働中の clash / mihomo プロセスから -d / -f のパスを自動検出
            PROC_LINE=$(ps w 2>/dev/null | awk '/[b]in\/(clash|mihomo)/ { print; exit }')
            PROC_DIR=$(printf '%s\n' "$PROC_LINE" | sed -n 's/.*-d[ \t]\+\([^ \t]\+\).*/\1/p' | sed 's:/*$::')
            PROC_YAML=$(printf '%s\n' "$PROC_LINE" | sed -n 's/.*-f[ \t]\+\([^ \t]\+\).*/\1/p')
            [ -n "$PROC_DIR" ] && [ -d "$PROC_DIR" ] && BASE_DIRS="$PROC_DIR $BASE_DIRS"

            check_candidate() {
              p="$1"
              [ -z "$p" ] && return 1
              if [ -f "$p" ]; then echo "$p"; exit 0; fi
              p_rel="${p#./}"
              for d in $BASE_DIRS; do
                if [ -f "$d/$p_rel" ]; then echo "$d/$p_rel"; exit 0; fi
              done
              return 1
            }

            # 1. API から path が渡されていれば最優先で確認
            check_candidate "$PROV_PATH"

            # 2. 稼働中の YAML 設定の rule-providers セクションから path / url を抽出して解決
            if [ -n "$PROV_NAME" ]; then
              YAML_CANDIDATES=""
              [ -n "$PROC_YAML" ] && [ -f "$PROC_YAML" ] && YAML_CANDIDATES="$PROC_YAML"
              for f in /koolshare/mc3/yaml_use/*.yaml /koolshare/mc3/yaml_use/*.yml \
                       /koolshare/mc3/config.yaml \
                       /koolshare/merlinclash/yaml_use/*.yaml /koolshare/merlinclash/yaml_use/*.yml \
                       /koolshare/merlinclash/config.yaml \
                       /koolshare/merlinclash2/yaml_use/*.yaml /koolshare/merlinclash2/yaml_use/*.yml \
                       /koolshare/merlinclash2/config.yaml \
                       /tmp/etc/merlinclash/config.yaml \
                       /koolshare/merlinclash/yaml_bak/MMU_Airports.yaml; do
                [ -f "$f" ] && [ "$f" != "$PROC_YAML" ] && YAML_CANDIDATES="$YAML_CANDIDATES $f"
              done

              for yf in $YAML_CANDIDATES; do
                extracted=$(awk -v target="$PROV_NAME" '
                  function ltrim(s) { sub(/^[ \t]+/, "", s); return s }
                  function rtrim(s) { sub(/[ \t\r]+$/, "", s); return s }
                  function unquote(s) {
                    s = ltrim(rtrim(s))
                    sub(/[ \t]+#.*$/, "", s)
                    s = rtrim(s)
                    if ((substr(s,1,1)=="\"" && substr(s,length(s),1)=="\"") || (substr(s,1,1)=="'\''" && substr(s,length(s),1)=="'\''")) {
                      s = substr(s, 2, length(s)-2)
                    }
                    return s
                  }
                  function indent_of(s,    m) {
                    match(s, /^[ ]*/)
                    return RLENGTH
                  }
                  BEGIN { in_rp=0; in_t=0; t_ind=-1; p=""; u="" }
                  {
                    sub(/\r$/, "")
                    if ($0 ~ /^[ \t]*#/ || $0 ~ /^[ \t]*$/) next
                    ind = indent_of($0)
                    if (!in_rp) {
                      if ($0 ~ /^rule-providers:[ \t]*$/) in_rp=1
                      next
                    }
                    if (ind == 0) { in_rp=0; in_t=0; next }
                    if (!in_t) {
                      line = ltrim($0)
                      pos = index(line, ":")
                      if (pos > 1) {
                        key = unquote(substr(line, 1, pos-1))
                        if (tolower(key) == tolower(target)) {
                          in_t = 1
                          t_ind = ind
                          rest = ltrim(substr(line, pos+1))
                          if (rest ~ /^\{/) {
                            if (match(rest, /path[ \t]*:[ \t]*[^,}]+/)) {
                              pv = substr(rest, RSTART, RLENGTH)
                              sub(/^path[ \t]*:[ \t]*/, "", pv)
                              p = unquote(pv)
                            }
                            if (match(rest, /url[ \t]*:[ \t]*[^,}]+/)) {
                              uv = substr(rest, RSTART, RLENGTH)
                              sub(/^url[ \t]*:[ \t]*/, "", uv)
                              u = unquote(uv)
                            }
                            exit
                          }
                        }
                      }
                      next
                    }
                    if (ind <= t_ind) { in_t=0; exit }
                    line = ltrim($0)
                    if (line ~ /^path[ \t]*:/) {
                      sub(/^path[ \t]*:/, "", line)
                      p = unquote(line)
                    } else if (line ~ /^url[ \t]*:/) {
                      sub(/^url[ \t]*:/, "", line)
                      u = unquote(line)
                    }
                  }
                  END {
                    if (p != "") print "PATH:" p
                    if (u != "") print "URL:" u
                  }
                ' "$yf" 2>/dev/null)

                if [ -n "$extracted" ]; then
                  yp=$(printf '%s\n' "$extracted" | sed -n 's/^PATH://p' | head -n 1)
                  yu=$(printf '%s\n' "$extracted" | sed -n 's/^URL://p' | head -n 1)
                  check_candidate "$yp"
                  if [ -n "$yp" ]; then
                    ydir=$(dirname "$yf")
                    yp_rel="${yp#./}"
                    [ -f "$ydir/$yp_rel" ] && { echo "$ydir/$yp_rel"; exit 0; }
                  fi
                  if [ -n "$yu" ] && command -v md5sum >/dev/null 2>&1; then
                    h=$(printf '%s' "$yu" | md5sum | awk '{print $1}')
                    for d in $BASE_DIRS; do
                      [ -f "$d/rules/$h" ] && { echo "$d/rules/$h"; exit 0; }
                      [ -f "$d/ruleset/$h" ] && { echo "$d/ruleset/$h"; exit 0; }
                      [ -f "$d/Ruleset/$h" ] && { echo "$d/Ruleset/$h"; exit 0; }
                    done
                  fi
                fi
              done
            fi

            # 3. 一般的な Ruleset / ruleset 配下の直接チェック
            for d in $BASE_DIRS; do
              [ -d "$d" ] || continue
              for sub in Ruleset ruleset rules; do
                if [ -n "$BASE_NAME" ] && [ -f "$d/$sub/$BASE_NAME" ]; then echo "$d/$sub/$BASE_NAME"; exit 0; fi
                for ext in mrs list yaml yml; do
                  if [ -n "$PROV_NAME" ] && [ -f "$d/$sub/$PROV_NAME.$ext" ]; then echo "$d/$sub/$PROV_NAME.$ext"; exit 0; fi
                done
              done
            done

            # 4. サブディレクトリ全体から大文字小文字無視・拡張子付きも含めて検索
            for d in $BASE_DIRS; do
              [ -d "$d" ] || continue
              found=$(find "$d" -maxdepth 4 -type f 2>/dev/null | awk -v bn="$BASE_NAME" -v pn="$PROV_NAME" '
                BEGIN {
                  lbn = tolower(bn)
                  lpn = tolower(pn)
                }
                {
                  n = split($0, parts, "/")
                  f = tolower(parts[n])
                  if ((lbn != "" && f == lbn) ||
                      (lpn != "" && (f == lpn || f == lpn ".mrs" || f == lpn ".list" || f == lpn ".yaml" || f == lpn ".yml"))) {
                    print $0
                    exit
                  }
                }
              ')
              if [ -n "$found" ]; then echo "$found"; exit 0; fi
            done
            """;

        var (exitCode, stdout, stderr) = await RunSshScriptAsync(host, script, ct);
        if (exitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
            throw new InvalidOperationException(stderr.Trim());

        string line = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return string.IsNullOrEmpty(line) ? null : line;
    }

    public async Task<string> ReadRemoteTextFileAsync(string host, string remotePath, CancellationToken ct = default)
    {
        byte[] bytes = await ReadRemoteBinaryFileAsync(host, remotePath, ct);
        return Encoding.UTF8.GetString(bytes);
    }

    public async Task<byte[]> ReadRemoteBinaryFileAsync(string host, string remotePath, CancellationToken ct = default)
    {
        string escaped = EscapeShellSingleQuote(remotePath);
        string script = $"if [ ! -f '{escaped}' ]; then echo 'FILE_NOT_FOUND' >&2; exit 2; fi; base64 '{escaped}'";
        var (exitCode, stdout, stderr) = await RunSshScriptAsync(host, script, ct);
        if (exitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"SSH read failed ({exitCode})" : stderr.Trim());

        string b64 = stdout.Replace("\r", "").Replace("\n", "").Trim();
        return Convert.FromBase64String(b64);
    }

    public async Task WriteRemoteTextFileAsync(string host, string remotePath, string content, CancellationToken ct = default)
        => await WriteRemoteBinaryFileAsync(host, remotePath, Utf8NoBom.GetBytes(content), ct);

    public async Task WriteRemoteBinaryFileAsync(string host, string remotePath, byte[] payload, CancellationToken ct = default)
    {
        string escaped = EscapeShellSingleQuote(remotePath);
        string tmpEscaped = EscapeShellSingleQuote($"{remotePath}.mc2tmp");
        string remoteCmd = $"cat > '{tmpEscaped}' && mv -f '{tmpEscaped}' '{escaped}'";
        var (exitCode, _, stderr) = await RunSshWithStdinAsync(host, remoteCmd, payload, ct);
        if (exitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"SSH write failed ({exitCode})" : stderr.Trim());
    }

    /// <summary>
    /// 稼働中の YAML 設定の rules: セクションを読み取り、各ルールが属するコメント見出し（セクション名）と元の YAML 行を返す。
    /// </summary>
    public async Task<List<(string SectionName, string RawRuleLine)>> ReadActiveRulesMetaAsync(string routerApiUrl, CancellationToken ct = default)
    {
        var (rules, _) = await ReadActiveRulesAndGroupsMetaAsync(routerApiUrl, ct);
        return rules;
    }

    /// <summary>
    /// 稼働中の YAML 設定から rules: のメタ情報（セクション見出し・生行）と proxy-groups: の定義順一覧を 1 回の SSH 実行で取得する。
    /// </summary>
    public async Task<(List<(string SectionName, string RawRuleLine)> Rules, List<string> ProxyGroupNames)> ReadActiveRulesAndGroupsMetaAsync(
        string routerApiUrl,
        CancellationToken ct = default)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl))
            return ([], []);

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string script = """
            PROC_LINE=$(ps w 2>/dev/null | awk '!/mc2checker_/ && !/awk/ && !/grep/ && /[b]in\/(clash|mihomo)/ { print; exit }')
            YAML_FILE=$(printf '%s\n' "$PROC_LINE" | sed -n 's/.*-f[ \t]\+\([^ \t]\+\).*/\1/p')
            if [ -n "$YAML_FILE" ]; then
              BASE=$(basename "$YAML_FILE")
              if [ -f "/koolshare/mc3/yaml_bak/$BASE" ]; then YAML_FILE="/koolshare/mc3/yaml_bak/$BASE"; fi
            fi
            if [ -z "$YAML_FILE" ] || [ ! -f "$YAML_FILE" ]; then
              for cand in /koolshare/mc3/yaml_bak/Airports.yaml /koolshare/mc3/yaml_use/*.yaml /koolshare/merlinclash/yaml_bak/MMU_Airports.yaml; do
                if [ -f "$cand" ]; then YAML_FILE="$cand"; break; fi
              done
            fi
            [ -n "$YAML_FILE" ] && [ -f "$YAML_FILE" ] || exit 0
            echo "___MC2_PROXY_GROUPS___"
            awk '/^proxy-groups:[ \t]*$/{in_g=1;next} in_g && /^[^ \t#-]/{exit} in_g{print}' "$YAML_FILE"
            echo "___MC2_RULES___"
            awk '/^rules:[ \t]*$/{in_r=1;next} in_r && /^[^ \t#-]/{exit} in_r{print}' "$YAML_FILE"
            """;

        var (exitCode, stdout, _) = await RunSshScriptAsync(host, script, ct);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return ([], []);

        var rules = new List<(string SectionName, string RawRuleLine)>();
        var proxyGroupLines = new List<string>();
        string currentSection = "";
        int mode = 0; // 1 = proxy-groups, 2 = rules

        foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (trimmed == "___MC2_PROXY_GROUPS___")
            {
                mode = 1;
                continue;
            }
            if (trimmed == "___MC2_RULES___")
            {
                mode = 2;
                continue;
            }

            if (mode == 1)
            {
                proxyGroupLines.Add(rawLine);
            }
            else if (mode == 2)
            {
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                if (trimmed.StartsWith('#'))
                {
                    string? cleaned = TryExtractSectionTitle(trimmed);
                    if (cleaned is not null)
                        currentSection = cleaned;
                }
                else if (trimmed.StartsWith('-'))
                {
                    rules.Add((currentSection, trimmed));
                }
            }
        }

        var groupNames = ParseProxyGroupNames(proxyGroupLines);
        return (rules, groupNames);
    }

    private static List<string> ParseProxyGroupNames(List<string> lines)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool expectNestedName = false;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            // "- { name: ..., ... }" フロースタイル
            if (trimmed.StartsWith('-') && trimmed.Contains('{'))
            {
                expectNestedName = false;
                var mFlow = Regex.Match(trimmed, @"(?:^|[\{,\s])name\s*:\s*(""[^""]*""|'[^']*'|[^,}\r\n]+)");
                if (mFlow.Success)
                {
                    string name = UnquoteYamlScalar(mFlow.Groups[1].Value);
                    if (!string.IsNullOrEmpty(name) && seen.Add(name))
                        result.Add(name);
                }
                continue;
            }

            // "- name: ..." ブロックスタイル
            var mDash = Regex.Match(trimmed, @"^-\s+name\s*:\s*(.+)$");
            if (mDash.Success)
            {
                expectNestedName = false;
                string name = UnquoteYamlScalar(mDash.Groups[1].Value);
                if (!string.IsNullOrEmpty(name) && seen.Add(name))
                    result.Add(name);
                continue;
            }

            // "-" 単独または "- type: ..." のように name 以外のキーで始まるアイテム
            if (trimmed.StartsWith('-'))
            {
                expectNestedName = true;
                continue;
            }

            if (expectNestedName)
            {
                var mName = Regex.Match(trimmed, @"^name\s*:\s*(.+)$");
                if (mName.Success)
                {
                    string name = UnquoteYamlScalar(mName.Groups[1].Value);
                    if (!string.IsNullOrEmpty(name) && seen.Add(name))
                        result.Add(name);
                    expectNestedName = false;
                }
            }
        }

        return result;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        string s = raw.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            return s[1..^1].Trim();
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'')
            return s[1..^1].Trim();

        // クォートなしの場合、インラインコメント（空白 + #）以降を除去
        int commentIdx = s.IndexOf(" #", StringComparison.Ordinal);
        if (commentIdx < 0)
            commentIdx = s.IndexOf("\t#", StringComparison.Ordinal);
        if (commentIdx >= 0)
            s = s[..commentIdx].Trim();

        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1].Trim();

        return s;
    }

    public async Task<string?> ResolveActiveBakYamlPathAsync(string routerApiUrl, CancellationToken ct = default)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl))
            return null;

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string script = """
            PROC_LINE=$(ps w 2>/dev/null | awk '!/mc2checker_/ && !/awk/ && !/grep/ && /[b]in\/(clash|mihomo)/ { print; exit }')
            ACTIVE_YAML=$(printf '%s\n' "$PROC_LINE" | sed -n 's/.*-f[ \t]\+\([^ \t]\+\).*/\1/p')
            if [ -n "$ACTIVE_YAML" ]; then
              BASE=$(basename "$ACTIVE_YAML")
              if [ -f "/koolshare/mc3/yaml_bak/$BASE" ]; then echo "/koolshare/mc3/yaml_bak/$BASE"; exit 0; fi
              if [ -f "$ACTIVE_YAML" ]; then echo "$ACTIVE_YAML"; exit 0; fi
            fi
            for cand in /koolshare/mc3/yaml_bak/Airports.yaml /koolshare/mc3/yaml_bak/*.yaml /koolshare/merlinclash/yaml_bak/MMU_Airports.yaml; do
              if [ -f "$cand" ]; then echo "$cand"; exit 0; fi
            done
            """;

        var (_, stdout, _) = await RunSshScriptAsync(host, script, ct);
        string path = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rules: セクションにルールを 1 行追加し、MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> AddRuleToBakYamlAsync(
        string routerApiUrl,
        string ruleText,
        string? targetSectionTitle,
        CancellationToken ct = default)
    {
        string normalizedRule = ruleText.Trim();
        if (string.IsNullOrWhiteSpace(normalizedRule))
            return (false, "ルールが空です。");
        if (!normalizedRule.StartsWith('-'))
            normalizedRule = $"- {normalizedRule}";

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        int rulesHeaderIdx = lines.FindIndex(l => l.TrimEnd() == "rules:");
        if (rulesHeaderIdx < 0)
            return (false, "YAML 内に rules: セクションが見つかりませんでした。");

        int rulesEndIdx = lines.Count;
        for (int i = rulesHeaderIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('-'))
            {
                rulesEndIdx = i;
                break;
            }
        }

        int insertIdx = -1;
        if (!string.IsNullOrWhiteSpace(targetSectionTitle))
        {
            bool inTarget = false;
            int lastInTarget = -1;
            for (int i = rulesHeaderIdx + 1; i < rulesEndIdx; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith('#'))
                {
                    string? sec = TryExtractSectionTitle(trimmed);
                    if (sec is not null)
                    {
                        if (inTarget)
                        {
                            insertIdx = lastInTarget >= 0 ? lastInTarget + 1 : i;
                            break;
                        }
                        if (string.Equals(sec, targetSectionTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            inTarget = true;
                            lastInTarget = i;
                        }
                    }
                }
                else if (inTarget && trimmed.StartsWith('-'))
                {
                    lastInTarget = i;
                }
            }
            if (insertIdx < 0 && inTarget && lastInTarget >= 0)
                insertIdx = lastInTarget + 1;
        }

        if (insertIdx < 0)
            insertIdx = rulesHeaderIdx + 1;

        lines.Insert(insertIdx, normalizedRule);
        return await WriteAndHotReloadWithRollbackAsync(host, remotePath, content, string.Join(lineEnding, lines), ct);
    }

    /// <summary>YAML を上書きして Hot Reload を実行し、失敗時は元の内容へ自動ロールバックする</summary>
    private async Task<(bool Success, string Message)> WriteAndHotReloadWithRollbackAsync(
        string host,
        string remotePath,
        string originalContent,
        string updatedContent,
        CancellationToken ct)
    {
        await WriteRemoteTextFileAsync(host, remotePath, updatedContent, ct);
        var (ok, msg) = await HotReloadMc3ConfigAsync(host, remotePath, ct);
        if (!ok)
        {
            try { await WriteRemoteTextFileAsync(host, remotePath, originalContent, ct); } catch { }
        }
        return (ok, msg);
    }

    /// <summary>
    /// 元 YAML（yaml_bak）に新しい rule-provider を追加し、同時に rules: セクションへ RULE-SET 行を追加して MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string ProviderName, string Message)> AddRuleSetWithProviderToBakYamlAsync(
        string routerApiUrl,
        string suggestedProviderName,
        string url,
        string behavior,
        string format,
        string targetProxy,
        string? targetSectionTitle,
        CancellationToken ct = default)
    {
        string cleanUrl = url.Trim();
        if (string.IsNullOrWhiteSpace(cleanUrl))
            return (false, "", "URL が空です。");

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "", "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        // 過去の失敗で残った不正な URL 直書き RULE-SET 行（- RULE-SET,http...）があれば自動除去
        lines.RemoveAll(l =>
        {
            string t = l.Trim();
            return t.StartsWith("- RULE-SET,http://", StringComparison.OrdinalIgnoreCase)
                   || t.StartsWith("- RULE-SET,https://", StringComparison.OrdinalIgnoreCase);
        });

        // 過去のインデント計算バグで rule-providers 内に誤ってネストされた残骸ブロックがあれば自動除去
        CleanupCorruptedNestedProviders(lines);

        // 既存プロバイダ名と重複しない一意な名前を決定
        string baseName = Regex.Replace(suggestedProviderName.Trim(), @"[^A-Za-z0-9_\-\.]", "_");
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "CustomRuleSet";

        string providerName = baseName;
        int suffix = 2;
        while (FindRuleProviderBlock(lines, providerName).StartIdx >= 0)
            providerName = $"{baseName}_{suffix++}";

        string ext = format switch
        {
            "mrs" => ".mrs",
            "yaml" => ".yaml",
            _ => ".list"
        };
        string relPath = $"./Ruleset/{providerName}{ext}";
        string quotedUrl = $"\"{cleanUrl.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

        // behavior の試行順を構築（text/yaml で推定が外れた場合は classical <-> domain を自動フォールバック）
        string[] behaviorsToTry = format == "mrs"
            ? [behavior]
            : behavior.Equals("classical", StringComparison.OrdinalIgnoreCase)
                ? ["classical", "domain"]
                : behavior.Equals("domain", StringComparison.OrdinalIgnoreCase)
                    ? ["domain", "classical"]
                    : [behavior, "classical"];

        string lastMsg = "";
        foreach (string tryBehavior in behaviorsToTry)
        {
            var trialLines = new List<string>(lines);

            // 1. rule-providers: セクションへプロバイダ定義を挿入
            int rpHeaderIdx = trialLines.FindIndex(l => l.TrimEnd() == "rule-providers:");
            if (rpHeaderIdx >= 0)
            {
                int childIndent = -1;
                int lastNonEmptyIdx = rpHeaderIdx;
                for (int i = rpHeaderIdx + 1; i < trialLines.Count; i++)
                {
                    string l = trialLines[i];
                    if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#'))
                        break;

                    string trimmed = l.TrimStart();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        lastNonEmptyIdx = i;
                        if (childIndent < 0 && !trimmed.StartsWith('#') && trimmed.Contains(':'))
                        {
                            int ind = l.Length - trimmed.Length;
                            if (ind > 0) childIndent = ind;
                        }
                    }
                }
                if (childIndent < 0) childIndent = 2;

                string ind1 = new(' ', childIndent);
                string ind2 = new(' ', childIndent + 2);
                var providerLines = new List<string>
                {
                    $"{ind1}{providerName}:",
                    $"{ind2}type: http",
                    $"{ind2}behavior: {tryBehavior}",
                    $"{ind2}format: {format}",
                    $"{ind2}url: {quotedUrl}",
                    $"{ind2}path: {relPath}",
                    $"{ind2}interval: 86400"
                };
                trialLines.InsertRange(lastNonEmptyIdx + 1, providerLines);
            }
            else
            {
                int rulesIdxForRp = trialLines.FindIndex(l => l.TrimEnd() == "rules:");
                int insertRpAt = rulesIdxForRp >= 0 ? rulesIdxForRp : trialLines.Count;
                var providerLines = new List<string>
                {
                    "rule-providers:",
                    $"  {providerName}:",
                    "    type: http",
                    $"    behavior: {tryBehavior}",
                    $"    format: {format}",
                    $"    url: {quotedUrl}",
                    $"    path: {relPath}",
                    "    interval: 86400",
                    ""
                };
                trialLines.InsertRange(insertRpAt, providerLines);
            }

            // 2. rules: セクションへ RULE-SET 行を挿入
            int rulesHeaderIdx = trialLines.FindIndex(l => l.TrimEnd() == "rules:");
            if (rulesHeaderIdx < 0)
                return (false, providerName, "YAML 内に rules: セクションが見つかりませんでした。");

            int rulesEndIdx = trialLines.Count;
            int ruleIndent = 2;
            bool detectedRuleIndent = false;
            for (int i = rulesHeaderIdx + 1; i < trialLines.Count; i++)
            {
                string l = trialLines[i];
                if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('-'))
                {
                    rulesEndIdx = i;
                    break;
                }
                if (!detectedRuleIndent)
                {
                    string t = l.TrimStart();
                    if (t.StartsWith('-'))
                    {
                        ruleIndent = l.Length - t.Length;
                        detectedRuleIndent = true;
                    }
                }
            }

            int insertRuleIdx = -1;
            if (!string.IsNullOrWhiteSpace(targetSectionTitle))
            {
                bool inTarget = false;
                int lastInTarget = -1;
                for (int i = rulesHeaderIdx + 1; i < rulesEndIdx; i++)
                {
                    string trimmed = trialLines[i].Trim();
                    if (trimmed.StartsWith('#'))
                    {
                        string? sec = TryExtractSectionTitle(trimmed);
                        if (sec is not null)
                        {
                            if (inTarget)
                            {
                                insertRuleIdx = lastInTarget >= 0 ? lastInTarget + 1 : i;
                                break;
                            }
                            if (string.Equals(sec, targetSectionTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                inTarget = true;
                                lastInTarget = i;
                            }
                        }
                    }
                    else if (inTarget && trimmed.StartsWith('-'))
                    {
                        lastInTarget = i;
                    }
                }
                if (insertRuleIdx < 0 && inTarget && lastInTarget >= 0)
                    insertRuleIdx = lastInTarget + 1;
            }

            if (insertRuleIdx < 0)
                insertRuleIdx = rulesHeaderIdx + 1;

            string rulePrefix = new(' ', Math.Max(0, ruleIndent));
            trialLines.Insert(insertRuleIdx, $"{rulePrefix}- RULE-SET,{providerName},{targetProxy}");

            var (ok, msg) = await WriteAndHotReloadWithRollbackAsync(host, remotePath, content, string.Join(lineEnding, trialLines), ct);
            if (ok)
                return (true, providerName, msg);

            lastMsg = msg;
        }

        return (false, providerName, lastMsg);
    }

    /// <summary>過去のインデントバグで rule-providers 内の既存プロバイダ配下に誤ネストされた子ブロックを除去する</summary>
    private static void CleanupCorruptedNestedProviders(List<string> lines)
    {
        int rpIdx = lines.FindIndex(l => l.TrimEnd() == "rule-providers:");
        if (rpIdx < 0) return;

        int rpEnd = lines.Count;
        int baseIndent = -1;
        for (int i = rpIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#'))
            {
                rpEnd = i;
                break;
            }
            string t = l.TrimStart();
            if (baseIndent < 0 && !string.IsNullOrWhiteSpace(t) && !t.StartsWith('#') && t.Contains(':'))
                baseIndent = l.Length - t.Length;
        }
        if (baseIndent < 0) return;

        // baseIndent + 2（子プロパティ階層）にある "foo:" の直下に baseIndent + 4 の "type: http" がある不正ネストを検出・削除
        for (int i = rpEnd - 1; i > rpIdx; i--)
        {
            string l = lines[i];
            string t = l.TrimStart();
            int ind = l.Length - t.Length;
            if (ind == baseIndent + 2 && t.EndsWith(':') && !t.StartsWith('#') && i + 1 < rpEnd)
            {
                string nextLine = lines[i + 1];
                string nextTrim = nextLine.TrimStart();
                int nextInd = nextLine.Length - nextTrim.Length;
                if (nextInd >= ind + 2 && nextTrim.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
                {
                    int removeEnd = i + 1;
                    while (removeEnd < rpEnd)
                    {
                        string cl = lines[removeEnd];
                        string ct = cl.TrimStart();
                        if (string.IsNullOrWhiteSpace(ct) || (cl.Length - ct.Length) <= ind)
                            break;
                        removeEnd++;
                    }
                    lines.RemoveRange(i, removeEnd - i);
                    rpEnd -= (removeEnd - i);
                }
            }
        }
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の proxy-groups: セクションの先頭または末尾に新しいプロキシグループを追加し、MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> AddProxyGroupToBakYamlAsync(
        string routerApiUrl,
        ProxyGroupDraft draft,
        bool addToTop,
        CancellationToken ct = default)
    {
        string name = draft.Name.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return (false, "グループ名が空です。");

        string type = string.IsNullOrWhiteSpace(draft.Type) ? "select" : draft.Type.Trim();

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        int pgHeaderIdx = lines.FindIndex(l => l.TrimEnd() == "proxy-groups:");
        if (pgHeaderIdx < 0)
            return (false, "YAML 内に proxy-groups: セクションが見つかりませんでした。");

        int pgEndIdx = lines.Count;
        for (int i = pgHeaderIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('-'))
            {
                pgEndIdx = i;
                break;
            }
        }

        // 既存グループ名との重複チェックとインデント自動検出
        int itemIndent = 2;
        int firstItemIdx = -1;
        int lastNonEmptyIdx = pgHeaderIdx;
        for (int i = pgHeaderIdx + 1; i < pgEndIdx; i++)
        {
            string l = lines[i];
            string trimmed = l.TrimStart();
            if (!string.IsNullOrWhiteSpace(trimmed))
                lastNonEmptyIdx = i;

            if (trimmed.StartsWith('-'))
            {
                if (firstItemIdx < 0)
                {
                    firstItemIdx = i;
                    itemIndent = l.Length - trimmed.Length;
                }
            }
        }

        var existingNames = ParseProxyGroupNames(lines.Skip(pgHeaderIdx + 1).Take(pgEndIdx - pgHeaderIdx - 1).ToList());
        if (existingNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
            return (false, $"同名のプロキシグループ '{name}' が既に存在します。");

        var block = BuildProxyGroupYamlLines(draft, itemIndent);
        int insertIdx = addToTop
            ? (firstItemIdx >= 0 ? firstItemIdx : pgHeaderIdx + 1)
            : lastNonEmptyIdx + 1;

        lines.InsertRange(insertIdx, block);
        return await WriteAndHotReloadWithRollbackAsync(host, remotePath, content, string.Join(lineEnding, lines), ct);
    }

    private static List<string> BuildProxyGroupYamlLines(ProxyGroupDraft d, int itemIndent)
    {
        static string QuoteScalar(string value)
        {
            string escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return $"\"{escaped}\"";
        }

        string ind = new(' ', Math.Max(0, itemIndent));
        string sub = $"{ind}  ";
        string listSub = $"{sub}  ";

        var result = new List<string>
        {
            $"{ind}- name: {QuoteScalar(d.Name.Trim())}",
            $"{sub}type: {d.Type.Trim()}"
        };

        if (d.Proxies.Count > 0)
        {
            result.Add($"{sub}proxies:");
            foreach (string p in d.Proxies)
            {
                string t = p.Trim();
                if (!string.IsNullOrEmpty(t))
                    result.Add($"{listSub}- {QuoteScalar(t)}");
            }
        }

        if (d.UseProviders.Count > 0)
        {
            result.Add($"{sub}use:");
            foreach (string u in d.UseProviders)
            {
                string t = u.Trim();
                if (!string.IsNullOrEmpty(t))
                    result.Add($"{listSub}- {QuoteScalar(t)}");
            }
        }

        if (d.IncludeAll) result.Add($"{sub}include-all: true");
        if (d.IncludeAllProxies) result.Add($"{sub}include-all-proxies: true");
        if (d.IncludeAllProviders) result.Add($"{sub}include-all-providers: true");
        if (!string.IsNullOrWhiteSpace(d.Filter)) result.Add($"{sub}filter: {QuoteScalar(d.Filter.Trim())}");
        if (!string.IsNullOrWhiteSpace(d.ExcludeFilter)) result.Add($"{sub}exclude-filter: {QuoteScalar(d.ExcludeFilter.Trim())}");
        if (!string.IsNullOrWhiteSpace(d.ExcludeType)) result.Add($"{sub}exclude-type: {QuoteScalar(d.ExcludeType.Trim())}");

        if (!string.IsNullOrWhiteSpace(d.Url)) result.Add($"{sub}url: {QuoteScalar(d.Url.Trim())}");
        if (d.Interval is > 0) result.Add($"{sub}interval: {d.Interval.Value}");
        if (d.Timeout is > 0) result.Add($"{sub}timeout: {d.Timeout.Value}");
        if (d.Tolerance is >= 0) result.Add($"{sub}tolerance: {d.Tolerance.Value}");
        if (d.MaxFailedTimes is > 0) result.Add($"{sub}max-failed-times: {d.MaxFailedTimes.Value}");
        if (!string.IsNullOrWhiteSpace(d.ExpectedStatus)) result.Add($"{sub}expected-status: {QuoteScalar(d.ExpectedStatus.Trim())}");
        if (d.Lazy.HasValue) result.Add($"{sub}lazy: {(d.Lazy.Value ? "true" : "false")}");

        if (!string.IsNullOrWhiteSpace(d.Strategy)) result.Add($"{sub}strategy: {d.Strategy.Trim()}");
        if (d.UseLightGbm.HasValue) result.Add($"{sub}uselightgbm: {(d.UseLightGbm.Value ? "true" : "false")}");
        if (d.CollectData.HasValue) result.Add($"{sub}collectdata: {(d.CollectData.Value ? "true" : "false")}");
        if (!string.IsNullOrWhiteSpace(d.PolicyPriority)) result.Add($"{sub}policy-priority: {QuoteScalar(d.PolicyPriority.Trim())}");

        if (!string.IsNullOrWhiteSpace(d.Icon)) result.Add($"{sub}icon: {QuoteScalar(d.Icon.Trim())}");
        if (d.Hidden) result.Add($"{sub}hidden: true");
        if (d.DisableUdp) result.Add($"{sub}disable-udp: true");
        if (!string.IsNullOrWhiteSpace(d.InterfaceName)) result.Add($"{sub}interface-name: {QuoteScalar(d.InterfaceName.Trim())}");
        if (d.RoutingMark is > 0) result.Add($"{sub}routing-mark: {d.RoutingMark.Value}");

        return result;
    }

    /// <summary>
    /// 並び替え後のルール一覧を元 YAML（yaml_bak）の rules: セクションへ書き戻し、MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> SaveReorderedRulesToBakYamlAsync(
        string routerApiUrl,
        IReadOnlyList<(string SectionName, string RawRuleLine)> orderedRules,
        CancellationToken ct = default)
    {
        if (orderedRules.Count == 0)
            return (false, "保存対象のルールがありません。");

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        int rulesHeaderIdx = lines.FindIndex(l => l.TrimEnd() == "rules:");
        if (rulesHeaderIdx < 0)
            return (false, "YAML 内に rules: セクションが見つかりませんでした。");

        int rulesEndIdx = lines.Count;
        for (int i = rulesHeaderIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('-'))
            {
                rulesEndIdx = i;
                break;
            }
        }

        var newRuleLines = new List<string>(orderedRules.Count + 16);
        string? prevSection = null;
        foreach (var (sectionName, rawRuleLine) in orderedRules)
        {
            if (!string.IsNullOrWhiteSpace(sectionName) && !string.Equals(sectionName, prevSection, StringComparison.Ordinal))
            {
                newRuleLines.Add($"  # {sectionName}");
                prevSection = sectionName;
            }
            newRuleLines.Add(rawRuleLine);
        }

        lines.RemoveRange(rulesHeaderIdx + 1, rulesEndIdx - (rulesHeaderIdx + 1));
        lines.InsertRange(rulesHeaderIdx + 1, newRuleLines);

        await WriteRemoteTextFileAsync(host, remotePath, string.Join(lineEnding, lines), ct);
        return await HotReloadMc3ConfigAsync(host, remotePath, ct);
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rules: セクション内の指定インデックス（0始まり）のルール行を書き換え、MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> UpdateRuleLineInBakYamlAsync(
        string routerApiUrl,
        int ruleZeroBasedIndex,
        string newRuleText,
        CancellationToken ct = default)
    {
        if (ruleZeroBasedIndex < 0)
            return (false, "無効なルール位置です。");

        string normalizedRule = newRuleText.Trim();
        if (string.IsNullOrWhiteSpace(normalizedRule))
            return (false, "ルールが空です。");
        if (!normalizedRule.StartsWith('-'))
            normalizedRule = $"- {normalizedRule}";

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        int rulesHeaderIdx = lines.FindIndex(l => l.TrimEnd() == "rules:");
        if (rulesHeaderIdx < 0)
            return (false, "YAML 内に rules: セクションが見つかりませんでした。");

        int rulesEndIdx = lines.Count;
        for (int i = rulesHeaderIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('-'))
            {
                rulesEndIdx = i;
                break;
            }
        }

        int ruleCounter = 0;
        int targetLineIdx = -1;
        for (int i = rulesHeaderIdx + 1; i < rulesEndIdx; i++)
        {
            if (lines[i].TrimStart().StartsWith('-'))
            {
                if (ruleCounter == ruleZeroBasedIndex)
                {
                    targetLineIdx = i;
                    break;
                }
                ruleCounter++;
            }
        }

        if (targetLineIdx < 0)
            return (false, "対象のルール行が YAML 内に見つかりませんでした。");

        string origLine = lines[targetLineIdx];
        int indentLen = 0;
        while (indentLen < origLine.Length && char.IsWhiteSpace(origLine[indentLen]))
            indentLen++;
        lines[targetLineIdx] = $"{origLine[..indentLen]}{normalizedRule}";

        await WriteRemoteTextFileAsync(host, remotePath, string.Join(lineEnding, lines), ct);
        return await HotReloadMc3ConfigAsync(host, remotePath, ct);
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rule-providers: セクションから指定プロバイダの url を読み取る。
    /// </summary>
    public async Task<string?> ReadRuleProviderUrlFromBakYamlAsync(
        string routerApiUrl,
        string providerName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerName) || !HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl))
            return null;

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return null;

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None);
        return TryExtractRuleProviderUrl(lines, providerName);
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rule-providers: セクション内の指定プロバイダの url を書き換え、MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> UpdateRuleProviderUrlInBakYamlAsync(
        string routerApiUrl,
        string providerName,
        string newUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return (false, "ルールセット名が空です。");

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        if (!TryUpdateRuleProviderUrlInLines(lines, providerName, newUrl.Trim(), out string? error))
            return (false, error ?? "対象の rule-providers 項目が見つかりませんでした。");

        await WriteRemoteTextFileAsync(host, remotePath, string.Join(lineEnding, lines), ct);
        return await HotReloadMc3ConfigAsync(host, remotePath, ct);
    }

    private static (int StartIdx, int EndIdx, int ProviderIndent) FindRuleProviderBlock(IReadOnlyList<string> lines, string providerName)
    {
        int sectionIdx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].TrimEnd() == "rule-providers:")
            {
                sectionIdx = i;
                break;
            }
        }
        if (sectionIdx < 0) return (-1, -1, 0);

        int sectionEnd = lines.Count;
        for (int i = sectionIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#'))
            {
                sectionEnd = i;
                break;
            }
        }

        int targetIdx = -1;
        int targetIndent = 0;
        for (int i = sectionIdx + 1; i < sectionEnd; i++)
        {
            string l = lines[i];
            string trimmed = l.TrimStart();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

            int indent = l.Length - trimmed.Length;
            int colonIdx = trimmed.IndexOf(':');
            if (colonIdx <= 0) continue;

            string key = trimmed[..colonIdx].Trim().Trim('"', '\'');
            if (string.Equals(key, providerName, StringComparison.OrdinalIgnoreCase))
            {
                targetIdx = i;
                targetIndent = indent;
                break;
            }
        }

        if (targetIdx < 0) return (-1, -1, 0);

        int blockEnd = sectionEnd;
        for (int i = targetIdx + 1; i < sectionEnd; i++)
        {
            string l = lines[i];
            string trimmed = l.TrimStart();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

            int indent = l.Length - trimmed.Length;
            if (indent <= targetIndent)
            {
                blockEnd = i;
                break;
            }
        }

        return (targetIdx, blockEnd, targetIndent);
    }

    private static string? TryExtractRuleProviderUrl(IReadOnlyList<string> lines, string providerName)
    {
        var (startIdx, endIdx, _) = FindRuleProviderBlock(lines, providerName);
        if (startIdx < 0) return null;

        // 1 行フロースタイル: ProviderName: { ..., url: "...", ... }
        string headerLine = lines[startIdx];
        int braceStart = headerLine.IndexOf('{');
        if (braceStart >= 0)
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                headerLine[braceStart..],
                @"(?:^|[\{,\s])url\s*:\s*(?:""([^""]*)""|'([^']*)'|([^,\}\s]+))",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string val = m.Groups[1].Success ? m.Groups[1].Value
                    : m.Groups[2].Success ? m.Groups[2].Value
                    : m.Groups[3].Value;
                return val.Trim();
            }
            return "";
        }

        // 複数行ブロック形式
        for (int i = startIdx + 1; i < endIdx; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('#') || string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed.StartsWith("url:", StringComparison.OrdinalIgnoreCase))
            {
                string rawVal = trimmed[4..].Trim();
                int commentIdx = rawVal.IndexOf(" #", StringComparison.Ordinal);
                if (commentIdx >= 0 && !rawVal.StartsWith('"') && !rawVal.StartsWith('\''))
                    rawVal = rawVal[..commentIdx].Trim();
                return rawVal.Trim('"', '\'');
            }
        }

        return "";
    }

    private static bool TryUpdateRuleProviderUrlInLines(List<string> lines, string providerName, string newUrl, out string? error)
    {
        error = null;
        var (startIdx, endIdx, providerIndent) = FindRuleProviderBlock(lines, providerName);
        if (startIdx < 0)
        {
            error = $"YAML の rule-providers 内に '{providerName}' が見つかりませんでした。";
            return false;
        }

        string quotedUrl = $"\"{newUrl.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

        // 1 行フロースタイル: ProviderName: { ..., url: "...", ... }
        string headerLine = lines[startIdx];
        int braceStart = headerLine.IndexOf('{');
        if (braceStart >= 0)
        {
            int braceEnd = headerLine.LastIndexOf('}');
            if (braceEnd <= braceStart)
            {
                error = "rule-providers 行の構文を解析できませんでした。";
                return false;
            }

            string inside = headerLine[(braceStart + 1)..braceEnd];
            var rx = new System.Text.RegularExpressions.Regex(
                @"(?<prefix>^|[,\s])url\s*:\s*(?:""[^""]*""|'[^']*'|[^,\}\s]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            string updatedInside = rx.IsMatch(inside)
                ? rx.Replace(inside, m => $"{m.Groups["prefix"].Value}url: {quotedUrl}", 1)
                : (string.IsNullOrWhiteSpace(inside) ? $"url: {quotedUrl}" : $"{inside.TrimEnd()}, url: {quotedUrl}");

            lines[startIdx] = $"{headerLine[..(braceStart + 1)]}{updatedInside}{headerLine[braceEnd..]}";
            return true;
        }

        // 複数行ブロック形式
        int childIndent = providerIndent + 2;
        for (int i = startIdx + 1; i < endIdx; i++)
        {
            string l = lines[i];
            string trimmed = l.TrimStart();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
            childIndent = l.Length - trimmed.Length;
            if (trimmed.StartsWith("url:", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{new string(' ', childIndent)}url: {quotedUrl}";
                return true;
            }
        }

        // 既存の url: 行が無い場合はプロバイダ直下に挿入
        lines.Insert(startIdx + 1, $"{new string(' ', childIndent)}url: {quotedUrl}");
        return true;
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rule-providers: セクションから全プロバイダの url マップを 1 回の SSH で読み取る。
    /// </summary>
    public async Task<Dictionary<string, string>> ReadAllRuleProviderUrlsFromBakYamlAsync(
        string routerApiUrl,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl))
            return result;

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return result;

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None);

        int sectionIdx = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimEnd() == "rule-providers:")
            {
                sectionIdx = i;
                break;
            }
        }
        if (sectionIdx < 0) return result;

        int sectionEnd = lines.Length;
        for (int i = sectionIdx + 1; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#'))
            {
                sectionEnd = i;
                break;
            }
        }

        int providerIndent = -1;
        for (int i = sectionIdx + 1; i < sectionEnd; i++)
        {
            string l = lines[i];
            string trimmed = l.TrimStart();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
            int indent = l.Length - trimmed.Length;
            if (providerIndent < 0) providerIndent = indent;
            if (indent != providerIndent) continue;

            int colonIdx = trimmed.IndexOf(':');
            if (colonIdx <= 0) continue;
            string name = trimmed[..colonIdx].Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(name)) continue;

            string? url = TryExtractRuleProviderUrl(lines, name);
            if (!string.IsNullOrWhiteSpace(url))
                result[name] = url;
        }

        return result;
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rule-providers: セクション内の指定プロバイダ群を .mrs 用（format: mrs, path: *.mrs 等）へ一括書き換えし、
    /// 必要に応じて MC3 Hot Reload を実行する。
    /// </summary>
    public async Task<(bool Success, int UpdatedCount, string Message)> ConvertRuleProvidersToMrsInBakYamlAsync(
        string routerApiUrl,
        IReadOnlyList<(string ProviderName, string Behavior, string? FallbackRelativePath)> targets,
        bool triggerHotReload = true,
        CancellationToken ct = default)
    {
        if (targets.Count == 0)
            return (true, 0, "対象なし");

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, 0, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        int updated = 0;
        string? lastErr = null;
        foreach (var (providerName, behavior, fallbackRelPath) in targets)
        {
            if (TryConvertRuleProviderToMrsInLines(lines, providerName, behavior, fallbackRelPath, out string? err))
                updated++;
            else if (!string.IsNullOrEmpty(err))
                lastErr = err;
        }

        if (updated == 0)
            return (false, 0, lastErr ?? "YAML の rule-providers に対象が見つかりませんでした。");

        await WriteRemoteTextFileAsync(host, remotePath, string.Join(lineEnding, lines), ct);
        if (!triggerHotReload)
            return (true, updated, "OK");

        var (ok, msg) = await HotReloadMc3ConfigAsync(host, remotePath, ct);
        return (ok, updated, msg);
    }

    private static bool TryConvertRuleProviderToMrsInLines(
        List<string> lines,
        string providerName,
        string behavior,
        string? fallbackRelativePath,
        out string? error)
    {
        error = null;
        var (startIdx, endIdx, providerIndent) = FindRuleProviderBlock(lines, providerName);
        if (startIdx < 0)
        {
            error = $"YAML の rule-providers 内に '{providerName}' が見つかりませんでした。";
            return false;
        }

        // URL が .mrs 以外（.list / .yaml 等）の場合は、Mihomo の HTTP 再取得で .mrs が破壊されるのを防ぐため type: file に切り替える（url 自体は保持）
        string? existingUrl = TryExtractRuleProviderUrl(lines, providerName);
        bool switchToFileType = !string.IsNullOrWhiteSpace(existingUrl)
                                && !existingUrl.Trim().EndsWith(".mrs", StringComparison.OrdinalIgnoreCase);

        string headerLine = lines[startIdx];
        int braceStart = headerLine.IndexOf('{');
        if (braceStart >= 0)
        {
            int braceEnd = headerLine.LastIndexOf('}');
            if (braceEnd <= braceStart)
            {
                error = "rule-providers 行の構文を解析できませんでした。";
                return false;
            }

            string inside = headerLine[(braceStart + 1)..braceEnd];

            static string UpsertFlowField(string src, string key, string newValue)
            {
                var rx = new System.Text.RegularExpressions.Regex(
                    $@"(?<prefix>^|[,\s]){System.Text.RegularExpressions.Regex.Escape(key)}\s*:\s*(?:""[^""]*""|'[^']*'|[^,\}}\s]+)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (rx.IsMatch(src))
                    return rx.Replace(src, m => $"{m.Groups["prefix"].Value}{key}: {newValue}", 1);
                return string.IsNullOrWhiteSpace(src) ? $"{key}: {newValue}" : $"{src.TrimEnd()}, {key}: {newValue}";
            }

            // path の拡張子を .mrs へ変換
            var pathRx = new System.Text.RegularExpressions.Regex(
                @"(?<prefix>^|[,\s])path\s*:\s*(?<quote>[""']?)(?<val>[^""',\}\s]+)\k<quote>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (pathRx.IsMatch(inside))
            {
                inside = pathRx.Replace(inside, m =>
                {
                    string q = m.Groups["quote"].Value;
                    string mrsPath = MrsConverterService.ChangePathToMrs(m.Groups["val"].Value);
                    return $"{m.Groups["prefix"].Value}path: {q}{mrsPath}{q}";
                }, 1);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackRelativePath))
            {
                string mrsPath = MrsConverterService.ChangePathToMrs(fallbackRelativePath);
                inside = UpsertFlowField(inside, "path", mrsPath);
            }

            inside = UpsertFlowField(inside, "format", "mrs");
            if (string.Equals(behavior, "domain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(behavior, "ipcidr", StringComparison.OrdinalIgnoreCase))
                inside = UpsertFlowField(inside, "behavior", behavior.ToLowerInvariant());
            if (switchToFileType)
                inside = UpsertFlowField(inside, "type", "file");

            lines[startIdx] = $"{headerLine[..(braceStart + 1)]}{inside}{headerLine[braceEnd..]}";
            return true;
        }

        // 複数行ブロック形式
        int childIndent = providerIndent + 2;
        bool hasFormat = false;
        bool hasPath = false;
        bool hasType = false;
        bool hasBehavior = false;

        for (int i = startIdx + 1; i < endIdx; i++)
        {
            string l = lines[i];
            string trimmed = l.TrimStart();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
            childIndent = l.Length - trimmed.Length;
            string indentStr = new(' ', childIndent);

            if (trimmed.StartsWith("format:", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{indentStr}format: mrs";
                hasFormat = true;
            }
            else if (trimmed.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
            {
                string rawVal = trimmed[5..].Trim();
                string quote = "";
                if (rawVal.Length >= 2 && ((rawVal[0] == '"' && rawVal[^1] == '"') || (rawVal[0] == '\'' && rawVal[^1] == '\'')))
                {
                    quote = rawVal[0].ToString();
                    rawVal = rawVal[1..^1];
                }
                string mrsPath = MrsConverterService.ChangePathToMrs(rawVal);
                lines[i] = $"{indentStr}path: {quote}{mrsPath}{quote}";
                hasPath = true;
            }
            else if (trimmed.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
            {
                if (switchToFileType)
                    lines[i] = $"{indentStr}type: file";
                hasType = true;
            }
            else if (trimmed.StartsWith("behavior:", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(behavior, "domain", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(behavior, "ipcidr", StringComparison.OrdinalIgnoreCase))
                    lines[i] = $"{indentStr}behavior: {behavior.ToLowerInvariant()}";
                hasBehavior = true;
            }
        }

        string insIndent = new(' ', childIndent);
        int insertAt = startIdx + 1;
        if (switchToFileType && !hasType)
            lines.Insert(insertAt++, $"{insIndent}type: file");
        if (!hasBehavior && (string.Equals(behavior, "domain", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(behavior, "ipcidr", StringComparison.OrdinalIgnoreCase)))
            lines.Insert(insertAt++, $"{insIndent}behavior: {behavior.ToLowerInvariant()}");
        if (!hasFormat)
            lines.Insert(insertAt++, $"{insIndent}format: mrs");
        if (!hasPath && !string.IsNullOrWhiteSpace(fallbackRelativePath))
            lines.Insert(insertAt, $"{insIndent}path: {MrsConverterService.ChangePathToMrs(fallbackRelativePath)}");

        return true;
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rule-providers: セクション内の指定プロバイダを text(.list) または yaml(.yaml) 用へ書き換え、MC3 Hot Reload で反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> ConvertRuleProviderFromMrsInBakYamlAsync(
        string routerApiUrl,
        string providerName,
        string targetBehavior,
        string targetFormat,
        string targetExtensionWithDot,
        string? fallbackRelativePath,
        CancellationToken ct = default)
    {
        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        var (startIdx, endIdx, providerIndent) = FindRuleProviderBlock(lines, providerName);
        if (startIdx < 0)
            return (false, $"YAML の rule-providers 内に '{providerName}' が見つかりませんでした。");

        string normBehavior = targetBehavior.Trim().ToLowerInvariant();
        string normFormat = targetFormat.Trim().ToLowerInvariant();

        // URL が .mrs を指している場合、HTTP のままだと次回更新で .mrs バイナリがテキストパスへ上書きされるため type: file に切り替える
        string? existingUrl = TryExtractRuleProviderUrl(lines, providerName);
        bool switchToFileType = !string.IsNullOrWhiteSpace(existingUrl)
                                && existingUrl.Trim().EndsWith(".mrs", StringComparison.OrdinalIgnoreCase);

        string headerLine = lines[startIdx];
        int braceStart = headerLine.IndexOf('{');
        if (braceStart >= 0)
        {
            int braceEnd = headerLine.LastIndexOf('}');
            if (braceEnd <= braceStart)
                return (false, "rule-providers 行の構文を解析できませんでした。");

            string inside = headerLine[(braceStart + 1)..braceEnd];

            static string UpsertFlow(string src, string key, string newValue)
            {
                var rx = new Regex(
                    $@"(?<prefix>^|[,\s]){Regex.Escape(key)}\s*:\s*(?:""[^""]*""|'[^']*'|[^,\}}\s]+)",
                    RegexOptions.IgnoreCase);
                if (rx.IsMatch(src))
                    return rx.Replace(src, m => $"{m.Groups["prefix"].Value}{key}: {newValue}", 1);
                return string.IsNullOrWhiteSpace(src) ? $"{key}: {newValue}" : $"{src.TrimEnd()}, {key}: {newValue}";
            }

            var pathRx = new Regex(
                @"(?<prefix>^|[,\s])path\s*:\s*(?<quote>[""']?)(?<val>[^""',\}\s]+)\k<quote>",
                RegexOptions.IgnoreCase);
            if (pathRx.IsMatch(inside))
            {
                inside = pathRx.Replace(inside, m =>
                {
                    string q = m.Groups["quote"].Value;
                    string newPath = MrsConverterService.ChangePathExtension(m.Groups["val"].Value, targetExtensionWithDot);
                    return $"{m.Groups["prefix"].Value}path: {q}{newPath}{q}";
                }, 1);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackRelativePath))
            {
                inside = UpsertFlow(inside, "path", MrsConverterService.ChangePathExtension(fallbackRelativePath, targetExtensionWithDot));
            }

            inside = UpsertFlow(inside, "format", normFormat);
            inside = UpsertFlow(inside, "behavior", normBehavior);
            if (switchToFileType)
                inside = UpsertFlow(inside, "type", "file");

            lines[startIdx] = $"{headerLine[..(braceStart + 1)]}{inside}{headerLine[braceEnd..]}";
        }
        else
        {
            int childIndent = providerIndent + 2;
            bool hasFormat = false;
            bool hasPath = false;
            bool hasType = false;
            bool hasBehavior = false;

            for (int i = startIdx + 1; i < endIdx; i++)
            {
                string l = lines[i];
                string trimmed = l.TrimStart();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
                childIndent = l.Length - trimmed.Length;
                string indentStr = new(' ', childIndent);

                if (trimmed.StartsWith("format:", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = $"{indentStr}format: {normFormat}";
                    hasFormat = true;
                }
                else if (trimmed.StartsWith("behavior:", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = $"{indentStr}behavior: {normBehavior}";
                    hasBehavior = true;
                }
                else if (trimmed.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
                {
                    string rawVal = trimmed[5..].Trim();
                    string quote = "";
                    if (rawVal.Length >= 2 && ((rawVal[0] == '"' && rawVal[^1] == '"') || (rawVal[0] == '\'' && rawVal[^1] == '\'')))
                    {
                        quote = rawVal[0].ToString();
                        rawVal = rawVal[1..^1];
                    }
                    string newPath = MrsConverterService.ChangePathExtension(rawVal, targetExtensionWithDot);
                    lines[i] = $"{indentStr}path: {quote}{newPath}{quote}";
                    hasPath = true;
                }
                else if (trimmed.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
                {
                    if (switchToFileType)
                        lines[i] = $"{indentStr}type: file";
                    hasType = true;
                }
            }

            string insIndent = new(' ', childIndent);
            int insertAt = startIdx + 1;
            if (switchToFileType && !hasType)
                lines.Insert(insertAt++, $"{insIndent}type: file");
            if (!hasBehavior)
                lines.Insert(insertAt++, $"{insIndent}behavior: {normBehavior}");
            if (!hasFormat)
                lines.Insert(insertAt++, $"{insIndent}format: {normFormat}");
            if (!hasPath && !string.IsNullOrWhiteSpace(fallbackRelativePath))
                lines.Insert(insertAt, $"{insIndent}path: {MrsConverterService.ChangePathExtension(fallbackRelativePath, targetExtensionWithDot)}");
        }

        return await WriteAndHotReloadWithRollbackAsync(host, remotePath, content, string.Join(lineEnding, lines), ct);
    }

    /// <summary>
    /// 元 YAML（yaml_bak）の rules: セクションから指定インデックス群（0始まり）のルール行を削除し、MC3 Hot Reload で即時反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> DeleteRuleLinesInBakYamlAsync(
        string routerApiUrl,
        IReadOnlySet<int> zeroBasedIndices,
        CancellationToken ct = default)
    {
        if (zeroBasedIndices.Count == 0)
            return (false, "削除対象のルールがありません。");

        string? remotePath = await ResolveActiveBakYamlPathAsync(routerApiUrl, ct);
        if (string.IsNullOrEmpty(remotePath))
            return (false, "対象の YAML ファイルが見つかりませんでした。");

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
        string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

        int rulesHeaderIdx = lines.FindIndex(l => l.TrimEnd() == "rules:");
        if (rulesHeaderIdx < 0)
            return (false, "YAML 内に rules: セクションが見つかりませんでした。");

        int rulesEndIdx = lines.Count;
        for (int i = rulesHeaderIdx + 1; i < lines.Count; i++)
        {
            string l = lines[i];
            if (l.Length > 0 && !char.IsWhiteSpace(l[0]) && !l.TrimStart().StartsWith('#') && !l.TrimStart().StartsWith('-'))
            {
                rulesEndIdx = i;
                break;
            }
        }

        int ruleCounter = 0;
        var indicesToRemove = new List<int>(zeroBasedIndices.Count);
        for (int i = rulesHeaderIdx + 1; i < rulesEndIdx; i++)
        {
            if (lines[i].TrimStart().StartsWith('-'))
            {
                if (zeroBasedIndices.Contains(ruleCounter))
                    indicesToRemove.Add(i);
                ruleCounter++;
            }
        }

        if (indicesToRemove.Count == 0)
            return (false, "削除対象のルール行が YAML 内に見つかりませんでした。");

        for (int i = indicesToRemove.Count - 1; i >= 0; i--)
            lines.RemoveAt(indicesToRemove[i]);

        await WriteRemoteTextFileAsync(host, remotePath, string.Join(lineEnding, lines), ct);
        return await HotReloadMc3ConfigAsync(host, remotePath, ct);
    }

    private static string? TryExtractSectionTitle(string trimmedLine)
    {
        if (!trimmedLine.StartsWith('#'))
            return null;

        string afterHash = trimmedLine.TrimStart('#').Trim();
        // コメントアウトされたルール行（例: # - DOMAIN-SUFFIX,...）は見出しとして扱わない
        if (afterHash.StartsWith("- ", StringComparison.Ordinal) || afterHash.StartsWith("-\t", StringComparison.Ordinal))
            return null;

        string cleaned = afterHash.Trim('=', '-', '*', ' ', '\t');
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    /// <summary>
    /// 稼働中の YAML（yaml_use）および対応する元 YAML（yaml_bak）の両方で、
    /// rule-providers: と rules: 内の該当コメント見出しを「# {newTitle}」形式で更新する。
    /// </summary>
    public async Task<int> UpdateSectionCommentAsync(
        string routerApiUrl,
        string oldTitle,
        string newTitle,
        CancellationToken ct = default)
    {
        string normalizedNew = newTitle.Trim();
        if (string.IsNullOrWhiteSpace(oldTitle) || string.IsNullOrWhiteSpace(normalizedNew))
            return 0;

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string findScript = """
            PROC_LINE=$(ps w 2>/dev/null | awk '!/mc2checker_/ && !/awk/ && !/grep/ && /[b]in\/(clash|mihomo)/ { print; exit }')
            ACTIVE_YAML=$(printf '%s\n' "$PROC_LINE" | sed -n 's/.*-f[ \t]\+\([^ \t]\+\).*/\1/p')
            if [ -n "$ACTIVE_YAML" ]; then
              BASE=$(basename "$ACTIVE_YAML")
              [ -f "$ACTIVE_YAML" ] && echo "$ACTIVE_YAML"
              for cand in "/koolshare/mc3/yaml_use/$BASE" "/koolshare/mc3/yaml_bak/$BASE"; do
                if [ -f "$cand" ] && [ "$cand" != "$ACTIVE_YAML" ]; then echo "$cand"; fi
              done
            else
              for cand in /koolshare/mc3/yaml_use/*.yaml /koolshare/mc3/yaml_bak/*.yaml; do
                [ -f "$cand" ] && echo "$cand"
              done
            fi
            """;

        var (_, stdout, _) = await RunSshScriptAsync(host, findScript, ct);
        var targetFiles = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (targetFiles.Count == 0)
            throw new InvalidOperationException("対象の YAML ファイルが見つかりませんでした。");

        string? oldPrefix = ExtractNumberPrefix(oldTitle);
        int updatedCount = 0;

        foreach (string remotePath in targetFiles)
        {
            string content = await ReadRemoteTextFileAsync(host, remotePath, ct);
            string lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = content.Split(["\r\n", "\n"], StringSplitOptions.None);

            string currentTopSection = "";
            bool modified = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();

                if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !trimmed.StartsWith('#') && !trimmed.StartsWith('-'))
                {
                    int colon = line.IndexOf(':');
                    currentTopSection = colon > 0 ? line[..colon].Trim() : "";
                    continue;
                }

                if (currentTopSection is not ("rule-providers" or "rules"))
                    continue;

                if (!trimmed.StartsWith('#'))
                    continue;

                string? cleaned = TryExtractSectionTitle(trimmed);
                if (cleaned is null)
                    continue;

                bool isMatch = string.Equals(cleaned, oldTitle.Trim(), StringComparison.OrdinalIgnoreCase);
                if (!isMatch && oldPrefix is not null)
                {
                    string? candPrefix = ExtractNumberPrefix(cleaned);
                    if (string.Equals(candPrefix, oldPrefix, StringComparison.Ordinal))
                        isMatch = true;
                }

                if (isMatch)
                {
                    int indentLen = 0;
                    while (indentLen < line.Length && char.IsWhiteSpace(line[indentLen]))
                        indentLen++;
                    string indent = line[..indentLen];
                    string replacement = $"{indent}# {normalizedNew}";
                    if (!string.Equals(line, replacement, StringComparison.Ordinal))
                    {
                        lines[i] = replacement;
                        modified = true;
                    }
                }
            }

            if (modified)
            {
                string updatedContent = string.Join(lineEnding, lines);
                await WriteRemoteTextFileAsync(host, remotePath, updatedContent, ct);
                updatedCount++;
            }
        }

        return updatedCount;
    }

    private static string? ExtractNumberPrefix(string text)
    {
        string s = text.Trim();
        int i = 0;
        while (i < s.Length && char.IsDigit(s[i])) i++;
        if (i == 0 || i >= s.Length || s[i] != '.') return null;
        return s[..(i + 1)];
    }

    /// <summary>
    /// MC3 の公式 Hot Reload（mc3_clash_config.sh _ reload_hot）を実行し、
    /// yaml_bak から yaml_use を再生成して再起動なしで Mihomo へ反映する。
    /// </summary>
    public async Task<(bool Success, string Message)> HotReloadMc3ConfigAsync(
        string host,
        string remoteYamlPath,
        CancellationToken ct = default)
    {
        string profileName = Path.GetFileNameWithoutExtension(remoteYamlPath);
        string escapedProfile = EscapeShellSingleQuote(profileName);
        string script =
            "if [ -x /koolshare/scripts/mc3_clash_config.sh ]; then " +
                $"OUT=$(MC3_HOT_PROFILE='{escapedProfile}' sh /koolshare/scripts/mc3_clash_config.sh _ reload_hot 2>&1); RC=$?; " +
                "printf '%s\\n' \"$OUT\"; " +
                "if [ $RC -ne 0 ] || printf '%s\\n' \"$OUT\" | grep -q '^HOTERR:'; then " +
                    "if [ -f /tmp/upload/mc3_log.txt ]; then " +
                        "DETAIL=$(tail -n 6 /tmp/upload/mc3_log.txt | tr '\\n' ' ' | sed 's/  */ /g'); " +
                        "if [ -n \"$DETAIL\" ]; then printf 'HOTDETAIL:%s\\n' \"$DETAIL\"; fi; " +
                    "fi; " +
                "fi; " +
                "exit $RC; " +
            "else echo 'HOTOK:unsupported'; fi";

        var (exitCode, stdout, stderr) = await RunSshScriptAsync(host, script, ct);
        var outLines = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .ToList();
        string output = outLines
            .LastOrDefault(s => s.StartsWith("HOTOK:", StringComparison.Ordinal) || s.StartsWith("HOTERR:", StringComparison.Ordinal))
            ?? stdout.Trim();
        string? detail = outLines
            .LastOrDefault(s => s.StartsWith("HOTDETAIL:", StringComparison.Ordinal));

        if (exitCode != 0 || output.StartsWith("HOTERR:", StringComparison.Ordinal))
        {
            string err = output.StartsWith("HOTERR:", StringComparison.Ordinal)
                ? output["HOTERR:".Length..].Trim()
                : (string.IsNullOrWhiteSpace(stderr) ? $"Hot reload failed ({exitCode})" : stderr.Trim());
            if (!string.IsNullOrWhiteSpace(detail))
            {
                string dText = detail["HOTDETAIL:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(dText))
                    err = $"{err} | {dText}";
            }
            return (false, err);
        }

        return (true, output);
    }

    public async Task RestartMagicCatling2Async(
        string routerApiUrl,
        Action<string>? onLogLine = null,
        CancellationToken ct = default)
    {
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string script =
            "if [ -x /koolshare/scripts/mc3_clash_config.sh ]; then " +
                "LOG_FILE=/tmp/upload/mc3_log.txt; " +
                "mkdir -p /tmp/upload; " +
                ": > \"$LOG_FILE\"; " +
                "tail -n +1 -F \"$LOG_FILE\" 2>/dev/null & " +
                "TAIL_PID=$!; " +
                "trap 'kill \"$TAIL_PID\" 2>/dev/null || true' EXIT INT TERM; " +
                "sh /koolshare/scripts/mc3_clash_config.sh restart; " +
                "RC=$?; " +
                "sleep 1; " +
                "kill \"$TAIL_PID\" 2>/dev/null || true; " +
                "wait \"$TAIL_PID\" 2>/dev/null || true; " +
                "exit $RC; " +
            "elif [ -x /koolshare/scripts/mc2_config.sh ]; then sh /koolshare/scripts/mc2_config.sh restart; " +
            "elif [ -x /koolshare/scripts/merlinclash_config.sh ]; then sh /koolshare/scripts/merlinclash_config.sh restart; " +
            "else echo 'MC2/MC3 restart script not found' >&2; exit 1; fi";

        var (exitCode, _, stderr) = await RunSshScriptAsync(host, script, ct, onLogLine);
        if (exitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"SSH restart failed ({exitCode})" : stderr.Trim());
    }

    /// <summary>
    /// ルーター上の RAM (/tmp) にテスト／監視専用の独立 Mihomo インスタンスを起動する。
    /// 本番 MC2/MC3 の実行バイナリパスと routing-mark を自動検出し、透明プロキシを完全バイパスして直接 WAN に接続させる。
    /// </summary>
    public static async Task<RemoteMihomoStartResult> StartRemoteMihomoAsync(
        string routerApiUrl,
        string remoteWorkDir,
        string configYamlTemplate,
        IReadOnlyDictionary<string, byte[]> extraFiles,
        CancellationToken ct = default)
    {
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        if (!HasSavedConfig())
            return new RemoteMihomoStartResult(false, host, "", "", 0, 0, LocalizationService.Instance.Get("Ssh_ConfigMissing"));

        string escapedWorkDir = EscapeShellSingleQuote(remoteWorkDir);
        string configB64 = Convert.ToBase64String(Utf8NoBom.GetBytes(configYamlTemplate));
        RouterEnvCache.TryGetValue(host, out var cachedEnv);

        var sb = new StringBuilder(4096);
        sb.AppendLine("set -e");
        sb.AppendLine($"WORKDIR='{escapedWorkDir}'");
        sb.AppendLine();

        if (cachedEnv is not null)
        {
            string escapedBin = EscapeShellSingleQuote(cachedEnv.BinaryPath);
            string escapedVer = EscapeShellSingleQuote(cachedEnv.VersionText);
            sb.AppendLine($"BIN='{escapedBin}'");
            sb.AppendLine($"MARK='{cachedEnv.RoutingMark}'");
            sb.AppendLine($"CACHED_VER='{escapedVer}'");
            sb.AppendLine("if [ ! -x \"$BIN\" ]; then BIN=''; MARK=''; CACHED_VER=''; fi");
        }
        else
        {
            sb.AppendLine("BIN=''; MARK=''; CACHED_VER=''");
        }

        sb.AppendLine("# 1. 稼働中の本番 MC2/MC3 (clash/mihomo) プロセスからバイナリパスと routing-mark を検出（キャッシュ有効時はスキップ）");
        sb.AppendLine("""
            if [ -z "$BIN" ]; then
              PROC_LINE=$(ps w 2>/dev/null | awk '!/mc2checker_/ && !/awk/ && !/grep/ && /(^|[ \/])(clash|mihomo)([ \t]|$)/ { print; exit }')
              BIN=$(printf '%s\n' "$PROC_LINE" | awk '{ for (i=1; i<=NF; i++) if ($i ~ /(^|\/)(clash|mihomo)$/) { print $i; exit } }')
              if [ -z "$BIN" ] || [ ! -x "$BIN" ]; then
                for cand in /koolshare/mc3/bin/clash /koolshare/mc3/bin/mihomo /koolshare/merlinclash/bin/clash /koolshare/merlinclash2/bin/clash /koolshare/bin/clash /koolshare/bin/mihomo; do
                  if [ -x "$cand" ]; then BIN="$cand"; break; fi
                done
              fi
              if [ -z "$BIN" ] || [ ! -x "$BIN" ]; then
                echo "MIHOMO_BIN_NOT_FOUND" >&2
                exit 10
              fi

              PROD_YAML=$(printf '%s\n' "$PROC_LINE" | sed -n 's/.*-f[ \t]\+\([^ \t]\+\).*/\1/p')
              if [ -n "$PROD_YAML" ] && [ -f "$PROD_YAML" ]; then
                MARK=$(awk '/^[ \t]*routing-mark[ \t]*:/ { sub(/^[^:]*:[ \t]*/, ""); sub(/[ \t#].*$/, ""); print; exit }' "$PROD_YAML" 2>/dev/null)
              fi
              if [ -z "$MARK" ]; then
                HEX_MARK=$(iptables -t mangle -S 2>/dev/null | awk '/_OUTPUT/ && /--mark/ && /-j RETURN/ { for (i=1; i<=NF; i++) if ($i == "--mark" && i+1<=NF) { print $(i+1); exit } }')
                if [ -n "$HEX_MARK" ]; then
                  HEX_MARK="${HEX_MARK%%/*}"
                  MARK=$(printf '%d' "$HEX_MARK" 2>/dev/null || true)
                fi
              fi
            fi
            case "$MARK" in
              ''|*[!0-9]*) MARK=256 ;;
            esac

            # 3. 既存の同用途インスタンスのみを停止（本番プロセスには絶対に触れない・不在なら待機ゼロ）
            PIDS=""
            if [ -f "$WORKDIR/mihomo.pid" ]; then
              OLD_PID=$(cat "$WORKDIR/mihomo.pid" 2>/dev/null || true)
              [ -n "$OLD_PID" ] && kill -0 "$OLD_PID" 2>/dev/null && PIDS="$OLD_PID"
            fi
            for p in $(ps w 2>/dev/null | awk -v wd="$WORKDIR" 'index($0, wd) > 0 && !/awk/ && !/sh -s/ { print $1 }'); do
              case " $PIDS " in *" $p "*) ;; *) PIDS="$PIDS $p" ;; esac
            done
            if [ -n "$PIDS" ]; then
              for p in $PIDS; do kill "$p" 2>/dev/null || true; done
              i=0
              while [ "$i" -lt 15 ]; do
                ALIVE=0
                for p in $PIDS; do kill -0 "$p" 2>/dev/null && ALIVE=1; done
                [ "$ALIVE" -eq 0 ] && break
                i=$((i + 1))
              done
              for p in $PIDS; do kill -9 "$p" 2>/dev/null || true; done
            fi

            mkdir -p "$WORKDIR"
            rm -f "$WORKDIR/mihomo.log" "$WORKDIR/mihomo.pid" "$WORKDIR"/sub_*.yaml
            """);

        // 4. サブスク YAML 等の補助ファイルを配置
        foreach (var kv in extraFiles)
        {
            string safeFileName = Path.GetFileName(kv.Key);
            string escapedName = EscapeShellSingleQuote(safeFileName);
            string fileB64 = Convert.ToBase64String(kv.Value);
            sb.AppendLine($"base64 -d <<'__MC2_EOF__' > \"$WORKDIR/{escapedName}\"");
            AppendBase64Wrapped(sb, fileB64);
            sb.AppendLine("__MC2_EOF__");
        }

        // 5. config.yaml を配置し routing-mark プレースホルダーを実機検出値で置換
        sb.AppendLine("base64 -d <<'__MC2_CFG_EOF__' > \"$WORKDIR/config.yaml.tpl\"");
        AppendBase64Wrapped(sb, configB64);
        sb.AppendLine("__MC2_CFG_EOF__");
        sb.AppendLine($"sed \"s/{RoutingMarkPlaceholder}/$MARK/g\" \"$WORKDIR/config.yaml.tpl\" > \"$WORKDIR/config.yaml\"");
        sb.AppendLine("rm -f \"$WORKDIR/config.yaml.tpl\"");

        sb.AppendLine("""
            # 6. ファイルディスクリプタ上限を引き上げてバックグラウンド起動（SSH を即終了させるため標準入出力を完全切離し）
            ulimit -n 65535 2>/dev/null || ulimit -n 16384 2>/dev/null || true
            if which nohup >/dev/null 2>&1; then
              nohup "$BIN" -d "$WORKDIR" -f "$WORKDIR/config.yaml" >"$WORKDIR/mihomo.log" 2>&1 </dev/null &
            else
              "$BIN" -d "$WORKDIR" -f "$WORKDIR/config.yaml" >"$WORKDIR/mihomo.log" 2>&1 </dev/null &
            fi
            NEW_PID=$!
            echo "$NEW_PID" > "$WORKDIR/mihomo.pid"

            VER="$CACHED_VER"
            [ -z "$VER" ] && VER=$("$BIN" -v 2>/dev/null | head -n 1 || true)
            echo "BIN=$BIN"
            echo "VER=$VER"
            echo "MARK=$MARK"
            echo "PID=$NEW_PID"
            """);

        try
        {
            var (exitCode, stdout, stderr) = await RunSshScriptAsync(host, sb.ToString(), ct).ConfigureAwait(false);
            if (exitCode != 0)
            {
                string err = string.IsNullOrWhiteSpace(stderr) ? $"SSH start failed (exit {exitCode})" : stderr.Trim();
                return new RemoteMihomoStartResult(false, host, "", "", 0, 0, err);
            }

            string binPath = "";
            string verText = "";
            int mark = 256;
            int pid = 0;

            foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("BIN=", StringComparison.Ordinal))
                    binPath = line[4..].Trim();
                else if (line.StartsWith("VER=", StringComparison.Ordinal))
                    verText = NormalizeMihomoVersionLine(line[4..].Trim());
                else if (line.StartsWith("MARK=", StringComparison.Ordinal) && int.TryParse(line[5..].Trim(), out int m))
                    mark = m;
                else if (line.StartsWith("PID=", StringComparison.Ordinal) && int.TryParse(line[4..].Trim(), out int p))
                    pid = p;
            }

            if (!string.IsNullOrWhiteSpace(binPath))
                RouterEnvCache[host] = new CachedRouterEnv(binPath, verText, mark);

            return new RemoteMihomoStartResult(true, host, binPath, verText, mark, pid, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RemoteMihomoStartResult(false, host, "", "", 0, 0, ex.Message);
        }
    }

    /// <summary>
    /// 稼働中のリモート Mihomo プロセスを停止せずに設定・サブスク YAML のみを差し替える（Hot Reload 用高速更新）。
    /// </summary>
    public static async Task<bool> UpdateRemoteMihomoFilesAsync(
        string routerApiUrl,
        string remoteWorkDir,
        string configYaml,
        IReadOnlyDictionary<string, byte[]> extraFiles,
        CancellationToken ct = default)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl)) return false;
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string escapedWorkDir = EscapeShellSingleQuote(remoteWorkDir);
        string configB64 = Convert.ToBase64String(Utf8NoBom.GetBytes(configYaml));

        var sb = new StringBuilder(4096);
        sb.AppendLine("set -e");
        sb.AppendLine($"WORKDIR='{escapedWorkDir}'");
        sb.AppendLine("[ -d \"$WORKDIR\" ] || exit 11");
        sb.AppendLine("rm -f \"$WORKDIR\"/sub_*.yaml");

        foreach (var kv in extraFiles)
        {
            string safeFileName = Path.GetFileName(kv.Key);
            string escapedName = EscapeShellSingleQuote(safeFileName);
            string fileB64 = Convert.ToBase64String(kv.Value);
            sb.AppendLine($"base64 -d <<'__MC2_EOF__' > \"$WORKDIR/{escapedName}\"");
            AppendBase64Wrapped(sb, fileB64);
            sb.AppendLine("__MC2_EOF__");
        }

        sb.AppendLine("base64 -d <<'__MC2_CFG_EOF__' > \"$WORKDIR/config.yaml.new\"");
        AppendBase64Wrapped(sb, configB64);
        sb.AppendLine("__MC2_CFG_EOF__");
        sb.AppendLine("mv -f \"$WORKDIR/config.yaml.new\" \"$WORKDIR/config.yaml\"");

        try
        {
            var (exitCode, _, _) = await RunSshScriptAsync(host, sb.ToString(), ct).ConfigureAwait(false);
            return exitCode == 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>ルーター上のテスト／監視専用 Mihomo インスタンスを停止し /tmp 作業領域を削除する</summary>
    public static async Task StopRemoteMihomoAsync(string routerApiUrl, string remoteWorkDir, CancellationToken ct = default)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl)) return;
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string script = BuildStopRemoteMihomoScript(remoteWorkDir);
        try
        {
            await RunSshScriptAsync(host, script, ct).ConfigureAwait(false);
        }
        catch
        {
            // 終了時のクリーンアップ失敗は無視
        }
    }

    /// <summary>アプリ終了時（同期 Dispose）にルーター上の専用 Mihomo を短時間タイムアウトで確実に停止する</summary>
    public static void StopRemoteMihomoSync(string routerApiUrl, string remoteWorkDir, int timeoutMs = 2500)
        => StopRemoteMihomoBatchSync(routerApiUrl, (string[])[remoteWorkDir], timeoutMs);

    /// <summary>複数作業ディレクトリの専用 Mihomo を 1 回の SSH 接続で一括停止・削除する（アプリ終了高速化用）</summary>
    public static void StopRemoteMihomoBatchSync(string routerApiUrl, IReadOnlyList<string> remoteWorkDirs, int timeoutMs = 2500)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl) || remoteWorkDirs.Count == 0) return;
        int waitMs = Math.Clamp(timeoutMs, 1000, 10000);
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        var sb = new StringBuilder(512);
        foreach (string wd in remoteWorkDirs)
        {
            if (string.IsNullOrWhiteSpace(wd)) continue;
            sb.AppendLine(BuildStopRemoteMihomoScript(wd));
        }
        if (sb.Length == 0) return;

        try
        {
            using var cts = new CancellationTokenSource(waitMs);
            // UI スレッドの SynchronizationContext によるデッドロックを防ぐため必ずスレッドプール上で実行・待機する
            Task.Run(() => RunSshScriptAsync(host, sb.ToString(), cts.Token))
                .Wait(waitMs + 300);
        }
        catch
        {
            // タイムアウトや接続断は無視
        }
    }

    public static async Task<string> ReadRemoteMihomoLogTailAsync(string routerApiUrl, string remoteWorkDir, int lines = 25, CancellationToken ct = default)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl)) return "";
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string escapedWorkDir = EscapeShellSingleQuote(remoteWorkDir);
        string script = $"[ -f '{escapedWorkDir}/mihomo.log' ] && tail -n {Math.Clamp(lines, 1, 200)} '{escapedWorkDir}/mihomo.log' || true";
        try
        {
            var (_, stdout, _) = await RunSshScriptAsync(host, script, ct).ConfigureAwait(false);
            return stdout.Trim();
        }
        catch
        {
            return "";
        }
    }

    private static string BuildStopRemoteMihomoScript(string remoteWorkDir)
    {
        string escapedWorkDir = EscapeShellSingleQuote(remoteWorkDir);
        return $$"""
            WORKDIR='{{escapedWorkDir}}'
            PIDS=""
            if [ -f "$WORKDIR/mihomo.pid" ]; then
              OLD_PID=$(cat "$WORKDIR/mihomo.pid" 2>/dev/null || true)
              [ -n "$OLD_PID" ] && kill -0 "$OLD_PID" 2>/dev/null && PIDS="$OLD_PID"
            fi
            for p in $(ps w 2>/dev/null | awk -v wd="$WORKDIR" 'index($0, wd) > 0 && !/awk/ && !/sh -s/ { print $1 }'); do
              case " $PIDS " in *" $p "*) ;; *) PIDS="$PIDS $p" ;; esac
            done
            if [ -n "$PIDS" ]; then
              for p in $PIDS; do kill "$p" 2>/dev/null || true; done
              i=0
              while [ "$i" -lt 15 ]; do
                ALIVE=0
                for p in $PIDS; do kill -0 "$p" 2>/dev/null && ALIVE=1; done
                [ "$ALIVE" -eq 0 ] && break
                i=$((i + 1))
              done
              for p in $PIDS; do kill -9 "$p" 2>/dev/null || true; done
            fi
            rm -rf "$WORKDIR"
            """;
    }

    private static void AppendBase64Wrapped(StringBuilder sb, string base64)
    {
        const int width = 76;
        for (int i = 0; i < base64.Length; i += width)
        {
            int len = Math.Min(width, base64.Length - i);
            sb.Append(base64, i, len).Append('\n');
        }
    }

    private static string NormalizeMihomoVersionLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // 例: "Mihomo Meta v1.19.35 linux arm64 with go1.26.12 ..." -> "v1.19.35"
        foreach (string token in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length >= 2 && (token[0] == 'v' || token[0] == 'V') && char.IsDigit(token[1]))
                return token;
        }
        return raw.Length > 32 ? raw[..32] : raw;
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunSshScriptAsync(
        string host,
        string shellScript,
        CancellationToken ct,
        Action<string>? onStdoutLine = null)
    {
        string normalizedScript = shellScript.Replace("\r\n", "\n").Replace("\r", "\n") + "\n";
        return RunSshWithStdinAsync(host, "sh -s", Utf8NoBom.GetBytes(normalizedScript), ct, onStdoutLine);
    }

    /// <summary>
    /// ルーターへの SSH 接続可否を軽量に確認する（起動時のルーター実行モード自動判定用）。
    /// </summary>
    public static async Task<bool> CheckConnectionAsync(
        string routerApiUrl,
        int connectTimeoutSeconds = 3,
        CancellationToken ct = default)
    {
        if (!HasSavedConfig() || string.IsNullOrWhiteSpace(routerApiUrl))
            return false;

        string host = ExtractHostFromRouterUrl(routerApiUrl);
        if (string.IsNullOrWhiteSpace(host))
            return false;

        int timeoutSec = Math.Clamp(connectTimeoutSeconds, 1, 10);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec + 2));

        try
        {
            var (exitCode, _, _) = await RunSshWithStdinAsync(
                host,
                "true",
                [],
                timeoutCts.Token,
                connectTimeoutSeconds: timeoutSec).ConfigureAwait(false);
            return exitCode == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunSshWithStdinAsync(
        string host,
        string remoteCmd,
        byte[] stdinBytes,
        CancellationToken ct,
        Action<string>? onStdoutLine = null,
        int connectTimeoutSeconds = 8)
    {
        var config = LoadSavedConfig()
            ?? throw new InvalidOperationException(LocalizationService.Instance.Get("Ssh_ConfigMissing"));

        string tempAskPass = Path.Combine(Path.GetTempPath(), $"mc2_askpass_{Guid.NewGuid():N}.cmd");
        try
        {
            string escapedPassword = EscapeCmdEchoValue(config.Password);
            await File.WriteAllTextAsync(tempAskPass, $"@echo off\r\necho {escapedPassword}\r\n", Encoding.ASCII, ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = "ssh.exe",
                Arguments = $"-o LogLevel=ERROR -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o ConnectTimeout={connectTimeoutSeconds} {config.Username}@{host} \"{remoteCmd.Replace("\"", "\\\"")}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["SSH_ASKPASS"] = tempAskPass;
            psi.Environment["SSH_ASKPASS_REQUIRE"] = "force";
            psi.Environment["DISPLAY"] = "dummy:0";

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ssh.exe");
            using var killReg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> stdoutTask = onStdoutLine is null
                ? proc.StandardOutput.ReadToEndAsync(ct)
                : Task.Run(async () =>
                {
                    while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            onStdoutLine(line.TrimEnd());
                    }
                    return "";
                }, ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.StandardInput.BaseStream.WriteAsync(stdinBytes, ct).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            proc.StandardInput.Close();

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        finally
        {
            try { if (File.Exists(tempAskPass)) File.Delete(tempAskPass); } catch { }
        }
    }

    private static string EscapeCmdEchoValue(string value)
    {
        return value
            .Replace("^", "^^")
            .Replace("%", "%%")
            .Replace("&", "^&")
            .Replace("|", "^|")
            .Replace("<", "^<")
            .Replace(">", "^>")
            .Replace("(", "^(")
            .Replace(")", "^)");
    }

    private static string EscapeShellSingleQuote(string s) => s.Replace("'", "'\\''");

    private static string ComputeSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }
}

