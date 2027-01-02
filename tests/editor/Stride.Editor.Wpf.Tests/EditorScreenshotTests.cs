// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Stride.Assets.Presentation;
using Stride.Assets.Presentation.Templates;
using Stride.Assets.Templates;
using Stride.Core.Assets;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.CrashReport;
using Stride.GameStudio.AutoTesting;
using Stride.Tests;
using Stride.Tests.ScreenshotComparator;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Editor.Wpf.Tests;

/// <summary>
/// xunit orchestrator for the GameStudio editor screenshot regression pipeline. Each [Theory] entry
/// spawns Stride.GameStudio.AutoTesting.exe in a subprocess (one fixture per process for WPF
/// singleton-state isolation), waits for it to exit, then runs <see cref="ScreenshotComparator"/>
/// against committed baselines under <c>tests/editor/Stride.Editor.Wpf.Tests/baselines/dpi&lt;N&gt;/&lt;fixture&gt;/&lt;frame&gt;.png</c>,
/// where N is the display scale. The captures use Windows Graphics Capture, which needs a visible interactive desktop.
/// </summary>
[CollectionDefinition("EditorScreenshots", DisableParallelization = true)]
public class EditorScreenshotsCollection { }

[Collection("EditorScreenshots")]
public class EditorScreenshotTests
{
    // Detect the runtime DPI so capture and baseline directories are labeled honestly. Both this
    // test process and the AutoTesting runner subprocess call the same helper and converge on
    // the same string, so the snapshot/copy paths line up.
    private static readonly string Dpi = "dpi" + DpiUtil.DetectDpiPercent();

    private readonly ITestOutputHelper output;
    public EditorScreenshotTests(ITestOutputHelper output) => this.output = output;

    public static IEnumerable<object[]> Fixtures()
    {
        // (fixtureName, optional template GUID to instantiate and upgrade before opening, timeout-minutes);
        // the comparison prompt of each fixture is EditorComparisonPrompt.ForFixture, which the vision gate uses too
        yield return new object?[] { "EmptyEditor",   (Guid?)null,                                             3 };
        yield return new object?[] { "TopDownCreate", (Guid?)null,                                             8 };
        yield return new object?[] { "TopDownLoad",   (Guid?)new Guid("A363FBC5-89EF-4E7A-B870-6D070813D034"), 5 };
        yield return new object?[] { "ScriptEditor",  (Guid?)new Guid("81d2adea-37b1-4711-834c-0d73a05c206c"), 6 };
        yield return new object?[] { "NewGameEditor", (Guid?)null,                                             5 };
        yield return new object?[] { "LodPreview",    (Guid?)null,                                             5 };
        yield return new object?[] { "LodModelPreview", (Guid?)null,                                           5 };
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Capture(string fixtureName, Guid? templateGuid, int timeoutMin)
    {
        var worktree = WorktreeRoot();
        var captureRoot = Path.Combine(worktree, "ui-test-out-" + Dpi);
        var fixtureCapture = Path.Combine(captureRoot, fixtureName);
        if (Directory.Exists(fixtureCapture))
            Directory.Delete(fixtureCapture, recursive: true);

        // The games, the runner's settings and its logs: in the checkout (on CI, on its drive), out of git
        var testsDir = Path.Combine(worktree, "bin", "editor-tests");
        var runDir = Path.Combine(testsDir, fixtureName + "-gamestudio");
        // The NuGet config of the repository's samples: a game written for an older engine restores that release
        // from nuget.org before its upgrade, and the new build still comes from bin/packages
        Directory.CreateDirectory(testsDir);
        File.Copy(Path.Combine(worktree, "samples", "nuget.config"), Path.Combine(testsDir, "nuget.config"), overwrite: true);

        var dll = typeof(EditorScreenshotTests).Assembly.Location;
        var exe = ResolveAutoTestingExe(dll, worktree);
        var args = new List<string> { "--test-dll", dll, "--test-name", fixtureName, "--run-dir", runDir };
        if (templateGuid is { } guid)
        {
            var generated = GenerateSampleFromTemplate(guid, fixtureName, Path.Combine(testsDir, fixtureName));
            args.Add(generated);
        }
        // Debug graphics devices: the validation layers report to the log (see the test host)
        args.Add("/DebugEditorGraphics");

        // Clean the runner-side output dir so stale files from a previous fixture invocation
        // don't leak into this fixture's capture set.
        var runnerOut = Path.Combine(Path.GetDirectoryName(dll)!, "ui-test-out-" + Dpi);
        if (Directory.Exists(runnerOut)) Directory.Delete(runnerOut, recursive: true);

        var psi = new ProcessStartInfo(exe) { WorkingDirectory = worktree };
        foreach (var a in args) psi.ArgumentList.Add(a);

        // The runner inherits STRIDE_CRASH_DIR, so its Game Studio crash reports land in this store
        var crashStore = new CrashStore("GameStudio");
        var crashRunsBefore = crashStore.ListRuns().Select(r => r.Directory).ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var runner = RedirectedProcess.Start(psi, line => output.WriteLine($"[stdout] {line}"), line => output.WriteLine($"[stderr] {line}"));
        var proc = runner.Process;
        if (!runner.WaitForExit(TimeSpan.FromMinutes(timeoutMin), warning => output.WriteLine($"[warning] {warning}")))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{fixtureName} timed out after {timeoutMin}min");
        }
        // Snapshot per-fixture: the runner writes to <test-dll-dir>/ui-test-out-dpi100/{screenshots,
        // log.txt, done.json}; relocate that into <worktree>/ui-test-out-dpi100/<fixture>/ so the
        // comparator can find <newDir>/<sample>/screenshots/<frame>.png. Done before the exit checks
        // so a failed fixture still has its logs.
        Directory.CreateDirectory(fixtureCapture);
        if (Directory.Exists(runnerOut))
            CopyAll(runnerOut, fixtureCapture);

        // The runner's logs go with the capture, which CI uploads
        foreach (var diag in new[] { "autotest-diag.log", "gs-diag.log" })
        {
            var src = Path.Combine(runDir, diag);
            if (File.Exists(src))
            {
                try { File.Copy(src, Path.Combine(fixtureCapture, diag), overwrite: true); } catch { }
            }
        }

        // Checked before the exit code: the crash report names the exception
        var crashes = crashStore.ListRuns()
            .Where(r => !crashRunsBefore.Contains(r.Directory) && r.Directory.EndsWith($"-{proc.Id}", StringComparison.Ordinal))
            .SelectMany(r => r.Read())
            .Select(c => string.Join(" <- ", c.Exceptions.Select(e => $"{e.Type}: {e.Message}")))
            .ToList();
        foreach (var crash in crashes)
            output.WriteLine($"[crash] {crash}");
        Assert.True(crashes.Count == 0, $"{fixtureName} crashed: {string.Join(" | ", crashes)}");

        // Checked before the exit code: a failed capture doesn't stop the fixture, but it is often why a later step failed
        var donePath = Path.Combine(fixtureCapture, "done.json");
        Assert.True(File.Exists(donePath), $"{fixtureName} wrote no done.json (exit={proc.ExitCode}): it didn't run to its end, see log.txt and autotest-diag.log in {fixtureCapture}");
        var failedCaptures = ReadFailedCaptures(donePath);
        Assert.True(failedCaptures.Count == 0,
            $"{fixtureName}: {failedCaptures.Count} capture(s) failed: {string.Join(" | ", failedCaptures)}. " +
            "Windows Graphics Capture needs a visible interactive desktop and fails on a hidden one (0x8007139F in CreateCaptureSession): " +
            "run these tests on a visible desktop. The sandbox kit (build/tools/sandbox) can't run them yet.");

        Assert.True(proc.ExitCode == 0, $"{fixtureName} exit={proc.ExitCode} {ReadException(donePath)}");

        var baselineRoot = Path.Combine(worktree, "tests", "editor", "Stride.Editor.Wpf.Tests", "baselines");
        var baselineDir = Path.Combine(baselineRoot, Dpi);
        if (!Directory.Exists(baselineDir))
        {
            var present = Directory.Exists(baselineRoot) ? Directory.GetDirectories(baselineRoot).Select(Path.GetFileName) : [];
            Assert.Fail($"No baselines for {Dpi}, the display scale of this machine; baselines exist for: {string.Join(", ", present)}. " +
                        $"Run at one of these scales, or add baselines/{Dpi}/{fixtureName}/ from the pictures of {Path.Combine(fixtureCapture, "screenshots")}.");
        }

        // Compare against baselines. Filter to this fixture so the same captureRoot can host
        // multiple fixtures' captures across test invocations.
        var results = ScreenshotComparator.Compare(captureRoot, baselineDir,
            sampleFilter: fixtureName, prompt: EditorComparisonPrompt.ForFixture,
            deferWhenVisionUnavailable: true);
        Assert.True(results.Count > 0, $"{fixtureName} has neither captures nor baselines in {Path.Combine(baselineDir, fixtureName)}: nothing was compared");

        foreach (var r in results)
        {
            var lpips = r.Lpips.HasValue ? $"lpips={r.Lpips.Value:F4}" : "";
            output.WriteLine($"[compare] {r.Status,-12} {r.Frame,-25} thr={r.Threshold:F2} {lpips}{(r.Detail is null ? "" : "  " + r.Detail)}");
        }

        // Frames over the LPIPS threshold that opted into the Claude vision tiebreak but ran without a
        // key (fork PRs get no secrets). Record them so the trusted vision gate (workflow_run, which
        // has the key) can rule on them. One manifest per fixture → no cross-test races.
        var deferred = results.Where(r => r.Status is "deferred").ToList();
        if (deferred.Count > 0)
            WriteDeferredManifest(fixtureCapture, fixtureName, deferred);

        // Hard regressions (LPIPS drift with no vision tiebreak, capture/compare errors, a capture with
        // no baseline or a baseline with no capture) fail regardless of any deferral.
        var failures = results.Where(r => r.Status is "drift" or "error" or "new" or "missing").ToList();
        Assert.Empty(failures);

        // Deferred-only (no hard failures): the verdict belongs to the trusted vision gate. xunit's
        // Assert.Skip isn't available under this project's custom runner, so the test just passes here
        // and logs; the manifest above plus the required, fail-closed gate keep it honest.
        if (deferred.Count > 0)
            output.WriteLine($"[compare] DEFERRED {deferred.Count} frame(s) to the vision gate " +
                             $"(no Anthropic API key in this run): {string.Join(", ", deferred.Select(r => r.Frame))}");
    }

    /// <summary>Reads the <c>failedScreenshots</c> of the runner's <c>done.json</c>, as "name: error".</summary>
    private static List<string> ReadFailedCaptures(string donePath)
    {
        using var done = JsonDocument.Parse(File.ReadAllText(donePath));
        return done.RootElement.GetProperty("failedScreenshots").EnumerateArray()
            .Select(f => $"{f.GetProperty("name").GetString()}: {f.GetProperty("error").GetString()}")
            .ToList();
    }

    /// <summary>Reads the message of the exception that ended the fixture from the runner's <c>done.json</c>, if any.</summary>
    private static string? ReadException(string donePath)
    {
        using var done = JsonDocument.Parse(File.ReadAllText(donePath));
        var exception = done.RootElement.GetProperty("exception");
        return exception.ValueKind == JsonValueKind.Object ? exception.GetProperty("message").GetString() : null;
    }

    /// <summary>
    /// Write <c>&lt;fixtureCapture&gt;/vision-deferred.json</c> listing the frames this keyless run couldn't
    /// rule on. The trusted vision gate globs these across fixtures, re-judges each with the key, and
    /// fails closed if a listed frame can't be resolved.
    /// </summary>
    private static void WriteDeferredManifest(string fixtureCapture, string fixture, IReadOnlyList<ComparisonResult> deferred)
    {
        Directory.CreateDirectory(fixtureCapture);
        var payload = new
        {
            sample = fixture,
            frames = deferred.Select(r => new { frame = r.Frame, lpips = r.Lpips, threshold = r.Threshold, detail = r.Detail }).ToArray(),
        };
        File.WriteAllText(
            Path.Combine(fixtureCapture, "vision-deferred.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Instantiates a template sample (by .sdtpl Id GUID) into <paramref name="outputDir"/> via
    /// <see cref="DotNetNewTemplateGenerator"/> — the same path GS's New Project wizard takes
    /// at runtime. Returns the absolute .slnx path the AutoTesting runner should open.
    /// </summary>
    internal static string GenerateSampleFromTemplate(Guid templateGuid, string sampleName, string outputDir)
    {
        if (Directory.Exists(outputDir))
            Directory.Delete(outputDir, recursive: true);
        Directory.CreateDirectory(outputDir);

        PackageSessionPublicHelper.FindAndSetMSBuildVersion();

        var logger = new LoggerResult();
        // Disposed when done: it unloads the plugin assemblies it loaded, which the next sample's session loads again
        using var session = new PackageSession();
        var parameters = new SessionTemplateGeneratorParameters { Session = session, Unattended = true };
        DotNetNewTemplateGenerator.SetParameters(parameters, new Dictionary<string, string>
        {
            ["platforms"] = "windows",
        });

        StrideDefaultAssetsWpfPlugin.LoadDefaultTemplates();
        var template = TemplateManager.FindTemplates(session).FirstOrDefault(t => t.Id == templateGuid)
            ?? throw new InvalidOperationException($"Template {templateGuid} not found in catalog");
        parameters.Description = template;
        parameters.Name = sampleName;
        parameters.Namespace = sampleName;
        parameters.OutputDirectory = outputDir;
        parameters.Logger = logger;

        session.SolutionPath = UPath.Combine<UFile>(outputDir, sampleName + ".slnx");

        var generator = new DotNetNewTemplateGenerator();
        if (!generator.PrepareForRun(parameters).Result)
            throw new InvalidOperationException($"PrepareForRun failed for {sampleName}:\n{logger.ToText()}");
        if (!generator.Run(parameters))
            throw new InvalidOperationException($"Run failed for {sampleName}:\n{logger.ToText()}");

        if (logger.HasErrors)
            throw new InvalidOperationException($"Generating sample {sampleName} produced errors:\n{logger.ToText()}");

        return session.SolutionPath.ToOSPath();
    }

    private static string ResolveAutoTestingExe(string testDllPath, string worktree)
    {
        // tests\editor\Stride.Editor.Wpf.Tests\bin\<cfg>\<tfm>\Stride.Editor.Wpf.Tests.dll → mirror the cfg+tfm into the runner's
        // sources\editor\Stride.GameStudio.AutoTesting\bin tree.
        var dllDir = new DirectoryInfo(Path.GetDirectoryName(testDllPath)!);
        var tfm = dllDir.Name;
        var cfg = dllDir.Parent!.Name;
        var path = Path.Combine(worktree, "sources", "editor", "Stride.GameStudio.AutoTesting",
            "bin", cfg, tfm, "Stride.GameStudio.AutoTesting.exe");
        if (!File.Exists(path))
            throw new FileNotFoundException($"AutoTesting runner exe not found at: {path}", path);
        return path;
    }

    private static void CopyAll(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (var d in Directory.EnumerateDirectories(src))
            CopyAll(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    /// <summary>Walks up from cwd until it finds a NuGet.config — that's the worktree root.</summary>
    private static string WorktreeRoot()
    {
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NuGet.config")) || File.Exists(Path.Combine(dir.FullName, "nuget.config")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate worktree root from " + Environment.CurrentDirectory);
    }
}
