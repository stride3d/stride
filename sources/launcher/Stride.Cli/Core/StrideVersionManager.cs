// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Diagnostics;
using System.Text.Json;
using NuGet.Common;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Packages;
using Stride.Core.Solutions;

namespace Stride.Cli.Core;

/// <summary>
///   Manages locally installed Stride versions through the shared NuGet store, so the CLI and the
///   launcher operate on the same set of installed versions.
/// </summary>
public sealed class StrideVersionManager
{
    // The package every Stride version is published under, which brings the engine: install and update resolve versions
    // from it, then add the other Game Studios the sources publish at that version (InstallCompanions).
    private const string MainPackageId = GameStudioEditors.WpfPackageId;

    private readonly NugetStore store = new(oldRootDirectory: null);

    /// <summary>Receives the messages of the package store and of its NuGet operations.</summary>
    public IPackagesLogger Logger
    {
        get => store.Logger;
        set => store.Logger = value;
    }

    /// <summary>Raised with the project file name when a NuGet restore starts (e.g. during version resolution).</summary>
    public event Action<string>? RestoreStarting;

    /// <summary>Raised when a restore announced via <see cref="RestoreStarting"/> has finished.</summary>
    public event Action? RestoreFinished;
    private readonly ManagedVersionStore managedVersions = new();

    /// <summary>
    ///   Lists the installed Stride versions, newest first: a version is installed when one of its Game Studios is,
    ///   and is listed once with all of them.
    /// </summary>
    public IReadOnlyList<StrideVersion> GetInstalled()
    {
        return store.GetPackagesInstalled(GameStudioEditors.All.Select(editor => editor.PackageId()))
            .GroupBy(package => package.Version)
            .OrderByDescending(group => group.Key)
            .Select(group => new StrideVersion(group.Key, GameStudioEditors.All
                .Where(editor => group.Any(package => GameStudioEditors.FromPackageId(package.Id) == editor))
                .ToList()))
            .ToList();
    }

    /// <summary>The Game Studios installed for <paramref name="version"/>, in <see cref="GameStudioEditors.All"/> order.</summary>
    public IReadOnlyList<GameStudioEditor> GetInstalledEditors(PackageVersion version)
        => GameStudioEditors.All
            .Where(editor => !string.IsNullOrEmpty(store.GetInstalledPath(editor.PackageId(), version)))
            .ToList();

    /// <summary>
    ///   Adds the nightly feed (<see cref="NugetStore.NightlyFeedUrl"/>) unless a source has it already, and returns
    ///   whether it was added. <paramref name="save"/> adds it to the user's NuGet.config, as the launcher's "Show
    ///   nightly builds" does: an install needs it, and so do the later restores of Game Studio and of the projects on
    ///   a nightly. Otherwise it is only listed, by this process.
    /// </summary>
    public bool AddNightlyFeed(bool save)
    {
        if (store.HasPackageSource(NugetStore.NightlyFeedUrl))
            return false;

        if (save)
            store.SetPackageSource(NugetStore.NightlyFeedName, NugetStore.NightlyFeedUrl, true);
        else
            store.AddSessionPackageSource(NugetStore.NightlyFeedName, NugetStore.NightlyFeedUrl);
        return true;
    }

    /// <summary>
    ///   Lists the Stride versions available from the package sources, newest first. Prereleases and nightly builds
    ///   are excluded unless <paramref name="includePrerelease"/> and <paramref name="includeNightly"/> are set, local
    ///   builds unless <paramref name="includeLocalBuilds"/> is, and custom builds unless <paramref name="tag"/> names
    ///   theirs, which then lists only them.
    /// </summary>
    public async Task<IReadOnlyList<PackageVersion>> GetAvailable(bool includePrerelease, bool includeNightly, bool includeLocalBuilds, string? tag, CancellationToken cancellationToken)
    {
        // A version on several sources is listed once
        return (await store.FindSourcePackagesById(MainPackageId, cancellationToken))
            .Select(package => package.Version)
            .Where(version => VersionRules.IsListed(version, includePrerelease, includeNightly, includeLocalBuilds, tag))
            .Distinct()
            .OrderByDescending(version => version)
            .ToList();
    }

    /// <summary>
    ///   Installs a Stride version and returns it. <paramref name="versionSpec"/> may be a full version,
    ///   a major.minor line (newest patch in that line), or null for the newest version. The newest/line
    ///   resolution prefers stable releases unless <paramref name="includePrerelease"/> or
    ///   <paramref name="includeNightly"/> is set or the line has none, and never takes a custom build unless <paramref name="tag"/> names
    ///   theirs, which then takes only them; an explicit version is always honored. Existing versions are left untouched,
    ///   except for the Game Studios they lack, which are added when the sources publish them at that version.
    /// </summary>
    public async Task<StrideVersion> Install(string? versionSpec, bool includePrerelease, bool includeNightly, string? tag, IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        var available = (await store.FindSourcePackagesById(MainPackageId, cancellationToken))
            .OrderByDescending(package => package.Version)
            .ToList();

        var target = Resolve(available, versionSpec, includePrerelease, includeNightly, tag)
            ?? throw new InvalidOperationException((versionSpec, tag) switch
            {
                (null or "", null) => "No Stride version is available from the package source.",
                (null or "", _) => $"No Stride build tagged '{tag}' is available.",
                (_, null) => $"No Stride version matching '{versionSpec}' is available.",
                _ => $"No Stride build tagged '{tag}' matching '{versionSpec}' is available.",
            });

        var installed = await InstallWithProgress(target, progress)
            ?? throw new InvalidOperationException($"Failed to install Stride {target.Version}.");
        await InstallCompanions(installed.Version, progress, cancellationToken);
        await InstallAssetCompiler(installed.Version, progress, cancellationToken);

        return ToStrideVersion(installed.Version);
    }

    /// <summary>
    ///   Installs <paramref name="version"/> from the packages in <paramref name="folder"/>, such as the packages of a CI run,
    ///   and returns it, with the packages of their own version (not <paramref name="version"/>) it installed from the
    ///   folder. The folder is a source of this install only: the NuGet.config is left as is. A package the folder has is
    ///   installed from it, not from another source with the same version (another build of that version in a dev feed).
    /// </summary>
    /// <remarks>
    ///   <para>
    ///     Every package of the folder at <paramref name="version"/> is installed, also those only games use (Stride.Audio):
    ///     their restores take a package at the exact version they ask for from the global packages folder.
    ///   </para>
    ///   <para>
    ///     A package of its own version (Stride.CrashReporter, the content templates) that is already installed, or that a
    ///     configured source publishes, is deleted from the folder first: it is taken from there, as for any install.
    ///   </para>
    /// </remarks>
    public async Task<(StrideVersion Version, IReadOnlyList<PackageName> OwnVersionPackages)> InstallFrom(string folder, PackageVersion version, IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        EnsureNotInstalled(version);

        var packages = LocalFolderUtility.GetPackagesV2(folder, NullLogger.Instance)
            .Select(package => (Name: new PackageName(package.Identity.Id, package.Identity.Version.ToPackageVersion()), package.Path))
            .ToList();
        var fromFolder = await KeepNewOwnVersionPackages(packages, version,
            name => !string.IsNullOrEmpty(store.GetInstalledPath(name.Id, name.Version)),
            async name => (await store.FindSourcePackagesById(name.Id, cancellationToken)).Any(package => package.Version == name.Version));

        store.AddSessionPackageSource($"Stride {version} from {folder}", folder, exclusive: true);
        var installed = await Install(version.ToString(), includePrerelease: false, includeNightly: false, tag: null, progress, cancellationToken);

        var others = packages.Where(package => package.Name.Version == version).ToList();
        for (var i = 0; i < others.Count; i++)
        {
            var (name, path) = others[i];
            progress?.Report(new InstallProgress(InstallStage.Installing, version.ToString(), name.Id, i + 1, others.Count));
            await store.AddPackageFile(folder, new PackageIdentity(name.Id, name.Version.ToNuGetVersion()), path, cancellationToken);
        }

        // Only those an installed package depends on: the asset packs, for one, are installed when used
        return (installed, fromFolder.Where(name => !string.IsNullOrEmpty(store.GetInstalledPath(name.Id, name.Version))).ToList());
    }

    /// <summary>
    ///   Deletes the files of the <paramref name="packages"/> of their own version (not <paramref name="version"/>) that are
    ///   installed or published, and returns the others: the packages of their own version only the folder has.
    /// </summary>
    internal static async Task<IReadOnlyList<PackageName>> KeepNewOwnVersionPackages(IEnumerable<(PackageName Name, string Path)> packages, PackageVersion version, Func<PackageName, bool> isInstalled, Func<PackageName, Task<bool>> isPublished)
    {
        var kept = new List<PackageName>();
        foreach (var (name, path) in packages)
        {
            if (name.Version == version)
                continue;

            if (isInstalled(name) || await isPublished(name))
                File.Delete(path);
            else
                kept.Add(name);
        }
        return kept;
    }

    /// <summary>
    ///   Throws when <paramref name="version"/> is installed: an install from a folder would keep its packages, which may be
    ///   another build of this version.
    /// </summary>
    public void EnsureNotInstalled(PackageVersion version)
    {
        if (GetInstalled().Any(installed => installed.Version == version))
            throw new InvalidOperationException($"Stride {version} is already installed. Run 'stride sdk uninstall {version}' first.");
    }

    // Installs the other Game Studios of a version whose main package is installed, as the launcher does: each one not
    // installed yet that the sources publish at exactly that version (VersionRules.CompanionBuild).
    private async Task InstallCompanions(PackageVersion version, IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        foreach (var editor in GameStudioEditors.All)
        {
            var packageId = editor.PackageId();
            if (packageId == MainPackageId || store.FindLocalPackage(packageId, version) is not null)
                continue;

            var published = await store.FindSourcePackagesById(packageId, cancellationToken);
            if (VersionRules.CompanionBuild(published, package => package.Version, version) is { } build
                && await InstallWithProgress(build, progress) is null)
                throw new InvalidOperationException($"Failed to install the {editor.DisplayName()} Game Studio of Stride {version}.");
        }
    }

    // Installs the asset compiler of a version, which upgrade and new run: a build-only package, which no Game Studio
    // depends on from 4.5.12. Before that, Game Studio's dependency already installed it.
    private async Task InstallAssetCompiler(PackageVersion version, IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        var packageId = AssetCompilerPackageId(version);
        if (store.FindLocalPackage(packageId, version) is not null)
            return;

        var published = await store.FindSourcePackagesById(packageId, cancellationToken);
        if (published.FirstOrDefault(package => package.Version == version) is { } build
            && await InstallWithProgress(build, progress) is null)
            throw new InvalidOperationException($"Failed to install the Asset Compiler of Stride {version}.");
    }

    // Installs a resolved package, forwarding NuGet's restore events as InstallProgress updates.
    private async Task<NugetLocalPackage?> InstallWithProgress(NugetServerPackage target, IProgress<InstallProgress>? progress)
    {
        if (progress is null)
            return await store.InstallPackage(target.Id, target.Version, target.TargetFrameworks, progress: null);

        var version = target.Version.ToString();
        var completed = 0;
        var total = 0;

        progress.Report(new InstallProgress(InstallStage.Downloading, version));

        void OnDownload(long downloaded)
            => progress.Report(new InstallProgress(InstallStage.Downloading, version, DownloadedBytes: downloaded));
        void OnStarting(int count) => total = count;
        void OnInstalled(object? sender, PackageOperationEventArgs e)
            => progress.Report(new InstallProgress(InstallStage.Installing, version, e.Name.Id, ++completed, total));
        void OnSettingUp(object? sender, PackageOperationEventArgs e)
            => progress.Report(new InstallProgress(InstallStage.SettingUp, version, e.Name.Id, completed, total));

        store.NugetDownloadProgress += OnDownload;
        store.NugetRestoreInstalling += OnStarting;
        store.NugetPackageInstalled += OnInstalled;
        store.NugetPackageSettingUp += OnSettingUp;
        try
        {
            return await store.InstallPackage(target.Id, target.Version, target.TargetFrameworks, progress: null);
        }
        finally
        {
            store.NugetDownloadProgress -= OnDownload;
            store.NugetRestoreInstalling -= OnStarting;
            store.NugetPackageInstalled -= OnInstalled;
            store.NugetPackageSettingUp -= OnSettingUp;
        }
    }

    /// <summary>
    ///   Uninstalls the given Stride version (each of its Game Studios) along with the dependencies they pulled in and the
    ///   other Stride packages of that version, except those another installed version still uses. Returns false if it was
    ///   not installed.
    /// </summary>
    /// <exception cref="VersionInUseException">A program runs from the packages to remove; nothing was removed.</exception>
    public Task<bool> Uninstall(string versionSpec, IProgress<InstallProgress>? progress = null)
        => Uninstall(new PackageVersion(versionSpec), progress);

    private async Task<bool> Uninstall(PackageVersion version, IProgress<InstallProgress>? progress)
    {
        var locals = GameStudioEditors.All
            .Select(editor => store.FindLocalPackage(editor.PackageId(), version))
            .OfType<NugetPackage>()
            .ToList();
        if (locals.Count == 0)
            return false;

        // Dependency closure of the version being removed, and its packages nothing installed depends on (see InstallFrom).
        var removing = new Dictionary<string, NugetLocalPackage>();
        foreach (var local in locals)
            CollectStrideDependencies(local, removing);
        foreach (var package in store.GetStridePackagesInstalled(version))
            removing.TryAdd($"{package.Id}/{package.Version}", package);

        // Dependencies still referenced by another installed version are kept.
        var stillReferenced = new Dictionary<string, NugetLocalPackage>();
        foreach (var main in store.GetPackagesInstalled(store.MainPackageIds))
        {
            if (locals.Any(local => main.Id == local.Id && main.Version.Equals(local.Version)))
                continue;
            CollectStrideDependencies(main, stillReferenced);
        }

        // The version itself plus its now-unused dependencies.
        var toRemove = new List<NugetPackage>(locals);
        foreach (var (key, dependency) in removing)
            if (!stillReferenced.ContainsKey(key) && !locals.Any(local => local.Id == dependency.Id && local.Version.Equals(dependency.Version)))
                toRemove.Add(dependency);

        // Before anything is deleted: on Windows the delete would stop halfway on locked files, elsewhere it would succeed
        // under the running program. Refused rather than closed: a Game Studio may have unsaved work.
        var installPaths = toRemove.Select(package => store.GetInstalledPath(package.Id, package.Version)).Where(path => !string.IsNullOrEmpty(path)).ToList();
        if (FindRunning(installPaths) is { Count: > 0 } running)
            throw new VersionInUseException(version, running);

        for (var i = 0; i < toRemove.Count; i++)
        {
            var package = toRemove[i];
            progress?.Report(new InstallProgress(InstallStage.Removing, version.ToString(), package.Id, i + 1, toRemove.Count));
            await store.UninstallPackage(package, progress: null);
            store.DeleteHttpCacheCopy(package.Id, package.Version);
        }

        GameStudioEditors.RemoveMacBundleWhenNoneInstalled(store, Console.WriteLine);
        return true;
    }

    // The programs running from installPaths, each with its count of processes; when there are none, Game Studio if one runs
    // there as a dotnet process.
    internal static List<string> FindRunning(IReadOnlyCollection<string> installPaths)
    {
        var processes = PackageProcesses.Find(installPaths);
        var running = processes.GroupBy(process => process.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{group.Key} ({group.Count()})")
            .ToList();
        processes.ForEach(process => process.Dispose());
        if (running.Count == 0 && PackageProcesses.IsEditorRunning(installPaths))
            running.Add("Game Studio");
        return running;
    }

    // Walks the Stride/Xenko dependency closure of a package into acc, keyed by id/version.
    private void CollectStrideDependencies(NugetPackage package, Dictionary<string, NugetLocalPackage> acc)
    {
        foreach (var dependency in package.Dependencies)
        {
            var prefix = dependency.Item1.Split('.', 2)[0];
            if (prefix is not "Stride" and not "Xenko")
                continue;

            // Resolve at the exact declared version only. A dependency version is a minimum (">= 4.4.0-beta1"),
            // so range resolution would match a co-installed higher version (e.g. beta2) and wrongly pull it into
            // this version's closure; Stride packages move in lockstep, so only the exact declared version belongs
            // here. If it isn't installed, skip it rather than substituting another version.
            var resolved = dependency.Item2.MinVersion is { } version
                ? store.FindLocalPackage(dependency.Item1, new PackageVersionRange(version))
                : null;
            if (resolved is null || !acc.TryAdd($"{resolved.Id}/{resolved.Version}", resolved))
                continue;

            CollectStrideDependencies(resolved, acc);
        }
    }

    /// <summary>
    ///   Updates installed lines to their newest patch: installs the newest patch with its Game Studios, records it as
    ///   the line's managed version, and uninstalls the previously managed one as uninstall does. A newest patch installed
    ///   manually already is left the user's, not recorded, so a later update keeps it (<see cref="VersionRules.UpdateStep"/>). With no line,
    ///   every installed line is updated. A line follows its releases (its prereleases while it has none, or while the newest
    ///   release or prerelease installed in it is a prerelease), or with <paramref name="tag"/> the custom builds
    ///   of that tag, and the lines of the installed custom builds follow their tag, each managed apart
    ///   (<see cref="VersionRules.UpdateTargets"/>). Returns the versions that were updated. A Game Studio that fails to
    ///   install, or a previous version that can't be uninstalled because it is in use, doesn't stop its line's update: once
    ///   every line is done, an <see cref="InvalidOperationException"/> lists them.
    /// </summary>
    public async Task<IReadOnlyList<StrideVersion>> Update(string? line, bool includePrerelease, bool includeNightly, string? tag, IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        var managed = managedVersions.Load();
        var installed = GetInstalled().Select(version => version.Version).ToList();
        var targets = VersionRules.UpdateTargets(installed, line, tag?.ToLowerInvariant());

        var available = (await store.FindSourcePackagesById(MainPackageId, cancellationToken))
            .OrderByDescending(package => package.Version)
            .ToList();

        var updated = new List<StrideVersion>();
        var failures = new List<string>();
        foreach (var (targetLine, targetTag) in targets)
        {
            var followsPrereleases = includePrerelease || VersionRules.FollowsPrereleases(installed, targetLine, targetTag);
            if (VersionRules.ChooseNewest(available.Select(package => package.Version), targetLine, followsPrereleases, includeNightly, targetTag) is not { } newestVersion)
                continue;
            var newest = available.First(package => package.Version == newestVersion);
            var key = VersionRules.ManagedKey(targetLine, targetTag);
            var previous = managed.TryGetValue(key, out var previousText) && PackageVersion.TryParse(previousText, out var previousVersion) ? previousVersion : null;
            // A line never goes back: one on a nightly or a prerelease stays there when only an older version qualifies
            if (previous is not null && previous > newest.Version)
                continue;

            var (install, retire) = VersionRules.UpdateStep(newest.Version, installed.Contains(newest.Version), previous);
            if (!install && retire is null)
                continue;

            if (install)
            {
                if (await InstallWithProgress(newest, progress) is null)
                    continue;
                // The line is still updated: installs.json must record the installed version so a later update retires
                // it, and the version works with the Game Studios it has. The failure is reported once installs.json is saved.
                try
                {
                    await InstallCompanions(newest.Version, progress, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failures.Add($"Stride {newest.Version} is installed, but not all its Game Studios: {exception.Message} Run 'stride sdk install {newest.Version}' to add them.");
                }
            }

            // A version in use is kept and no longer managed, so the line still moves to the new version
            if (retire is not null)
            {
                try
                {
                    await Uninstall(retire, progress);
                }
                catch (VersionInUseException exception)
                {
                    failures.Add($"Stride {retire} was kept: these programs still run from it:{VersionInUseException.ListOf(exception.Programs)}{Environment.NewLine}Run 'stride sdk uninstall {retire}' once they are closed.");
                }
            }

            if (install)
                managed[key] = newest.Version.ToString();
            else
                managed.Remove(key);
            updated.Add(ToStrideVersion(newest.Version));
        }

        managedVersions.Save(managed);
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        return updated;
    }

    /// <summary>
    ///   The version used when nothing names one: the newest installed release, as install, update and upgrade never
    ///   move to a prerelease, a nightly or a custom build by themselves; else the newest installed version (a
    ///   developer with only their local builds). Null if none is installed.
    /// </summary>
    public StrideVersion? GetDefault()
    {
        var installed = GetInstalled();
        return installed.FirstOrDefault(version => string.IsNullOrEmpty(version.Version.SpecialVersion)) ?? installed.FirstOrDefault();
    }

    // In-place asset upgrade is driven by the asset compiler's 'upgrade' verb, which only exists from 4.4.0.
    private static readonly Version UpgradeFloor = new(4, 4, 0);

    /// <summary>True if the asset compiler for <paramref name="version"/> supports the in-place upgrade verb (4.4.0+).</summary>
    public static bool SupportsUpgrade(PackageVersion version) => version.Version >= UpgradeFloor;

    /// <summary>
    ///   The newest installed version that supports in-place upgrade (4.4.0+) that a Major.Minor <paramref name="line"/>
    ///   (any line when null) and the options of <paramref name="filter"/> allow, as <see cref="ResolveInstalled"/> chooses
    ///   it; null if none qualifies.
    /// </summary>
    public PackageVersion? FindUpgradeTarget(string? line, VersionFilter filter)
        => VersionRules.Resolve(GetInstalled().Select(version => version.Version).Where(SupportsUpgrade), line, filter.Prerelease, filter.Nightly, filter.Tag);

    /// <summary>
    ///   The installed version that <paramref name="versionSpec"/> and <paramref name="filter"/> name, as <c>sdk install</c>
    ///   takes them from the feed: an exact version as given, the newest that a Major.Minor line or the options allow, and
    ///   <see cref="GetDefault"/> when neither is given.
    /// </summary>
    /// <exception cref="InvalidOperationException">No installed version matches the line or the options.</exception>
    public PackageVersion? ResolveInstalled(string? versionSpec, VersionFilter filter = default)
    {
        if (!string.IsNullOrEmpty(versionSpec) && !VersionRules.TryParseLine(versionSpec, out _))
            return new PackageVersion(versionSpec);
        if (string.IsNullOrEmpty(versionSpec) && filter == default)
            return GetDefault()?.Version;
        return VersionRules.Resolve(GetInstalled().Select(version => version.Version), versionSpec, filter.Prerelease, filter.Nightly, filter.Tag)
            ?? throw new InvalidOperationException(VersionRules.NoInstalledMatch(versionSpec, filter));
    }

    /// <summary>
    ///   Resolves the Stride version to use: the one <paramref name="versionSpec"/> and <paramref name="filter"/> name
    ///   (<see cref="ResolveInstalled"/>) when either is given, otherwise the version pinned by a project of
    ///   <paramref name="location"/>, a folder or a solution file, otherwise <see cref="GetDefault"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">No installed version matches the line or the options, or the project's version can't be read.</exception>
    public PackageVersion? ResolveVersion(string? versionSpec, string location, VersionFilter filter = default)
    {
        if (!string.IsNullOrEmpty(versionSpec) || filter != default)
            return ResolveInstalled(versionSpec, filter);

        var projectFiles = GetProjectFiles(location);
        if (projectFiles.Count == 0)
            return GetDefault()?.Version;  // not inside a project: use the newest installed release

        return ReadProjectVersion(projectFiles)
            ?? throw new InvalidOperationException(
                $"Could not determine the Stride version for the project in '{location}'. Run 'dotnet restore' there to see if it restores.");
    }

    /// <summary>
    ///   The Stride version a project under <paramref name="workingDirectory"/> targets, or null if there is no
    ///   project there or its version can't be determined (unlike <see cref="ResolveVersion"/>, never throws and
    ///   never falls back to the newest installed version).
    /// </summary>
    public PackageVersion? FindProjectVersion(string workingDirectory)
    {
        var projectFiles = GetProjectFiles(workingDirectory);
        return projectFiles.Count == 0 ? null : ReadProjectVersion(projectFiles);
    }

    /// <summary>
    ///   The oldest version the upgrades of Stride recorded in the projects of <paramref name="location"/> (their
    ///   <c>StrideUpgradeRecord</c>), or null when none has one. Best-effort: it reads the project files, not
    ///   the files they import.
    /// </summary>
    public static PackageVersion? FindOldestUpgradeRecord(string location)
    {
        PackageVersion? oldest = null;
        foreach (var record in GetProjectFiles(location).SelectMany(UpgradeRecord.Read))
        {
            if (string.Equals(record.Upgrader, UpgradeRecord.StrideUpgrader, StringComparison.OrdinalIgnoreCase)
                && PackageVersion.TryParse(record.Version, out var version) && (oldest is null || version.Version < oldest.Version))
                oldest = version;
        }
        return oldest;
    }

    // Restores then reads the Stride version from the first project that pins one. Always restores first so a
    // stale project.assets.json (e.g. after editing or reverting the csproj or a Directory.Packages.props) can't
    // report an out-of-date version. A no-op restore is ~0.7s; a real restore runs only when an input changed.
    private PackageVersion? ReadProjectVersion(IReadOnlyList<string> projectFiles)
    {
        foreach (var projectFile in projectFiles)
        {
            Restore(projectFile);
            var version = ReadRestoredStrideVersion(projectFile);
            if (version is not null)
                return version;
        }

        return null;
    }

    /// <summary>The solution file (.sln/.slnx/.slnf) in <paramref name="workingDirectory"/>, or null if none.</summary>
    public string? FindSolution(string workingDirectory)
        => Directory.Exists(workingDirectory) && !IsStrideSourceCheckout(workingDirectory)
            ? Directory.EnumerateFiles(workingDirectory).FirstOrDefault(Solution.IsSolutionFile)
            : null;

    // The root of a Stride source checkout (Stride.slnx next to sources/) is not a game project: its solution is the engine's.
    private static bool IsStrideSourceCheckout(string directory)
        => File.Exists(Path.Combine(directory, "Stride.slnx")) && Directory.Exists(Path.Combine(directory, "sources"));

    /// <summary>The first C# project (.csproj) in <paramref name="workingDirectory"/>, or null if none.</summary>
    public string? FindProject(string workingDirectory)
        => Directory.Exists(workingDirectory)
            ? Directory.EnumerateFiles(workingDirectory, "*.csproj").FirstOrDefault()
            : null;

    // The asset packs are the one template package nothing depends on: Stride.GameStudio deliberately declares no
    // dependency on it, since the packs are optional content nobody should pay for at install time. Installing a
    // Stride version therefore never puts it in the store, which is why discovery alone never finds it.
    private const string AssetPacksPackageId = ContentTemplateResolver.AssetPacksPackageId;

    // Template packages versioned with the engine, which Stride.GameStudio depends on at its own version.
    private static readonly string[] EngineTemplatePackageIds = ["Stride.Templates.Games"];

    // All of Stride's own template packages: never added, removed nor discovered as a third party's
    private static readonly IReadOnlySet<string> BuiltInTemplatePackageIds =
        new HashSet<string>([.. EngineTemplatePackageIds, .. ContentTemplateResolver.PackageIds], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///   Adds and removes the third-party template packages for <paramref name="version"/> (`stride template`), with the
    ///   checks and texts of Game Studio's Template packages window. Stride's own template packages are never touched.
    /// </summary>
    public TemplatePackageInstaller CreateTemplatePackageInstaller(PackageVersion version)
        => new(NugetTemplatePackageStore.For(store), version, BuiltInTemplatePackageIds);

    /// <summary>
    ///   Opens a template registry over the installed template packages compatible with the given version,
    ///   plus any explicitly requested <paramref name="extraPackages"/> (a package id or a local .nupkg path).
    ///   Content packages (Samples, Starters, AssetPacks) resolve at the content version the engine names, and
    ///   are fetched when the store has no copy. A discovered third-party package with a template whose identity an
    ///   earlier package already serves is left out, with a line in <paramref name="warnings"/>. Returns null if none
    ///   could be installed. The caller owns the returned registry and must dispose it.
    /// </summary>
    public async Task<DotNetNewTemplateRegistry?> OpenTemplateRegistry(
        PackageVersion version, IEnumerable<string>? extraPackages = null, CancellationToken cancellationToken = default, ICollection<string>? warnings = null)
    {
        // Keep template-engine state under a CLI-owned, per-version directory so it stays isolated
        // from the user's global `dotnet new` installation and is deterministic regardless of whether
        // Game Studio has been run.
        var profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "stride", "cli", "templates", version.ToString());

        var registry = new DotNetNewTemplateRegistry(version.ToString(), profileDir);
        var (packageDirs, discovered) = await ResolveTemplatePackages(version, extraPackages, cancellationToken);
        // The profile holds exactly this run's packages: a version resolved by an earlier run would offer the same
        // templates with other content.
        await registry.RemovePackagesExceptAsync([.. packageDirs, .. discovered.Select(candidate => candidate.InstallSource)], cancellationToken);
        var installedAny = false;
        // Stride's packages and the explicit ones first, so a third-party package never shadows one of their templates.
        foreach (var packageDir in packageDirs)
        {
            var (success, _) = await registry.InstallPackageAsync(packageDir);
            installedAny |= success;
        }
        var taken = DotNetNewTemplateRegistry.TakenBy(packageDirs);
        foreach (var candidate in discovered)
        {
            var result = await registry.InstallThirdPartyPackageAsync(candidate.InstallSource, taken, cancellationToken);
            installedAny |= result.Installed;
            if (result.ConflictIdentity is not null)
                warnings?.Add($"Skipped {candidate.Id} {candidate.Version}: its template {result.ConflictIdentity} is also in {DotNetNewTemplateRegistry.PackageIdOf(result.ConflictSource!, discovered, BuiltInTemplatePackageIds)}.");
        }

        if (!installedAny)
        {
            registry.Dispose();
            return null;
        }

        return registry;
    }

    /// <summary>
    ///   The content version an installed engine names: Stride.GameStudio pins its Stride.Templates.Samples
    ///   dependency to it, and all content packages share that one number. Null for an engine from before the
    ///   pinning, whose content packages are then found by their engine marker like any other template package.
    /// </summary>
    private PackageVersion? ContentVersionOf(NugetLocalPackage? gameStudio, PackageVersion version)
        => gameStudio?.GetDependencyFloor(ContentTemplateResolver.ContentVersionDependencyId) is { } pinned
            ? ContentTemplateResolver.ContentVersionFromPin(pinned, version)
            : null;

    /// <summary>
    ///   The installed engine-versioned template packages (<see cref="EngineTemplatePackageIds"/>) that
    ///   <paramref name="gameStudio"/> depends on, at exactly the version it names (installed from the sources when
    ///   missing). Their content names the engine packages, so another version would not match the engine. A
    ///   package it does not name (an engine from before the dependency) is left to discovery.
    /// </summary>
    private async Task<List<NugetLocalPackage>> ResolveEngineTemplatePackages(NugetLocalPackage? gameStudio)
    {
        var packages = new List<NugetLocalPackage>();
        foreach (var packageId in EngineTemplatePackageIds)
        {
            if (gameStudio?.GetDependencyFloor(packageId) is not { } named)
                continue;
            var package = store.FindLocalPackage(packageId, new PackageVersionRange(named, true, named, true));
            if (package is null)
            {
                try
                {
                    package = await store.InstallPackage(packageId, named, [], progress: null);
                }
                catch (Exception)
                {
                    // Offline or not obtainable: `new` goes on with the templates that are installed.
                }
            }
            if (package is not null && package.Version.Equals(named))
                packages.Add(package);
        }
        return packages;
    }

    /// <summary>
    ///   Resolves the content packages for an engine that names a content version: the exact version (or a
    ///   local dev pack of it for a dev engine), installed from the sources when missing. Best effort: without a
    ///   reachable source a missing package is simply left out. Same rule as the Game Studio bridge.
    /// </summary>
    private async Task<List<NugetLocalPackage>> ResolveContentPackages(PackageVersion contentVersion, PackageVersion version)
    {
        var packages = new List<NugetLocalPackage>();
        foreach (var packageId in ContentTemplateResolver.PackageIds)
        {
            var package = await ContentTemplateResolver.ResolveAsync(packageId, contentVersion, version,
                store.GetLocalPackages,
                (id, packageVersion) => store.InstallPackage(id, packageVersion, [], progress: null));
            if (package is not null)
                packages.Add(package);
        }
        return packages;
    }

    /// <summary>
    ///   Downloads the asset packs when the store holds no copy compatible with <paramref name="version"/>, so
    ///   that discovery can find them. Only for an engine that names no content version (see
    ///   <see cref="ContentVersionOf"/>); a newer engine's packs resolve with the other content packages.
    ///   Best effort: without a reachable source the packs are simply left out.
    /// </summary>
    private async Task EnsureAssetPacksInstalled(PackageVersion version, CancellationToken cancellationToken)
    {
        try
        {
            // Check the installed store first, with the same compatibility rule discovery applies, so an
            // installed copy discovery would accept is never downloaded again.
            if (store.GetLocalPackages(AssetPacksPackageId)
                .Any(package => TemplatePackageRule.IsCompatible(package.GetDependencyFloor(TemplatePackageRule.MarkerDependencyId), version)))
                return;

            // Filter by the rule discovery applies, so a download is never spent on a package that would then be
            // skipped for targeting a newer engine.
            var candidate = (await store.FindSourcePackagesById(AssetPacksPackageId, cancellationToken))
                .Where(package => TemplatePackageRule.IsCompatible(TemplatePackageRule.MarkerFloor(package.Dependencies), version))
                .OrderByDescending(package => package.Version)
                .FirstOrDefault();
            if (candidate is not null)
                await store.InstallPackage(candidate.Id, candidate.Version, candidate.TargetFrameworks, progress: null);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // An unreadable package folder, an unreachable source or a failed download. The packs are optional, so
            // none of it should stop `new` from working with the templates that are installed; the editor swallows
            // the same failures for the same reason. Nothing is printed because the caller owns the status line.
        }
    }

    // What to install into the registry: the directories of the packages the engine pins (content packages at the
    // engine's content version, engine-versioned ones at Game Studio's) and of any explicit extra packages, then the
    // discovered third-party template packages, in id order.
    private async Task<(List<string> Paths, IReadOnlyList<TemplatePackageCandidate> Discovered)> ResolveTemplatePackages(
        PackageVersion version, IEnumerable<string>? extraPackages, CancellationToken cancellationToken)
    {
        var paths = new List<string>();

        // The template packages the engine names are used at exactly that version, never discovered: "newest
        // compatible" is the drift the pinning exists to prevent. Content packages (Samples, Starters, AssetPacks)
        // follow the content version, the engine-versioned ones (Games) the version Game Studio depends on. An
        // engine from before the pinning names none of them, so they go through discovery like the rest.
        // By version: without a range, only the local builds are taken from the local-folder sources, and a CI build has a plain version
        var gameStudio = store.GetLocalPackages(MainPackageId, new PackageVersionRange(version)).FirstOrDefault(package => package.Version.Equals(version));
        var pinned = await ResolveEngineTemplatePackages(gameStudio);
        var contentVersion = ContentVersionOf(gameStudio, version);
        if (contentVersion is not null)
            pinned.AddRange(await ResolveContentPackages(contentVersion, version));
        else
            await EnsureAssetPacksInstalled(version, cancellationToken);
        var pinnedIds = new HashSet<string>(pinned.Select(package => package.Id), StringComparer.OrdinalIgnoreCase);
        if (contentVersion is not null)
            pinnedIds.UnionWith(ContentTemplateResolver.PackageIds);

        // Discover the other template packages by the rule Game Studio applies too (see TemplatePackageRule).
        var localFolderSources = store.LocalFolderSources;
        var discovered = TemplatePackageRule.Select(
            store.GetAllPackagesInstalled().Select(package => TemplatePackageRule.FromLocalPackage(package, localFolderSources)),
            version, pinnedIds);

        // Prefer the extracted directory (the registry replaces its entry on reinstall); fall back to the loose .nupkg
        // of a not-yet-mirrored local source. An extracted package reports the .nupkg inside its folder too, so tell
        // them apart by NuGet's extraction marker.
        foreach (var package in pinned)
        {
            var path = File.Exists(Path.Combine(package.Path, ".nupkg.metadata")) ? package.Path : package.NupkgPath ?? package.Path;
            if (!string.IsNullOrEmpty(path))
                paths.Add(path);
        }

        foreach (var extra in extraPackages ?? [])
        {
            // A local .nupkg or already-extracted directory is installed as-is; anything else is treated as a
            // package id and resolved to its newest installed copy.
            if (File.Exists(extra) || Directory.Exists(extra))
            {
                paths.Add(extra);
                continue;
            }

            var newest = store.GetPackagesInstalled([extra]).FirstOrDefault();
            var resolved = newest is null ? null : store.GetInstalledPath(newest.Id, newest.Version);
            if (!string.IsNullOrEmpty(resolved))
                paths.Add(resolved);
        }

        // An explicit package is installed as asked, not a second time as a discovered one.
        var extras = (extraPackages ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var thirdParty = discovered
            .Where(candidate => !string.IsNullOrEmpty(candidate.InstallSource))
            .Where(candidate => !extras.Contains(candidate.Id) && !paths.Contains(candidate.InstallSource, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return (paths, thirdParty);
    }

    /// <summary>
    ///   Locates <paramref name="editor"/>'s executable for the given version in its own package, or null if not
    ///   found. Tools.Run starts the apphost next to it when there is one, else the .dll via `dotnet`, so the .dll
    ///   stands for an editor packed without its apphost (and off Windows, where an apphost has no extension). An
    ///   editor that doesn't run natively here runs under Wine, which needs its Windows .exe.
    /// </summary>
    public string? LocateGameStudio(PackageVersion version, GameStudioEditor editor)
        => editor.RunsNatively()
            ? LocateExecutable(editor.PackageId(), version, editor.PackageId() + ".exe", editor.PackageId() + ".dll")
            : LocateExecutable(editor.PackageId(), version, includeWindowsOnly: true, editor.PackageId() + ".exe");

    /// <summary>
    ///   Locates the asset compiler executable for the given version, or null if not found. The package is
    ///   Stride.AssetCompiler from 4.4.0 onwards and Stride.Core.Assets.CompilerApp before that.
    /// </summary>
    public string? LocateAssetCompiler(PackageVersion version)
    {
        var packageId = AssetCompilerPackageId(version);
        // Tools.Run starts the apphost next to it when there is one, else the .dll via `dotnet`.
        return LocateExecutable(packageId, version, packageId + ".dll");
    }

    /// <summary>
    ///   Locates the asset compiler of an installed version, installing its package first when it's missing (a version
    ///   installed by the launcher, which installs only the Game Studios). Null if the sources don't have it either.
    /// </summary>
    public async Task<string?> LocateOrInstallAssetCompiler(PackageVersion version, IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        if (LocateAssetCompiler(version) is { } compiler)
            return compiler;

        try
        {
            await InstallAssetCompiler(version, progress, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
        return LocateAssetCompiler(version);
    }

    private static string AssetCompilerPackageId(PackageVersion version)
        => version.Version >= new Version(4, 4, 0) ? "Stride.AssetCompiler" : "Stride.Core.Assets.CompilerApp";

    // The csproj files referenced by a solution file, or those in a folder plus those referenced by any
    // .sln/.slnx/.slnf there. Mirrors how `dotnet build` finds its target: the folder only, not a recursive scan.
    private static List<string> GetProjectFiles(string location)
    {
        IEnumerable<string> projectFiles;
        if (File.Exists(location) && Solution.IsSolutionFile(location))
            projectFiles = ReferencedProjects(location);
        else if (Directory.Exists(location) && !IsStrideSourceCheckout(location))
            projectFiles = Directory.EnumerateFiles(location, "*.csproj")
                .Concat(Directory.EnumerateFiles(location).Where(Solution.IsSolutionFile).SelectMany(ReferencedProjects));
        else
            return [];

        // Order deterministically: a project's first-found Stride version drives resolution, so without a stable
        // order a mixed-version solution (rare, usually a half-finished upgrade) would resolve differently run to run.
        return projectFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Runs `dotnet restore <project>` so the project produces a project.assets.json. Fires RestoreStarting /
    // RestoreFinished around it so a UI can show progress (usually a fast no-op, occasionally slow).
    // Runs `dotnet restore <project>`, discarding its output so NuGet's chatter never pollutes the CLI (the
    // restore indicator is the user-facing feedback; on failure the caller points to `dotnet restore` for detail).
    private void Restore(string projectFile)
    {
        RestoreStarting?.Invoke(Path.GetFileName(projectFile));
        try
        {
            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("restore");
            startInfo.ArgumentList.Add(projectFile);
            startInfo.ArgumentList.Add("--nologo");
            startInfo.ArgumentList.Add("-v");
            startInfo.ArgumentList.Add("quiet");
            using var process = Process.Start(startInfo);
            if (process is null)
                return;

            // Drain both streams (async) so the pipe can't deadlock; the content is discarded.
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
        }
        finally
        {
            RestoreFinished?.Invoke();
        }
    }

    // The csproj paths referenced by a solution. Stride.Core.Solutions handles the .sln/.slnx formats and
    // resolves a .slnf filter to its underlying solution.
    private static IEnumerable<string> ReferencedProjects(string solutionFile)
        => Solution.FromFile(solutionFile).Projects
            .Select(project => project.FullPath)
            .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));

    // The resolved Stride version from the project's restored obj/project.assets.json. This avoids a full
    // MSBuild evaluation: NuGet already resolved central package management, version ranges and props into the
    // flat "libraries" list. Assumes the default obj/ location; if it is redirected or not yet restored,
    // returns null so the caller can restore and retry.
    private static PackageVersion? ReadRestoredStrideVersion(string projectFile)
    {
        var assetsFile = Path.Combine(Path.GetDirectoryName(projectFile)!, "obj", "project.assets.json");
        if (!File.Exists(assetsFile))
            return null;

        using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
        if (!document.RootElement.TryGetProperty("libraries", out var libraries))
            return null;

        // Keys look like "Stride.Engine/4.4.0". Read the engine version from the canonical engine package
        // (Stride.Engine), falling back to Stride.Core for a code library that references only Core. Other
        // Stride.*-prefixed packages can use independent versioning, so they aren't reliable indicators.
        PackageVersion? engine = null, core = null;
        foreach (var library in libraries.EnumerateObject())
        {
            var separator = library.Name.IndexOf('/');
            if (separator <= 0)
                continue;

            var packageId = library.Name[..separator];
            if (string.Equals(packageId, "Stride.Engine", StringComparison.OrdinalIgnoreCase))
                engine = new PackageVersion(library.Name[(separator + 1)..]);
            else if (string.Equals(packageId, "Stride.Core", StringComparison.OrdinalIgnoreCase))
                core = new PackageVersion(library.Name[(separator + 1)..]);
        }

        return engine ?? core;
    }

    // Searches the package's tools/ and lib/ folders for the first matching executable.
    private string? LocateExecutable(string packageId, PackageVersion version, params string[] executableNames)
        => LocateExecutable(packageId, version, includeWindowsOnly: OperatingSystem.IsWindows(), executableNames);

    // The same, also in the Windows-only TFM folders (net10.0-windows7.0) when includeWindowsOnly: off Windows, those
    // builds only run under Wine.
    private string? LocateExecutable(string packageId, PackageVersion version, bool includeWindowsOnly, params string[] executableNames)
    {
        var installPath = store.GetInstalledPath(packageId, version);
        if (string.IsNullOrEmpty(installPath))
            return null;

        List<string> directories = [Path.Combine(installPath, "tools"), Path.Combine(installPath, "lib")];
        // A dev-redirect stub of a tool (build/redirect-packages.cs) has no tools/ closure, so nothing in it can start:
        // run the checkout's build instead, as the stub's build redirect does.
        if (!Directory.Exists(directories[0]) && NugetStore.TryGetDevRedirectOutputDirectory(installPath, packageId) is { } devOutputDirectory)
            directories.Insert(0, devOutputDirectory);

        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
                continue;

            foreach (var executableName in executableNames)
            {
                var match = Directory.EnumerateFiles(directory, executableName, SearchOption.AllDirectories)
                    // Skip Windows-only TFM folders (net10.0-windows7.0) unless asked; sort for a deterministic pick.
                    .Where(path => includeWindowsOnly || !IsWindowsTargetFrameworkFolder(path))
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (match is not null)
                    return match;
            }
        }

        return null;
    }

    // A Windows-specific TFM folder (e.g. net10.0-windows7.0), whose build only runs on Windows.
    private static bool IsWindowsTargetFrameworkFolder(string path)
        => path.Contains("-windows", StringComparison.OrdinalIgnoreCase);

    private StrideVersion ToStrideVersion(PackageVersion version)
        => new(version, GetInstalledEditors(version));

    private static NugetServerPackage? Resolve(IReadOnlyList<NugetServerPackage> available, string? versionSpec, bool includePrerelease, bool includeNightly, string? tag)
        => VersionRules.Resolve(available.Select(package => package.Version), versionSpec, includePrerelease, includeNightly, tag) is { } version
            ? available.First(package => package.Version == version)
            : null;
}
