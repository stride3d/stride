// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using Stride.Core;
using Stride.Core.Packages;
using Stride.Core.Presentation.ViewModels;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

public static class SelfUpdater
{
    public static readonly string? Version;

    /// <summary>
    /// <see cref="Version"/> without its build metadata (the commit after the '+'), for display.
    /// </summary>
    public static readonly string? DisplayVersion;

    static SelfUpdater()
    {
        var assembly = Assembly.GetEntryAssembly();
        var assemblyInformationalVersion = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        Version = assemblyInformationalVersion?.InformationalVersion;
        DisplayVersion = Version?.Split('+')[0];
    }

    /// <summary>Updates the tool; a launcher run from a build doesn't update itself.</summary>
    /// <param name="showDownload">See <see cref="ToolUpdater.RunAsync"/>.</param>
    internal static Task SelfUpdate(IViewModelServiceProvider services, NugetStore store, bool includePrerelease, Action<string?, string?, int> showDownload)
        => ToolMode.Current is { } tool ? Task.Run(() => ToolUpdater.RunAsync(services, store, tool, includePrerelease, showDownload)) : Task.CompletedTask;

    /// <summary>
    /// Whether the launcher at <paramref name="current"/> may update itself to <paramref name="candidate"/>: releases always;
    /// pre-releases of its own version when it is one (6.0.1-beta1 gets 6.0.1-beta2, then 6.0.1); other pre-releases only
    /// when the user opted in.
    /// </summary>
    internal static bool IsUpdateCandidate(PackageVersion candidate, PackageVersion current, bool includePrerelease)
    {
        if (includePrerelease || IsRelease(candidate))
            return true;
        return !IsRelease(current) && candidate.Version == current.Version;

        static bool IsRelease(PackageVersion version) => version.SpecialVersion.Length == 0;
    }

    /// <summary>The update candidates of the launcher at <paramref name="current"/> on the feeds, oldest first, with their rules.</summary>
    internal static async Task<(List<NugetPackage> Packages, List<UpdateLine> Rules)> FindUpdatesAsync(NugetStore store, PackageVersion current, bool includePrerelease, CancellationToken cancellationToken)
    {
        var productAttribute = typeof(SelfUpdater).Assembly.GetCustomAttribute<AssemblyProductAttribute>();
        var packageId = productAttribute!.Product;
        var packages = (await store.GetUpdates(new(packageId, current), true, true, cancellationToken))
            .Where(x => x.Version > current && IsUpdateCandidate(x.Version, current, includePrerelease))
            .OrderBy(x => x.Version)
            .ToList();
        return (packages, packages.Select(x => UpdateLine.Parse(x.Description)).ToList());
    }

    /// <summary>
    /// Chooses the update among <paramref name="candidates"/> (the rules of the update candidates, oldest first): the
    /// first checkpoint, otherwise the newest.
    /// </summary>
    /// <returns>The index of the chosen candidate, or null when there is none.</returns>
    internal static int? ChooseUpdate(IReadOnlyList<UpdateLine> candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Checkpoint)
                return i;
        }
        return candidates.Count > 0 ? candidates.Count - 1 : null;
    }
}
