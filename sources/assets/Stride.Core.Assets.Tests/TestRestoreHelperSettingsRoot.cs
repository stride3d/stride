// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using NuGet.Common;
using NuGet.Frameworks;
using NuGet.Versioning;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// <see cref="RestoreHelper.Restore"/> reads the NuGet settings of the folder it is given, as the asset compiler started by
/// a game's build does: the game's nuget.config can name the feed that holds the compiler.
/// </summary>
public class TestRestoreHelperSettingsRoot : IDisposable
{
    // A package that only the feed of this test has, at a version of its own: a packages folder that two restores share
    // (NUGET_PACKAGES) never holds it before this test restores it
    private const string PackageId = "Stride.Restore.Test.SettingsRoot";
    private readonly NuGetVersion version = new($"1.0.0-t{Guid.NewGuid():N}");

    private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-restore-settings-root-{Guid.NewGuid():N}");

    private readonly HashSet<string> restoreFolders = [];

    public TestRestoreHelperSettingsRoot()
    {
        var feed = Path.Combine(directory, "feed");
        Directory.CreateDirectory(feed);
        using (var package = ZipFile.Open(Path.Combine(feed, $"{PackageId}.{version}.nupkg"), ZipArchiveMode.Create))
        using (var nuspec = new StreamWriter(package.CreateEntry($"{PackageId}.nuspec").Open()))
        {
            XNamespace ns = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd";
            new XDocument(new XElement(ns + "package", new XElement(ns + "metadata",
                new XElement(ns + "id", PackageId),
                new XElement(ns + "version", version.ToString()),
                new XElement(ns + "authors", "Stride"),
                new XElement(ns + "description", "A package of the restore tests")))).Save(nuspec);
        }
        new XDocument(new XElement("configuration",
            new XElement("config", new XElement("add", new XAttribute("key", "globalPackagesFolder"), new XAttribute("value", Path.Combine(directory, "packages")))),
            new XElement("packageSources", new XElement("add", new XAttribute("key", "test-feed"), new XAttribute("value", feed)))))
            .Save(Path.Combine(directory, "nuget.config"));
    }

    public void Dispose()
    {
        foreach (var folder in restoreFolders)
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private (NuGet.Commands.RestoreRequest Request, NuGet.Commands.RestoreResult Result) Restore(string? settingsRoot)
    {
        var result = RestoreHelper.Restore(NullLogger.Instance, NuGetFramework.Parse("net10.0"), RuntimeInformation.RuntimeIdentifier, PackageId,
            new VersionRange(version, true, version, true), settingsRoot);
        restoreFolders.Add(result.Item1.Project.RestoreMetadata.OutputPath);
        return result;
    }

    [Fact]
    public void RestoresFromTheFeedOfTheFolderSettings()
    {
        Assert.True(Restore(directory).Result.Success);
    }

    [Fact]
    public void WithoutTheFolderTheFeedIsUnknown()
    {
        Assert.False(Restore(null).Result.Success);
    }

    [Fact]
    public void OtherSettingsRestoreIntoAFolderOfTheirOwn()
    {
        // The folder's nuget.config is one more config file than the default settings have
        var withFolder = Restore(directory).Request.Project.RestoreMetadata.OutputPath;
        var withoutFolder = Restore(null).Request.Project.RestoreMetadata.OutputPath;

        Assert.NotEqual(withFolder, withoutFolder);
        Assert.Equal(withFolder, Restore(directory).Request.Project.RestoreMetadata.OutputPath);
    }
}
