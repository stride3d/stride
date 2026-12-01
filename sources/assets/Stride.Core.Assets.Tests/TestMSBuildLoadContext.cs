// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.Loader;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// <see cref="PackageSessionPublicHelper.FindAndSetMSBuildVersion()"/>: the MSBuild of the SDK runs on the NuGet.Frameworks of that SDK, not on Stride's.
/// </summary>
public class TestMSBuildLoadContext : TestBase
{
    public TestMSBuildLoadContext()
    {
        PackageSessionPublicHelper.FindAndSetMSBuildVersion();
    }

    [Fact]
    public void MSBuildEvaluatesWithTheNuGetFrameworksOfItsSdk()
    {
        var directory = Path.Combine(DirectoryTestBase, nameof(TestMSBuildLoadContext));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.csproj");
        // MSBuild runs this property function with NuGet.Frameworks
        File.WriteAllText(path, """
            <Project>
              <PropertyGroup>
                <Identifier>$([MSBuild]::GetTargetFrameworkIdentifier('net10.0'))</Identifier>
              </PropertyGroup>
            </Project>
            """);

        var project = VSProjectHelper.LoadProject(path);
        try
        {
            Assert.Equal(".NETCoreApp", project.GetPropertyValue("Identifier"));

            var msbuild = project.GetType().Assembly;
            var nuGetFrameworks = Assert.Single(AssemblyLoadContext.GetLoadContext(msbuild)!.Assemblies, x => x.GetName().Name == "NuGet.Frameworks");
            Assert.Equal(Path.GetDirectoryName(msbuild.Location), Path.GetDirectoryName(nuGetFrameworks.Location), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
            File.Delete(path);
        }
    }
}
