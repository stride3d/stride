// Dev-redirect NuGet stub generator for Stride.
// Usage: dotnet run --file build/redirect-packages.cs -- [options]
//
// Generates stub .nupkg files that redirect to dev-built DLLs (and natives, and analyzers),
// eliminating the ~50s NuGet packing overhead on every incremental build.
//
// Two ways in:
//   - A full run (by hand, from the repo root): packs the solution (no build; the outputs must exist), then for
//     each nupkg strips what the redirect makes dead weight, injects build/<PkgId>.props/.targets, deploys to
//     NugetDev + mirrors into bin/packages, invalidates the NuGet cache, and writes the stamp (what was
//     deployed), the stubs file (per stub, the fingerprint of the fixed inputs it was made with) and the inputs
//     manifest (content hashes of the csprojs and build/ assets). Never required: the build refreshes stubs
//     one by one (below); a full run is just faster for the whole set, e.g. on a fresh checkout.
//   - --adopt <nupkg> (from Stride.RedirectPackages.targets, right after a project's Build packed it in-process):
//     the same processing for that one package, plus its lines in the stamp and manifest. Its output is only
//     shown by the build from normal verbosity on (the build prints its own one-liner at minimal).

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// --- Parse arguments ---
var strideRoot = "";
var configuration = "Debug";
var solution = "";
var version = "";
var disable = false;
var adopt = ""; // --adopt <nupkg>: a build just packed this one project; stub and deploy only it
var nugetDevDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "stride", "nugetdev");

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--stride-root" when i + 1 < args.Length: strideRoot = args[++i]; break;
        case "--configuration" when i + 1 < args.Length: configuration = args[++i]; break;
        case "--solution" when i + 1 < args.Length: solution = args[++i]; break;
        case "--version" when i + 1 < args.Length: version = args[++i]; break;
        case "--nuget-dev" when i + 1 < args.Length: nugetDevDir = args[++i]; break;
        case "--disable": disable = true; break;
        case "--adopt" when i + 1 < args.Length: adopt = Path.GetFullPath(args[++i]); break;
    }
}

// --- Resolve defaults ---
// The build passes --stride-root; by hand, run from the repo root. (A file-based app is compiled into a temp
// folder, so its own location says nothing about the repo.)
if (string.IsNullOrEmpty(strideRoot))
    strideRoot = Directory.GetCurrentDirectory();

if (string.IsNullOrEmpty(solution))
{
    solution = Path.Combine(strideRoot, "Stride.slnx");
}

// The suffix that names this checkout (-dev3), which ends the dev versions it made, in Stride (4.5.11-dev3) and in a
// fork (4.5.11-mystudio-dev3): the prune below finds this checkout's packages by it.
var checkoutSuffix = "";
if (string.IsNullOrEmpty(version))
{
    // Dev package versions are the committed MajorMinor.Patch without its prerelease suffix (see StrideVersionTasks.cs),
    // plus the dev suffix from the generated overlay when present.
    var generatedFile = Path.Combine(strideRoot, "sources", "shared", "SharedAssemblyInfo.Generated.cs");
    var plainFile = Path.Combine(strideRoot, "sources", "shared", "SharedAssemblyInfo.cs");
    var plainText = File.ReadAllText(plainFile);
    var generatedText = File.Exists(generatedFile) ? File.ReadAllText(generatedFile) : "";
    var mmMatch = Regex.Match(plainText, @"MajorMinor\s*=\s*""([^""]+)""");
    var patchMatch = Regex.Match(plainText, @"\bPatch\s*=\s*""([^""]+)""");
    var suffixMatch = Regex.Match(generatedText, @"NuGetVersionSuffix\s*=\s*""([^""]*)""");
    if (!mmMatch.Success || !patchMatch.Success) throw new Exception("Could not determine version from SharedAssemblyInfo");
    // A package build (StrideGitVersion) leaves its release overlay, with build metadata, until the next dev build
    // rewrites it: its suffix (-beta) is no dev version.
    if (Regex.Match(generatedText, @"BuildMetadata\s*=\s*""([^""]*)""").Groups[1].Value is { Length: > 0 } metadata)
    {
        Console.Error.WriteLine($"ERROR: {generatedFile} is the version of a package build ({metadata}), not a dev build's: build the checkout once, then run this again.");
        return 1;
    }
    version = mmMatch.Groups[1].Value + "." + patchMatch.Groups[1].Value + (suffixMatch.Success ? suffixMatch.Groups[1].Value : "");
    checkoutSuffix = Regex.Match(generatedText, @"\bCheckoutSuffix\s*=\s*""([^""]*)""").Groups[1].Value;
}
else if (version.IndexOf('-') is var dash and >= 0)
{
    // A version given by hand: its whole label names the checkout
    checkoutSuffix = version[dash..];
}

if (adopt.Length == 0) // an adopt runs inside a build: its one line is printed by the build itself
{
    Console.WriteLine($"Stride version: {version}");
    Console.WriteLine($"Dev root: {strideRoot}");
    Console.WriteLine($"Configuration: {configuration}");
    Console.WriteLine($"Solution: {solution}");
    Console.WriteLine($"NugetDev: {nugetDevDir}");
}

// --- Toggle path (--disable): flip the flag in Stride.Local.props and exit.
// Stub cleanup runs as a side-effect of the next build (_StrideCleanDevPackages target
// reads the manifest stamp and deletes only the stubs the script generated). ---
if (disable)
{
    var changed = SetDevPackagesFlag(strideRoot, enable: false);
    // Clean up now rather than on the next build: with the flag off nothing declares the stubs as outputs, so
    // Visual Studio's fast up-to-date check may not run MSBuild (and its cleanup target) for a while. That
    // target stays as the safety net for a flag flipped by hand.
    var stamp = Path.Combine(nugetDevDir, $".devpackages-{version}");
    var removed = 0;
    using (new StampLock())
    {
        foreach (var name in Lines(stamp))
            foreach (var dir in new[] { nugetDevDir, Path.Combine(strideRoot, "bin", "packages") })
                if (File.Exists(Path.Combine(dir, name))) { File.Delete(Path.Combine(dir, name)); removed++; }
        foreach (var side in new[] { "", ".inputs", ".stubs" })
            if (File.Exists(stamp + side)) File.Delete(stamp + side);
    }
    Console.WriteLine(changed ? "Disabled StrideRedirectPackages in build/Stride.Local.props." : "StrideRedirectPackages was already off.");
    Console.WriteLine($"Removed {removed} stub package file(s); the next build packs real packages again.");
    return 0;
}

// --- Step 0: The project map, the previous stamp, the inputs ---
// A build that changed a project adopts it by itself (--adopt, run by Stride.RedirectPackages.targets after that
// project's Build), so a manual run is always a full run: needed on a fresh checkout and when the script, the
// central package versions or the solution changed (every stub depends on those).
var projectMap = BuildProjectMap(solution, strideRoot);
Console.WriteLine($"Found {projectMap.Count} project mappings");
var projects = projectMap.Values.Distinct().ToList(); // the map lists a project under its package id and its assembly name
var stampPath = Path.Combine(nugetDevDir, $".devpackages-{version}");
var fixedInputs = new[]
{
    Path.Combine(strideRoot, "build", "redirect-packages.cs"),
    Path.Combine(strideRoot, "sources", "Directory.Packages.props"),
    solution,
};
// What was deployed before, which a full run compares with what it packs. An adopt touches one project: it has
// nothing to compare, so nothing to read.
var previousStamp = new List<string>();
if (adopt.Length == 0)
{
    using (new StampLock())
        previousStamp = Lines(stampPath);
}
// Every stub depends on the fixed inputs; each stub records the fingerprint it was generated with (the .stubs
// file), and a project's build compares its own stub's against the current one (StrideCheckDevPackageInputs).
var fixedFingerprint = Fingerprint(fixedInputs);
string StubName(ProjectInfo p) => $"{p.PackageId}.{version}.nupkg";

// The id and the version of a packed file come from its name: a package can carry a version of its own
// (Stride.CrashReporter, the content template packs) instead of the engine's.
static (string Id, string Version)? SplitPackageFile(string nupkgFileName)
{
    // The version starts at the first major.minor.patch: an id segment may start with a digit (Stride.Importer.3D).
    var m = Regex.Match(nupkgFileName, @"^(?<id>.+?)\.(?<ver>\d+\.\d+\.\d+([.+-].*)?)\.nupkg$", RegexOptions.IgnoreCase);
    return m.Success ? (m.Groups["id"].Value, m.Groups["ver"].Value) : null;
}


// Stubs of projects that left the solution go. A deployed file whose name doesn't carry the engine version comes
// from a package versioned on its own, which no stub name predicts: left to the version prune.
var removedStubs = previousStamp
    .Where(name => !name.StartsWith("Stride.Templates.", StringComparison.OrdinalIgnoreCase)
                   && name.EndsWith($".{version}.nupkg", StringComparison.OrdinalIgnoreCase)
                   && !projects.Any(p => string.Equals(StubName(p), name, StringComparison.OrdinalIgnoreCase)))
    .ToList();

// --- Step 1: Pack fresh nupkgs (a full run; an --adopt was handed its nupkg by the build) ---
// In the checkout, not in the temp folder: each checkout packs into a folder of its own, so two can run at once.
var packDir = Path.Combine(strideRoot, "bin", "redirect-packages-pack");
// Off Windows, the projects that need it (WPF or Windows Forms, and those referencing one) don't build: the pack
// runs on a solution filter without them.
var packTarget = solution;
if (adopt.Length == 0 && !OperatingSystem.IsWindows() && !solution.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
{
    var windowsOnly = WindowsOnlyProjects(projects.Select(p => p.CsprojPath));
    if (windowsOnly.Count > 0)
    {
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solution))!;
        var kept = projects.Select(p => p.CsprojPath).Where(p => !windowsOnly.Contains(p))
            .Select(p => (JsonNode?)Path.GetRelativePath(solutionDir, p)).ToArray();
        var filter = new JsonObject { ["solution"] = new JsonObject { ["path"] = Path.GetFullPath(solution), ["projects"] = new JsonArray(kept) } };
        packTarget = packDir + ".slnf";
        File.WriteAllText(packTarget, filter.ToJsonString());
        Console.WriteLine($"Skipping {windowsOnly.Count} project(s) that need Windows (WPF or Windows Forms, or a reference to one): "
                          + string.Join(", ", windowsOnly.Select(Path.GetFileNameWithoutExtension).Order()));
    }
}
if (adopt.Length == 0)
{
    if (Directory.Exists(packDir)) Directory.Delete(packDir, true);
    Directory.CreateDirectory(packDir);
    Console.WriteLine("\nPacking fresh packages...");
    var packExitCode = PackSolution();
    if (packExitCode != 0)
    {
        Console.Error.WriteLine($"ERROR: dotnet pack failed with exit code {packExitCode}; stubs not regenerated (feeds keep the previous state).");
        return packExitCode;
    }
}

// StrideSkipAutoPack=true: disables Sdk.targets' GeneratePackageOnBuild=true. We're explicitly
// invoking Pack via dotnet pack, so the on-build auto-pack would create a Pack->_PackAsBuildAfterTarget
// ->GenerateNuspec->Pack circular dependency and fail every engine project.
// StrideRedirectPackages=false: forces engine projects through normal build (not the dev-redirect path)
// regardless of the caller's Stride.Local.props.
// StridePackAssets=false: skip the asset/.sdpkg packing step. The dev-redirect consumes assets +
// shader source straight from the checkout (NugetStore.GetRealPath -> StrideDevProjectDirectory),
// so packed asset content would be dead weight; skipping it also drops the slow per-package copy.
// StrideDevPackagesGenerating=true: StrideRedirectPackages=false would otherwise trip the flag-off cleanup target
// (_StrideCleanDevPackages) inside this very build and wipe the current stubs before we know the pack is
// complete. With it, the previous stubs stay until step 3 overwrites them, so a failed run leaves a working feed.
// Output -> packDir (not NugetDev); we deploy stubs there explicitly in step 3.
// Packed without building first: nothing in a stub depends on an up-to-date binary (the DLL and natives are
// redirected placeholders, the nuspec is metadata, the build assets are files), only on the output existing. A
// missing output (fresh clone, new project) fails that pack, so the pack is retried with a build.
int PackSolution()
{
    var packProperties = $"-c {configuration} -p:StrideSkipAutoPack=true -p:StrideRedirectPackages=false -p:StrideDevPackagesGenerating=true -p:StridePackAssets=false -o \"{packDir}\" --verbosity normal";
    // --no-build implies no restore, so restore explicitly first.
    var exitCode = RunProcess("dotnet", $"restore \"{packTarget}\" -p:StrideSkipAutoPack=true -p:StrideRedirectPackages=false --verbosity quiet", silent: true);
    if (exitCode == 0)
        exitCode = RunProcess("dotnet", $"pack \"{packTarget}\" --no-build {packProperties}", silent: true, onLine: OnPackLine);
    if (exitCode == 0)
        return 0;
    Console.WriteLine("  The restore or the pack without a build failed; building + packing instead...");
    Directory.Delete(packDir, true);
    Directory.CreateDirectory(packDir);
    return RunProcess("dotnet", $"pack \"{packTarget}\" {packProperties}", silent: true, onLine: OnPackLine);
}
void OnPackLine(string line)
{
    // "Successfully created package 'X.nupkg'." is emitted once per project at pack completion.
    var packMarker = "Successfully created package '";
    var packIdx = line.IndexOf(packMarker);
    if (packIdx >= 0)
    {
        var rest = line[(packIdx + packMarker.Length)..];
        var endQuote = rest.IndexOf('\'');
        if (endQuote >= 0)
            Console.WriteLine($"  packed  {Path.GetFileNameWithoutExtension(rest[..endQuote])}");
        return;
    }
    // "  ProjectName -> path\to\bin\...\ProjectName.dll" emitted once per project at build completion.
    var arrowIdx = line.IndexOf(" -> ");
    if (arrowIdx > 0 && line.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine($"  built   {line[..arrowIdx].Trim()}");
        return;
    }
    if (line.TrimStart().StartsWith("Determining projects to restore"))
        Console.WriteLine("  restore phase...");
    if (line.Contains(": error "))
        Console.WriteLine($"  {line.Trim()}");
}
// Every nupkg the pack produced, whatever version each carries: Stride.CrashReporter and the content template
// packs have their own.
var freshPackages = adopt.Length > 0 ? new[] { adopt } : Directory.GetFiles(packDir, "*.nupkg");

// First run on a fresh worktree: the -devN suffix doesn't exist until the pack itself assigns
// it (StrideEnsureWorktreeVersion writes the ledger + overlay), so the up-front derivation can
// be wrong. The pack output is the truth — read the version off Stride.Core's nupkg. It names the
// stamp and marks this worktree's files when pruning, so it stays the engine version.
if (adopt.Length == 0)
{
    var coreVersion = Directory.GetFiles(packDir, "Stride.Core.*.nupkg")
        .Select(f => Regex.Match(Path.GetFileName(f), @"^Stride\.Core\.(\d.*)\.nupkg$"))
        .FirstOrDefault(m => m.Success)?.Groups[1].Value;
    if (coreVersion != null && coreVersion != version)
    {
        version = coreVersion;
        stampPath = Path.Combine(nugetDevDir, $".devpackages-{version}");
        Console.WriteLine($"Version resolved from pack output: {version}");
    }
}
if (adopt.Length == 0)
    Console.WriteLine($"Packed {freshPackages.Length} packages");

if (freshPackages.Length == 0)
{
    Console.Error.WriteLine($"ERROR: No packages found for version {version}");
    return 1;
}

// --- Step 2: refuse a short pack ---
// A partial pack (a concurrent build holding files, a project that failed to pack) used to be deployed as if
// complete: the stamp was rewritten with the few stubs produced, the rest were gone, and every consumer silently
// fell back to whatever stale package the NuGet cache still held. Every packed project that had a stub before
// must have produced one now, else stop and leave the feed as it was.
var fresh = freshPackages.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
// A package versioned on its own is in the pack output under a name no stub name predicts, so what was packed
// is checked by package id.
var freshIds = freshPackages.Select(p => SplitPackageFile(Path.GetFileName(p))?.Id)
    .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
// The content template packs (Stride.Templates.Samples / .Games.Starters / .AssetPacks) are only packed on request
// (StridePackContentTemplates), so a stamp that lists them from such a build says nothing about this pack.
var missing = projects
    .Where(p => !p.PackageId.StartsWith("Stride.Templates.", StringComparison.OrdinalIgnoreCase))
    .Where(p => previousStamp.Contains(StubName(p), StringComparer.OrdinalIgnoreCase) && !freshIds.Contains(p.PackageId))
    .Select(StubName)
    .ToList();
if (missing.Count > 0)
{
    Console.Error.WriteLine($"ERROR: the pack produced {fresh.Count} package(s) but {missing.Count} previously deployed stub(s) are missing; stubs not regenerated (feeds keep the previous state):");
    foreach (var name in missing)
        Console.Error.WriteLine($"  {name}");
    return 1;
}

// --- Step 3: Process each package ---
Directory.CreateDirectory(nugetDevDir);
var stubCount = 0;
var skipCount = 0;
var failures = 0;
var generatedStubs = new List<string>();
var runnableOutputs = new List<string>(); // inputs of the manifest beside the csprojs and build/ assets
ProjectInfo? adoptedProject = null; // --adopt: the one project whose manifest lines get refreshed
var nugetPackagesDir = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } nugetPackagesOverride
    ? nugetPackagesOverride
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

foreach (var pkgPath in freshPackages)
{
    var pkgFileName = Path.GetFileName(pkgPath);
    // Content-only packages — nothing to redirect; deployed as-is below.
    if (pkgFileName.StartsWith("Stride.Templates.", StringComparison.OrdinalIgnoreCase))
        continue;
    // Read off the name, never assumed to be the engine version: a package may carry one of its own.
    if (SplitPackageFile(pkgFileName) is not { } packed)
    {
        Console.WriteLine($"  SKIP {pkgFileName} (not <id>.<version>.nupkg)");
        skipCount++;
        continue;
    }
    var (pkgId, pkgVersion) = packed;

    if (!projectMap.TryGetValue(pkgId, out var projInfo))
    {
        Console.WriteLine($"  SKIP {pkgId} (no matching project)");
        skipCount++;
        continue;
    }

    Console.Write($"  {pkgId}...");

    try
    {
        ProcessPackage(pkgPath, pkgId, projInfo, projectMap, nugetDevDir, nugetPackagesDir, pkgVersion, strideRoot, configuration);
        runnableOutputs.AddRange(RunnableOutputs(pkgPath, pkgId, projInfo, configuration));
        generatedStubs.Add(pkgFileName);
        adoptedProject = projInfo;
        stubCount++;
        Console.WriteLine(" OK");
    }
    catch (Exception ex)
    {
        Console.WriteLine($" ERROR: {ex.Message}");
        failures++;
    }
}

// Templates are real content packages: no DLLs to redirect, so no stub injection — but our pack
// ran with StrideSkipAutoPack=true, which also suppressed their own auto-pack-deploy, so deploy
// the fresh nupkgs here. Content-versioned ones (Samples, Starters) can carry a different version
// than the engine. Listed in the manifest so cleanup/pruning covers them; after a flag-off their
// auto-pack (independent of StrideRedirectPackages) repopulates the feeds.
foreach (var tplPath in freshPackages.Where(p => Path.GetFileName(p).StartsWith("Stride.Templates.", StringComparison.OrdinalIgnoreCase)))
{
    var tplName = Path.GetFileName(tplPath);
    if (SplitPackageFile(tplName) is not { } tpl) continue;

    Console.Write($"  {tpl.Id}...");
    File.Copy(tplPath, Path.Combine(nugetDevDir, tplName), overwrite: true);
    InvalidateNuGetCache(nugetPackagesDir, tpl.Id, tpl.Version);
    generatedStubs.Add(tplName);
    Console.WriteLine(" OK (deployed as-is)");
}

// --- Step 4: Write the stamp, the stubs file and the inputs manifest.
// Stamp: newline list of deployed nupkg filenames (stubs + as-is templates); the cleanup target reads it to
// delete only what we deployed.
// Stubs: "<nupkg>\t<fingerprint>" per stub, the fingerprint of the fixed inputs (this script, the central package
// versions, the solution) it was generated with; a project's build compares its own stub's with the current one.
// Inputs: the scanned csprojs and each project's build/ & buildTransitive/ *.targets|props (packed into the
// nupkg), and the build output a package started from its tools/ keeps there (RunnableOutputs). One line per
// file, "<sha256>\t<path>": the build check uses the file mtime only as a fast prefilter (against the project's
// own stub) and confirms a newer file by content hash, so a touch, a checkout or a rebase that leaves the content
// unchanged changes nothing. Line endings are normalized before hashing (autocrlf
// must not count as a change).
// A full run rewrites all three from scratch. An adopt adds or replaces its own lines. ---
var binPackagesDir = Path.Combine(strideRoot, "bin", "packages");
string ManifestLine(string path) => ContentHash(path) + "\t" + Path.GetFullPath(path);
string StubLine(string name) => name + "\t" + fixedFingerprint;
using (new StampLock())
{
    if (adopt.Length == 0)
    {
        foreach (var name in removedStubs)
        {
            foreach (var dir in new[] { nugetDevDir, binPackagesDir })
                if (File.Exists(Path.Combine(dir, name)))
                    File.Delete(Path.Combine(dir, name));
            Console.WriteLine($"  removed {name} (project no longer in the solution)");
        }
        File.WriteAllLines(stampPath, generatedStubs);
        File.WriteAllLines(stampPath + ".stubs", generatedStubs.Select(StubLine));
        File.WriteAllLines(stampPath + ".inputs",
            projects.Select(p => p.CsprojPath).Concat(projects.SelectMany(BuildAssets)).Concat(runnableOutputs).Distinct().Select(ManifestLine));
    }
    else
    {
        bool Mine(string line) => generatedStubs.Contains(line.Split('\t', 2)[0], StringComparer.OrdinalIgnoreCase);
        File.WriteAllLines(stampPath, Lines(stampPath).Union(generatedStubs, StringComparer.OrdinalIgnoreCase));
        File.WriteAllLines(stampPath + ".stubs", Lines(stampPath + ".stubs").Where(l => !Mine(l)).Concat(generatedStubs.Select(StubLine)));
        if (adoptedProject != null)
            File.WriteAllLines(stampPath + ".inputs",
                Lines(stampPath + ".inputs").Where(l => !l.Contains('\t') || !UnderDir(l.Split('\t', 2)[1], adoptedProject.ProjectDir))
                    .Concat(new[] { adoptedProject.CsprojPath }.Concat(BuildAssets(adoptedProject)).Concat(runnableOutputs).Select(ManifestLine)));
    }
}

// Also mirror the stubs into bin/packages (not refreshed while auto-pack is skipped) so the
// repo nuget.config's stride-local mapping keeps resolving; the flag-off cleanup removes them.
Directory.CreateDirectory(binPackagesDir);
foreach (var stubName in generatedStubs)
    File.Copy(Path.Combine(nugetDevDir, stubName), Path.Combine(binPackagesDir, stubName), overwrite: true);
Console.WriteLine($"Mirrored {generatedStubs.Count} stub package(s) into bin/packages");

// Prune this worktree's superseded versions from NugetDev (shared across worktrees) and from the NuGet
// cache: each version bump would otherwise leave about 0.45 GB behind per checkout. A build adopting its
// first project on a new number does it too, since a full run is rare. The -devN suffix identifies the owner:
// any older stamp with the same suffix belongs to this worktree, a fork's (-mystudio-devN) included; its manifest
// lists exactly what was deployed, so delete those files (their bin/packages mirrors and extracted copies) plus the
// stamp, except a file the current stamp lists too: a package versioned on its own (Stride.CrashReporter) keeps its
// name across engine versions. Other suffixes untouched. A package in use stays on the stamp, the only list of what to
// prune, so the next run tries it again.
if (checkoutSuffix.Length > 0)
{
    var suffix = checkoutSuffix;
    using (new StampLock())
    {
        var current = Lines(stampPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var oldStamp in Directory.GetFiles(nugetDevDir, ".devpackages-*"))
        {
            var stampName = Path.GetFileName(oldStamp);
            if (stampName.EndsWith(".inputs") || stampName.EndsWith(".stubs")) continue;
            var oldVersion = stampName[".devpackages-".Length..];
            if (oldVersion == version || !oldVersion.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

            var removed = 0;
            var inUse = new List<string>();
            foreach (var pkgName in Lines(oldStamp).Where(name => !current.Contains(name)))
            {
                var left = false;
                foreach (var dir in new[] { nugetDevDir, binPackagesDir })
                {
                    var stale = Path.Combine(dir, pkgName);
                    try { if (File.Exists(stale)) { File.Delete(stale); removed++; } }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left = true; }
                }

                var suffixedName = "." + oldVersion + ".nupkg";
                if (pkgName.EndsWith(suffixedName, StringComparison.OrdinalIgnoreCase)
                    && !TryDeleteWholeFolder(Path.Combine(nugetPackagesDir, pkgName[..^suffixedName.Length].ToLowerInvariant(), oldVersion)))
                    left = true;
                if (left)
                    inUse.Add(pkgName);
            }
            if (inUse.Count > 0)
                File.WriteAllLines(oldStamp, inUse);
            else
                File.Delete(oldStamp);
            foreach (var side in new[] { ".inputs", ".stubs" })
                if (File.Exists(oldStamp + side)) File.Delete(oldStamp + side);
            Console.WriteLine($"Pruned superseded {oldVersion}: {removed} package file(s)" + (inUse.Count > 0 ? $", {inUse.Count} package(s) in use, left for the next run" : ""));
        }

        // No stamp lists real packages (a normal-mode build of another version, another branch's included) nor stubs
        // whose stamp is gone: by name, each package made here drops its other versions with this suffix, as the
        // auto-pack does (StridePruneOldDevSlots in Stride.AutoPackDeploy.targets; keep the two in step). One in use
        // stays until this package is made again.
        var slotVersion = @"\d+\.\d+\.\d+([.+-].*)?" + Regex.Escape(suffix);
        var folderSlot = new Regex("^" + slotVersion + "$", RegexOptions.IgnoreCase);
        foreach (var stubName in generatedStubs)
        {
            // The number comes right after the id, which leaves out a longer id: Stride.Core.Assets, or Stride.Importer.3D.
            if (SplitPackageFile(stubName) is not { } made)
                continue;
            var fileSlot = new Regex("^" + Regex.Escape(made.Id) + @"\." + slotVersion + @"\.nupkg$", RegexOptions.IgnoreCase);
            if (!fileSlot.IsMatch(stubName))
                continue;
            var removed = 0;
            foreach (var dir in new[] { nugetDevDir, binPackagesDir }.Where(Directory.Exists))
                foreach (var file in Directory.GetFiles(dir, made.Id + ".*.nupkg"))
                {
                    var name = Path.GetFileName(file);
                    if (!fileSlot.IsMatch(name) || name.Equals(stubName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try { File.Delete(file); removed++; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            var cacheFolder = Path.Combine(nugetPackagesDir, made.Id.ToLowerInvariant());
            if (Directory.Exists(cacheFolder))
                foreach (var slot in Directory.GetDirectories(cacheFolder))
                {
                    var name = Path.GetFileName(slot);
                    if (folderSlot.IsMatch(name) && !name.Equals(made.Version, StringComparison.OrdinalIgnoreCase) && TryDeleteWholeFolder(slot))
                        removed++;
                }
            if (removed > 0)
                Console.WriteLine($"Pruned {removed} other {suffix} version(s) of {made.Id} (package files and NuGet cache folders)");
        }
    }
}

// Remove the pack folder (an adopt used none)
if (adopt.Length == 0)
{
    try { Directory.Delete(packDir, true); } catch { }
    if (packTarget != solution)
        File.Delete(packTarget);
}

// --- Step 5: Turn StrideRedirectPackages back on if build/Stride.Local.props turned it off (on is the default in a
// checkout). Subsequent builds will read the flag and skip auto-pack. ---
var flagChanged = adopt.Length == 0 && SetDevPackagesFlag(strideRoot, enable: true);

if (failures > 0)
{
    // The stamp was written without the failed ones: an incremental run kept their previous stubs, a full run
    // left them out, so the build-side "stub missing" check names them on the next build.
    Console.Error.WriteLine($"ERROR: {failures} stub(s) could not be generated (see above).");
    return 1;
}

Console.WriteLine($"\nDone! Generated {stubCount} stubs, skipped {skipCount}.");
if (flagChanged)
    Console.WriteLine("Enabled StrideRedirectPackages in build/Stride.Local.props.");
return 0;

// ============================================================
// Helper methods
// ============================================================

static bool SetDevPackagesFlag(string strideRoot, bool enable)
{
    var localPropsPath = Path.Combine(strideRoot, "build", "Stride.Local.props");
    var templatePath = Path.Combine(strideRoot, "sources", "sdk", "Stride.Build.Sdk", "Sdk", "Stride.Local.props.template");

    // Without the property the default applies, on in a checkout (Stride.Platform.props): only turning it off
    // writes it. Bootstrap from template if the local props file doesn't exist yet. Mirrors what
    // _StrideBootstrapLocalProps does on the next build anyway, just earlier so we have a file to edit right now.
    if (!File.Exists(localPropsPath) && File.Exists(templatePath) && !enable)
        File.Copy(templatePath, localPropsPath);

    if (!File.Exists(localPropsPath))
        return false;

    var doc = XDocument.Load(localPropsPath, LoadOptions.PreserveWhitespace);
    var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
    var desired = enable ? "true" : "false";

    // A file written before the rename holds the former name, which Stride.Platform.props still reads.
    var element = doc.Descendants(ns + "StrideRedirectPackages").Concat(doc.Descendants(ns + "StrideDevPackages")).FirstOrDefault();
    if (element != null)
    {
        if (element.Value == desired)
            return false;
        element.Value = desired;
    }
    else if (enable)
    {
        return false;
    }
    else
    {
        // Insert into the first non-conditional PropertyGroup with the existence-check Condition
        // pattern that matches the rest of the template — keeps -p:StrideRedirectPackages=... wins.
        var propertyGroup = doc.Descendants(ns + "PropertyGroup")
            .FirstOrDefault(pg => pg.Attribute("Condition") == null);
        if (propertyGroup == null)
            return false;
        propertyGroup.Add(new XElement(ns + "StrideRedirectPackages",
            new XAttribute("Condition", "'$(StrideRedirectPackages)' == ''"),
            desired));
    }

    doc.Save(localPropsPath);
    return true;
}

// False when a file of the folder is in use, and then nothing is deleted: Directory.Delete alone would leave a loaded
// DLL in a folder without its .nupkg, and NuGet can't reinstall over that. Same check as StridePruneOldDevSlots
// (Stride.AutoPackDeploy.targets); keep the two in step.
static bool TryDeleteWholeFolder(string folder)
{
    if (!Directory.Exists(folder))
        return true;
    try
    {
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Directory.Delete(folder, true);
        return true;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}

// The lines of a stamp, stubs or manifest file that are not blank; none when the file doesn't exist.
static List<string> Lines(string path)
    => File.Exists(path) ? File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).ToList() : [];

// Is <path> inside <dir>? Separator-terminated so a sibling whose name merely extends dir's (Stride.Core vs
// Stride.Core.Design) does not match.
static bool UnderDir(string path, string dir)
    => path.StartsWith(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

// The build/ assets a project packs (its *.props/*.targets under build/, buildTransitive/, buildMultiTargeting/):
// inputs of its stub alongside the csproj.
static IEnumerable<string> BuildAssets(ProjectInfo project)
    => new[] { "build", "buildTransitive", "buildMultiTargeting" }
        .Select(sub => Path.Combine(project.ProjectDir, sub))
        .Where(Directory.Exists)
        .SelectMany(dir => Directory.EnumerateFiles(dir, "*.targets", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(dir, "*.props", SearchOption.AllDirectories)));

// The files of the build output that a package started from its extracted copy keeps in tools/<tfm>/: the router
// (RouterHelper starts it from its package) and the effect compiler service (the router starts it from its package).
// A rebuild that changes one, its own assembly or a reference copied beside it, makes the stub stale. Game Studio
// packs into tools/ too, but the launcher starts a dev version from the checkout's bin.
static IEnumerable<string> RunnableOutputs(string pkgPath, string pkgId, ProjectInfo project, string configuration)
{
    if (pkgId is not ("Stride.ConnectionRouter" or "Stride.EffectCompilerServer"))
        return [];
    var tfm = BuiltTfm(project.ProjectDir, configuration, project.AssemblyName);
    if (tfm == null)
        return [];
    var output = Path.Combine(project.ProjectDir, "bin", configuration, tfm);
    using var zip = ZipFile.OpenRead(pkgPath);
    return zip.Entries
        .Select(e => e.FullName.Split('/', 3))
        .Where(parts => parts.Length == 3 && parts[0].Equals("tools", StringComparison.OrdinalIgnoreCase) && parts[2].Length > 0)
        .Select(parts => Path.GetFullPath(Path.Combine(output, parts[2])))
        .Where(File.Exists)
        .ToList();
}

// SHA-256 of a file's content with CRLF folded to LF, lowercase hex. Mirrored by StrideCheckDevPackageInputs
// (sources/sdk/Stride.Build.Tasks/StrideCheckDevPackageInputs.cs); keep the two in step.
static string ContentHash(string path)
{
    var bytes = File.ReadAllBytes(path);
    var normalized = new byte[bytes.Length];
    var length = 0;
    for (var i = 0; i < bytes.Length; i++)
    {
        if (bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
            continue;
        normalized[length++] = bytes[i];
    }
    return Convert.ToHexString(SHA256.HashData(normalized.AsSpan(0, length))).ToLowerInvariant();
}

// The fingerprint of the fixed inputs every stub depends on: their content hashes joined by '\n', hashed again.
// Mirrored by StrideCheckDevPackageInputs; keep the two in step.
static string Fingerprint(IEnumerable<string> paths)
    => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", paths.Select(p => File.Exists(p) ? ContentHash(p) : "missing"))))).ToLowerInvariant();

static int RunProcess(string fileName, string arguments, bool silent = false, Action<string>? onLine = null)
{
    var psi = new ProcessStartInfo(fileName, arguments)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    var proc = Process.Start(psi)!;
    var stdoutLines = new List<string>();
    var stderr = "";
    var readStdout = Task.Run(() =>
    {
        string? line;
        while ((line = proc.StandardOutput.ReadLine()) != null)
        {
            stdoutLines.Add(line);
            onLine?.Invoke(line);
        }
    });
    var readStderr = Task.Run(() => stderr = proc.StandardError.ReadToEnd());
    proc.WaitForExit();
    Task.WaitAll(readStdout, readStderr);
    if (proc.ExitCode != 0 && !silent)
    {
        if (stdoutLines.Count > 0) Console.WriteLine(string.Join('\n', stdoutLines));
        if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine(stderr);
    }
    return proc.ExitCode;
}

static Dictionary<string, ProjectInfo> BuildProjectMap(string solution, string strideRoot)
{
    var map = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
    var slnDir = Path.GetDirectoryName(solution)!;

    var psi = new ProcessStartInfo("dotnet", $"sln \"{solution}\" list")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
    };
    var proc = Process.Start(psi)!;
    var output = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit();

    foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        var trimmed = line.Trim();
        if (!trimmed.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) continue;

        var csprojPath = Path.GetFullPath(Path.Combine(slnDir, trimmed));
        if (!File.Exists(csprojPath)) continue;

        var content = File.ReadAllText(csprojPath);
        var projName = Path.GetFileNameWithoutExtension(csprojPath);
        var projDir = Path.GetDirectoryName(csprojPath)!;

        var pkgId = projName;
        var m = Regex.Match(content, @"<PackageId>([^<]+)</PackageId>");
        if (m.Success) pkgId = m.Groups[1].Value;

        var asmName = projName;
        m = Regex.Match(content, @"<AssemblyName>([^<]+)</AssemblyName>");
        if (m.Success) asmName = m.Groups[1].Value;

        var isGraphicsDependent = Regex.IsMatch(content, @"<StrideGraphicsApiDependent\s*>true</StrideGraphicsApiDependent>");

        var info = new ProjectInfo(projDir, asmName, isGraphicsDependent, csprojPath, pkgId);

        // Don't overwrite — first match in solution wins
        map.TryAdd(pkgId, info);
        if (!string.Equals(asmName, pkgId, StringComparison.OrdinalIgnoreCase))
            map.TryAdd(asmName, info);
    }

    return map;
}

// The projects that need Windows to build: those using WPF or Windows Forms, and those referencing one of them.
// Only what applies everywhere counts: a project using Windows Forms in its -windows framework only (Stride.Games)
// builds its other frameworks anywhere.
static HashSet<string> WindowsOnlyProjects(IEnumerable<string> csprojPaths)
{
    static bool Unconditional(XElement e) => e.AncestorsAndSelf().All(a => a.Attribute("Condition") == null);
    var windowsOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var references = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    foreach (var csproj in csprojPaths)
    {
        var project = XDocument.Load(csproj);
        if (project.Descendants().Any(e => (e.Name.LocalName is "UseWPF" or "UseWindowsForms") && Unconditional(e)
                                           && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)))
            windowsOnly.Add(csproj);
        references[csproj] = project.Descendants().Where(e => e.Name.LocalName == "ProjectReference" && Unconditional(e))
            .Select(e => (string?)e.Attribute("Include")).OfType<string>()
            .Select(include => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(csproj)!, include.Replace('\\', '/'))))
            .ToList();
    }
    for (var added = true; added;)
    {
        added = false;
        foreach (var (csproj, referenced) in references)
        {
            if (!windowsOnly.Contains(csproj) && referenced.Any(windowsOnly.Contains))
                added |= windowsOnly.Add(csproj);
        }
    }
    return windowsOnly;
}

static void ProcessPackage(string pkgPath, string pkgId, ProjectInfo projInfo, Dictionary<string, ProjectInfo> projectMap,
    string nugetDevDir, string nugetPackagesDir, string version, string strideRoot, string configuration)
{
    // FileMode.Open: ZipFile.Open would create an empty package for a missing file
    using var zip = new ZipArchive(File.Open(pkgPath, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update);
    if (!zip.Entries.Any(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException($"{Path.GetFileName(pkgPath)} has no .nuspec");

    // Keep lib/<own>.dll and runtimes/ intact — NuGet's normal asset resolution (compile/runtime, plus
    // IncludeAssets/PrivateAssets filtering) needs an actual entry to operate on. Stripping
    // it broke composition with consumers that filter via IncludeAssets="build;buildTransitive"
    // (the build/<PkgId>.targets below substitutes the dev DLL only when NuGet would have
    // included our package's compile/runtime asset for the consumer).

    // Dead weight under the redirect goes: assets and shaders are read from the checkout (the
    // StrideDevProjectDirectory hint in the props), and the assembly processor, the build tasks and the
    // asset compiler from $(StrideRoot) (seeded by the props), so their stride/ content and tools/ closures are
    // never opened. The .sdpkg stays: it is how a package is recognized as a Stride package.
    var deadTools = pkgId is "Stride.Core" or "Stride.AssetCompiler";
    foreach (var entry in zip.Entries.Where(e =>
                 (e.FullName.StartsWith("stride/", StringComparison.OrdinalIgnoreCase) && !e.FullName.EndsWith(".sdpkg", StringComparison.OrdinalIgnoreCase))
                 || (deadTools && e.FullName.StartsWith("tools/", StringComparison.OrdinalIgnoreCase))).ToList())
        entry.Delete();

    // Analyzers the package ships that are built in this checkout (a generator, or a dependency of one
    // packed beside it): the targets below redirect them like the DLL, so a generator change reaches
    // consumers on their next build. The dev DLL is looked up in the project's bin/<configuration>/<tfm>
    // folders (netstandard2.0 for a classic analyzer, net10.0 for Stride's generators and their
    // dependencies); not built yet, or no matching project, and the package's copy stays.
    var analyzers = zip.Entries
        .Where(e => e.FullName.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        .Select(e => Path.GetFileNameWithoutExtension(e.FullName))
        .Where(name => projectMap.ContainsKey(name))
        .Select(name => (Name: name,
                         RelProjDir: Path.GetRelativePath(strideRoot, projectMap[name].ProjectDir).Replace('\\', '/'),
                         Tfm: BuiltTfm(projectMap[name].ProjectDir, configuration, name)))
        .Where(a => a.Tfm != null)
        .Select(a => (a.Name, a.RelProjDir, Tfm: a.Tfm!))
        .ToList();

    // Inject the redirect metadata + targets into both build/ and buildTransitive/ so consumers
    // see them regardless of asset-flow filtering on transitive paths. The <PkgId>.props/.targets the
    // package ships (e.g. CompilerApp's StrideCompileAsset chain, Stride.Core/Graphics native-runtime
    // targets) are imported from the checkout file they were packed from, ahead of the redirect.
    var propsContent = GenerateRedirectProps(pkgId, projInfo, strideRoot, configuration);
    var targetsContent = GenerateRedirectTargets(pkgId, projInfo, version, strideRoot, configuration, analyzers);

    foreach (var (path, content) in new[]
    {
        ($"build/{pkgId}.props", propsContent),
        ($"buildTransitive/{pkgId}.props", propsContent),
        ($"build/{pkgId}.targets", targetsContent),
        ($"buildTransitive/{pkgId}.targets", targetsContent),
    })
    {
        WriteRedirectEntry(zip, path, content, projInfo, strideRoot);
    }
    // The buildMultiTargeting/ files the package ships (the outer build of a multi-targeting consumer, which has no
    // redirect to do) are imported from the checkout too
    foreach (var path in zip.Entries.Select(e => e.FullName)
                 .Where(p => p.StartsWith("buildMultiTargeting/", StringComparison.OrdinalIgnoreCase)
                             && (p.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
                 .ToList())
    {
        WriteRedirectEntry(zip, path, "<Project />", projInfo, strideRoot);
    }

    // Close zip before copying
    zip.Dispose();

    // Deploy to NugetDev
    var destPath = Path.Combine(nugetDevDir, Path.GetFileName(pkgPath));
    File.Copy(pkgPath, destPath, overwrite: true);

    InvalidateNuGetCache(nugetPackagesDir, pkgId, version);
}

// Delete the extracted copy's integrity files so the next consumer restore re-extracts from
// the freshly deployed .nupkg (NuGet otherwise skips same-version re-extraction).
static void InvalidateNuGetCache(string nugetPackagesDir, string pkgId, string version)
{
    var cacheDir = Path.Combine(nugetPackagesDir, pkgId.ToLowerInvariant(), version);
    if (Directory.Exists(cacheDir))
    {
        var sha512 = Path.Combine(cacheDir, $"{pkgId}.{version}.nupkg.sha512");
        var metadata = Path.Combine(cacheDir, ".nupkg.metadata");
        if (File.Exists(sha512)) File.Delete(sha512);
        if (File.Exists(metadata)) File.Delete(metadata);
    }
}

// Writes a redirect entry whose package content is imported from the checkout instead of copied, so an edit
// to the project's build files, or one another branch adds or removes, reaches consumers with no stub refresh
// (a multi-target project refreshes its stub in its outer build only, which building a game or the editor never
// runs). An entry the package ships is imported from the checkout file it was packed from, found by content
// among the project's build folders (projects pack build\** to both build/ and buildTransitive/). An entry it
// does not ship gets a conditional import by convention: the same folder, then build/ for buildTransitive/. An
// entry matching no checkout file is merged as a copy.
static void WriteRedirectEntry(ZipArchive zip, string entryPath, string addition, ProjectInfo projInfo, string strideRoot)
{
    var existing = zip.GetEntry(entryPath);
    string? existingText = null;
    if (existing != null)
    {
        using var s = existing.Open();
        using var r = new StreamReader(s);
        existingText = r.ReadToEnd();
    }

    var folder = entryPath[..entryPath.IndexOf('/')];
    var fileName = entryPath[(entryPath.IndexOf('/') + 1)..];
    string SourcePath(string sub) => Path.Combine(projInfo.ProjectDir, sub, fileName);
    string Normalized(string text) => text.Replace("\r\n", "\n").Trim();

    List<string> sources;
    if (!string.IsNullOrWhiteSpace(existingText))
    {
        var match = new[] { folder, "build", "buildTransitive", "buildMultiTargeting" }.Distinct()
            .Select(SourcePath)
            .FirstOrDefault(p => File.Exists(p) && Normalized(File.ReadAllText(p)) == Normalized(existingText));
        if (match == null)
        {
            MergeIntoZipEntry(zip, entryPath, addition);
            return;
        }
        sources = [match];
    }
    else
    {
        sources = (folder == "buildTransitive" ? new[] { "buildTransitive", "build" } : [folder]).Select(SourcePath).ToList();
    }
    existing?.Delete();

    XNamespace msbuildNs = "http://schemas.microsoft.com/developer/msbuild/2003";
    // The imports anchor on $(StrideDevRoot), which the redirect props set after them
    var root = new XElement(msbuildNs + "Project",
        new XElement(msbuildNs + "PropertyGroup",
            new XElement(msbuildNs + "StrideDevRoot", new XAttribute("Condition", "'$(StrideDevRoot)' == ''"), strideRoot)));
    var previous = new List<string>();
    foreach (var source in sources)
    {
        var project = "$(StrideDevRoot)/" + Path.GetRelativePath(strideRoot, source).Replace('\\', '/');
        var condition = string.Concat(previous.Select(p => $"!Exists('{p}') And ")) + $"Exists('{project}')";
        root.Add(new XElement(msbuildNs + "Import", new XAttribute("Project", project), new XAttribute("Condition", condition)));
        previous.Add(project);
    }
    root.Add(XDocument.Parse(addition).Root!.Elements());

    var newEntry = zip.CreateEntry(entryPath);
    using var stream = newEntry.Open();
    using var writer = new StreamWriter(stream, Encoding.UTF8);
    new XDocument(root).Save(writer);
}

// Merge our generated <Project> content into a zip entry at entryPath, preserving any
// existing content (the original package's build/<PkgId>.props/.targets). New top-level
// children from `addition` are appended to the existing root Project; existing children
// stay in place. If the entry doesn't exist we create one from `addition`.
static void MergeIntoZipEntry(ZipArchive zip, string entryPath, string addition)
{
    XNamespace msbuildNs = "http://schemas.microsoft.com/developer/msbuild/2003";

    XDocument existingDoc;
    var existing = zip.GetEntry(entryPath);
    if (existing != null)
    {
        string existingText;
        using (var s = existing.Open())
        using (var r = new StreamReader(s))
            existingText = r.ReadToEnd();
        existingDoc = string.IsNullOrWhiteSpace(existingText)
            ? new XDocument(new XElement(msbuildNs + "Project"))
            : XDocument.Parse(existingText);
        existing.Delete();
    }
    else
    {
        existingDoc = new XDocument(new XElement(msbuildNs + "Project"));
    }

    var additionDoc = XDocument.Parse(addition);
    if (additionDoc.Root != null && existingDoc.Root != null)
    {
        // The addition is authored in the MSBuild 2003 namespace, but the original package targets
        // may use the namespace-less <Project> form (e.g. Stride.Engine's AOT targets). XLINQ would
        // then stamp the moved children with a redundant xmlns="...2003", which MSBuild rejects
        // (MSB4066). Normalize the moved subtree to the existing root's namespace so the merged file
        // stays consistent either way.
        var rootNs = existingDoc.Root.Name.Namespace;
        foreach (var child in additionDoc.Root.Elements().ToList())
        {
            child.Remove();
            foreach (var e in child.DescendantsAndSelf())
                e.Name = rootNs + e.Name.LocalName;
            existingDoc.Root.Add(child);
        }
    }

    var newEntry = zip.CreateEntry(entryPath);
    using var stream = newEntry.Open();
    using var writer = new StreamWriter(stream, Encoding.UTF8);
    existingDoc.Save(writer);
}

// Props content: marker + paths read by the runtime resolvers
// (RestoreHelper.TryResolveDevRedirect / NugetStore.GetDevRedirectAssemblies). The
// Reference element sits under Condition="false" so MSBuild ignores it — the runtime
// resolvers parse the XML directly with XLINQ and don't evaluate conditions, so they still
// see the HintPath. Build-time substitution happens in GenerateRedirectTargets() below.
static string GenerateRedirectProps(string pkgId, ProjectInfo projInfo, string strideRoot, string configuration)
{
    var relProjDir = Path.GetRelativePath(strideRoot, projInfo.ProjectDir).Replace('\\', '/');

    // A runtime resolver has no TargetFramework to pick a folder with: the folder is chosen here
    var hintPath = projInfo.IsGraphicsDependent
        ? $"$(StrideDevRoot)/{relProjDir}/bin/$(StrideDevConfiguration)/net10.0/$(StrideGraphicsApi)/{projInfo.AssemblyName}.dll"
        : $"$(StrideDevRoot)/{relProjDir}/bin/$(StrideDevConfiguration)/{RuntimeTfm(projInfo.ProjectDir, configuration, projInfo.AssemblyName)}/{projInfo.AssemblyName}.dll";

    return $"""
        <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup>
            <StrideDevRedirect>true</StrideDevRedirect>
            <StrideDevRoot Condition="'$(StrideDevRoot)' == ''">{strideRoot}</StrideDevRoot>
            <StrideDevConfiguration Condition="'$(StrideDevConfiguration)' == ''">{configuration}</StrideDevConfiguration>
            <!-- Seed $(StrideRoot) so package targets that anchor on it (e.g. CompilerApp's
                 asset-compiler path lookup) resolve to the in-tree build output. Matches the
                 trailing-slash convention from sources/Directory.Build.props. -->
            <StrideRoot Condition="'$(StrideRoot)' == ''">$(StrideDevRoot)\</StrideRoot>
          </PropertyGroup>
          <ItemGroup Condition="false">
            <Reference Include="{projInfo.AssemblyName}">
              <HintPath>{hintPath}</HintPath>
              <!-- In-tree source project dir, read by NugetStore.GetRealPath so the asset compiler
                   consumes assets + shader source straight from the checkout instead of the stub. -->
              <StrideDevProjectDirectory>$(StrideDevRoot)/{relProjDir}</StrideDevProjectDirectory>
            </Reference>
          </ItemGroup>
        </Project>
        """;
}

// Targets content: hooks AfterTargets="ResolvePackageAssets" so the dev DLL substitution only
// fires when NuGet's asset resolution (which respects the consumer's IncludeAssets/PrivateAssets
// filtering) actually included the original lib/<own>.dll. If the consumer filtered the chain
// (e.g. IncludeAssets="build;buildTransitive" on Stride.AssetCompiler), the
// RuntimeCopyLocalItems/ResolvedCompileFileDefinitions entries for this package aren't there,
// the targets below find nothing to substitute, and we don't sneak runtime DLLs into the
// consumer's bin/ behind NuGet's back.
static string GenerateRedirectTargets(string pkgId, ProjectInfo projInfo, string version, string strideRoot, string configuration,
    List<(string Name, string RelProjDir, string Tfm)> analyzers)
{
    // Packages consumed only via build/buildTransitive (no compile/runtime asset flow — e.g.
    // CompilerApp invoked as a separate exe) have nothing in RuntimeCopyLocalItems for our
    // target to substitute. Emitting the target is still safe: the batched ItemGroup matches
    // zero items and is a no-op. We always emit and let item-set semantics handle the rest.

    var relProjDir = Path.GetRelativePath(strideRoot, projInfo.ProjectDir).Replace('\\', '/');
    var gfxSeg = projInfo.IsGraphicsDependent ? "/$(StrideGraphicsApi)" : "";
    // Redirect to the in-tree bin DLL matching the consumer's TFM when that project produced one
    // (e.g. net10.0-windows brings WinForms/WPF, net10.0-ios its iOS bits), else the portable net10.0
    // build. $(TargetFramework) is the short form, which matches the bin folder name; Exists() makes
    // it self-correcting per project/TFM.
    var portableDll = $"$(StrideDevRoot)/{relProjDir}/bin/$(StrideDevConfiguration)/net10.0{gfxSeg}/{projInfo.AssemblyName}.dll";
    var tfmDll = $"$(StrideDevRoot)/{relProjDir}/bin/$(StrideDevConfiguration)/$(TargetFramework){gfxSeg}/{projInfo.AssemblyName}.dll";
    // Fall back to the no-graphics-API TFM layout when the gfx-segmented dll is absent (e.g. iOS,
    // which has no per-API subdir), rather than the host net10.0 portable build.
    var tfmDllNoGfx = $"$(StrideDevRoot)/{relProjDir}/bin/$(StrideDevConfiguration)/$(TargetFramework)/{projInfo.AssemblyName}.dll";

    // Replace dots with underscores in target/property names; MSBuild rejects dotted target names.
    var safeId = pkgId.Replace('.', '_');

    return $$"""
        <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <Target Name="_StrideDevRedirect_{{safeId}}"
                  AfterTargets="ResolvePackageAssets"
                  BeforeTargets="ResolveLockFileReferences;ResolveLockFileCopyLocalFiles;ResolveLockFileAnalyzers">

            <PropertyGroup>
              <_StrideDev_{{safeId}}_DevDll>{{portableDll}}</_StrideDev_{{safeId}}_DevDll>
              <_StrideDev_{{safeId}}_DevDll Condition="'$(TargetFramework)' != 'net10.0' And Exists('{{tfmDll}}')">{{tfmDll}}</_StrideDev_{{safeId}}_DevDll>
              <_StrideDev_{{safeId}}_DevDll Condition="'$(TargetFramework)' != 'net10.0' And !Exists('{{tfmDll}}') And Exists('{{tfmDllNoGfx}}')">{{tfmDllNoGfx}}</_StrideDev_{{safeId}}_DevDll>
            </PropertyGroup>

            <!-- Match by NuGetPackageId AND Filename: some packages ship sibling DLLs in their
                 own lib/ folder (e.g. Stride.Physics bundles BulletSharp.NetStandard.dll via
                 BuildOutputInPackage). Removing those siblings drops them from the consumer's
                 deps.json and breaks runtime resolution. -->
            <ItemGroup>
              <_StrideDev_{{safeId}}_RuntimeItems Include="@(RuntimeCopyLocalItems)"
                                                Condition="'%(RuntimeCopyLocalItems.NuGetPackageId)' == '{{pkgId}}' And '%(Filename)' == '{{projInfo.AssemblyName}}'" />
              <_StrideDev_{{safeId}}_CompileItems Include="@(ResolvedCompileFileDefinitions)"
                                                 Condition="'%(ResolvedCompileFileDefinitions.NuGetPackageId)' == '{{pkgId}}' And '%(Filename)' == '{{projInfo.AssemblyName}}'" />
            </ItemGroup>

            <ItemGroup Condition="'@(_StrideDev_{{safeId}}_RuntimeItems)' != '' And Exists('$(_StrideDev_{{safeId}}_DevDll)')">
              <RuntimeCopyLocalItems Remove="@(_StrideDev_{{safeId}}_RuntimeItems)" />
              <RuntimeCopyLocalItems Include="$(_StrideDev_{{safeId}}_DevDll)">
                <NuGetPackageId>{{pkgId}}</NuGetPackageId>
                <NuGetPackageVersion>{{version}}</NuGetPackageVersion>
                <CopyLocal>true</CopyLocal>
                <DestinationSubPath>{{projInfo.AssemblyName}}.dll</DestinationSubPath>
                <AssetType>runtime</AssetType>
                <!-- StrideAddReference filter in Stride.Core.targets needs this. -->
                <ExternallyResolved>true</ExternallyResolved>
              </RuntimeCopyLocalItems>
            </ItemGroup>

            <ItemGroup Condition="'@(_StrideDev_{{safeId}}_CompileItems)' != '' And Exists('$(_StrideDev_{{safeId}}_DevDll)')">
              <ResolvedCompileFileDefinitions Remove="@(_StrideDev_{{safeId}}_CompileItems)" />
              <ResolvedCompileFileDefinitions Include="$(_StrideDev_{{safeId}}_DevDll)">
                <NuGetPackageId>{{pkgId}}</NuGetPackageId>
                <NuGetPackageVersion>{{version}}</NuGetPackageVersion>
                <ExternallyResolved>true</ExternallyResolved>
                <Private>false</Private>
              </ResolvedCompileFileDefinitions>
            </ItemGroup>

            <!-- Natives: each runtimes/<rid>/native/ file the package ships is replaced by the checkout's copy of
                 the same file, which the native build puts at the same relative path next to the dev DLL. Item by
                 item and only when that file exists (else the package's copy stays), so a native rebuild reaches
                 consumers without regenerating stubs, and nothing the package doesn't ship (a dependency's natives
                 also present in bin/, .lib/.pdb side files) is dragged in. Two consumer shapes: a RID-less build
                 receives natives as RuntimeTargetsCopyLocalItems (DestinationSubDirectory = runtimes/<rid>/native/),
                 a RID-specific one as NativeCopyLocalItems (copied flat; PathInPackage keeps the package layout). -->
            <PropertyGroup Condition="Exists('$(_StrideDev_{{safeId}}_DevDll)')">
              <_StrideDev_{{safeId}}_DevDir>$([System.IO.Path]::GetDirectoryName('$(_StrideDev_{{safeId}}_DevDll)'))</_StrideDev_{{safeId}}_DevDir>
            </PropertyGroup>
            <ItemGroup Condition="'$(_StrideDev_{{safeId}}_DevDir)' != ''">
              <_StrideDev_{{safeId}}_PkgNatives Include="@(RuntimeTargetsCopyLocalItems)"
                                                Condition="'%(RuntimeTargetsCopyLocalItems.NuGetPackageId)' == '{{pkgId}}' And '%(RuntimeTargetsCopyLocalItems.AssetType)' == 'native'" />
              <_StrideDev_{{safeId}}_PkgNativesRid Include="@(NativeCopyLocalItems)"
                                                   Condition="'%(NativeCopyLocalItems.NuGetPackageId)' == '{{pkgId}}'" />
            </ItemGroup>

            <ItemGroup Condition="'@(_StrideDev_{{safeId}}_PkgNatives)' != ''">
              <!-- The transform keeps the package item's metadata (destination, package id, asset type), so the
                   dev file lands exactly where the package's would have. -->
              <_StrideDev_{{safeId}}_DevNatives Include="@(_StrideDev_{{safeId}}_PkgNatives->'$(_StrideDev_{{safeId}}_DevDir)/%(DestinationSubDirectory)%(Filename)%(Extension)')"
                                                Condition="Exists('$(_StrideDev_{{safeId}}_DevDir)/%(DestinationSubDirectory)%(Filename)%(Extension)')">
                <ExternallyResolved>true</ExternallyResolved>
              </_StrideDev_{{safeId}}_DevNatives>
              <RuntimeTargetsCopyLocalItems Remove="@(_StrideDev_{{safeId}}_PkgNatives)"
                                            Condition="Exists('$(_StrideDev_{{safeId}}_DevDir)/%(DestinationSubDirectory)%(Filename)%(Extension)')" />
              <RuntimeTargetsCopyLocalItems Include="@(_StrideDev_{{safeId}}_DevNatives)" />
            </ItemGroup>

            <ItemGroup Condition="'@(_StrideDev_{{safeId}}_PkgNativesRid)' != ''">
              <_StrideDev_{{safeId}}_DevNativesRid Include="@(_StrideDev_{{safeId}}_PkgNativesRid->'$(_StrideDev_{{safeId}}_DevDir)/%(PathInPackage)')"
                                                   Condition="Exists('$(_StrideDev_{{safeId}}_DevDir)/%(PathInPackage)')">
                <ExternallyResolved>true</ExternallyResolved>
              </_StrideDev_{{safeId}}_DevNativesRid>
              <NativeCopyLocalItems Remove="@(_StrideDev_{{safeId}}_PkgNativesRid)"
                                    Condition="Exists('$(_StrideDev_{{safeId}}_DevDir)/%(PathInPackage)')" />
              <NativeCopyLocalItems Include="@(_StrideDev_{{safeId}}_DevNativesRid)" />
            </ItemGroup>
        {{AnalyzerRedirects(pkgId, safeId, version, analyzers)}}
          </Target>
        </Project>
        """;
}

// The bin/<configuration>/<tfm> folder name where this checkout built <assemblyName>.dll, or null when
// it isn't built. Concrete, so a TargetFrameworks given as a property reference is no obstacle.
static string? BuiltTfm(string projectDir, string configuration, string assemblyName)
{
    var bin = Path.Combine(projectDir, "bin", configuration);
    if (!Directory.Exists(bin))
        return null;
    return Directory.GetDirectories(bin)
        .Where(dir => File.Exists(Path.Combine(dir, assemblyName + ".dll")))
        .Select(Path.GetFileName)
        .FirstOrDefault();
}

// The bin/<configuration>/<tfm> folder of <assemblyName>.dll for the runtime resolvers: net10.0 when built (also
// when the project builds more TFMs), else the one built, else net10.0 (not built yet: the resolver then loads lib/).
static string RuntimeTfm(string projectDir, string configuration, string assemblyName)
{
    var bin = Path.Combine(projectDir, "bin", configuration);
    if (File.Exists(Path.Combine(bin, "net10.0", assemblyName + ".dll")))
        return "net10.0";
    return BuiltTfm(projectDir, configuration, assemblyName) ?? "net10.0";
}

// One block per analyzer the package ships and this checkout builds: the checkout's DLL replaces
// the package's in ResolvedAnalyzers when it exists (else the package's copy stays).
static string AnalyzerRedirects(string pkgId, string safeId, string version, List<(string Name, string RelProjDir, string Tfm)> analyzers)
{
    var sb = new StringBuilder();
    foreach (var (name, relProjDir, tfm) in analyzers)
    {
        var devDll = $"$(StrideDevRoot)/{relProjDir}/bin/$(StrideDevConfiguration)/{tfm}/{name}.dll";
        var safeName = name.Replace('.', '_');
        sb.Append($$"""

            <!-- Analyzer {{name}}: the checkout's build replaces the package's copy when present. -->
            <ItemGroup Condition="Exists('{{devDll}}')">
              <_StrideDev_{{safeId}}_Analyzer_{{safeName}} Include="@(ResolvedAnalyzers)"
                                                          Condition="'%(ResolvedAnalyzers.NuGetPackageId)' == '{{pkgId}}' And '%(Filename)' == '{{name}}'" />
            </ItemGroup>
            <ItemGroup Condition="'@(_StrideDev_{{safeId}}_Analyzer_{{safeName}})' != ''">
              <ResolvedAnalyzers Remove="@(_StrideDev_{{safeId}}_Analyzer_{{safeName}})" />
              <ResolvedAnalyzers Include="{{devDll}}">
                <NuGetPackageId>{{pkgId}}</NuGetPackageId>
                <NuGetPackageVersion>{{version}}</NuGetPackageVersion>
                <ExternallyResolved>true</ExternallyResolved>
              </ResolvedAnalyzers>
            </ItemGroup>
        """);
    }
    return sb.ToString();
}

record ProjectInfo(string ProjectDir, string AssemblyName, bool IsGraphicsDependent, string CsprojPath, string PackageId);

// The lock on the stamp, stubs and manifest files, held around every read and write of them here: several projects
// of one build adopt at the same time, next to a full run, a --disable or the build's own check
// (StrideCheckDevPackageInputs, which takes the same mutex).
sealed class StampLock : IDisposable
{
    private readonly Mutex mutex = new(false, @"Global\StrideDevPackages");

    public StampLock()
    {
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { /* the holder died; the files are whole lines, so proceed */ }
    }

    public void Dispose()
    {
        mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
