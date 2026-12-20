using System.Runtime.InteropServices;

namespace DraftOverlay.App;

/// <summary>A monitor, in physical pixels.</summary>
internal sealed record Screen(string Device, Win32.Rect Bounds, bool Primary, int Number)
{
    public override string ToString() => $"Display {Number}  ·  {Bounds.Width} × {Bounds.Height}{(Primary ? "  (main)" : "")}";
}

/// <summary>The few Windows functions WPF does not wrap.</summary>
internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public Rect(int left, int top, int width, int height) => (Left, Top, Right, Bottom) = (left, top, left + width, top + height);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    public const int GwlExStyle = -20;
    public const long WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExLayered = 0x80000, WsExNoActivate = 0x8000000;
    public const int WmNcHitTest = 0x84, WmMouseActivate = 0x21, WmHotKey = 0x312;
    public const nint HtTransparent = -1, MaNoActivate = 3;
    public const uint WdaExcludeFromCapture = 0x11;
    public const uint SwpNoActivate = 0x10;
    public static readonly nint HwndTopmost = -1;
    public const uint ModAlt = 1, ModControl = 2, ModNoRepeat = 0x4000;
    public const int SwRestore = 9;
    private const int SrcCopy = 0x00CC0020, MonitorPrimary = 1;

    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] public static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] public static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32")] public static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32")] public static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32")] public static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] public static extern nint GetDC(nint window);
    [DllImport("user32")] public static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] public static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] public static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] public static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32")] public static extern bool DeleteObject(nint item);
    [DllImport("gdi32")] public static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sx, int sy, int operation);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);

    private delegate bool MonitorCallback(nint monitor, nint dc, ref Rect bounds, nint data);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);

    /// <summary>A top-down 32-bit bitmap whose pixels can be read directly.</summary>
    public static nint CreateBitmap(nint dc, int width, int height, out nint pixels)
    {
        var info = new BitmapInfoHeader { Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        return CreateDIBSection(dc, ref info, 0, out pixels, 0, 0);
    }

    public static bool CopyScreen(nint target, nint screen, in Rect area) =>
        BitBlt(target, 0, 0, area.Width, area.Height, screen, area.Left, area.Top, SrcCopy);

    public static List<Screen> GetScreens()
    {
        var found = new List<(string Device, Rect Bounds, bool Primary)>();
        EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Rect _, nint _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(monitor, ref info)) found.Add((info.Device, info.Monitor, (info.Flags & MonitorPrimary) != 0));
            return true;
        }, 0);
        // Main display first, then left to right.
        return found.OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top)
            .Select((s, i) => new Screen(s.Device, s.Bounds, s.Primary, i + 1)).ToList();
    }
}
