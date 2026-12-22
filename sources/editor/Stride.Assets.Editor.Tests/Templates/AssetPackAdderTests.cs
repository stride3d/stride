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
            var adder = new AssetPackAdder(fixture.Session, Stage(packs));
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
            var adder = new AssetPackAdder(fixture.Session, Stage(packs));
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
            using var plan = await new AssetPackAdder(fixture.Session, Stage(packs)).PlanAsync(fixture.Package, Templates(packs));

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
            var adder = new AssetPackAdder(fixture.Session, Stage(packs));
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
            using var plan = await new AssetPackAdder(fixture.Session, Stage(packs)).PlanAsync(fixture.Package, Templates(packs));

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
        var stage = Stage(packs);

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
        CreateFeed(fixture, withPackages: true);
        var packs = new Dictionary<string, FakePack>
        {
            ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" },
            ["Acme.Two"] = new(["Two"]) { Requires = "acme.plugin/0.1.0" },
            ["Acme.Three"] = new(["Three"]) { Requires = "Acme.Plugin/0.1.0" },
        };

        await fixture.OnUiThreadAsync(async () =>
        {
            // The packs find the reference in the project file when they are written
            var adder = new AssetPackAdder(fixture.Session, Stage(packs, () => events.Add($"references {References(fixture).Count}")));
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
        CreateFeed(fixture, withPackages: true);
        var packs = new Dictionary<string, FakePack> { ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            // Acme.Other depends on Acme.Plugin
            Assert.True(await fixture.Package.AddDependency(new DependencyRange("Acme.Other", new PackageVersionRange(new PackageVersion("1.0.0"), true), DependencyType.Package)));

            using var plan = await new AssetPackAdder(fixture.Session, Stage(packs)).PlanAsync(fixture.Package, Templates(packs));

            Assert.Empty(plan.RequirementsToAdd);
        });
    }

    [Fact]
    public async Task AFailedRestoreWritesNothing()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        CreateFeed(fixture, withPackages: false);
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine"]), ["Acme.One"] = new(["One"]) { Requires = "Acme.Plugin/0.1.0" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, Stage(packs));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));

            var result = await adder.AddAsync(plan);

            Assert.Equal(new AssetPackRequirement("Acme.Plugin", "0.1.0"), result.StoppedBy);
            Assert.Empty(result.Added);
        });
        Assert.DoesNotContain(events, x => x.StartsWith("commit"));
        Assert.Equal(["Wood.sdtesteditor"], fixture.AssetFiles());
    }

    [Fact]
    public async Task UnreadableAssetsAreNamed()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var packs = new Dictionary<string, FakePack> { ["Acme.Trees"] = new(["Pine", "Broken"]) { Broken = "Broken" } };

        await fixture.OnUiThreadAsync(async () =>
        {
            var adder = new AssetPackAdder(fixture.Session, Stage(packs));
            using var plan = await adder.PlanAsync(fixture.Package, Templates(packs));

            var added = Assert.Single((await adder.AddAsync(plan)).Added);

            Assert.Equal([EditorSessionFixture.Url("Pine")], added.Assets.Select(x => x.Url));
            var error = Assert.Single(added.Errors);
            Assert.Equal(AssetFile(fixture, "Broken"), error.Path);
            Assert.NotEmpty(error.Error);
        });
        Assert.True(File.Exists(AssetFile(fixture, "Broken")));
    }

    private static string AssetFile(EditorSessionFixture fixture, string location) => AssetFile(ProjectFile(fixture), location);

    private static string AssetFile(string projectPath, string location) => Path.Combine([Path.GetDirectoryName(projectPath)!, "Assets", .. (location + ".sdtesteditor").Split('/')]);

    private static string ProjectFile(EditorSessionFixture fixture) => Path.Combine(fixture.Directory, EditorSessionFixture.PackageName, EditorSessionFixture.PackageName + ".csproj");

    private static List<(string?, string?)> References(EditorSessionFixture fixture)
        => XDocument.Load(ProjectFile(fixture)).Descendants("PackageReference").Select(x => (x.Attribute("Include")?.Value, x.Attribute("Version")?.Value)).ToList();

    private static List<ITemplateInfo> Templates(Dictionary<string, FakePack> packs) => [.. packs.Select(x => x.Value.Template(x.Key))];

    // The packages of the restores of the session. Their folder is the one of the fixture, which deletes it
    private static void CreateFeed(EditorSessionFixture fixture, bool withPackages)
    {
        var feed = new LocalPackageFeed(fixture.Directory);
        if (!withPackages)
            return;
        feed.AddPackage("Acme.Plugin", "0.1.0", PackageKind.Runtime);
        feed.AddPackage("Acme.Other", "1.0.0", PackageKind.Runtime, dependencies: [("Acme.Plugin", "0.1.0")]);
        var path = Path.Combine(feed.Root, "nuget.config");
        var config = XDocument.Load(path);
        config.Root!.Element("packageSources")!.Add(new XElement("add", new XAttribute("key", "feed"), new XAttribute("value", feed.FeedDirectory)));
        config.Save(path);
    }

    private Func<ITemplateInfo, string, CancellationToken, Task<StagedAssetPack>> Stage(Dictionary<string, FakePack> packs, Action? onCommit = null)
        => (template, projectPath, _) =>
        {
            var pack = packs[template.Identity];
            if (pack.StageError is { } error)
                throw new InvalidOperationException(error);
            var files = pack.Locations.Select(x => AssetFile(projectPath, x)).ToList();
            return Task.FromResult(new StagedAssetPack(template, files, () =>
            {
                onCommit?.Invoke();
                events.Add("commit " + template.Identity);
                foreach (var (location, file) in pack.Locations.Zip(files))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    if (location == pack.Broken)
                        File.WriteAllText(file, "this is not: [an asset");
                    else
                        AssetFileSerializer.Save(file, new TestEditorAsset { Value = location }, null);
                }
                return files;
            }, new Disposal(() => events.Add("dispose " + template.Identity))));
        };

    private sealed record FakePack(IReadOnlyList<string> Locations)
    {
        public string? Requires { get; init; }

        public string? Broken { get; init; }

        public string? StageError { get; init; }

        public ITemplateInfo Template(string identity) => new FakeTemplateInfo(identity, identity)
        {
            TagsCollection = Requires is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [AssetPackRequirements.Tag] = Requires },
        };
    }

    private sealed class Disposal(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
