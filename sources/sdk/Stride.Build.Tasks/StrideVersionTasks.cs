// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
//
// Build version generators, used by Stride.WorktreeVersion.targets and Stride.GitVersion.targets.
//
// The version is the committed value in SharedAssemblyInfo.cs (MajorMinor.Patch + the suffix its Stage or its
// Distribution fields give); it is bumped per release rather than derived from git tags. Both generators overlay that
// value into a generated copy; they differ only in their wrapper concerns:
//   ResolveStrideWorktreeVersion - dev and CI builds: MajorMinor.Patch without the release suffix (so the betas of
//                                  one version share one dev version), per-checkout ledger -> -devN (-<Distribution>-devN
//                                  in a fork), cached, no metadata.
//   StrideGitVersion             - release/package builds: release or nightly suffix + "+g<sha>" build metadata, no ledger.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// A version field of SharedAssemblyInfo.cs that is missing or breaks a rule: the build fails on it.
/// </summary>
public class StrideVersionException(string message) : Exception(message);

/// <summary>
/// The editable inputs of SharedAssemblyInfo.cs, checked, and the suffixes they give.
/// </summary>
public sealed class StrideVersionInputs
{
    // Words that name other kinds of builds: a distribution or a stage starting with one would be read as that kind
    // (PackageVersion.IsLocalBuild takes a label starting with dev, IsNightly one starting with nightly).
    private static readonly string[] ReservedDistributionWords = ["dev", "nightly", "alpha", "beta", "preview", "rc"];
    private static readonly string[] ReservedStageWords = ["dev", "nightly"];

    public string MajorMinor { get; private set; }
    public string Patch { get; private set; }
    public string Stage { get; private set; }
    public string Distribution { get; private set; }
    public string DistributionCounter { get; private set; }
    public string DistributionStage { get; private set; }

    /// <summary>The version number, MajorMinor.Patch.</summary>
    public string Version => MajorMinor + "." + Patch;

    /// <summary>The suffix of a release build: -beta or empty, -mystudio.7[.beta] in a fork. Keep in step with the NuGetVersionSuffix const.</summary>
    public string ReleaseSuffix
        => Distribution.Length != 0 ? DistributionPrefix + (DistributionStage.Length != 0 ? "." + DistributionStage : "")
            : Stage.Length != 0 ? "-" + Stage
            : "";

    /// <summary>The suffix of a nightly build, which takes the place of the stage: -nightly.D.N, -mystudio.7.nightly.D.N in a fork.</summary>
    public string NightlySuffix(string nightlyLabel)
        => Distribution.Length != 0 ? DistributionPrefix + "." + nightlyLabel : "-" + nightlyLabel;

    /// <summary>
    /// The suffix of a dev build of a checkout: its checkout suffix (-dev6), after the distribution in a fork (-mystudio-dev6),
    /// without the release counter or the stage, so that a fork's release changes no dev version. Empty for a clean build.
    /// </summary>
    public string DevSuffix(string checkoutSuffix)
        => checkoutSuffix.Length == 0 ? "" : Distribution.Length != 0 ? "-" + Distribution + checkoutSuffix : checkoutSuffix;

    private string DistributionPrefix => "-" + Distribution + "." + DistributionCounter;

    /// <summary>Reads the inputs from the text of SharedAssemblyInfo.cs, and checks them.</summary>
    /// <exception cref="StrideVersionException">A field is missing or breaks a rule.</exception>
    public static StrideVersionInputs Parse(string text, string sourceName)
    {
        var inputs = new StrideVersionInputs
        {
            MajorMinor = Field(text, "MajorMinor"),
            Patch = Field(text, "Patch"),
            Stage = Field(text, "Stage"),
            Distribution = Field(text, "Distribution"),
            DistributionCounter = Field(text, "DistributionCounter"),
            DistributionStage = Field(text, "DistributionStage"),
        };
        // Fail loudly rather than emit a malformed version (e.g. "." or "4.4.") that would ship a weird package or
        // compile a garbage const. Field returns null when a line's shape changed.
        if (inputs.MajorMinor is null || !Regex.IsMatch(inputs.MajorMinor, @"^[0-9]+\.[0-9]+$")
            || inputs.Patch is null || !Regex.IsMatch(inputs.Patch, @"^[0-9]+$"))
            throw new StrideVersionException("Could not parse a valid version from " + sourceName + " (MajorMinor='" + inputs.MajorMinor +
                "', Patch='" + inputs.Patch + "'). Check the 'MajorMinor = \"x.y\";' and 'Patch = \"n\";' lines.");
        foreach (var (name, value) in new[] { ("Stage", inputs.Stage), ("Distribution", inputs.Distribution), ("DistributionCounter", inputs.DistributionCounter), ("DistributionStage", inputs.DistributionStage) })
        {
            if (value is null)
                throw new StrideVersionException("Could not find the '" + name + " = \"...\";' line in " + sourceName + ".");
        }

        CheckWord(inputs.Stage, "Stage", ReservedStageWords, sourceName);
        CheckWord(inputs.Distribution, "Distribution", ReservedDistributionWords, sourceName);
        CheckWord(inputs.DistributionStage, "DistributionStage", ReservedStageWords, sourceName);
        if (inputs.Distribution.Length == 0)
        {
            if (inputs.DistributionCounter.Length != 0 || inputs.DistributionStage.Length != 0)
                throw new StrideVersionException("DistributionCounter and DistributionStage in " + sourceName + " are for a fork: set Distribution too, or leave them empty.");
        }
        else if (!Regex.IsMatch(inputs.DistributionCounter, "^[1-9][0-9]*$"))
        {
            throw new StrideVersionException("DistributionCounter in " + sourceName + " is '" + inputs.DistributionCounter +
                "': a fork (Distribution = \"" + inputs.Distribution + "\") needs its release counter, a number without leading zeros such as \"1\".");
        }
        return inputs;
    }

    // Empty, or lowercase letters and digits starting with a letter, and not starting with a reserved word
    private static void CheckWord(string value, string name, string[] reserved, string sourceName)
    {
        if (value.Length == 0)
            return;
        if (!Regex.IsMatch(value, "^[a-z][a-z0-9]*$"))
            throw new StrideVersionException(name + " in " + sourceName + " is '" + value + "': use lowercase letters and digits, starting with a letter.");
        foreach (var word in reserved)
        {
            if (value.StartsWith(word, StringComparison.Ordinal))
                throw new StrideVersionException(name + " in " + sourceName + " is '" + value + "': it can't start with '" + word + "', which names another kind of build.");
        }
    }

    // The value of a 'Name = "value";' line, or null without one. \b keeps Stage from matching DistributionStage.
    private static string Field(string data, string name)
    {
        var match = Regex.Match(data, @"\b" + name + " = \"([^\"]*)\";");
        return match.Success ? match.Groups[1].Value : null;
    }
}

// Shared version logic for both the dev and release generators.
internal static class StrideVersionUtil
{
    public static string Git(string workingDir, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psi))
        {
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception("git " + args + " exited with " + p.ExitCode);
            return output;
        }
    }

    // Overlay the version + suffix (+ optional build metadata) into a copy of the source version file. Rewrites
    // PublicVersion (the sentinel in the template -> the real version, read by the compiled consts) and
    // NuGetVersionSuffix (an expression in the template -> its value, read by the scripts and by the package producers).
    public static string Overlay(string source, string version, string suffix, string buildMetadata)
    {
        string patched = Replace(source, "const string PublicVersion = [^;]*;", "const string PublicVersion = \"" + version + "\";");
        patched = Replace(patched, "const string NuGetVersionSuffix =[^;]*;", "const string NuGetVersionSuffix = \"" + suffix + "\";");
        if (buildMetadata != null)
            patched = Replace(patched, "\\bBuildMetadata = \"[^\"]*\";", "BuildMetadata = \"" + buildMetadata + "\";");
        return patched;
    }

    // Sets the value of a 'Name = "value";' line
    public static string SetField(string source, string name, string value)
        => Replace(source, "\\b" + name + " = \"[^\"]*\";", name + " = \"" + value + "\";");

    private static string Replace(string source, string pattern, string replacement)
    {
        // A line that lost its shape would silently keep the template's value
        if (!Regex.IsMatch(source, pattern))
            throw new StrideVersionException("The version file has no line matching '" + pattern + "'.");
        return Regex.Replace(source, pattern, replacement.Replace("$", "$$"));
    }
}

// The per-project version generator: resolve this checkout's suffix and overlay the version into
// SharedAssemblyInfo.Generated.cs (the single file the Stride SDK swaps in). On dev builds the suffix comes from a
// per-machine ledger (-devN) so multiple checkouts on one machine stop clobbering each other in the shared nugetdev
// feed / global cache. On CI (and when StrideSkipWorktreeVersion is set) NoLedgerSuffix gives the clean, unsuffixed
// version with no ledger touch. A stamp file beside the generated one caches the result, so the per-project invocations
// don't each resolve it again.
public class ResolveStrideWorktreeVersion : Task
{
    [Required] public string StrideRoot { get; set; }

    // Explicit override (StrideWorktreeId property/env var); wins over the ledger when set.
    public string OverrideId { get; set; }

    // CI / StrideSkipWorktreeVersion: emit the overlay with an empty suffix and no ledger registration (but keep the
    // fast path, unlike an explicit OverrideId).
    public bool NoLedgerSuffix { get; set; }

    // Ledger location override (StrideWorktreeLedger property); defaults to LocalApplicationData/stride/worktree-ids.txt.
    public string LedgerPath { get; set; }

    [Required] public string SourceVersionFile { get; set; }
    [Required] public string GeneratedVersionFile { get; set; }

    // The suffix of this checkout's dev versions: -devN, -<Distribution>-devN in a fork; empty on CI.
    [Output] public string WorktreeSuffix { get; set; }

    // The suffix that names this checkout (-devN), the end of WorktreeSuffix: the same in Stride and in a fork, so that
    // a checkout switching between the two finds its own packages to prune.
    [Output] public string CheckoutSuffix { get; set; }
    [Output] public bool Generated { get; set; }

    public override bool Execute()
    {
        WorktreeSuffix = string.Empty;
        CheckoutSuffix = string.Empty;
        try
        {
            string root = NormalizePath(StrideRoot);
            string ledgerPath = !string.IsNullOrWhiteSpace(LedgerPath)
                ? LedgerPath
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "stride", "worktree-ids.txt");
            // Stamp = ledger mtime + source file hash, so a manual worktree-ID remap or any edit to
            // SharedAssemblyInfo.cs resolves the version again.
            string stamp = LedgerStamp(ledgerPath) + "|" + FileHash(SourceVersionFile);
            if (string.IsNullOrWhiteSpace(OverrideId) && TryFastPath(stamp))
                return true;
            Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath));

            for (int attempt = 0; attempt < 300; attempt++)
            {
                try
                {
                    // FileShare.None on a sibling lock file serializes the first-build race across MSBuild's
                    // parallel project nodes (cross-process, cross-platform).
                    using (new FileStream(ledgerPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        string token = !string.IsNullOrWhiteSpace(OverrideId)
                            ? OverrideId.Trim()
                            : NoLedgerSuffix
                                ? "(empty)"
                                : ResolveOrRegister(ledgerPath, root);

                        CheckoutSuffix = TokenToSuffix(token);
                        WorktreeSuffix = WriteGeneratedFile(CheckoutSuffix, stamp);
                    }
                    return true;
                }
                catch (IOException)
                {
                    Thread.Sleep(5);
                }
            }
            throw new IOException("Timed out acquiring the Stride worktree ledger lock at " + ledgerPath);
        }
        catch (StrideVersionException e)
        {
            Log.LogError(e.Message);
            return false;
        }
        catch (Exception e)
        {
            Log.LogWarning("Stride worktree version resolution skipped: " + e.Message);
            WorktreeSuffix = string.Empty;
            CheckoutSuffix = string.Empty;
            return true;
        }
    }

    private string ResolveOrRegister(string ledgerPath, string root)
    {
        var lines = File.Exists(ledgerPath)
            ? new List<string>(File.ReadAllLines(ledgerPath))
            : new List<string>();

        // Steady state: already registered — return the existing token, no pruning.
        foreach (string line in lines)
        {
            string token, dir;
            if (TryParseLine(line, out token, out dir)
                && NormalizePath(dir).Equals(root, PathComparison))
                return token;
        }

        // Not registered: drop entries whose folder is gone, then allocate the lowest free slot (1 -> "dev",
        // 2 -> "dev2", ...). So deleting dev2 while dev3 is taken frees dev2 for the next checkout, instead of
        // climbing to dev4 indefinitely. UNC entries (\\server\share\...) are kept regardless — a transient
        // network failure makes Directory.Exists return false, which would silently delete a valid entry.
        var kept = new List<string>(lines.Count);
        var liveDevNumbers = new HashSet<int>();
        foreach (string line in lines)
        {
            string token, dir;
            if (!TryParseLine(line, out token, out dir))
            {
                kept.Add(line);
                continue;
            }
            string normalizedDir = NormalizePath(dir);
            bool isUnc = normalizedDir.StartsWith("\\\\", StringComparison.Ordinal)
                      || normalizedDir.StartsWith("//", StringComparison.Ordinal);
            if (!isUnc && !Directory.Exists(normalizedDir))
            {
                Log.LogMessage(MessageImportance.High,
                    "Pruning stale Stride worktree ledger entry: '" + token + "' -> '" + dir + "'");
                continue;
            }
            kept.Add(line);
            // Slot occupancy: "dev" (and the legacy "(primary)") = slot 1, "devN" = slot N.
            // "(empty)" holds no slot — it's the explicit no-suffix opt-out.
            if (token.Equals("dev", StringComparison.OrdinalIgnoreCase)
                || token.Equals("(primary)", StringComparison.OrdinalIgnoreCase))
                liveDevNumbers.Add(1);
            else
            {
                Match m = Regex.Match(token, "^dev([0-9]+)$");
                if (m.Success)
                    liveDevNumbers.Add(int.Parse(m.Groups[1].Value));
            }
        }

        // Lowest free slot: 1 -> "dev", 2 -> "dev2", ... So the first checkout is "-dev".
        int n = 1;
        while (liveDevNumbers.Contains(n)) n++;
        string newToken = n == 1 ? "dev" : "dev" + n;

        if (kept.Count == 0)
            kept.Add("# Stride checkout version-suffix ledger. Tokens: dev (-dev), dev2, dev3, ...; '(empty)' = no suffix (clean build).");
        kept.Add(newToken + " = " + root);
        File.WriteAllLines(ledgerPath, kept);
        Log.LogMessage(MessageImportance.High,
            "Registered this checkout in the Stride worktree ledger as '" + newToken + "' (" + ledgerPath + ")");
        return newToken;
    }

    // Returns the suffix of the dev version: the checkout suffix, after the distribution in a fork.
    private string WriteGeneratedFile(string checkoutSuffix, string stamp)
    {
        string source = File.ReadAllText(SourceVersionFile);
        var inputs = StrideVersionInputs.Parse(source, SourceVersionFile);
        string suffix = inputs.DevSuffix(checkoutSuffix);

        // The release suffix (-beta, -mystudio.7.beta) is for release builds only: here the suffix is the dev one, as on
        // the producer side (Stride.NuGetVersion.props), so the const matches the package. The stage and the release
        // counter of a fork are blanked, so that changing them changes no dev build. Always emit the overlay (even when
        // it equals the committed version): the base file's PublicVersion is a sentinel, so leaving the base to compile
        // would ship it.
        string patched = StrideVersionUtil.Overlay(source, inputs.Version, suffix, null);
        foreach (var field in new[] { "Stage", "DistributionCounter", "DistributionStage" })
            patched = StrideVersionUtil.SetField(patched, field, "");
        patched = StrideVersionUtil.SetField(patched, "CheckoutSuffix", checkoutSuffix);
        if (!File.Exists(GeneratedVersionFile) || File.ReadAllText(GeneratedVersionFile) != patched)
            File.WriteAllText(GeneratedVersionFile, patched);
        // The stamp is kept out of the compiled file: the ledger changes when any checkout registers, and that must not
        // recompile every project of the others. TryFastPath reuses the result while the stamp and the generated file match.
        File.WriteAllText(StampFile, stamp + "|" + FileHash(GeneratedVersionFile) + "|" + checkoutSuffix + "|" + suffix);
        Generated = true;
        return suffix;
    }

    private string StampFile => Path.ChangeExtension(GeneratedVersionFile, ".stamp");

    // Hash of a whole file; "" if unreadable
    private static string FileHash(string path)
    {
        try
        {
            // FNV-1a: a change detector, not a signature. The task assembly ships alone, so it can only use what the
            // MSBuild host ships (no System.IO.Hashing).
            ulong hash = 14695981039346656037;
            foreach (var b in File.ReadAllBytes(path))
                hash = (hash ^ b) * 1099511628211;
            return hash.ToString("x16");
        }
        catch { return string.Empty; }
    }

    private bool TryFastPath(string stamp)
    {
        // Reuse the generated file when the stamp (ledger mtime, source file hash) is unchanged and the file is the one
        // written with it (a package build writes its own). The stamp file holds "stamp|fileHash|checkoutSuffix|worktreeSuffix".
        // Read outside the lock, while another project may be rewriting the files: missing or unreadable is a miss,
        // and Execute then resolves under the lock.
        string key;
        try
        {
            key = File.ReadAllText(StampFile).Trim();
        }
        catch (IOException)
        {
            return false;
        }
        string prefix = stamp + "|" + FileHash(GeneratedVersionFile) + "|";
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string[] suffixes = key.Substring(prefix.Length).Split('|');
        if (suffixes.Length != 2)
            return false;
        CheckoutSuffix = suffixes[0];
        WorktreeSuffix = suffixes[1];
        Generated = true;
        return true;
    }

    // Ledger mtime as a stamp component: changes when the file is remapped, so a manual edit to this checkout's
    // token re-triggers resolution instead of reusing a stale overlay.
    private static string LedgerStamp(string ledgerPath)
    {
        return File.Exists(ledgerPath) ? File.GetLastWriteTimeUtc(ledgerPath).Ticks.ToString() : "0";
    }

    // Windows file paths are case-insensitive; Linux is case-sensitive; macOS depends on the volume. On macOS the
    // FS reports paths in their stored casing either way, so Ordinal still matches the same checkout across builds —
    // and Ordinal correctly distinguishes truly-distinct case-sensitive checkouts on Linux (where OrdinalIgnoreCase
    // would falsely merge `/work/stride` and `/work/Stride` and silently clobber both).
    private static readonly StringComparison PathComparison =
        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string NormalizePath(string p)
        => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string TokenToSuffix(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return string.Empty;
        token = token.Trim();
        // Explicit opt-out: a clean build with no suffix (e.g. to reproduce a release).
        if (token.Equals("(empty)", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        // Legacy alias: ledgers written before "dev" became the default first-checkout token.
        if (token.Equals("(primary)", StringComparison.OrdinalIgnoreCase))
            return "-dev";
        return token[0] == '-' ? token : "-" + token;
    }

    private static bool TryParseLine(string line, out string token, out string dir)
    {
        token = null;
        dir = null;
        if (string.IsNullOrWhiteSpace(line))
            return false;
        string t = line.Trim();
        if (t[0] == '#')
            return false;
        int eq = t.IndexOf('=');
        if (eq <= 0)
            return false;
        token = t.Substring(0, eq).Trim();
        dir = t.Substring(eq + 1).Trim();
        return token.Length != 0 && dir.Length != 0;
    }
}

// Release/package builds: overlay the committed version + release suffix + "+g<sha>" build metadata into
// SharedAssemblyInfo.Generated.cs. No ledger; the only git use is reading HEAD's short sha for the build metadata.
public class StrideGitVersion : Task
{
    [Required] public string RootDirectory { get; set; }
    [Required] public string VersionFile { get; set; }
    [Required] public string GeneratedVersionFile { get; set; }

    // A nightly build replaces the stage with nightly.YYYYMMDD.N (MajorMinor.Patch unchanged): -nightly.YYYYMMDD.N, or
    // -mystudio.7.nightly.YYYYMMDD.N in a fork
    public string NightlyLabel { get; set; }

    [Output] public string NuGetVersion { get; set; }

    public override bool Execute()
    {
        try
        {
            VersionFile = VersionFile.Replace('\\', '/');
            GeneratedVersionFile = GeneratedVersionFile.Replace('\\', '/');
            string sourcePath = Path.Combine(RootDirectory, VersionFile);

            string source = File.ReadAllText(sourcePath);
            var inputs = StrideVersionInputs.Parse(source, sourcePath);
            string suffix = inputs.ReleaseSuffix;

            if (!string.IsNullOrEmpty(NightlyLabel))
            {
                if (!Regex.IsMatch(NightlyLabel, @"^nightly\.[0-9]{8}\.[0-9]+$"))
                    throw new Exception("NightlyLabel '" + NightlyLabel + "' is not of the form nightly.YYYYMMDD.N");
                suffix = inputs.NightlySuffix(NightlyLabel);
            }

            string sha = StrideVersionUtil.Git(RootDirectory, "rev-parse HEAD").Substring(0, 8);

            string patched = StrideVersionUtil.Overlay(source, inputs.Version, suffix, "+g" + sha);
            File.WriteAllText(Path.Combine(RootDirectory, GeneratedVersionFile), patched);

            NuGetVersion = inputs.Version + suffix;
            return true;
        }
        catch (Exception e)
        {
            Log.LogError("StrideGitVersion failed: " + e.Message);
            return false;
        }
    }
}
