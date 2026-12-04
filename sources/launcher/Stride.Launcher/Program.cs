// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Stride.Core.Presentation.Avalonia.Services;

namespace Stride.Launcher;

internal sealed class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Before Avalonia and Skia start, which load the system HarfBuzz on Linux
        HarfBuzzBinding.BindNow();
        return (int)Launcher.Main(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// Returns the folder the launcher is installed in (single-file: not the one its content is extracted to).
    /// </summary>
    internal static string GetExecutableDirectory() => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    /// <summary>
    /// Runs the UI loop until <paramref name="appMain"/>'s token is cancelled, on a new <typeparamref name="TApp"/>, or on the
    /// launcher's app when it already started: Avalonia sets up one app per process.
    /// </summary>
    internal static void RunNewApp<TApp>(Func<App, CancellationToken> appMain, string[]? args = null)
        where TApp : App, new()
    {
        if (Application.Current is not App current)
        {
            var app = (App)AppBuilder.Configure<TApp>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace()
                .SetupWithClassicDesktopLifetime(args ?? [], x => x.ShutdownMode = ShutdownMode.OnExplicitShutdown)
                .Instance!;
            app.Run(appMain(app));
        }
        else
        {
            Dispatcher.UIThread.Invoke(() =>
            {
                // First hide the main window
                ((IClassicDesktopStyleApplicationLifetime?)current.ApplicationLifetime)?.MainWindow?.Hide();
                current.Run(appMain(current));
            });
        }
    }
}
