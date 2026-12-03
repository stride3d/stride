// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.Json;
using System.Text.RegularExpressions;
using Stride.Graphics.Regression;

// Headless gold tooling for the test-gold-gen CI flow (no web server). Subcommands: promote, regen, dedup.
// Run `Stride.CompareGold promote --help` for usage. Both compare with the same per-pixel max-channel
// diff + thresholds.jsonc rules the tests assert and the UI shows (see ImageDiff), so a CI promote
// reaches the same verdict as a local CompareGold review — it does NOT rely on byte-identity.
internal static class HeadlessPromote
{
    private const string Usage = """
        Stride.CompareGold gold tooling (headless):

          promote [--source <dir|run>] [--tests <dir>] [--dry-run] [--add-variants] [--out <json>]
              Promote generated images to gold. <source> defaults to tests/local (the renders from
              your last local run, same as the UI's "Local" source). It can be a gold-images tree
              (<Suite>/<Platform.API>/<Device>/<name>.png), or a CI run to download via gh — given as
              a run id (123), "owner:123" / "owner/repo:123", or a full Actions run URL: a test-gold-gen
              run's gold-images, else the run's test-artifacts-* (the renders the tests saved: failures, and
              passes a threshold rule allowed; those still match within the rule, so they stay unchanged
              until the rule is tightened).
              In priority order: if one of its bucket's golds already matches (within thresholds) it's left
              alone; if a higher-priority bucket already matches, the runtime fallback covers it (no new
              gold); otherwise it's written as gold, and replaces the bucket's variants.
              --add-variants: on a CPU rasterizer (WARP, Lavapipe, SwiftShader), whose output depends on the
              CPU, keep the bucket's golds and add the render as a variant (<name>.variantN.png); it only
              replaces a variant made on the same CPU model. For renders that differ by CPU, not for a
              rendering change.

          regen [--source <dir|run>] [--tests <dir>] [--dry-run] [--out <json>]
              Regenerate the gold of every image <source> rendered (a run that saved every render:
              test-gold-gen with save-all-renders). In each bucket that rendered an image, its golds and
              variants are replaced: the render is promoted as if the bucket had none, so gold that drifted
              within thresholds is renewed, and gold that the fallback now covers goes. A new gold with the
              same pixels as an old gold of the image keeps the old file, so an unchanged image changes
              nothing in git. A bucket with variants whose render equals one of its golds keeps them all:
              the variants of the other CPUs stay. Golds of images the source did not render stay, and
              are listed.
              --dry-run reports, then puts the old gold back.

          dedup [--source <dir|run>] [--tests <dir>] [--dry-run] [--out <json>]
              Remove redundant existing gold: per image keep the highest-priority bucket and delete
              any lower-priority bucket whose golds all match it (within that bucket's thresholds — the
              fallback covers it), and any variant that matches another gold of its bucket.
              Repo-wide unless --source (dir or CI run, as for promote) scopes it to those suites.

          Priority: Windows.Vulkan > Linux.Vulkan > Android.Vulkan > macOS.Vulkan > iOS.Vulkan > Windows.Direct3D12 > Windows.Direct3D11.
          --tests defaults to the tests/ dir of the enclosing Stride checkout (golds in its baselines/, renders in its local/).
        """;

    // Promotion priority: a render matching one already accepted from an earlier entry is skipped,
    // so the first API/platform to render an image owns the canonical gold. An unknown/future
    // Platform.API not listed here ranks last (see Rank) and is ordered deterministically by name,
    // so it still promotes/dedups correctly — it just never outranks a known API.
    // The Lavapipe lanes come first: they render with the same rasterizer, so they share golds most often, and
    // their output changes only with the pinned Lavapipe package, while the Apple GPU lanes change with the runner.
    private static readonly string[] PlatformApiPriority =
    [
        "Windows.Vulkan", "Linux.Vulkan", "Android.Vulkan",
        "macOS.Vulkan", "iOS.Vulkan",
        "Windows.Direct3D12",
        "Windows.Direct3D11",   // slated for removal — kept lowest so nothing falls back to it
    ];

    private sealed record Render(string Suite, string PlatformApi, string Device, string Name, string SrcPath);

    public static int Run(string[] args, Func<string, string?> findStrideRoot)
    {
        var mode = args.Length > 0 ? args[0] : "";       // "promote" | "regen" | "dedup"
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine(Usage);
            return 0;
        }
        string? source = GetArg(args, "--source");
        string? testsArg = GetArg(args, "--tests");
        bool dryRun = args.Contains("--dry-run");
        bool addVariants = args.Contains("--add-variants");
        string? outPath = GetArg(args, "--out");
        if (addVariants && mode != "promote")
        {
            Console.Error.WriteLine($"{mode}: --add-variants is an option of promote");
            return 2;
        }

        var testsRoot = GoldFiles.FindTestsRoot(testsArg, findStrideRoot, out var testsError);
        if (testsRoot is null)
        {
            Console.Error.WriteLine($"{mode}: {testsError}");
            return 2;
        }
        var testsDir = Path.Combine(testsRoot, "baselines");

        // --source as a CI run reference (a real directory always wins): a bare run id, "repo:id"
        // (repo = owner → owner/stride, or owner/name), or a full Actions run URL. Downloads that
        // run's gold-images artifact (else its test-artifacts-*) via gh and uses it as the source tree.
        if (!string.IsNullOrEmpty(source) && !Directory.Exists(source) && TryParseCiSource(source!, out var runId, out var ciRepo))
        {
            var resolved = DownloadCiArtifact(runId, ciRepo, out var dlErr);
            if (resolved is null)
            {
                Console.Error.WriteLine($"{mode}: {dlErr}");
                return 2;
            }
            source = resolved;
        }

        // promote and regen default --source to tests/local (the just-generated renders) — same as the UI's
        // "Local" source. dedup with no --source means repo-wide.
        if (mode != "dedup" && string.IsNullOrEmpty(source))
            source = Path.Combine(testsRoot, "local");

        bool hasSource = !string.IsNullOrEmpty(source);
        if (hasSource && !Directory.Exists(source))
        {
            Console.Error.WriteLine(mode != "dedup"
                ? $"{mode}: no images to promote ('{source}' not found) — run tests first, or pass --source <dir>"
                : $"{mode}: --source '{source}' does not exist");
            return 2;
        }

        var summary = new Summary();

        if (mode == "promote")
            RunPromote(testsDir, CollectRenders(source!), dryRun, addVariants, summary);

        if (mode == "regen")
            RunRegen(testsDir, CollectRenders(source!), dryRun, summary);

        if (mode == "dedup")
        {
            // Scope to the suites present in --source if given (at its top or one artifact dir down), else every
            // suite under tests/.
            var suites = hasSource
                ? Directory.GetDirectories(source!).SelectMany(d => Directory.GetDirectories(d).Prepend(d))
                    .Select(d => Path.GetFileName(d)!).Where(s => Directory.Exists(Path.Combine(testsDir, s)))
                : EnumerateSuites(testsDir);
            DedupExistingGold(testsDir, suites, dryRun, summary);
        }

        Print(summary, dryRun);
        WriteSummary(outPath, summary);
        return 0;
    }

    // The generated renders: <source>/[<artifact>/]<Suite>/<Platform.API>/<Device>/<name>.png
    private static List<Render> CollectRenders(string source)
    {
        var renders = new List<Render>();
        foreach (var png in Directory.EnumerateFiles(source, "*.png", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, png).Replace('\\', '/').Split('/');
            if (rel.Length != 4 && !(rel.Length == 5 && rel[0].StartsWith("test-artifacts-", StringComparison.Ordinal)))
            {
                Console.WriteLine($"  skip (unexpected depth {rel.Length}): {Path.GetRelativePath(source, png)}");
                continue;
            }
            renders.Add(new Render(rel[^4], rel[^3], rel[^2], rel[^1], png));
        }
        return renders;
    }

    private static void RunPromote(string testsDir, List<Render> renders, bool dryRun, bool addVariants, Summary summary)
    {
        // Highest-priority platform/API first so it owns the canonical gold; ties ordered
        // deterministically so a dry-run and the real run agree.
        renders.Sort((a, b) =>
        {
            int ra = Rank(a.PlatformApi), rb = Rank(b.PlatformApi);
            if (ra != rb) return ra.CompareTo(rb);
            var byBucket = string.CompareOrdinal($"{a.Suite}/{a.PlatformApi}/{a.Device}/{a.Name}",
                                                 $"{b.Suite}/{b.PlatformApi}/{b.Device}/{b.Name}");
            return byBucket != 0 ? byBucket : string.CompareOrdinal(a.SrcPath, b.SrcPath);
        });

        // golds[suite|name][<Platform.API>/<Device>] = (priority rank, pixel sources) for the golds that
        // currently cover that bucket (the image and its variants) — seeded from existing gold, updated as
        // we promote. A render is "covered" (skip) ONLY by a strictly higher-priority bucket: those are
        // processed earlier and so are final for the rest of the pass, whereas a lower/equal bucket could
        // still be re-promoted to something else and invalidate the skip. Redundancy against a lower bucket
        // is the dedup pass's job, not promote's. Source paths (not dest) are stored so a --dry-run matches
        // the real run.
        var golds = new Dictionary<string, Dictionary<string, (int rank, List<string> srcs)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var suite in renders.Select(r => r.Suite).Distinct())
            SeedExistingGold(testsDir, suite, golds);

        foreach (var r in renders)
        {
            var key = $"{r.Suite}|{r.Name}";
            var buckets = golds.TryGetValue(key, out var b) ? b : golds[key] = new(StringComparer.OrdinalIgnoreCase);
            var bucketKey = $"{r.PlatformApi}/{r.Device}";
            var rank = Rank(r.PlatformApi);
            var thresholds = ResolveThresholds(testsDir, r.Suite, r.PlatformApi, r.Device, r.Name);
            var destDir = Path.Combine(testsDir, r.Suite, r.PlatformApi, r.Device);
            var label = $"{r.Suite}/{r.PlatformApi}/{r.Device}/{r.Name}";
            var bucketGolds = GoldVariant.InBucket(destDir, r.Name);

            if (bucketGolds.Count > 0)
            {
                // Exact bucket has gold: keep it if one of its golds still matches, else update it.
                if (bucketGolds.Any(g => ImageDiff.Matches(r.SrcPath, g, thresholds, out _)))
                {
                    summary.Unchanged.Add(label);
                    continue;
                }

                var asVariant = addVariants && GoldVariant.IsCpuRasterizer(r.Device);
                var target = asVariant ? VariantTarget(r, bucketGolds) : Path.Combine(destDir, r.Name);
                if (!asVariant)
                    RemoveGolds(bucketGolds.Where(g => g != target), dryRun);
                Promote(r, destDir, target, dryRun);
                var isNewVariant = !bucketGolds.Contains(target);
                var srcs = asVariant ? bucketGolds.Where(g => g != target).Append(r.SrcPath).ToList() : new List<string> { r.SrcPath };
                buckets[bucketKey] = (rank, srcs);
                if (asVariant && isNewVariant)
                    summary.AddedVariant.Add($"{label} -> {Path.GetFileName(target)}");
                else
                    summary.Changed.Add(target == Path.Combine(destDir, r.Name) ? label : $"{label} ({Path.GetFileName(target)})");
            }
            else if (buckets.Values.Any(c => c.rank < rank && c.srcs.Any(src => ImageDiff.Matches(r.SrcPath, src, thresholds, out var comp) && comp)))
            {
                // A strictly higher-priority bucket already matches — the runtime fallback covers it.
                summary.CoveredByFallback.Add(label);
            }
            else
            {
                Promote(r, destDir, Path.Combine(destDir, r.Name), dryRun);
                buckets[bucketKey] = (rank, new List<string> { r.SrcPath });
                summary.Promoted.Add(label);
            }
        }
    }

    // In each bucket that rendered an image, its golds are set aside and the render is promoted as into an empty bucket.
    // A new gold whose pixels equal an old gold of the image then takes that old file (and, at the same path, its
    // .metadata.json too), so git sees no change and LFS stores no new object.
    private static void RunRegen(string testsDir, List<Render> renders, bool dryRun, Summary summary)
    {
        var buckets = renders
            .GroupBy(r => Path.Combine(testsDir, r.Suite, r.PlatformApi, r.Device), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Dir: g.Key, Suite: g.First().Suite, Names: g.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .ToList();

        // Every old gold of each rendered image, in all buckets: a new gold can reuse any of them.
        var oldGolds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var suite in buckets.Select(b => b.Suite).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var byName = new Dictionary<string, List<(string platApi, string device, string path)>>(StringComparer.OrdinalIgnoreCase);
            CollectGold(testsDir, suite, byName);
            foreach (var (name, golds) in byName)
                oldGolds[$"{suite}|{name}"] = golds.Select(g => g.path).ToList();
        }

        var aside = Directory.CreateTempSubdirectory("stride-compare-gold-regen-").FullName;
        var setAside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string OldFile(string gold) => setAside.TryGetValue(gold, out var file) ? file : gold;
        try
        {
            foreach (var (dir, _, names) in buckets)
                foreach (var gold in names.SelectMany(name => GoldVariant.InBucket(dir, name)))
                {
                    setAside[gold] = Path.Combine(aside, Path.GetRelativePath(testsDir, gold));
                    MoveGold(gold, setAside[gold]);
                }

            RunPromote(testsDir, renders, dryRun: false, addVariants: false, new Summary());

            // A bucket with variants keeps all its golds when the render equals one of them: the image did not change,
            // and the run rendered it on one CPU only, so it cannot renew the variants of the other CPUs.
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in renders)
            {
                var dir = Path.Combine(testsDir, r.Suite, r.PlatformApi, r.Device);
                var olds = setAside.Where(g => string.Equals(Path.GetDirectoryName(g.Key), dir, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(GoldVariant.BaseName(Path.GetFileName(g.Key)), r.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (olds.Count < 2 || !olds.Any(o => ImageDiff.MaxDifference(r.SrcPath, o.Value) == 0))
                    continue;
                GoldFiles.Remove(GoldVariant.InBucket(dir, r.Name));
                foreach (var (gold, file) in olds)
                {
                    MoveGold(file, gold);
                    setAside.Remove(gold);
                    kept.Add(gold);
                }
            }

            var written = new List<string>();
            foreach (var (dir, suite, names) in buckets)
            {
                foreach (var name in names)
                {
                    var olds = oldGolds.GetValueOrDefault($"{suite}|{name}") ?? [];
                    var news = GoldVariant.InBucket(dir, name);
                    written.AddRange(news.Where(gold => !kept.Contains(gold)));
                    foreach (var gold in news)
                    {
                        var label = Label(testsDir, gold);
                        if (kept.Contains(gold))
                            summary.Unchanged.Add(label);
                        else if (setAside.TryGetValue(gold, out var old))
                        {
                            var diff = ImageDiff.MaxDifference(gold, old);
                            if (diff == 0)
                            {
                                CopyGold(old, gold);
                                summary.Unchanged.Add(label);
                            }
                            else
                                summary.Changed.Add(diff is { } d ? $"{label} (max diff {d})" : $"{label} (other size)");
                        }
                        else if (olds.FirstOrDefault(o => ImageDiff.MaxDifference(gold, OldFile(o)) == 0) is { } same)
                        {
                            File.Copy(OldFile(same), gold, overwrite: true);
                            summary.Moved.Add($"{label} (as {Label(testsDir, same)})");
                        }
                        else
                            summary.Promoted.Add(label);
                    }
                    foreach (var o in olds.Where(o => setAside.ContainsKey(o) && string.Equals(Path.GetDirectoryName(o), dir, StringComparison.OrdinalIgnoreCase) && !news.Contains(o, StringComparer.OrdinalIgnoreCase)))
                        (GoldVariant.Index(Path.GetFileName(o)) > 1 ? summary.RemovedVariant : summary.Removed).Add(Label(testsDir, o));
                }
                if (Directory.Exists(dir))
                    summary.NotRendered.AddRange(Directory.GetFiles(dir, "*.png").Where(png => !names.Contains(GoldVariant.BaseName(Path.GetFileName(png))))
                        .Select(png => Label(testsDir, png)));
            }

            if (dryRun)
            {
                GoldFiles.Remove(written);
                foreach (var (gold, file) in setAside)
                    MoveGold(file, gold);
            }
        }
        catch
        {
            Console.Error.WriteLine($"regen: failed; the old golds it set aside are in {aside}");
            throw;
        }
        Directory.Delete(aside, recursive: true);
    }

    private static string Label(string testsDir, string path) => Path.GetRelativePath(testsDir, path).Replace('\\', '/');

    // Moves a gold with its .metadata.json.
    private static void MoveGold(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: true);
        var meta = Path.ChangeExtension(from, ".metadata.json");
        if (File.Exists(meta))
            File.Move(meta, Path.ChangeExtension(to, ".metadata.json"), overwrite: true);
    }

    // Copies a gold over another, with its .metadata.json when it has one.
    private static void CopyGold(string from, string to)
    {
        File.Copy(from, to, overwrite: true);
        var meta = Path.ChangeExtension(from, ".metadata.json");
        if (File.Exists(meta))
            File.Copy(meta, Path.ChangeExtension(to, ".metadata.json"), overwrite: true);
    }

    private static string VariantTarget(Render r, List<string> bucketGolds) => GoldFiles.VariantTarget(r.SrcPath, r.Name, bucketGolds);

    private static void RemoveGolds(IEnumerable<string> paths, bool dryRun)
    {
        if (!dryRun) GoldFiles.Remove(paths);
    }

    // Per image, keep the highest-priority bucket and remove any lower-priority bucket whose golds all match
    // kept ones (within the removed bucket's thresholds — the runtime fallback then covers it). Within a
    // bucket, a variant that matches an earlier gold of the bucket is removed too. A bucket is removed whole
    // or kept whole: the runtime only falls back to other buckets when its own has no gold left.
    private static void DedupExistingGold(string testsDir, IEnumerable<string> suites, bool dryRun, Summary summary)
    {
        foreach (var suite in suites.Distinct())
        {
            var byName = new Dictionary<string, List<(string platApi, string device, string path)>>(StringComparer.OrdinalIgnoreCase);
            CollectGold(testsDir, suite, byName);
            foreach (var (name, golds) in byName)
            {
                var kept = new List<string>();
                var bucketsInOrder = golds
                    .GroupBy(g => (g.platApi, g.device))
                    .OrderBy(g => Rank(g.Key.platApi)).ThenBy(g => g.Key.platApi, StringComparer.Ordinal).ThenBy(g => g.Key.device, StringComparer.Ordinal);
                foreach (var bucket in bucketsInOrder)
                {
                    var thresholds = ResolveThresholds(testsDir, suite, bucket.Key.platApi, bucket.Key.device, name);
                    bool Matches(string a, string b) => ImageDiff.Matches(a, b, thresholds, out var comp) && comp;
                    void Remove(string path)
                    {
                        RemoveGolds([path], dryRun);
                        summary.RemovedRedundant.Add($"{suite}/{bucket.Key.platApi}/{bucket.Key.device}/{Path.GetFileName(path)}");
                    }

                    var unique = new List<string>();
                    foreach (var path in bucket.Select(g => g.path).OrderBy(p => GoldVariant.Index(Path.GetFileName(p))))
                    {
                        if (unique.Any(u => Matches(path, u))) Remove(path);
                        else unique.Add(path);
                    }

                    if (kept.Count > 0 && unique.All(path => kept.Any(k => Matches(path, k))))
                        unique.ForEach(Remove);
                    else
                        kept.AddRange(unique);
                }
            }
        }
    }

    internal static AllowBucket[] ResolveThresholds(string testsDir, string suite, string platformApi, string device, string name)
    {
        var rules = ImageThreshold.LoadRules(Path.Combine(testsDir, suite));
        int dot = platformApi.IndexOf('.');
        var platform = dot >= 0 ? platformApi[..dot] : platformApi;
        var api = dot >= 0 ? platformApi[(dot + 1)..] : null;
        return ImageThreshold.Resolve(rules, name, platform, api, device);
    }

    private static void Promote(Render r, string destDir, string destFile, bool dryRun)
    {
        if (dryRun) return;
        Directory.CreateDirectory(destDir);
        File.Copy(r.SrcPath, destFile, overwrite: true);
        var srcMeta = Path.ChangeExtension(r.SrcPath, ".metadata.json");
        if (File.Exists(srcMeta))
            File.Copy(srcMeta, Path.ChangeExtension(destFile, ".metadata.json"), overwrite: true);
    }

    private static void SeedExistingGold(string testsDir, string suite, Dictionary<string, Dictionary<string, (int rank, List<string> srcs)>> golds)
    {
        var byName = new Dictionary<string, List<(string platApi, string device, string path)>>(StringComparer.OrdinalIgnoreCase);
        CollectGold(testsDir, suite, byName);
        foreach (var (name, existing) in byName)
        {
            var key = $"{suite}|{name}";
            if (!golds.TryGetValue(key, out var buckets)) golds[key] = buckets = new(StringComparer.OrdinalIgnoreCase);
            foreach (var g in existing.GroupBy(g => $"{g.platApi}/{g.device}"))
                buckets[g.Key] = (Rank(g.First().platApi), g.Select(x => x.path).ToList());
        }
    }

    // Existing gold layout: tests/baselines/<Suite>/<Platform.API>/<Device>/<name>.png, keyed by
    // image name; a bucket's variants (<name>.variantN.png) go under the same name.
    private static void CollectGold(string testsDir, string suite, Dictionary<string, List<(string platApi, string device, string path)>> byName)
    {
        var suiteDir = Path.Combine(testsDir, suite);
        if (!Directory.Exists(suiteDir)) return;
        foreach (var platDir in Directory.GetDirectories(suiteDir))
        {
            var platApi = Path.GetFileName(platDir);
            foreach (var devDir in Directory.GetDirectories(platDir))
            {
                var device = Path.GetFileName(devDir);
                foreach (var png in Directory.GetFiles(devDir, "*.png"))
                {
                    var name = GoldVariant.BaseName(Path.GetFileName(png));
                    if (!byName.TryGetValue(name, out var list)) byName[name] = list = [];
                    list.Add((platApi, device, png));
                }
            }
        }
    }

    // Suite == the top-level assembly-named dir under tests/baselines/.
    private static IEnumerable<string> EnumerateSuites(string testsDir)
    {
        if (!Directory.Exists(testsDir)) yield break;
        foreach (var dir in Directory.GetDirectories(testsDir))
            yield return Path.GetFileName(dir);
    }

    private static int Rank(string platformApi)
    {
        int i = Array.IndexOf(PlatformApiPriority, platformApi);
        return i < 0 ? PlatformApiPriority.Length : i;
    }

    private static string? GetArg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // Recognise a --source that names a CI run rather than a directory: a full Actions URL, "repo:id"
    // (repo = owner or owner/name), or a bare run id. Returns false for plain paths.
    internal static bool TryParseCiSource(string source, out string runId, out string? repo)
    {
        runId = "";
        repo = null;
        var url = Regex.Match(source, @"github\.com/([^/]+/[^/]+)/actions/runs/(\d+)", RegexOptions.IgnoreCase);
        if (url.Success) { repo = url.Groups[1].Value; runId = url.Groups[2].Value; return true; }
        var repoId = Regex.Match(source, @"^([^:]+):(\d+)$");
        if (repoId.Success) { repo = repoId.Groups[1].Value; runId = repoId.Groups[2].Value; return true; }
        if (source.Length > 0 && source.All(char.IsDigit)) { runId = source; return true; }
        return false;
    }

    // Download a CI run's gold-images artifact, else its test-artifacts-* (via the shared CiArtifacts helper),
    // and return the tree root (<Suite>/<Platform.API>/<Device>/<name>.png, one artifact dir deeper for
    // test-artifacts-*). A bare repo ("owner") expands to
    // "owner/stride"; with no repo, resolve which of the checkout's github remotes owns the run.
    private static string? DownloadCiArtifact(string runId, string? repo, out string error)
    {
        error = "";
        repo = CiArtifacts.ResolveRepo(runId, repo);

        var dir = Path.Combine(Path.GetTempPath(), "stride-compare-gold", "ci", runId);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best-effort clean */ }
        Directory.CreateDirectory(dir);

        Console.WriteLine($"Downloading gold-images from run {runId}{(string.IsNullOrEmpty(repo) ? "" : $" ({repo})")} ...");
        if (CiArtifacts.Download(runId, repo, "gold-images", dir) is { } goldImagesError)
        {
            // Not a test-gold-gen run: take the renders the run's tests saved, one subdir per artifact.
            Console.WriteLine($"No gold-images ({goldImagesError}); downloading test-artifacts-* from run {runId} ...");
            if (CiArtifacts.DownloadMatching(runId, repo, "test-artifacts-*", dir) is { } dlError)
            {
                error = $"{dlError} — run {runId} has neither gold-images nor test-artifacts-*";
                return null;
            }
            if (!Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories).Any())
            {
                error = $"run {runId} test-artifacts-* hold no PNGs: every screenshot passed without a threshold rule's help";
                return null;
            }
            return dir;
        }

        // gh may nest the contents under <dir>/gold-images/; find where a png sits 4 levels deep and
        // treat that as the tree root.
        var png = Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories).FirstOrDefault();
        if (png is null) { error = $"run {runId} gold-images artifact contained no PNGs"; return null; }
        var rel = Path.GetRelativePath(dir, png).Replace('\\', '/').Split('/');
        var root = dir;
        for (int i = 0; i < rel.Length - 4; i++) root = Path.Combine(root, rel[i]);
        return root;
    }

    private static void Print(Summary s, bool dryRun)
    {
        var prefix = dryRun ? "[dry-run] " : "";
        void Section(string title, List<string> items)
        {
            if (items.Count == 0) return;
            Console.WriteLine($"{prefix}{title} ({items.Count}):");
            foreach (var i in items) Console.WriteLine($"  {i}");
        }
        Section("Promoted (new gold)", s.Promoted);
        Section("Updated (changed gold)", s.Changed);
        Section("Moved (same pixels as an old gold of another bucket or variant, whose file it takes)", s.Moved);
        Section("Added variant (render from another CPU)", s.AddedVariant);
        Section("Skipped — covered by fallback", s.CoveredByFallback);
        Section("Removed — redundant existing gold", s.RemovedRedundant);
        Section("Removed — the fallback covers it now, or a variant", s.Removed);
        Section("Removed variant — its image changed: a run on that CPU fails until promote --add-variants adds it again", s.RemovedVariant);
        Section("Kept — not rendered by the source (a test that did not run, or no longer exists)", s.NotRendered);
        Console.WriteLine($"{prefix}Summary: {s.Promoted.Count} new, {s.Changed.Count} changed, {s.Moved.Count} moved, {s.AddedVariant.Count} variants added, " +
            $"{s.CoveredByFallback.Count} covered, {s.RemovedRedundant.Count + s.Removed.Count} removed, {s.RemovedVariant.Count} variants removed, {s.NotRendered.Count} not rendered, {s.Unchanged.Count} unchanged.");
    }

    private static void WriteSummary(string? outPath, Summary s)
    {
        if (string.IsNullOrEmpty(outPath)) return;
        File.WriteAllText(outPath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class Summary
    {
        public List<string> Promoted { get; init; } = [];
        public List<string> Changed { get; init; } = [];
        public List<string> Moved { get; init; } = [];
        public List<string> AddedVariant { get; init; } = [];
        public List<string> CoveredByFallback { get; init; } = [];
        public List<string> RemovedRedundant { get; init; } = [];
        public List<string> Removed { get; init; } = [];
        public List<string> RemovedVariant { get; init; } = [];
        public List<string> NotRendered { get; init; } = [];
        public List<string> Unchanged { get; init; } = [];
    }
}
