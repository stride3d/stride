// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using Stride.Core.Diagnostics;
using Xunit;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// A companion of kind <see cref="PackageKind.Templates"/> is a record only: a package file holds it, and no host loads it.
/// A companion of a kind that this version does not know is left out when the package file is read.
/// </summary>
public sealed class TestTemplatesCompanion : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-templates-companion-{Guid.NewGuid():N}");

    public TestTemplatesCompanion()
    {
        Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void ATemplatesCompanionIsWrittenAndRead()
    {
        var file = Path.Combine(directory, "Acme.Plugin.sdpkg");
        var package = new Package();
        package.CompanionPackages.Add(new CompanionPackage { Name = "Acme.Templates", Version = new PackageVersion("1.2.0"), Kind = PackageKind.Templates });
        AssetFileSerializer.Save(file, package, null);

        var log = new LoggerResult();
        var companion = Assert.Single(Package.Load(log, file).CompanionPackages);

        Assert.Equal("Acme.Templates", companion.Name);
        Assert.Equal(PackageKind.Templates, companion.Kind);
        Assert.Equal(new PackageVersion("1.2.0"), companion.Version);
        Assert.DoesNotContain(log.Messages, x => x.Type >= LogMessageType.Warning);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, EditorToolkits.Wpf)]
    [InlineData(true, EditorToolkits.Avalonia)]
    public void NoHostLoadsATemplatesCompanion(bool loadEditorPackages, string? editorToolkit)
    {
        var version = new PackageVersion("1.0.0");
        var session = new PackageSession();
        var game = new SolutionProject(new Package { Meta = { Name = "Game", Version = version } }, Guid.NewGuid(), "Game.csproj");
        session.Projects.Add(game);
        var plugin = new Package { Meta = { Name = "Plugin", Version = version } };
        // A package that is on no source: loading it would be an error
        plugin.CompanionPackages.Add(new CompanionPackage { Name = "Acme.Templates", Version = new PackageVersion("1.2.0"), Kind = PackageKind.Templates });
        session.Projects.Add(new StandalonePackage(plugin) { IsDependencyPackage = true });
        game.FlattenedDependencies.Add(new Dependency(plugin));
        var log = new LoggerResult();

        session.LoadCompanionPackages(null, log, loadEditorPackages, editorToolkit);

        Assert.DoesNotContain(log.Messages, x => x.Type >= LogMessageType.Warning || x.Text.Contains("Acme.Templates", StringComparison.Ordinal));
        Assert.DoesNotContain(session.Packages, x => x.Meta.Name == "Acme.Templates");
    }

    [Fact]
    public void ACompanionOfAnUnknownKindIsSkippedWithAWarning()
    {
        var file = Path.Combine(directory, "Acme.Plugin.sdpkg");
        File.WriteAllText(file, """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: Acme.Plugin
                Version: 1.0.0
            AssetFolders:
                -   Path: !dir Assets
            CompanionPackages:
                -   Name: Acme.Assets
                    Version: 1.0.0
                    Kind: Assets
                -   Name: Acme.Banana
                    Version: 1.0.0
                    Kind: Banana
            """);
        var log = new LoggerResult();

        var package = Package.Load(log, file);

        Assert.Equal("Acme.Assets", Assert.Single(package.CompanionPackages).Name);
        Assert.Single(package.AssetFolders);
        var warning = Assert.Single(log.Messages, x => x.Type >= LogMessageType.Warning);
        Assert.Equal(LogMessageType.Warning, warning.Type);
        Assert.Contains("Acme.Banana", warning.Text);
        Assert.Contains("[Banana]", warning.Text);
        Assert.False(package.IsDirty);
    }
}
