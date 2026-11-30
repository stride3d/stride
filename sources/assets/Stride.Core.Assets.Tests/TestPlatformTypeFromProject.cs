// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets.Tests;

/// <summary>
/// <see cref="VSProjectHelper.GetPlatformTypeFromProject"/>: the platform the editor gives a project, from the properties that
/// Stride.Core.Platform.targets sets.
/// </summary>
public class TestPlatformTypeFromProject : TestBase
{
    public TestPlatformTypeFromProject()
    {
        PackageSessionPublicHelper.FindAndSetMSBuildVersion();
    }

    [Fact]
    public void PortableExecutableRunsOnThisMachine()
    {
        Assert.Equal(Platform.Type, PlatformOf("Exe", "<StridePlatformPortable>true</StridePlatformPortable>"));
    }

    [Fact]
    public void PortableLibraryHasNoPlatform()
    {
        Assert.Null(PlatformOf("Library", "<StridePlatformPortable>true</StridePlatformPortable>"));
    }

    [Fact]
    public void ExecutableGetsItsPlatform()
    {
        Assert.Equal(PlatformType.Android, PlatformOf("Exe", "<StridePlatform>Android</StridePlatform>"));
    }

    [Fact]
    public void ExecutableNotRestoredHasNoPlatform()
    {
        // Without the Stride targets of its packages, a project has neither StridePlatform nor StridePlatformPortable
        Assert.Null(PlatformOf("Exe", ""));
    }

    private PlatformType? PlatformOf(string outputType, string properties)
    {
        var directory = Path.Combine(DirectoryTestBase, nameof(TestPlatformTypeFromProject));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.csproj");
        File.WriteAllText(path, $"""
            <Project>
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                {properties}
              </PropertyGroup>
            </Project>
            """);

        var project = VSProjectHelper.LoadProject(path);
        try
        {
            return VSProjectHelper.GetPlatformTypeFromProject(project);
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
            File.Delete(path);
        }
    }
}
