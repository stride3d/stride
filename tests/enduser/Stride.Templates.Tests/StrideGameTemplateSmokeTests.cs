// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Text;
using Stride.Tests;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Templates.Tests;

/// <summary>
/// End-to-end smoke for the Stride template packages: dotnet pack → dotnet new install →
/// dotnet new <c>&lt;template&gt;</c> for each of stride-game, stride-fps, stride-csharp-beginner,
/// plus the stride-pack-buildingblocks asset pack instantiated into the generated blank game.
/// Validates that the orchestrator output and the packed nupkg shape produce instantiable
/// projects through the dotnet new template engine. A subsequent <c>dotnet restore</c> isn't
/// run — it'd need <see cref="Stride"/>.Engine in bin/packages or on nuget.org, neither of
/// which is reliably available on a fresh CI runner that only builds the templates slnf.
/// </summary>
public class StrideGameTemplateSmokeTests
{
    private readonly ITestOutputHelper output;

    public StrideGameTemplateSmokeTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public void PackInstallInstantiate()
    {
        var repoRoot = FindRepoRoot();
        var enginePackagesDir = Path.Combine(repoRoot, "bin", "packages");
        Assert.True(Directory.Exists(enginePackagesDir),
            $"Expected bin/packages/ to exist at {enginePackagesDir}. Build the engine first " +
            "(any normal test run does this transitively).");

        // Covers all preprocessor variants:
        //   - blank game (Stride.Templates.Games → stride-game): NewGame body, no sample-derived steps
        //   - starter (Stride.Templates.Games.Starters → stride-fps): full preprocessor incl. dep
        //     collapse / asset prune / source-name rename
        //   - sample (Stride.Templates.Samples → stride-csharp-beginner): same preprocessor flow as
        //     starters but smaller asset set
        //   - asset pack (Stride.Templates.AssetPacks → stride-pack-buildingblocks): item-template
        //     variant, validated separately by instantiating into the blank game (no project of
        //     its own, so it's excluded from the InstantiateAndValidate loop below)
        var packagesToPack = new[]
        {
            ("Stride.Templates.Games",          "stride-game",            "SmokeBlankGame"),
            ("Stride.Templates.Games.Starters", "stride-fps",             "SmokeFps"),
            ("Stride.Templates.Samples",        "stride-csharp-beginner", "SmokeTutorial"),
            ("Stride.Templates.AssetPacks",     "",                       ""),
        };
        var nupkgs = new List<string>();
        foreach (var (packageId, _, _) in packagesToPack)
        {
            var csproj = Path.Combine(repoRoot, "sources", "templates", packageId, $"{packageId}.csproj");
            Assert.True(File.Exists(csproj), $"Templates csproj not found at {csproj}");

            // Stride.Templates.Common.targets sets PackageOutputPath=$(StrideRoot)bin\packages\,
            // so all Stride.Templates.* pack outputs land in the engine's shared package feed
            // dir (same one consumers will restore from). Building this test project packs
            // Stride.Templates.Games; the content packs exist only after a build with
            // StridePackContentTemplates on (CI), so locally the build below makes them.
            string? nupkg = FindNupkg(enginePackagesDir, packageId);
            if (nupkg == null)
            {
                output.WriteLine($"No pre-built nupkg for {packageId}; building it.");
                // These projects pack on build ('dotnet pack' would skip building the preprocessor they use). The
                // content packs (Starters, Samples, AssetPacks) only pack when opted in; Games ignores the flag.
                var packResult = RunDotnet(repoRoot, "build", csproj, "-c", "Debug", "--nologo", "-v", "minimal", "-p:StridePackContentTemplates=true");
                Assert.True(packResult.exitCode == 0, $"dotnet build {packageId} failed:\n{packResult.output}");
                nupkg = FindNupkg(enginePackagesDir, packageId);
            }
            Assert.NotNull(nupkg);
            output.WriteLine($"Using nupkg: {nupkg}");
            nupkgs.Add(nupkg);
        }

        // Step 2: instantiate in an isolated workspace. Each test run gets its own dir so parallel
        // runs and previous failures don't interfere; tracked install is scoped to the nupkg path
        // so we can uninstall cleanly at the end.
        var workspace = Path.Combine(Path.GetTempPath(), "stride-template-smoke-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(workspace);
        try
        {
            // Pre-clean any leftover install from a prior aborted run; ignore failure if not
            // installed. dotnet new install errors with exit 106 if the package file is already
            // in ~/.templateengine/packages/.
            foreach (var (packageId, _, _) in packagesToPack)
                RunDotnet(workspace, "new", "uninstall", packageId);

            foreach (var nupkg in nupkgs)
            {
                var installResult = RunDotnet(workspace, "new", "install", nupkg);
                Assert.True(installResult.exitCode == 0, $"dotnet new install {nupkg} failed:\n{installResult.output}");
            }

            try
            {
                foreach (var (_, shortName, projectName) in packagesToPack)
                {
                    if (shortName.Length == 0)
                        continue;
                    InstantiateAndValidate(workspace, templateShortName: shortName, projectName: projectName, isSample: true);
                }
                InstantiateAndValidate(workspace, templateShortName: "stride-library", projectName: "SmokeLibrary", isSample: false);

                InstantiateUpdateOnlyAndValidate(workspace, projectName: "SmokeUpdateOnly");
                InstantiateSpacedNameAndValidate(workspace, projectName: "Smoke Spaced Game");
                InstantiateSkipSolutionAndValidate(workspace, projectName: "SmokeSkipSolution");
                InstantiatePluginExampleDottedNameAndValidate(workspace, pluginName: "Smoke.Fog", typeName: "Fog");
                InstantiateEmptyPluginAndValidate(workspace, pluginName: "SmokeEmptyPlugin");
                InstantiateAssetPackAndValidate(workspace, gameProjectName: "SmokeBlankGame");
            }
            finally
            {
                // Uninstall by package id, not by path: dotnet new install copies the nupkg
                // into its tracking dir and registers it by id, so the original path is no
                // longer a valid uninstall target.
                foreach (var (packageId, _, _) in packagesToPack)
                    RunDotnet(workspace, "new", "uninstall", packageId);
            }
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Instantiates the given template with <c>-n &lt;projectName&gt;</c> and statically
    /// validates the generated library csproj (Stride.Engine PackageReference is present).
    /// The library is the package-bearing project in every Stride template variant;
    /// per-platform exec projects may not exist (e.g. CSharpBeginner has Windows-only).
    /// </summary>
    private void InstantiateAndValidate(string workspace, string templateShortName, string projectName, bool isSample)
    {
        var newResult = RunDotnet(workspace, "new", templateShortName, "-n", projectName);
        Assert.True(newResult.exitCode == 0, $"dotnet new {templateShortName} failed:\n{newResult.output}");

        var instantiated = Path.Combine(workspace, projectName);
        Assert.True(Directory.Exists(instantiated), $"Instantiated project dir missing at {instantiated}");

        // Two layouts in the wild: stride-game uses the post-restructure flat layout
        // (<Name>/<Name>.csproj — no .Game suffix); sample-derived templates (starters, samples)
        // keep the older nested layout (<Name>.Game/<Name>.Game.csproj). Try the flat one first.
        var libraryCsproj = Path.Combine(instantiated, projectName, $"{projectName}.csproj");
        if (!File.Exists(libraryCsproj))
            libraryCsproj = Path.Combine(instantiated, $"{projectName}.Game", $"{projectName}.Game.csproj");
        Assert.True(File.Exists(libraryCsproj), $"Expected library csproj at <{instantiated}>/{{{projectName},{projectName}.Game}}/...");

        // Static check on the generated csproj instead of a NuGet restore. A real restore would
        // need Stride.Engine in bin/packages or on nuget.org; on a fresh CI runner that built
        // only the templates slnf, neither has it (Stride.Engine isn't a transitive build dep
        // of the test). The PackageReference being present + non-empty version is what restore
        // would ultimately validate.
        var csprojText = File.ReadAllText(libraryCsproj);
        Assert.True(csprojText.Contains("<PackageReference Include=\"Stride.Engine\""),
            $"Generated {Path.GetFileName(libraryCsproj)} missing Stride.Engine PackageReference:\n{csprojText}");

        // Build metadata (+g<sha> on release builds) must not leak into the stamped version.
        var version = System.Text.RegularExpressions.Regex.Match(csprojText, "Stride\\.Engine\"\\s+Version=\"([^\"]+)\"");
        Assert.True(version.Success && version.Groups[1].Value.Length > 0,
            $"Generated {Path.GetFileName(libraryCsproj)} has no version on its Stride.Engine PackageReference:\n{csprojText}");
        Assert.DoesNotContain("+", version.Groups[1].Value);

        AssertSolutionAndGitIgnore(instantiated, isSample);
        AssertRecordsStrideVersion(instantiated);
    }

    /// <summary>
    /// A sample (<c>!TemplateSample</c>) is a whole solution: it gets a solution and a .gitignore at its root. Other
    /// templates (library, plugin) are added to an existing solution, so they get neither.
    /// </summary>
    private static void AssertSolutionAndGitIgnore(string instantiated, bool isSample)
    {
        var solutions = Directory.EnumerateFiles(instantiated, "*.sln", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(instantiated, "*.slnx", SearchOption.TopDirectoryOnly))
            .Select(Path.GetFileName)
            .ToList();
        var hasGitIgnore = File.Exists(Path.Combine(instantiated, ".gitignore"));
        if (isSample)
        {
            Assert.True(solutions.Count == 1, $"Expected one solution under {instantiated}, found [{string.Join(", ", solutions)}]");
            Assert.True(hasGitIgnore, $"Expected a .gitignore under {instantiated}");
        }
        else
        {
            Assert.True(solutions.Count == 0, $"Expected no solution under {instantiated}, found [{string.Join(", ", solutions)}]");
            Assert.False(hasGitIgnore, $"Expected no .gitignore under {instantiated}");
        }
    }

    private static Version NumberPart(string version) => Version.Parse(version.Split('-', '+')[0]);

    /// <summary>
    /// Every project of a new project records, in one Stride upgrade record, the Stride version its content is written for:
    /// at most the version of the template's Stride.Engine references, also in the projects that get Stride through a
    /// project reference.
    /// </summary>
    private static void AssertRecordsStrideVersion(string instantiated)
    {
        var projects = Directory.EnumerateFiles(instantiated, "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(x => x, x => System.Xml.Linq.XDocument.Load(x));
        Assert.NotEmpty(projects);
        var engineVersion = projects.Values
            .SelectMany(x => x.Descendants("PackageReference"))
            .Where(x => (string?)x.Attribute("Include") == "Stride.Engine")
            .Select(x => (string?)x.Attribute("Version"))
            .FirstOrDefault();
        foreach (var (path, project) in projects)
        {
            var record = (string?)project.Descendants("StrideUpgradeRecord").SingleOrDefault(x => (string?)x.Attribute("Include") == "Stride")?.Attribute("Version");
            Assert.True(!string.IsNullOrEmpty(record) && !record.Contains('$'), $"{Path.GetFileName(path)} records no Stride version:\n{project}");
            // A sample moved to the build that packs it keeps the version its content is written for
            if (engineVersion is not null)
                Assert.True(NumberPart(record) <= NumberPart(engineVersion), $"{Path.GetFileName(path)} records {record}, above its engine {engineVersion}");
        }
    }

    /// <summary>
    /// Regression for #3262: stride-game with <c>updateOnly=true</c> (the mode GameStudio's Update
    /// Platforms flow drives) must emit only the requested per-platform exec project and never the
    /// shared game library. A stale <c>MyTemplate/</c> exclude path silently matched nothing after
    /// the library dir was renamed to <c>MyTemplate.Game/</c>, so the library got regenerated as a
    /// spurious <c>&lt;Name&gt;.Game</c> project.
    /// </summary>
    private void InstantiateUpdateOnlyAndValidate(string workspace, string projectName)
    {
        var newResult = RunDotnet(workspace, "new", "stride-game", "-n", projectName,
            "--updateOnly", "true", "--platforms", "windows");
        Assert.True(newResult.exitCode == 0, $"dotnet new stride-game --updateOnly failed:\n{newResult.output}");

        var instantiated = Path.Combine(workspace, projectName);
        Assert.True(Directory.Exists(Path.Combine(instantiated, $"{projectName}.Windows")),
            $"updateOnly must emit the requested exec project {projectName}.Windows/ under {instantiated}");
        Assert.False(Directory.Exists(Path.Combine(instantiated, $"{projectName}.Game")),
            $"updateOnly must not regenerate the shared game library {projectName}.Game/ (issue #3262)");
        Assert.Empty(Directory.EnumerateFiles(instantiated, "*.slnx", SearchOption.AllDirectories));
        AssertRecordsStrideVersion(instantiated);
    }

    /// <summary>
    /// stride-game with <c>skipSolution=true</c> (what GameStudio's New Game flow passes, since the
    /// session writes its own solution) must emit the projects but no solution file.
    /// </summary>
    private void InstantiateSkipSolutionAndValidate(string workspace, string projectName)
    {
        var newResult = RunDotnet(workspace, "new", "stride-game", "-n", projectName,
            "--skipSolution", "true", "--platforms", "windows");
        Assert.True(newResult.exitCode == 0, $"dotnet new stride-game --skipSolution failed:\n{newResult.output}");

        var instantiated = Path.Combine(workspace, projectName);
        Assert.True(Directory.Exists(Path.Combine(instantiated, $"{projectName}.Game")),
            $"skipSolution must still emit the game library {projectName}.Game/ under {instantiated}");
        Assert.True(Directory.Exists(Path.Combine(instantiated, $"{projectName}.Windows")),
            $"skipSolution must still emit the exec project {projectName}.Windows/ under {instantiated}");
        Assert.Empty(Directory.EnumerateFiles(instantiated, "*.slnx", SearchOption.AllDirectories));
        AssertRecordsStrideVersion(instantiated);
    }

    /// <summary>
    /// stride-plugin-example with a dotted name (the NuGet convention): project names and namespaces keep the dots, the types
    /// are named after the last segment, so <c>Smoke.Fog</c> declares <c>Smoke.Fog.FogComponent</c> (not the invalid
    /// <c>Smoke.FogComponent</c>) and its asset file extension is <c>.sdfog</c>.
    /// </summary>
    private void InstantiatePluginExampleDottedNameAndValidate(string workspace, string pluginName, string typeName)
    {
        var newResult = RunDotnet(workspace, "new", "stride-plugin-example", "-n", pluginName);
        Assert.True(newResult.exitCode == 0, $"dotnet new stride-plugin-example -n {pluginName} failed:\n{newResult.output}");

        var instantiated = Path.Combine(workspace, pluginName);
        AssertSolutionAndGitIgnore(instantiated, isSample: false);
        var component = Path.Combine(instantiated, pluginName, $"{typeName}Component.cs");
        Assert.True(File.Exists(component), $"Expected the component at {component}");
        var componentText = File.ReadAllText(component);
        Assert.Contains($"namespace {pluginName};", componentText);
        Assert.Contains($"public class {typeName}Component", componentText);
        Assert.Contains($"[assembly: AssetFileExtension(\".sd{typeName.ToLowerInvariant()}\", typeof({pluginName}.{typeName}Data))]", File.ReadAllText(Path.Combine(instantiated, pluginName, $"{typeName}Data.cs")));
        Assert.True(File.Exists(Path.Combine(instantiated, $"{pluginName}.Assets", $"{pluginName}.Assets.csproj")), "Expected the Assets project to keep the dotted name");
        Assert.Contains($"public class {typeName}Asset ", File.ReadAllText(Path.Combine(instantiated, $"{pluginName}.Assets", $"{typeName}Asset.cs")));
        Assert.Contains($"public sealed class {typeName}EditorPlugin ", File.ReadAllText(Path.Combine(instantiated, $"{pluginName}.Editor", $"{typeName}EditorPlugin.cs")));
        AssertRecordsStrideVersion(instantiated);
    }

    /// <summary>
    /// stride-plugin: check if all three projects are created, there are no C# files, solution + gitignore and engine version.
    /// </summary>
    private void InstantiateEmptyPluginAndValidate(string workspace, string pluginName)
    {
        var newResult = RunDotnet(workspace, "new", "stride-plugin", "-n", pluginName);
        Assert.True(newResult.exitCode == 0, $"dotnet new stride-plugin -n {pluginName} failed:\n{newResult.output}");

        var instantiated = Path.Combine(workspace, pluginName);
        Assert.True(File.Exists(Path.Combine(instantiated, pluginName, $"{pluginName}.csproj")));
        Assert.True(File.Exists(Path.Combine(instantiated, $"{pluginName}.Assets", $"{pluginName}.Assets.csproj")));
        Assert.True(File.Exists(Path.Combine(instantiated, $"{pluginName}.Editor", $"{pluginName}.Editor.csproj")));
        Assert.Empty(Directory.EnumerateFiles(instantiated, "*.cs", SearchOption.AllDirectories));
        AssertSolutionAndGitIgnore(instantiated, isSample: false);
        AssertRecordsStrideVersion(instantiated);
    }

    /// <summary>
    /// Regression for #3356: a project name with spaces. The template engine used to substitute
    /// the name in file contents through its safe form (<c>Smoke_Spaced_Game</c>) but rename
    /// files with the raw value, so the .slnx and the exec project pointed at
    /// <c>Smoke_Spaced_Game.Game/…csproj</c> while the file on disk was
    /// <c>Smoke Spaced Game.Game/….csproj</c>. Contents and file names must now both use the
    /// compact form (<c>SmokeSpacedGame</c>); only the root directory keeps the raw name.
    /// </summary>
    private void InstantiateSpacedNameAndValidate(string workspace, string projectName)
    {
        var newResult = RunDotnet(workspace, "new", "stride-game", "-n", projectName, "--platforms", "windows");
        Assert.True(newResult.exitCode == 0, $"dotnet new stride-game -n \"{projectName}\" failed:\n{newResult.output}");

        var instantiated = Path.Combine(workspace, projectName);
        Assert.True(Directory.Exists(instantiated), $"Root dir must keep the raw name, expected {instantiated}");

        var compactName = projectName.Replace(" ", "");
        var libraryCsproj = Path.Combine(instantiated, $"{compactName}.Game", $"{compactName}.Game.csproj");
        Assert.True(File.Exists(libraryCsproj), $"Expected library csproj at {libraryCsproj}");
        var windowsCsproj = Path.Combine(instantiated, $"{compactName}.Windows", $"{compactName}.Windows.csproj");
        Assert.True(File.Exists(windowsCsproj), $"Expected exec csproj at {windowsCsproj}");

        // Every project path the solution and the exec project reference must exist on disk.
        // The templates write MSBuild-style backslash paths; MSBuild accepts them on every OS,
        // File.Exists does not, so normalize them to the host separator.
        static string ToHostPath(string msbuildPath) => msbuildPath.Replace('\\', Path.DirectorySeparatorChar);
        var slnx = Path.Combine(instantiated, $"{compactName}.slnx");
        Assert.True(File.Exists(slnx), $"Expected solution at {slnx}");
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(slnx), "Path=\"([^\"]+)\""))
        {
            var referenced = Path.Combine(instantiated, ToHostPath(m.Groups[1].Value));
            Assert.True(File.Exists(referenced), $"{Path.GetFileName(slnx)} references missing project {referenced}");
        }
        var windowsCsprojText = File.ReadAllText(windowsCsproj);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(windowsCsprojText, "<ProjectReference Include=\"([^\"]+)\""))
        {
            var referenced = Path.Combine(Path.GetDirectoryName(windowsCsproj)!, ToHostPath(m.Groups[1].Value));
            Assert.True(File.Exists(referenced), $"{Path.GetFileName(windowsCsproj)} references missing project {referenced}");
        }
        Assert.Contains($"<RootNamespace>{compactName}.Windows</RootNamespace>", windowsCsprojText);
    }

    /// <summary>
    /// Instantiates an asset-pack item template (Building blocks) into the game library of the
    /// blank game generated earlier, the way GameStudio / the stride CLI chain packs after
    /// stride-game. Validates the pack's Assets/ + Resources/ landed in the project and that no
    /// template-engine machinery (.template.config) leaked into it.
    /// </summary>
    private void InstantiateAssetPackAndValidate(string workspace, string gameProjectName)
    {
        var gameDir = Path.Combine(workspace, gameProjectName);
        var libraryDir = Path.Combine(gameDir, gameProjectName);
        if (!Directory.Exists(libraryDir))
            libraryDir = Path.Combine(gameDir, $"{gameProjectName}.Game");
        Assert.True(Directory.Exists(libraryDir), $"Game library dir missing under {gameDir}");

        var newResult = RunDotnet(libraryDir, "new", "stride-pack-buildingblocks");
        Assert.True(newResult.exitCode == 0, $"dotnet new stride-pack-buildingblocks failed:\n{newResult.output}");

        Assert.True(File.Exists(Path.Combine(libraryDir, "Assets", "BlocksScene.sdscene")),
            "Asset pack did not drop its Assets/ content into the game library");
        Assert.True(File.Exists(Path.Combine(libraryDir, "Resources", "Models", "Box1x1x1.fbx")),
            "Asset pack did not drop its Resources/ content into the game library");
        // Pack content must merge with, not replace, the game's own assets.
        Assert.True(Directory.EnumerateFiles(Path.Combine(libraryDir, "Assets"), "GameSettings.sdgamesettings").Any(),
            "Game's own assets disappeared after adding the asset pack");
        Assert.False(Directory.Exists(Path.Combine(libraryDir, ".template.config")),
            "Template-engine machinery (.template.config) leaked into the game library");
    }

    private static string? FindNupkg(string dir, string packageId)
    {
        // Glob `{packageId}.*.nupkg` would also match longer-prefix packages (e.g. searching
        // for "Stride.Templates.Games" matches "Stride.Templates.Games.Starters.<ver>.nupkg"
        // because the `*` between packageId and `.nupkg` is unconstrained). Require a digit
        // right after `{packageId}.` to anchor to the version segment.
        var prefix = packageId + ".";
        return Directory.EnumerateFiles(dir, "*.nupkg")
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return name.StartsWith(prefix, StringComparison.Ordinal)
                    && name.Length > prefix.Length
                    && char.IsDigit(name[prefix.Length]);
            })
            .OrderByDescending(File.GetLastWriteTime)
            .FirstOrDefault();
    }

    private (int exitCode, string output) RunDotnet(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = workingDir };
        // No node kept for reuse and no MSBuild server: they would outlive the test, with the DLLs they loaded locked
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var proc = RedirectedProcess.Start(psi, line => stdout.AppendLine(line), line => stderr.AppendLine(line));
        proc.WaitForExit(Timeout.InfiniteTimeSpan, output.WriteLine);
        var combined = (stdout.ToString() + stderr).Trim();
        output.WriteLine($"$ dotnet {string.Join(' ', args)}");
        output.WriteLine($"  → exit {proc.Process.ExitCode}");
        if (combined.Length > 0)
            output.WriteLine(combined);
        return (proc.Process.ExitCode, combined);
    }

    /// <summary>
    /// Walk up from the test's bin dir looking for Stride.slnx as the repo root marker.
    /// The test is launched from tests/enduser/Stride.Templates.Tests/bin/.../ so a few hops up.
    /// </summary>
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Stride.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repo root (no Stride.slnx found walking up from test bin dir)");
    }
}
