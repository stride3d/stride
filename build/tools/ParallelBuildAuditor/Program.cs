// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: ParallelBuildAuditor <build.binlog>");
    return 2;
}

var binlogPath = args[0];
if (!File.Exists(binlogPath))
{
    Console.Error.WriteLine($"binlog not found: {binlogPath}");
    return 2;
}

string[] legitAxes =
[
    "TargetFramework",
    "Configuration",
    "Platform",
    "RuntimeIdentifier",
    "StrideGraphicsApi",
];

Console.WriteLine($"reading {binlogPath}...");

var groups = new Dictionary<string, List<(string FullSig, IReadOnlyDictionary<string, string> Globals, string Parent, string Targets)>>(StringComparer.OrdinalIgnoreCase);
var contextToProject = new Dictionary<int, string>();
// Output paths come from ProjectEvaluationFinishedEventArgs (which carries the full evaluated
// property bag, unlike ProjectStartedEventArgs whose Properties is empty by default). Each
// evaluation creates a unique ProjectInstanceId; correlate ProjectStarted to its evaluation
// via that id, since multiple Build invocations on the same evaluation share one OutputPath.
var evaluationToOutputPath = new Dictionary<int, string>();
var observed = 0;

// Skip unknown records from newer binlog formats instead of failing: forward compatible reading reports them here.
var src = new BinaryLogReplayEventSource { AllowForwardCompatibility = true };
var skippedRecords = 0;
src.RecoverableReadError += _ => skippedRecords++;
src.AnyEventRaised += (_, e) =>
{
    if (e is ProjectEvaluationFinishedEventArgs pef && pef.BuildEventContext != null && pef.Properties != null)
    {
        foreach (var entry in pef.Properties)
        {
            if (entry is DictionaryEntry de && de.Key is string k && string.Equals(k, "OutputPath", StringComparison.OrdinalIgnoreCase))
            {
                evaluationToOutputPath[pef.BuildEventContext.EvaluationId] = de.Value as string ?? "";
                break;
            }
        }
    }
    if (e is not ProjectStartedEventArgs ps) return;

    var globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (ps.GlobalProperties != null)
    {
        foreach (var kv in ps.GlobalProperties)
            globals[kv.Key] = kv.Value ?? "";
    }

    // Skip Restore-phase events.
    if (globals.TryGetValue("MSBuildIsRestoring", out var restoring) && restoring == "true") return;
    if (ps.TargetNames != null && ps.TargetNames.Contains("Restore", StringComparison.OrdinalIgnoreCase)) return;

    // Skip cross-project-reference probing (GetTargetFrameworks, GetTargetPath, etc.).
    // MSBuild invokes these with BuildProjectReferences=false to ask the referenced
    // project for its TFM list, output path, etc. before dispatching the real build.
    // Different globals here are normal, not a parallel-build symptom.
    if (globals.TryGetValue("BuildProjectReferences", out var bpr) && bpr == "false") return;
    string[] probingTargets =
    [
        "GetTargetFrameworks", "GetTargetFrameworksWithPlatformForSingleTargetFramework",
        "GetTargetPath", "GetTargetPathWithTargetPlatformMoniker",
        "GetNativeManifest", "GetCopyToOutputDirectoryItems",
        "_GetProjectReferenceTargetFrameworkProperties",
        "GetAllRuntimeIdentifiers",
        "_StrideQueryGraphicsApis",
        // NuGet pack inner-loop targets: dispatched per-TFM with TargetFramework set
        // explicitly to collect per-TFM pack inputs. Not real second builds.
        "_GetProjectVersion", "_GetBuildOutputFilesWithTfm", "_GetTfmSpecificContentForPackage",
        "_GetDebugSymbolsWithTfm", "_GetFrameworkAssemblyReferences",
        "_GetFrameworksWithSuppressedDependencies",
        // SourceLink source-root mapping; metadata only, no compilation.
        "InitializeSourceRootMappedPaths",
        // Stride metadata queries (asset build manifest path, asset extensions, companion packages): no compilation.
        "GetStrideAssetBuildManifestPath", "GetStrideProjectAssetExtensions", "GetStridePackageIdentity", "GetStrideCompanionProjects",
    ];
    if (!string.IsNullOrEmpty(ps.TargetNames))
    {
        var requested = ps.TargetNames.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (requested.All(t => probingTargets.Contains(t, StringComparer.OrdinalIgnoreCase))) return;
    }

    // Strip noise injected by the SLN/CLI driver, not by the project graph itself.
    string[] noiseKeys =
    [
        "MSBuildIsRestoring", "MSBuildRestoreSessionId", "ExcludeRestorePackageImports",
        "_RestoreSolutionFileUsed",
        "SolutionDir", "SolutionExt", "SolutionFileName", "SolutionName", "SolutionPath",
        "EnableDefaultCompileItems", "EnableDefaultEmbeddedResourceItems", "EnableDefaultNoneItems",
        "NuGetInteractive",
        "BuildProjectReferences", "TargetFrameworks",
    ];
    foreach (var k in noiseKeys) globals.Remove(k);

    observed++;

    // Group by the producer's resolved OutputPath, not by the consumer-side global properties.
    // Different global property sets that resolve (via project defaults) to the same OutputPath
    // collide on the same physical files at parallel-build time — that's the actual duplicate
    // we care about. Property-level grouping misses this (e.g. consumer A passes
    // StrideGraphicsApi=Direct3D11, consumer B leaves it unset → both produce
    // bin/.../Direct3D11/, but they form different legit-axes groups).
    var outputPath = "";
    var evalId = ps.BuildEventContext?.EvaluationId ?? -1;
    if (evalId >= 0) evaluationToOutputPath.TryGetValue(evalId, out outputPath!);
    outputPath ??= "";

    var legitSig = string.Join(';', legitAxes.Select(a => $"{a}={(globals.TryGetValue(a, out var v) ? v : "")}"));
    var fullSig = string.Join(';', globals.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
    // Fall back to legit-axes when the binlog doesn't carry OutputPath (older MSBuild versions
    // strip Properties on ProjectStarted unless logged at diagnostic verbosity). Same project
    // dir + same legit-axes is still a meaningful proxy.
    var key = $"{ps.ProjectFile}|{(outputPath.Length > 0 ? "out=" + outputPath : "legit=" + legitSig)}";

    var parentCtx = ps.ParentProjectBuildEventContext?.ProjectContextId ?? -1;
    var parent = parentCtx >= 0 && contextToProject.TryGetValue(parentCtx, out var pp) ? pp : "<root>";
    if (ps.BuildEventContext != null)
    {
        contextToProject[ps.BuildEventContext.ProjectContextId] = ps.ProjectFile ?? "";
    }

    var dumpMatch = Environment.GetEnvironmentVariable("PARALLEL_AUDIT_DUMP");
    if (!string.IsNullOrEmpty(dumpMatch) && (ps.ProjectFile ?? "").Contains(dumpMatch, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine($"DUMP {ps.ProjectFile}");
        Console.WriteLine($"  ts: {ps.Timestamp:HH:mm:ss.fff}  node: {ps.BuildEventContext?.NodeId}  targets: {(string.IsNullOrEmpty(ps.TargetNames) ? "<default>" : ps.TargetNames)}  parent: {parent}");
        foreach (var kv in (ps.GlobalProperties ?? new Dictionary<string, string>()).OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var val = (kv.Value ?? "").Length > 80 ? kv.Value![..80].Replace('\n',' ').Replace('\r',' ') + "…" : (kv.Value ?? "");
            Console.WriteLine($"    {kv.Key} = {val}");
        }
        Console.WriteLine();
    }

    // Multi-TFM outer→inner self-dispatch (MSBuild's DispatchToInnerBuilds): the outer build
    // (TargetFramework=<unset>) dispatches the project to itself with TargetFramework set
    // explicitly to produce per-TFM outputs. Sequential, not parallel — only one inner runs at
    // a time, so the shared OutputPath doesn't race even though both dispatches see it.
    if (string.Equals(parent, ps.ProjectFile, StringComparison.OrdinalIgnoreCase)
        && globals.TryGetValue("TargetFramework", out var tf) && tf.Length > 0
        && string.Equals((ps.TargetNames ?? "").Trim(), "Build", StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    // Android per-RID publish outer→inner self-dispatch (Microsoft.Android.Sdk.AssemblyResolution
    // _ResolveAssemblies): the outer build re-invokes itself with
    // _ComputeFilesToPublishForRuntimeIdentifiers=true plus a per-RID _Outer*/RID bag, targeting
    // _ComputeFilesToPublishForRuntimeIdentifiers, to gather publish files per RID. Each RID writes
    // to its own AppendRuntimeIdentifierToOutputPath output, so this is the intended publish
    // mechanism, not a parallel-duplicate symptom — same rationale as the multi-TFM case above.
    if (string.Equals(parent, ps.ProjectFile, StringComparison.OrdinalIgnoreCase)
        && (ps.TargetNames ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("_ComputeFilesToPublishForRuntimeIdentifiers", StringComparer.OrdinalIgnoreCase))
    {
        return;
    }

    if (!groups.TryGetValue(key, out var list))
    {
        list = new List<(string, IReadOnlyDictionary<string, string>, string, string)>();
        groups[key] = list;
    }
    if (!list.Any(x => x.FullSig == fullSig))
    {
        list.Add((fullSig, globals, parent, ps.TargetNames ?? ""));
    }
};

// Hook races: a target run as an AfterTargets hook in one request on a project instance, still running when another
// request on the same instance finished Build. That request found the hooked target completed and returned without
// waiting for the hook, so a caller reading what the hook writes can run before it is written. A hook without a parent
// target hooks a target the request asked for (Build itself): it runs once that target is complete.
var requests = new Dictionary<int, (string Project, int Instance, string Targets, DateTime End)>();
var openHooks = new Dictionary<(int Context, int Target), (string Name, string Parent, DateTime Start)>();
var hooks = new List<(int Context, string Name, string Parent, DateTime Start, DateTime End)>();
src.AnyEventRaised += (_, e) =>
{
    switch (e)
    {
        case ProjectStartedEventArgs ps when ps.BuildEventContext != null:
            requests[ps.BuildEventContext.ProjectContextId] = (ps.ProjectFile ?? "", ps.BuildEventContext.ProjectInstanceId, ps.TargetNames ?? "", DateTime.MaxValue);
            break;
        case ProjectFinishedEventArgs pf when pf.BuildEventContext != null && requests.TryGetValue(pf.BuildEventContext.ProjectContextId, out var request):
            requests[pf.BuildEventContext.ProjectContextId] = request with { End = pf.Timestamp };
            break;
        case TargetStartedEventArgs ts when ts.BuildEventContext != null && ts.BuildReason == TargetBuiltReason.AfterTargets && !string.IsNullOrEmpty(ts.ParentTarget):
            openHooks[(ts.BuildEventContext.ProjectContextId, ts.BuildEventContext.TargetId)] = (ts.TargetName, ts.ParentTarget, ts.Timestamp);
            break;
        case TargetFinishedEventArgs tf when tf.BuildEventContext != null && openHooks.Remove((tf.BuildEventContext.ProjectContextId, tf.BuildEventContext.TargetId), out var hook):
            hooks.Add((tf.BuildEventContext.ProjectContextId, hook.Name, hook.Parent, hook.Start, tf.Timestamp));
            break;
    }
};

src.Replay(binlogPath);
if (skippedRecords > 0)
    Console.WriteLine($"skipped {skippedRecords} records of a newer binlog format");

var hookRaces = (
    from hook in hooks
    let owner = requests[hook.Context]
    from other in requests
    where other.Key != hook.Context && other.Value.Instance == owner.Instance
          && other.Value.End > hook.Start && other.Value.End < hook.End
          && (other.Value.Targets.Length == 0 || other.Value.Targets.Split(';', StringSplitOptions.TrimEntries).Contains("Build", StringComparer.OrdinalIgnoreCase))
    select (hook, owner, Other: other.Key, OtherEnd: other.Value.End)).ToList();

var dupes = groups
    .Where(kv => kv.Value.Count > 1)
    .OrderByDescending(kv => kv.Value.Count)
    .ToList();

Console.WriteLine($"projects observed: {observed}");
Console.WriteLine($"groups (project + output-path): {groups.Count}");
Console.WriteLine($"groups with duplicate dispatches on the same output: {dupes.Count}");
Console.WriteLine();

if (Environment.GetEnvironmentVariable("PARALLEL_AUDIT_VERBOSE") == "1")
{
    Console.WriteLine("--- per-group breakdown (first 20):");
    foreach (var (key, list) in groups.Take(20))
    {
        Console.WriteLine($"  {key}");
        Console.WriteLine($"    globals keys: {string.Join(",", list[0].Globals.Keys.OrderBy(x => x, StringComparer.Ordinal))}");
    }
    Console.WriteLine();
}

foreach (var (key, list) in dupes)
{
    var parts = key.Split('|', 2);
    var projectFile = parts[0];
    var groupedBy = parts.Length > 1 ? parts[1] : "";

    Console.WriteLine($"=== {projectFile}");
    Console.WriteLine($"    grouped by: {groupedBy}");
    Console.WriteLine($"    distinct global-property sets: {list.Count}");
    for (int i = 0; i < list.Count; i++)
    {
        Console.WriteLine($"    #{i + 1} parent: {list[i].Parent} (targets: {(string.IsNullOrEmpty(list[i].Targets) ? "<default>" : list[i].Targets)})");
    }

    var allKeys = list.SelectMany(e => e.Globals.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    var differing = allKeys
        .Where(k => list.Select(e => e.Globals.TryGetValue(k, out var v) ? v : "<unset>").Distinct().Count() > 1)
        .OrderBy(x => x, StringComparer.Ordinal)
        .ToList();

    if (differing.Count == 0)
    {
        Console.WriteLine($"    (no differing properties)");
    }
    else
    {
        Console.WriteLine($"    differing properties:");
        foreach (var dk in differing)
        {
            var values = list
                .Select((e, i) =>
                {
                    var v = e.Globals.TryGetValue(dk, out var raw) ? raw : "<unset>";
                    if (v.Length > 60) v = v[..60].Replace('\n', ' ').Replace('\r', ' ') + "…";
                    return $"#{i + 1}={v}";
                })
                .ToList();
            Console.WriteLine($"      {dk}: {string.Join(", ", values)}");
        }
    }
    Console.WriteLine();
}

Console.WriteLine($"AfterTargets hooks still running when another request's Build finished: {hookRaces.Count}");
foreach (var (hook, owner, other, otherEnd) in hookRaces)
{
    Console.WriteLine($"=== {owner.Project}");
    Console.WriteLine($"    request {other} finished Build at {otherEnd:HH:mm:ss.fff} while request {hook.Context} ran {hook.Name} (an AfterTargets hook, in {hook.Parent}) from {hook.Start:HH:mm:ss.fff} to {hook.End:HH:mm:ss.fff}");
    Console.WriteLine($"    a caller of that Build that needs {hook.Name}'s output must request {hook.Name} itself");
}

return dupes.Count > 0 || hookRaces.Count > 0 ? 1 : 0;
