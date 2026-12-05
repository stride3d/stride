// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.DotNetEnvironment;
using Stride.Launcher.Bootstrapper;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class BootstrapperTests
{
    [Fact]
    public void LauncherArguments_DropUpdateTargetsOnly()
    {
        Assert.Equal(["/quiet", "C:\\Games\\My Game.sln"], StartRules.LauncherArguments(["/updatetargets", "/quiet", "C:\\Games\\My Game.sln", "/UpdateTargets"]));
    }

    [Theory]
    [InlineData(@"C:\Users\a\.dotnet\tools\.store\stride.launcher\7.0.1\stride.launcher.win-x64\7.0.1\tools\net10.0\win-x64\Stride.Launcher.exe", 10)]
    [InlineData(@"C:\Users\a\.dotnet\tools\.store\stride.launcher\8.0.0\stride.launcher.win-x64\8.0.0\tools\net11.0\win-x64\Stride.Launcher.exe", 11)]
    [InlineData(@"C:\tools\netstandard2.0\Stride.Launcher.exe", null)]
    [InlineData(@"C:\Program Files\Stride\Stride.Launcher.exe", null)]
    public void TargetFrameworkMajor_ReadsTheTfmFolder(string path, int? expected)
    {
        // The path is in the form of the OS: on Linux and macOS, the store has the same folders, with '/'.
        Assert.Equal(expected, ToolShim.TargetFrameworkMajor(path.Replace('\\', Path.DirectorySeparatorChar)));
    }

    [Fact]
    public void CanRun_TakesTheSameOrANewerMajor()
    {
        var dotnet = Install(runtimes: ["9.0.11", "11.0.0"], sdks: []);

        Assert.True(dotnet.CanRun(10));
        Assert.True(dotnet.CanRun(11));
        Assert.False(dotnet.CanRun(12));
    }

    [Fact]
    public void HasUsableSdk_SkipsPreviews()
    {
        Assert.False(Install(runtimes: [], sdks: ["9.0.300", "11.0.100-preview.1.25451.107"]).HasUsableSdk(10));
        Assert.True(Install(runtimes: [], sdks: ["11.0.100"]).HasUsableSdk(10));
        Assert.False(Install(runtimes: [], sdks: ["10.0.404"]).HasUsableSdk(11));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1, "1")]
    [InlineData(-201, "-201 (0xFFFFFF37)")]
    [InlineData(unchecked((int)0x80008096), "-2147450730 (0x80008096)")]
    public void FormatExitCode_ShowsTheHResultOfNegativeCodes(int exitCode, string expected)
    {
        Assert.Equal(expected, StartRules.FormatExitCode(exitCode));
    }

    [Theory]
    [InlineData(false, false, false, 2)] // the tool only needed a runtime: looking, starting
    [InlineData(true, false, false, 3)] // and the SDK brought it
    [InlineData(false, true, false, 3)] // first install or repair: looking, installing, starting
    [InlineData(true, true, false, 4)]
    [InlineData(true, true, true, 5)] // a broken tool is removed first
    public void StepCount_CountsTheStepsOfTheStart(bool installsSdk, bool installsTool, bool removesTool, int expected)
    {
        Assert.Equal(expected, StartRules.StepCount(installsSdk, installsTool, removesTool));
    }

    [Fact]
    public void StepText_NumbersOnlySeveralSteps()
    {
        Assert.Equal("Step 2 of 4: Installing Stride Launcher 7.0.0-beta2", StartRules.StepText(2, 4, "Installing Stride Launcher 7.0.0-beta2"));
        Assert.Equal("Starting Stride Launcher", StartRules.StepText(1, 1, "Starting Stride Launcher"));
    }

    [Fact]
    public void Choose_TakesTheNewestListedReleaseOfTheTool()
    {
        var chosen = ToolRelease.Choose([
            new("6.0.9", true, "update: setup=https://example.com/StrideSetup.exe"),
            new("7.0.0", true, "Stride Launcher\n\nupdate: reinstall-below=7.0.0 requires-dotnet=11"),
            new("7.0.1", false, "update: reinstall-below=7.0.0"),
            new("7.1.0-beta1", true, "update: reinstall-below=7.0.0"),
        ]);

        Assert.Equal("7.0.0", chosen?.Version.ToString());
        Assert.Equal(11, chosen?.Rules.RequiredSdkMajor);
    }

    [Fact]
    public void Choose_WithoutRelease_TakesTheNewestPrerelease()
    {
        var chosen = ToolRelease.Choose([new("6.0.9", true, null), new("7.0.0-beta1", true, null), new("7.0.0-beta2", true, null)]);

        Assert.Equal("7.0.0-beta2", chosen?.Version.ToString());
        Assert.Equal(UpdateLine.MinimumSdkMajor, chosen?.Rules.RequiredSdkMajor);
    }

    [Fact]
    public void Choose_WithoutTool_IsNull()
    {
        Assert.Null(ToolRelease.Choose([new("6.0.9", true, null), new("7.0.0", false, null)]));
    }

    [Fact]
    public void ReadEntries_ReadsTheInlinedPagesOfARegistration()
    {
        const string json = """
            {
              "count": 1,
              "items": [
                {
                  "@id": "https://api.nuget.org/v3/registration5-gz-semver2/stride.launcher/index.json#page/6.0.8/7.0.0",
                  "items": [
                    { "catalogEntry": { "version": "6.0.8", "description": "Stride Launcher" } },
                    { "catalogEntry": { "version": "7.0.0", "listed": false, "description": "update: requires-dotnet=11" } },
                    { "catalogEntry": { "description": "no version" } }
                  ]
                }
              ]
            }
            """;

        Assert.Equal([new("6.0.8", true, "Stride Launcher"), new("7.0.0", false, "update: requires-dotnet=11")], ToolRelease.ReadEntries(json));
    }

    static DotNetInstall Install(string[] runtimes, string[] sdks)
    {
        static List<DotNetVersion> Parse(string[] versions) => [.. versions.Select(x => DotNetVersion.TryParse(x, out var v) ? v : throw new FormatException(x))];
        return new DotNetInstall(@"C:\dotnet", @"C:\dotnet\dotnet.exe", new Dictionary<string, IReadOnlyList<DotNetVersion>> { ["Microsoft.NETCore.App"] = Parse(runtimes) }, Parse(sdks));
    }
}
