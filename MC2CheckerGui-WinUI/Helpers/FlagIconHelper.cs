using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MC2CheckerGui.Helpers;

/// <summary>国旗 SVG のキャッシュおよびテキスト混在描画の共通ヘルパー</summary>
public static class FlagIconHelper
{
    private static readonly Dictionary<string, SvgImageSource?> FlagSourceCache = [with(StringComparer.OrdinalIgnoreCase)];

    public static SvgImageSource? GetCachedFlagSource(string code)
    {
        if (FlagSourceCache.TryGetValue(code, out var cached))
            return cached;

        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Flags", $"{code}.svg");
        var src = File.Exists(path) ? new SvgImageSource(new Uri(path)) : null;
        FlagSourceCache[code] = src;
        return src;
    }

    private static readonly (string Code, string[] Keywords)[] NodeFlagKeywords =
    [
        ("hk", ["香港", "Hong Kong", "HongKong"]),
        ("jp", ["日本", "Japan", "東京", "东京", "大阪", "Tokyo", "Osaka"]),
        ("tw", ["台湾", "台灣", "Taiwan", "台北", "臺北"]),
        ("sg", ["新加坡", "狮城", "獅城", "Singapore"]),
        ("kr", ["韩国", "韓國", "Korea", "首尔", "首爾", "Seoul"]),
        ("us", ["美国", "美國", "United States", "USA", "洛杉矶", "圣何塞", "西雅图", "纽约", "硅谷", "芝加哥", "达拉斯"]),
        ("gb", ["英国", "英國", "UK", "United Kingdom", "伦敦", "倫敦", "London"]),
        ("de", ["德国", "德國", "Germany", "法兰克福", "Frankfurt"]),
        ("fr", ["法国", "法國", "France", "巴黎", "Paris"]),
        ("nl", ["荷兰", "荷蘭", "Netherlands", "阿姆斯特丹", "Amsterdam"]),
        ("ca", ["加拿大", "Canada", "多伦多", "温哥华"]),
        ("au", ["澳大利亚", "澳洲", "Australia", "悉尼", "Sydney"]),
        ("in", ["印度", "India", "孟买", "Mumbai"]),
        ("ru", ["俄罗斯", "俄羅斯", "Russia", "莫斯科"]),
        ("my", ["马来西亚", "馬來西亞", "马来", "Malaysia"]),
        ("th", ["泰国", "泰國", "Thailand", "曼谷"]),
        ("vn", ["越南", "Vietnam"]),
        ("ph", ["菲律宾", "菲律賓", "Philippines", "马尼拉"]),
        ("id", ["印尼", "印度尼西亚", "Indonesia", "雅加达"]),
        ("cn", ["中国", "中國", "China"]),
    ];

    /// <summary>ノード名から国旗コード（SVG があるもの）を検出する</summary>
    public static string? DetectFlagCode(string? nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName)) return null;

        // 1. 先に国旗絵文字（Regional Indicator ペア）を検出
        var runes = nodeName.EnumerateRunes().ToArray();
        for (int i = 0; i + 1 < runes.Length; i++)
        {
            int v1 = runes[i].Value;
            int v2 = runes[i + 1].Value;
            if (v1 is >= 0x1F1E6 and <= 0x1F1FF && v2 is >= 0x1F1E6 and <= 0x1F1FF)
            {
                string code = $"{(char)('a' + (v1 - 0x1F1E6))}{(char)('a' + (v2 - 0x1F1E6))}";
                if (GetCachedFlagSource(code) is not null)
                    return code;
            }
        }

        // 2. 国・地域キーワードから推定
        foreach (var (code, keywords) in NodeFlagKeywords)
        {
            foreach (var kw in keywords)
            {
                if (nodeName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return GetCachedFlagSource(code) is not null ? code : null;
            }
        }

        return null;
    }

    public static SvgImageSource? GetFlagSourceForNode(string? nodeName)
    {
        string? code = DetectFlagCode(nodeName);
        return code is not null ? GetCachedFlagSource(code) : null;
    }

    private sealed record FlagPanelCacheEntry(string? Text, Brush Foreground, double FlagWidth, double FlagHeight, double FlagRightMargin);
    private static readonly ConditionalWeakTable<StackPanel, FlagPanelCacheEntry> PanelRenderCache = [];

    public static void PopulateTextWithFlags(
        StackPanel panel,
        string? text,
        Brush foreground,
        double flagWidth = 16,
        double flagHeight = 11,
        double flagRightMargin = 4)
    {
        if (PanelRenderCache.TryGetValue(panel, out var prev)
            && string.Equals(prev.Text, text, StringComparison.Ordinal)
            && ReferenceEquals(prev.Foreground, foreground)
            && prev.FlagWidth == flagWidth
            && prev.FlagHeight == flagHeight
            && prev.FlagRightMargin == flagRightMargin)
        {
            return;
        }

        PanelRenderCache.AddOrUpdate(panel, new FlagPanelCacheEntry(text, foreground, flagWidth, flagHeight, flagRightMargin));

        panel.Children.Clear();
        if (string.IsNullOrEmpty(text)) return;

        var runes = text.EnumerateRunes().ToArray();
        var sb = new StringBuilder();

        void FlushText()
        {
            if (sb.Length == 0) return;
            panel.Children.Add(new TextBlock
            {
                Text = sb.ToString(),
                Foreground = foreground,
                FontSize = 12,
                IsColorFontEnabled = true,
                VerticalAlignment = VerticalAlignment.Center
            });
            sb.Clear();
        }

        for (int i = 0; i < runes.Length; i++)
        {
            int v = runes[i].Value;
            if (v is >= 0x1F1E6 and <= 0x1F1FF
                && i + 1 < runes.Length
                && runes[i + 1].Value is >= 0x1F1E6 and <= 0x1F1FF)
            {
                char c1 = (char)('a' + (v - 0x1F1E6));
                char c2 = (char)('a' + (runes[i + 1].Value - 0x1F1E6));
                string code = $"{c1}{c2}";
                var flagSrc = GetCachedFlagSource(code);
                if (flagSrc is not null)
                {
                    FlushText();
                    panel.Children.Add(new Image
                    {
                        Source = flagSrc,
                        Width = flagWidth,
                        Height = flagHeight,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, flagRightMargin, 0)
                    });
                    i++;
                    continue;
                }
            }

            if (v == 0x267B && (i + 1 >= runes.Length || runes[i + 1].Value != 0xFE0F))
            {
                sb.Append("\u267B\uFE0F");
                continue;
            }

            sb.Append(runes[i].ToString());
        }

        FlushText();
    }
}

