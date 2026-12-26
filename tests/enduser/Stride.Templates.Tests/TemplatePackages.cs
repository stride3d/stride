// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;
using Xunit.Abstractions;

namespace Stride.Templates.Tests;

/// <summary>
/// The template packages of <c>sources/templates</c> in <c>bin/packages</c>, built when they are not there yet.
/// </summary>
/// <remarks>
/// A build with <c>StrideSkipAutoPack=true</c> (the CI test lanes) packs none of them, and the content packs only pack
/// with <c>StridePackContentTemplates</c> on. One build at a time: the packages share the template generator's project.
/// </remarks>
public static class TemplatePackages
{
    private static readonly Lock BuildLock = new();

    /// <summary>The folder the template packages pack to.</summary>
    public static string Folder => Path.Combine(DotnetCommand.FindRepoRoot(), "bin", "packages");

    /// <summary>
    /// The package of this template project in <see cref="Folder"/>, built (and so packed) first if it is not there.
    /// </summary>
    public static string FindOrBuild(ITestOutputHelper output, string packageId)
    {
        lock (BuildLock)
        {
            var nupkg = StrideGameTemplateSmokeTests.FindNupkg(Folder, packageId);
            if (nupkg is not null)
                return nupkg;

            var repoRoot = DotnetCommand.FindRepoRoot();
            var csproj = Path.Combine(repoRoot, "sources", "templates", packageId, $"{packageId}.csproj");
            Assert.True(File.Exists(csproj), $"Templates csproj not found at {csproj}");
            output.WriteLine($"No pre-built nupkg for {packageId}; building it.");
            // These projects pack on build ('dotnet pack' would skip building the generator they use). The content
            // packs (Starters, Samples, AssetPacks) only pack when opted in; the others ignore the flag.
            var (exitCode, buildOutput) = DotnetCommand.Run(output, repoRoot, "build", csproj, "-c", "Debug", "--nologo", "-v", "minimal", "-p:StridePackContentTemplates=true");
            Assert.True(exitCode == 0, $"dotnet build {packageId} failed:\n{buildOutput}");

            nupkg = StrideGameTemplateSmokeTests.FindNupkg(Folder, packageId);
            Assert.True(nupkg is not null, $"Building {packageId} packed nothing in {Folder}");
            return nupkg;
        }
    }
}
