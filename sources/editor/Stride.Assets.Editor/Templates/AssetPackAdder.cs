// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Translation;

namespace Stride.Assets.Editor.Templates;

/// <summary>
/// An asset pack that is not added to a package.
/// </summary>
/// <param name="Pack">The item template of the pack.</param>
/// <param name="Files">The full paths of the files of the project that the pack would replace.</param>
/// <param name="Error">Why the pack cannot be added when no file is in the way, for the user; else null.</param>
public sealed record RefusedAssetPack(ITemplateInfo Pack, IReadOnlyList<string> Files, string? Error = null);

/// <summary>
/// A file of an added pack that did not become an asset of the session.
/// </summary>
/// <param name="Path">The full path of the file, which stays on the disk.</param>
/// <param name="Error">The reason, for the user.</param>
public sealed record AssetFileError(string Path, string Error);

/// <summary>
/// An asset pack added to a package.
/// </summary>
/// <param name="Pack">The item template of the pack.</param>
/// <param name="Assets">The assets added to the session.</param>
/// <param name="Errors">The asset files that did not become assets.</param>
public sealed record AddedAssetPack(ITemplateInfo Pack, IReadOnlyList<AssetViewModel> Assets, IReadOnlyList<AssetFileError> Errors);

/// <summary>
/// What <see cref="AssetPackAdder.AddAsync"/> did.
/// </summary>
/// <param name="Added">The packs added.</param>
/// <param name="Refused">The packs refused since the plan: the files of the project have changed, or cannot be written.</param>
/// <param name="StoppedBy">The required package that could not be added to the project, so that no pack was; null when none failed.</param>
public sealed record AssetPackAddResult(IReadOnlyList<AddedAssetPack> Added, IReadOnlyList<RefusedAssetPack> Refused, AssetPackRequirement? StoppedBy);

/// <summary>
/// The packs to add to a package, in temporary folders: nothing in the project has changed yet. Disposing it deletes these folders.
/// </summary>
/// <param name="target">The package that gets the packs.</param>
/// <param name="ready">The packs that can be added.</param>
/// <param name="refused">The packs that cannot.</param>
/// <param name="requirementsToAdd">The packages that the ready packs require and the target does not have.</param>
public sealed class AssetPackAddPlan(PackageViewModel target, IReadOnlyList<StagedAssetPack> ready, IReadOnlyList<RefusedAssetPack> refused, IReadOnlyList<AssetPackRequirement> requirementsToAdd) : IDisposable
{
    /// <summary>The package that gets the packs.</summary>
    public PackageViewModel Target => target;

    /// <summary>The packs that can be added.</summary>
    public IReadOnlyList<StagedAssetPack> Ready => ready;

    /// <summary>The packs that cannot be added.</summary>
    public IReadOnlyList<RefusedAssetPack> Refused => refused;

    /// <summary>The packages that the ready packs require and the target does not have, one per id.</summary>
    public IReadOnlyList<AssetPackRequirement> RequirementsToAdd => requirementsToAdd;

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var pack in ready)
            pack.Dispose();
    }
}

/// <summary>
/// Adds asset packs to a package of an open session: every pack is made ready and checked first, then the packages they require
/// are added to the project, then their files are written and their assets join the session.
/// </summary>
/// <param name="session">The session.</param>
/// <param name="stage">Makes a pack ready for a project file: <see cref="OpenProjectAssetPacks.StageAsync"/>.</param>
public sealed class AssetPackAdder(SessionViewModel session, Func<ITemplateInfo, string, CancellationToken, Task<StagedAssetPack>> stage)
{
    private const int MaxAssetsShown = 10;

    /// <summary>
    /// Makes the packs ready and checks them against the package. Nothing in the project changes.
    /// </summary>
    /// <param name="target">The package that gets the packs. It has a project file.</param>
    /// <param name="packs">The item templates of the packs.</param>
    /// <param name="cancellationToken">Stops between two packs.</param>
    /// <exception cref="ArgumentException">The package has no project file.</exception>
    public async Task<AssetPackAddPlan> PlanAsync(PackageViewModel target, IReadOnlyList<ITemplateInfo> packs, CancellationToken cancellationToken = default)
    {
        if (target.Package.Container is not SolutionProject project)
            throw new ArgumentException($"[{target.Name}] has no project file.", nameof(target));

        var ready = new List<StagedAssetPack>();
        var refused = new List<RefusedAssetPack>();
        // The files of the packs before: of two packs that write the same file, the first one does
        var takenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var pack in packs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                StagedAssetPack staged;
                try
                {
                    staged = await stage(pack, project.FullPath.ToOSPath(), cancellationToken);
                }
                catch (InvalidOperationException e)
                {
                    refused.Add(new RefusedAssetPack(pack, [], e.Message));
                    continue;
                }

                if (staged.Requirements.FirstOrDefault(x => !PackageVersion.TryParse(x.Version, out _)) is { } oddRequirement)
                {
                    staged.Dispose();
                    refused.Add(new RefusedAssetPack(pack, [], string.Format(Tr._p("Message", "it requires {0} {1}, which is not a version."), oddRequirement.PackageId, oddRequirement.Version)));
                    continue;
                }

                var filesInTheWay = staged.Files.Where(x => takenFiles.Contains(x) || File.Exists(x)).ToList();
                if (filesInTheWay.Count > 0)
                {
                    staged.Dispose();
                    refused.Add(new RefusedAssetPack(pack, filesInTheWay));
                    continue;
                }
                if (DescribeAssetsInTheWay(target, staged) is { } conflict)
                {
                    staged.Dispose();
                    refused.Add(new RefusedAssetPack(pack, [], conflict));
                    continue;
                }
                takenFiles.UnionWith(staged.Files);
                ready.Add(staged);
            }
        }
        catch
        {
            ready.ForEach(x => x.Dispose());
            throw;
        }

        // Of the versions that the packs name for a package, the highest
        var requirements = ready.SelectMany(x => x.Requirements)
            .GroupBy(x => x.PackageId, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.MaxBy(requirement => new PackageVersion(requirement.Version))!)
            .Where(x => !HasPackage(target, x.PackageId))
            .ToList();
        return new AssetPackAddPlan(target, ready, refused, requirements);
    }

    /// <summary>
    /// Adds the packs of a plan. It cannot be undone.
    /// </summary>
    /// <param name="plan">The plan. It stays to the caller to dispose it.</param>
    public async Task<AssetPackAddResult> AddAsync(AssetPackAddPlan plan)
    {
        // First: the types of the packs' assets are in these packages
        foreach (var requirement in plan.RequirementsToAdd)
        {
            // It may have come with the one before
            if (HasPackage(plan.Target, requirement.PackageId))
                continue;
            // A failed restore leaves the reference in the project
            if (plan.Target.Package.Container.DirectDependencies.Any(x => string.Equals(x.Name, requirement.PackageId, StringComparison.OrdinalIgnoreCase)))
                await plan.Target.RestoreDependencies();
            else
                await plan.Target.AddDependency(new DependencyRange(requirement.PackageId, new PackageVersionRange(new PackageVersion(requirement.Version), true), DependencyType.Package));
            if (!HasPackage(plan.Target, requirement.PackageId))
                return new AssetPackAddResult([], [], requirement);
        }

        var added = new List<AddedAssetPack>();
        var refused = new List<RefusedAssetPack>();
        foreach (var pack in plan.Ready)
        {
            if (pack.GetExistingFiles() is { Count: > 0 } existingFiles)
            {
                refused.Add(new RefusedAssetPack(pack.Pack, existingFiles));
                continue;
            }
            if (DescribeAssetsInTheWay(plan.Target, pack) is { } conflict)
            {
                refused.Add(new RefusedAssetPack(pack.Pack, [], conflict));
                continue;
            }

            IReadOnlyList<string> files;
            try
            {
                files = pack.Commit();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                refused.Add(new RefusedAssetPack(pack.Pack, [], e.Message));
                continue;
            }

            var assetFiles = await session.AddAssetFilesAsync(files.Where(IsAssetFile).ToList());
            added.Add(new AddedAssetPack(pack.Pack,
                assetFiles.Select(x => x.Asset).OfType<AssetViewModel>().ToList(),
                assetFiles.Where(x => x.Asset is null).Select(x => new AssetFileError(x.Path, x.Error ?? string.Empty)).ToList()));
        }
        return new AssetPackAddResult(added, refused, null);
    }

    // Whether the package has the given one, itself or through another package, with its asset types loaded, or is that package.
    // A reference is not enough: the flattened dependencies are the restored ones
    private static bool HasPackage(PackageViewModel target, string packageId)
    {
        if (string.Equals(target.Package.Meta.Name, packageId, StringComparison.OrdinalIgnoreCase))
            return true;
        var dependency = target.Package.Container.FlattenedDependencies.FirstOrDefault(x => string.Equals(x.Name, packageId, StringComparison.OrdinalIgnoreCase));
        if (dependency is null)
            return false;

        // The names of the packages of the session, and of the ones that another package replaces
        var packages = target.Package.Session!.Packages;
        var names = packages.Select(x => x.Meta.Name)
            .Concat(packages.SelectMany(x => x.CompanionPackages).SelectMany(x => x.Replaces))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return dependency.Package is not { } package
            || package.CompanionPackages.All(x => x.Kind != PackageKind.Assets || x.Name is null || names.Contains(x.Name));
    }

    // The assets of the session that a pack brings too, by identifier, and the ones whose place it takes, saved or not; null for none
    private string? DescribeAssetsInTheWay(PackageViewModel target, StagedAssetPack pack)
    {
        // An asset is found by its path without the extension
        var places = pack.AssetIds.Keys.Select(x => Path.ChangeExtension(x, null)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assets = pack.AssetIds.Values.Select(session.GetAssetById).OfType<AssetViewModel>()
            .Concat(target.Assets.Where(x => places.Contains(Path.ChangeExtension(x.AssetItem.FullPath.ToOSPath(), null))))
            .Distinct()
            .Select(x => x.Url)
            .ToList();
        if (assets.Count == 0)
            return null;
        var names = string.Join(", ", assets.Take(MaxAssetsShown));
        return assets.Count > MaxAssetsShown
            ? string.Format(Tr._p("Message", "the project already has {0} and {1} more of its assets."), names, assets.Count - MaxAssetsShown)
            : string.Format(Tr._p("Message", "the project already has {0}."), names);
    }

    // A pack can have other files next to its assets. An unknown extension of Stride is an asset to report
    private static bool IsAssetFile(string path)
    {
        var extension = Path.GetExtension(path);
        return AssetRegistry.IsAssetFileExtension(extension) || extension.StartsWith(".sd", StringComparison.OrdinalIgnoreCase);
    }
}
