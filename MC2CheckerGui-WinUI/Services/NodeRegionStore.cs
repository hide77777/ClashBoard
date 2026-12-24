using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace MC2CheckerGui.Services;

/// <summary>
/// 測定によって確定したノードごとの地域コード（ISO 3166-1 alpha-2 小文字）を保持・照合する共有ストア。
/// デフォルトでは未登録（国旗非表示）とし、測定で有効な地域が確定した際に登録・上書きする。
/// </summary>
public static class NodeRegionStore
{
    public readonly record struct TextNodeMatch(int StartIndex, int Length, string CountryCode);

    private static readonly Lock SyncLock = new();
    private static readonly Dictionary<string, string> ExactRegions = [with(StringComparer.OrdinalIgnoreCase)];
    private static readonly Dictionary<string, string> NormalizedRegions = [with(StringComparer.OrdinalIgnoreCase)];
    private static (string Name, string Code)[] _sortedSearchEntries = [];
    private static long _version;

    /// <summary>地域マップが更新されるたびに増加するバージョン番号</summary>
    public static long Version => Volatile.Read(ref _version);

    /// <summary>いずれかのノードの確定地域が新規登録・変更された際に発火（引数はノード名と小文字国コード）</summary>
    public static event Action<string, string>? RegionChanged;

    /// <summary>起動時に設定ファイルから記憶済み地域マップを復元する</summary>
    public static void Initialize(IDictionary<string, string>? savedRegions)
    {
        lock (SyncLock)
        {
            ExactRegions.Clear();
            NormalizedRegions.Clear();

            if (savedRegions is not null)
            {
                foreach (var (nodeName, rawRegion) in savedRegions)
                {
                    if (string.IsNullOrWhiteSpace(nodeName)) continue;
                    if (!TryExtractValidCountryCode(rawRegion, out string? code) || code is null) continue;

                    string trimmedName = nodeName.Trim();
                    ExactRegions[trimmedName] = code;
                    string norm = NormalizeNodeKey(trimmedName);
                    if (!string.IsNullOrEmpty(norm))
                        NormalizedRegions[norm] = code;
                }
            }

            RebuildSearchSnapshotLocked();
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>設定保存用に現在の記憶済み地域マップをエクスポートする</summary>
    public static Dictionary<string, string> ExportDictionary()
    {
        lock (SyncLock)
        {
            return new Dictionary<string, string>(ExactRegions, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 測定で確定した地域コードを記憶または最新地域で上書きする。
    /// 無効値（"-", "", "XX", "T1" 等）の場合は既存の記憶を維持して false を返す。
    /// </summary>
    public static bool UpdateRegion(string? nodeName, string? rawRegion)
    {
        if (string.IsNullOrWhiteSpace(nodeName)) return false;
        if (!TryExtractValidCountryCode(rawRegion, out string? code) || code is null) return false;

        string trimmedName = nodeName.Trim();
        string norm = NormalizeNodeKey(trimmedName);
        bool changed = false;

        lock (SyncLock)
        {
            if (!ExactRegions.TryGetValue(trimmedName, out var prevExact)
                || !string.Equals(prevExact, code, StringComparison.OrdinalIgnoreCase))
            {
                ExactRegions[trimmedName] = code;
                changed = true;
            }

            if (!string.IsNullOrEmpty(norm))
            {
                if (!NormalizedRegions.TryGetValue(norm, out var prevNorm)
                    || !string.Equals(prevNorm, code, StringComparison.OrdinalIgnoreCase))
                {
                    NormalizedRegions[norm] = code;
                    changed = true;
                }
            }

            if (changed)
            {
                RebuildSearchSnapshotLocked();
                Interlocked.Increment(ref _version);
            }
        }

        if (changed)
            RegionChanged?.Invoke(trimmedName, code);

        return changed;
    }

    /// <summary>指定ノードに確定済みの地域コード（小文字2文字）があれば返す。未確定なら false。</summary>
    public static bool TryGetRegionCode(string? nodeName, out string? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(nodeName)) return false;

        string trimmed = nodeName.Trim();
        lock (SyncLock)
        {
            if (ExactRegions.TryGetValue(trimmed, out var exact))
            {
                code = exact;
                return true;
            }

            string norm = NormalizeNodeKey(trimmed);
            if (!string.IsNullOrEmpty(norm) && NormalizedRegions.TryGetValue(norm, out var byNorm))
            {
                code = byNorm;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 測定結果の RegionCode 文字列（例: "JP", "jp", "JPN", "UK", "DC5 (SG)"）から
    /// 有効な ISO 3166-1 alpha-2 国コード（小文字）を抽出する。
    /// </summary>
    public static bool TryExtractValidCountryCode(string? rawRegion, out string? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(rawRegion)) return false;

        string s = rawRegion.Trim();
        if (s == "-") return false;

        // "DC5 (SG)" のように括弧内に国コードが含まれる場合は括弧内を優先抽出
        int openParen = s.LastIndexOf('(');
        int closeParen = s.LastIndexOf(')');
        if (openParen >= 0 && closeParen > openParen + 1)
        {
            string inner = s[(openParen + 1)..closeParen].Trim();
            if (TryNormalizeSingleCountryCode(inner, out code))
                return true;
        }

        return TryNormalizeSingleCountryCode(s, out code);
    }

    private static bool TryNormalizeSingleCountryCode(string raw, out string? code)
    {
        code = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string normalized = NetworkProbeService.NormalizeCountryCode(raw);
        if (normalized.Equals("UK", StringComparison.OrdinalIgnoreCase))
            normalized = "GB";

        if (normalized.Length != 2) return false;
        if (normalized is "XX" or "T1" or "ZZ") return false;
        if (normalized[0] is < 'A' or > 'Z' || normalized[1] is < 'A' or > 'Z') return false;

        code = normalized.ToLowerInvariant();
        return true;
    }

    /// <summary>先頭の国旗絵文字・末尾の [プロファイル名] 接尾辞を除いた正規化キーを返す</summary>
    public static string NormalizeNodeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();

        int bracketIdx = s.LastIndexOf(" [", StringComparison.Ordinal);
        if (bracketIdx > 0 && s.EndsWith(']'))
            s = s[..bracketIdx].TrimEnd();

        s = StripLeadingFlagRunes(s);
        return s.Trim();
    }

    /// <summary>先頭の国旗絵文字（Regional Indicator ペア / サブディビジョン旗）と後続空白を除去する</summary>
    public static string StripLeadingFlagRunes(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var runes = s.EnumerateRunes().ToArray();
        int i = 0;
        while (i < runes.Length)
        {
            int v = runes[i].Value;
            if (v is >= 0x1F1E6 and <= 0x1F1FF
                && i + 1 < runes.Length
                && runes[i + 1].Value is >= 0x1F1E6 and <= 0x1F1FF)
            {
                i += 2;
                continue;
            }
            if (v == 0x1F3F4)
            {
                i++;
                while (i < runes.Length && runes[i].Value is >= 0xE0020 and <= 0xE007F)
                    i++;
                continue;
            }
            if (v is 0xFE0F or 0x200D || Rune.IsWhiteSpace(runes[i]))
            {
                i++;
                continue;
            }
            break;
        }

        if (i == 0) return s;
        var sb = new StringBuilder();
        for (; i < runes.Length; i++) sb.Append(runes[i].ToString());
        return sb.ToString().TrimStart();
    }

    /// <summary>
    /// ログ文字列などの中に含まれる確定済みノード名をすべて検出する（長いノード名優先・重複なし）。
    /// </summary>
    public static List<TextNodeMatch> FindNodeRegionMatchesInText(string? text)
    {
        var matches = new List<TextNodeMatch>();
        if (string.IsNullOrEmpty(text)) return matches;

        var entries = Volatile.Read(ref _sortedSearchEntries);
        if (entries.Length == 0) return matches;

        // 既に使用済みの文字範囲を記録（重複マッチ防止）
        var occupied = new List<(int Start, int End)>();

        foreach (var (name, code) in entries)
        {
            if (name.Length > text.Length) continue;

            int searchFrom = 0;
            while (searchFrom <= text.Length - name.Length)
            {
                int idx = text.IndexOf(name, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) break;

                int end = idx + name.Length;
                searchFrom = idx + 1;

                if (!IsValidTokenBoundary(text, idx, end))
                    continue;

                bool overlaps = false;
                for (int k = 0; k < occupied.Count; k++)
                {
                    if (idx < occupied[k].End && end > occupied[k].Start)
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (overlaps) continue;

                occupied.Add((idx, end));
                matches.Add(new TextNodeMatch(idx, name.Length, code));
                searchFrom = end;
            }
        }

        if (matches.Count > 1)
            matches.Sort((a, b) => a.StartIndex.CompareTo(b.StartIndex));

        return matches;
    }

    private static bool IsValidTokenBoundary(string text, int start, int end)
    {
        if (start > 0 && !IsBoundaryChar(text[start - 1], isBefore: true))
            return false;
        if (end < text.Length && !IsBoundaryChar(text[end], isBefore: false))
            return false;
        return true;
    }

    private static bool IsBoundaryChar(char c, bool isBefore)
    {
        if (char.IsWhiteSpace(c)) return true;
        return isBefore
            ? c is ':' or '：' or '[' or '(' or '（' or '「' or '『' or '"' or '\'' or '/' or '>' or '→' or ',' or '、' or '=' or '|'
            : c is ':' or '：' or ']' or ')' or '）' or '」' or '』' or '"' or '\'' or '/' or '<' or '-' or '→' or ',' or '、' or '.' or '。' or '!' or '！' or '|' or ';';
    }

    private static void RebuildSearchSnapshotLocked()
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ExactRegions)
        {
            if (kv.Key.Length >= 2)
                merged[kv.Key] = kv.Value;
        }
        foreach (var kv in NormalizedRegions)
        {
            if (kv.Key.Length >= 2 && !merged.ContainsKey(kv.Key))
                merged[kv.Key] = kv.Value;
        }

        _sortedSearchEntries =
        [
            .. merged
                .OrderByDescending(kv => kv.Key.Length)
                .Select(kv => (kv.Key, kv.Value))
        ];
    }
}

