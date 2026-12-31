// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Templates;

namespace Stride.Assets.Templates;

/// <summary>
/// A template package that a plugin of the project names as its <see cref="PackageKind.Templates"/> companion.
/// </summary>
/// <param name="Id">The id of the template package.</param>
/// <param name="Version">The version the plugin names.</param>
/// <param name="DeclaredBy">The name of the plugin's package.</param>
/// <param name="Note">What to tell the user about the choice of version (two plugins name different ones), or null.</param>
public sealed record ProjectTemplatePackage(string Id, PackageVersion Version, string DeclaredBy, string? Note);

/// <summary>
/// Whether a template package of the project can be used.
/// </summary>
/// <param name="Package">The package.</param>
/// <param name="Available">Whether it is in the store and suits this engine.</param>
/// <param name="Error">Why it is not available, for the user; null when it is.</param>
public sealed record ProjectTemplatePackageState(ProjectTemplatePackage Package, bool Available, string? Error);

/// <summary>
/// The template packages of an open project: the ones its plugins name, at the versions they name.
/// </summary>
public static class ProjectTemplatePackages
{
    /// <summary>
    /// The template packages that <paramref name="packages"/> name as companions: one per id, by id. When two of them name one
    /// id at different versions, the higher one is taken and the <see cref="ProjectTemplatePackage.Note"/> says so.
    /// </summary>
    /// <param name="packages">The packages of the session: the project's own and the ones it depends on.</param>
    public static IReadOnlyList<ProjectTemplatePackage> Declared(IEnumerable<Package> packages)
        => packages
            .SelectMany(package => package.CompanionPackages
                .Where(companion => companion.Kind == PackageKind.Templates && !string.IsNullOrEmpty(companion.Name) && companion.Version is not null)
                .Select(companion => new ProjectTemplatePackage(companion.Name, companion.Version!, package.Meta.Name, null)))
            .GroupBy(declared => declared.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var chosen = group.MaxBy(declared => declared.Version)!;
                var others = group.Where(declared => !declared.Version.Equals(chosen.Version)).ToList();
                return others.Count == 0 ? chosen : chosen with
                {
                    Note = $"{chosen.DeclaredBy} names {chosen.Id} {chosen.Version}, {string.Join(", ", others.Select(other => $"{other.DeclaredBy} names {other.Version}"))}: {chosen.Version} is used.",
                };
            })
            .OrderBy(declared => declared.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Fetches the packages that are not in the store at the version named. Nothing is asked: the project already loads the
    /// code of the plugins that name them. A package that cannot be found or used does not stop the others.
    /// </summary>
    /// <param name="declared">The packages (see <see cref="Declared"/>).</param>
    /// <param name="store">The package store.</param>
    /// <param name="installer">The checks and the install of a template package, over <paramref name="store"/>.</param>
    /// <param name="report">Receives the package being fetched, and null at the end. Not called when nothing is fetched.</param>
    /// <param name="cancellationToken">Stops the fetch.</param>
    /// <returns>One entry per package, in the order of <paramref name="declared"/>.</returns>
    public static async Task<IReadOnlyList<ProjectTemplatePackageState>> EnsureInStoreAsync(
        IReadOnlyList<ProjectTemplatePackage> declared, ITemplatePackageStore store, TemplatePackageInstaller installer,
        Action<TemplateDownload?> report, CancellationToken cancellationToken)
    {
        if (declared.Count == 0)
            return [];

        var installed = store.GetInstalled();
        var found = declared
            .Select(package => installed.FirstOrDefault(candidate => candidate.Id.Equals(package.Id, StringComparison.OrdinalIgnoreCase) && candidate.Version.Equals(package.Version)))
            .ToList();
        var missingCount = found.Count(candidate => candidate is null);
        var missingIndex = 0;
        var states = new List<ProjectTemplatePackageState>();
        try
        {
            foreach (var (package, candidate) in declared.Zip(found))
            {
                string? error;
                if (candidate is not null)
                {
                    error = installer.Refusal(candidate);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    report(new TemplateDownload(package.Id, 0, 0, ++missingIndex, missingCount));
                    error = await FetchAsync(package, installer, cancellationToken).ConfigureAwait(false);
                }
                states.Add(new ProjectTemplatePackageState(package, error is null, error));
            }
        }
        finally
        {
            if (missingIndex > 0)
                report(null);
        }
        return states;
    }

    // Returns why the package cannot be used, or null once it is in the store
    private static async Task<string?> FetchAsync(ProjectTemplatePackage package, TemplatePackageInstaller installer, CancellationToken cancellationToken)
    {
        TemplatePackageInfo? info = null;
        try
        {
            info = await installer.FindByIdAsync(package.Id, package.Version, cancellationToken).ConfigureAwait(false);
            if (installer.Refusal(info) is { } refusal)
                return refusal;
            await installer.AddAsync(info, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return e.Message;
        }
        finally
        {
            if (info is not null)
                TemplatePackageInstaller.Discard(info);
        }
    }
}
