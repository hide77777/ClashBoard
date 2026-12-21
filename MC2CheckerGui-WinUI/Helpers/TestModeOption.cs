using System.Collections.Generic;
using MC2CheckerGui.Services;

namespace MC2CheckerGui.Models;

public sealed record TestModeOption(
    string Tag,
    string LocKey,
    string DefaultUrl,
    bool IsUrlEditable,
    bool AllowIpv4,
    bool AllowIpv6,
    bool AllowDual,
    bool IsParallel)
{
    public string DisplayName => LocalizationService.Instance.Get(LocKey);

    public static readonly IReadOnlyList<TestModeOption> All = (TestModeOption[])
    [
        new("PING_204",     "Mode_Ping204",     "http://www.gstatic.com/generate_204",                                 true,  true,  true,  true,  true),
        new("GOOGLE_SPEED", "Mode_GoogleSpeed", "https://www.google.com/",                                             true,  true,  true,  true,  false),
        new("YT_REGION",    "Mode_YtRegion",    "https://music.youtube.com/",                                          false, true,  true,  true,  true),
        new("YT_SPEED",     "Mode_YtBoth",      "https://www.youtube.com/watch?v=gd6l71tK6PY",                         true,  true,  true,  true,  false),
        new("GEMINI",       "Mode_Gemini",      "https://gemini.google.com/",                                          false, true,  true,  true,  true),
        new("ANTIGRAVITY",  "Mode_Antigravity", "https://antigravity.google/",                                         false, true,  true,  true,  true),
        new("GITHUB",       "Mode_GitHub",      "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe", true, true,  false, false, false),
        new("TWITTER",      "Mode_Twitter",     "https://x.com/",                                                      true,  true,  false, false, false),
        new("TELEGRAM",     "Mode_Telegram",    "https://t.me/DC_Speed_Test/68",                                       true,  true,  true,  true,  false),
        new("CLOUDFLARE",   "Mode_Cloudflare",  "https://speed.cloudflare.com/__down?bytes=5000000",                   true,  true,  true,  true,  false),
        new("CUSTOM_URL",   "Mode_CustomUrl",   "",                                                                    true,  false, false, true,  false)
    ];

    public static TestModeOption FindByTag(string? tag)
    {
        foreach (var opt in All)
        {
            if (opt.Tag == tag) return opt;
        }
        return All[0];
    }
}