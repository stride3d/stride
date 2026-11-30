// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using MarkView.Avalonia;
using MarkView.Avalonia.Rendering;
using Stride.Core.Presentation.Avalonia.Services;
using Stride.Core.Presentation.Avalonia.Windows;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Launcher.Assets.Localization;
using Stride.Launcher.Services;
using Stride.Launcher.ViewModels;
using Stride.Launcher.Views;

namespace Stride.Launcher;

public partial class App : Application
{
    internal readonly CancellationTokenSource cts = new();

    internal MainWindow? MainWindow { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // The name of the application menu on macOS.
        Name = Launcher.ApplicationName;
        if (OperatingSystem.IsMacOS())
        {
            // Its first item, in the place of the About Avalonia that Avalonia puts there when the application has no menu
            var about = new NativeMenuItem(string.Format(Strings.MenuAbout, Launcher.ApplicationName));
            about.Click += (_, _) => _ = MessageBox.ShowAsync(Launcher.ApplicationName, $"{Launcher.ApplicationName} {SelfUpdater.DisplayVersion}",
                IDialogService.GetButtons(MessageBoxButton.OK), MessageBoxImage.Information, DialogService.ActiveWindow);
            NativeMenu.SetMenu(this, new NativeMenu { about });
            if (DesktopEntry.IconPng() is { } icon)
                MacDockIcon.Set(icon);
        }
        RequestedThemeVariant = GetSavedThemeVariant();

#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        InitializeMarkdownViewer();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = MainWindow = new()
            {
                DataContext = InitializeMainViewModel()
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            // don't remove; also used by visual designer.
            singleViewPlatform.MainView = new MainView
            {
                DataContext = InitializeMainViewModel()
            };
        }
    }

    /// <summary>
    /// Applies a <see cref="LauncherSettings.ThemeVariant"/> value to the running launcher.
    /// </summary>
    internal static void ApplyThemeVariant(string themeVariant)
    {
        if (Current is { } app)
            app.RequestedThemeVariant = ToThemeVariant(themeVariant);
    }

    /// <summary>
    /// Dark unless the variant is Light or System: the light variant isn't tuned yet.
    /// </summary>
    private static ThemeVariant ToThemeVariant(string? themeVariant) => themeVariant?.ToLowerInvariant() switch
    {
        "light" => ThemeVariant.Light,
        "system" => ThemeVariant.Default,
        _ => ThemeVariant.Dark,
    };

    private static ThemeVariant GetSavedThemeVariant()
    {
        try
        {
            return ToThemeVariant(LauncherSettings.ThemeVariant);
        }
        catch (Exception)
        {
            // Also used by the crash report: unreadable settings mustn't stop it
            return ThemeVariant.Dark;
        }
    }

    private static MainViewModel InitializeMainViewModel()
    {
        return new(InitializeServiceProvider());
    }

    private static void InitializeMarkdownViewer()
    {
        // Global pipeline — applies to every MarkdownViewer in the app
        MarkdownViewerDefaults.Pipeline = new Markdig.MarkdownPipelineBuilder()
            .UseSupportedExtensions()
            .UseAbbreviations()
            .UseAlertBlocks()
            .UseFigures()
            .UseFootnotes()
            .UseMediaLinks()
            .Build();

        // Global extensions — applies to every MarkdownViewer in the app
        MarkdownViewerDefaults.Extensions.AddTextMateHighlighting();
        MarkdownViewerDefaults.Extensions.AddSvg();
        MarkdownViewerDefaults.Extensions.AddMermaid();
#if DEBUG
        // The release notes previewed from a local file (/previewreleasenotes) have local images; the published ones come over https
        MarkdownViewerDefaults.Extensions.Add(new LocalImages());
#endif

        // Global link handler — handles external links for every MarkdownViewer in the app
        MarkdownViewer.LinkClickedEvent.AddClassHandler<MarkdownViewer>(OnLinkClicked);

        static void OnLinkClicked(MarkdownViewer sender, LinkClickedEventArgs e)
        {
            try
            {
                var url = e.Url.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    ? e.Url[..^3] + ".html"
                    : e.Url;
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                // Ignore failures to open browser
            }
        }
    }

    private static ViewModelServiceProvider InitializeServiceProvider()
    {
        var dispatcherService = DispatcherService.Create();
        var services = new object[]
        {
            dispatcherService,
            new DialogService(dispatcherService) { ApplicationName = Launcher.ApplicationName },
            new LauncherSettingsService(),
        };
        return new ViewModelServiceProvider(services);
    }
}

// This app is used for the crash report or for the notification when an instance is already running
internal sealed class MinimalApp : App
{
    public override void OnFrameworkInitializationCompleted() { }
}
