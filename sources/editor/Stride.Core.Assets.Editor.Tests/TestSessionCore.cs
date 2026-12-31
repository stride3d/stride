// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Xml.Linq;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Tests.Helpers;
using Stride.Core.Assets.Templates;
using Stride.Core.CodeEditorSupport;
using Stride.Core.IO;
using Stride.Core.Packages;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Settings;
using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.Core.Assets.Editor.Tests;

/// <summary>
/// What the session did only in the WPF editor before both editors shared it: the recent files on save, the shader editor for the
/// text assets, the Add dependency and Update package commands, Open in IDE, the delayed notifications, and the property grid
/// kept to the main asset view and the asset editors.
/// </summary>
public sealed class TestSessionCore
{
    [Fact]
    public async Task SavingPutsTheSessionAtTheTopOfTheRecentFiles()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var main = (TestMainViewModel)fixture.Session.Main;
        Assert.Empty(main.RecentFiles);

        Assert.True(await fixture.Session.SaveSessionAsync());

        // No solution: the package file, as in WPF
        Assert.Equal([fixture.PackagePath], main.RecentFiles);
    }

    [Fact]
    public async Task TheTextAssetsOpenWithTheShaderEditor()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var main = (TestMainViewModel)fixture.Session.Main;
        main.TextAssetTypes.Add(nameof(TestEditorAsset));
        var explorer = new FakeFileExplorerService();
        ((ViewModelServiceProvider)fixture.ServiceProvider).RegisterService(explorer);
        var setting = ExternalToolsSettings.ShaderEditor;
        var editor = Path.Combine(fixture.Directory, "shader-editor");
        File.WriteAllText(editor, string.Empty);
        try
        {
            setting.SetValue(new UFile(editor));
            var wood = fixture.Session.AllAssets.Single();
            fixture.OnUiThread(() => fixture.Assets.SelectAssets([wood]));

            // The test asset has no editor: as a text asset, it can be edited anyway
            Assert.True(fixture.Session.EditSelectedContentCommand.IsEnabled);
            fixture.Session.EditSelectedContentCommand.Execute();

            var file = Path.Combine(fixture.Directory, EditorSessionFixture.PackageName, "Assets", "Textures", "Wood.sdtesteditor");
            await ExclusiveDispatcherService.WaitUntilAsync(() => explorer.Requests.Count > 0, "the request to the shader editor");
            Assert.Equal([$"with {editor} {file}"], explorer.Requests);
            Assert.Empty(fixture.Session.EditorCollection.Editors);
        }
        finally
        {
            setting.SetValue(setting.DefaultValue);
        }
    }

    [Fact]
    public async Task SelectingAProjectEnablesUpdatePackageAndAddDependency()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var session = fixture.Session;
        Assert.False(session.IsUpdatePackageEnabled);

        fixture.OnUiThread(() => fixture.Assets.SelectedLocations.Add(fixture.Package));

        await ExclusiveDispatcherService.WaitUntilAsync(() => session.IsUpdatePackageEnabled, "Update package to be enabled");
        Assert.True(session.AddDependencyCommand.IsEnabled);
        Assert.NotNull(session.UpdatePackageViewModel);
    }

    [Fact]
    public async Task UpdatePackageNeedsASingleSelectedPackage()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var template = fixture.Session.FindTemplates(Templates.TemplateScope.Package).FirstOrDefault() ?? new Templates.TemplateDescription { Name = "Test" };

        await fixture.Session.UpdatePackageTemplateAsync(template);

        Assert.Equal(["Please select a single package."], fixture.Dialogs.Messages);
    }

    [Fact]
    public async Task UpdatePackageCanAddBackAProjectThatItRemovedWithTheSameAssets()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var session = fixture.Session;
        var wood = session.AllAssets.Single();
        fixture.OnUiThread(() => fixture.Assets.SelectedLocations.Add(fixture.Package));

        await session.UpdatePackageTemplateAsync(RecreateProjectGenerator.Template);

        Assert.Empty(fixture.Dialogs.Messages);
        var recreated = Assert.Single(session.AllAssets);
        Assert.NotSame(wood, recreated);
        Assert.Equal(wood.Id, recreated.Id);
        Assert.Same(recreated, session.GetAssetById(wood.Id));
    }

    [Fact]
    public async Task AddDependencyTellsWhenNoPackageCanBeAdded()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        fixture.OnUiThread(() => fixture.Assets.SelectedLocations.Add(fixture.Package));

        fixture.Session.AddDependencyCommand.Execute();

        await ExclusiveDispatcherService.WaitUntilAsync(() => fixture.Dialogs.Messages.Count > 0, "the message");
        Assert.Equal(["There are no packages that can be added as dependencies to this package."], fixture.Dialogs.Messages);
        Assert.Empty(fixture.Dialogs.PackagePickers);
    }

    [Fact]
    public async Task AddDependencyOffersTheSuggestedPackagesButNotThePackageItself()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var session = fixture.Session;
        session.SuggestedPackages.Add(new PackageName("Some.Suggested.Package", new PackageVersion("1.0.0")));
        fixture.OnUiThread(() => fixture.Assets.SelectedLocations.Add(fixture.Package));

        session.AddDependencyCommand.Execute();

        // The picker opens (the user cancels it): it lists the suggested package, not the selected package
        await ExclusiveDispatcherService.WaitUntilAsync(() => fixture.Dialogs.PackagePickers.Count > 0, "the package picker");
        var filter = Assert.Single(fixture.Dialogs.PackagePickers);
        var candidates = (await session.SuggestPackagesToAddAsync()).ToList();
        Assert.Contains(candidates, x => x.Name == "Some.Suggested.Package" && filter(x));
        Assert.DoesNotContain(candidates, x => x.Name == fixture.Package.Name && filter(x));
        Assert.Empty(fixture.Dialogs.Messages);
    }

    [Fact]
    public async Task ADependencyCanBeAddedByRange()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        // Its folder is the one of the fixture, which deletes it
        var feed = new LocalPackageFeed(fixture.Directory);
        feed.AddPackage("Acme.Spin", "1.2.0", PackageKind.Runtime);
        var config = Path.Combine(feed.Root, "nuget.config");
        var xml = XDocument.Load(config);
        xml.Root!.Element("packageSources")!.Add(new XElement("add", new XAttribute("key", "feed"), new XAttribute("value", feed.FeedDirectory)));
        xml.Save(config);
        var dependency = new DependencyRange("Acme.Spin", new PackageVersionRange(new PackageVersion("1.2.0")), DependencyType.Package);

        Assert.True(await fixture.OnUiThreadAsync(() => fixture.Package.AddDependency(dependency)));

        Assert.Empty(fixture.Dialogs.Messages);
        Assert.Contains(fixture.Session.AllPackages, x => x.Name == "Acme.Spin");
        Assert.Single(fixture.Package.Package.Container.DirectDependencies, x => x.Name == "Acme.Spin");
        var project = Path.Combine(fixture.Directory, EditorSessionFixture.PackageName, EditorSessionFixture.PackageName + ".csproj");
        Assert.Single(XDocument.Load(project).Descendants("PackageReference"), x => x.Attribute("Include")?.Value == "Acme.Spin");

        // Whatever the version asked for, and the case of the name
        var again = new DependencyRange("acme.spin", new PackageVersionRange(new PackageVersion("1.3.0")), DependencyType.Package);
        Assert.False(await fixture.OnUiThreadAsync(() => fixture.Package.AddDependency(again)));
        Assert.Single(XDocument.Load(project).Descendants("PackageReference"));
    }

    [Fact]
    public async Task ADependencyThatCannotBeRestoredIsSaid()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        // No source has the package
        _ = new LocalPackageFeed(fixture.Directory);
        var dependency = new DependencyRange("Acme.Spin", new PackageVersionRange(new PackageVersion("1.2.0")), DependencyType.Package);

        Assert.False(await fixture.OnUiThreadAsync(() => fixture.Package.AddDependency(dependency)));

        Assert.StartsWith("The dependency was added, but its packages couldn't be restored.", Assert.Single(fixture.Dialogs.Messages));
    }

    [Fact]
    public async Task OpenInIDETellsWhenTheSessionHasNoSolution()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        Assert.True(string.IsNullOrEmpty(fixture.Session.SolutionPath));

        Assert.False(await CodeEditorOpenerService.StartOrToggle(fixture.Session, null));

        Assert.Equal(["The session currently open is not a VisualStudio session."], fixture.Dialogs.Messages);
    }

    [Fact]
    public async Task OpenInIDEBringsTheVisualStudioThatHasTheSolutionOpenToTheFront()
    {
        await using var fixture = await EditorSessionFixture.OpenGameAsync(PlatformType.Windows);
        var visualStudio = new FakeVisualStudioService();
        ((ViewModelServiceProvider)fixture.ServiceProvider).RegisterService(visualStudio);

        Assert.True(await CodeEditorOpenerService.StartOrToggle(fixture.Session, new IDEInfo("Visual Studio", null, IDEType.VisualStudio)));

        Assert.Equal([(fixture.Session.SolutionPath, true)], visualStudio.Requests);
        Assert.Empty(fixture.Dialogs.Messages);
    }

    [Fact]
    public async Task ADelayedNotificationWaitsForTheMainWindowAndIsAskedOnce()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync();
        var dialogs = fixture.Dialogs;
        var mainWindowActive = new TaskCompletionSource();
        dialogs.MainWindowActive = mainWindowActive.Task;
        // The first button: yes
        dialogs.PickButton = buttons => buttons.First().Result;
        var ask = new SettingsKey<bool>("Test/AskBeforeSomething", new SettingsContainer(), true);
        var yes = 0;
        IEditorDialogService service = dialogs;

        var first = service.AddDelayedNotification(ask, "Do it?", "Yes", "No", () => ++yes);
        var second = service.AddDelayedNotification(ask, "Do it?", "Yes", "No", () => ++yes);
        await second;
        Assert.Empty(dialogs.Messages);

        mainWindowActive.SetResult();
        await first;

        Assert.Equal(["Do it?"], dialogs.Messages);
        Assert.Equal(1, yes);
    }

    [Fact]
    public async Task ADelayedNotificationThatShouldNotBeAskedRunsTheRememberedAnswer()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync();
        var container = new SettingsContainer();
        var ask = new SettingsKey<bool>("Test/AskBeforeSomething", container, false);
        var answer = new SettingsKey<bool>("Test/DoSomething", container, false);
        var (yes, no) = (0, 0);

        await ((IEditorDialogService)fixture.Dialogs).AddDelayedNotification(ask, "Do it?", "Yes", "No", () => ++yes, () => ++no, answer);

        Assert.Empty(fixture.Dialogs.Messages);
        Assert.Equal((0, 1), (yes, no));
    }

    [Fact]
    public async Task OnlyTheMainAssetViewShowsItsSelectionInThePropertyGrid()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var session = fixture.Session;
        var wood = session.AllAssets.Single();
        var picker = new AssetCollectionViewModel(session);
        fixture.OnUiThread(() => picker.UpdateAssetsCollection([wood]));

        fixture.OnUiThread(() => picker.SelectAssets([wood]));

        Assert.Same(session.AssetViewProperties, session.ActiveProperties);
        Assert.Null(picker.AssetViewProperties.ViewModel);
        Assert.Null(session.AssetViewProperties.ViewModel);

        fixture.OnUiThread(() => fixture.Assets.SelectAssets([wood]));

        await ExclusiveDispatcherService.WaitUntilAsync(() => session.AssetViewProperties.ViewModel is not null, "the properties of the selection");
        Assert.Same(session.AssetViewProperties, session.ActiveProperties);
    }

    [Fact]
    public async Task AnAssetEditorShowsItsPropertiesInThePropertiesOfTheMainAssetView()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var wood = fixture.Session.AllAssets.Single();
        var editor = new TestAssetEditorViewModel(wood);

        Assert.Same(fixture.Session.AssetViewProperties, editor.EditorProperties);
        Assert.Same(fixture.Session.ServiceProvider.Get<IUndoRedoService>(), editor.UndoRedoService);

        editor.ShowProperties();

        Assert.Equal(wood.Name, editor.EditorProperties.Name);
        await ExclusiveDispatcherService.WaitUntilAsync(() => editor.EditorProperties.ViewModel is not null, "the properties of the editor");
        editor.Destroy();
    }

    private sealed class TestAssetEditorViewModel(AssetViewModel asset) : AssetEditorViewModel(asset)
    {
        public void ShowProperties() => ShowAssetProperties();
    }

    /// <summary>
    /// A package template that removes the project from the session and adds a new one back with copies of its assets, as
    /// Update package does when it generates a platform project again.
    /// </summary>
    private sealed class RecreateProjectGenerator : TemplateGeneratorBase<PackageTemplateGeneratorParameters>
    {
        private static readonly Lazy<TemplateDescription> LazyTemplate = new(() =>
        {
            var template = new TemplateDescription { Id = new Guid("0D7C2B9E-4F61-4A8B-9C3D-2E5F7A1B6C84"), Name = "Recreate project", Scope = TemplateScope.Package };
            TemplateManager.Register(new RecreateProjectGenerator());
            return template;
        });

        public static TemplateDescription Template => LazyTemplate.Value;

        public override bool IsSupportingTemplate(TemplateDescription templateDescription) => templateDescription.Id == Template.Id;

        public override Task<bool> PrepareForRun(PackageTemplateGeneratorParameters parameters) => Task.FromResult(true);

        public override bool Run(PackageTemplateGeneratorParameters parameters)
        {
            var oldPackage = parameters.Package;
            var session = oldPackage.Session!;
            var package = new Package { FullPath = oldPackage.FullPath };
            package.Meta.Name = oldPackage.Meta.Name;
            foreach (var item in oldPackage.Assets)
                package.Assets.Add(new AssetItem(item.Location, AssetCloner.Clone(item.Asset)));
            session.Projects.Remove(oldPackage.Container);
            session.Projects.Add(new StandalonePackage(package));
            return true;
        }
    }

    private sealed class FakeVisualStudioService : IVisualStudioService
    {
        public List<(UFile SolutionPath, bool MakeActive)> Requests { get; } = [];

        public Task<Process?> GetInstanceAsync(UFile solutionPath, bool makeActive)
        {
            Requests.Add((solutionPath, makeActive));
            // A process that runs: the instance of the solution
            return Task.FromResult<Process?>(Process.GetCurrentProcess());
        }
    }
}
