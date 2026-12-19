using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MC2CheckerGui.Core;

public static partial class RegionMatcher
{
    [GeneratedRegex(@"香港|HK|Hong\s*Kong|🇭🇰", RegexOptions.IgnoreCase)]
    private static partial Regex RxHk();

    [GeneratedRegex(@"日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵", RegexOptions.IgnoreCase)]
    private static partial Regex RxJp();

    [GeneratedRegex(@"台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼", RegexOptions.IgnoreCase)]
    private static partial Regex RxTw();

    [GeneratedRegex(@"新加坡|狮城|獅城|SG|Singapore|🇸🇬", RegexOptions.IgnoreCase)]
    private static partial Regex RxSg();

    [GeneratedRegex(@"韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷", RegexOptions.IgnoreCase)]
    private static partial Regex RxKr();

    [GeneratedRegex(@"美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸", RegexOptions.IgnoreCase)]
    private static partial Regex RxUs();

    [GeneratedRegex(@"马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩", RegexOptions.IgnoreCase)]
    private static partial Regex RxSea();

    [GeneratedRegex(@"(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])", RegexOptions.IgnoreCase)]
    private static partial Regex RxX2();

    [GeneratedRegex(@"(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex RxIpv6();

    [GeneratedRegex(@"剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet", RegexOptions.IgnoreCase)]
    private static partial Regex RxInfoNode();

    [GeneratedRegex(@"[×✕✖＊*]\s*(\d+(?:\.\d+)?)(?!\d)")]
    private static partial Regex RxMultPrefixSym();

    [GeneratedRegex(@"(?<![A-Za-z])[xX]\s*(\d+(?:\.\d+)?)(?![A-Za-z0-9])")]
    private static partial Regex RxMultPrefixX();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(\d+(?:\.\d+)?)\s*[×xX✕✖＊*](?![A-Za-z0-9])")]
    private static partial Regex RxMultSuffix();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*倍")]
    private static partial Regex RxMultBai();

    public static bool IsInfoNode(string? name) => !string.IsNullOrWhiteSpace(name) && RxInfoNode().IsMatch(name);

    public static bool IsMatch(string? name, string key)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return key.ToUpperInvariant() switch
        {
            "HK" => RxHk().IsMatch(name),
            "JP" => RxJp().IsMatch(name),
            "TW" => RxTw().IsMatch(name),
            "SG" => RxSg().IsMatch(name),
            "KR" => RxKr().IsMatch(name),
            "US" => RxUs().IsMatch(name),
            "SEA" => RxSea().IsMatch(name),
            "X2" => RxX2().IsMatch(name),
            "IPV6" => RxIpv6().IsMatch(name),
            "OTHER" => !RxHk().IsMatch(name) && !RxJp().IsMatch(name) && !RxTw().IsMatch(name)
                    && !RxSg().IsMatch(name) && !RxKr().IsMatch(name) && !RxUs().IsMatch(name) && !RxSea().IsMatch(name),
            _ => false
        };
    }

    public static double GetTrafficMultiplier(string? nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName)) return 1.0;

        Span<char> buf = nodeName.Length <= 256 ? stackalloc char[nodeName.Length] : new char[nodeName.Length];
        for (int i = 0; i < nodeName.Length; i++)
        {
            char c = nodeName[i];
            buf[i] = c switch
            {
                >= '０' and <= '９' => (char)(c - '０' + '0'),
                '．' => '.',
                _ => c
            };
        }
        string normalized = new(buf);

        static bool TryValid(Match m, out double val)
        {
            val = 1.0;
            return m.Success
                && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out val)
                && val >= 0.1 && val <= 20.0;
        }

        if (TryValid(RxMultPrefixSym().Match(normalized), out double v1)) return v1;
        if (TryValid(RxMultPrefixX().Match(normalized), out double v2)) return v2;
        if (TryValid(RxMultSuffix().Match(normalized), out double v3)) return v3;
        if (TryValid(RxMultBai().Match(normalized), out double v4)) return v4;

        if (normalized.Contains("二倍", StringComparison.Ordinal)) return 2.0;
        if (normalized.Contains("三倍", StringComparison.Ordinal)) return 3.0;
        if (normalized.Contains("半倍", StringComparison.Ordinal)) return 0.5;

        return 1.0;
    }

    public static bool HasNonUnitMultiplier(double m) => double.IsFinite(m) && m > 0 && Math.Abs(m - 1.0) >= 0.001;

    public static string FormatDetailTraffic(double rawMb, string? nodeName, string withActualFmt)
    {
        double mult = GetTrafficMultiplier(nodeName);
        string rawStr = $"{rawMb:F1} MB";
        if (!HasNonUnitMultiplier(mult)) return rawStr;
        string actualStr = $"{rawMb * mult:F1} MB";
        return string.Format(CultureInfo.CurrentCulture, withActualFmt, rawStr, actualStr);
    }
}