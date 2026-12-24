using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

public static class MrsConverterService
{
    public static readonly TimeSpan ConvertTimeout = TimeSpan.FromSeconds(30);

    public static async Task<List<string>> ConvertMrsToEntriesAsync(
        string mihomoExePath,
        byte[] mrsBytes,
        string? behaviorHint,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mihomoExePath) || !File.Exists(mihomoExePath))
            throw new FileNotFoundException("mihomo.exe not found", mihomoExePath);

        string tempDir = Path.Combine(Path.GetTempPath(), $"mc2_mrs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string inFile = Path.Combine(tempDir, "input.mrs");
        string outFile = Path.Combine(tempDir, "output.txt");

        try
        {
            await File.WriteAllBytesAsync(inFile, mrsBytes, ct);

            string[] behaviors = string.Equals(behaviorHint, "domain", StringComparison.OrdinalIgnoreCase)
                ? ["domain"]
                : string.Equals(behaviorHint, "ipcidr", StringComparison.OrdinalIgnoreCase)
                    ? ["ipcidr"]
                    : ["domain", "ipcidr"];

            Exception? lastEx = null;
            foreach (string behavior in behaviors)
            {
                try
                {
                    if (File.Exists(outFile)) File.Delete(outFile);
                    await RunConvertAsync(mihomoExePath, behavior, inFile, outFile, ct);
                    if (File.Exists(outFile))
                    {
                        var lines = new List<string>();
                        foreach (string raw in await File.ReadAllLinesAsync(outFile, Encoding.UTF8, ct))
                        {
                            string trimmed = raw.Trim();
                            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                                continue;
                            lines.Add(trimmed);
                        }
                        return lines;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            throw lastEx ?? new InvalidOperationException("Failed to convert .mrs ruleset.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>テキスト形式（.list）または YAML 形式（.yaml）のルール一覧を mihomo convert-ruleset でバイナリ .mrs へ変換する</summary>
    public static async Task<byte[]> ConvertEntriesToMrsAsync(
        string mihomoExePath,
        string content,
        string? behaviorHint,
        CancellationToken ct = default,
        string? inputFormatHint = null)
    {
        if (string.IsNullOrWhiteSpace(mihomoExePath) || !File.Exists(mihomoExePath))
            throw new FileNotFoundException("mihomo.exe not found", mihomoExePath);

        string normalized = content.Replace("\r\n", "\n").Replace("\r", "\n");
        string inputFormat = ResolveInputFormat(normalized, inputFormatHint);
        string ext = inputFormat == "yaml" ? "yaml" : "list";

        string tempDir = Path.Combine(Path.GetTempPath(), $"mc2_mrs_enc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string inFile = Path.Combine(tempDir, $"input.{ext}");
        string outFile = Path.Combine(tempDir, "output.mrs");

        try
        {
            await File.WriteAllTextAsync(inFile, normalized, new UTF8Encoding(false), ct);

            string[] behaviors;
            if (string.Equals(behaviorHint, "domain", StringComparison.OrdinalIgnoreCase))
            {
                behaviors = ["domain"];
            }
            else if (string.Equals(behaviorHint, "ipcidr", StringComparison.OrdinalIgnoreCase))
            {
                behaviors = ["ipcidr"];
            }
            else
            {
                // behavior 未指定時は先頭の有効行が CIDR/IP っぽいかで優先順を推定
                bool looksLikeIp = false;
                foreach (string raw in normalized.Split('\n'))
                {
                    string t = raw.Trim().TrimStart('-').Trim().Trim('"', '\'');
                    if (string.IsNullOrEmpty(t) || t.StartsWith('#') || t.StartsWith("payload:", StringComparison.OrdinalIgnoreCase)) continue;
                    int slash = t.IndexOf('/');
                    string hostPart = slash > 0 ? t[..slash] : t;
                    looksLikeIp = System.Net.IPAddress.TryParse(hostPart, out _);
                    break;
                }
                behaviors = looksLikeIp ? ["ipcidr", "domain"] : ["domain", "ipcidr"];
            }

            string[] formats = inputFormat == "yaml" ? ["yaml", "text"] : ["text", "yaml"];

            Exception? lastEx = null;
            foreach (string behavior in behaviors)
            {
                foreach (string fmt in formats)
                {
                    try
                    {
                        if (File.Exists(outFile)) File.Delete(outFile);
                        await RunConvertAsync(mihomoExePath, behavior, fmt, inFile, outFile, ct);
                        if (File.Exists(outFile))
                            return await File.ReadAllBytesAsync(outFile, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                    }
                }
            }

            throw lastEx ?? new InvalidOperationException("Failed to compile ruleset into .mrs.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string ResolveInputFormat(string normalizedContent, string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint))
        {
            if (hint.Contains("yaml", StringComparison.OrdinalIgnoreCase)
                || hint.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                || hint.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                return "yaml";
            }
            if (hint.Contains("text", StringComparison.OrdinalIgnoreCase)
                || hint.EndsWith(".list", StringComparison.OrdinalIgnoreCase)
                || hint.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                // 拡張子が .list でも中身が payload: YAML の場合を救済
                if (LooksLikeYamlRuleset(normalizedContent))
                    return "yaml";
                return "text";
            }
        }
        return LooksLikeYamlRuleset(normalizedContent) ? "yaml" : "text";
    }

    private static bool LooksLikeYamlRuleset(string normalizedContent)
    {
        foreach (string raw in normalizedContent.Split('\n'))
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith('#')) continue;
            return t.StartsWith("payload:", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>
    /// domain / ipcidr / classical の .list / .yaml ルールセットを .mrs バイナリへ変換する。
    /// classical の場合は DOMAIN / DOMAIN-SUFFIX / IP-CIDR / IP-CIDR6 を抽出して mihomo convert-ruleset (domain|ipcidr) text で変換する。
    /// </summary>
    public static async Task<(byte[] MrsBytes, string ResolvedBehavior, int ConvertedCount, int SkippedCount)> ConvertRuleSetToMrsAsync(
        string mihomoExePath,
        string content,
        string? behaviorHint,
        CancellationToken ct = default,
        string? inputFormatHint = null,
        bool requireLosslessForClassical = false)
    {
        if (string.IsNullOrWhiteSpace(mihomoExePath) || !File.Exists(mihomoExePath))
            throw new FileNotFoundException("mihomo.exe not found", mihomoExePath);

        bool hasClassicalSyntax = LooksLikeClassicalRuleset(content);
        if (!hasClassicalSyntax
            && (string.Equals(behaviorHint, "domain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(behaviorHint, "ipcidr", StringComparison.OrdinalIgnoreCase)))
        {
            string resolved = behaviorHint!.ToLowerInvariant();
            byte[] bytes = await ConvertEntriesToMrsAsync(mihomoExePath, content, resolved, ct, inputFormatHint).ConfigureAwait(false);
            int count = CountEffectiveLines(content);
            return (bytes, resolved, count, 0);
        }

        // classical 構文（または behavior 不明）: ルール行を解析して domain / ipcidr の text リストへ正規化
        var (domainLines, ipLines, unsupportedCount) = ExtractClassicalEntries(content);

        string targetBehavior;
        List<string> targetLines;
        int skipped = unsupportedCount;

        if (string.Equals(behaviorHint, "ipcidr", StringComparison.OrdinalIgnoreCase) && ipLines.Count > 0)
        {
            targetBehavior = "ipcidr";
            targetLines = ipLines;
            skipped += domainLines.Count;
        }
        else if (string.Equals(behaviorHint, "domain", StringComparison.OrdinalIgnoreCase) && domainLines.Count > 0)
        {
            targetBehavior = "domain";
            targetLines = domainLines;
            skipped += ipLines.Count;
        }
        else if (domainLines.Count > 0 && (domainLines.Count >= ipLines.Count || ipLines.Count == 0))
        {
            targetBehavior = "domain";
            targetLines = domainLines;
            skipped += ipLines.Count;
        }
        else if (ipLines.Count > 0)
        {
            targetBehavior = "ipcidr";
            targetLines = ipLines;
            skipped += domainLines.Count;
        }
        else
        {
            throw new InvalidOperationException("変換可能な DOMAIN / DOMAIN-SUFFIX / IP-CIDR ルールが見つかりませんでした。");
        }

        if (requireLosslessForClassical && skipped > 0)
            throw new InvalidOperationException($"非対応ルールが {skipped} 件含まれるためスキップしました。");

        string normalizedText = string.Join('\n', targetLines);
        byte[] mrsBytes = await ConvertEntriesToMrsAsync(
            mihomoExePath,
            normalizedText,
            targetBehavior,
            ct,
            inputFormatHint: "text").ConfigureAwait(false);

        return (mrsBytes, targetBehavior, targetLines.Count, skipped);
    }

    private static bool LooksLikeClassicalRuleset(string content)
    {
        int checkedCount = 0;
        foreach (string raw in content.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
        {
            string t = raw.Trim().TrimStart('-').Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(t) || t.StartsWith('#') || t.StartsWith("payload:", StringComparison.OrdinalIgnoreCase))
                continue;
            checkedCount++;
            if (t.Contains(',')) return true;
            if (checkedCount >= 15) break;
        }
        return false;
    }

    private static int CountEffectiveLines(string content)
    {
        int count = 0;
        foreach (string raw in content.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith('#') || t.StartsWith("payload:", StringComparison.OrdinalIgnoreCase))
                continue;
            count++;
        }
        return count;
    }

    private static (List<string> DomainLines, List<string> IpLines, int UnsupportedCount) ExtractClassicalEntries(string content)
    {
        var domainSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var domainLines = new List<string>();
        var ipSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ipLines = new List<string>();
        int unsupported = 0;

        foreach (string raw in content.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith("payload:", StringComparison.OrdinalIgnoreCase))
                continue;

            // YAML リスト形式 (- 'DOMAIN-SUFFIX,example.com') の先頭ハイフン・クォートを除去
            if (line.StartsWith('-'))
                line = line[1..].Trim();

            // 行末コメント除去
            int hashIdx = line.IndexOf(" #", StringComparison.Ordinal);
            if (hashIdx >= 0)
                line = line[..hashIdx].Trim();

            line = line.Trim('"', '\'').Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (line.Contains(','))
            {
                string[] parts = line.Split(',');
                string ruleType = parts[0].Trim().ToUpperInvariant();
                string value = parts.Length >= 2 ? parts[1].Trim().Trim('"', '\'') : "";
                if (string.IsNullOrEmpty(value))
                {
                    unsupported++;
                    continue;
                }

                switch (ruleType)
                {
                    case "DOMAIN":
                        if (domainSet.Add(value))
                            domainLines.Add(value);
                        break;

                    case "DOMAIN-SUFFIX":
                        string suffixVal = value.StartsWith("+.", StringComparison.Ordinal)
                            ? value
                            : value.StartsWith('.') ? $"+{value}" : $"+.{value}";
                        if (domainSet.Add(suffixVal))
                            domainLines.Add(suffixVal);
                        break;

                    case "IP-CIDR":
                    case "IP-CIDR6":
                        string normalizedCidr = NormalizeIpOrCidr(value);
                        if (!string.IsNullOrEmpty(normalizedCidr))
                        {
                            if (ipSet.Add(normalizedCidr))
                                ipLines.Add(normalizedCidr);
                        }
                        else
                        {
                            unsupported++;
                        }
                        break;

                    default:
                        unsupported++;
                        break;
                }
            }
            else
            {
                // カンマ無しの生エントリ（ドメインまたは IP/CIDR）
                string normalizedCidr = NormalizeIpOrCidr(line);
                if (!string.IsNullOrEmpty(normalizedCidr))
                {
                    if (ipSet.Add(normalizedCidr))
                        ipLines.Add(normalizedCidr);
                }
                else if (!line.Contains(' ') && line.Contains('.'))
                {
                    string domVal = line.StartsWith('.') && !line.StartsWith("+.", StringComparison.Ordinal)
                        ? $"+{line}"
                        : line;
                    if (domainSet.Add(domVal))
                        domainLines.Add(domVal);
                }
                else
                {
                    unsupported++;
                }
            }
        }

        return (domainLines, ipLines, unsupported);
    }

    private static string NormalizeIpOrCidr(string value)
    {
        int slash = value.IndexOf('/');
        string hostPart = slash > 0 ? value[..slash] : value;
        if (!System.Net.IPAddress.TryParse(hostPart, out var ip))
            return "";
        if (slash > 0)
            return value;
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? $"{ip}/32"
            : $"{ip}/128";
    }

    /// <summary>behavior が .mrs 変換対応（domain / ipcidr / classical）かどうかを判定する</summary>
    public static bool IsMrsConvertibleBehavior(string? behavior)
        => string.Equals(behavior, "domain", StringComparison.OrdinalIgnoreCase)
           || string.Equals(behavior, "ipcidr", StringComparison.OrdinalIgnoreCase)
           || string.Equals(behavior, "classical", StringComparison.OrdinalIgnoreCase);

    /// <summary>デコード済み .mrs エントリ一覧を、指定の形式（text=.list / yaml=.yaml）と behavior（classical / domain / ipcidr）のテキストへ変換する</summary>
    public static string FormatEntriesToRuleSetText(
        IReadOnlyList<string> decodedEntries,
        string targetBehavior,
        bool asYaml)
    {
        bool toClassical = string.Equals(targetBehavior, "classical", StringComparison.OrdinalIgnoreCase);
        var formatted = new List<string>(decodedEntries.Count);

        foreach (string raw in decodedEntries)
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            if (toClassical)
            {
                if (line.Contains(','))
                {
                    formatted.Add(line);
                    continue;
                }

                string cidr = NormalizeIpOrCidr(line);
                if (!string.IsNullOrEmpty(cidr))
                {
                    string prefix = cidr.Contains(':') ? "IP-CIDR6" : "IP-CIDR";
                    formatted.Add($"{prefix},{cidr}");
                }
                else if (line.StartsWith("+.", StringComparison.Ordinal))
                {
                    formatted.Add($"DOMAIN-SUFFIX,{line[2..]}");
                }
                else if (line.StartsWith('.'))
                {
                    formatted.Add($"DOMAIN-SUFFIX,{line[1..]}");
                }
                else
                {
                    formatted.Add($"DOMAIN,{line}");
                }
            }
            else
            {
                formatted.Add(line);
            }
        }

        if (!asYaml)
            return string.Join('\n', formatted);

        var sb = new StringBuilder();
        sb.AppendLine("payload:");
        foreach (string item in formatted)
        {
            string escaped = item.Replace("'", "''");
            sb.Append("  - '").Append(escaped).AppendLine("'");
        }
        return sb.ToString().TrimEnd('\r', '\n');
    }

    /// <summary>パス文字列の拡張子（.mrs / .list / .yaml / .yml / .txt 等）を指定拡張子（先頭ドット付き）に変更する</summary>
    public static string ChangePathExtension(string path, string newExtensionWithDot)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        string trimmed = path.Trim();
        if (trimmed.EndsWith(newExtensionWithDot, StringComparison.OrdinalIgnoreCase)) return trimmed;
        foreach (string ext in (string[])[".mrs", ".list", ".yaml", ".yml", ".txt"])
        {
            if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return $"{trimmed[..^ext.Length]}{newExtensionWithDot}";
        }
        return $"{trimmed}{newExtensionWithDot}";
    }

    /// <summary>パス文字列の拡張子（.list / .yaml / .yml / .txt 等）を .mrs に変更する</summary>
    public static string ChangePathToMrs(string path)
        => ChangePathExtension(path, ".mrs");

    private static Task RunConvertAsync(string mihomoExePath, string behavior, string inFile, string outFile, CancellationToken ct)
        => RunConvertAsync(mihomoExePath, behavior, "mrs", inFile, outFile, ct);

    private static async Task RunConvertAsync(string mihomoExePath, string behavior, string inputFormat, string inFile, string outFile, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ConvertTimeout);

        var psi = new ProcessStartInfo
        {
            FileName = mihomoExePath,
            Arguments = $"convert-ruleset {behavior} {inputFormat} \"{inFile}\" \"{outFile}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mihomo.exe");
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"mihomo convert-ruleset timed out ({(int)ConvertTimeout.TotalSeconds}s).");
        }

        if (proc.ExitCode != 0)
        {
            string err = await proc.StandardError.ReadToEndAsync(ct);
            throw new InvalidOperationException($"mihomo convert-ruleset failed ({proc.ExitCode}): {err}");
        }
    }
}

