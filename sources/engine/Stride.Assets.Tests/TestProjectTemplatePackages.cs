// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Templates;
using Xunit;
using static Stride.Assets.Tests.TemplatePackageFixtures;

namespace Stride.Assets.Tests;

public sealed class TestProjectTemplatePackages : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("stride-project-templates-tests").FullName;
    private readonly FakeTemplatePackageStore store = new();
    private readonly TemplatePackageInstaller installer;
    private readonly List<TemplateDownload?> reports = [];

    public TestProjectTemplatePackages()
    {
        installer = new TemplatePackageInstaller(store, new PackageVersion("4.5.6"), new HashSet<string>(["Stride.Templates.Games"], StringComparer.OrdinalIgnoreCase));
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void ThePluginsOfAProjectNameItsTemplatePackages()
    {
        var declared = ProjectTemplatePackages.Declared(
        [
            Plugin("MyGame"),
            Plugin("Acme.Spin", new CompanionPackage { Name = "Acme.Spin.Assets", Version = new("1.0.0"), Kind = PackageKind.Assets }, Templates("Acme.Templates", "1.0.0")),
            Plugin("Acme.Jump", Templates("acme.templates", "1.2.0"), Templates("Zeta.Templates", "0.1.0")),
            Plugin("Acme.Walk", Templates("Zeta.Templates", "0.1.0"), new CompanionPackage { Name = "No.Version", Kind = PackageKind.Templates }),
        ]);

        Assert.Equal(["acme.templates 1.2.0 Acme.Jump", "Zeta.Templates 0.1.0 Acme.Jump"], declared.Select(package => $"{package.Id} {package.Version} {package.DeclaredBy}"));
        Assert.Contains("Acme.Spin", declared[0].Note);
        Assert.Contains("1.0.0", declared[0].Note);
        Assert.Contains("1.2.0", declared[0].Note);
        // Two plugins that name the same version say nothing
        Assert.Null(declared[1].Note);
    }

    [Fact]
    public async Task APackageInTheStoreIsNotFetched()
    {
        store.Installed.Add(Candidate("Acme.Templates", "2.0.0"));
        store.Installed.Add(Candidate("acme.templates", "1.0.0"));

        var state = Assert.Single(await Ensure(Declared("Acme.Templates", "1.0.0")));

        Assert.True(state.Available);
        Assert.Null(state.Error);
        Assert.Empty(store.Downloads);
        Assert.Empty(reports);
    }

    [Fact]
    public async Task AMissingPackageIsFetchedAtTheNamedVersion()
    {
        InSources("Acme.Templates", "2.0.0");
        InSources("Acme.Templates", "1.0.0");
        store.Installed.Add(Candidate("Acme.Templates", "2.0.0"));

        var state = Assert.Single(await Ensure(Declared("Acme.Templates", "1.0.0")));

        Assert.True(state.Available);
        Assert.Null(state.Error);
        Assert.Equal(["Acme.Templates 1.0.0"], store.Downloads);
        var (id, version, file) = Assert.Single(store.Installs);
        Assert.Equal(("Acme.Templates", new PackageVersion("1.0.0")), (id, version));
        Assert.False(File.Exists(file), "The download is deleted.");
        Assert.Equal("Acme.Templates", reports[0]?.PackageId);
        Assert.Null(reports[^1]);
    }

    [Fact]
    public async Task APackageThatCannotBeUsedHasALine()
    {
        InSources("Newer.Templates", "1.0.0", marker: "4.6.0");
        InSources("Wrong.Type", "1.0.0", packageType: "Dependency");
        InSources("Good.Templates", "1.0.0");
        // In the store already, and not a template package
        store.Installed.Add(Candidate("Installed.Wrong", "1.0.0", isTemplate: false));

        var states = await Ensure(Declared("Missing.Templates", "1.0.0"), Declared("Newer.Templates", "1.0.0"), Declared("Wrong.Type", "1.0.0"),
            Declared("Installed.Wrong", "1.0.0"), Declared("Good.Templates", "1.0.0"));

        Assert.Equal([false, false, false, false, true], states.Select(state => state.Available));
        Assert.Contains("Missing.Templates", states[0].Error);
        Assert.Equal("Newer.Templates 1.0.0 is made for Stride 4.6.0; this is Stride 4.5.6.", states[1].Error);
        Assert.Equal("Wrong.Type 1.0.0 is not a template package: it does not declare the NuGet package type Template.", states[2].Error);
        Assert.Equal("Installed.Wrong 1.0.0 is not a template package: it does not declare the NuGet package type Template.", states[3].Error);
        Assert.Null(states[4].Error);
        Assert.Equal(["Good.Templates"], store.Installs.Select(install => install.Id));
        Assert.Null(reports[^1]);
    }

    [Fact]
    public async Task ACancelledFetchStops()
    {
        InSources("Acme.Templates", "1.0.0");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProjectTemplatePackages.EnsureInStoreAsync([Declared("Acme.Templates", "1.0.0")], store, installer, reports.Add, cancellation.Token));

        Assert.Empty(store.Installs);
    }

    private Task<IReadOnlyList<ProjectTemplatePackageState>> Ensure(params ProjectTemplatePackage[] declared)
        => ProjectTemplatePackages.EnsureInStoreAsync(declared, store, installer, reports.Add, CancellationToken.None);

    private static ProjectTemplatePackage Declared(string id, string version) => new(id, new PackageVersion(version), "Acme.Spin", null);

    private static CompanionPackage Templates(string id, string version) => new() { Name = id, Version = new PackageVersion(version), Kind = PackageKind.Templates };

    private static Package Plugin(string name, params CompanionPackage[] companions)
    {
        var package = new Package { Meta = { Name = name } };
        package.CompanionPackages.AddRange(companions);
        return package;
    }

    private void InSources(string id, string version, string packageType = "Template", string marker = "4.5.0")
    {
        var file = WriteNupkg(folder, id, version, packageType, marker: marker);
        // A source does not say the type
        var listed = installer.InspectFile(file) with { IsTemplatePackage = null, FilePath = null, Origin = "feed" };
        store.Sources[id] = [.. store.Sources.TryGetValue(id, out var others) ? others : [], listed];
        store.SourceFiles[$"{id} {version}"] = file;
    }
}
