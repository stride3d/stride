// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#pragma warning disable 436 // The type 'type' in 'assembly' conflicts with the imported type 'type2' in 'assembly' (due to StrideVersion being duplicated)
#pragma warning disable SA1402 // File may only contain a single class
#pragma warning disable SA1649 // File name must match first type name

using System.Reflection;
using Stride;

[assembly: AssemblyVersion(StrideVersion.AssemblyVersion)]
[assembly: AssemblyFileVersion(StrideVersion.PublicVersion)]

[assembly: AssemblyInformationalVersion(StrideVersion.AssemblyInformationalVersion)]

namespace Stride;

/// <summary>
/// Internal version used to identify Stride version.
/// </summary>
/// <remarks>
/// This file is the source of truth for the version: it is the committed value (not derived from git tags). The
/// generators (StrideVersionTasks.cs) read the editable inputs and overlay the version into a single generated copy,
/// SharedAssemblyInfo.Generated.cs, which the Stride SDK swaps in at build time (the suffix on package builds only,
/// with +g&lt;sha&gt;; dev builds use the -devN worktree suffix instead). Keep the shape of the input lines and of the
/// NuGetVersionSuffix/PublicVersion/BuildMetadata/CheckoutSuffix lines (name = "value";) so the regexes match. Its
/// <see cref="PublicVersion"/> is a sentinel (see below).
/// </remarks>
internal class StrideVersion
{
    // ── Editable inputs ──────────────────────────────────────────────────────────────────────────────────
    // The version is MajorMinor.Patch + NuGetVersionSuffix, which comes from Stage, or in a fork from the Distribution
    // fields. release.yml bumps Patch after every release (DistributionCounter in a fork), so the committed number has
    // never been released. By hand, bump Patch in each PR that adds a code or project upgrader, and edit the rest to
    // start a new major/minor cycle or to end its betas. (Patch is a string, not an int, only because a const string
    // can't concatenate an int.) Don't edit the derived consts below.

    /// <summary>
    /// Release line. The single source for major.minor; pins <see cref="AssemblyVersion"/>. Bump when starting a new
    /// major/minor cycle.
    /// </summary>
    public const string MajorMinor = "4.5";

    /// <summary>
    /// The patch within <see cref="MajorMinor"/>, so the version is MajorMinor.Patch. Bumped after every release
    /// (release.yml) and by each PR that adds a code or project upgrader: their gates compare only this number,
    /// so a new gate needs a new number. YAML asset upgraders use their own per-asset versions and don't need a bump.
    /// </summary>
    public const string Patch = "12";

    /// <summary>
    /// The prerelease stage: beta, with no number, or empty for a stable release (the number already moves at every
    /// release). Upgrader gates ignore it. A fork ignores it too: its own stage is <see cref="DistributionStage"/>.
    /// </summary>
    public const string Stage = "beta";

    // ── Fork inputs ──────────────────────────────────────────────────────────────────────────────────────
    // Empty in Stride itself, which never edits them, so a fork merges Stride's branch without conflicts on them.
    // A fork sets them to publish its own builds, as X.Y.Z-<Distribution>.<DistributionCounter>[.<DistributionStage>]
    // (4.5.11-mystudio.7.beta). See "Maintaining a fork" in docs/build/versioning.md.

    /// <summary>
    /// The name of a fork's builds (mystudio), empty in Stride itself: lowercase letters and digits, starting with a
    /// letter. Pick a name that says whose builds they are; it can't start with dev, nightly, alpha, beta, preview or rc,
    /// which name other kinds of builds.
    /// </summary>
    public const string Distribution = "";

    /// <summary>
    /// The release counter of a fork, empty when <see cref="Distribution"/> is: a number without leading zeros, starting at 1.
    /// release.yml bumps it after every release of the fork, in the place of Patch.
    /// </summary>
    /// <remarks>
    /// Versions sort by MajorMinor.Patch first, so the counter only has to rise within one Patch, and it could start again
    /// at 1 when a merge of Stride moves Patch. By default it keeps going instead: one number then names a release of the
    /// fork on its own, and can serve as the gate of the fork's own upgraders, as Patch does for Stride's.
    /// </remarks>
    public const string DistributionCounter = "";

    /// <summary>
    /// The stage of a fork's releases: beta (or alpha, preview, rc) for its prereleases, rtm or empty for its releases.
    /// Separate from <see cref="Stage"/>, so that Stride's betas starting or ending never change the fork's.
    /// </summary>
    public const string DistributionStage = "";

    // The content template version (samples) is not here: it lives in sources/templates/StrideSamplesVersion.props,
    // so a samples release rebuilds only Stride.Assets, not every assembly.

    // ── Derived / overlaid ───────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The prerelease suffix of the release builds: -beta or empty in Stride, -mystudio.7[.beta] in a fork. The generators
    /// compose the same and overlay it: -nightly.YYYYMMDD.N (-mystudio.7.nightly.YYYYMMDD.N) on a nightly build, the
    /// worktree suffix (-devN, -mystudio-devN) on a dev build, empty on CI.
    /// </summary>
    public const string NuGetVersionSuffix =
        Distribution != "" ? "-" + Distribution + "." + DistributionCounter + (DistributionStage != "" ? "." + DistributionStage : "")
        : Stage != "" ? "-" + Stage
        : "";

    /// <summary>
    /// The suffix that names this checkout in the version of its dev builds (-dev6), set by the dev overlay; empty
    /// elsewhere. A fork's dev builds put its <see cref="Distribution"/> before it (-mystudio-dev6).
    /// </summary>
    public const string CheckoutSuffix = "";

    /// <summary>The version: MajorMinor.Patch (the single readable value; the editable parts are above).</summary>
    public const string Version = MajorMinor + "." + Patch;

    /// <summary>
    /// The build version (used for display and as <see cref="AssemblyFileVersionAttribute"/> /
    /// <see cref="AssemblyInformationalVersionAttribute"/>). The generators overlay it with the real version. In this
    /// un-overlaid template it is a deliberately implausible sentinel — decoupled from <see cref="Version"/> so
    /// a build that skipped the overlay swap ships an obvious 4.4.65534 instead of a plausible-looking version.
    /// </summary>
    public const string PublicVersion = MajorMinor + ".65534";

    /// <summary>
    /// The assembly binding identity: pinned per major.minor (the patch must not churn it), so it is derived from
    /// <see cref="MajorMinor"/> rather than from the build version.
    /// </summary>
    public const string AssemblyVersion = MajorMinor + ".0.0";

    /// <summary>
    /// The NuGet package version.
    /// </summary>
    public const string NuGetVersion = PublicVersion + NuGetVersionSuffix;

    /// <summary>
    /// The build metadata, usually +g[git_hash] during package. Set by the release generator (Stride.GitVersion.targets).
    /// </summary>
    public const string BuildMetadata = "";

    /// <summary>
    /// The informational assembly version, containing -beta or +g[git_hash] during package.
    /// </summary>
    public const string AssemblyInformationalVersion = PublicVersion + NuGetVersionSuffix + BuildMetadata;
}

/// <summary>
/// Assembly signing information.
/// </summary>
internal partial class PublicKeys
{
    /// <summary>
    /// Assembly name suffix that contains signing information.
    /// </summary>
#if STRIDE_SIGNED
    public const string Default = ", PublicKey=0024000004800000940000000602000000240000525341310004000001000100f5ddb3ad5749f108242f29cfaa2205e4a6b87c7444314975dc0fbed53b7d638c17f9540763e7355be932481737cd97a4104aecda872c4805ed9473c70c239d8798b22aefc351bb2cc387eb4391f31c53aeb0452b89433562b06754af8e460384656cd388fb9bbfef348292f9fb4ee6d07b74a8490923079865a60238df259cd2";
#else
    public const string Default = "";
#endif
}
