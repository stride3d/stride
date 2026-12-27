// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia.Controls;
using Avalonia.VisualTree;
using Stride.Assets.Editor.Avalonia.Templates;
using Stride.Assets.Editor.Avalonia.Views;
using Stride.Assets.Editor.Templates;
using Stride.Assets.Presentation.ViewModels;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets.Editor.Avalonia.Views;
using Stride.Core.Presentation.Avalonia.Controls;
using Stride.Editor.Avalonia.Engine;
using Stride.GameStudio.Avalonia.ViewModels;
using Stride.GameStudio.Avalonia.Views;

namespace Stride.Editor.Avalonia.ScreenshotTests;

/// <summary>
/// What each test does in Game Studio, which starts without a session: the project selection window opens first.
/// </summary>
internal static class Scenarios
{
    private static readonly Guid NewGameTemplateId = new("81d2adea-37b1-4711-834c-0d73a05c206c");

    public static IReadOnlyDictionary<string, Func<HeadlessEditor, Task>> All { get; } = new Dictionary<string, Func<HeadlessEditor, Task>>
    {
        [nameof(StartWindow)] = StartWindow,
        [nameof(NewGame)] = NewGame,
        [nameof(ScriptEditor)] = ScriptEditor,
    };

    private static async Task StartWindow(HeadlessEditor editor)
    {
        var window = await SelectNewGameAsync(editor);
        var browser = window.FindControl<TemplateBrowserView>("Browser")!;
        // The groups depend on the template packages of the machine, the location on its folders
        await editor.CaptureAsync(window, "start-window", browser.FindControl<TreeView>("Groups")!, window.FindControl<TextBox>("LocationBox")!);
    }

    private static async Task NewGame(HeadlessEditor editor)
    {
        var window = await CreateGameAsync(editor);
        await editor.CaptureAsync(window, "new-game");
    }

    private static async Task ScriptEditor(HeadlessEditor editor)
    {
        var window = await CreateGameAsync(editor);
        var session = ((MainViewModel)window.DataContext!).Session!;

        // As a double-click in the asset view
        session.AssetCollection.SelectAssets([session.AllAssets.OfType<ScriptSourceFileViewModel>().Single(x => x.Name == "BasicCameraController")]);
        await editor.WaitForAsync("the script to be selected", () => session.EditSelectedContentCommand.IsEnabled);
        session.EditSelectedContentCommand.Execute();

        // The text shows first, its colors a little later
        await editor.WaitForAsync("the colors of the script", () =>
        {
            var textView = window.GetVisualDescendants().OfType<ScriptSourceFileEditorView>().SingleOrDefault()?
                .GetVisualDescendants().OfType<CodeTextEditor>().SingleOrDefault()?.TextArea.TextView;
            return textView is { VisualLinesValid: true }
                && textView.VisualLines.SelectMany(x => x.Elements).Select(x => x.TextRunProperties.ForegroundBrush?.ToString()).Distinct().Count() >= 3;
        });
        await editor.WaitForIdleAsync(window);
        await editor.CaptureAsync(window, "script-editor");
    }

    private static async Task<ProjectSelectionWindow> SelectNewGameAsync(HeadlessEditor editor)
    {
        var window = await editor.WaitForWindowAsync<ProjectSelectionWindow>();
        // The samples that this machine misses: the scenarios don't use them, and their progress shows in the window.
        // This also cancels the scan of the packages of other authors, which can take minutes to notice: no wait for that one.
        _ = DotNetNewTemplateBridge.CancelContentDownloadAsync();
        await DotNetNewTemplateBridge.ContentDownload;

        var templates = window.Templates!;
        templates.SelectedGroup = templates.NewProjectGroup.SubGroups.Single(x => x.Name == "General");
        templates.SelectedTemplate = templates.Templates.Single(x => x.Id == NewGameTemplateId);
        return window;
    }

    /// <summary>
    /// Creates a game for Windows, whatever the system, so that the pictures are the same everywhere.
    /// </summary>
    private static async Task<MainWindow> CreateGameAsync(HeadlessEditor editor)
    {
        var selection = await SelectNewGameAsync(editor);
        await editor.ClickAsync(selection, "SelectButton");

        var parameters = await editor.WaitForWindowAsync<DotNetNewTemplateParametersWindow>();
        foreach (var platform in parameters.Parameters!.Parameters.OfType<MultiChoiceTemplateParameterViewModel>().SelectMany(x => x.Choices).Where(x => x.Platform is not null))
            platform.IsChecked = platform.Platform == PlatformType.Windows;
        await editor.ClickAsync(parameters, "OkButton");

        var window = await editor.WaitForWindowAsync<MainWindow>(x => x.DataContext is MainViewModel { Session: not null });
        window.Width = 1920;
        window.Height = 1080;
        await editor.WaitForAsync("the scene", () => window.GetVisualDescendants().OfType<OffscreenGameView>().Any());
        await editor.WaitForIdleAsync(window);
        return window;
    }
}
