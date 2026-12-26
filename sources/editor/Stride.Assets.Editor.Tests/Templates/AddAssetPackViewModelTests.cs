// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Editor.Templates;
using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Assets.Templates;
using Stride.Core.Presentation.Services;

namespace Stride.Assets.Editor.Tests.Templates;

/// <summary>
/// The view model of the <em>Add asset pack</em> window: the packs of the project's plugins and the installed ones, the package
/// that gets them, the question and the result. The packs are fakes, the session is real.
/// </summary>
[Collection(TemplateDownloadsCollection.Name)]
public sealed class AddAssetPackViewModelTests
{
    private readonly Dictionary<string, FakePack> packs = [];
    private readonly List<string> events = [];
    // The template packages of the project, and the ones that cannot be used with the reason
    private readonly List<ProjectTemplatePackage> projectPackages = [];
    private readonly Dictionary<string, string> unavailable = [];
    // The package of a pack, for the packs that are not Stride's
    private readonly Dictionary<string, string> packageOf = [];

    [Fact]
    public async Task ThePacksOfTheProjectsPluginsComeFirst()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        projectPackages.Add(new ProjectTemplatePackage("Acme.Spin.Templates", new PackageVersion("0.2.0"), "Acme.Spin", "Acme.Spin names 0.2.0, Acme.Other names 0.1.0: 0.2.0 is used."));
        projectPackages.Add(new ProjectTemplatePackage("Gone.Templates", new PackageVersion("1.0.0"), "Gone", null));
        unavailable["Gone.Templates"] = "No package source has it.";
        AddPack("Stride.Particles");
        AddPack("Stride.Animals");
        AddPack("Zeta.Rocks", "Zeta.Templates");
        AddPack("Beta.Trees", "Beta.Templates");
        AddPack("Acme.Wheels", "acme.spin.templates");

        await RunAsync(fixture, null, viewModel =>
        {
            Assert.Equal(
            [
                "From this project's plugins", "[Acme.Spin]", "Acme.Wheels",
                "Installed", "[]", "Stride.Animals", "Stride.Particles", "[Beta.Templates]", "Beta.Trees", "[Zeta.Templates]", "Zeta.Rocks",
            ], viewModel.Sections.SelectMany(section => section.Groups.SelectMany(group => group.Packs.Select(x => x.Name).Prepend($"[{group.Header}]")).Prepend(section.Title)));
            Assert.Equal(["Acme.Spin names 0.2.0, Acme.Other names 0.1.0: 0.2.0 is used.", "Gone.Templates 1.0.0, the templates of Gone, is not available: No package source has it."], viewModel.PluginLines);
            Assert.False(viewModel.IsLoading);
            Assert.False(viewModel.HasNoPacks);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task WithoutPluginTemplatesOnlyTheInstalledPacksAreListed()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Stride.Particles");

        await RunAsync(fixture, null, viewModel =>
        {
            Assert.Equal("Installed", Assert.Single(viewModel.Sections).Title);
            Assert.Empty(viewModel.PluginLines);
            return Task.CompletedTask;
        });

        packs.Clear();
        await RunAsync(fixture, null, viewModel =>
        {
            Assert.Empty(viewModel.Sections);
            Assert.True(viewModel.HasNoPacks);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task APackShowsWhatItAdds()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Acme.Wheels", requires: "Acme.Plugin/0.1.0");

        await RunAsync(fixture, null, viewModel =>
        {
            Assert.Equal("adds Acme.Plugin 0.1.0", Assert.Single(viewModel.Packs).RequirementsNote);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TheDefaultTargetIsThePackageTheCommandStartedOnElseTheGameLibrary()
    {
        await using var fixture = await EditorSessionFixture.OpenGameAsync(PlatformType.Windows, PlatformType.Linux);
        AddPack("Stride.Particles");
        var head = fixture.Session.LocalPackages.Single(x => x.Name == "TestGame.Linux");

        await RunAsync(fixture, head, viewModel =>
        {
            Assert.Equal(["TestGame", "TestGame.Linux", "TestGame.Windows"], viewModel.Targets.Select(x => x.Name).Order());
            Assert.Same(head, viewModel.SelectedTarget);
            return Task.CompletedTask;
        });
        await RunAsync(fixture, null, viewModel =>
        {
            Assert.Equal("TestGame", viewModel.SelectedTarget?.Name);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AddIsEnabledWhenAPackIsTickedAndNothingLoads()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Stride.Particles");
        var ready = new TaskCompletionSource();

        await fixture.OnUiThreadAsync(async () =>
        {
            var source = Source();
            var viewModel = Create(fixture, null, source with { GetPacks = async () => { await ready.Task; return await source.GetPacks(); } });
            var loading = viewModel.LoadAsync();
            Assert.True(viewModel.IsLoading);
            Assert.False(viewModel.AddCommand.IsEnabled);

            // The downloads show in the status
            TemplateDownloads.Report(new TemplateDownload("Acme.Spin.Templates", 0, 0));
            try
            {
                await WaitUntilAsync(() => viewModel.Status == "Downloading Acme.Spin.Templates...");
            }
            finally
            {
                TemplateDownloads.Report(null);
            }
            ready.SetResult();
            await loading;
            Assert.False(viewModel.IsLoading);
            Assert.Null(viewModel.Status);

            var pack = Assert.Single(viewModel.Packs);
            Assert.False(viewModel.AddCommand.IsEnabled);
            pack.IsChecked = true;
            Assert.True(viewModel.AddCommand.IsEnabled);
            pack.IsChecked = false;
            Assert.False(viewModel.AddCommand.IsEnabled);
            viewModel.Destroy();
        });
    }

    [Fact]
    public async Task AFailedSearchOfThePluginTemplatesStillListsTheInstalledPacks()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Stride.Particles");

        await fixture.OnUiThreadAsync(async () =>
        {
            var viewModel = Create(fixture, null, Source() with { UseProjectPackages = (_, _) => throw new IOException("The store cannot be read.") });
            await viewModel.LoadAsync();

            Assert.Equal(["The store cannot be read."], viewModel.PluginLines);
            Assert.Single(viewModel.Packs);
            viewModel.Destroy();
        });
    }

    [Fact]
    public async Task ClosingTheWindowStopsTheSearch()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Stride.Particles");

        await fixture.OnUiThreadAsync(async () =>
        {
            var viewModel = Create(fixture, null, Source() with
            {
                UseProjectPackages = async (_, token) => { await Task.Delay(Timeout.Infinite, token); return []; },
            });
            var loading = viewModel.LoadAsync();
            viewModel.Destroy();
            await loading.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Empty(viewModel.Sections);
        });
    }

    [Fact]
    public async Task AddAsksOnceAndSaysItCannotBeUndone()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Acme.Wheels", requires: "Acme.Plugin/0.1.0");
        AddPack("Acme.Trees");
        fixture.Dialogs.Answers.Enqueue(MessageBoxResult.No);

        await RunAsync(fixture, null, async viewModel =>
        {
            foreach (var pack in viewModel.Packs)
                pack.IsChecked = true;
            await viewModel.AddAsync();

            Assert.Empty(viewModel.Result);
            Assert.False(viewModel.IsAdding);
            // The packs stay ticked
            Assert.True(viewModel.AddCommand.IsEnabled);
        });

        var message = Assert.Single(fixture.Dialogs.Messages);
        Assert.Contains("Acme.Wheels", message);
        Assert.Contains("Acme.Trees", message);
        Assert.Contains("to TestGame", message);
        Assert.Contains("adds Acme.Plugin 0.1.0", message);
        Assert.Contains("cannot be undone", message);
        Assert.DoesNotContain(events, x => x.StartsWith("commit"));
        // What was made ready is deleted
        Assert.Equal(2, events.Count(x => x.StartsWith("dispose")));
        Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task ARefusedPackIsShownWithItsFiles()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        AddPack("Acme.Trees");
        packs["Acme.Woods"] = new FakePack(["Wood"]);
        packs["Acme.Sounds"] = new FakePack([]) { StageError = "Package 'TestGame' lists no resource folder." };
        fixture.Dialogs.Answers.Enqueue(MessageBoxResult.Yes);
        var completed = 0;

        await RunAsync(fixture, null, async viewModel =>
        {
            viewModel.Completed += (_, _) => completed++;
            foreach (var pack in viewModel.Packs)
                pack.IsChecked = true;
            await viewModel.AddAsync();

            var message = Assert.Single(fixture.Dialogs.Messages);
            Assert.Contains("Acme.Woods would replace Assets/Wood.sdtesteditor", message);
            Assert.Contains("Acme.Sounds: Package 'TestGame' lists no resource folder.", message);
            // The window stays open, with the reasons
            Assert.Equal(0, completed);
            Assert.Equal(
            [
                "Acme.Trees: 1 asset added to TestGame.",
                "Acme.Sounds: Package 'TestGame' lists no resource folder.",
                "Acme.Woods would replace Assets/Wood.sdtesteditor",
            ], viewModel.Result);
            // The added pack is no longer ticked
            Assert.Equal(["Acme.Sounds", "Acme.Woods"], viewModel.Packs.Where(x => x.IsChecked).Select(x => x.Name));

            // Nothing can be added: the box only says so
            fixture.Dialogs.Messages.Clear();
            await viewModel.AddAsync();
            message = Assert.Single(fixture.Dialogs.Messages);
            Assert.Contains("Acme.Woods would replace Assets/Wood.sdtesteditor", message);
            Assert.DoesNotContain("cannot be undone", message);
            Assert.Empty(viewModel.Result);
        });
        Assert.Equal(["commit Acme.Trees"], events.Where(x => x.StartsWith("commit")));
    }

    [Fact]
    public async Task TheResultCountsTheAssets()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        packs["Acme.Trees"] = new FakePack(["Pine", "Fir"]);
        fixture.Dialogs.Answers.Enqueue(MessageBoxResult.Yes);
        var completed = 0;

        await RunAsync(fixture, null, async viewModel =>
        {
            viewModel.Completed += (_, _) => completed++;
            Assert.Single(viewModel.Packs).IsChecked = true;
            await viewModel.AddAsync();
            Assert.Equal(["Acme.Trees: 2 assets added to TestGame."], viewModel.Result);
        });

        Assert.Equal(1, completed);
        Assert.Equal(["Fir.sdtesteditor", "Pine.sdtesteditor", "Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task AFileThatCannotBeReadKeepsTheWindowOpen()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        packs["Acme.Trees"] = new FakePack(["Broken", "Pine"]) { Broken = "Broken" };
        fixture.Dialogs.Answers.Enqueue(MessageBoxResult.Yes);
        var completed = 0;

        await RunAsync(fixture, null, async viewModel =>
        {
            viewModel.Completed += (_, _) => completed++;
            Assert.Single(viewModel.Packs).IsChecked = true;
            await viewModel.AddAsync();

            Assert.Equal(2, viewModel.Result.Count);
            Assert.Equal("Acme.Trees: 1 asset added to TestGame.", viewModel.Result[0]);
            Assert.StartsWith("Assets/Broken.sdtesteditor could not be added: ", viewModel.Result[1]);
        });
        Assert.Equal(0, completed);
    }

    [Fact]
    public async Task AFailedRestoreNamesThePackage()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        FakeAssetPacks.CreateFeed(fixture, withPackages: false);
        AddPack("Acme.Wheels", requires: "Acme.Plugin/0.1.0");
        fixture.Dialogs.Answers.Enqueue(MessageBoxResult.Yes);
        var completed = 0;

        await RunAsync(fixture, null, async viewModel =>
        {
            viewModel.Completed += (_, _) => completed++;
            Assert.Single(viewModel.Packs).IsChecked = true;
            await viewModel.AddAsync();

            Assert.Equal(["No pack is added: Acme.Plugin 0.1.0 could not be added to TestGame."], viewModel.Result);
            Assert.True(viewModel.AddCommand.IsEnabled);
        });
        Assert.Equal(0, completed);
        Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());
    }

    private void AddPack(string name, string? package = null, string? requires = null)
    {
        // One asset, named after the pack
        packs[name] = new FakePack([name.Split('.')[^1]]) { Requires = requires };
        if (package is not null)
            packageOf[name] = package;
    }

    private AssetPackSource Source() => new(
        projectPackages,
        (declared, _) => Task.FromResult<IReadOnlyList<ProjectTemplatePackageState>>(
            [.. declared.Select(x => new ProjectTemplatePackageState(x, !unavailable.ContainsKey(x.Id), unavailable.GetValueOrDefault(x.Id)))]),
        () => Task.FromResult<IReadOnlyList<ITemplateInfo>>([.. packs.Select(x => x.Value.Template(x.Key))]),
        template => packageOf.GetValueOrDefault(template.Identity));

    private AddAssetPackViewModel Create(EditorSessionFixture fixture, PackageViewModel? target, AssetPackSource source)
        => new(fixture.ServiceProvider, fixture.Session, target, source, new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events)));

    // Opens the window's view model, runs the test on it once the packs are listed, and closes it
    private Task RunAsync(EditorSessionFixture fixture, PackageViewModel? target, Func<AddAssetPackViewModel, Task> test)
        => fixture.OnUiThreadAsync(async () =>
        {
            var viewModel = Create(fixture, target, Source());
            await viewModel.LoadAsync();
            await test(viewModel);
            viewModel.Destroy();
        });

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }
}
