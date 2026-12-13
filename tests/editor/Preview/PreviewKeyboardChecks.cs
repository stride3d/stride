using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Stride.Core.Presentation.Controls;
using Stride.GameStudio.Preview;

internal static class PreviewKeyboardChecks
{
    internal static void Run()
    {
        using var first = Window("first preview owner");
        using var second = Window("second preview owner");
        var parent = new Grid();
        var other = new Grid();
        first.RootVisual = parent;
        second.RootVisual = other;
        Drain();
        CheckDormantWatcher(parent);

        {
            using var child = Window("hosted native preview");
            var host = new GameEngineHost(child.Handle);
            var sink = (IKeyboardInputSink)host;
            bool nested = false;
            // SetWindowLong synchronously sends WM_STYLECHANGED inside Stride's Attach.
            // Deliver the second load notification while the first attach is on the stack.
            child.AddHook((nint hwnd, int msg, nint w, nint l, ref bool handled) =>
            {
                if (msg == 0x007d && !nested)
                {
                    nested = true;
                    host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, host));
                }
                return 0;
            });
            parent.Children.Add(host);
            Drain();
            if (!nested) throw new Exception("The keyboard attach was not reentered.");
                if (sink.KeyboardInputSite?.Sink != host) throw new Exception("No live preview keyboard site.");
                for (int i = 0; i < 20; i++)
                {
                    host.Visibility = Visibility.Collapsed;
                    if (sink.KeyboardInputSite != null) throw new Exception("Hidden preview retained a site.");
                    // Exercise an existing registration on the previous owner as well.
                    ((IKeyboardInputSink)second).RegisterKeyboardInputSink(host);
                    host.Visibility = Visibility.Visible;
                    var site = sink.KeyboardInputSite;
                    host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, host));
                    if (site?.Sink != host || site != sink.KeyboardInputSite) throw new Exception("Load replaced the current site.");
                }
                parent.Children.Remove(host);
                Drain();
                other.Children.Add(host);
                Drain();
                if (sink.KeyboardInputSite?.Sink != host) throw new Exception("Reparented preview lost keyboard routing.");
                host.Dispose();
                other.Children.Remove(host);
                Drain();
                if (sink.KeyboardInputSite != null) throw new Exception("Disposed preview retained its keyboard site.");
        }
        Console.WriteLine("PASS native keyboard reentry, visibility cycles, stale site, window transfer and disposal.");
    }

    private static void CheckDormantWatcher(Grid parent)
    {
        var field = new Stride.Core.Presentation.Controls.TextBox();
        var watcher = new Stride.Core.Presentation.Core.DependencyPropertyWatcher(field);
        int changes = 0;
        watcher.RegisterValueChangedHandler(System.Windows.Controls.TextBox.TextProperty, (_, _) => changes++);
        field.Text = "before";
        field.Text = "detached";
        if (changes != 0) throw new Exception("A never-loaded preview control retained its property subscription.");
        parent.Children.Add(field);
        Drain();
        field.Text = "visible";
        if (changes != 1) throw new Exception("Showing the control did not restore exactly one property subscription.");
        parent.Children.Remove(field);
        Drain();
        watcher.Detach();
    }

    private static HwndSource Window(string title) => new(new HwndSourceParameters(title)
        { WindowStyle = unchecked((int)0x90000000), PositionX = -15000, PositionY = -15000, Width = 64, Height = 64 });
    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}
