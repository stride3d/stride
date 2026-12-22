// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml.Linq;
using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Editor.Templates;
using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Tests.Helpers;

namespace Stride.Assets.Editor.Tests.Templates;

/// <summary>
/// Asset packs added to a package of an open session. The packs are fakes that write asset files; the session, the project file
/// and the restore of the required packages are real.
/// </summary>
public sealed class AssetPackAdderTests
{
    // What happened, in order: the packs committed ("commit <name>") and disposed ("dispose <name>")
    private readonly List<string> events = [];

    [Fact]
    public async Task APackIsAddedToTheSession()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine", "Trees/Fir"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var plan = await adder.PlanAsync(fixture.Package, [packs["Acme.Trees"].Template("Acme.Trees")]);
            Assert.Same(fixture.Package, plan.Target);
            Assert.Equal("Acme.Trees", Assert.Single(plan.Ready).Pack.Identity);
            Assert.Empty(plan.Refused);
            Assert.Empty(plan.RequirementsToAdd);
            Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());

            var result = await adder.AddAsync(plan);

            Assert.Null(result.StoppedBy);
            Assert.Empty(result.Refused);
            var added = Assert.Single(result.Added);
            Assert.Equal("Acme.Trees", added.Pack.Identity);
            Assert.Empty(added.Errors);
            Assert.Equal([EditorSessionFixture.Url("Pine"), EditorSessionFixture.Url("Trees/Fir")], added.Assets.Select(x => x.Url));
            Assert.All(added.Assets, x => Assert.Same(x, fixture.Session.GetAssetById(x.Id)));
        });
        Assert.Equal(["commit Acme.Trees", "dispose Acme.Trees"], events);
    }

    [Fact]
    public async Task APackThatWouldReplaceAFileIsRefusedAndTheOthersGoOn()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Woods"] = new(["Oak", "Wood"]), ["Acme.Trees"] = new(["Pine"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));
            var refused = Assert.Single(plan.Refused);
            Assert.Equal("Acme.Woods", refused.Pack.Identity);
            Assert.Equal([AssetFile(fixture, "Wood")], refused.Files);
            Assert.Null(refused.Error);
            Assert.Equal(["Acme.Trees"], plan.Ready.Select(x => x.Pack.Identity));
            Assert.Equal(["dispose Acme.Woods"], events);

            var result = await adder.AddAsync(plan);

            Assert.Equal(["Acme.Trees"], result.Added.Select(x => x.Pack.Identity));
        });
        Assert.DoesNotContain("commit Acme.Woods", events);
        Assert.Equal(["Pine.sdtesteditor", "Wood.sdtesteditor"], fixture.AssetFiles());
        Assert.Equal("wood", fixture.ReadAsset("Wood").Value);
    }

    [Fact]
    public async Task OfTwoPacksThatWriteTheSameFileTheSecondIsRefused()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine", "Bark"]), ["Zeta.Trees"] = new(["Bark"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            using var plan = await new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events)).PlanAsync(fixture.Package, Templates(packs));

            Assert.Equal(["Acme.Trees"], plan.Ready.Select(x => x.Pack.Identity));
            var refused = Assert.Single(plan.Refused);
            Assert.Equal("Zeta.Trees", refused.Pack.Identity);
            Assert.Equal([AssetFile(fixture, "Bark")], refused.Files);
        });
    }

    [Fact]
    public async Task AFileWrittenSinceThePlanIsNotReplaced()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));
            File.WriteAllText(AssetFile(fixture, "Pine"), "MINE");

            var result = await adder.AddAsync(plan);

            Assert.Empty(result.Added);
            Assert.Equal([AssetFile(fixture, "Pine")], Assert.Single(result.Refused).Files);
        });
        Assert.Equal("MINE", File.ReadAllText(AssetFile(fixture, "Pine")));
    }

    [Fact]
    public async Task APackThatCannotGoInThePackageIsRefusedWithTheReason()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Broken"] = new([]) { StageError = "Package 'TestGame' lists no resource folder." }, ["Acme.Trees"] = new(["Pine"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            using var plan = await new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events)).PlanAsync(fixture.Package, Templates(packs));

            var refused = Assert.Single(plan.Refused);
            Assert.Equal(("Acme.Broken", "Package 'TestGame' lists no resource folder."), (refused.Pack.Identity, refused.Error));
            Assert.Equal(["Acme.Trees"], plan.Ready.Select(x => x.Pack.Identity));
        });
    }

    [Fact]
    public async Task ACancelledPlanLeavesNothingStaged()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine"]), ["Zeta.Trees"] = new(["Fir"]) };
        using var cancellation = new CancellationTokenSource();
        var stage = FakeAssetPacks.Stage(packs, events);

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, async (template, project, token) =>
            {
                var staged = await stage(template, project, token);
                await cancellation.CancelAsync();
                return staged;
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adder.PlanAsync(fixture.Package, Templates(packs), cancellation.Token));
        });

        Assert.Equal(["dispose Acme.Trees"], events);
    }

    [Fact]
    public async Task ARequirementIsAddedOnceAndFirst()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        FakeAssetPacks.CreateFeed(fixture, withPackages: true);
        var packs = new Dictionary<string, FakePack>
        {
            ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" },
            ["Acme.Two"] = new(["Two"]) { Requires = "acme.plugin/0.1.0" },
            ["Acme.Three"] = new(["Three"]) { Requires = "Acme.Plugin/0.1.0" },
        };

        await fixture.OnUiThreadAsync(async () =>
        {
            // The packs find the reference in the project file when they are written
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events, () => events.Add($"references {References(fixture).Count}")));
            using (var plan = await adder.PlanAsync(fixture.Package, [.. Templates(packs).Take(2)]))
            {
                Assert.Equal([new AssetPackRequirement("Acme.Plugin", "0.1.0")], plan.RequirementsToAdd);
                Assert.Empty(References(fixture));

                var result = await adder.AddAsync(plan);

                Assert.Null(result.StoppedBy);
                Assert.Equal(2, result.Added.Count);
            }
            Assert.Equal([("Acme.Plugin", "0.1.0")], References(fixture));
            Assert.Contains(fixture.Session.AllPackages, x => x.Name == "Acme.Plugin");

            // The package is referenced now
            using var next = await adder.PlanAsync(fixture.Package, [.. Templates(packs).Skip(2)]);
            Assert.Empty(next.RequirementsToAdd);
        });
        Assert.Equal(["references 1", "commit Acme.One", "references 1", "commit Acme.Two"], events.Where(x => !x.StartsWith("dispose")));
        Assert.Empty(fixture.Dialogs.Messages);
    }

    [Fact]
    public async Task ARequirementThatComesWithAnotherPackageIsNotAdded()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        FakeAssetPacks.CreateFeed(fixture, withPackages: true);
        var packs = new Dictionary<string, FakePack> { ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            // Acme.Other depends on Acme.Plugin
            Assert.True(await fixture.Package.AddDependency(new DependencyRange("Acme.Other", new PackageVersionRange(new PackageVersion("1.0.0"), true), DependencyType.Package)));

            using var plan = await new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events)).PlanAsync(fixture.Package, Templates(packs));

            Assert.Empty(plan.RequirementsToAdd);
        });
    }

    [Fact]
    public async Task AFailedRestoreWritesNothing()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        FakeAssetPacks.CreateFeed(fixture, withPackages: false);
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine"]), ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));

            var result = await adder.AddAsync(plan);

            Assert.Equal(new AssetPackRequirement("Acme.Plugin", "0.1.0"), result.StoppedBy);
            Assert.Empty(result.Added);

            // The project has the reference now, and still not the package
            using var next = await adder.PlanAsync(fixture.Package, Templates(packs));
            Assert.Equal([new AssetPackRequirement("Acme.Plugin", "0.1.0")], next.RequirementsToAdd);
            Assert.Equal(new AssetPackRequirement("Acme.Plugin", "0.1.0"), (await adder.AddAsync(next)).StoppedBy);
            Assert.Single(References(fixture));
        });
        Assert.DoesNotContain(events, x => x.StartsWith("commit"));
        Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task AFailedRestoreIsTriedAgain()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        FakeAssetPacks.CreateFeed(fixture, withPackages: false);
        var packs = new Dictionary<string, FakePack> { ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using (var plan = await adder.PlanAsync(fixture.Package, Templates(packs)))
                Assert.NotNull((await adder.AddAsync(plan)).StoppedBy);

            // The source is back
            FakeAssetPacks.CreateFeed(fixture, withPackages: true);
            using var next = await adder.PlanAsync(fixture.Package, Templates(packs));
            var result = await adder.AddAsync(next);

            Assert.Null(result.StoppedBy);
            Assert.Single(result.Added);
            Assert.Contains(fixture.Session.AllPackages, x => x.Name == "Acme.Plugin");
            Assert.Single(References(fixture));
        });
    }

    [Fact]
    public async Task APackageWithoutItsAssetTypesWritesNothing()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        FakeAssetPacks.CreateFeed(fixture, withPackages: true);
        var packs = new Dictionary<string, FakePack> { ["Acme.One"] = new(["One"]) { Requires = "Acme.NoTypes/0.1.0" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            for (var i = 0; i < 2; i++)
            {
                using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));
                Assert.Equal(new AssetPackRequirement("Acme.NoTypes", "0.1.0"), (await adder.AddAsync(plan)).StoppedBy);
            }
        });
        Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task APackWhoseAssetsAreInTheProjectElsewhereIsRefused()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine", "Fir"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using (var plan = await adder.PlanAsync(fixture.Package, Templates(packs)))
                await adder.AddAsync(plan);
            fixture.Session.GetAssetById(FakeAssetPacks.IdOf("Pine"))!.Name = "MyPine";
            fixture.Session.GetAssetById(FakeAssetPacks.IdOf("Fir"))!.Name = "MyFir";
            Assert.True(await fixture.Session.SaveSessionAsync());

            using var next = await adder.PlanAsync(fixture.Package, Templates(packs));

            Assert.Empty(next.Ready);
            var error = Assert.Single(next.Refused).Error;
            Assert.Contains(EditorSessionFixture.Url("MyPine"), error);
            Assert.Contains(EditorSessionFixture.Url("MyFir"), error);
        });
        Assert.Equal(["MyFir.sdtesteditor", "MyPine.sdtesteditor", "Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task AnUnsavedAssetAtTheSamePlaceIsInTheWay()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var before = await adder.PlanAsync(fixture.Package, Templates(packs));
            Assert.Single(before.Ready);
            // Its file is still Wood
            fixture.Session.GetAssetByUrl(EditorSessionFixture.Url("Wood"))!.Name = "Pine";

            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));
            Assert.Contains(EditorSessionFixture.Url("Pine"), Assert.Single(plan.Refused).Error);

            // Since the plan, too
            var result = await adder.AddAsync(before);
            Assert.Empty(result.Added);
            Assert.Contains(EditorSessionFixture.Url("Pine"), Assert.Single(result.Refused).Error);
        });
        Assert.DoesNotContain("commit Acme.Trees", events);
    }

    [Fact]
    public async Task APackThatRequiresAnOddVersionIsRefusedAndTheOthersGoOn()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Odd"] = new(["Odd"]) { Requires = "Acme.Plugin/0.1.*" }, ["Acme.Trees"] = new(["Pine"]) };

        await fixture.OnUiThreadAsync(async () =>
        {
            using var plan = await new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events)).PlanAsync(fixture.Package, Templates(packs));

            Assert.Equal(["Acme.Trees"], plan.Ready.Select(x => x.Pack.Identity));
            var refused = Assert.Single(plan.Refused);
            Assert.Equal("Acme.Odd", refused.Pack.Identity);
            Assert.Contains("Acme.Plugin 0.1.*", refused.Error);
            Assert.Equal(["dispose Acme.Odd"], events);
        });
    }

    [Fact]
    public async Task AFileThatIsNoAssetIsNoError()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine"]) { OtherFile = "LICENSE.txt" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));

            var added = Assert.Single((await adder.AddAsync(plan)).Added);

            Assert.Equal([EditorSessionFixture.Url("Pine")], added.Assets.Select(x => x.Url));
            Assert.Empty(added.Errors);
        });
        Assert.Contains("LICENSE.txt", fixture.AssetFiles());
    }

    [Fact]
    public async Task UnreadableAssetsAreNamed()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine", "Broken"]) { Broken = "Broken" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, FakeAssetPacks.Stage(packs, events));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));

            var added = Assert.Single((await adder.AddAsync(plan)).Added);

            Assert.Equal([EditorSessionFixture.Url("Pine")], added.Assets.Select(x => x.Url));
            var error = Assert.Single(added.Errors);
            Assert.Equal(AssetFile(fixture, "Broken"), error.Path);
            Assert.NotEmpty(error.Error);
        });
        Assert.True(File.Exists(AssetFile(fixture, "Broken")));
    }

    private static string AssetFile(EditorSessionFixture fixture, string location) => FakeAssetPacks.AssetFile(FakeAssetPacks.ProjectFile(fixture), location);

    private static List<(string?, string?)> References(EditorSessionFixture fixture)
        => XDocument.Load(FakeAssetPacks.ProjectFile(fixture)).Descendants("PackageReference").Select(x => (x.Attribute("Include")?.Value, x.Attribute("Version")?.Value)).ToList();

    private static List<ITemplateInfo> Templates(Dictionary<string, FakePack> packs) => [.. packs.Select(x => x.Value.Template(x.Key))];
}
