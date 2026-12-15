using System.Windows.Threading;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Presentation.Themes;
using Stride.Core.Settings;
using Stride.GameStudio.View;

namespace Stride.GameStudio.Preview;

internal sealed class PreviewAppearance : IDisposable
{
    internal static readonly SettingsKey<EditorStatusBarMode> StatusBarMode = new("Preview/Appearance/StatusBar", EditorSettings.SettingsContainer, EditorStatusBarMode.Compact)
    {
        DisplayName = $"{ThemesSettings.Themes}/Status bar",
        Description = "Theme shows progress and selection counts in a compact row using the current theme. Hidden removes that row. Accent uses the editor accent colour with the original row layout."
    };

    private readonly GameStudioWindow window;
    private readonly PropertyGridClicks properties;
    private readonly EditorAccent accent;
    private readonly MaximizedWindowPlacement placement;
    private readonly EditorWindowActivation activation;
    private readonly StatusBarChrome? status;
    private readonly DispatcherTimer timer;
    private readonly AssetBuilderDebugHistory buildHistory = new();

    internal PreviewAppearance(GameStudioWindow window)
    {
        this.window = window;
        status = StatusBarChrome.Find(window);
        accent = new(window);
        placement = new(window);
        activation = new(window);
        properties = new(window, window.Editor.Session.ActiveAssetView);
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, Refresh, window.Dispatcher);
        Refresh(this, EventArgs.Empty);
    }

    private void Refresh(object? sender, EventArgs args)
    {
        if (!window.Editor.Session.IsSceneSyncPlaying) CollectibleScriptLoader.Sweep(window.Editor.Session);
        buildHistory.Refresh(window.Editor.Session);
        accent.Apply(EditorAccent.Colour.GetValue());
        status?.Apply(StatusBarMode.GetValue(), accent.IsCustom);
        if (ProjectSourceFolders.FindGameProject(window.Editor.Session)?.UserSettings is { } settings)
            placement.RememberPosition(settings);
    }

    public void Dispose()
    {
        timer.Stop();
        timer.Tick -= Refresh;
        properties.Dispose();
        activation.Dispose();
        placement.Dispose();
        accent.Dispose();
        status?.Dispose();
    }
}
