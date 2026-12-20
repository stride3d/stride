// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.Components.Recovery;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Settings;
using Stride.Core.Translation;
using Stride.GameStudio.Avalonia.Helpers;

namespace Stride.GameStudio.Avalonia.Settings;

/// <summary>
/// The user settings of the Game Studio shell (the editor layers declare theirs in <see cref="EditorSettings"/>).
/// </summary>
internal static class GameStudioEditorSettings
{
    static GameStudioEditorSettings()
    {
        // Note: the name of this setting is based on the editor version, because we want to force displaying the release notes on a new version.
        StartupSession = new SettingsKey<UFile>("Interface/StartupSession" + StrideGameStudio.EditorVersion, EditorSettings.SettingsContainer, "")
        {
            DisplayName = $"{EditorSettings.Interface}/{Tr._p("Settings", "Default session to load")}"
        };
        // The theme of this editor, under keys of its own (the other editors keep theirs elsewhere), so not in EditorSettings
        ThemeAccent = new SettingsKey<Color>("Interface/Theme/Accent", EditorSettings.SettingsContainer, default(Color))
        {
            DisplayName = $"{EditorSettings.Interface}/{Tr._p("Settings", "Theme Accent")}",
        };
        // A name rather than an enum, so that a theme can be added without changing the setting, and a name this version
        // doesn't know stays in the settings file (it shows as Dark)
        ThemeVariant = new SettingsKey<string>("Interface/Theme/Variant", EditorSettings.SettingsContainer, ThemeDark)
        {
            DisplayName = $"{EditorSettings.Interface}/{Tr._p("Settings", "Theme Variant")}",
            Description = Tr._p("Settings", "Dark, Light (a preview: the colors of the editor are tuned for Dark), or System to follow the light or dark mode of the operating system."),
            GetAcceptableValues = () => [ThemeDark, ThemeLight, ThemeSystem],
        };
        // A way out on a system where the windows of the OS misbehave (the panels cannot leave the main window then)
        FloatingWindowsInsideMainWindow = new SettingsKey<bool>("Interface/FloatingWindowsInsideMainWindow", EditorSettings.SettingsContainer, false)
        {
            DisplayName = $"{EditorSettings.Interface}/{Tr._p("Settings", "Floating panels inside the main window")}",
        };
        // The user's shortcuts, by command identifier. Edited in the settings file for now: a display name without a category
        // keeps it out of the dialog
        ShortcutOverrides = new SettingsKey<Dictionary<string, string>>("Shortcuts/Overrides", EditorSettings.SettingsContainer, () => new Dictionary<string, string>())
        {
            DisplayName = "ShortcutOverrides",
        };
        // The recovery copies of the unsaved changes, kept outside of the project for a crash
        AutosaveEnabled = new SettingsKey<bool>("Autosave/Enabled", EditorSettings.SettingsContainer, true)
        {
            DisplayName = $"{Autosave}/{Tr._p("Settings", "Keep recovery copies of unsaved changes")}",
            Description = Tr._p("Settings", "Every few minutes, a copy of the unsaved changes is written outside of the project. If Game Studio closes unexpectedly, it offers to restore them the next time the project opens. The project's files are only written when you save."),
        };
        AutosaveIntervalMinutes = new SettingsKey<int>("Autosave/IntervalMinutes", EditorSettings.SettingsContainer, (int)SessionRecoveryService.DefaultInterval.TotalMinutes)
        {
            DisplayName = $"{Autosave}/{Tr._p("Settings", "Minutes between recovery copies")}",
            Description = Tr._p("Settings", "How often the recovery copies of the unsaved changes are written, in minutes (at least 1)."),
        };
    }

    /// <summary>
    /// The session to open at startup when no path is given on the command line.
    /// </summary>
    public static SettingsKey<UFile> StartupSession { get; }

    public static SettingsKey<Color> ThemeAccent { get; }

    /// <summary>
    /// The name of the theme variant: <see cref="ThemeDark"/>, <see cref="ThemeLight"/> or <see cref="ThemeSystem"/>.
    /// </summary>
    public static SettingsKey<string> ThemeVariant { get; }

    public const string ThemeDark = "Dark";

    public const string ThemeLight = "Light";

    public const string ThemeSystem = "System";

    /// <summary>
    /// Whether a floating panel or editor is drawn inside the main window rather than in a window of its own.
    /// </summary>
    public static SettingsKey<bool> FloatingWindowsInsideMainWindow { get; }

    /// <summary>
    /// The shortcuts the user gave to commands, or took from them: a command identifier ("Stride.File.Save") to a shortcut
    /// ("Ctrl+Alt+S"), or to "None" (or nothing) for none. They come before the default shortcuts of the editor and of the
    /// plugins (<see cref="Core.Assets.Editor.Commands.CommandGestureBindings"/>); a command that is not loaded is skipped.
    /// </summary>
    public static SettingsKey<Dictionary<string, string>> ShortcutOverrides { get; }

    /// <summary>
    /// Gets the category of the autosave settings.
    /// </summary>
    public static string Autosave => Tr._p("Settings", "Autosave");

    /// <summary>
    /// Whether recovery copies of the unsaved changes of the session are kept outside of the project (<see cref="SessionRecoveryService"/>).
    /// </summary>
    public static SettingsKey<bool> AutosaveEnabled { get; }

    /// <summary>
    /// The minutes between two recovery copies; values below 1 count as 1.
    /// </summary>
    public static SettingsKey<int> AutosaveIntervalMinutes { get; }

    /// <summary>
    /// Gets the time between two recovery copies from <see cref="AutosaveIntervalMinutes"/>.
    /// </summary>
    public static TimeSpan GetAutosaveInterval() => TimeSpan.FromMinutes(Math.Max(1, AutosaveIntervalMinutes.GetValue()));
}
