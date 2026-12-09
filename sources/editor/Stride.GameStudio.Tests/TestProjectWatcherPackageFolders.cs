// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Xml.Linq;
using Stride.Assets.Presentation.AssetEditors;
using Xunit;

#nullable enable

namespace Stride.GameStudio.Tests;

/// <summary>
/// The package folders whose assemblies the project watcher leaves alone come from the NuGet settings of the session's folder,
/// as the session's restore reads them: a game's nuget.config can move them.
/// </summary>
public sealed class TestProjectWatcherPackageFolders : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-watcher-package-folders-{Guid.NewGuid():N}");

    public TestProjectWatcherPackageFolders()
    {
        Directory.CreateDirectory(directory);
        new XDocument(new XElement("configuration",
            new XElement("config", new XElement("add", new XAttribute("key", "globalPackagesFolder"), new XAttribute("value", Path.Combine(directory, "packages")))),
            new XElement("fallbackPackageFolders", new XElement("add", new XAttribute("key", "fallback"), new XAttribute("value", Path.Combine(directory, "fallback"))))))
            .Save(Path.Combine(directory, "nuget.config"));
    }

    public void Dispose()
    {
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void FoldersComeFromTheSettingsOfTheSessionFolder()
    {
        var folders = ProjectWatcher.GetPackageFolders(directory);

        // NUGET_PACKAGES, when set, wins over any nuget.config
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NUGET_PACKAGES")))
            Assert.Contains(Path.Combine(directory, "packages") + Path.DirectorySeparatorChar, folders);
        Assert.Contains(Path.Combine(directory, "fallback") + Path.DirectorySeparatorChar, folders);
    }
}
