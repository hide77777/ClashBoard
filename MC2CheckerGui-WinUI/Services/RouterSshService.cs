using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

public sealed class RouterSshService : IDisposable
{
    public const string DefaultRemoteYamlPath = "/koolshare/mc3/yaml_bak/Airports.yaml";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private FileSystemWatcher? _watcher;
    private string _watchedLocalFile = "";
    private string _watchedRemotePath = "";
    private string _watchedRouterHost = "";
    private string _lastUploadedHash = "";
    private Action<string>? _onSynced;
    private Action<string>? _onSyncError;
    private long _lastSyncTick;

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
                _onSynced?.Invoke(_watchedRemotePath);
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
    {
        string escaped = EscapeShellSingleQuote(remotePath);
        string tmpEscaped = EscapeShellSingleQuote($"{remotePath}.mc2tmp");
        string remoteCmd = $"cat > '{tmpEscaped}' && mv -f '{tmpEscaped}' '{escaped}'";
        byte[] payload = Utf8NoBom.GetBytes(content);
        var (exitCode, _, stderr) = await RunSshWithStdinAsync(host, remoteCmd, payload, ct);
        if (exitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"SSH write failed ({exitCode})" : stderr.Trim());
    }

    public async Task RestartMagicCatling2Async(string routerApiUrl, CancellationToken ct = default)
    {
        string host = ExtractHostFromRouterUrl(routerApiUrl);
        string script =
            "if [ -x /koolshare/scripts/mc2_config.sh ]; then sh /koolshare/scripts/mc2_config.sh restart; " +
            "elif [ -x /koolshare/scripts/merlinclash_config.sh ]; then sh /koolshare/scripts/merlinclash_config.sh restart; " +
            "else echo 'MC2 restart script not found' >&2; exit 1; fi";

        var (exitCode, _, stderr) = await RunSshScriptAsync(host, script, ct);
        if (exitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"SSH restart failed ({exitCode})" : stderr.Trim());
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunSshScriptAsync(string host, string shellScript, CancellationToken ct)
    {
        string normalizedScript = shellScript.Replace("\r\n", "\n").Replace("\r", "\n") + "\n";
        return RunSshWithStdinAsync(host, "sh -s", Utf8NoBom.GetBytes(normalizedScript), ct);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunSshWithStdinAsync(string host, string remoteCmd, byte[] stdinBytes, CancellationToken ct)
    {
        var config = LoadSavedConfig()
            ?? throw new InvalidOperationException(LocalizationService.Instance.Get("Ssh_ConfigMissing"));

        string tempAskPass = Path.Combine(Path.GetTempPath(), $"mc2_askpass_{Guid.NewGuid():N}.cmd");
        try
        {
            string escapedPassword = EscapeCmdEchoValue(config.Password);
            await File.WriteAllTextAsync(tempAskPass, $"@echo off\r\necho {escapedPassword}\r\n", Encoding.ASCII, ct);

            var psi = new ProcessStartInfo
            {
                FileName = "ssh.exe",
                Arguments = $"-o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o ConnectTimeout=8 {config.Username}@{host} \"{remoteCmd.Replace("\"", "\\\"")}\"",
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
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.StandardInput.BaseStream.WriteAsync(stdinBytes, ct);
            await proc.StandardInput.BaseStream.FlushAsync(ct);
            proc.StandardInput.Close();

            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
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

