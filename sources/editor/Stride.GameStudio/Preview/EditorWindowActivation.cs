using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Stride.GameStudio.Preview;

// Some external input clients restore an inactive window while bringing it forward.
// Keep the main editor on its current monitor throughout that activation.
internal sealed class EditorWindowActivation : IDisposable
{
    private readonly Window owner;
    private readonly HwndSource source;
    private DispatcherOperation? pending;
    private WindowPlacement maximizedPlacement;

    internal EditorWindowActivation(Window owner)
    {
        this.owner = owner;
        source = (HwndSource)PresentationSource.FromVisual(owner);
        source.AddHook(WindowProc);
        RememberMaximized();
    }

    private void RememberMaximized()
    {
        if (!IsZoomed(source.Handle)) return;
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (GetWindowPlacement(source.Handle, ref placement)) maximizedPlacement = placement;
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int WindowPosChanging = 0x0046;
        if (message == 0x0047 /* WM_WINDOWPOSCHANGED */ && pending == null) RememberMaximized();
        // Raise may issue a second restore after it has already acquired focus.
        if (message != WindowPosChanging || owner.WindowState != WindowState.Maximized ||
            IsZoomed(hwnd) || IsIconic(hwnd) || (InSendMessageEx(0) & 1 /* ISMEX_SEND */) == 0)
            return 0;

        const uint NoSize = 1, NoMove = 2, NoActivate = 0x10, FrameChanged = 0x20;
        var pos = Marshal.PtrToStructure<WindowPos>(lParam);
        if ((pos.Flags & (NoSize | NoMove | NoActivate | FrameChanged)) != FrameChanged) return 0;
        var placement = maximizedPlacement;
        if (placement.Length == 0) return 0;

        // Windows has cleared WS_MAXIMIZE but has not moved the window yet. Keep its
        // visible bounds and let the caller's activation and input go through.
        pos.Flags |= NoMove | NoSize;
        Marshal.StructureToPtr(pos, lParam, false);
        pending ??= owner.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (!source.IsDisposed && !IsIconic(hwnd))
            {
                // Maximizing from the pinned bounds overwrites rcNormalPosition.
                // Once maximized, Windows accepts the original restore rectangle.
                ShowWindow(hwnd, 3 /* SW_MAXIMIZE */);
                placement.Show = 3;
                SetWindowPlacement(hwnd, ref placement);
            }
            pending = null;
        }));
        return 0;
    }

    public void Dispose()
    {
        pending?.Abort();
        if (!source.IsDisposed) source.RemoveHook(WindowProc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement { public int Length, Flags, Show, MinX, MinY, MaxX, MaxY, Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern uint InSendMessageEx(nint unused);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
}
