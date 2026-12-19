using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MC2CheckerGui.Helpers;

/// <summary>
/// ドラッグ可能要素やスプリッタに対して、開いた手／掴む手／リサイズカーソルを適用するヘルパー
/// </summary>
public static unsafe partial class DragCursorHelper
{
    private static readonly PropertyInfo? ProtectedCursorProp =
        typeof(UIElement).GetProperty("ProtectedCursor", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly ConditionalWeakTable<UIElement, object> AttachedGrabElements = new();
    private static readonly ConditionalWeakTable<UIElement, object> AttachedArrowElements = new();

    private static readonly Guid IInputCursorStaticsInteropIid = new("ac6f5065-90c4-46ce-beb7-05e138e54117");

    private static IntPtr _openHandHcursor;
    private static IntPtr _closedHandHcursor;

    private static readonly Lazy<InputCursor?> LazyOpenHandCursor = new(CreateOpenHandInputCursor);
    private static readonly Lazy<InputCursor?> LazyClosedHandCursor = new(CreateClosedHandInputCursor);
    private static readonly Lazy<InputCursor> LazyArrowCursor = new(() => InputSystemCursor.Create(InputSystemCursorShape.Arrow));
    private static readonly Lazy<InputCursor> LazySizeWeCursor = new(() => InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
    private static readonly Lazy<InputCursor> LazySizeNsCursor = new(() => InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth));

    public static InputCursor? OpenHandCursor => LazyOpenHandCursor.Value;
    public static InputCursor? ClosedHandCursor => LazyClosedHandCursor.Value;
    public static InputCursor ArrowCursor => LazyArrowCursor.Value;

    // 32x32 開いた手（Open Hand / Grab）ドット絵パターン
    // '.' = 透明, '#' = 黒アウトライン, 'W' = 白塗り, 'G' = 陰影
    private static readonly string[] OpenHandPattern =
    [
        "................................",
        "................................",
        "................................",
        "..............###...............",
        ".............#WWW#..............",
        ".........###.#WWW#.###..........",
        "........#WWW##WWW##WWW#.........",
        "........#WWW##WWW##WWW#.........",
        "........#WWW##WWW##WWW#..###....",
        "........#WWW##WWW##WWW#.#WWW#...",
        "........#WWW##WWW##WWW##WWW#....",
        ".........#WGG#WGG##WGG#WWW#.....",
        "....###..#WWW#WWW##WWW#WWW#.....",
        "...#WWW#.#WWWWWWWWWWWWWWWW#.....",
        "...#WWWW##WWWWWWWWWWWWWWWW#.....",
        "....#WWWW#WWWWWWWWWWWWWWWW#.....",
        ".....#WWWWWWWWWWWWWWWWWWWW#.....",
        ".....#WWWWWWWWWWWWWWWWWWWW#.....",
        "......#WWWWWWWWWWWWWWWWWW#......",
        "......#WWWWWWWWWWWWWWWWWW#......",
        ".......#WWWWWWWWWWWWWWWW#.......",
        ".......#WWWWWWWWWWWWWWWW#.......",
        "........#GGGGGGGGGGGGGG#........",
        "........#WWWWWWWWWWWWWW#........",
        "........################........",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
    ];

    // 32x32 掴む手（Closed Hand / Grabbing）ドット絵パターン
    private static readonly string[] ClosedHandPattern =
    [
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "...........###.###.###..........",
        "..........#WWW#WWW#WWW#.........",
        "......###.#WWW#WWW#WWW#.###.....",
        ".....#WWW##WGG#WGG#WGG##WWW#....",
        ".....#WWWW#WWW#WWW#WWW##WWW#....",
        ".....#WWWWWWWWWWWWWWWWWWWWW#....",
        "......#WWWWWWWWWWWWWWWWWWWW#....",
        "......#WWWWWWWWWWWWWWWWWWWW#....",
        ".......#WWWWWWWWWWWWWWWWWW#.....",
        ".......#WWWWWWWWWWWWWWWWWW#.....",
        "........#WWWWWWWWWWWWWWWW#......",
        "........#WWWWWWWWWWWWWWWW#......",
        ".........#WWWWWWWWWWWWWW#.......",
        ".........#GGGGGGGGGGGGGG#.......",
        ".........#WWWWWWWWWWWWWW#.......",
        ".........################.......",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
        "................................",
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    private static InputCursor? CreateOpenHandInputCursor()
    {
        try
        {
            _openHandHcursor = CreateCursorFromPattern(OpenHandPattern, 16, 16);
            var cursor = CreateFromHCURSOR(_openHandHcursor);
            if (cursor is not null) return cursor;
        }
        catch
        {
            // 生成失敗時はシステム標準の手カーソルへフォールバック
        }
        return InputSystemCursor.Create(InputSystemCursorShape.Hand);
    }

    private static InputCursor? CreateClosedHandInputCursor()
    {
        try
        {
            _closedHandHcursor = CreateCursorFromPattern(ClosedHandPattern, 16, 16);
            var cursor = CreateFromHCURSOR(_closedHandHcursor);
            if (cursor is not null) return cursor;
        }
        catch
        {
            // 生成失敗時はシステム標準カーソルへフォールバック
        }
        return InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }

    private static IntPtr CreateCursorFromPattern(string[] pattern, int hotspotX, int hotspotY)
    {
        const int size = 32;
        var pixels = new uint[size * size];

        // 最初にドロップシャドウを薄く敷き、その上から本体ピクセルを描画
        for (int y = 0; y < size; y++)
        {
            string row = y < pattern.Length ? pattern[y] : "";
            for (int x = 0; x < size; x++)
            {
                char ch = x < row.Length ? row[x] : '.';
                if (ch == '#' && x + 1 < size && y + 1 < size)
                {
                    pixels[(y + 1) * size + (x + 1)] = 0x48000000;
                }
            }
        }

        for (int y = 0; y < size; y++)
        {
            string row = y < pattern.Length ? pattern[y] : "";
            for (int x = 0; x < size; x++)
            {
                char ch = x < row.Length ? row[x] : '.';
                uint argb = ch switch
                {
                    '#' => 0xFF000000,
                    'W' => 0xFFFFFFFF,
                    'G' => 0xFFD0D0D0,
                    _ => 0u
                };
                if (argb != 0u)
                {
                    pixels[y * size + x] = argb;
                }
            }
        }

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = size,
            biHeight = -size, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr hbmColor = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
        if (hbmColor == IntPtr.Zero || bitsPtr == IntPtr.Zero)
        {
            if (hbmColor != IntPtr.Zero) DeleteObject(hbmColor);
            return IntPtr.Zero;
        }

        // 1bpp AND マスク (32x32 = 4バイト/行 * 32行 = 128バイト; 0 が不透明、1 が透明)
        var maskBytes = new byte[(size / 8) * size];
        for (int i = 0; i < maskBytes.Length; i++) maskBytes[i] = 0xFF;

        fixed (uint* src = pixels)
        {
            Buffer.MemoryCopy(src, (void*)bitsPtr, pixels.Length * 4L, pixels.Length * 4L);
        }

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if ((pixels[y * size + x] & 0xFF000000) != 0)
                {
                    int byteIdx = y * (size / 8) + (x / 8);
                    int bitMask = 1 << (7 - (x % 8));
                    maskBytes[byteIdx] &= (byte)~bitMask;
                }
            }
        }

        IntPtr hbmMask = CreateBitmap(size, size, 1, 1, maskBytes);
        if (hbmMask == IntPtr.Zero)
        {
            DeleteObject(hbmColor);
            return IntPtr.Zero;
        }

        try
        {
            var iconInfo = new ICONINFO
            {
                fIcon = 0, // カーソル
                xHotspot = hotspotX,
                yHotspot = hotspotY,
                hbmMask = hbmMask,
                hbmColor = hbmColor
            };
            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            DeleteObject(hbmColor);
            DeleteObject(hbmMask);
        }
    }

    private static InputCursor? CreateFromHCURSOR(IntPtr hcursor)
    {
        if (hcursor == IntPtr.Zero) return null;

        IntPtr interopPtr = IntPtr.Zero;

        try
        {
            var iid = IInputCursorStaticsInteropIid;

            // まず CsWinRT の ActivationFactory.Get を試行
            try
            {
                using var factoryObjRef = WinRT.ActivationFactory.Get("Microsoft.UI.Input.InputCursor");
                if (factoryObjRef is not null && factoryObjRef.TryAs(iid, out nint queriedPtr) == 0 && queriedPtr != IntPtr.Zero)
                {
                    interopPtr = queriedPtr;
                    return InvokeCreateFromHCursor(interopPtr, hcursor);
                }
            }
            catch
            {
                // combase フォールバックへ
            }

            const string classId = "Microsoft.UI.Input.InputCursor";
            int hr = WindowsCreateString(classId, classId.Length, out IntPtr hs);
            if (hr != 0 || hs == IntPtr.Zero) return null;

            try
            {
                hr = RoGetActivationFactory(hs, ref iid, out interopPtr);
                if (hr != 0 || interopPtr == IntPtr.Zero) return null;
                return InvokeCreateFromHCursor(interopPtr, hcursor);
            }
            finally
            {
                WindowsDeleteString(hs);
            }
        }
        finally
        {
            if (interopPtr != IntPtr.Zero)
                Marshal.Release(interopPtr);
        }
    }

    private static InputCursor? InvokeCreateFromHCursor(IntPtr interopPtr, IntPtr hcursor)
    {
        // IInspectable (6 slots: QueryInterface, AddRef, Release, GetIids, GetRuntimeClassName, GetTrustLevel) の次 = slot 6
        var vtable = *(IntPtr**)interopPtr;
        var createFromHCursor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtable[6];
        IntPtr cursorAbi = IntPtr.Zero;
        int hr = createFromHCursor(interopPtr, hcursor, &cursorAbi);
        if (hr != 0 || cursorAbi == IntPtr.Zero) return null;

        try
        {
            return InputCursor.FromAbi(cursorAbi);
        }
        finally
        {
            Marshal.Release(cursorAbi);
        }
    }

    public static void SetCursor(UIElement element, InputCursor? cursor)
    {
        ArgumentNullException.ThrowIfNull(element);
        ProtectedCursorProp?.SetValue(element, cursor);
    }

    public static void SetArrowCursor(UIElement element)
    {
        if (AttachedArrowElements.TryGetValue(element, out _)) return;
        AttachedArrowElements.Add(element, new object());
        SetCursor(element, ArrowCursor);
    }

    public static void AttachResizeCursor(UIElement element, bool isHorizontal)
    {
        SetCursor(element, isHorizontal ? LazySizeWeCursor.Value : LazySizeNsCursor.Value);
    }

    /// <summary>
    /// 要素へ「ホバーで開いた手 / 左押下で掴む手 / 離脱・ドロップで開いた手」のカーソル挙動を付与する
    /// </summary>
    public static void AttachGrabCursor(UIElement element, bool excludeInteractiveChildren = true)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (excludeInteractiveChildren)
            ApplyArrowToInteractiveDescendants(element);

        if (AttachedGrabElements.TryGetValue(element, out _))
        {
            SetCursor(element, OpenHandCursor);
            return;
        }
        AttachedGrabElements.Add(element, new object());

        SetCursor(element, OpenHandCursor);

        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(element).Properties.IsLeftButtonPressed)
            {
                if (excludeInteractiveChildren && IsInsideInteractiveChild(e.OriginalSource as DependencyObject, element))
                    return;

                SetCursor(element, ClosedHandCursor);
            }
        }), true);

        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            SetCursor(element, OpenHandCursor);
        }), true);

        element.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            SetCursor(element, OpenHandCursor);
        }), true);

        element.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            SetCursor(element, OpenHandCursor);
        }), true);

        element.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            SetCursor(element, OpenHandCursor);
        }), true);

        if (element is FrameworkElement fe)
        {
            fe.DropCompleted += (_, _) => SetCursor(element, OpenHandCursor);
        }
    }

    private static void ApplyArrowToInteractiveDescendants(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ButtonBase or ComboBox or TextBox or CheckBox or ToggleSwitch or Slider)
            {
                if (child is UIElement ui)
                    SetArrowCursor(ui);
                continue;
            }
            ApplyArrowToInteractiveDescendants(child);
        }
    }

    private static bool IsInsideInteractiveChild(DependencyObject? source, UIElement stopAt)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is ButtonBase or ComboBox or TextBox or CheckBox or ToggleSwitch or Slider)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }
}

