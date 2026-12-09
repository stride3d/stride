// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.Build.Locator;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// <see cref="PackageSessionPublicHelper.IsLoadedMSBuildFor"/>: Game Studio loads MSBuild before it knows the session, and
/// restarts for a session whose global.json picks another SDK.
/// </summary>
public class TestLoadedMSBuildFor : TestBase
{
    public TestLoadedMSBuildFor()
    {
        PackageSessionPublicHelper.FindAndSetMSBuildVersion();
    }

    [Fact]
    public void TheFolderItWasLoadedForHasIt()
    {
        Assert.True(PackageSessionPublicHelper.IsLoadedMSBuildFor(Environment.CurrentDirectory));
    }

    [Fact]
    public void AFolderWhoseGlobalJsonPicksAnotherSdkDoesNot()
    {
        var instances = MSBuildLocator.QueryVisualStudioInstances()
            .Where(x => x.DiscoveryType == DiscoveryType.DotNetSdk && x.Version.Major == Environment.Version.Major)
            .ToList();
        var other = instances.Skip(1).Select(x => Path.GetFileName(x.MSBuildPath)).FirstOrDefault();
        // Nothing to check with a single SDK of this major (xunit v2 has no run-time skip)
        if (other is null)
            return;

        var directory = Path.Combine(DirectoryTestBase, nameof(TestLoadedMSBuildFor), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "global.json"), $$"""{ "sdk": { "version": "{{other}}", "rollForward": "disable" } }""");

            Assert.False(PackageSessionPublicHelper.IsLoadedMSBuildFor(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
