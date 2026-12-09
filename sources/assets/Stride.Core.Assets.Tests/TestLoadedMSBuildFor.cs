// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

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
        var root = DotNetSdkResolver.CurrentDotNetRoot();
        Assert.NotNull(root);
        var loaded = DotNetSdkResolver.Resolve(root, Environment.CurrentDirectory)?.Version;
        // Another SDK of this process's major: one of a newer major would move Game Studio to that major instead
        var other = Directory.EnumerateDirectories(Path.Combine(root, "sdk")).Select(Path.GetFileName)
            .FirstOrDefault(x => x != loaded && DotNetSdkResolver.MajorOf(x) == Environment.Version.Major && File.Exists(Path.Combine(root, "sdk", x!, "Microsoft.Build.dll")));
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
