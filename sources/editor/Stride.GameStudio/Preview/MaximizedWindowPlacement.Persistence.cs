using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Stride.Core.Settings;

namespace Stride.GameStudio.Preview;

internal sealed partial class MaximizedWindowPlacement
{
    private static readonly SettingsKey<string> LayoutKey = new("Preview/Appearance/MainWindowPlacement", PackageUserSettings.SettingsContainer, "")
    {
        DisplayName = "GameStudio window placement",
        Description = "Last monitor, normal window bounds and maximized state of this project's editor on this computer."
    };
    private sealed record Layout(string Monitor, int X, int Y, int Width, int Height, uint Dpi,
        int WorkWidth, int WorkHeight, bool Maximized);
    private PackageUserSettings? preferences;
    private Layout? saved, pending, lastVisible;

    // Called by the existing editor timer. Save once the move settles, or immediately on close.
    internal void RememberPosition(PackageUserSettings settings)
    {
        if (source.IsDisposed || IsIconic(source.Handle)) return;
        if (preferences != settings)
        {
            preferences = settings;
            saved = pending = null;
            var json = settings.GetValue(LayoutKey);
            if (!string.IsNullOrEmpty(json))
            {
                try { saved = JsonSerializer.Deserialize<Layout>(json); }
                catch (JsonException) { } // Start from the visible window if an older preference is unreadable.
                if (saved is { Monitor.Length: > 0, Width: > 0, Height: > 0, Dpi: > 0 } && Capture() != saved)
                    Restore(saved);
            }
        }
        var current = Capture();
        if (current != null) lastVisible = current;
        if (current == pending) Persist(current);
        pending = current;
    }

    private void Closing(object? sender, CancelEventArgs e) => SavePosition();

    private void TrackVisibleBounds(object? sender, EventArgs e)
    {
        if (preferences != null && Capture() is { } layout) lastVisible = layout;
    }

    private void SavePosition()
    {
        if (preferences != null)
        {
            pending = lastVisible = Capture() ?? lastVisible ?? pending;
            Persist(pending);
        }
    }

    private void Persist(Layout? layout)
    {
        if (layout == null || layout == saved || preferences == null) return;
        preferences.SetValue(LayoutKey, JsonSerializer.Serialize(layout));
        if (preferences.Save()) saved = layout;
        else GlobalLogger.GetLogger("Game Studio appearance").Warning("Could not save the GameStudio window position.");
    }

    private Layout? Capture()
    {
        if (source.IsDisposed || IsIconic(source.Handle) || !GetWindowRect(source.Handle, out var rect)) return null;
        var monitor = MonitorFromRect(ref rect, 2);
        if (!ReadMonitor(monitor, out var current)) return null;
        bool maximized = IsZoomed(source.Handle);
        var origin = current.Work;
        var normalMonitor = monitor;
        if (maximized)
        {
            var placement = new WindowPlacement { Size = Marshal.SizeOf<WindowPlacement>() };
            if (!GetWindowPlacement(source.Handle, ref placement)) return null;
            // rcNormalPosition is in workspace coordinates. It can still belong to
            // the previous monitor after the maximized window moves to another one.
            rect = placement.Normal;
            normalMonitor = MonitorFromRect(ref rect, 2);
            if (!ReadMonitor(normalMonitor, out var normal)) return null;
            origin = normal.Monitor;
        }
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return null;
        return new(current.Device, rect.Left - origin.Left, rect.Top - origin.Top,
            rect.Right - rect.Left, rect.Bottom - rect.Top, MonitorDpi(normalMonitor),
            current.Work.Right - current.Work.Left, current.Work.Bottom - current.Work.Top, maximized);
    }

    private void Restore(Layout layout)
    {
        nint target = 0;
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            if (!ReadMonitor(monitor, out var info) || info.Device != layout.Monitor) return true;
            target = monitor;
            return false;
        }, 0);
        if (target == 0) target = MonitorFromWindow(source.Handle, 2);
        if (!ReadMonitor(target, out var dest)) return;
        int workWidth = dest.Work.Right - dest.Work.Left, workHeight = dest.Work.Bottom - dest.Work.Top;
        if (workWidth <= 0 || workHeight <= 0) return;
        uint dpi = MonitorDpi(target);
        int Scaled(int value) => (int)Math.Clamp(Math.Round((double)value * dpi / layout.Dpi), int.MinValue, int.MaxValue);
        int width = Math.Max(1, Scaled(layout.Width)), height = Math.Max(1, Scaled(layout.Height));
        int x = Scaled(layout.X), y = Scaled(layout.Y);
        if (dest.Device != layout.Monitor || dpi != layout.Dpi || workWidth != layout.WorkWidth || workHeight != layout.WorkHeight)
        {
            width = Math.Min(width, workWidth);
            height = Math.Min(height, workHeight);
            x = Math.Clamp(x, 0, workWidth - width);
            y = Math.Clamp(y, 0, workHeight - height);
        }
        // Use workspace coordinates with SetWindowPlacement. Move the normal window
        // first so maximizing uses the saved display, even if the editor started maximized.
        var placement = new WindowPlacement { Size = Marshal.SizeOf<WindowPlacement>(), Show = 4 /* SW_SHOWNOACTIVATE */,
            MinX = -1, MinY = -1, MaxX = -1, MaxY = -1,
            Normal = new() { Left = dest.Monitor.Left + x, Top = dest.Monitor.Top + y,
                Right = dest.Monitor.Left + x + width, Bottom = dest.Monitor.Top + y + height } };
        Owner.WindowState = System.Windows.WindowState.Normal;
        // GameStudio caps normal dimensions against the startup monitor as well.
        Owner.MaxWidth = workWidth * 96.0 / dpi;
        Owner.MaxHeight = workHeight * 96.0 / dpi;
        if (!SetWindowPlacement(source.Handle, ref placement)) return;
        // WPF can resize the normal rectangle during the destination DPI transition.
        // Reapply the requested bounds once the HWND belongs to that display.
        if (GetWindowRect(source.Handle, out var actual) &&
            (actual.Left != dest.Work.Left + x || actual.Top != dest.Work.Top + y ||
             actual.Right - actual.Left != width || actual.Bottom - actual.Top != height))
            SetWindowPlacement(source.Handle, ref placement);
        if (layout.Maximized) Owner.WindowState = System.Windows.WindowState.Maximized;
    }

    private static bool ReadMonitor(nint monitor, out MonitorInfo info)
    {
        info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(monitor, ref info);
    }

    private static uint MonitorDpi(nint monitor) =>
        GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi : 96;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement { public int Size, Flags, Show, MinX, MinY, MaxX, MaxY; public NativeRect Normal; }
    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorCallback callback, nint data);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
}
