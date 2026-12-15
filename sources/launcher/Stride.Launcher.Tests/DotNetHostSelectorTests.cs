// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets;
using Stride.DotNetEnvironment;
using Xunit;
using static Stride.Core.Assets.DotNetHostSelector;

namespace Stride.Launcher.Tests;

public class DotNetHostSelectorTests
{
    static readonly string[] Wpf = ["Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App"];

    static DotNetVersion V(string text) => DotNetVersion.TryParse(text, out var version) ? version : throw new FormatException(text);

    static DotNetInstall Install(string[] netcore, string[] desktop, string[] sdks) => new("root", "root/dotnet",
        new Dictionary<string, IReadOnlyList<DotNetVersion>>
        {
            ["Microsoft.NETCore.App"] = netcore.Select(V).ToList(),
            ["Microsoft.WindowsDesktop.App"] = desktop.Select(V).ToList(),
        },
        sdks.Select(V).ToList());

    static readonly DotNetInstall Full = Install(["10.0.11", "11.0.2", "12.0.0"], ["10.0.11", "11.0.2", "12.0.0"], ["10.0.400", "11.0.100", "12.0.100"]);

    // The SDK dotnet picks: the newest installed, or the one a global.json asks for.
    static DotNetSdkResolver.Sdk Sdk(string version, string? globalJson = null) => new($"root/sdk/{version}", globalJson, globalJson != null ? version : null);

    static readonly DotNetSdkResolver.Sdk Sdk10 = Sdk("10.0.400");

    [Fact]
    public void NoRequirementUsesCurrent()
    {
        var decision = Resolve(10, 10, null, Sdk10, null, false, Wpf, Full);
        Assert.Equal(DecisionKind.UseCurrent, decision.Kind);
        Assert.Equal(10, decision.Major);
    }

    [Fact]
    public void RequirementAtOrBelowCurrentUsesCurrent()
    {
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, 10, Sdk10, null, false, Wpf, Full).Kind);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, 8, Sdk10, null, false, Wpf, Full).Kind);
    }

    [Fact]
    public void RelaunchesOnTheRequiredMajor()
    {
        var decision = Resolve(10, 10, 11, Sdk("11.0.100"), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(11, decision.Major);
    }

    [Fact]
    public void ANewerSdkThatIsOnlyTheNewestKeepsTheMajor()
    {
        // SDK 10 and 11 installed, no global.json: dotnet picks 11, but the editor stays on 10 and loads SDK 10
        var tenAndEleven = Install(["10.0.11", "11.0.2"], ["10.0.11", "11.0.2"], ["10.0.400", "11.0.100"]);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, null, Sdk("11.0.100"), null, false, Wpf, tenAndEleven).Kind);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, 10, Sdk("11.0.100"), null, false, Wpf, tenAndEleven).Kind);

        // A .NET 11 game still needs .NET 11
        var decision = Resolve(10, 10, 11, Sdk("11.0.100"), null, false, Wpf, tenAndEleven);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(11, decision.Major);
    }

    [Fact]
    public void RelaunchesOnTheSdkMajorAGlobalJsonPicks()
    {
        var decision = Resolve(10, 10, 10, Sdk("11.0.100", "game/global.json"), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(11, decision.Major);

        // A global.json that keeps SDK 10 keeps the editor's own major
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, 10, Sdk("10.0.400", "game/global.json"), null, false, Wpf, Full).Kind);
    }

    [Fact]
    public void WithoutAnSdkOfItsMajorRunsOnTheNextMajorThatHasOne()
    {
        // Only .NET 11: started directly, the editor rolled forward to 11 and stays; started by the launcher or the CLI, it is re-executed on 11
        var elevenOnly = Install(["11.0.2"], ["11.0.2"], ["11.0.100"]);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(11, 10, null, Sdk("11.0.100"), null, false, Wpf, elevenOnly).Kind);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(11, 10, 10, Sdk("11.0.100"), null, false, Wpf, elevenOnly).Kind);
        var decision = Resolve(10, 10, 10, Sdk("11.0.100"), null, false, Wpf, elevenOnly);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(11, decision.Major);

        // SDK 11 and 12, no SDK 10: the lowest that is there, not the newest
        var noSdk10 = Install(["10.0.11", "11.0.2", "12.0.0"], ["10.0.11", "11.0.2", "12.0.0"], ["11.0.100", "12.0.100"]);
        Assert.Equal(11, Resolve(10, 10, 10, Sdk("12.0.100"), null, false, Wpf, noSdk10).Major);

        // A major with neither an SDK of its own nor one it loads is skipped: 11 lacks the desktop runtime, 12 an SDK
        var gaps = Install(["10.0.11", "11.0.2", "12.0.0", "13.0.0"], ["10.0.11", "12.0.0", "13.0.0"], ["11.0.100", "13.0.100"]);
        Assert.Equal(13, Resolve(10, 10, 10, Sdk("13.0.100"), null, false, Wpf, gaps).Major);
    }

    [Fact]
    public void AGameNewerThanTheSdkIsReported()
    {
        // Only .NET 10, and a .NET 11 game
        var tenOnly = Install(["10.0.11"], ["10.0.11"], ["10.0.400"]);
        var decision = Resolve(10, 10, 11, Sdk("10.0.400"), null, false, Wpf, tenOnly);
        Assert.Equal(DecisionKind.Missing, decision.Kind);
        Assert.Equal(11, decision.Major);
        Assert.StartsWith("This project needs .NET 11, but no .NET 11 SDK is installed", decision.Reason);

        // The .NET 11 runtime alone doesn't build it
        var runtime11 = Install(["10.0.11", "11.0.2"], ["10.0.11", "11.0.2"], ["10.0.400"]);
        Assert.Equal(DecisionKind.Missing, Resolve(10, 10, 11, Sdk("10.0.400"), null, false, Wpf, runtime11).Kind);

        // Nor an SDK 10 a global.json picks, while SDK 11 is there
        decision = Resolve(10, 10, 11, Sdk("10.0.400", "game/global.json"), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Missing, decision.Kind);
        Assert.StartsWith("This project needs .NET 11, but the global.json file game/global.json picks the .NET 10.0.400 SDK", decision.Reason);
    }

    [Fact]
    public void MovesDownToTheSdkMajor()
    {
        // An editor re-executed on .NET 11 for another session; this one's SDK is 10
        var decision = Resolve(11, 10, 10, Sdk("10.0.400", "game/global.json"), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(10, decision.Major);

        // Also when SDK 11 is only the newest installed
        decision = Resolve(11, 10, 10, Sdk("11.0.100"), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(10, decision.Major);
    }

    [Fact]
    public void SkipsAMajorWithoutTheFrameworks()
    {
        var install = Install(["10.0.11", "11.0.2", "12.0.0"], ["10.0.11", "12.0.0"], ["10.0.400", "11.0.100", "12.0.100"]);
        var decision = Resolve(10, 10, 11, Sdk("12.0.100"), null, false, Wpf, install);
        Assert.Equal(DecisionKind.Relaunch, decision.Kind);
        Assert.Equal(12, decision.Major);
    }

    [Fact]
    public void ReportsAMissingFramework()
    {
        var install = Install(["10.0.11", "11.0.2"], ["10.0.11"], ["10.0.400", "11.0.100"]);
        var decision = Resolve(10, 10, 11, Sdk("11.0.100"), null, false, Wpf, install);
        Assert.Equal(DecisionKind.Missing, decision.Kind);
        Assert.Equal(11, decision.Major);
        Assert.Contains("Microsoft.WindowsDesktop.App", decision.Reason);
    }

    [Fact]
    public void ReportsAMissingSdk()
    {
        var pinned = Resolve(10, 10, 10, new DotNetSdkResolver.Sdk(null, "game/global.json", "11.0.100"), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Missing, pinned.Kind);
        Assert.Equal(11, pinned.Major);
        Assert.StartsWith("The global.json file game/global.json asks for the .NET SDK 11.0.100, which is not installed", pinned.Reason);

        var none = Resolve(10, 10, null, new DotNetSdkResolver.Sdk(null, null, null), null, false, Wpf, Full);
        Assert.Equal(DecisionKind.Missing, none.Kind);
        Assert.StartsWith("No .NET SDK is installed", none.Reason);
    }

    [Fact]
    public void AChoiceOnlyRaisesTheMajor()
    {
        Assert.Equal(12, Resolve(10, 10, 12, Sdk("12.0.100"), 11, false, Wpf, Full).Major);
        Assert.Equal(11, Resolve(10, 10, 10, Sdk10, 11, false, Wpf, Full).Major);
        Assert.Equal(11, Resolve(10, 10, null, Sdk10, 11, false, Wpf, Full).Major);
        Assert.Equal(12, Resolve(10, 10, null, Sdk("11.0.100"), 12, false, Wpf, Full).Major);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, null, Sdk10, 10, false, Wpf, Full).Kind);
    }

    [Fact]
    public void MissingMessageNamesWhatAskedForTheMajor()
    {
        var onlyDesktop10 = Install(["10.0.11", "11.0.2", "12.0.0", "13.0.0"], ["10.0.11"], ["10.0.400", "11.0.100"]);
        Assert.StartsWith("This project needs .NET 12,", Resolve(10, 10, 12, Sdk("11.0.100"), 11, false, Wpf, onlyDesktop10).Reason);
        Assert.StartsWith("Game Studio was asked to run on .NET 13 or newer,", Resolve(10, 10, 11, Sdk("11.0.100"), 13, false, Wpf, onlyDesktop10).Reason);
        Assert.StartsWith("The global.json file game/global.json picks the .NET 11.0.100 SDK, which needs .NET 11,", Resolve(10, 10, 10, Sdk("11.0.100", "game/global.json"), null, false, Wpf, onlyDesktop10).Reason);
        var noSdk10 = Install(["10.0.11", "11.0.2"], ["10.0.11"], ["11.0.100"]);
        Assert.StartsWith("No .NET 10 SDK is installed, and the .NET 11.0.100 SDK needs .NET 11,", Resolve(10, 10, 10, Sdk("11.0.100"), null, false, Wpf, noSdk10).Reason);
    }

    [Fact]
    public void NeverRelaunchesTwice()
    {
        var decision = Resolve(10, 10, 11, Sdk("11.0.100"), null, true, Wpf, Full);
        Assert.Equal(DecisionKind.Missing, decision.Kind);
    }

    [Fact]
    public void NoInstallIsMissing()
    {
        Assert.Equal(DecisionKind.Missing, Resolve(10, 10, 11, null, null, false, Wpf, null).Kind);
        Assert.Equal(DecisionKind.UseCurrent, Resolve(10, 10, 10, null, null, false, Wpf, null).Kind);
    }

    [Theory]
    [InlineData("net11.0", 11)]
    [InlineData("net11.0-windows7.0", 11)]
    [InlineData("NET8.0-android", 8)]
    [InlineData("11", 11)]
    [InlineData("11.0.100-rc.1.25451.107", 11)]
    [InlineData("net472", null)]
    [InlineData("netstandard2.1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParsesMajors(string? value, int? expected)
    {
        Assert.Equal(expected, ParseMajor(value));
    }

    [Fact]
    public void OrdersVersions()
    {
        Assert.True(V("10.0.11").CompareTo(V("10.0.10")) > 0);
        Assert.True(V("11.0.0").CompareTo(V("11.0.0-rc.1.25451.107")) > 0);
        Assert.True(V("11.0.0-preview.7").CompareTo(V("11.0.0-rc.1")) < 0);
        Assert.Equal(V("11.0.2"), Full.Highest("Microsoft.NETCore.App", 11));
        Assert.Null(Full.Highest("Microsoft.NETCore.App", 9));
    }

    [Fact]
    public void RequiredMajorComesFromTheExecutables()
    {
        using var temp = new TempDirectory();
        temp.Write("Game/Game.csproj", "<Project><PropertyGroup><TargetFramework>net12.0</TargetFramework></PropertyGroup></Project>");
        temp.Write("Game.Windows/Game.Windows.csproj", "<Project><PropertyGroup><OutputType>WinExe</OutputType><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks></PropertyGroup></Project>");
        temp.Write("Game.sln", """
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Game", "Game\Game.csproj", "{1}"
            Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Game.Windows", "Game.Windows\Game.Windows.csproj", "{2}"
            """);
        Assert.Equal(11, GetRequiredMajor(temp.Path("Game.sln")));
        Assert.Equal(12, GetRequiredMajor(temp.Path("Game/Game.csproj")));

        // The restored assets file wins over the csproj text.
        temp.Write("Game.Windows/obj/project.assets.json", """{ "project": { "frameworks": { "net13.0": {} } } }""");
        Assert.Equal(13, GetRequiredMajor(temp.Path("Game.sln")));
    }

    [Fact]
    public void RequiredMajorIsTheFirstTargetFramework()
    {
        // The editor loads a multi-targeting project's first framework, so that one decides.
        using var temp = new TempDirectory();
        temp.Write("Game.Windows/Game.Windows.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup></Project>");
        Assert.Equal(10, GetRequiredMajor(temp.Path("Game.Windows/Game.Windows.csproj")));

        temp.Write("Game.Windows/obj/project.assets.json", """{ "project": { "frameworks": { "net11.0": {}, "net10.0": {} } } }""");
        Assert.Equal(11, GetRequiredMajor(temp.Path("Game.Windows/Game.Windows.csproj")));
    }

    [Fact]
    public void AProjectEditedAfterItsRestoreUsesItsOwnTargetFramework()
    {
        // Moving a project to a newer .NET and opening it before any restore: the assets file still has the old framework.
        using var temp = new TempDirectory();
        temp.Write("Game.Windows/obj/project.assets.json", """{ "project": { "frameworks": { "net10.0": {} } } }""");
        File.SetLastWriteTimeUtc(temp.Path("Game.Windows/obj/project.assets.json"), DateTime.UtcNow.AddMinutes(-10));
        temp.Write("Game.Windows/Game.Windows.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net12.0</TargetFramework></PropertyGroup></Project>");
        Assert.Equal(12, GetRequiredMajor(temp.Path("Game.Windows/Game.Windows.csproj")));

        // A framework the csproj only names through a property still comes from the assets file.
        temp.Write("Game.Windows/Game.Windows.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>$(GameFramework)</TargetFramework></PropertyGroup></Project>");
        Assert.Equal(10, GetRequiredMajor(temp.Path("Game.Windows/Game.Windows.csproj")));
    }

    [Fact]
    public void HostSelectionSupportIsReadFromTheAssembly()
    {
        // This test assembly references the selector; the core library does not; a missing file is "no".
        Assert.True(SupportsHostSelection(typeof(DotNetHostSelectorTests).Assembly.Location));
        Assert.False(SupportsHostSelection(typeof(object).Assembly.Location));
        Assert.False(SupportsHostSelection(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "missing.dll")));
    }

    [Fact]
    public void RequiredMajorReadsSlnx()
    {
        using var temp = new TempDirectory();
        temp.Write("Game.Windows/Game.Windows.csproj", "<Project><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        temp.Write("Game.slnx", """<Solution><Folder Name="/Platforms/"><Project Path="Game.Windows/Game.Windows.csproj" /></Folder></Solution>""");
        Assert.Equal(11, GetRequiredMajor(temp.Path("Game.slnx")));
        Assert.Null(GetRequiredMajor(temp.Path("Missing.sln")));
    }

    [Fact]
    public void ResolvesTheSdkAsDotnetDoes()
    {
        // Against the .NET installation running this test
        var root = DotNetSdkResolver.CurrentDotNetRoot()!;
        var installed = DotNetInstall.FromRoot(root).Sdks;
        Assert.NotEmpty(installed);

        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Path("a/b"));
        var oldest = installed[0].Text;
        temp.Write("global.json", $$"""{ "sdk": { "version": "{{oldest}}", "rollForward": "disable" } }""");
        var sdk = DotNetSdkResolver.Resolve(root, temp.Path("a/b"))!;
        Assert.Equal(oldest, sdk.Version);
        Assert.Equal(installed[0].Major, sdk.Major);
        Assert.Equal(temp.Path("global.json"), sdk.GlobalJsonPath);

        // A pin on an SDK that isn't installed resolves to none, with what was asked for
        temp.Write("a/global.json", """{ "sdk": { "version": "99.0.100", "rollForward": "disable" } }""");
        sdk = DotNetSdkResolver.Resolve(root, temp.Path("a/b"))!;
        Assert.Null(sdk.Directory);
        Assert.Equal("99.0.100", sdk.RequestedVersion);
    }

    [Fact]
    public void OnThisMachineTheNewestSdkDoesNotMoveTheMajor()
    {
        // Against the .NET installation running this test, in a folder without global.json
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Path("game"));
        var root = DotNetSdkResolver.CurrentDotNetRoot()!;
        var current = Environment.Version.Major;
        // Nothing to check unless dotnet picks an SDK of a newer major and one of this major is installed (xunit v2 has no run-time skip)
        if (DotNetSdkResolver.Resolve(root, temp.Path("game"))?.Major is not { } picked || picked <= current || !DotNetInstall.FromRoot(root).HasSdk(current))
            return;

        Assert.Equal(DecisionKind.UseCurrent, ResolveFor(typeof(DotNetHostSelectorTests).Assembly.Location, current, null, [], temp.Path("game")).Kind);
    }

    [Fact]
    public void RuntimeConfigIsRewrittenForEveryFramework()
    {
        using var temp = new TempDirectory();
        var previousDirectory = RuntimeConfigDirectory;
        RuntimeConfigDirectory = temp.Path("host");
        try
        {
        temp.Write("app/App.runtimeconfig.json", """
            {
              "runtimeOptions": {
                "tfm": "net10.0",
                "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
                "configProperties": { "System.GC.Server": true }
              }
            }
            """);
        var install = Install(["10.0.11", "11.0.1", "11.0.3"], ["11.0.3"], ["11.0.100"]);
        var config = WriteRuntimeConfig(temp.Path("app/App.dll"), 11, install);
        var text = File.ReadAllText(config);
        Assert.Contains("\"frameworks\"", text);
        Assert.Contains("\"version\": \"11.0.3\"", text);
        Assert.Contains("\"rollForward\": \"LatestPatch\"", text);
        Assert.Contains("\"System.GC.Server\": true", text);
        Assert.DoesNotContain("\"framework\":", text);

        var startInfo = RelaunchStartInfo(temp.Path("app/App.dll"), 11, ["a", RelaunchedArg], install);
        Assert.Equal(["exec", "--runtimeconfig", config, temp.Path("app/App.dll"), "a", RelaunchedArg], startInfo.ArgumentList);
        Assert.Equal(["Microsoft.NETCore.App"], ReadFrameworks(temp.Path("app/App.dll")));
        Assert.Equal(10, ReadNativeMajor(temp.Path("app/App.dll")));
        }
        finally
        {
            RuntimeConfigDirectory = previousDirectory;
        }
    }

    sealed class TempDirectory : IDisposable
    {
        readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "stride-host-tests", Guid.NewGuid().ToString("N"));

        public string Path(string relative) => System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative));

        public void Write(string relative, string content)
        {
            var path = Path(relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Dispose()
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
