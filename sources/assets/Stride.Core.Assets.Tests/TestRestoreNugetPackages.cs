// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml.Linq;
using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// <see cref="VSProjectHelper.RestoreNugetPackages"/> restores the projects an upgrade finds.
/// </summary>
public class TestRestoreNugetPackages : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-restore-test-{Guid.NewGuid():N}");

    public TestRestoreNugetPackages()
    {
        // An empty local feed, and nothing else
        Directory.CreateDirectory(Path.Combine(directory, "feed"));
        new XDocument(new XElement("configuration",
            new XElement("config", new XElement("add", new XAttribute("key", "globalPackagesFolder"), new XAttribute("value", Path.Combine(directory, "packages")))),
            new XElement("packageSources", new XElement("clear"), new XElement("add", new XAttribute("key", "feed"), new XAttribute("value", Path.Combine(directory, "feed"))))))
            .Save(Path.Combine(directory, "nuget.config"));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private string WriteProject()
    {
        var path = Path.Combine(directory, "Game.csproj");
        new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"))))
            .Save(path);
        return path;
    }

    [Fact]
    public async Task AProjectReferencingALibraryOnAWorkloadOutOfSupportRestores()
    {
        // As the Android and iOS workloads declare a net6.0 library: its out-of-support warning is an error
        var library = Path.Combine(directory, "Library", "Library.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(library)!);
        new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFrameworks", "net10.0"), new XElement("WarningsAsErrors", "$(WarningsAsErrors);NETSDK1202")),
            new XElement("ItemGroup", new XElement("EolWorkload", new XAttribute("Include", "net6.0-android")))))
            .Save(library);
        var project = WriteProject();
        var document = XDocument.Load(project);
        document.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", @"Library\Library.csproj"))));
        document.Save(project);

        await VSProjectHelper.RestoreNugetPackages(new LoggerResult(), project);

        Assert.True(File.Exists(Path.Combine(directory, "obj", "project.assets.json")));
        Assert.True(File.Exists(Path.Combine(directory, "Library", "obj", "project.assets.json")));
    }
}
