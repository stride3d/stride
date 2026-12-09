// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;
using Stride.Assets;
using Stride.Core.Assets;
using Stride.Samples.Generator;
using Xunit;

namespace Stride.Samples.Tests
{
    [CollectionDefinition("UpgradeCorpus", DisableParallelization = true)]
    public class UpgradeCorpusCollection { }

    /// <summary>
    /// Upgrades a copy of each old project of <c>UpgradeCorpus</c>, as its release made it, to this engine: the upgrade finishes
    /// every step, the executables of this platform build, and a second upgrade changes no file.
    /// </summary>
    [Collection("UpgradeCorpus")]
    public class UpgradeCorpusTests
    {
        // The target framework of every project after the upgrade, with the platform of an executable
        private const string UpgradedFramework = "net10.0";
        // The first upgrade of a run restores the old release from nuget.org
        private const int UpgradeTimeoutSeconds = 1800;
        private const int BuildTimeoutSeconds = 900;
        private const string OutputDirName = "upgrade-corpus-out";

        private readonly ITestOutputHelper output;
        public UpgradeCorpusTests(ITestOutputHelper output) => this.output = output;

        public static TheoryData<string> Corpus()
        {
            var corpus = CorpusDirectory(SampleScreenshotTests.WorktreeRoot());
            return Directory.Exists(corpus)
                ? new(Directory.EnumerateDirectories(corpus).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal))
                : [];
        }

        [Theory]
        [MemberData(nameof(Corpus))]
        public void Upgrade(string name)
        {
            var worktree = SampleScreenshotTests.WorktreeRoot();
            var outputRoot = Path.Combine(worktree, OutputDirName);
            var runDirectory = Path.Combine(outputRoot, name);
            var copy = Path.Combine(runDirectory, "project");
            if (Directory.Exists(runDirectory))
                Directory.Delete(runDirectory, recursive: true);
            CopyDirectory(Path.Combine(CorpusDirectory(worktree), name), copy);
            // The NuGet config of the repository's samples: the old Stride.* packages come from nuget.org, the new ones from bin/packages
            File.Copy(Path.Combine(worktree, "samples", "nuget.config"), Path.Combine(outputRoot, "nuget.config"), overwrite: true);

            // The solution at the top, else the project there (a code-only game has no solution), as `stride upgrade` takes them
            var solution = Directory.EnumerateFiles(copy)
                .SingleOrDefault(x => x.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                ?? Directory.EnumerateFiles(copy, "*.csproj").SingleOrDefault()
                ?? throw new FileNotFoundException($"{name} has no solution or project at its top.");
            var projectPaths = Directory.EnumerateFiles(copy, "*.csproj", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
            var before = projectPaths.ToDictionary(x => x, ReadProject);
            var what = $"{name} (Stride {before.Values.Select(x => x.StrideVersion).FirstOrDefault(x => x is not null) ?? "?"} to {StridePackageUpgrader.CurrentVersion})";

            // Upgrade
            var report = Path.Combine(runDirectory, "upgrade-report.md");
            var log = Path.Combine(runDirectory, "upgrade.log");
            var upgrade = Run(what, "upgrade", [SampleGenerator.FindAssetCompiler(), "upgrade", solution, "--no-backup", "--report", report], copy, log, UpgradeTimeoutSeconds, nodeReuse: true);
            if (upgrade.ExitCode != 0)
            {
                // The code upgrade restores and loads the projects at their old frameworks, the mobile ones with their workloads
                var hint = upgrade.Output.Any(x => x.Contains("NETSDK1147", StringComparison.Ordinal))
                    ? " The .NET workloads that the old projects target are missing: install the ones the log names, such as `dotnet workload install android ios`."
                    : "";
                Assert.Fail(Failure(what, "upgrade", $"exit code {upgrade.ExitCode}.{hint} Report: {report}", log, upgrade.Output));
            }

            var problems = new List<string>();
            foreach (var leftover in Directory.EnumerateFiles(copy, UpgradeReportWriter.FileName, SearchOption.AllDirectories))
                problems.Add($"{Path.GetRelativePath(copy, leftover)} lists items left to do by hand.");
            foreach (var path in projectPaths)
                problems.AddRange(CheckUpgradedProject(before[path], ReadProject(path)));
            Assert.True(problems.Count == 0, Failure(what, "upgrade", string.Join("\n", problems) + $"\nReport: {report}", log, upgrade.Output));

            // Build
            var toBuild = projectPaths.Where(x => BuildsHere(ReadProject(x))).ToList();
            if (toBuild.Count == 0)
                output.WriteLine($"[{name}] no executable of this platform to build");
            foreach (var project in toBuild)
            {
                var buildLog = Path.Combine(runDirectory, $"build-{Path.GetFileNameWithoutExtension(project)}.log");
                var build = Run(what, "build", ["build", project], copy, buildLog, BuildTimeoutSeconds);
                Assert.True(build.ExitCode == 0, Failure(what, $"build of {Path.GetFileName(project)}", $"exit code {build.ExitCode}", buildLog, build.Output));
            }

            // Upgrade again: the projects are at this engine already
            var upgraded = Snapshot(copy);
            var againReport = Path.Combine(runDirectory, "upgrade-again-report.md");
            var againLog = Path.Combine(runDirectory, "upgrade-again.log");
            var again = Run(what, "upgrade again", [SampleGenerator.FindAssetCompiler(), "upgrade", solution, "--no-backup", "--report", againReport], copy, againLog, UpgradeTimeoutSeconds, nodeReuse: true);
            Assert.True(again.ExitCode == 0, Failure(what, "upgrade again", $"exit code {again.ExitCode}. Report: {againReport}", againLog, again.Output));
            var changes = Compare(upgraded, Snapshot(copy));
            Assert.True(changes.Count == 0, Failure(what, "upgrade again", "it changed files:\n" + string.Join("\n", changes) + $"\nReport: {againReport}", againLog, again.Output));

            // The logs and reports stay next to it
            if (Environment.GetEnvironmentVariable("STRIDE_TESTS_KEEP") != "1")
            {
                try { Directory.Delete(copy, recursive: true); }
                catch (Exception e) { output.WriteLine($"[cleanup] failed to delete '{copy}': {e.Message}"); }
            }
        }

        // The New Game template is on this engine already: an upgrade of its HDR and LDR assets changes none of them
        [Fact]
        public void NewGameTemplateIsUpToDate()
        {
            const string what = "New Game template";
            var worktree = SampleScreenshotTests.WorktreeRoot();
            var runDirectory = Path.Combine(worktree, OutputDirName, "NewGame-template");
            if (Directory.Exists(runDirectory))
                Directory.Delete(runDirectory, recursive: true);
            Directory.CreateDirectory(runDirectory);
            var log = Path.Combine(runDirectory, "upgrade-newgame.log");

            var script = Path.Combine(worktree, "build", "upgrade-newgame.cs");
            var check = Run(what, "upgrade check", ["run", "--file", script, "--", "--compiler", SampleGenerator.FindAssetCompiler(), "--version", StridePackageUpgrader.CurrentVersion, "--check"], worktree, log, UpgradeTimeoutSeconds);
            Assert.True(check.ExitCode == 0, Failure(what, "upgrade check", $"exit code {check.ExitCode}", log, check.Output));
        }

        private (int ExitCode, IReadOnlyList<string> Output) Run(string what, string phase, IReadOnlyList<string> arguments, string workingDirectory, string log, int timeoutSeconds, bool nodeReuse = false)
        {
            output.WriteLine($"[{what}] {phase}...");
            var watch = Stopwatch.StartNew();
            var result = SampleGenerator.RunDotnet(arguments, workingDirectory, log, timeoutSeconds, nodeReuse);
            output.WriteLine($"[{what}] {phase}: exit code {result.ExitCode} in {watch.Elapsed.TotalSeconds:F0} s");
            return result;
        }

        private static string CorpusDirectory(string worktreeRoot) => Path.Combine(worktreeRoot, "tests", "enduser", "Stride.Samples.Tests", "UpgradeCorpus");

        private static string Failure(string what, string phase, string detail, string log, IReadOnlyList<string> lines)
            => $"{what}, {phase}: {detail}\nLog: {log}\n{SampleGenerator.Tail(lines)}";

        // What the upgrade of a project must give, from the project before
        private static IEnumerable<string> CheckUpgradedProject(ProjectFile before, ProjectFile after)
        {
            var record = after.Records.FirstOrDefault(x => x.Upgrader == StridePackageUpgrader.UpgraderName);
            if (record is null)
                yield return $"{after.Name} has no {PackageUpgrader.UpgradeRecordItem} of {StridePackageUpgrader.UpgraderName}.";
            else if (record.Version != StridePackageUpgrader.CurrentVersion)
                yield return $"{after.Name} records the upgrade to {record.Version}.";
            foreach (var unfinished in after.Records.Where(x => x.Unfinished is not null))
                yield return $"{after.Name} records the upgrade of {unfinished.Upgrader} as unfinished: {unfinished.Unfinished}.";

            foreach (var (package, version) in after.StrideReferences.Where(x => x.Version != StridePackageUpgrader.CurrentVersion))
                yield return $"{after.Name} references {package} {version}.";

            if (after.Frameworks.Any(x => VersionOf(x) != UpgradedFramework))
                yield return $"{after.Name} targets {string.Join(";", after.Frameworks)}, not {UpgradedFramework}.";
            if (after.IsExecutable)
            {
                var platformsBefore = before.Frameworks.Select(PlatformOf).OfType<string>().ToList();
                var platformsAfter = after.Frameworks.Select(PlatformOf).OfType<string>().ToList();
                var lost = platformsBefore.Except(platformsAfter).ToList();
                if (lost.Count > 0)
                    yield return $"{after.Name} targets {string.Join(";", after.Frameworks)}: the executable lost its platform {string.Join(", ", lost)} of {string.Join(";", before.Frameworks)}.";
                // Only a Windows executable gets a platform, -windows, when its framework had none: the targets of 4.1 to 4.4 build
                // an executable for Windows when it has a win runtime or none
                var gained = platformsAfter.Except(platformsBefore).Where(x => x != "windows" || after.RuntimeIdentifier is not null && !after.RuntimeIdentifier.StartsWith("win", StringComparison.Ordinal)).ToList();
                if (gained.Count > 0)
                    yield return $"{after.Name} targets {string.Join(";", after.Frameworks)}: the executable for {after.RuntimeIdentifier ?? "no runtime"} got the platform {string.Join(", ", gained)}, which {string.Join(";", before.Frameworks)} did not have.";
            }
        }

        // An executable of this platform, or a portable one (no platform, no runtime, no StridePlatform): the Android and iOS ones
        // only build with their workloads, and run on a device
        private static bool BuildsHere(ProjectFile project)
            => project.IsExecutable && project.Frameworks.Any(x => PlatformOf(x) switch
            {
                "windows" => OperatingSystem.IsWindows(),
                null => project.RuntimeIdentifier is null
                    ? project.StridePlatform is null || project.StridePlatform == (OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "macOS")
                    : project.RuntimeIdentifier.StartsWith(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "osx", StringComparison.Ordinal),
                _ => false,
            });

        // net10.0 of net10.0-android
        private static string VersionOf(string framework) => framework.Split('-')[0];

        // android of net10.0-android36.0, or null when the framework has no platform
        private static string? PlatformOf(string framework)
        {
            var dash = framework.IndexOf('-');
            return dash < 0 ? null : framework[(dash + 1)..].TrimEnd("0123456789.".ToCharArray());
        }

        private static ProjectFile ReadProject(string path)
        {
            // Old-style projects have the MSBuild namespace, SDK-style ones none
            var document = XDocument.Load(path);
            IEnumerable<XElement> Elements(string name) => document.Descendants().Where(x => x.Name.LocalName == name);
            string? Property(string name) => Elements(name).FirstOrDefault()?.Value.Trim();
            string? Metadata(XElement item, string name) => (string?)item.Attribute(name) ?? item.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;

            var frameworks = (Property("TargetFrameworks") ?? Property("TargetFramework") ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var references = Elements("PackageReference")
                .Select(x => (Package: (string?)x.Attribute("Include") ?? "", Version: Metadata(x, "Version")))
                .Where(x => x.Package == "Stride" || x.Package.StartsWith("Stride.", StringComparison.Ordinal))
                .ToList();
            var records = Elements(PackageUpgrader.UpgradeRecordItem)
                .Select(x => new UpgradeRecord((string?)x.Attribute("Include") ?? "", Metadata(x, "Version"), Metadata(x, PackageUpgrader.UnfinishedMetadata)))
                .ToList();
            return new ProjectFile(
                Path.GetFileName(path),
                Property("OutputType") is { } outputType && (outputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) || outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase)),
                frameworks,
                Property("RuntimeIdentifier"),
                Property("StridePlatform"),
                references.FirstOrDefault(x => x.Package == "Stride.Engine").Version,
                references,
                records);
        }

        // The hash of each file of the project, by its path, but the build output and the restore's
        private static Dictionary<string, string> Snapshot(string root)
            => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(x => Path.GetRelativePath(root, x))
                .Where(x => !x.Split(Path.DirectorySeparatorChar).SkipLast(1).Any(folder => folder.Equals("bin", StringComparison.OrdinalIgnoreCase) || folder.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(x => x, x => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, x)))), StringComparer.OrdinalIgnoreCase);

        private static List<string> Compare(Dictionary<string, string> before, Dictionary<string, string> after)
            => [
                .. before.Keys.Where(x => !after.ContainsKey(x)).Select(x => $"removed {x}"),
                .. after.Keys.Where(x => !before.ContainsKey(x)).Select(x => $"added {x}"),
                .. before.Where(x => after.TryGetValue(x.Key, out var hash) && hash != x.Value).Select(x => $"changed {x.Key}"),
            ];

        private static void CopyDirectory(string source, string target)
        {
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
        }

        private sealed record UpgradeRecord(string Upgrader, string? Version, string? Unfinished);

        private sealed record ProjectFile(
            string Name,
            bool IsExecutable,
            IReadOnlyList<string> Frameworks,
            string? RuntimeIdentifier,
            string? StridePlatform,
            string? StrideVersion,
            IReadOnlyList<(string Package, string? Version)> StrideReferences,
            IReadOnlyList<UpgradeRecord> Records);
    }
}
