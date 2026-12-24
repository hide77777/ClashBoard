using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.UI.Text;

namespace MC2CheckerGui.Helpers;

/// <summary>単一 PNG スプライトシート (Assets\flags_atlas.png) からの国旗切出キャッシュおよびテキスト混在描画ヘルパー</summary>
public static class FlagIconHelper
{
    private const int AtlasColumns = 16;
    private const int TileWidth = 48;
    private const int TileHeight = 36;

    // Assets\flags_atlas.png (16列 x 17行, 各48x36px) のタイル並び順（小文字2文字コード昇順）
    private static readonly string[] AtlasCodes =
    [
        "ad","ae","af","ag","ai","al","am","ao","aq","ar","as","at","au","aw","ax","az",
        "ba","bb","bd","be","bf","bg","bh","bi","bj","bl","bm","bn","bo","bq","br","bs",
        "bt","bv","bw","by","bz","ca","cc","cd","cf","cg","ch","ci","ck","cl","cm","cn",
        "co","cp","cr","cu","cv","cw","cx","cy","cz","de","dg","dj","dk","dm","do","dz",
        "ec","ee","eg","eh","er","es","et","eu","fi","fj","fk","fm","fo","fr","ga","gb",
        "gd","ge","gf","gg","gh","gi","gl","gm","gn","gp","gq","gr","gs","gt","gu","gw",
        "gy","hk","hm","hn","hr","ht","hu","ic","id","ie","il","im","in","io","iq","ir",
        "is","it","je","jm","jo","jp","ke","kg","kh","ki","km","kn","kp","kr","kw","ky",
        "kz","la","lb","lc","li","lk","lr","ls","lt","lu","lv","ly","ma","mc","md","me",
        "mf","mg","mh","mk","ml","mm","mn","mo","mp","mq","mr","ms","mt","mu","mv","mw",
        "mx","my","mz","na","nc","ne","nf","ng","ni","nl","no","np","nr","nu","nz","om",
        "pa","pc","pe","pf","pg","ph","pk","pl","pm","pn","pr","ps","pt","pw","py","qa",
        "re","ro","rs","ru","rw","sa","sb","sc","sd","se","sg","sh","si","sj","sk","sl",
        "sm","sn","so","sr","ss","st","sv","sx","sy","sz","tc","td","tf","tg","th","tj",
        "tk","tl","tm","tn","to","tr","tt","tv","tw","tz","ua","ug","um","un","us","uy",
        "uz","va","vc","ve","vg","vi","vn","vu","wf","ws","xk","xx","ye","yt","za","zm",
        "zw"
    ];

    private static readonly FrozenDictionary<string, int> CodeIndexMap = BuildCodeIndexMap();

    private sealed record AtlasPixels(byte[] Pixels, int Width, int Height);

    // 起動時には一切ファイルを読み込まず、最初の国旗表示時に 1 回だけ WIC でデコードする
    private static readonly Lazy<AtlasPixels?> AtlasData = new(LoadAtlasPixels, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Dictionary<string, ImageSource?> FlagSourceCache = [with(StringComparer.OrdinalIgnoreCase)];

    public readonly record struct RichHighlightRule(string Keyword, Brush Brush, bool Bold);

    private static FrozenDictionary<string, int> BuildCodeIndexMap()
    {
        var map = new Dictionary<string, int>(AtlasCodes.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < AtlasCodes.Length; i++)
            map[AtlasCodes[i]] = i;
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static AtlasPixels? LoadAtlasPixels()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "flags_atlas.png");
        if (!File.Exists(path)) return null;

        try
        {
            // UI スレッドの SynchronizationContext を回避してスレッドプール上で WIC デコードする
            return Task.Run(async () =>
            {
                var file = await StorageFile.GetFileFromPathAsync(path).AsTask().ConfigureAwait(false);
                using var stream = await file.OpenReadAsync().AsTask().ConfigureAwait(false);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
                var pixelProvider = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
                byte[] pixels = pixelProvider.DetachPixelData();
                return new AtlasPixels(pixels, (int)decoder.PixelWidth, (int)decoder.PixelHeight);
            }).GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeCode(string code)
    {
        string normalized = code.Trim().ToLowerInvariant();
        return normalized == "uk" ? "gb" : normalized;
    }

    /// <summary>指定国コードに対応する国旗タイルがスプライトシート内に存在するか（ディスク I/O なしで O(1) 判定）</summary>
    public static bool HasFlag(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        return CodeIndexMap.ContainsKey(NormalizeCode(code));
    }

    public static ImageSource? GetCachedFlagSource(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        string normalized = NormalizeCode(code);

        if (FlagSourceCache.TryGetValue(normalized, out var cached))
            return cached;

        if (!CodeIndexMap.TryGetValue(normalized, out int index))
        {
            FlagSourceCache[normalized] = null;
            return null;
        }

        var atlas = AtlasData.Value;
        if (atlas is null)
        {
            FlagSourceCache[normalized] = null;
            return null;
        }

        int col = index % AtlasColumns;
        int row = index / AtlasColumns;
        int srcX = col * TileWidth;
        int srcY = row * TileHeight;
        if (srcX + TileWidth > atlas.Width || srcY + TileHeight > atlas.Height)
        {
            FlagSourceCache[normalized] = null;
            return null;
        }

        var wb = new WriteableBitmap(TileWidth, TileHeight);
        int atlasStride = atlas.Width * 4;
        int tileStride = TileWidth * 4;
        using (var dstStream = wb.PixelBuffer.AsStream())
        {
            for (int y = 0; y < TileHeight; y++)
            {
                int srcOffset = (srcY + y) * atlasStride + srcX * 4;
                dstStream.Write(atlas.Pixels, srcOffset, tileStride);
            }
        }
        wb.Invalidate();

        FlagSourceCache[normalized] = wb;
        return wb;
    }

    /// <summary>
    /// 測定によって確定・記憶されたノードの地域コード（国旗タイルがあるもの）を返す。
    /// 未確定のノードはデフォルトでは国旗を表示しない（null を返す）。
    /// </summary>
    public static string? DetectFlagCode(string? nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName)) return null;
        if (NodeRegionStore.TryGetRegionCode(nodeName, out string? code)
            && code is not null
            && HasFlag(code))
        {
            return code;
        }
        return null;
    }

    public static ImageSource? GetFlagSourceForNode(string? nodeName)
    {
        string? code = DetectFlagCode(nodeName);
        return code is not null ? GetCachedFlagSource(code) : null;
    }

    /// <summary>地域コード文字列（例: "JP", "DC5 (SG)"）に対応する国旗画像を返す</summary>
    public static ImageSource? GetFlagSourceForRegion(string? rawRegion)
    {
        if (NodeRegionStore.TryExtractValidCountryCode(rawRegion, out string? code) && code is not null)
            return GetCachedFlagSource(code);
        return null;
    }

    private sealed record FlagPanelCacheEntry(
        string? Text,
        string? Separator,
        Brush Foreground,
        double FlagWidth,
        double FlagHeight,
        double FlagRightMargin,
        double FontSize,
        long RegionVersion,
        bool UseNodeLookup);

    private static readonly ConditionalWeakTable<StackPanel, FlagPanelCacheEntry> PanelRenderCache = [];

    /// <summary>テキスト中に埋め込まれた国旗絵文字のみを SVG に置換して描画する（グループ名等向け）</summary>
    public static void PopulateTextWithFlags(
        StackPanel panel,
        string? text,
        Brush foreground,
        double flagWidth = 16,
        double flagHeight = 11,
        double flagRightMargin = 4,
        double fontSize = 12)
    {
        if (TrySkipCachedPanel(panel, text, null, foreground, flagWidth, flagHeight, flagRightMargin, fontSize, 0, useNodeLookup: false))
            return;

        panel.Children.Clear();
        if (string.IsNullOrEmpty(text)) return;

        AppendTextWithInlineFlagEmojis(panel, text, foreground, flagWidth, flagHeight, flagRightMargin, fontSize);
    }

    /// <summary>
    /// 単一ノード名を描画する。
    /// 測定で確定した地域がある場合は先頭に確定地域の国旗 SVG を表示する。
    /// 未確定の場合は国旗を推測せず、テキスト自体に含まれる絵文字のみ描画する。
    /// </summary>
    public static void PopulateNodeWithFlag(
        StackPanel panel,
        string? nodeName,
        Brush foreground,
        double flagWidth = 16,
        double flagHeight = 11,
        double flagRightMargin = 4,
        double fontSize = 12)
    {
        long regionVer = NodeRegionStore.Version;
        if (TrySkipCachedPanel(panel, nodeName, null, foreground, flagWidth, flagHeight, flagRightMargin, fontSize, regionVer, useNodeLookup: true))
            return;

        panel.Children.Clear();
        if (string.IsNullOrEmpty(nodeName)) return;

        AppendNodeSegment(panel, nodeName, foreground, flagWidth, flagHeight, flagRightMargin, fontSize);
    }

    /// <summary>
    /// セパレータ区切りで複数ノード・グループが並ぶ文字列（例: " ◎ ", " / ", " -> "）を描画する。
    /// 各要素について確定済み地域があれば国旗 SVG を先頭に表示する。
    /// </summary>
    public static void PopulateSegmentedNodesWithFlags(
        StackPanel panel,
        string? text,
        string separator,
        Brush foreground,
        double flagWidth = 15,
        double flagHeight = 10,
        double flagRightMargin = 2,
        double fontSize = 12)
    {
        long regionVer = NodeRegionStore.Version;
        if (TrySkipCachedPanel(panel, text, separator, foreground, flagWidth, flagHeight, flagRightMargin, fontSize, regionVer, useNodeLookup: true))
            return;

        panel.Children.Clear();
        if (string.IsNullOrEmpty(text)) return;

        if (string.IsNullOrEmpty(separator) || !text.Contains(separator, StringComparison.Ordinal))
        {
            AppendNodeSegment(panel, text, foreground, flagWidth, flagHeight, flagRightMargin, fontSize);
            return;
        }

        string[] segments = text.Split(separator, StringSplitOptions.None);
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = separator,
                    Foreground = foreground,
                    FontSize = fontSize,
                    IsColorFontEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            string seg = segments[i];
            if (!string.IsNullOrEmpty(seg))
                AppendNodeSegment(panel, seg, foreground, flagWidth, flagHeight, flagRightMargin, fontSize);
        }
    }

    /// <summary>
    /// ログ行などのテキストを RichTextBlock へ描画し、文中に登場する地域確定済みノード名の直前に国旗 SVG をインライン表示する。
    /// </summary>
    public static void PopulateRichTextWithNodeFlags(
        RichTextBlock rtb,
        string? text,
        Brush defaultForeground,
        Brush? timestampForeground = null,
        IReadOnlyList<RichHighlightRule>? highlightRules = null,
        double flagWidth = 15,
        double flagHeight = 10,
        double flagRightMargin = 3)
    {
        rtb.Blocks.Clear();
        if (string.IsNullOrEmpty(text)) return;

        var paragraph = new Paragraph();
        var flagInsertions = BuildFlagInsertionMap(text);
        var spans = BuildStyledSpans(text, defaultForeground, timestampForeground, highlightRules);

        foreach (var (start, length, brush, weight) in spans)
        {
            int end = start + length;
            int cursor = start;

            if (flagInsertions is { Count: > 0 })
            {
                foreach (var (offset, flagSrc) in flagInsertions)
                {
                    if (offset < cursor) continue;
                    if (offset >= end) break;

                    if (offset > cursor)
                    {
                        paragraph.Inlines.Add(new Run
                        {
                            Text = text[cursor..offset],
                            Foreground = brush,
                            FontWeight = weight
                        });
                    }

                    paragraph.Inlines.Add(CreateInlineFlagContainer(flagSrc, flagWidth, flagHeight, flagRightMargin));
                    cursor = offset;
                }
            }

            if (cursor < end)
            {
                paragraph.Inlines.Add(new Run
                {
                    Text = text[cursor..end],
                    Foreground = brush,
                    FontWeight = weight
                });
            }
        }

        rtb.Blocks.Add(paragraph);
    }

    private static List<(int Offset, ImageSource FlagSrc)>? BuildFlagInsertionMap(string text)
    {
        var matches = NodeRegionStore.FindNodeRegionMatchesInText(text);
        if (matches.Count == 0) return null;

        List<(int Offset, ImageSource FlagSrc)>? list = null;
        foreach (var m in matches)
        {
            var src = GetCachedFlagSource(m.CountryCode);
            if (src is null) continue;
            list ??= new List<(int, ImageSource)>(matches.Count);
            list.Add((m.StartIndex, src));
        }
        return list;
    }

    private static InlineUIContainer CreateInlineFlagContainer(
        ImageSource flagSrc,
        double flagWidth,
        double flagHeight,
        double flagRightMargin)
    {
        return new InlineUIContainer
        {
            Child = new Image
            {
                Source = flagSrc,
                Width = flagWidth,
                Height = flagHeight,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, flagRightMargin, -1)
            }
        };
    }

    private static List<(int Start, int Length, Brush Brush, FontWeight Weight)> BuildStyledSpans(
        string text,
        Brush defaultForeground,
        Brush? timestampForeground,
        IReadOnlyList<RichHighlightRule>? highlightRules)
    {
        var spans = new List<(int Start, int Length, Brush Brush, FontWeight Weight)>();
        int pos = 0;

        if (timestampForeground is not null
            && text.Length >= 10
            && text[0] == '[' && text[3] == ':' && text[6] == ':' && text[9] == ']')
        {
            spans.Add((0, 10, timestampForeground, FontWeights.Normal));
            pos = 10;
        }

        if (highlightRules is null || highlightRules.Count == 0)
        {
            if (pos < text.Length)
                spans.Add((pos, text.Length - pos, defaultForeground, FontWeights.Normal));
            return spans;
        }

        while (pos < text.Length)
        {
            int bestIdx = -1;
            int bestLen = 0;
            Brush? bestBrush = null;
            bool bestBold = false;

            for (int r = 0; r < highlightRules.Count; r++)
            {
                var rule = highlightRules[r];
                int idx = text.IndexOf(rule.Keyword, pos, StringComparison.Ordinal);
                if (idx >= 0 && (bestIdx < 0 || idx < bestIdx || (idx == bestIdx && rule.Keyword.Length > bestLen)))
                {
                    bestIdx = idx;
                    bestLen = rule.Keyword.Length;
                    bestBrush = rule.Brush;
                    bestBold = rule.Bold;
                }
            }

            if (bestIdx < 0)
            {
                spans.Add((pos, text.Length - pos, defaultForeground, FontWeights.Normal));
                break;
            }

            if (bestIdx > pos)
                spans.Add((pos, bestIdx - pos, defaultForeground, FontWeights.Normal));

            spans.Add((bestIdx, bestLen, bestBrush!, bestBold ? FontWeights.SemiBold : FontWeights.Normal));
            pos = bestIdx + bestLen;
        }

        return spans;
    }

    private static bool TrySkipCachedPanel(
        StackPanel panel,
        string? text,
        string? separator,
        Brush foreground,
        double flagWidth,
        double flagHeight,
        double flagRightMargin,
        double fontSize,
        long regionVersion,
        bool useNodeLookup)
    {
        if (PanelRenderCache.TryGetValue(panel, out var prev)
            && string.Equals(prev.Text, text, StringComparison.Ordinal)
            && string.Equals(prev.Separator, separator, StringComparison.Ordinal)
            && ReferenceEquals(prev.Foreground, foreground)
            && prev.FlagWidth == flagWidth
            && prev.FlagHeight == flagHeight
            && prev.FlagRightMargin == flagRightMargin
            && prev.FontSize == fontSize
            && prev.RegionVersion == regionVersion
            && prev.UseNodeLookup == useNodeLookup)
        {
            return true;
        }

        PanelRenderCache.AddOrUpdate(panel, new FlagPanelCacheEntry(
            text, separator, foreground, flagWidth, flagHeight, flagRightMargin, fontSize, regionVersion, useNodeLookup));
        return false;
    }

    private static void AppendNodeSegment(
        StackPanel panel,
        string segment,
        Brush foreground,
        double flagWidth,
        double flagHeight,
        double flagRightMargin,
        double fontSize)
    {
        var flagSrc = GetFlagSourceForNode(segment);
        if (flagSrc is not null)
        {
            panel.Children.Add(new Image
            {
                Source = flagSrc,
                Width = flagWidth,
                Height = flagHeight,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, flagRightMargin, 0)
            });

            string displayText = NodeRegionStore.StripLeadingFlagRunes(segment);
            if (!string.IsNullOrEmpty(displayText))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = displayText,
                    Foreground = foreground,
                    FontSize = fontSize,
                    IsColorFontEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            return;
        }

        // 未確定のノードやグループ名等は、元のテキストに含まれる絵文字のみそのまま描画する
        AppendTextWithInlineFlagEmojis(panel, segment, foreground, flagWidth, flagHeight, flagRightMargin, fontSize);
    }

    private static void AppendTextWithInlineFlagEmojis(
        StackPanel panel,
        string text,
        Brush foreground,
        double flagWidth,
        double flagHeight,
        double flagRightMargin,
        double fontSize)
    {
        var runes = text.EnumerateRunes().ToArray();
        var sb = new StringBuilder();

        void FlushText()
        {
            if (sb.Length == 0) return;
            panel.Children.Add(new TextBlock
            {
                Text = sb.ToString(),
                Foreground = foreground,
                FontSize = fontSize,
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
