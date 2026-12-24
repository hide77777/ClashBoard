using System;
using System.Runtime.InteropServices;
using MC2CheckerGui.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace MC2CheckerGui.Helpers;

public static partial class DarkWindowHelper
{
    private const int DWMWA_CLOAK = 13;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmFlush();

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    public static void AttachDarkChromeAndPreventFlash(Window window, FrameworkElement rootContent)
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero) return;

        // 1. タイトルバーのダーク化と背景色 (#1E1E1E) 設定
        int darkMode = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

        int captionColor = 0x001E1E1E; // COLORREF (BGR): #1E1E1E
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));

        // 2. 初回描画完了までウィンドウをクローク（非表示化）して白フラッシュを防止
        int cloak = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));

        var appWindow = GetAppWindow(hwnd);
        if (appWindow is not null && AppWindowTitleBar.IsCustomizationSupported())
        {
            var tb = appWindow.TitleBar;
            tb.BackgroundColor = Color.FromArgb(255, 0x1E, 0x1E, 0x1E);
            tb.ForegroundColor = Color.FromArgb(255, 0xE6, 0xE6, 0xE6);
            tb.InactiveBackgroundColor = Color.FromArgb(255, 0x1E, 0x1E, 0x1E);
            tb.InactiveForegroundColor = Color.FromArgb(255, 0x8A, 0x8A, 0x8A);
            tb.ButtonBackgroundColor = Color.FromArgb(255, 0x1E, 0x1E, 0x1E);
            tb.ButtonForegroundColor = Color.FromArgb(255, 0xE6, 0xE6, 0xE6);
            tb.ButtonHoverBackgroundColor = Color.FromArgb(255, 0x3E, 0x3E, 0x42);
            tb.ButtonHoverForegroundColor = Colors.White;
            tb.ButtonPressedBackgroundColor = Color.FromArgb(255, 0x0E, 0x63, 0x9C);
            tb.ButtonInactiveBackgroundColor = Color.FromArgb(255, 0x1E, 0x1E, 0x1E);
            tb.ButtonInactiveForegroundColor = Color.FromArgb(255, 0x8A, 0x8A, 0x8A);
        }

        void UncloakOnce()
        {
            DwmFlush();
            int uncloak = 0;
            DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref uncloak, sizeof(int));
        }

        bool uncloaked = false;
        rootContent.Loaded += (_, _) =>
        {
            if (uncloaked) return;
            uncloaked = true;
            window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UncloakOnce);
        };

        // 最小化起動等で Loaded が遅延した場合の保険
        window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (uncloaked) return;
            uncloaked = true;
            UncloakOnce();
        });
    }

    /// <summary>現在のアプリ言語に応じた BCP-47 言語タグを適用し、WinUI のデフォルトフォントを言語別に切り替える</summary>
    public static void ApplyLanguageFont(FrameworkElement element)
    {
        string langTag = LocalizationService.Instance.LanguageTag;
        if (!string.Equals(element.Language, langTag, StringComparison.OrdinalIgnoreCase))
            element.Language = langTag;

        // 言語別の既定フォントファミリーをルート要素へ反映し、既存描画テキストへも即座に切り替える
        string fontFamilyName = LocalizationService.Instance.CurrentLanguage switch
        {
            "en" => "Segoe UI",
            "zh" => "Microsoft YaHei UI",
            _ => "Yu Gothic UI"
        };

        var font = new FontFamily(fontFamilyName);
        if (element is Control control && !string.Equals(control.FontFamily?.Source, fontFamilyName, StringComparison.OrdinalIgnoreCase))
        {
            control.FontFamily = font;
        }

        if (Application.Current?.Resources is { } resources)
        {
            resources["ContentControlThemeFontFamily"] = font;
        }
    }

    /// <summary>独立ウィンドウにダークタイトルバーと初期サイズ・表示位置をまとめて適用する</summary>
    public static void InitializeDarkWindow(Window window, FrameworkElement rootContent, double width, double height, Window? ownerWindow = null)
    {
        ApplyLanguageFont(rootContent);
        AttachDarkChromeAndPreventFlash(window, rootContent);
        RestoreBoundsIfValid(window, width, height, null, null, false);
        if (ownerWindow is not null)
        {
            CenterWindowOnOwner(window, ownerWindow, (int)Math.Round(width), (int)Math.Round(height));
        }
    }

    /// <summary>子ウィンドウを親ウィンドウの中央（作業領域内に収まる範囲）へ配置する</summary>
    public static void CenterWindowOnOwner(Window window, Window ownerWindow, int? overrideWidth = null, int? overrideHeight = null)
    {
        var childAppWin = GetAppWindow(window);
        var ownerAppWin = GetAppWindow(ownerWindow);
        if (childAppWin is null || ownerAppWin is null) return;

        int childW = overrideWidth ?? childAppWin.Size.Width;
        int childH = overrideHeight ?? childAppWin.Size.Height;
        var ownerPos = ownerAppWin.Position;
        var ownerSize = ownerAppWin.Size;

        int x = ownerPos.X + (ownerSize.Width - childW) / 2;
        int y = ownerPos.Y + (ownerSize.Height - childH) / 2;

        var workArea = DisplayArea.GetFromWindowId(ownerAppWin.Id, DisplayAreaFallback.Primary).WorkArea;
        int maxX = Math.Max(workArea.X, workArea.X + workArea.Width - childW);
        int maxY = Math.Max(workArea.Y, workArea.Y + workArea.Height - childH);
        x = Math.Clamp(x, workArea.X, maxX);
        y = Math.Clamp(y, workArea.Y, maxY);

        childAppWin.Move(new PointInt32(x, y));
    }

    public static AppWindow? GetAppWindow(Window window)
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        return GetAppWindow(hwnd);
    }

    public static AppWindow? GetAppWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        var winId = Win32Interop.GetWindowIdFromWindow(hwnd);
        return AppWindow.GetFromWindowId(winId);
    }

    public static void RestoreBoundsIfValid(Window window, double width, double height, double? left, double? top, bool isMaximized)
    {
        var appWin = GetAppWindow(window);
        if (appWin is null) return;

        int targetW = width >= 960 ? (int)Math.Round(width) : 1180;
        int targetH = height >= 600 ? (int)Math.Round(height) : 830;
        appWin.Resize(new SizeInt32(targetW, targetH));

        if (left.HasValue && top.HasValue)
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);

            int x = (int)Math.Round(left.Value);
            int y = (int)Math.Round(top.Value);

            if (x >= vx - 100 && x <= vx + vw - 100 && y >= vy - 50 && y <= vy + vh - 50)
            {
                appWin.Move(new PointInt32(x, y));
            }
        }

        if (isMaximized && appWin.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }
    }
}