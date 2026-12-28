// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Stride.Core.Assets.Editor;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Avalonia.Services;
using Stride.GameStudio.Avalonia;

namespace Stride.Editor.Avalonia.ScreenshotTests;

/// <summary>
/// The program that <see cref="EditorScreenshotTests"/> starts for each scenario: Game Studio on Avalonia's headless platform,
/// drawn with Skia, without a window system.
/// </summary>
internal static class Program
{
    /// <param name="args">The scenario, and the folder for its games, its settings and its pictures.</param>
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is not [var scenarioName, var runDirectory] || !Scenarios.All.TryGetValue(scenarioName, out var scenario))
        {
            Console.Error.WriteLine($"usage: Stride.Editor.Avalonia.ScreenshotTests <{string.Join('|', Scenarios.All.Keys)}> <run folder>");
            return 2;
        }

        HarfBuzzBinding.BindNow();
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture;

        // Before anything reads the settings: the scenarios start from none, and leave the user's as they are
        EditorPath.UserDataPath = Directory.CreateDirectory(Path.Combine(runDirectory, "settings")).FullName;
        EditorSettings.Language.SetValue(SupportedLanguage.English);
        var projects = Directory.CreateDirectory(Path.Combine(runDirectory, "projects")).FullName;
        InternalSettings.TemplatesWindowDialogLastNewSessionTemplateDirectory.SetValue(projects);
        GlobalLogger.GlobalMessageLogged += message =>
        {
            if (message.Type >= LogMessageType.Warning)
                Console.WriteLine($"[{message.Type}] {message.Module}: {message.Text}");
        };

        var game = Directory.EnumerateFiles(projects, "*.slnx", SearchOption.AllDirectories).SingleOrDefault();
        App.Options = game is null ? new StartupOptions { NewProject = true } : new StartupOptions { InitialSessionPath = game };
        var editor = new HeadlessEditor(Directory.CreateDirectory(Path.Combine(runDirectory, "screenshots")).FullName);
        return AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont()
            // The code editor takes a font of the system: the same one everywhere here, for one set of baselines
            .With(new FontManagerOptions
            {
                FontFamilyMappings = new Dictionary<string, FontFamily>
                {
                    ["Consolas"] = new("avares://Stride.Editor.Avalonia.ScreenshotTests/Fonts#Liberation Mono"),
                },
            })
            .AfterSetup(_ => Dispatcher.UIThread.Post(async () => await editor.RunAsync(scenario)))
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }
}
