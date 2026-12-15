using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Stride.GameStudio.Preview;

// GameStudio 4.4.1 sets MaxWidth/MaxHeight from the previous work area. A move
// between monitors can leave WindowState maximized throughout the operation.
internal sealed partial class MaximizedWindowPlacement : IDisposable
{
    private readonly HwndSource source;
    private bool adjusting;
    public Window Owner { get; }

    internal MaximizedWindowPlacement(Window owner)
    {
        Owner = owner;
        source = (HwndSource)PresentationSource.FromVisual(owner);
        source.AddHook(WindowProc);
        Owner.Closing += Closing;
        Owner.LocationChanged += TrackVisibleBounds;
        Owner.StateChanged += TrackVisibleBounds;
        Owner.SizeChanged += TrackVisibleBounds;
    }

    public void Dispose()
    {
        SavePosition();
        Owner.Closing -= Closing;
        Owner.LocationChanged -= TrackVisibleBounds;
        Owner.StateChanged -= TrackVisibleBounds;
        Owner.SizeChanged -= TrackVisibleBounds;
        if (!source.IsDisposed) source.RemoveHook(WindowProc);
    }

    private const int WindowPosChanging = 0x0046;
    private const uint NoSize = 1, NoMove = 2;

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WindowPosChanging || adjusting || !IsZoomed(hwnd)) return 0;
        var pos = Marshal.PtrToStructure<WindowPos>(lParam);
        if ((pos.Flags & (NoMove | NoSize)) == (NoMove | NoSize) || !GetWindowRect(hwnd, out var current)) return 0;
        int x = (pos.Flags & NoMove) == 0 ? pos.X : current.Left;
        int y = (pos.Flags & NoMove) == 0 ? pos.Y : current.Top;
        int width = (pos.Flags & NoSize) == 0 ? pos.Width : current.Right - current.Left;
        int height = (pos.Flags & NoSize) == 0 ? pos.Height : current.Bottom - current.Top;
        if (width <= 0 || height <= 0) return 0;
        var proposed = new NativeRect { Left = x, Top = y, Right = x + width, Bottom = y + height };
        var monitor = MonitorFromRect(ref proposed, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info) || GetDpiForMonitor(monitor, 0, out uint dpiX, out uint dpiY) != 0 ||
            dpiX == 0 || dpiY == 0) return 0;

        var work = info.Work;
        // An auto-hidden taskbar can report the full monitor as the work area.
        // Leave its activation pixel on the edge registered for this monitor.
        var bar = new AppBarData { Size = Marshal.SizeOf<AppBarData>(), Rect = info.Monitor };
        for (uint edge = 0; edge < 4; edge++)
        {
            bar.Edge = edge;
            if (SHAppBarMessage(0x000b /* ABM_GETAUTOHIDEBAREX */, ref bar) == 0) continue;
            switch (edge)
            {
                case 0 when work.Left == info.Monitor.Left: work.Left++; break;
                case 1 when work.Top == info.Monitor.Top: work.Top++; break;
                case 2 when work.Right == info.Monitor.Right: work.Right--; break;
                case 3 when work.Bottom == info.Monitor.Bottom: work.Bottom--; break;
            }
        }

        adjusting = true;
        try
        {
            int targetWidth = work.Right - work.Left, targetHeight = work.Bottom - work.Top;
            Owner.MaxWidth = targetWidth * 96.0 / dpiX;
            Owner.MaxHeight = targetHeight * 96.0 / dpiY;
            // Amend this placement before Windows commits it. Leave the restore
            // rectangle and WPF's normal move, DPI and state notifications intact.
            if (x != work.Left || y != work.Top || width != targetWidth || height != targetHeight)
            {
                pos.X = work.Left;
                pos.Y = work.Top;
                pos.Width = targetWidth;
                pos.Height = targetHeight;
                pos.Flags &= ~(NoMove | NoSize);
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        finally { adjusting = false; }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size; public NativeRect Monitor, Work; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData { public int Size; public nint Window; public uint Callback, Edge; public NativeRect Rect; public nint Param; }

    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("shell32.dll")] private static extern nuint SHAppBarMessage(uint message, ref AppBarData data);
}
