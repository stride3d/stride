// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Stride.Assets.Editor.Avalonia.Templates;
using Stride.Assets.Editor.Avalonia.Views;
using Stride.Assets.Editor.Templates;
using Stride.Assets.Editor.ViewModels;
using Stride.Assets.Presentation.ViewModels;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets.Editor.Avalonia.DragDrop;
using Stride.Core.Assets.Editor.Avalonia.Views;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions;
using Stride.Core.Assets.Editor.Panels;
using Stride.Core.Presentation.Avalonia.Controls;
using Stride.Editor.Avalonia.Engine;
using Stride.GameStudio.Avalonia.ViewModels;
using Stride.GameStudio.Avalonia.Views;

namespace Stride.Editor.Avalonia.ScreenshotTests;

/// <summary>
/// What the tests do in Game Studio. It starts with the project selection window, or opens the game that an earlier scenario of
/// the same test created.
/// </summary>
internal static class Scenarios
{
    private static readonly Guid NewGameTemplateId = new("81d2adea-37b1-4711-834c-0d73a05c206c");
    private static readonly Guid TopDownTemplateId = new("A363FBC5-89EF-4E7A-B870-6D070813D034");

    public static IReadOnlyDictionary<string, Func<EditorDriver, Task>> All { get; } = new Dictionary<string, Func<EditorDriver, Task>>
    {
        [nameof(StartWindow)] = StartWindow,
        [nameof(NewGame)] = NewGame,
        [nameof(ScriptEditor)] = ScriptEditor,
        [nameof(EditScene)] = EditScene,
        [nameof(TopDownCreate)] = TopDownCreate,
        [nameof(TopDownLoad)] = TopDownLoad,
        [nameof(RealWindow)] = RealWindow,
    };

    private static async Task StartWindow(EditorDriver editor)
    {
        var window = await SelectTemplateAsync(editor, NewGameTemplateId);
        var browser = window.FindControl<TemplateBrowserView>("Browser")!;
        // The groups depend on the template packages of the machine, the location on its folders
        await editor.CaptureAsync(window, "start-window", browser.FindControl<TreeView>("Groups")!, window.FindControl<TextBox>("LocationBox")!);
    }

    private static async Task NewGame(EditorDriver editor)
    {
        var window = await CreateGameAsync(editor, NewGameTemplateId);
        await editor.CaptureAsync(window, "new-game");
    }

    private static async Task ScriptEditor(EditorDriver editor)
    {
        var window = await CreateGameAsync(editor, NewGameTemplateId);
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

    private static async Task EditScene(EditorDriver editor)
    {
        var window = await CreateGameAsync(editor, NewGameTemplateId);
        var main = (MainViewModel)window.DataContext!;
        var session = main.Session!;
        main.Panels.Show(BuiltInPanels.AssetPreview);

        // As a choice in the Add asset menu, which asks for the material of the model. Undo is enabled once a panel had the focus.
        FindAssetList(window).Focus();
        var assets = session.AssetCollection;
        assets.RunAssetTemplateCommand.Execute(assets.AddAssetTemplateCollection.RootGroup.GetTemplatesRecursively().Single(x => x.Id == ProceduralModelFactoryTemplateGenerator.TemplateId && x.Name == "Capsule"));
        var materials = await editor.WaitForWindowAsync<AssetPickerWindow>();
        materials.Picker!.SelectedAsset = materials.Picker.FilteredAssets.Single(x => x.Name == "Sphere Material");
        await editor.ClickAsync(materials, "OkButton");

        await editor.WaitForAsync("the new asset to be selected", () => assets.SingleSelectedAsset is { Name: "Capsule" });
        var capsule = assets.SingleSelectedAsset!;
        await editor.WaitForPreviewAsync(session, capsule);
        await editor.WaitForIdleAsync(window);
        await editor.CaptureAsync(window, "asset-created");

        // In front of the sphere of the scene
        var scene = (EntityHierarchyEditorViewModel)session.EditorCollection.ActiveEditor!;
        EditorDriver.Drop(window, window.GetVisualDescendants().OfType<OffscreenGameView>().First(), new Point(0.65, 0.72), AssetDragDropHelper.CreateData([capsule]));
        await editor.WaitForAsync("the entity in the scene", () => scene.EntityWithGizmo is { Name: "Capsule" }, 30);
        await editor.WaitForIdleAsync(window);
        await EditorDriver.CheckAssetsAsync(window);
        await editor.CaptureAsync(window, "capsule-in-scene");

        // Else Game Studio asks what to do with the changes when it closes
        session.SaveSessionCommand.Execute();
        await editor.WaitForAsync("the session to be saved", () => !session.HasUnsavedAssets(), 60);
    }

    // The published template of the game has fewer assets than the one built from samples: hidden in the pictures
    private static async Task TopDownCreate(EditorDriver editor)
    {
        var window = await CreateGameAsync(editor, TopDownTemplateId);
        await EditorDriver.CheckAssetsAsync(window);
        await editor.CaptureAsync(window, "top-down-created", FindAssetList(window));
    }

    private static async Task TopDownLoad(EditorDriver editor)
    {
        var window = await WaitForSessionAsync(editor);
        await EditorDriver.CheckAssetsAsync(window);
        await editor.CaptureAsync(window, "top-down-loaded", FindAssetList(window));
    }

    /// <summary>
    /// The one scenario that is not headless: Game Studio opens its windows on the desktop.
    /// </summary>
    public static async Task RealWindow(EditorDriver editor)
    {
        var window = await CreateGameAsync(editor, NewGameTemplateId);
        // Elsewhere the frames of the game are read back: Avalonia can't share them on macOS, nor Lavapipe on Linux (no semaphore export)
        if (OperatingSystem.IsWindows())
        {
            var scene = window.GetVisualDescendants().OfType<OffscreenGameView>().First();
            await editor.WaitForAsync("the scene to go through the GPU", () => scene.HasDrawingSurface, 30);
        }
        await editor.CaptureAsync(window, "real-window");
    }

    private static ListBox FindAssetList(MainWindow window) => window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "AssetList");

    private static async Task<ProjectSelectionWindow> SelectTemplateAsync(EditorDriver editor, Guid id)
    {
        var window = await editor.WaitForWindowAsync<ProjectSelectionWindow>();
        var templates = window.Templates!;
        TemplateDescriptionGroupViewModel? FindGroup() => templates.NewProjectGroup.SubGroups.FirstOrDefault(x => x.Templates.Any(y => y.Id == id));
        // The templates of the samples come from a package, which this machine may have to download
        await editor.WaitForAsync("the template", () => FindGroup() is not null, 300);
        // A download that still runs is for another scenario, and its progress shows in the window.
        // This also cancels the scan of the packages of other authors, which can take minutes to notice: no wait for that one.
        _ = DotNetNewTemplateBridge.CancelContentDownloadAsync();
        await DotNetNewTemplateBridge.ContentDownload;

        templates.SelectedGroup = FindGroup()!;
        templates.SelectedTemplate = templates.Templates.Single(x => x.Id == id);
        return window;
    }

    /// <summary>
    /// Creates a game for Windows, whatever the system, so that the pictures are the same everywhere.
    /// </summary>
    private static async Task<MainWindow> CreateGameAsync(EditorDriver editor, Guid templateId)
    {
        var selection = await SelectTemplateAsync(editor, templateId);
        await editor.ClickAsync(selection, "SelectButton");

        var parameters = await editor.WaitForWindowAsync<DotNetNewTemplateParametersWindow>();
        foreach (var platform in parameters.Parameters!.Parameters.OfType<MultiChoiceTemplateParameterViewModel>().SelectMany(x => x.Choices).Where(x => x.Platform is not null))
            platform.IsChecked = platform.Platform == PlatformType.Windows;
        await editor.ClickAsync(parameters, "OkButton");
        return await WaitForSessionAsync(editor);
    }

    private static async Task<MainWindow> WaitForSessionAsync(EditorDriver editor)
    {
        var window = await editor.WaitForWindowAsync<MainWindow>(x => x.DataContext is MainViewModel { Session: not null });
        window.WindowState = WindowState.Normal;
        window.Width = 1920;
        window.Height = 1080;
        await editor.WaitForAsync("the size of the window (the screen must be larger)", () => window.ClientSize == new Size(1920, 1080), 10);
        await editor.WaitForAsync("the scene", () => window.GetVisualDescendants().OfType<OffscreenGameView>().Any());
        await editor.WaitForIdleAsync(window);
        return window;
    }
}
