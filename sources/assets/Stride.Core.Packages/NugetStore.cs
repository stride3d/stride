// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using NuGet.Commands;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.PackageManagement;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Packaging.Signing;
using NuGet.ProjectManagement;
using NuGet.ProjectModel;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Resolver;
using NuGet.Versioning;
using Stride.Core.Assets;
using Stride.Core.Extensions;
using Stride.Core.Windows;
using ISettings = NuGet.Configuration.ISettings;
using PackageSource = NuGet.Configuration.PackageSource;
using PackageSourceProvider = NuGet.Configuration.PackageSourceProvider;

namespace Stride.Core.Packages;

/// <summary>
/// Abstraction to interact with a store backed by the NuGet infrastructure.
/// </summary>
public partial class NugetStore : INugetDownloadProgress
{
    private IPackagesLogger? logger;
    private readonly ISettings settings;
    private ProgressReport? currentProgressReport;

    // Download byte counter (reset per InstallPackage); fed by DownloadProgressHandlerProvider.
    private long downloadedBytes;
    private long startedDownloadBytes;
    private long lastReportTicks;

    private readonly string? oldRootDirectory;

    private static readonly Regex powerShellProgressRegex = GetPowerShellProgressRegex();

    private static readonly EnumerationOptions nupkgSearchOptions = new()
    {
        AttributesToSkip = 0,
        MatchCasing = MatchCasing.CaseInsensitive,
        MaxRecursionDepth = 1,
        RecurseSubdirectories = true,
    };

    private readonly Lock localFolderSyncLock = new();
    private readonly HashSet<string> syncedPackageIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NupkgListing> nupkgListings = new(StringComparer.OrdinalIgnoreCase);
    private List<(string Source, FindPackageByIdResource Resource)>? localFolderResources;
    private SourceCacheContext? localFolderCacheContext;

    /// <summary>
    /// Initialize a new instance of <see cref="NugetStore"/>.
    /// </summary>
    /// <param name="oldRootDirectory">The location of the Nuget store.</param>
    public NugetStore(string? oldRootDirectory)
    {
        // Used only for versions before 3.0
        this.oldRootDirectory = oldRootDirectory;

        settings = NuGet.Configuration.Settings.LoadDefaultSettings(null);

        // Remove obsolete sources
        RemoveDeletedSources(settings, "Xenko Dev");
        // Note the space: we want to keep "Stride Dev" but not "Stride Dev {PATH}\bin\packages" anymore
        RemoveSources(settings, "Stride Dev ");
        // Older launchers added the legacy feed (Xenko 3.0 and lower) to the user's NuGet.config
        RemoveLegacyFeedSources(settings);

        try
        {
            settings.SaveToDisk();
        }
        catch (NuGetConfigurationException)
        {
            // Best effort: a NuGet.config that can't be written keeps the sources this cleanup would remove
        }

        InstallPath = SettingsUtility.GetGlobalPackagesFolder(settings);

        var pathContext = NuGetPathContext.Create(settings);
        InstalledPathResolver = new FallbackPackagePathResolver(pathContext.UserPackageFolder, oldRootDirectory != null ? pathContext.FallbackPackageFolders.Concat([oldRootDirectory]) : pathContext.FallbackPackageFolders);
        var packageSourceProvider = new PackageSourceProvider(settings);

        var availableSources = packageSourceProvider.LoadPackageSources().Where(source => source.IsEnabled);
        var packageSources = new List<PackageSource>();
        packageSources.AddRange(availableSources);
        PackageSources = packageSources;

        // Setup source provider as a V3 only.
        sourceRepositoryProvider = new NugetSourceRepositoryProvider(packageSourceProvider, this);
    }

    private static void RemoveSources(ISettings settings, string prefixName)
    {
        var packageSources = settings.GetSection("packageSources");
        if (packageSources != null)
        {
            foreach (var packageSource in packageSources.Items.OfType<SourceItem>().ToList())
            {
                _ = packageSource.GetValueAsPath();
                if (packageSource.Key.StartsWith(prefixName, StringComparison.Ordinal))
                {
                    // Remove entry from packageSources
                    settings.Remove("packageSources", packageSource);
                }
            }
        }
    }

    private static void RemoveLegacyFeedSources(ISettings settings)
    {
        var packageSources = settings.GetSection("packageSources");
        if (packageSources != null)
        {
            foreach (var packageSource in packageSources.Items.OfType<SourceItem>().ToList())
            {
                // Matched by URL, whatever the entry's name: packages.xenko.com, and /nuget of packages.stride3d.net (which
                // also hosts the nightly feed under /nightly)
                if (Uri.TryCreate(packageSource.Value, UriKind.Absolute, out var uri)
                    && (uri.Host.Equals("packages.xenko.com", StringComparison.OrdinalIgnoreCase)
                        || (uri.Host.Equals("packages.stride3d.net", StringComparison.OrdinalIgnoreCase)
                            && uri.AbsolutePath.TrimEnd('/').Equals("/nuget", StringComparison.OrdinalIgnoreCase))))
                {
                    settings.Remove("packageSources", packageSource);
                }
            }
        }
    }

    private static void RemoveDeletedSources(ISettings settings, string prefixName)
    {
        var packageSources = settings.GetSection("packageSources");
        if (packageSources != null)
        {
            foreach (var packageSource in packageSources.Items.OfType<SourceItem>().ToList())
            {
                var path = packageSource.GetValueAsPath();

                if (packageSource.Key.StartsWith(prefixName, StringComparison.Ordinal)
                    && Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile // make sure it's a valid file URI
                    && !Directory.Exists(path)) // detect if directory has been deleted
                {
                    // Remove entry from packageSources
                    settings.Remove("packageSources", packageSource);
                }
            }
        }
    }

    public static bool CheckPackageSource(ISettings settings, string name)
    {
        var packageSources = settings.GetSection("packageSources");
        if (packageSources != null)
        {
            foreach (var packageSource in packageSources.Items.OfType<SourceItem>().ToList())
            {
                if (packageSource.Key == name)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static void UpdatePackageSource(ISettings settings, string name, string url)
    {
        settings.AddOrUpdate("packageSources", new SourceItem(name, url));
    }

    /// <summary>
    /// The feed of the nightly builds of Stride (X.Y.Z-nightly.YYYYMMDD.N), and the name it gets in a NuGet.config.
    /// </summary>
    public const string NightlyFeedUrl = "https://packages.stride3d.net/nightly/index.json";

    /// <inheritdoc cref="NightlyFeedUrl"/>
    public const string NightlyFeedName = "Stride Nightly";

    /// <summary>
    /// Adds a package source for this store only, the NuGet.config left as is (unless a source has that URL already): this
    /// store lists and installs its packages, but the later restores of Game Studio and of the projects read only the
    /// NuGet.config sources.
    /// </summary>
    /// <param name="name">The name of the source.</param>
    /// <param name="url">The URL of the source, or the path of a local folder.</param>
    /// <param name="exclusive">
    /// Whether this store installs the packages this local folder has now from it alone, never from another source that has
    /// the same id and version, such as another build of that version in a dev feed.
    /// </param>
    public void AddSessionPackageSource(string name, string url, bool exclusive = false)
    {
        if (exclusive)
        {
            exclusiveSources.Add(url);
            exclusivePackages.UnionWith(LocalFolderUtility.GetPackagesV2(url, NativeLogger).Select(package => package.Identity));
        }
        if (HasPackageSource(url))
            return;

        var source = new PackageSource(url, name);
        sessionSources.Add(source);
        PackageSources = [.. PackageSources, source];
    }

    /// <summary>
    /// Gets whether an enabled package source has the given URL, whatever its name.
    /// </summary>
    public bool HasPackageSource(string url)
        => PackageSources.Any(x => string.Equals(x.Source.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Adds the package source with the given URL to the user's NuGet.config (as <paramref name="name"/>), or removes every
    /// source with that URL, and refreshes the sources this store searches.
    /// </summary>
    public void SetPackageSource(string name, string url, bool enabled)
    {
        var packageSources = settings.GetSection("packageSources");
        foreach (var packageSource in packageSources?.Items.OfType<SourceItem>().ToList() ?? [])
        {
            if (string.Equals(packageSource.Value.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                settings.Remove("packageSources", packageSource);
        }
        if (enabled)
            settings.AddOrUpdate("packageSources", new SourceItem(name, url));
        settings.SaveToDisk();

        PackageSources = [.. new PackageSourceProvider(settings).LoadPackageSources().Where(source => source.IsEnabled), .. sessionSources];
    }

    private readonly NugetSourceRepositoryProvider sourceRepositoryProvider;

    /// <summary>
    /// Path where all packages are installed.
    /// Usually `InstallPath = RootDirectory/RepositoryPath`.
    /// </summary>
    public string InstallPath { get; }

    /// <summary>
    /// List of package Ids under which the main package is known. Usually just one entry, but
    /// we could have several in case there is a product name change.
    /// </summary>
    public IReadOnlyCollection<string> MainPackageIds { get; } = ["Stride.GameStudio", "Stride.GameStudio.Avalonia.Desktop"];

    /// <summary>
    /// Package Id of the Visual Studio Integration plugin.
    /// </summary>
    public string VsixPackageId { get; } = "Stride.VisualStudio.Package";

    /// <summary>
    /// The versions of Visual Studio a version of the Visual Studio Integration plugin is for.
    /// </summary>
    public enum VsixSupportedVsVersion
    {
        /// <summary>Visual Studio 2022: the in-process extension, for Stride 4.3 and older.</summary>
        VS2022,
        /// <summary>Visual Studio 2026, 18.11 and later: the out-of-process extension.</summary>
        VS2026,
    }

    /// <summary>
    /// The versions of the <see cref="VsixPackageId"/> package for each version of Visual Studio: the included lower
    /// bound and the excluded upper bound.
    /// </summary>
    public static IReadOnlyDictionary<VsixSupportedVsVersion, (PackageVersion MinVersion, PackageVersion MaxVersion)> VsixPackageVersions { get; } = new Dictionary<VsixSupportedVsVersion, (PackageVersion, PackageVersion)>
    {
        // 4.1 to 4.3.x; 4.3.1 and later 4.3.x install on Visual Studio 2022 only
        { VsixSupportedVsVersion.VS2022, (new PackageVersion("4.1"), new PackageVersion("4.4")) },

        { VsixSupportedVsVersion.VS2026, (new PackageVersion("4.4"), new PackageVersion(int.MaxValue, 0, 0, 0)) },
    };

    /// <summary>
    /// Logger for all operations of the package manager.
    /// </summary>
    public IPackagesLogger Logger
    {
        get
        {
            return logger ?? NullPackagesLogger.Instance;
        }

        set
        {
            logger = value;
        }
    }

    private ILogger NativeLogger => new NugetLogger(Logger);

    private IEnumerable<PackageSource> PackageSources { get; set; }

    private readonly List<PackageSource> sessionSources = [];

    private readonly List<string> exclusiveSources = [];

    // The packages of the exclusive sources: the other sources don't give them, not even a dev feed to the global packages folder.
    private readonly HashSet<PackageIdentity> exclusivePackages = [];

    private bool IsExclusiveSource(string source)
        => exclusiveSources.Any(url => string.Equals(source.TrimEnd('/', '\\'), url.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase));

    // The local folders that are dev feeds (bin/packages, nugetdev): not a session source, such as the download of a CI run,
    // whose packages are installed with their dependencies rather than copied into the global packages folder one by one.
    private IEnumerable<PackageSource> LocalFolderFeeds => PackageSources.Where(source => source.IsLocal && !sessionSources.Contains(source));

    /// <summary>
    /// The paths of the enabled local-folder sources (e.g. a dev worktree's <c>bin/packages</c>), whose loose .nupkg
    /// files <see cref="GetAllPackagesInstalled"/> lists next to the global packages folder.
    /// </summary>
    public IReadOnlyList<string> LocalFolderSources => PackageSources.Where(source => source.IsLocal).Select(source => source.Source).ToList();

    /// <summary>
    /// Helper to locate packages.
    /// </summary>
    private FallbackPackagePathResolver InstalledPathResolver { get; }

    /// <summary>
    /// Event executed when a package's installation has completed.
    /// </summary>
    public event EventHandler<PackageOperationEventArgs>? NugetPackageInstalled;

    /// <summary>
    /// Event executed once before a restore installs its resolved packages, carrying the total count.
    /// </summary>
    public event Action<int>? NugetRestoreInstalling;

    /// <summary>Event raised as packages download, with the total bytes downloaded so far (throttled to ~250ms, and once more when a download ends).</summary>
    public event Action<long>? NugetDownloadProgress;

    /// <summary>
    /// The size of the downloads the current <see cref="InstallPackage"/> has started so far, in bytes. It grows as
    /// downloads start, so it is the final size only when a single package is being downloaded.
    /// </summary>
    public long NugetStartedDownloadBytes => Interlocked.Read(ref startedDownloadBytes);

    /// <summary>
    /// Event executed before a package's packageinstall.exe setup step runs.
    /// </summary>
    public event EventHandler<PackageOperationEventArgs>? NugetPackageSettingUp;

    /// <summary>
    /// Event executed when a package's uninstallation has completed.
    /// </summary>
    public event EventHandler<PackageOperationEventArgs>? NugetPackageUninstalled;

    /// <summary>
    /// Event executed when a package's uninstallation is in progress.
    /// </summary>
    public event EventHandler<PackageOperationEventArgs>? NugetPackageUninstalling;

    /// <summary>
    /// Awaited before the files of the packages are deleted, once per <see cref="UninstallPackage"/> or <see cref="UninstallPackages"/>
    /// call; returning false cancels the uninstall with an <see cref="OperationCanceledException"/>, before anything is deleted.
    /// Unlike <see cref="NugetPackageUninstalling"/>, it can wait on the user.
    /// </summary>
    public Func<IReadOnlyList<PackageOperationEventArgs>, Task<bool>>? UninstallGuard { get; set; }

    /// <summary>
    /// Installation path of the package identified by <paramref name="id"/> and <paramref name="version"/>.
    /// </summary>
    /// <param name="id">Id of package to query.</param>
    /// <param name="version">Version of package to query.</param>
    /// <returns>The installation path if installed, null otherwise.</returns>
    public string GetInstalledPath(string id, PackageVersion version)
    {
        return InstalledPathResolver.GetPackageDirectory(id, version.ToNuGetVersion());
    }

    /// <summary>
    /// Whether the user package folder has a folder for <paramref name="id"/> <paramref name="version"/>, installed or
    /// not: a local build's package that its checkout invalidated until the next restore has one, but is not installed.
    /// </summary>
    public bool HasPackageFolder(string id, PackageVersion version)
    {
        return Directory.Exists(new VersionFolderPathResolver(InstallPath).GetInstallPath(id, version.ToNuGetVersion()));
    }

    /// <summary>
    /// Get the most recent version associated to <paramref name="packageIds"/>. To make sense
    /// it is assumed that packageIds represent the same package under a different name.
    /// </summary>
    /// <param name="packageIds">List of Ids representing a package name.</param>
    /// <returns>The most recent version of `GetPackagesInstalled (packageIds)`.</returns>
    public NugetLocalPackage? GetLatestPackageInstalled(IEnumerable<string> packageIds)
    {
        return GetPackagesInstalled(packageIds).FirstOrDefault();
    }

    /// <summary>
    /// List of all packages represented by <paramref name="packageIds"/>. The list is ordered
    /// from the most recent version to the oldest.
    /// </summary>
    /// <param name="packageIds">List of Ids representing the package names to retrieve.</param>
    /// <returns>The list of packages sorted from the most recent to the oldest.</returns>
    public IList<NugetLocalPackage> GetPackagesInstalled(IEnumerable<string> packageIds)
    {
        return [.. packageIds.SelectMany(packageId => GetLocalPackages(packageId)).OrderByDescending(p => p.Version)];
    }

    /// <summary>
    /// List of all installed packages.
    /// </summary>
    /// <returns>A list of packages.</returns>
    /// <param name="packageId">The package.</param>
    /// <param name="localBuildRange">
    /// The versions to take from local-folder sources first (see <see cref="SyncLocalFolderSources"/>), null for all of
    /// their local builds.
    /// </param>
    public IEnumerable<NugetLocalPackage> GetLocalPackages(string packageId, PackageVersionRange? localBuildRange = null)
    {
        // Copies packages from the local-folder sources (e.g. nugetdev) into the global packages folder:
        // - without a range: only the local builds (-dev). The other versions there are installed like from any feed.
        // - with a range: the versions in that range, even without -dev, because CI builds have no -dev suffix.
        // TODO: give CI builds a local-build suffix too, then the range case can also copy only the local builds.
        SyncLocalFolderSources(packageId, localBuildRange, localBuildsOnly: localBuildRange is null);

        var res = new List<NugetLocalPackage>();

        // We also scan rootDirectory for 1.x/2.x
        foreach (var installPath in new[] { InstallPath, oldRootDirectory })
        {
            // oldRootDirectory might be null
            if (installPath == null)
                continue;

            var localResource = new FindLocalPackagesResourceV3(installPath);
            var packages = localResource.FindPackagesById(packageId, NativeLogger, CancellationToken.None);
            foreach (var package in packages)
            {
                if (TryCreateLocalPackage(package) is { } localPackage)
                    res.Add(localPackage);
            }
        }

        return res;
    }

    // An empty or cut .nuspec, as an extraction that was stopped leaves, can't be read: skip that package.
    private NugetLocalPackage? TryCreateLocalPackage(LocalPackageInfo info)
    {
        try
        {
            return new NugetLocalPackage(info);
        }
        catch (Exception e) when (e is XmlException or InvalidDataException or PackagingException)
        {
            Logger.Log(MessageLevel.Warning, $"Skipped the package {info.Identity} in {Path.GetDirectoryName(info.Path)}: it is damaged ({e.Message}). Delete it and install it again.");
            return null;
        }
    }

    /// <summary>
    /// Enumerates every package installed in the store, regardless of id. Useful when the caller does not
    /// know the package ids up front (e.g. discovering template packages by their NuGet package type).
    /// </summary>
    /// <returns>All installed packages.</returns>
    public IEnumerable<NugetLocalPackage> GetAllPackagesInstalled()
    {
        var result = new List<NugetLocalPackage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(LocalPackageInfo info)
        {
            if (TryCreateLocalPackage(info) is not { } package)
                return;
            if (seen.Add($"{package.Id}/{package.Version}"))
                result.Add(package);
        }

        // Extracted packages in the global packages folder (v3 layout).
        foreach (var installPath in new[] { InstallPath, oldRootDirectory })
        {
            if (installPath == null)
                continue;
            try
            {
                foreach (var info in new FindLocalPackagesResourceV3(installPath).GetPackages(NativeLogger, CancellationToken.None))
                    TryAdd(info);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A missing or unreadable folder yields no packages.
            }
        }

        // Loose nupkgs in configured local-folder sources (e.g. a dev worktree's bin/packages) not yet mirrored
        // into the global folder. The global folder above wins on duplicates (extracted form preferred).
        foreach (var source in LocalFolderFeeds)
        {
            try
            {
                foreach (var info in LocalFolderUtility.GetPackagesV2(source.Source, NativeLogger))
                    TryAdd(info);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Inaccessible source folder: skip.
            }
        }

        return result;
    }

    /// <summary>
    /// The packages of the global packages folder whose id starts with <c>Stride.</c>, at exactly <paramref name="version"/>,
    /// including those nothing installed depends on (restored by games).
    /// </summary>
    public List<NugetLocalPackage> GetStridePackagesInstalled(PackageVersion version)
    {
        var result = new List<NugetLocalPackage>();
        if (!Directory.Exists(InstallPath))
            return result;

        var nugetVersion = version.ToNuGetVersion();
        // The folders of the global packages folder are named by lowercase id
        foreach (var folder in Directory.EnumerateDirectories(InstallPath, "stride.*"))
        {
            if (LocalFolderUtility.GetPackageV3(InstallPath, Path.GetFileName(folder), nugetVersion, NativeLogger) is { } info
                && TryCreateLocalPackage(info) is { } package)
                result.Add(package);
        }
        return result;
    }

    /// <summary>
    /// Extracts the package file <paramref name="nupkgPath"/> of the local folder <paramref name="source"/> into the
    /// global packages folder, in place of an older build of the same version.
    /// </summary>
    public Task AddPackageFile(string source, PackageIdentity identity, string nupkgPath, CancellationToken token)
        => MirrorLocalPackageAsync(source, identity, nupkgPath, InstallPath, ClientPolicyContext.GetClientPolicy(settings, NativeLogger), NativeLogger, token);

    /// <summary>
    /// Mirrors the .nupkg files of <paramref name="packageId"/> from configured local-folder NuGet sources
    /// (e.g. a worktree's <c>bin/packages</c>) into the global packages folder when the source nupkg
    /// is newer than the extracted form. Lets dev-built packages flow into <see cref="GetLocalPackages"/>
    /// without a separate restore step.
    /// </summary>
    /// <param name="packageId">The package identifier to mirror.</param>
    /// <param name="versionRange">
    /// The versions to mirror, null for all: only what the caller's query could use. A lookup for one version does
    /// not mirror a local copy of another (same id, maybe different content) over the installed one.
    /// </param>
    /// <param name="localBuildsOnly">Whether to mirror only the local builds (-dev).</param>
    private void SyncLocalFolderSources(string packageId, PackageVersionRange? versionRange, bool localBuildsOnly)
    {
        if (InstallPath == null)
            return;

        lock (localFolderSyncLock)
        {
            // Each id, for each range asked of it, is synced at most once per process.
            if (!syncedPackageIds.Add($"{packageId}/{versionRange}"))
                return;
            var wanted = versionRange?.ToVersionRange();

            if (localFolderResources == null)
            {
                localFolderResources = [];
                localFolderCacheContext = new SourceCacheContext();
                foreach (var source in LocalFolderFeeds)
                {
                    try
                    {
                        var repository = Repository.Factory.GetCoreV3(source.Source);
                        localFolderResources.Add((source.Source, repository.GetResourceAsync<FindPackageByIdResource>().GetAwaiter().GetResult()));
                    }
                    catch
                    {
                        // Source folder might not exist or be inaccessible
                    }
                }
            }

            Task.Run(async () =>
            {
                foreach (var (source, findPackageById) in localFolderResources)
                {
                    List<NuGetVersion> sourceVersions;
                    try
                    {
                        sourceVersions = findPackageById is LocalV2FindPackageByIdResource
                            ? GetVersionsFromFileNames(source, packageId)
                            : (await findPackageById.GetAllVersionsAsync(packageId, localFolderCacheContext, NativeLogger, CancellationToken.None).ConfigureAwait(false)).ToList();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var version in sourceVersions)
                    {
                        if (localBuildsOnly && !version.ToPackageVersion().IsLocalBuild)
                            continue;
                        // Satisfies, not a float-aware check: the content packs are prereleases (4.4.0-beta7-dev4).
                        if (wanted is not null && !wanted.Satisfies(version))
                            continue;
                        var identity = new PackageIdentity(packageId, version);
                        if (exclusivePackages.Contains(identity) && !IsExclusiveSource(source))
                            continue;

                        // Try the conventional file name first to avoid opening the package
                        var nupkgPath = Path.Combine(source, $"{packageId}.{version}.nupkg");
                        if (!File.Exists(nupkgPath))
                            nupkgPath = LocalFolderUtility.GetPackageV2(source, identity, NativeLogger)?.Path;
                        if (string.IsNullOrEmpty(nupkgPath) || !File.Exists(nupkgPath))
                            continue;

                        try
                        {
                            await MirrorLocalPackageAsync(source, identity, nupkgPath, InstallPath, ClientPolicyContext.GetClientPolicy(settings, NativeLogger), NativeLogger, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort: if extraction fails (locked file, etc.) fall through to whatever was already
                            // in the global cache.
                        }
                    }
                }
            }).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Extracts <paramref name="nupkgPath"/> into <paramref name="globalPackagesFolder"/>, unless the extracted copy there is
    /// as new as it or the same package, or the nupkg holds another package than <paramref name="identity"/>.
    /// </summary>
    /// <remarks>
    /// Other processes restore into the same folder: the package folder changes only under NuGet's lock of the package, which
    /// their extraction holds. A folder without its hash file is one they are extracting, or left unfinished: NuGet's own
    /// extraction waits for the first and completes the second. A copy a program runs from is kept until it is closed.
    /// </remarks>
    public static async Task MirrorLocalPackageAsync(string source, PackageIdentity identity, string nupkgPath, string globalPackagesFolder,
        ClientPolicyContext clientPolicyContext, NuGet.Common.ILogger logger, CancellationToken token)
    {
        var resolver = new VersionFolderPathResolver(globalPackagesFolder);
        var hashPath = resolver.GetHashPath(identity.Id, identity.Version);
        var nupkgWriteTime = File.GetLastWriteTimeUtc(nupkgPath);
        string? nupkgHash = null;
        // A copy of the installed nupkg, newer on disk only (such as a download of the same packages), is no other build
        bool IsStale() => File.Exists(hashPath) && File.GetLastWriteTimeUtc(hashPath) < nupkgWriteTime
            && File.ReadAllText(hashPath).Trim() != (nupkgHash ??= HashOf(nupkgPath));

        if (File.Exists(hashPath) && !IsStale())
            return;

        // The file name can mislead: Foo.1.2.0.0.nupkg may hold Foo.1 2.0.0, which must not replace Foo 1.2.0
        using (var reader = new PackageArchiveReader(nupkgPath))
        {
            if (!identity.Equals(reader.GetIdentity()))
                return;
        }

        if (IsStale())
        {
            // NuGet keeps an extracted package of the same version: a copy of an older build of it goes first
            var installPath = resolver.GetInstallPath(identity.Id, identity.Version);
            var replaceable = await ConcurrencyUtilities.ExecuteWithFileLockedAsync(resolver.GetPackageFilePath(identity.Id, identity.Version), _ =>
            {
                if (!IsStale())
                    return Task.FromResult(true);
                // Neither a delete nor NuGet's extraction can replace a DLL a program loaded
                if (IsInUse(installPath))
                    return Task.FromResult(false);
                try
                {
                    // The markers of a complete package first: a delete stopped by a file in use leaves an unfinished
                    // package, which a later extraction completes, not a complete-looking one with files missing
                    File.Delete(resolver.GetNupkgMetadataPath(identity.Id, identity.Version));
                    File.Delete(hashPath);
                    Directory.Delete(installPath, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A file opened since the check
                }
                return Task.FromResult(true);
            }, token).ConfigureAwait(false);
            if (!replaceable)
            {
                logger.LogWarning($"{identity} in {globalPackagesFolder} is in use: it is replaced by the build of {source} once the programs that use it are closed.");
                return;
            }
        }

        using var stream = File.OpenRead(nupkgPath);
        // The result holds the installed nupkg open
        using var result = await GlobalPackagesFolderUtility.AddPackageAsync(
            source: source,
            packageIdentity: identity,
            packageStream: stream,
            globalPackagesFolder: globalPackagesFolder,
            parentId: Guid.Empty,
            clientPolicyContext: clientPolicyContext,
            logger: logger,
            token: token).ConfigureAwait(false);
    }

    // As NuGet writes it in the .nupkg.sha512 file of an extracted package
    private static string HashOf(string nupkgPath)
    {
        using var stream = File.OpenRead(nupkgPath);
        return Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(stream));
    }

    // Whether a file of the folder can't be opened for writing, as a DLL a program loaded
    private static bool IsInUse(string folder)
    {
        if (!Directory.Exists(folder))
            return false;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Gets the versions of <paramref name="packageId"/> in a local folder from the names of its nupkgs, without opening them.
    /// Finds the files <see cref="LocalV2FindPackageByIdResource"/> would open: in the folder or one level down, with the same name rule.
    /// </summary>
    private List<NuGetVersion> GetVersionsFromFileNames(string source, string packageId)
    {
        var root = LocalFolderUtility.GetAndVerifyRootDirectory(source).FullName;
        if (!nupkgListings.TryGetValue(root, out var listing) || !listing.IsCurrent())
            nupkgListings[root] = listing = NupkgListing.Read(root);

        var prefix = packageId + ".";
        var versions = new List<NuGetVersion>();
        foreach (var fileName in listing.FileNames)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && LocalFolderUtility.GetVersionFromFileName(fileName, packageId, PackagingCoreConstants.NupkgExtension) is { } version)
                versions.Add(version);
        }
        return versions;
    }

    /// <summary>
    /// The nupkg file names of a local folder, read again once a file is added, removed or renamed there: that changes the
    /// write time of the folder that holds it.
    /// </summary>
    private sealed record NupkgListing(IReadOnlyList<(string Path, DateTime WriteTime)> Folders, IReadOnlyList<string> FileNames)
    {
        public static NupkgListing Read(string root)
        {
            // Write times first: a file added while the names are read makes the listing out of date
            var folders = Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = 0 })
                .Prepend(root)
                .Select(folder => (folder, Directory.GetLastWriteTimeUtc(folder)))
                .ToList();
            var fileNames = Directory.EnumerateFiles(root, "*" + PackagingCoreConstants.NupkgExtension, nupkgSearchOptions)
                .Select(Path.GetFileName)
                .OfType<string>()
                .ToList();
            return new NupkgListing(folders, fileNames);
        }

        public bool IsCurrent() => Folders.All(folder => Directory.GetLastWriteTimeUtc(folder.Path) == folder.WriteTime);
    }

    /// <summary>
    /// Name of variable used to hold the version of <paramref name="packageId"/>.
    /// </summary>
    /// <param name="packageId">The package Id.</param>
    /// <param name="packageVariablePrefix">The prefix for the version variable.</param>
    /// <returns>The name of the variable holding the version of <paramref name="packageId"/>.</returns>
    public static string GetPackageVersionVariable(string packageId, string packageVariablePrefix = "StridePackage")
    {
        ArgumentNullException.ThrowIfNull(packageId);
        var newPackageId = packageId.Replace(".", string.Empty);
        return packageVariablePrefix + newPackageId + "Version";
    }

    /// <summary>
    /// Lock to ensure atomicity of updates to the local repository.
    /// </summary>
    /// <returns>A Lock.</returns>
    /// <remarks>
    /// In Stride's own per-user folder, next to nugetdev: the processes that share the repository (the launcher, the
    /// CLI) don't share their current directory, which may not even be writable.
    /// </remarks>
    private static FileLock? GetLocalRepositoryLock()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "stride");
        Directory.CreateDirectory(directory);
        return FileLock.Wait(Path.Combine(directory, "nuget.lock"));
    }

    #region Manager
    /// <summary>
    /// Fetch, if not already downloaded, and install the package represented by
    /// (<paramref name="packageId"/>, <paramref name="version"/>).
    /// </summary>
    /// <remarks>It is safe to call it concurrently be cause we operations are done using the FileLock.</remarks>
    /// <param name="packageId">Name of package to install.</param>
    /// <param name="version">Version of package to install.</param>
    /// <param name="targetFrameworks">The target frameworks to restore.</param>
    /// <param name="progress">The progress reporter, if provided.</param>
    /// <param name="cancellationToken">Stops the restore, downloads included.</param>
    public async Task<NugetLocalPackage?> InstallPackage(string packageId, PackageVersion version, IEnumerable<string> targetFrameworks, ProgressReport? progress, CancellationToken cancellationToken = default)
    {
        using (GetLocalRepositoryLock())
        {
            currentProgressReport = progress;
            Interlocked.Exchange(ref downloadedBytes, 0);
            Interlocked.Exchange(ref startedDownloadBytes, 0);
            Interlocked.Exchange(ref lastReportTicks, 0);
            try
            {
                var installPath = SettingsUtility.GetGlobalPackagesFolder(settings);

                // Old version expects to be installed in GamePackages
                if (packageId == "Xenko" && version < new PackageVersion(3, 0, 0, 0) && oldRootDirectory != null)
                {
                    installPath = oldRootDirectory;
                }

                // Exactly this version: a bare version is ">=" to NuGet, which would silently take a higher one.
                var exactVersion = new VersionRange(version.ToNuGetVersion(), includeMinVersion: true, version.ToNuGetVersion(), includeMaxVersion: true);
                await RestorePackageCore(packageId, exactVersion, targetFrameworks, settings, installPath, "StrideLauncher", Path.Combine(Path.GetTempPath(), $"StrideLauncher-{packageId}-{version}"), OnPackageInstalled, cancellationToken, [.. sessionSources.Select(source => source.Source)]);

                if (packageId == "Xenko" && version < new PackageVersion(3, 0, 0, 0))
                {
                    UpdateTargetsHelper();
                }

                // Load the recently installed package
                var installedPackages = GetPackagesInstalled([packageId]);
                return installedPackages.FirstOrDefault(p => p.Version == version);
            }
            finally
            {
                currentProgressReport = null;
            }
        }

        void OnPackageInstalled(object? sender, PackageOperationEventArgs args)
        {
            var packageInstallPath = Path.Combine(args.InstallPath, "tools\\packageinstall.exe");
            if (File.Exists(packageInstallPath))
            {
                NugetPackageSettingUp?.Invoke(this, args);
                RunPackageInstall(packageInstallPath, "/install", currentProgressReport);
            }

            NugetPackageInstalled?.Invoke(sender, args);
        }
    }

    /// <summary>
    /// Restores exactly <paramref name="version"/> of a package and its dependencies into the global packages folder.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <param name="version">The package version to restore.</param>
    /// <param name="targetFrameworks">The target frameworks to restore.</param>
    /// <param name="settingsRoot">The directory whose NuGet settings to use; null for the default settings.</param>
    /// <param name="outputPath">The output path for the restore.</param>
    public Task<LockFile> RestorePackage(string packageId, PackageVersion version, IEnumerable<string> targetFrameworks, string? settingsRoot, string outputPath)
    {
        return RestorePackage(packageId, version, targetFrameworks, settingsRoot, outputPath, []);
    }

    /// <summary>
    /// Restores exactly <paramref name="version"/> of a package and its dependencies into the global packages folder, from the
    /// configured sources and from <paramref name="additionalSources"/> (local folders or feeds).
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <param name="version">The package version to restore.</param>
    /// <param name="targetFrameworks">The target frameworks to restore.</param>
    /// <param name="settingsRoot">The directory whose NuGet settings to use; null for the default settings.</param>
    /// <param name="outputPath">The output path for the restore.</param>
    /// <param name="additionalSources">More sources to restore from, after the configured ones.</param>
    [System.Diagnostics.CodeAnalysis.Experimental("STREXP002")]
    public async Task<LockFile> RestorePackage(string packageId, PackageVersion version, IEnumerable<string> targetFrameworks, string? settingsRoot, string outputPath, IReadOnlyList<string> additionalSources)
    {
        ArgumentNullException.ThrowIfNull(additionalSources);
        var restoreSettings = settingsRoot != null ? NuGet.Configuration.Settings.LoadDefaultSettings(settingsRoot) : settings;
        using (GetLocalRepositoryLock())
        {
            var exactVersion = new VersionRange(version.ToNuGetVersion(), includeMinVersion: true, version.ToNuGetVersion(), includeMaxVersion: true);
            return await RestorePackageCore(packageId, exactVersion, targetFrameworks, restoreSettings, SettingsUtility.GetGlobalPackagesFolder(restoreSettings), "StrideCompanionPackages", outputPath, null, CancellationToken.None, additionalSources);
        }
    }

    private async Task<LockFile> RestorePackageCore(string packageId, VersionRange version, IEnumerable<string> targetFrameworks, ISettings restoreSettings, string installPath, string projectName, string outputPath, EventHandler<PackageOperationEventArgs>? packageInstalled, CancellationToken cancellationToken, IReadOnlyList<string>? additionalSources = null)
    {
        ActivityCorrelationId.StartNew();

        // In case it's a package without any TFM (i.e. Visual Studio plugin), we still need to specify one
        var frameworks = targetFrameworks.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (frameworks.Count == 0)
            frameworks = ["net10.0"];

        // The synthetic project name must never collide with a dependency
        var projectPath = projectName + ".json";
        var spec = new PackageSpec()
        {
            Name = projectName,
            FilePath = projectPath,
            RestoreMetadata = new ProjectRestoreMetadata
            {
                ProjectPath = projectPath,
                ProjectName = projectName,
                ProjectStyle = ProjectStyle.PackageReference,
                ProjectUniqueName = projectPath,
                OutputPath = outputPath,
                OriginalTargetFrameworks = frameworks,
                ConfigFilePaths = restoreSettings.GetConfigFilePaths(),
                PackagesPath = installPath,
                Sources = [.. SettingsUtility.GetEnabledSources(restoreSettings), .. (additionalSources ?? []).Select(x => new PackageSource(x))],
                FallbackFolders = [.. SettingsUtility.GetFallbackPackageFolders(restoreSettings)]
            },
        };
        foreach (var targetFramework in frameworks)
        {
            var framework = NuGetFramework.Parse(targetFramework);
            spec.TargetFrameworks.Add(new TargetFrameworkInformation
            {
                // NuGet tells the frameworks of a restore apart by their alias, as the TargetFramework of a project
                TargetAlias = targetFramework,
                FrameworkName = framework,
                Dependencies =
                    [
                        new()
                        {
                            LibraryRange = new LibraryRange(packageId, version, LibraryDependencyTarget.Package),
                        }
                    ],
                PackagesToPrune = GetPackagesToPrune(framework),
            });
        }

        using (var context = new SourceCacheContext { MaxAge = DateTimeOffset.UtcNow })
        {
            context.IgnoreFailedSources = true;

            var dependencyGraphSpec = new DependencyGraphSpec();

            dependencyGraphSpec.AddProject(spec);

            dependencyGraphSpec.AddRestore(spec.RestoreMetadata.ProjectUniqueName);

            var requestProvider = new DependencyGraphSpecRequestProvider(new RestoreCommandProvidersCache(), dependencyGraphSpec);
            var restoreArgs = new RestoreArgs
            {
                AllowNoOp = true,
                CacheContext = context,
                CachingSourceProvider = new CachingSourceProvider(new PackageSourceProvider(restoreSettings)),
                Log = NativeLogger,
            };

            // Create requests from the arguments
            var requests = requestProvider.CreateRequests(restoreArgs).Result;

            // When an exclusive source is one of this restore, its packages are hidden in the others: for an exact version,
            // NuGet takes the first source that answers.
            var hideExclusivePackages = exclusivePackages.Count > 0 && spec.RestoreMetadata.Sources.Any(source => IsExclusiveSource(source.Source));

            // Route restore downloads through repositories whose HTTP stack reports byte progress
            // (DownloadProgressHandlerProvider, wired in NugetSourceRepositoryProvider).
            var progressSources = spec.RestoreMetadata.Sources
                .Select(source => hideExclusivePackages && !IsExclusiveSource(source.Source)
                    ? sourceRepositoryProvider.CreateRepositoryWithout(source, exclusivePackages)
                    : sourceRepositoryProvider.CreateRepository(source))
                .ToList();
            var providersCache = new RestoreCommandProvidersCache();

            LockFile? lockFile = null;
            foreach (var request in requests)
            {
                // Limit concurrency to avoid timeout
                request.Request.MaxDegreeOfConcurrency = 4;
                request.Request.DependencyProviders = providersCache.GetOrCreate(
                    installPath,
                    spec.RestoreMetadata.FallbackFolders.ToList(),
                    progressSources,
                    context,
                    NativeLogger);

                var command = new RestoreCommand(request.Request);

                // Act
                var result = await command.ExecuteAsync(cancellationToken);

                if (!result.Success)
                {
                    var unresolved = result.RestoreGraphs.SelectMany(g => g.Unresolved).Select(u => u.ToString()).Distinct();
                    var messages = (result.LockFile?.LogMessages ?? []).Where(m => m.Level >= LogLevel.Warning).Select(m => m.Message);
                    throw new InvalidOperationException($"Could not restore package {packageId} {version}: unresolved [{string.Join(", ", unresolved)}]{string.Concat(messages.Select(m => Environment.NewLine + m))}");
                }
                lockFile = result.LockFile;
                var toInstall = result.RestoreGraphs.Last().Install;
                NugetRestoreInstalling?.Invoke(toInstall.Count);
                if (packageInstalled != null)
                {
                    var installed = 0;
                    foreach (var install in toInstall)
                    {
                        var package = result.LockFile.Libraries.FirstOrDefault(x => x.Name == install.Library.Name && x.Version == install.Library.Version);
                        if (package != null)
                        {
                            var packagePath = Path.Combine(installPath, package.Path);
                            packageInstalled(this, new PackageOperationEventArgs(new PackageName(install.Library.Name, install.Library.Version.ToPackageVersion()), packagePath));
                        }
                        currentProgressReport?.ReportInstalled(++installed, toInstall.Count);
                    }
                }
            }

            return lockFile ?? throw new InvalidOperationException($"Could not restore package {packageId}");
        }
    }

    /// <summary>
    /// Gets the packages that a restore for <paramref name="framework"/> leaves out because the framework provides them, as the SDK does.
    /// </summary>
    /// <remarks>
    /// The list is the one the SDK gave for the framework of this assembly, so it applies to that framework and the later ones, which still
    /// provide those packages.
    /// </remarks>
    private static IReadOnlyDictionary<string, PrunePackageReference> GetPackagesToPrune(NuGetFramework framework)
    {
        var (listFramework, packages) = packagesToPrune.Value;
        return framework.Framework == listFramework.Framework && framework.Version >= listFramework.Version
            ? packages
            : ImmutableDictionary<string, PrunePackageReference>.Empty;
    }

    // The build writes the PrunePackageReference items of this project in PackagesToPrune.txt (Stride.Core.Packages.csproj).
    private static readonly Lazy<(NuGetFramework Framework, IReadOnlyDictionary<string, PrunePackageReference> Packages)> packagesToPrune = new(() =>
    {
        var assembly = typeof(NugetStore).Assembly;
        var framework = NuGetFramework.Parse(assembly.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName);
        var packages = new Dictionary<string, PrunePackageReference>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StreamReader(assembly.GetManifestResourceStream("PackagesToPrune.txt")!);
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf('|');
            packages[line[..separator]] = PrunePackageReference.Create(line[..separator], line[(separator + 1)..]);
        }
        return (framework, packages);
    });

    /// <summary>
    /// Uninstall <paramref name="package"/>, while still keeping the downloaded file in the cache.
    /// </summary>
    /// <remarks>It is safe to call it concurrently be cause we operations are done using the FileLock.</remarks>
    /// <param name="package">Package to uninstall.</param>
    /// <param name="progress">The progress reporter, if provided.</param>
    public async Task UninstallPackage(NugetPackage package, ProgressReport? progress)
    {
        await GuardUninstall([package]);
        await UninstallPackageUnguarded(package, progress);
    }

    /// <summary>
    /// Uninstalls <paramref name="packages"/>, like <see cref="UninstallPackage"/>, with a single <see cref="UninstallGuard"/> call for all of them.
    /// </summary>
    /// <param name="packages">Packages to uninstall.</param>
    /// <param name="progress">Called before each package is uninstalled, with the count uninstalled so far and the total.</param>
    /// <param name="runPackageTools">
    /// Whether to run a package's <c>tools\packageinstall.exe /uninstall</c>, as the launcher does for Stride's own
    /// packages. Template packages are content and never run one.
    /// </param>
    public async Task UninstallPackages(IReadOnlyList<NugetPackage> packages, Action<int, int>? progress, bool runPackageTools = true)
    {
        await GuardUninstall(packages);
        for (var i = 0; i < packages.Count; i++)
        {
            progress?.Invoke(i, packages.Count);
            await UninstallPackageUnguarded(packages[i], null, runPackageTools);
        }
    }

    // Before the repository lock: the guard may wait on the user.
    private async Task GuardUninstall(IReadOnlyList<NugetPackage> packages)
    {
        if (UninstallGuard is not { } guard)
            return;

        var guarded = packages
            .Select(package => (package, path: GetInstalledPath(package.Id, package.Version)))
            .Where(x => x.path is not null)
            .Select(x => new PackageOperationEventArgs(new PackageName(x.package.Id, x.package.Version), x.path!))
            .ToList();
        if (guarded.Count > 0 && !await guard(guarded))
            throw new OperationCanceledException(packages.Count == 1 ? $"Uninstalling {packages[0].Id} {packages[0].Version} was cancelled." : $"Uninstalling {packages.Count} packages was cancelled.");
    }

    private async Task UninstallPackageUnguarded(NugetPackage package, ProgressReport? progress, bool runPackageTools = true)
    {
        using (GetLocalRepositoryLock())
        {
            currentProgressReport = progress;
            try
            {
                var identity = new PackageIdentity(package.Id, package.Version.ToNuGetVersion());

                // First, as its folder may be gone already: a dev package its checkout's build invalidated in the NuGet
                // cache still has a restore.
                DeleteResolverRestore(package.Id, package.Version);

                // Not installed (anymore): nothing to remove. A folder without NuGet's integrity files counts as not
                // installed too, such as a local build's package its checkout invalidated until the next restore.
                var installPath = GetInstalledPath(identity.Id, identity.Version.ToPackageVersion());
                if (installPath is null)
                    return;

                // Notify that uninstallation started.
                if (runPackageTools)
                    OnPackageUninstalling(this, new PackageOperationEventArgs(new PackageName(package.Id, package.Version), installPath));
                else
                    NugetPackageUninstalling?.Invoke(this, new PackageOperationEventArgs(new PackageName(package.Id, package.Version), installPath));

                var projectContext = new EmptyNuGetProjectContext()
                {
                    ActionType = NuGetActionType.Uninstall,
                    PackageExtractionContext = new PackageExtractionContext(PackageSaveMode.Defaultv3, XmlDocFileSaveMode.Skip, null, NativeLogger),
                };

                // Simply delete the installed package and its .nupkg installed in it.
                await Task.Run(() => FileSystemUtility.DeleteDirectorySafe(installPath, true, projectContext));

                // Notify that uninstallation completed.
                OnPackageUninstalled(this, new PackageOperationEventArgs(new PackageName(package.Id, package.Version), installPath));
                //currentProgressReport = progress;
                //try
                //{
                //    manager.UninstallPackage(package.IPackage);
                //}
                //finally
                //{
                //    currentProgressReport = null;
                //}

                if (package.Id == "Xenko" && package.Version < new PackageVersion(3, 0, 0, 0))
                {
                    UpdateTargetsHelper();
                }
            }
            finally
            {
                currentProgressReport = null;
            }
        }

        void OnPackageUninstalling(object? sender, PackageOperationEventArgs args)
        {
            NugetPackageUninstalling?.Invoke(sender, args);

            try
            {
                var packageInstallPath = Path.Combine(args.InstallPath, "tools\\packageinstall.exe");
                if (File.Exists(packageInstallPath))
                {
                    RunPackageInstall(packageInstallPath, "/uninstall", currentProgressReport);
                }
            }
            catch (Exception)
            {
                // We mute errors during uninstall since they are usually non-fatal (OTOH, if we don't catch the exception, the NuGet package isn't uninstalled, which is probably not what we want)
                // If we really wanted to deal with them at some point, we should use another mechanism than exception (i.e. log)
            }
        }

        void OnPackageUninstalled(object? sender, PackageOperationEventArgs args)
        {
            NugetPackageUninstalled?.Invoke(sender, args);
        }

    }

    /// <summary>
    /// Find the installed package <paramref name="packageId"/> using <paramref name="version"/> if not null, otherwise the <paramref name="constraintProvider"/> if specified.
    /// If no constraints are specified, the first found entry, whatever it means for NuGet, is used.
    /// </summary>
    /// <param name="packageId">Name of the package.</param>
    /// <param name="version">The version range.</param>
    /// <param name="constraintProvider">The package constraint provider.</param>
    /// <param name="allowPrereleaseVersions">if set to <c>true</c> [allow prelease version].</param>
    /// <param name="allowUnlisted">if set to <c>true</c> [allow unlisted].</param>
    /// <returns>A Package matching the search criterion or null if not found.</returns>
    /// <exception cref="ArgumentNullException">packageIdentity</exception>
    /// <returns></returns>
    public NugetPackage? FindLocalPackage(string packageId, PackageVersion? version = null, ConstraintProvider? constraintProvider = null, bool allowPrereleaseVersions = true, bool allowUnlisted = false)
    {
        var versionRange = new PackageVersionRange(version);
        return FindLocalPackage(packageId, versionRange, constraintProvider, allowPrereleaseVersions, allowUnlisted);
    }

    /// <summary>
    /// Find the installed package <paramref name="packageId"/> using the version <paramref name="versionRange"/> if not null, otherwise the <paramref name="constraintProvider"/> if specified.
    /// If no constraints are specified, the first found entry, whatever it means for NuGet, is used.
    /// </summary>
    /// <param name="packageId">Name of the package.</param>
    /// <param name="versionRange">The version range.</param>
    /// <param name="constraintProvider">The package constraint provider.</param>
    /// <param name="allowPrereleaseVersions">if set to <c>true</c> [allow prelease version].</param>
    /// <param name="allowUnlisted">if set to <c>true</c> [allow unlisted].</param>
    /// <returns>A Package matching the search criterion or null if not found.</returns>
    /// <exception cref="ArgumentNullException">packageIdentity</exception>
    /// <returns></returns>
    public NugetLocalPackage? FindLocalPackage(string packageId, PackageVersionRange? versionRange = null, ConstraintProvider? constraintProvider = null, bool allowPrereleaseVersions = true, bool allowUnlisted = false)
    {
        // if an explicit version is specified, disregard the 'allowUnlisted' argument
        // and always allow unlisted packages.
        if (versionRange != null)
        {
            allowUnlisted = true;
        }
        else if (!allowUnlisted && (constraintProvider?.HasConstraints != true))
        {
            // Simple case, we just get the most recent version based on `allowPrereleaseVersions`.
            return GetPackagesInstalled([packageId]).FirstOrDefault(p => allowPrereleaseVersions || string.IsNullOrEmpty(p.Version.SpecialVersion));
        }

        if (constraintProvider != null)
        {
            versionRange = constraintProvider.GetConstraint(packageId) ?? versionRange;
        }

        // The range is the mirror filter too: local-folder sources give up only what this lookup could use.
        var packages = versionRange is { MinVersion: { } exactVersion, IsMinInclusive: true, IsMaxInclusive: true } && exactVersion == versionRange.MaxVersion
            ? GetExactLocalPackages(packageId, versionRange, exactVersion)
            : GetLocalPackages(packageId, versionRange);

        if (!allowUnlisted)
        {
            packages = packages.Where(p => p.Listed);
        }

        if (versionRange != null)
        {
            packages = packages.Where(p => versionRange.Contains(p.Version));
        }
        return packages?.FirstOrDefault(p => allowPrereleaseVersions || string.IsNullOrEmpty(p.Version.SpecialVersion));
    }

    /// <summary>
    /// The copies of one version that <see cref="GetLocalPackages"/> would give, without reading the other installed versions.
    /// </summary>
    private List<NugetLocalPackage> GetExactLocalPackages(string packageId, PackageVersionRange versionRange, PackageVersion version)
    {
        SyncLocalFolderSources(packageId, versionRange, localBuildsOnly: false);

        var res = new List<NugetLocalPackage>();
        foreach (var installPath in new[] { InstallPath, oldRootDirectory })
        {
            // oldRootDirectory might be null
            if (installPath != null && LocalFolderUtility.GetPackageV3(installPath, packageId, version.ToNuGetVersion(), NativeLogger) is { } package
                && TryCreateLocalPackage(package) is { } localPackage)
                res.Add(localPackage);
        }

        return res;
    }

    /// <summary>
    /// Find available packages from source ith Ids matching <paramref name="packageIds"/>.
    /// </summary>
    /// <param name="packageIds">List of package Ids we are looking for.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A list of packages matching <paramref name="packageIds"/> or an empty list if none is found.</returns>
    public async Task<IEnumerable<NugetServerPackage>> FindSourcePackages(IReadOnlyCollection<string> packageIds, CancellationToken cancellationToken)
    {
        var repositories = PackageSources.Select(sourceRepositoryProvider.CreateRepository).ToArray();
        // All ids at once: each is a round trip to every source, and the launcher's version list waits on them
        var results = await Task.WhenAll(packageIds.Select(async packageId =>
        {
            var res = new List<NugetServerPackage>();
            await FindSourcePackagesByIdHelper(packageId, res, repositories, cancellationToken);
            return res;
        }));
        return results.SelectMany(x => x).ToList();
    }

    /// <summary>
    /// Find available packages from source with Id matching <paramref name="packageId"/>.
    /// </summary>
    /// <param name="packageId">Id of package we are looking for.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A list of packages matching <paramref name="packageId"/> or an empty list if none is found.</returns>
    public async Task<IEnumerable<NugetServerPackage>> FindSourcePackagesById(string packageId, CancellationToken cancellationToken)
    {
        var repositories = PackageSources.Select(sourceRepositoryProvider.CreateRepository).ToArray();
        var res = new List<NugetServerPackage>();
        await FindSourcePackagesByIdHelper(packageId, res, repositories, cancellationToken);
        return res;
    }

    /// <summary>
    /// Downloads exactly <paramref name="version"/> of <paramref name="packageId"/> from the package source
    /// <paramref name="source"/> into <paramref name="destinationFile"/>, without installing it.
    /// </summary>
    /// <returns>Whether the source has that version; when it has not, no file is left.</returns>
    public async Task<bool> DownloadPackageFile(string packageId, PackageVersion version, string source, string destinationFile, CancellationToken cancellationToken)
    {
        var packageSource = PackageSources.FirstOrDefault(candidate => string.Equals(candidate.Source, source, StringComparison.OrdinalIgnoreCase)) ?? new PackageSource(source);
        var repository = sourceRepositoryProvider.CreateRepository(packageSource);
        var resource = await repository.GetResourceAsync<FindPackageByIdResource>(cancellationToken);
        using var sourceCacheContext = new SourceCacheContext();
        bool found;
        await using (var stream = File.Create(destinationFile))
        {
            found = await resource.CopyNupkgToStreamAsync(packageId, version.ToNuGetVersion(), stream, sourceCacheContext, NativeLogger, cancellationToken);
        }
        if (!found)
            File.Delete(destinationFile);
        return found;
    }

    /// <summary>
    /// Adds the package file <paramref name="nupkgPath"/> to the global packages folder as it is: no dependency is
    /// restored and no <c>tools\packageinstall.exe</c> runs.
    /// </summary>
    /// <returns>
    /// What happened: added; already installed with the same content (nothing changes); or installed with other content
    /// (nothing changes either, the installed copy stays).
    /// </returns>
    public async Task<PackageFileAddition> AddPackageFile(string packageId, PackageVersion version, string nupkgPath, CancellationToken cancellationToken)
    {
        var identity = new PackageIdentity(packageId, version.ToNuGetVersion());
        var resolver = new VersionFolderPathResolver(InstallPath);
        using (GetLocalRepositoryLock())
        {
            var installedNupkg = resolver.GetPackageFilePath(identity.Id, identity.Version);
            if (File.Exists(resolver.GetHashPath(identity.Id, identity.Version)) && File.Exists(installedNupkg))
                return SameContent(installedNupkg, nupkgPath) ? PackageFileAddition.AlreadyInstalled : PackageFileAddition.InstalledWithOtherContent;

            await using var stream = File.OpenRead(nupkgPath);
            // The result holds the installed nupkg open
            using var result = await GlobalPackagesFolderUtility.AddPackageAsync(
                source: Path.GetDirectoryName(Path.GetFullPath(nupkgPath)),
                packageIdentity: identity,
                packageStream: stream,
                globalPackagesFolder: InstallPath,
                parentId: Guid.Empty,
                clientPolicyContext: ClientPolicyContext.GetClientPolicy(settings, NativeLogger),
                logger: NativeLogger,
                token: cancellationToken);
            return PackageFileAddition.Added;
        }

        static bool SameContent(string first, string second)
        {
            using var firstStream = File.OpenRead(first);
            using var secondStream = File.OpenRead(second);
            return firstStream.Length == secondStream.Length
                && System.Security.Cryptography.SHA256.HashData(firstStream).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(secondStream));
        }
    }

    private async Task FindSourcePackagesByIdHelper(string packageId, List<NugetServerPackage> resultList, SourceRepository[] repositories, CancellationToken cancellationToken)
    {
        using var sourceCacheContext = new SourceCacheContext { MaxAge = DateTimeOffset.UtcNow };
        foreach (var repo in repositories)
        {
            try
            {
                var metadataResource = await repo.GetResourceAsync<PackageMetadataResource>(CancellationToken.None);
                var metadataList = await metadataResource.GetMetadataAsync(packageId, true, true, sourceCacheContext, NativeLogger, cancellationToken);
                foreach (var metadata in metadataList)
                {
                    if (metadata.IsListed)
                        resultList.Add(new NugetServerPackage(metadata, repo.PackageSource.Source));
                }
            }
            catch (FatalProtocolException)
            {
                // Ignore 404/403 etc... (invalid sources)
            }
        }
    }

    private static readonly HttpClient NuspecHttpClient = new(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });

    /// <summary>
    /// Gets the commit a package of a feed was built from (<c>&lt;repository commit="..."&gt;</c> of its nuspec), or null when
    /// the feed or the nuspec doesn't say. Only its nuspec is downloaded, from the package base address of the feed.
    /// </summary>
    public async Task<string?> GetRepositoryCommitAsync(NugetServerPackage package, CancellationToken cancellationToken)
    {
        try
        {
            var repository = sourceRepositoryProvider.CreateRepository(new PackageSource(package.Source));
            var serviceIndex = await repository.GetResourceAsync<ServiceIndexResourceV3>(cancellationToken);
            var baseAddress = serviceIndex?.GetServiceEntryUri(ServiceTypes.PackageBaseAddress);
            if (baseAddress is null)
                return null;

            var id = package.Id.ToLowerInvariant();
            var version = package.NuGetVersion.ToNormalizedString().ToLowerInvariant();
            var nuspecUri = new Uri($"{baseAddress.AbsoluteUri.TrimEnd('/')}/{id}/{version}/{id}.nuspec");
            using var response = await NuspecHttpClient.GetAsync(nuspecUri, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new NuspecReader(stream).GetRepositoryMetadata()?.Commit is { Length: > 0 } commit ? commit : null;
        }
        // Best effort, whatever goes wrong (a timeout is a TaskCanceledException), unless the caller cancels
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Look for available packages from source containing <paramref name="searchTerm"/> in either the Id or description of the package.
    /// </summary>
    /// <param name="searchTerm">Term used for search.</param>
    /// <param name="allowPrereleaseVersions">Are we looking in pre-release versions too?</param>
    /// <returns>A list of packages matching <paramref name="searchTerm"/>.</returns>
    public async Task<IQueryable<NugetPackage>> SourceSearch(string searchTerm, bool allowPrereleaseVersions)
    {
        var repositories = PackageSources.Select(sourceRepositoryProvider.CreateRepository).ToArray();
        var res = new List<NugetPackage>();
        foreach (var repo in repositories)
        {
            try
            {
                var searchResource = await repo.GetResourceAsync<PackageSearchResource>(CancellationToken.None);

                if (searchResource != null)
                {
                    var searchResults = await searchResource.SearchAsync(searchTerm, new SearchFilter(includePrerelease: false), 0, 0, NativeLogger, CancellationToken.None);

                    if (searchResults != null)
                    {
                        var packages = searchResults.ToArray();

                        foreach (var package in packages)
                        {
                            if (package.IsListed)
                                res.Add(new NugetServerPackage(package, repo.PackageSource.Source));
                        }
                    }
                }
            }
            catch (FatalProtocolException)
            {
                // Ignore 404/403 etc... (invalid sources)
            }
        }
        return res.AsQueryable();
    }

    /// <summary>
    /// Returns updates for packages from the repository
    /// </summary>
    /// <param name="packageName">Package to look for updates</param>
    /// <param name="includePrerelease">Indicates whether to consider prerelease updates.</param>
    /// <param name="includeAllVersions">Indicates whether to include all versions of an update as opposed to only including the latest version.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns></returns>
    public async Task<IEnumerable<NugetPackage>> GetUpdates(PackageName packageName, bool includePrerelease, bool includeAllVersions, CancellationToken cancellationToken)
    {
        var resolutionContext = new ResolutionContext(
           DependencyBehavior.Lowest,
           includePrerelease,
           true,
           includeAllVersions ? VersionConstraints.None : VersionConstraints.ExactMajor | VersionConstraints.ExactMinor);

        var repositories = PackageSources.Select(sourceRepositoryProvider.CreateRepository).ToArray();

        var res = new List<NugetPackage>();
        using (var context = new SourceCacheContext { MaxAge = DateTimeOffset.UtcNow })
        {
            foreach (var repo in repositories)
            {
                try
                {
                    var metadataResource = await repo.GetResourceAsync<PackageMetadataResource>(cancellationToken);
                    var metadataList = await metadataResource.GetMetadataAsync(packageName.Id, includePrerelease, includeAllVersions, context, NativeLogger, cancellationToken);
                    foreach (var metadata in metadataList)
                    {
                        if (metadata.IsListed)
                            res.Add(new NugetServerPackage(metadata, repo.PackageSource.Source));
                    }
                }
                catch (FatalProtocolException)
                {
                    // Ignore 404/403 etc... (invalid sources)
                }
            }
        }
        return res;
    }

    /// <summary>
    /// Downloads the file of exactly <paramref name="version"/> of <paramref name="packageId"/> from <paramref name="source"/>,
    /// as the source has it, to <paramref name="path"/>, without installing it. Returns false when the source doesn't have it.
    /// </summary>
    /// <param name="source">A source of the store, such as <see cref="NugetServerPackage.Source"/>; its credentials are used.</param>
    /// <param name="progress">Called as the file downloads, with the bytes downloaded so far and the size of the file (0 while unknown).</param>
    public async Task<bool> DownloadPackageFileAsync(string source, string packageId, PackageVersion version, string path, Action<long, long>? progress, CancellationToken cancellationToken)
    {
        var packageSource = PackageSources.FirstOrDefault(x => x.Source == source) ?? new PackageSource(source);
        // A repository of its own, not the cached one of the source: its downloads report to this call alone.
        var repository = new SourceRepository(packageSource, [new Lazy<INuGetResourceProvider>(() => new DownloadProgressHandlerProvider(new FileDownloadProgress(progress))), .. Repository.Provider.GetCoreV3()]);
        var resource = await repository.GetResourceAsync<FindPackageByIdResource>(cancellationToken);
        using var cacheContext = new SourceCacheContext { NoCache = true, DirectDownload = true };
        bool found;
        await using (var file = File.Create(path))
            found = await resource.CopyNupkgToStreamAsync(packageId, version.ToNuGetVersion(), file, cacheContext, NativeLogger, cancellationToken);
        if (!found)
            File.Delete(path);
        return found;
    }

    private sealed class FileDownloadProgress(Action<long, long>? progress) : INugetDownloadProgress
    {
        private long downloaded;
        private long total;

        public void DownloadStarted(long length) => Interlocked.Add(ref total, length);

        public void DownloadAdvanced(long bytesRead) => progress?.Invoke(Interlocked.Add(ref downloaded, bytesRead), Interlocked.Read(ref total));

        public void DownloadCompleted() => progress?.Invoke(Interlocked.Read(ref downloaded), Interlocked.Read(ref total));
    }
    #endregion


    /// <summary>
    /// Clean all temporary files created thus far during store operations.
    /// </summary>
    public void PurgeCache()
    {
    }

    public string GetRealPath(NugetLocalPackage package) => GetRealPath(package.Path, package.Id, package.Version);

    /// <summary>
    /// The folder that holds the assets of <paramref name="packageId"/> installed at <paramref name="packagePath"/>: the
    /// checkout project a dev-redirect package stands for, else the package folder itself.
    /// </summary>
    public static string GetRealPath(string packagePath, string packageId, PackageVersion version)
    {
        if (IsDevRedirectPackage(packagePath, packageId, version))
        {
            // Legacy dev-redirect (<3.1): a "<Id>.redirect" file holds the source directory directly.
            if (version < new PackageVersion(3, 1, 0, 0))
            {
                var realPath = File.ReadAllText(GetRedirectFile(packagePath, packageId));
                if (!Directory.Exists(realPath))
                    throw new DirectoryNotFoundException();
                return realPath;
            }

            // Modern dev-redirect stub: resolve the in-tree source project directory from the
            // build/<Id>.props the stub generator emitted, so the asset compiler reads assets and
            // shader source straight from the checkout instead of the (asset-less) stub.
            var sourceDir = TryGetDevRedirectProjectDirectory(packagePath, packageId);
            if (sourceDir != null)
                return sourceDir;
        }

        return packagePath;
    }

    /// <summary>
    /// The checkout project directory a dev-redirect stub installed at <paramref name="packagePath"/> stands for,
    /// or null when the folder isn't such a stub (no <c>build/&lt;Id&gt;.props</c> naming a project directory).
    /// The stub itself carries no assets: they, and the shader sources, live in that directory.
    /// </summary>
    public static string? TryGetDevRedirectProjectDirectory(string packagePath, string packageId)
    {
        var props = LoadDevRedirectProps(packagePath, packageId);
        if (props is null)
            return null;

        var dir = GetDevRedirectValue(props, "StrideDevProjectDirectory");
        if (string.IsNullOrEmpty(dir))
            return null;

        if (dir.Contains("$(StrideDevRoot)"))
        {
            var root = GetDevRedirectValue(props, "StrideDevRoot");
            if (string.IsNullOrEmpty(root))
                return null;
            dir = dir.Replace("$(StrideDevRoot)", root);
        }

        dir = dir.Replace('/', Path.DirectorySeparatorChar);
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// The build output (<c>bin/&lt;StrideDevConfiguration&gt;</c>) of the checkout project a dev-redirect stub installed at
    /// <paramref name="packagePath"/> stands for, or null when the folder isn't such a stub or the project isn't built.
    /// A stub drops the tools/ closure of a tool package, so a tool of a dev version runs from there.
    /// </summary>
    public static string? TryGetDevRedirectOutputDirectory(string packagePath, string packageId)
    {
        var projectDirectory = TryGetDevRedirectProjectDirectory(packagePath, packageId);
        var props = LoadDevRedirectProps(packagePath, packageId);
        if (projectDirectory is null || props is null)
            return null;

        var outputDirectory = Path.Combine(projectDirectory, "bin", GetDevRedirectConfiguration(props));
        return Directory.Exists(outputDirectory) ? outputDirectory : null;
    }

    /// <summary>
    /// The configuration (<c>StrideDevConfiguration</c>) whose build a dev-redirect stub installed at
    /// <paramref name="packagePath"/> stands for, or null when the folder isn't such a stub.
    /// </summary>
    public static string? TryGetDevRedirectConfiguration(string packagePath, string packageId)
    {
        var props = LoadDevRedirectProps(packagePath, packageId);
        return props is not null && !string.IsNullOrEmpty(GetDevRedirectValue(props, "StrideDevProjectDirectory"))
            ? GetDevRedirectConfiguration(props)
            : null;
    }

    /// <summary>
    /// The checkout's builds of the assemblies a dev-redirect stub installed at <paramref name="packagePath"/> stands for, the
    /// files a game of this checkout builds against (the stub keeps the copy packed with it): one per graphics API that was
    /// built for a graphics-dependent assembly. Empty when the folder isn't such a stub or nothing is built.
    /// </summary>
    public static List<string> GetDevRedirectAssemblies(string packagePath, string packageId)
    {
        var assemblies = new List<string>();
        var props = LoadDevRedirectProps(packagePath, packageId);
        if (props is null || GetDevRedirectValue(props, "StrideDevRedirect") != "true")
            return assemblies;

        var root = GetDevRedirectValue(props, "StrideDevRoot") ?? string.Empty;
        var configuration = GetDevRedirectConfiguration(props);
        var hintPaths = props.Descendants(props.Name.Namespace + "Reference").Select(x => x.Element(props.Name.Namespace + "HintPath")?.Value.Trim());
        foreach (var hintPath in hintPaths.Where(x => !string.IsNullOrEmpty(x)))
        {
            var path = hintPath!
                .Replace("$(StrideDevRoot)", root)
                .Replace("$(StrideDevConfiguration)", configuration)
                .Replace('/', Path.DirectorySeparatorChar);
            if (path.Contains("$(StrideGraphicsApi)", StringComparison.Ordinal))
            {
                foreach (var api in new[] { "Direct3D11", "Direct3D12", "Vulkan", "OpenGL", "OpenGLES" })
                {
                    var candidate = path.Replace("$(StrideGraphicsApi)", api);
                    if (File.Exists(candidate))
                        assemblies.Add(candidate);
                }
            }
            else if (File.Exists(path))
            {
                assemblies.Add(path);
            }
        }
        return assemblies;
    }

    /// <summary>
    /// The root element of the <c>build/&lt;Id&gt;.props</c> that a dev-redirect stub installed at <paramref name="packagePath"/>
    /// carries, or null when the folder has no such file or it isn't XML.
    /// </summary>
    private static XElement? LoadDevRedirectProps(string packagePath, string packageId)
    {
        var propsPath = Path.Combine(packagePath, "build", $"{packageId}.props");
        if (!File.Exists(propsPath))
            return null;

        try
        {
            return XDocument.Load(propsPath).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The value of the first property or item metadata named <paramref name="name"/> in a dev-redirect stub's props, or null.
    /// </summary>
    private static string? GetDevRedirectValue(XElement props, string name)
        => props.Descendants(props.Name.Namespace + name).FirstOrDefault()?.Value.Trim();

    private static string GetDevRedirectConfiguration(XElement props)
        => GetDevRedirectValue(props, "StrideDevConfiguration") is { Length: > 0 } configuration ? configuration : "Debug";

    public string GetRedirectFile(NugetLocalPackage package) => GetRedirectFile(package.Path, package.Id);

    private static string GetRedirectFile(string packagePath, string packageId) => Path.Combine(packagePath, $"{packageId}.redirect");

    public bool IsDevRedirectPackage(NugetLocalPackage package) => IsDevRedirectPackage(package.Path, package.Id, package.Version);

    private static bool IsDevRedirectPackage(string packagePath, string packageId, PackageVersion version)
    {
        return version < new PackageVersion(3, 1, 0, 0)
            ? File.Exists(GetRedirectFile(packagePath, packageId))
            : IsDevVersion(version);
    }

    /// <summary>
    /// Deletes the restore the NuGet resolver made of a dev version when it was started: built again under the same
    /// version, it would otherwise start with the old dependency graph, as a no-op restore. A release keeps its
    /// dependencies, so its restore stays valid and is left.
    /// </summary>
    /// <param name="packageId">The package id.</param>
    /// <param name="version">The package version.</param>
    /// <param name="resolverCacheRoot">The folder of the restores, or null for the one the resolver uses.</param>
    /// <returns>The number of restore folders deleted.</returns>
    public static int DeleteResolverRestore(string packageId, PackageVersion version, string? resolverCacheRoot = null)
    {
        if (!IsDevVersion(version))
            return 0;

        // As the resolver names it: 4.5.0-dev, where a PackageVersion converted to NuGet keeps four parts (4.5.0.0-dev)
        return NuGetResolverCache.Delete(packageId, version.ToNuGetVersion().ToNormalizedString(), resolverCacheRoot);
    }

    /// <summary>
    /// Gets whether <paramref name="version"/> is the version of a local build: its label has a dev part, as in
    /// 4.5.0-dev, 4.5.0-dev3, 4.5.0-beta8-dev3 or a fork's 4.5.0-mystudio-dev3. A local build can be built again under the
    /// same version.
    /// </summary>
    public static bool IsDevVersion(PackageVersion version)
    {
        return version.SpecialVersion?.Split('-').Any(x => x.StartsWith("dev", StringComparison.Ordinal) && x.Skip(3).All(char.IsAsciiDigit)) == true;
    }

    public bool IsDevRedirectPackage(NugetServerPackage package) => IsDevVersion(package.Version);

    void INugetDownloadProgress.DownloadStarted(long length)
    {
        Interlocked.Add(ref startedDownloadBytes, length);
    }

    void INugetDownloadProgress.DownloadAdvanced(long bytesRead)
    {
        Interlocked.Add(ref downloadedBytes, bytesRead);
        // Throttle UI updates to ~250ms; chunk reads fire far more often than that.
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastReportTicks) < 250)
            return;
        Interlocked.Exchange(ref lastReportTicks, now);
        ReportDownloadProgress();
    }

    void INugetDownloadProgress.DownloadCompleted()
    {
        // Not throttled: the final count stays shown while the package is extracted.
        Interlocked.Exchange(ref lastReportTicks, Environment.TickCount64);
        ReportDownloadProgress();
    }

    private void ReportDownloadProgress()
    {
        var bytes = Interlocked.Read(ref downloadedBytes);
        NugetDownloadProgress?.Invoke(bytes);
        currentProgressReport?.ReportDownloaded(bytes);
    }

    /// <summary>
    /// Deletes a package's cached download (<c>nupkg_{id}.{version}.dat</c>) from NuGet's HTTP cache. NuGet keeps
    /// these indefinitely with no size limit, so removing them on uninstall reclaims space (Stride packages are
    /// large and updated often). Best-effort; only touches the exact package given.
    /// </summary>
    public void DeleteHttpCacheCopy(string packageId, PackageVersion version)
    {
        try
        {
            var httpCache = NuGetEnvironment.GetFolderPath(NuGetFolderPath.HttpCacheDirectory);
            if (!Directory.Exists(httpCache))
                return;
            var fileName = $"nupkg_{packageId.ToLowerInvariant()}.{version}.dat";
            foreach (var file in Directory.EnumerateFiles(httpCache, fileName, SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch { /* in use / permission; skip */ }
            }
        }
        catch { /* best-effort */ }
    }

    private static void RunPackageInstall(string packageInstall, string arguments, ProgressReport? progress)
    {
        // Run packageinstall.exe
        using var process = Process.Start(new ProcessStartInfo(packageInstall, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(packageInstall),
        }) ?? throw new InvalidOperationException($"Could not start install package process [{packageInstall}] with options {arguments}");
        var errorOutput = new StringBuilder();

        process.OutputDataReceived += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
            {
                var matches = powerShellProgressRegex.Match(args.Data);
                if (matches.Success && int.TryParse(matches.Groups[1].Value, out var percentageResult))
                {
                    // Report progress
                    progress?.UpdateProgress(ProgressAction.Install, percentageResult);
                }
                else
                {
                    lock (process)
                    {
                        errorOutput.AppendLine(args.Data);
                    }
                }
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
            {
                // Save errors
                lock (process)
                {
                    errorOutput.AppendLine(args.Data);
                }
            }
        };

        // Process output and wait for exit
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();

        // Check exit code
        var exitCode = process.ExitCode;
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Error code {exitCode} while running install package process [{packageInstall}]\n\n" + errorOutput);
        }
    }

    // Used only for Stride 1.x and 2.x
    private void UpdateTargetsHelper()
    {
        if (oldRootDirectory == null)
            return;

        // Get latest package only for each MainPackageIds (up to 2.x)
        var strideOldPackages = GetLocalPackages("Xenko").Where(package => package.Tags?.Contains("internal") != true).Where(x => x.Version.Version.Major < 3).ToList();

        // Generate target file
        var targetGenerator = new TargetGenerator(this, strideOldPackages, "SiliconStudioPackage");
        var targetFileContent = targetGenerator.TransformText();
        var targetFile = Path.Combine(oldRootDirectory, @"Targets\SiliconStudio.Common.targets");

        var targetFilePath = Path.GetDirectoryName(targetFile);

        // Make sure directory exists
        if (targetFilePath != null && !Directory.Exists(targetFilePath))
            Directory.CreateDirectory(targetFilePath);

        File.WriteAllText(targetFile, targetFileContent, Encoding.UTF8);
    }

    private class PackagePathResolverV3 : PackagePathResolver
    {
        private readonly VersionFolderPathResolver pathResolver;

        public PackagePathResolverV3(string rootDirectory) : base(rootDirectory, true)
        {
            pathResolver = new VersionFolderPathResolver(rootDirectory);
        }

        public override string GetPackageDirectoryName(PackageIdentity packageIdentity)
        {
            return pathResolver.GetPackageDirectory(packageIdentity.Id, packageIdentity.Version);
        }

        public override string GetPackageFileName(PackageIdentity packageIdentity)
        {
            return pathResolver.GetPackageFileName(packageIdentity.Id, packageIdentity.Version);
        }

        public override string GetInstallPath(PackageIdentity packageIdentity)
        {
            return pathResolver.GetInstallPath(packageIdentity.Id, packageIdentity.Version);
        }

        public override string? GetInstalledPath(PackageIdentity packageIdentity)
        {
            var installPath = GetInstallPath(packageIdentity);
            var installPackagePath = GetInstalledPackageFilePath(packageIdentity);
            return File.Exists(installPackagePath) ? installPath : null;
        }

        public override string? GetInstalledPackageFilePath(PackageIdentity packageIdentity)
        {
            var installPath = GetInstallPath(packageIdentity);
            var installPackagePath = Path.Combine(installPath, packageIdentity.ToString().ToLower() + PackagingCoreConstants.NupkgExtension);
            return File.Exists(installPackagePath) ? installPackagePath : null;
        }
    }

    [GeneratedRegex(@"\[ProgressReport:\s*(\d*)%\]")]
    private static partial Regex GetPowerShellProgressRegex();
}
