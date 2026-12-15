using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Stride.Core.Assets;
using Stride.GameStudio.Preview;

internal static class EditorWindowPositionChecks
{
    [StructLayout(LayoutKind.Sequential)] private record struct Bounds(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Bounds Screen, Work; public uint Flags; }
    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorCallback callback, nint data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);

    internal static void Run()
    {
        SetThreadDpiAwarenessContext(-4);
        var screens = new List<Bounds>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info)) screens.Add(info.Work);
            return true;
        }, 0);
        var destination = screens.Last();
        var temp = Path.Combine(Path.GetTempPath(), $"stride-window-{Guid.NewGuid():N}.sdpkg");
        var wanted = new Bounds(destination.Left + 42, destination.Top + 55, destination.Left + 642, destination.Top + 455);
        void Session(Action<Window, MaximizedWindowPlacement, PackageUserSettings> act)
        {
            var window = new Window { Left = screens[0].Left + 15, Top = screens[0].Top + 15, Width = 450, Height = 300,
                WindowStartupLocation = WindowStartupLocation.Manual, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
            var theme = new Stride.Core.Presentation.Themes.ThemeSelector();
            window.Resources.MergedDictionaries.Add(theme);
            window.Style = (Style)theme["WindowChromeStyle"];
            window.Show();
            var settings = new Package { FullPath = temp }.UserSettings;
            using var placement = new MaximizedWindowPlacement(window);
            try { act(window, placement, settings); }
            finally { window.Close(); }
        }
        void Verify(Window window, bool maximized)
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            GetWindowRect(new WindowInteropHelper(window).Handle, out var actual);
            // The existing maximized hook reserves one activation pixel for an auto-hidden taskbar.
            bool fits = maximized ? actual.Left - destination.Left is 0 or 1 && actual.Top - destination.Top is 0 or 1 &&
                destination.Right - actual.Right is 0 or 1 && destination.Bottom - actual.Bottom is 0 or 1 : actual == wanted;
            if (window.WindowState != (maximized ? WindowState.Maximized : WindowState.Normal) || !fits)
                throw new Exception($"Unexpected restored {window.WindowState} bounds {actual}, wanted {(maximized ? destination : wanted)}.");
        }
        try
        {
            Session((window, _, _) => CheckExternalActivation(window, screens[0]));
            Session((w, p, settings) =>
            {
                p.RememberPosition(settings);
                // First move to the other display, then resize there as a user would.
                var handle = new WindowInteropHelper(w).Handle;
                SetWindowPos(handle, 0, wanted.Left, wanted.Top, 0, 0, 0x15);
                w.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                SetWindowPos(handle, 0, wanted.Left, wanted.Top, 600, 400, 0x14);
                Verify(w, false);
            });
            Session((w, p, settings) =>
            {
                w.WindowState = WindowState.Maximized;
                p.RememberPosition(settings);
                Verify(w, false);
                w.WindowState = WindowState.Maximized;
                Verify(w, true);
                w.WindowState = WindowState.Minimized;
            });
            Session((w, p, settings) =>
            {
                p.RememberPosition(settings);
                Verify(w, true);
                w.WindowState = WindowState.Normal;
                Verify(w, false);
                if (screens.Count > 1)
                {
                    w.WindowState = WindowState.Maximized;
                    destination = screens[0];
                    SetWindowPos(new WindowInteropHelper(w).Handle, 0, destination.Left, destination.Top,
                        destination.Right - destination.Left, destination.Bottom - destination.Top, 0x14);
                    Verify(w, true);
                }
            });
            if (screens.Count > 1)
            {
                Session((w, p, settings) =>
                {
                    p.RememberPosition(settings);
                    Verify(w, true);
                    w.WindowState = WindowState.Normal;
                    GetWindowRect(new WindowInteropHelper(w).Handle, out var rect);
                    if (rect.Left < destination.Left || rect.Right > destination.Right ||
                        rect.Top < destination.Top || rect.Bottom > destination.Bottom)
                        throw new Exception("The normal restore rectangle stayed on the former monitor.");
                });
            }
            Console.WriteLine($"PASS window position across sessions on {screens.Count} connected display(s), including normal, maximized, a maximized monitor move and minimized close.");
        }
        finally { File.Delete(temp + ".user"); }
    }

    private static void CheckExternalActivation(Window window, Bounds monitor)
    {
        using var activation = new EditorWindowActivation(window);
        var handle = new WindowInteropHelper(window).Handle;
        GetWindowRect(handle, out var normal);
        window.WindowState = WindowState.Maximized;
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        GetWindowRect(handle, out var maximized);
        var other = new Window { Left = monitor.Left, Top = monitor.Top, Width = 80, Height = 80, Opacity = 0,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            other.Show();
            other.Activate();
            if (window.IsActive) throw new Exception("External activation check needs an inactive maximized window.");
            Bounds? intermediateMove = null;
            void Record(object? sender, EventArgs e)
            {
                GetWindowRect(handle, out var bounds);
                // WPF can announce a transient Normal state while Windows still pins the native bounds.
                if (bounds != maximized) intermediateMove ??= bounds;
            }
            window.LocationChanged += Record;
            window.SizeChanged += Record;
            window.StateChanged += Record;
            // An external caller uses a synchronous restore before directing input
            // to the editor. Pump the owning UI thread until the caller returns.
            var frame = new DispatcherFrame();
            var restore = Task.Run(() =>
            {
                try
                {
                    ShowWindow(handle, 9 /* SW_RESTORE */);
                    // Explicit Raise repeats the restore once its target has focus.
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    ShowWindow(handle, 9);
                }
                finally { window.Dispatcher.BeginInvoke(() => frame.Continue = false); }
            });
            Dispatcher.PushFrame(frame);
            restore.GetAwaiter().GetResult();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.LocationChanged -= Record;
            window.SizeChanged -= Record;
            window.StateChanged -= Record;
            GetWindowRect(handle, out var actual);
            if (intermediateMove.HasValue || actual != maximized || window.WindowState != WindowState.Maximized)
                throw new Exception($"Background activation moved the maximized window from {maximized} to {actual} via {intermediateMove} ({window.WindowState}).");
            window.WindowState = WindowState.Normal;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            GetWindowRect(handle, out actual);
            if (actual != normal) throw new Exception($"Restore after activation changed the normal bounds from {normal} to {actual}.");
            Console.WriteLine("PASS external restore during activation preserves maximized and normal bounds.");
        }
        finally { other.Close(); }
    }
}
