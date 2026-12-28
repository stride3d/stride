// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using MarkView.Avalonia;
using MarkView.Avalonia.Rendering;
using Stride.Assets;
using Stride.Assets.Editor;
using Stride.Assets.Editor.Avalonia.Templates;
using Stride.Assets.Templates;
using Stride.Core.Assets.Editor;
using Stride.Core.Assets.Editor.Components.Build;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Presentation.Avalonia.Drawing;
using Stride.Core.Presentation.Avalonia.Extensions;
using Stride.Core.Presentation.Avalonia.Services;
using Stride.Core.Presentation.Avalonia.Windows;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Settings;
using Stride.Core.Translation;
using Stride.Editor.Avalonia.Engine;
using Stride.Editor.Avalonia.Preview;
using Stride.Editor.Settings;
using Stride.Editor.Thumbnails;
using Dock.Controls.DeferredContentControl;
using Dock.Settings;
using Stride.GameStudio.Avalonia.Docking;
using Stride.GameStudio.Avalonia.Helpers;
using Stride.GameStudio.Avalonia.Services;
using Stride.GameStudio.Avalonia.Settings;
using Stride.GameStudio.Avalonia.ViewModels;
using Stride.GameStudio.Avalonia.Views;
using EditorSettings = Stride.Core.Assets.Editor.Settings.EditorSettings;

namespace Stride.GameStudio.Avalonia;

public partial class App : Application
{
    private static readonly Logger Log = GlobalLogger.GetLogger("GameStudio");

    /// <summary>
    /// What the command line asked: set by the desktop host (<c>Program</c>) before the application starts.
    /// </summary>
    public static StartupOptions Options { get; set; } = new();

    /// <summary>
    /// When non-null, called once after the main window is first loaded to notify the launcher
    /// that Game Studio has started. Set by <c>Program.cs</c> in the Desktop project.
    /// </summary>
    public static Action? LauncherNotifier;

    /// <summary>
    /// Starts a new editor process, to open another session once this one has loaded one (see <see cref="EditorProcessService"/>).
    /// Set by the desktop host; without one, the editor restarts in its own process.
    /// </summary>
    public static IEditorProcessLauncher? ProcessLauncher { get; set; }

    /// <summary>
    /// The marker written while the plugins of a session load (<see cref="PluginLoadingMarker"/>), set by the desktop host; none
    /// in tests and headless hosts.
    /// </summary>
    public static PluginLoadingMarker? LoadingMarker { get; set; }

    /// <summary>
    /// The extensions of the user (<see cref="EditorExtensionService"/>), which every session loads, set by the desktop host; none
    /// in tests and headless hosts.
    /// </summary>
    public static EditorExtensionService? Extensions { get; set; }

    private static EditorProcessService? processService;
    private IViewModelServiceProvider? serviceProvider;
    private MainViewModel? mainViewModel;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // The name of the application menu on macOS.
        Name = StrideGameStudio.EditorName;
        if (OperatingSystem.IsMacOS())
            MacDockIcon.Set(new Uri("avares://Stride.GameStudio.Avalonia/Assets/GameStudio.ico"));
        // The views of the panels and editors of the main window and of its floating windows
        DataTemplates.Add(new DockViewLocator());

        InitializePlugins();

        EditorSettings.Initialize();
        // The Remote settings, declared in the shared project: shown, though this editor deploys to no remote host yet
        RuntimeHelpers.RunClassConstructor(typeof(RemoteSettings).TypeHandle);
        InitializeLogging();
        InitializeLanguage();
        SetAccent(GameStudioEditorSettings.ThemeAccent.GetValue().ToAvaloniaColor());
        RequestedThemeVariant = ToThemeVariant(GameStudioEditorSettings.ThemeVariant.GetValue());
        // The icons are drawn for a light background
        ThemedIcons.Enable();
        GameStudioEditorSettings.ThemeAccent.ChangesValidated += ThemeAccent_ChangesValidated;
        GameStudioEditorSettings.ThemeVariant.ChangesValidated += ThemeVariant_ChangesValidated;
        // No fade-in of the panels: Dock can lose the end of it, which leaves a panel at 85% opacity
        DeferredContentPresentationSettings.RevealDuration = TimeSpan.Zero;
        // Floating windows of the OS, or drawn inside the main window; the setting applies to the next window that floats
        DockSettings.UseManagedWindows = GameStudioEditorSettings.FloatingWindowsInsideMainWindow.GetValue();
        GameStudioEditorSettings.FloatingWindowsInsideMainWindow.ChangesValidated += (_, _) => DockSettings.UseManagedWindows = GameStudioEditorSettings.FloatingWindowsInsideMainWindow.GetValue();
        return;

        void ThemeAccent_ChangesValidated(object? sender, ChangesValidatedEventArgs _)
        {
            if (sender is SettingsKey<Core.Mathematics.Color> setting)
            {
                SetAccent(setting.GetValue().ToAvaloniaColor());
            }
        }

        void ThemeVariant_ChangesValidated(object? sender, ChangesValidatedEventArgs _)
        {
            if (sender is SettingsKey<string> setting)
            {
                var accent = GetPalette()?.Accent ?? default;
                var variant = ToThemeVariant(setting.GetValue());
                // Following the system, either palette may show
                if (variant == ThemeVariant.Default)
                {
                    SetAccent(accent, ThemeVariant.Dark);
                    SetAccent(accent, ThemeVariant.Light);
                }
                else
                {
                    SetAccent(accent, variant);
                }
                RequestedThemeVariant = variant;
            }
        }

        ColorPaletteResources? GetPalette(ThemeVariant? variant = null)
        {
            var theme = Styles.OfType<FluentTheme>().FirstOrDefault();
            return theme?.Palettes[variant ?? ActualThemeVariant];
        }

        void SetAccent(Color accent, ThemeVariant? variant = null)
        {
            if (GetPalette(variant) is { } palette)
            {
                palette.Accent = accent;
            }
        }

        static ThemeVariant ToThemeVariant(string name) => name switch
        {
            GameStudioEditorSettings.ThemeLight => ThemeVariant.Light,
            GameStudioEditorSettings.ThemeSystem => ThemeVariant.Default,
            _ => ThemeVariant.Dark,
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        InitializeMarkdownViewer();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            RegisterProjectTemplates();
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;
            Restart();
            if (GetInitialSessionPath() is null)
            {
                // The project selection window is a dialog of the main window, which must be visible by then
                mainWindow.Opened += async (_, _) => await OpenInitialSessionAsync();
            }
            else
            {
                // The main window shows once the session it starts with has loaded: until then, only the windows of the loading
                // show (its progress, its questions), on their own. The lifetime shows its main window when it starts: it gets
                // it back right after.
                desktop.MainWindow = null;
                Dispatcher.UIThread.Post(async () =>
                {
                    desktop.MainWindow = mainWindow;
                    try
                    {
                        await OpenInitialSessionAsync();
                    }
                    finally
                    {
                        mainWindow.Show();
                    }
                });
            }
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            RegisterProjectTemplates();
            var mainView = new MainView();
            singleViewPlatform.MainView = mainView;
            Restart();
            mainView.Loaded += async (_, _) => await OpenInitialSessionAsync();
        }
    }

    /// <summary>
    /// Opens the session the editor starts with, if any (see <see cref="GetInitialSessionPath"/>), guarded against a crash loop.
    /// </summary>
    private async Task OpenInitialSessionAsync()
    {
        if (mainViewModel is not { } viewModel)
            return;
        try
        {
            await OfferSafeModeAfterCrashAsync(viewModel);
        }
        catch (Exception e)
        {
            Log.Error("The plugin loading markers could not be checked.", e);
        }
        if (GetInitialSessionPath() is { } initialPath)
            await viewModel.OpenInitialSessionAsync(initialPath);
        else
            // No session to open: the project selection window (its Cancel exits the editor)
            viewModel.SelectInitialProjectCommand.Execute();
    }

    /// <summary>
    /// When the last start died while plugins were loading (a marker left behind), offers once to start in safe mode, before
    /// any session opens. The question replaces the one about the startup session that failed to load.
    /// </summary>
    private static async Task OfferSafeModeAfterCrashAsync(MainViewModel viewModel)
    {
        if (LoadingMarker is not { } marker || marker.FindLeftBehind().Count == 0)
            return;
        if (await marker.OfferSafeModeAsync(viewModel.ServiceProvider.Get<IDialogService>()))
        {
            Options.EnableSafeMode();
            if (viewModel.ServiceProvider.TryGet<PluginService>() is { } pluginService)
                pluginService.SafeMode = true;
            viewModel.SafeModeBanner?.Update();
        }
        InternalSettings.LoadingStartupSession.SetValue(false);
        InternalSettings.Save();
    }

    /// <summary>
    /// Replaces the main view model (and the services that live with it) by a fresh one in this process, optionally opening a session.
    /// </summary>
    /// <remarks>
    /// Once this process has loaded a session, the next one opens in a new process instead (<see cref="EditorProcessService"/>),
    /// when the host can start one.
    /// </remarks>
    /// <param name="initialPath">The session to open, or null for an empty editor.</param>
    /// <param name="initialSession">Whether this is the session the editor starts with (it is then guarded against a crash loop).</param>
    /// <param name="selectProject">Whether to show the project selection window (File > New), when no path is given.</param>
    public void Restart(UFile? initialPath = null, bool initialSession = false, bool selectProject = false)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow!.DataContext = InitializeMainViewModel(initialPath, initialSession, selectProject);
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView!.DataContext = InitializeMainViewModel(initialPath, initialSession, selectProject);
        }
    }

    /// <summary>
    /// The session to open at startup: the command line, else the startup session of the settings, else the last session when
    /// the settings ask to reload it. None with <c>/NewProject</c>.
    /// </summary>
    internal static UFile? GetInitialSessionPath()
    {
        if (Options.NewProject)
            return null;
        if (!UPath.IsNullOrEmpty(Options.InitialSessionPath))
            return Options.InitialSessionPath;

        var startupSessionPath = GameStudioEditorSettings.StartupSession.GetValue();
        if (!UPath.IsNullOrEmpty(startupSessionPath))
            return startupSessionPath;

        if (EditorSettings.ReloadLastSession.GetValue())
        {
            var mru = RecentSessionsSettings.CreateMostRecentlyUsedFiles();
            return mru.MostRecentlyUsedFiles.FirstOrDefault()?.FilePath;
        }
        return null;
    }

    private MainViewModel InitializeMainViewModel(UFile? initialPath, bool initialSession, bool selectProject = false)
    {
        // The services of the previous editor go with it (the plugin service listens to the plugin registry)
        (serviceProvider?.TryGet<PluginService>())?.Dispose();
        serviceProvider = InitializeServiceProvider();

        var viewmodel = new MainViewModel(serviceProvider);
        mainViewModel = viewmodel;
        if (initialPath is not null)
        {
            if (initialSession)
                viewmodel.OpenInitialSessionCommand.Execute(initialPath);
            else
                viewmodel.OpenCommand.Execute(initialPath);
        }
        else if (selectProject)
        {
            viewmodel.SelectProjectCommand.Execute();
        }
        return viewmodel;
    }

    private static void InitializeMarkdownViewer()
    {
        // Global pipeline — applies to every MarkdownViewer in the app
        MarkdownViewerDefaults.Pipeline = new Markdig.MarkdownPipelineBuilder()
            .UseSupportedExtensions()
            .Build();

        // Global link handler — handles external links for every MarkdownViewer in the app
        MarkdownViewer.LinkClickedEvent.AddClassHandler<MarkdownViewer>(OnLinkClicked);

        static void OnLinkClicked(MarkdownViewer sender, LinkClickedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Url) { UseShellExecute = true });
            }
            catch
            {
                // Ignore failures to open browser
            }
        }
    }

    /// <summary>
    /// Loads the editor's own plugin assemblies: their module constructors register their plugins and their asset assemblies.
    /// The plugins of the companion packages of a session are discovered when the session loads them.
    /// </summary>
    /// <remarks>
    /// The editor references its own layers directly (this project's references); plugin packages are never referenced,
    /// they come as companions of the session's packages.
    /// </remarks>
    private static void InitializePlugins()
    {
        // The order of the registrations is the order of the module constructors: the view layers run the ones of the
        // layers below them first
        RuntimeHelpers.RunModuleConstructor(typeof(Core.Assets.Editor.Avalonia.StrideCoreEditorViewPlugin).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(typeof(Assets.Editor.Avalonia.StrideEditorViewPlugin).Module.ModuleHandle);

        // The command line options of the services
        StrideConfig.GraphicsDebugMode = Options.DebugEditorGraphics;
        var enableThumbnails = Options.EnableThumbnails;
        var disablePreview = Options.DisablePreview;

        // Thumbnails and previews render with a graphics device: without one (no driver on this machine), they are turned off
        // rather than taking the session down when it opens
        if (enableThumbnails || !disablePreview)
        {
            try
            {
                _ = Stride.Graphics.GraphicsAdapterFactory.DefaultAdapter;
            }
            catch (Exception e)
            {
                Log.Warning("No graphics device is available: thumbnails and asset previews are disabled.", e);
                enableThumbnails = false;
                disablePreview = true;
            }
        }

        GameStudioPreviewService.DisablePreview = disablePreview;
        OffscreenGameViewport.ForceReadback = Options.ViewportReadback;
        foreach (var plugin in AssetsPlugin.RegisteredPlugins.OfType<StrideEditorPlugin>())
            plugin.EnableThumbnailService = enableThumbnails;

        // Note: it doesn't have to be done here. The only constraint is to do it before AssetsPlugin.RegisteredPlugins is accessed for the first time.
        // So it could be delayed until after a window is opened and even display progress.
    }

    /// <summary>
    /// Registers the project templates (new game, code library, plugin, and the starters and samples once downloaded) shown by the
    /// new project windows, and the asset templates (the Add asset list) of the Stride package. Only the templates installed on
    /// this machine are scanned here; the missing content packages download in the background. An editor without templates
    /// still starts.
    /// </summary>
    private static void RegisterProjectTemplates()
    {
        try
        {
            DotNetNewTemplateBridge.RegisterProjectTemplates();
        }
        catch (Exception e)
        {
            Log.Warning("The project templates could not be loaded: the new project windows will be empty.", e);
        }
        try
        {
            // The asset assemblies are loaded by the plugins of the session, not by the template package
            StrideDefaultTemplates.LoadAssetTemplates(loadAssemblyReferences: false);
        }
        catch (Exception e)
        {
            Log.Warning("The asset templates could not be loaded: the Add asset list will be empty.", e);
        }
    }

    /// <summary>
    /// The source levels of the global loggers, from the settings, before anything creates them.
    /// </summary>
    private static void InitializeLogging()
    {
        foreach (var (module, level) in EditorSettings.GetModuleLevels(EditorSettings.SourceModuleLevels))
            GlobalLogger.SetModuleLevel(module, level);
    }

    /// <summary>
    /// The language of the editor, from the settings (the values of the shared settings file).
    /// </summary>
    private static void InitializeLanguage()
    {
        TranslationManager.Instance.CurrentLanguage = EditorSettings.Language.GetValue().GetCulture();
    }

    /// <summary>
    /// The services of one editor (one main view model): the shell registers them before a session opens, the plugins add theirs when it does.
    /// </summary>
    internal static ViewModelServiceProvider InitializeServiceProvider()
    {
        // The commands of the main menu and of the main window's shortcuts join each session through the shell's own plugin
        Commands.GameStudioCommandsPlugin.EnsureRegistered();
        var dispatcherService = DispatcherService.Create();
        var services = new List<object>
        {
            dispatcherService,
            // The plugins switched off per session are the user's, in the internal settings both editors read
            // (and safe mode, the marker of a start that dies while plugins load and the user's extensions, set by the desktop host)
            new PluginService(dispatcherService) { DisabledCompanions = DisabledEditorCompanionStore.CreateDefault(), SafeMode = Options.SafeMode, LoadingMarker = LoadingMarker, Extensions = Extensions },
            // The thumbnails are Avalonia bitmaps; the folder icon is a PNG embedded in this assembly (Resources/*.png)
            new Core.Assets.Editor.Avalonia.Services.ThumbnailDataFactory(typeof(App).Assembly),
            // Build project and Start project
            new MSBuildGameProjectBuilder(new BuildCrashRouting()),
            new GameProcessLauncher(),
            // Explore: show in the file manager, open with another program
            new FileExplorerService(),
        };
        // The clipboard belongs to the main window; there is none in a headless host
        if (DialogService.MainWindow?.Clipboard is { } clipboard)
            services.Add(new ClipboardService(clipboard));
        // One for the whole process: it knows whether a session was loaded before the editor restarted in place
        if (ProcessLauncher is { } launcher)
            services.Add(processService ??= new EditorProcessService(launcher, Options));
        var serviceProvider = new ViewModelServiceProvider(services);
        serviceProvider.RegisterService(new EditorDebugService(serviceProvider));
        // The notification bar of the main view: the dialog service shows the background operations there
        serviceProvider.RegisterService(new NotificationsViewModel(serviceProvider));
        serviceProvider.RegisterService(new EditorDialogService(serviceProvider) { ApplicationName = StrideGameStudio.EditorName });
        // The Template packages window of the start screen
        serviceProvider.RegisterService(new AvaloniaTemplatePackagesService(serviceProvider));
        serviceProvider.RegisterService(new AvaloniaAssetPackService(serviceProvider));
        return serviceProvider;
    }
}
