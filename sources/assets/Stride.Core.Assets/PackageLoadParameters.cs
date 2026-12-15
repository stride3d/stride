// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Reflection;

namespace Stride.Core.Assets;

/// <summary>
/// Parameters used for loading a package.
/// </summary>
public sealed class PackageLoadParameters
{
    private static readonly PackageLoadParameters DefaultParameters = new();

    /// <summary>
    /// Gets the default parameters.
    /// </summary>
    /// <returns>PackageLoadParameters.</returns>
    public static PackageLoadParameters Default()
    {
        return DefaultParameters.Clone();
    }

    /// <summary>
    /// Indicates if the given value of <see cref="PackageUpgradeRequestedAnswer"/> should trigger an upgrade.
    /// </summary>
    /// <param name="answer">The value to evaluate.</param>
    /// <returns>True if it should trigger an upgrade, false otherwise.</returns>
    public static bool ShouldUpgrade(PackageUpgradeRequestedAnswer answer)
    {
        return answer is PackageUpgradeRequestedAnswer.Upgrade or PackageUpgradeRequestedAnswer.UpgradeAll
            or PackageUpgradeRequestedAnswer.UpgradeFromReferences or PackageUpgradeRequestedAnswer.UpgradeAllFromReferences;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PackageLoadParameters"/> class.
    /// </summary>
    public PackageLoadParameters()
    {
        LoadMissingDependencies = true;
        LoadAssemblyReferences = true;
        AutoCompileProjects = true;
        AutoLoadTemporaryAssets = true;
        ConvertUPathToAbsolute = true;
        BuildConfiguration = "Debug";
    }

    /// <summary>
    /// Gets or sets a value indicating whether [load missing dependencies].
    /// </summary>
    /// <value><c>true</c> if [load missing dependencies]; otherwise, <c>false</c>.</value>
    public bool LoadMissingDependencies { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether [load assembly references].
    /// </summary>
    /// <value><c>true</c> if [load assembly references]; otherwise, <c>false</c>.</value>
    public bool LoadAssemblyReferences { get; set; }

    /// <summary>
    /// Load the editor companion packages declared by session packages (<see cref="Package.CompanionPackages"/>). Only the editor sets this.
    /// </summary>
    public bool LoadEditorPackages { get; set; }

    /// <summary>
    /// The UI toolkit of the editor loading the session (Wpf or Avalonia), so the Editor companions written for another toolkit
    /// stay out. Null loads the toolkit-neutral Editor companions only.
    /// </summary>
    public string? EditorToolkit { get; set; }

    /// <summary>
    /// A check that each assembly of a package passes before it loads (the editor's plugin version check), or null to load
    /// them all. The session keeps the first one it is given (<see cref="PackageSession.AssemblyLoadCheck"/>) for later loads.
    /// </summary>
    [Experimental("STREXP002")]
    public IAssemblyLoadCheck? AssemblyLoadCheck { get; set; }

    /// <summary>
    /// Decides which <see cref="PackageKind.Editor"/> companions the session loads (the editor's switched-off plugins and safe
    /// mode), or null to load them all. The session keeps the first one it is given (<see cref="PackageSession.CompanionPackageFilter"/>)
    /// for later loads.
    /// </summary>
    [Experimental("STREXP002")]
    public ICompanionPackageFilter? CompanionPackageFilter { get; set; }

    /// <summary>
    /// Companion packages that the host adds to the session besides those its packages declare (the editor's extensions), or
    /// null for none. The session keeps the first one it is given (<see cref="PackageSession.CompanionPackageSource"/>) for
    /// later loads.
    /// </summary>
    [Experimental("STREXP002")]
    public ICompanionPackageSource? CompanionPackageSource { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to automatically compile projects that don't have their assembly generated.
    /// </summary>
    /// <value><c>true</c> if [automatic compile projects]; otherwise, <c>false</c>.</value>
    public bool AutoCompileProjects { get; set; }

    /// <summary>
    /// Gets or sets the build configuration used to <see cref="AutoCompileProjects"/>.
    /// </summary>
    /// <value>The build configuration.</value>
    public string BuildConfiguration { get; set; }

    /// <summary>
    /// Gets or sets the extra compile properties, used when <see cref="AutoCompileProjects"/> is true.
    /// </summary>
    /// <value>
    /// The extra compile parameters.
    /// </value>
    public Dictionary<string, string> ExtraCompileProperties { get; set; }

    /// <summary>
    /// Gets or sets the asset files to load, if you want to not rely on the default <see cref="Package.ListAssetFiles"/>.
    /// </summary>
    /// <value>
    /// The load asset files.
    /// </value>
    public List<PackageLoadingAssetFile> AssetFiles { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to automatically load assets. Default is <c>true</c>
    /// </summary>
    /// <value><c>true</c> if [automatic load assets]; otherwise, <c>false</c>.</value>
    public bool AutoLoadTemporaryAssets { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to convert all <see cref="UPath"/> to absolute paths when loading. Default
    /// is <c>true</c>
    /// </summary>
    /// <value><c>true</c> if [convert u path to absolute]; otherwise, <c>false</c>.</value>
    public bool ConvertUPathToAbsolute { get; set; }

    /// <summary>
    /// Gets or sets the cancelation token.
    /// </summary>
    /// <value>The cancel token.</value>
    public CancellationToken? CancelToken { get; set; }

    /// <summary>
    /// Gets or sets the assembly container used to load assemblies referenced by the package. If null, will use the 
    /// <see cref="Stride.Core.Reflection.AssemblyContainer.Default"/>
    /// </summary>
    /// <value>The assembly container.</value>
    public AssemblyContainer AssemblyContainer { get; set; }

    /// <summary>
    /// Gets or sets the generate new asset ids.
    /// </summary>
    /// <value>The generate new asset ids.</value>
    /// <remarks>Only makes sense for <see cref="PackageSession.AddExistingProject(UFile, ILogger, PackageLoadParameters)"/>.</remarks>
    public bool GenerateNewAssetIds { get; set; }

    /// <summary>
    /// If <c>true</c>, unloadable objects will be removed, similar to <see cref="AssetClonerFlags.RemoveUnloadableObjects"/>.
    /// </summary>
    public bool RemoveUnloadableObjects { get; set; }

    /// <summary>
    /// Occurs when one or more package upgrades are required for a single package. Returning false will cancel upgrades on this package.
    /// </summary>
    public Func<Package, IList<PackageSession.PendingPackageUpgrade>, PackageUpgradeRequestedAnswer> PackageUpgradeRequested;

    /// <summary>
    /// Occurs once the upgrade of the session ended, when a step of a whole project failed, with the reports of the projects
    /// that failed: the answer holds for the upgrade of every project of the session. Without it, every file the upgrade changed
    /// is put back as it was. Not raised without a backup: the files are kept.
    /// </summary>
    public Func<IReadOnlyList<ProjectUpgradeReport>, PackageUpgradeFailedAnswer>? PackageUpgradeFailed { get; set; }

    /// <summary>
    /// Occurs before the upgrade changes anything, when the code steps of some projects can't run: no feed, nor the NuGet packages
    /// of this computer, has a build of their packages that their code binds with, or they can't be restored. With each project
    /// and why. Without it, their upgrade stops.
    /// </summary>
    public Func<IReadOnlyList<(UFile Project, UpgradeStop Reason)>, CodeStepsUnavailableAnswer>? CodeStepsUnavailable { get; set; }

    /// <summary>
    /// Occurs when an upgrade of a package is pending, and its project records an earlier upgrade that was kept unfinished (see
    /// <see cref="PackageUpgrader.UnfinishedMetadata"/>), with the steps it left (only their ID when the upgrader no longer declares
    /// them), and the backup folder that <see cref="UnfinishedUpgradeAnswer.Revert"/> puts the files back from, or <c>null</c>.
    /// Without it, the upgrade stays unfinished, and the package isn't upgraded.
    /// </summary>
    public Func<Package, IReadOnlyList<UpgradeStepInfo>, string?, UnfinishedUpgradeAnswer>? UnfinishedUpgradeFound { get; set; }

    /// <summary>
    /// Whether the steps that upgrades kept unfinished left run again (see <see cref="PackageUpgrader.RetrySteps"/>), without
    /// <see cref="UnfinishedUpgradeFound"/>, also in projects without an upgrade pending.
    /// </summary>
    public bool RetryUnfinishedUpgrades { get; set; }

    /// <summary>
    /// By the name of an upgrader (<see cref="PackageUpgraderAttribute.Name"/>), the version its upgrade of a project starts from
    /// when the project's references are above it (raised by hand, a NuGet update), over the version its upgrade record names (see
    /// <see cref="PackageUpgrader.UpgradeRecordItem"/>): e.g. a Stride 4.4 project, which has no record, updated to 4.5 packages.
    /// At or above the references, the steps up to them count as done by hand. An upgrader without an entry starts from its
    /// record, or from the references without a record.
    /// </summary>
    public IReadOnlyDictionary<string, string>? UpgradeFromVersions { get; set; }

    /// <summary>
    /// Whether a project whose upgrade completed records the version the upgrade moved it to (see <see cref="PackageUpgrader.UpgradeRecordItem"/>).
    /// </summary>
    /// <remarks>
    /// Off for projects that never keep a record, such as the samples of the Stride repository: the template preprocessor writes
    /// theirs. An upgrade that left steps unfinished still records them.
    /// </remarks>
    public bool RecordUpgradedVersions { get; set; } = true;

    /// <summary>
    /// Set by the in-place upgrade flow to tolerate transient NU1605 downgrades when restoring a solution from a
    /// mixed state. Off for normal loads (GameStudio, build), where a downgrade is a real error.
    /// </summary>
    public bool AllowUpgradeDowngradeRestore { get; set; }

    /// <summary>
    /// When set, an in-place upgrade snapshots each original file into a timestamped backup folder right before
    /// it overwrites it (copy-on-write — only modified files are copied), so the upgrade stays recoverable.
    /// Front-ends opt in (the asset compiler and GameStudio default it on); off for normal loads.
    /// </summary>
    public bool BackupBeforeUpgrade { get; set; }

    /// <summary>
    /// Occurs when an asset is about to be loaded, if false is returned the asset will be ignored and not loaded.
    /// </summary>
    public Func<PackageLoadingAssetFile, bool> TemporaryAssetFilter;

    /// <summary>
    /// Gets a boolean telling if MSBuild files should be evaluated when listing assets.
    /// </summary>
    public bool TemporaryAssetsInMsbuild { get; set; } = true;

    /// <summary>
    /// Load asset files whose asset type is not loaded as unloadable assets that keep their content.
    /// Only the editor sets this, so a build does not fail on a stray file.
    /// </summary>
    public bool LoadAssetsOfUnknownType { get; set; }

    /// <summary>
    /// Clones this instance.
    /// </summary>
    /// <returns>PackageLoadParameters.</returns>
    public PackageLoadParameters Clone()
    {
        return (PackageLoadParameters)MemberwiseClone();
    }
}
