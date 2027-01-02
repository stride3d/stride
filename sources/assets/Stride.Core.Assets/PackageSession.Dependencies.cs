// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Commands;
using NuGet.DependencyResolver;
using NuGet.ProjectModel;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Packages;
using Stride.Core.Yaml;

namespace Stride.Core.Assets;

partial class PackageSession
{
    // Cache to avoid loading the same project multiple times
    private readonly Dictionary<string, Microsoft.Build.Evaluation.Project> projectLoadCache = new(StringComparer.OrdinalIgnoreCase);
    // Track projects being processed to avoid infinite recursion
    private readonly HashSet<string> processingProjects = new(StringComparer.OrdinalIgnoreCase);
    // Set when LoadMissingDependencies restored the solution, or the projects without a solution file, once up front, so the
    // per-project restore below can be skipped (kept only as a fallback after a failed restore or an upgrade).
    private bool dependenciesRestoredUpFront;
    // The projects whose restore up front failed: restored again when their dependencies load
    private readonly HashSet<SolutionProject> unrestoredProjects = [];
    // During a session load, the files of the projects that the dependency phase evaluated as they are now (after the
    // restore): the asset listing that follows reads them instead of evaluating the projects again
    private Dictionary<string, Package.ProjectFiles>? loadProjectFiles;

    /// <summary>
    /// Locates the build manifest of the project a dev-redirect stub stands for: the one of the stub's configuration,
    /// which the game and the editor run, else the newest one. Returns null when none exists (the project hasn't been
    /// built in manifest mode).
    /// </summary>
    /// <param name="projectFile">The project in the checkout.</param>
    /// <param name="stubDirectory">The installed package folder of the stub, or null when unknown.</param>
    /// <param name="isStubConfiguration">False when the manifest is known to come from another configuration.</param>
    private static string? FindDevRedirectManifest(string projectFile, string? stubDirectory, out bool isStubConfiguration)
    {
        var configuration = stubDirectory is not null
            ? NugetStore.TryGetDevRedirectConfiguration(stubDirectory, Path.GetFileNameWithoutExtension(projectFile))
            : null;
        var manifestFile = FindNewestManifest(projectFile, configuration);
        isStubConfiguration = configuration is null || manifestFile is not null;
        return manifestFile ?? FindNewestManifest(projectFile);
    }

    /// <summary>
    /// The newest <c>&lt;project&gt;.sdbuild</c> under the project's <c>obj/</c>, of <paramref name="configuration"/> only
    /// when given. The platforms of a configuration list the same <c>ProjectAssets</c>, so any of them serves.
    /// </summary>
    private static string? FindNewestManifest(string projectFile, string? configuration = null)
    {
        var objDirectory = Path.Combine(Path.GetDirectoryName(projectFile)!, "obj", configuration ?? "");
        if (!Directory.Exists(objDirectory))
            return null;

        var manifestName = Path.GetFileNameWithoutExtension(projectFile) + AssetBuildManifest.FileExtension;
        return Directory.EnumerateFiles(objDirectory, manifestName, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    /// <summary>
    /// Populates <see cref="Package.PrecomputedProjectAssets"/> from a build manifest so the dev-redirect
    /// package's project assets (shaders) load from source with no MSBuild evaluation.
    /// </summary>
    /// <returns>The manifest, or null when it could not be parsed.</returns>
    private static AssetBuildManifest? LoadProjectAssetsFromManifest(Package package, string projectFile, string manifestFile)
    {
        package.PrecomputedProjectAssets = [];

        AssetBuildManifest manifest;
        try
        {
            manifest = YamlSerializer.Load<AssetBuildManifest>(manifestFile);
        }
        catch
        {
            return null;
        }

        var manifestDirectory = Path.GetDirectoryName(manifestFile)!;
        var projectDirectory = new UDirectory(Path.GetDirectoryName(projectFile)!);
        package.RootNamespace ??= manifest.RootNamespace;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.ProjectAssets)
        {
            if (item.Path is null)
                continue;
            var filePath = new UFile(Path.GetFullPath(Path.Combine(manifestDirectory, item.Path.ToOSPath())));
            if (!seen.Add(filePath.FullPath))
                continue;
            var link = item.Link is not null ? UPath.Combine(projectDirectory, item.Link) : null;
            package.PrecomputedProjectAssets.Add(new PackageLoadingAssetFile(filePath, projectDirectory) { Link = link });
        }
        return manifest;
    }

    /// <summary>
    /// The assemblies a dev-redirect package loads: its stub ships a copy of each assembly the checkout builds, taken
    /// when the stub was made. The checkout's build replaces that copy (the game builds against it too, through the
    /// stub's targets), so the session runs what the game runs and a rebuild reaches it; the other assemblies of the
    /// package (a bundled dependency) stay. Without a manifest of the stub's configuration (null), the game runs the
    /// stub's copies, and so does the session.
    /// </summary>
    private static List<string> WithDevBuildAssemblies(IEnumerable<string> packageAssemblies, AssetBuildManifest? manifest, string? manifestFile)
    {
        var devBuilt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (manifest is not null && manifestFile is not null)
        {
            var manifestDirectory = Path.GetDirectoryName(manifestFile)!;
            foreach (var assembly in manifest.HostAssemblies)
            {
                var path = Path.GetFullPath(Path.Combine(manifestDirectory, assembly.ToOSPath()));
                if (File.Exists(path))
                    devBuilt.TryAdd(Path.GetFileName(path), path);
            }
        }
        return packageAssemblies.Select(x => devBuilt.GetValueOrDefault(Path.GetFileName(x)) ?? x).ToList();
    }

    private async Task PreLoadPackageDependencies(ILogger log, SolutionProject project, PackageLoadParameters loadParameters)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(loadParameters);

        bool packageDependencyErrors = false;
        // Tracks whether an upgrade rewrote this project's references, or those of a project it references,
        // requiring a fresh restore even when the up-front solution restore already ran.
        bool referencesUpgraded = false;

        var package = project.Package;

        // TODO: Remove and recheck Dependencies Ready if some secondary packages are removed?
        if (package.State >= PackageState.DependenciesReady)
            return;

        // A project that references it, or a later load of the missing references, gets here again
        if (IsUpgradeEnded(package))
            return;

        // Avoid processing the same project multiple times
        var projectPath = project.FullPath.ToOSPath();
        if (!processingProjects.Add(projectPath))
            return;

        // Whether msProject is out of date: a restore since its evaluation changes the files it imports
        var restoredSinceEvaluation = false;

        try
        {
            log.Verbose($"Process dependencies for {project.Name}...");

            var packageReferences = new Dictionary<string, PackageVersionRange>();
            // The upgrades of the projects it references, which it gets for the upgraders it has no package reference of its own to
            var referencedPackageUpgrades = new List<PendingPackageUpgrade>();

            // Check if there is any package upgrade to do
            var pendingPackageUpgrades = new List<PendingPackageUpgrade>();
            pendingPackageUpgradesPerPackage.Add(package, pendingPackageUpgrades);

            // Load project information once and cache it
            Microsoft.Build.Evaluation.Project? msProject = null;
            try
            {
                msProject = LoadOrGetCachedProject(projectPath, loadParameters);

                var packageVersion = msProject.GetPropertyValue("PackageVersion");
                if (!string.IsNullOrEmpty(packageVersion))
                    package.Meta.Version = new PackageVersion(packageVersion);

                project.TargetPath = msProject.GetPropertyValue("TargetPath");
                project.AssemblyProcessorSerializationHashFile = msProject.GetProperty("StrideAssemblyProcessorSerializationHashFile")?.EvaluatedValue;
                if (project.AssemblyProcessorSerializationHashFile != null)
                    project.AssemblyProcessorSerializationHashFile = Path.Combine(Path.GetDirectoryName(projectPath), project.AssemblyProcessorSerializationHashFile);
                // The session package name stays csproj-derived (it keys dependency matching); the authored
                // sdpkg name only serves as the namespace identity below.
                var authoredName = package.FullPath is not null && File.Exists(package.FullPath) ? package.Meta.Name : null;
                package.AuthoredName ??= authoredName;
                package.Meta.Name = (msProject.GetProperty("PackageId") ?? msProject.GetProperty("AssemblyName"))?.EvaluatedValue ?? package.Meta.Name;

                // Build-property declarations (the package kind, the companions with their replacements) are
                // resolved by the build into the manifest; a project never built declares none yet
                var manifestFile = FindNewestManifest(projectPath);
                if (manifestFile is not null)
                {
                    try
                    {
                        package.SetCompanionDeclarations(YamlSerializer.Load<AssetBuildManifest>(manifestFile), Path.GetDirectoryName(manifestFile)!);
                    }
                    catch (Exception ex)
                    {
                        log.Warning($"Could not read the build manifest [{manifestFile}] of [{project.Name}]", ex);
                    }
                }

                project.Type = VSProjectHelper.GetProjectTypeFromProject(msProject);
                var targetFrameworks = msProject.GetPropertyValue("TargetFrameworks");
                project.TargetFrameworks = targetFrameworks.Length > 0 ? targetFrameworks : msProject.GetPropertyValue("TargetFramework");
                project.IsCompanionProject = msProject.GetPropertyValue("StridePackageKind").Length > 0;

                // Explicit StrideContainsAssetTypes opt-in/opt-out for editor/compiler assembly loading (null = default).
                // Imported values are ignored: the targets of the Stride packages restored before an upgrade set
                // another default (before 4.5.9, every project, executables included).
                var containsAssetTypesProperty = msProject.GetProperty(SolutionProject.ContainsAssetTypesProperty);
                if (containsAssetTypesProperty is { IsImported: false } && bool.TryParse(containsAssetTypesProperty.EvaluatedValue, out var containsAssetTypes))
                    project.ContainsAssetTypes = containsAssetTypes;

                // Asset URL namespace + using declarations (no SDK default exists, so imported values
                // are deliberate authoring, e.g. Directory.Build.props)
                var assetNamespace = msProject.GetPropertyValue(SolutionProject.AssetNamespaceProperty);
                project.AssetNamespace = PackageContainer.ResolveAssetNamespace(assetNamespace, authoredName ?? package.Meta.Name);
                foreach (var usingItem in msProject.GetItems(SolutionProject.AssetNamespaceUsingItem))
                    AssetNamespaceUsings.Add(usingItem.EvaluatedInclude);

                // Note: Platform might be incorrect if Stride is not restored yet (it won't include Stride targets)
                // Also, if already set, don't try to query it again
                if (project.Type == ProjectType.Executable && project.Platform == PlatformType.Shared)
                    project.Platform = VSProjectHelper.GetPlatformTypeFromProject(msProject) ?? PlatformType.Shared;

                foreach (var packageReference in msProject.GetItems("PackageReference").ToList())
                {
                    if (packageReference.HasMetadata("Version") && PackageVersionRange.TryParse(packageReference.GetMetadataValue("Version"), out var packageRange))
                        packageReferences[packageReference.EvaluatedInclude] = UpgradeRangeOf(project, packageRange);
                }

                // Process project references recursively (must be sequential due to MSBuild limitations)
                project.ReferencedProjects.Clear();
                foreach (var projectReference in msProject.GetItems("ProjectReference").ToList())
                {
                    var projectFile = new UFile(Path.Combine(Path.GetDirectoryName(projectPath), projectReference.EvaluatedInclude));
                    if (File.Exists(projectFile))
                    {
                        var referencedProject = Projects.OfType<SolutionProject>().FirstOrDefault(x => x.FullPath == new UFile(projectFile));
                        if (referencedProject != null)
                        {
                            // Process referenced projects sequentially (MSBuild doesn't support parallel evaluation)
                            await PreLoadPackageDependencies(log, referencedProject, loadParameters);
                            project.ReferencedProjects.Add(referencedProject);

                            // Get package upgrader from dependency
                            if (pendingPackageUpgradesPerPackage.TryGetValue(referencedProject.Package, out var dependencyPackageUpgraders))
                            {
                                // The referenced project is upgraded, so restore this project too: its restore output also
                                // lists the packages of the referenced project. Without a new restore, it keeps their old
                                // versions, and the session uses those when they are newer (e.g. switching to an older local build).
                                if (dependencyPackageUpgraders.Count > 0)
                                    referencesUpgraded = true;
                                referencedPackageUpgrades.AddRange(dependencyPackageUpgraders);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log.Error($"Unexpected exception while loading project [{projectPath}]", ex);
            }

            foreach (var packageReference in packageReferences)
            {
                var dependencyName = packageReference.Key;
                var dependencyVersion = packageReference.Value;

                var packageUpgrader = AssetRegistry.GetPackageUpgrader(dependencyName);
                if (packageUpgrader != null)
                {
                    // Check if this upgrader has already been added due to another package reference
                    if (pendingPackageUpgrades.Any(pendingPackageUpgrade => pendingPackageUpgrade.PackageUpgrader == packageUpgrader))
                        continue;

                    // Check if upgrade is necessary: references raised by hand are upgraded from the version the last upgrade recorded
                    var editorVersion = packageUpgrader.Attribute.UpdatedVersionRange.MinVersion;
                    var raisedByHandFrom = msProject is not null ? FindRaisedByHandFrom(package, msProject, packageUpgrader, dependencyVersion.MinVersion, loadParameters) : null;
                    var versionStatus = packageUpgrader.CheckVersion(dependencyVersion.MinVersion);
                    if (versionStatus == ProjectVersionStatus.Current && raisedByHandFrom is null)
                    {
                        // A record behind these references, not a hand bump: the user chose to upgrade from the references, or
                        // gave a version at or above them to start from
                        if (msProject is not null && VSProjectHelper.GetUpgradeRecordVersion(msProject, packageUpgrader.Attribute.Name) is { } record
                            && PackageVersion.TryParse(record, out var recordVersion) && recordVersion.Version < dependencyVersion.MinVersion.Version
                            && PackageLoadParameters.ShouldUpgrade(RequestPackageUpgrade(package, [], loadParameters, log)))
                            CountStepsDoneByHand(project, packageUpgrader, dependencyVersion.MinVersion, loadParameters, log);
                        continue;
                    }
                    // A project on a newer version is never downgraded, unless it's a switch (see IsVersionSwitch)
                    if (versionStatus == ProjectVersionStatus.TooNew)
                    {
                        // References raised by hand above this editor: the record says how far the upgrades went, so going
                        // back below them is safe
                        if (msProject is not null && VSProjectHelper.GetUpgradeRecordVersion(msProject, packageUpgrader.Attribute.Name) is { } recorded
                            && PackageVersion.TryParse(recorded, out var recordedVersion) && recordedVersion.Version < dependencyVersion.MinVersion.Version)
                        {
                            var putBack = recordedVersion.Version < editorVersion.Version ? $"the upgrade from [{recordedVersion}] is then offered" : "it then opens as it is";
                            log.Error($"The package references of project [{project.Name}] to [{dependencyName}] were raised by hand to [{dependencyVersion.MinVersion}], newer than this editor's [{editorVersion}], and its [{packageUpgrader.Attribute.Name}] upgrade record says [{recordedVersion}]: no upgrade ran past [{recordedVersion}]. To use [{dependencyVersion.MinVersion}], open it with Stride [{dependencyVersion.MinVersion}] or newer (the Stride launcher installs it). To stay on [{editorVersion}], put its package references back to [{editorVersion}] or lower and open it again: {putBack}.");
                        }
                        else
                            log.Error($"Project [{project.Name}] uses [{dependencyName}] version [{dependencyVersion.MinVersion}], newer than this editor's [{editorVersion}]: open it with version [{dependencyVersion.MinVersion}] or newer");
                        return;
                    }
                    if (versionStatus == ProjectVersionStatus.Downgrade)
                        log.Warning($"Project [{project.Name}] moves [{dependencyName}] to an older version, from [{dependencyVersion.MinVersion}] to [{editorVersion}]: it may not load correctly, and upgrades can run again when it goes back to a newer version");

                    if (versionStatus == ProjectVersionStatus.TooOld)
                    {
                        // Throw an exception, because the package update is not allowed and can't be done
                        throw new InvalidOperationException($"Upgrading project [{project.Name}] to use [{dependencyName}] from version [{dependencyVersion}] to [{packageUpgrader.Attribute.UpdatedVersionRange.MinVersion}] is not supported (supported only from version [{packageUpgrader.Attribute.PackageMinimumVersion}]");
                    }

                    if (raisedByHandFrom is not null)
                    {
                        log.Info($"The package references of project [{project.Name}] to [{dependencyName}] were raised by hand to [{dependencyVersion}], but its [{packageUpgrader.Attribute.Name}] upgrade record says [{raisedByHandFrom}]: upgrading it from [{raisedByHandFrom}] to [{editorVersion}] will be required");
                        pendingPackageUpgrades.Add(new PendingPackageUpgrade(packageUpgrader, new PackageDependency(dependencyName, new PackageVersionRange(raisedByHandFrom)), null) { RaisedByHandTo = dependencyVersion.MinVersion });
                        continue;
                    }

                    log.Info($"Upgrading project [{project.Name}] to use [{dependencyName}] from version [{dependencyVersion}] to [{packageUpgrader.Attribute.UpdatedVersionRange.MinVersion}] will be required");

                    pendingPackageUpgrades.Add(new PendingPackageUpgrade(packageUpgrader, new PackageDependency(dependencyName, dependencyVersion), null));
                }
            }

            // Its own references name the version its code was written for: an executable gets Stride through its game library
            var ownUpgraders = packageReferences.Keys.Select(AssetRegistry.GetPackageUpgrader).ToHashSet();
            foreach (var referencedPackageUpgrade in referencedPackageUpgrades)
            {
                // Cloned: once upgraded, each instance has its Dependency.Version tested and updated
                if (!ownUpgraders.Contains(referencedPackageUpgrade.PackageUpgrader) && !pendingPackageUpgrades.Any(x => x.PackageUpgrader == referencedPackageUpgrade.PackageUpgrader))
                    pendingPackageUpgrades.Add(referencedPackageUpgrade.Clone());
            }

            // Without an upgrade pending, the steps an upgrade kept unfinished left can run again now. Those that changed the
            // project change what it restores and evaluates.
            if (pendingPackageUpgrades.Count == 0 && msProject is not null)
            {
                ContinueUnfinishedUpgrade(package, upgradePending: false, loadParameters, log);
                if (UpgradeReport.Projects.FirstOrDefault(x => x.ProjectFullPath == project.FullPath)?.Upgraders.Any(x => x.IsRetry && x.Steps.Any(step => step.ChangedFiles.Count > 0)) == true)
                {
                    referencesUpgraded = true;
                    msProject = LoadOrGetCachedProject(projectPath, loadParameters);
                }
            }

            if (pendingPackageUpgrades.Count > 0)
            {
                if (IsUpgradeStopped(project, pendingPackageUpgrades, log))
                    return;

                // Need upgrades, let's ask user confirmation
                var upgradeAllowed = RequestPackageUpgrade(package, pendingPackageUpgrades, loadParameters, log);

                if (PackageLoadParameters.ShouldUpgrade(upgradeAllowed) && UpgradesFromReferences(package))
                {
                    // From the references raised by hand: an upgrade from them, or none when they are at this version
                    foreach (var pending in pendingPackageUpgrades.Where(x => x.RaisedByHandTo is not null).ToList())
                    {
                        var references = pending.RaisedByHandTo!;
                        CountStepsDoneByHand(project, pending.PackageUpgrader, references, loadParameters, log);
                        pendingPackageUpgrades.Remove(pending);
                        if (references != pending.PackageUpgrader.Attribute.UpdatedVersionRange.MinVersion)
                            pendingPackageUpgrades.Add(new PendingPackageUpgrade(pending.PackageUpgrader, new PackageDependency(pending.Dependency.Name, new PackageVersionRange(references)), null));
                    }
                }
                else if (!PackageLoadParameters.ShouldUpgrade(upgradeAllowed)
                    && pendingPackageUpgrades.All(x => x.RaisedByHandTo is { } references && references == x.PackageUpgrader.Attribute.UpdatedVersionRange.MinVersion))
                {
                    // References raised by hand up to this version: the project loads as it is, as before its upgrade was asked
                    log.Warning($"Project [{project.Name}] is not upgraded: the upgrade steps between its upgrade record and its package references didn't run, and its build warns about them.");
                    pendingPackageUpgrades.Clear();
                }
                else if (!PackageLoadParameters.ShouldUpgrade(upgradeAllowed))
                {
                    log.Error($"Necessary package migration for [{package.Meta.Name}] has not been allowed");
                    refusedUpgrades.Add(package);
                    return;
                }

                // Perform pre assembly load upgrade - reuse cached project
                foreach (var pendingPackageUpgrade in pendingPackageUpgrades)
                {
                    var expectedVersion = pendingPackageUpgrade.PackageUpgrader.Attribute.UpdatedVersionRange?.MinVersion?.ToString();

                    // Update NuGet references using cached project
                    try
                    {
                        msProject ??= LoadOrGetCachedProject(projectPath, loadParameters);
                        var isProjectDirty = false;

                        foreach (var packageReference in msProject.GetItems("PackageReference").ToList())
                        {
                            if (packageReference.EvaluatedInclude == pendingPackageUpgrade.Dependency.Name && packageReference.GetMetadataValue("Version") != expectedVersion)
                            {
                                packageReference.SetMetadataValue("Version", expectedVersion);
                                isProjectDirty = true;
                            }
                        }

                        if (isProjectDirty)
                        {
                            UpgradeBackup?.Snapshot(projectPath);
                            VSProjectHelper.Save(msProject);
                            referencesUpgraded = true;
                        }
                    }
                    catch (Exception e)
                    {
                        ReportOf(this, package, pendingPackageUpgrade)?.AddFailure("Update the package references", e.Message);
                        log.Error($"Could not upgrade the package references of [{project.FullPath.GetFileName()}].", e);
                        failedUpgrades.Add(package);
                        return;
                    }

                    var packageUpgrader = pendingPackageUpgrade.PackageUpgrader;
                    var dependencyPackage = pendingPackageUpgrade.DependencyPackage;
                    var report = ReportOf(this, package, pendingPackageUpgrade);
                    if (!packageUpgrader.UpgradeBeforeAssembliesLoaded(loadParameters, package.Session, log, package, pendingPackageUpgrade.Dependency, dependencyPackage))
                    {
                        // A step that failed reported itself
                        if (report is not null && report.Steps.All(x => x.Status != UpgradeStepStatus.Failed))
                            report.AddFailure("Upgrade the project before its assemblies load");
                        log.Error($"Error while upgrading package [{package.Meta.Name}] for [{pendingPackageUpgrade.Dependency.Name}] from version [{pendingPackageUpgrade.Dependency.Version}] to [{expectedVersion}].");
                        failedUpgrades.Add(package);
                        return;
                    }
                }
            }

            // Real nuget restore. Also runs when this project's restore output is missing — e.g. a library just
            // added to the solution that the up-front restore didn't cover.
            var assetsFile = msProject?.GetPropertyValue("ProjectAssetsFile");
            var restoreOutputMissing = string.IsNullOrEmpty(assetsFile) || !File.Exists(assetsFile);
            if (loadParameters.AutoCompileProjects && (!dependenciesRestoredUpFront || unrestoredProjects.Contains(project) || referencesUpgraded || restoreOutputMissing))
            {
                log.Verbose($"Restore NuGet packages for {project.Name}...");
                try
                {
                    await VSProjectHelper.RestoreNugetPackages(log, project.FullPath, loadParameters.AllowUpgradeDowngradeRestore);
                }
                catch (InvalidOperationException)
                {
                    // The restore logged its errors; the project still loads, with what its last restore left
                    log.Error($"Could not restore the NuGet packages of [{project.Name}]: its dependencies may be missing or out of date.");
                }
                restoredSinceEvaluation = true;
            }

            // If platform was unknown, check it again using cached project
            if (project.Type == ProjectType.Executable && project.Platform == PlatformType.Shared)
            {
                try
                {
                    // Reload project after NuGet restore to get updated platform info
                    ClearCachedProject(projectPath);
                    msProject = LoadOrGetCachedProject(projectPath, loadParameters);
                    restoredSinceEvaluation = false;
                    project.Platform = VSProjectHelper.GetPlatformTypeFromProject(msProject) ?? PlatformType.Shared;
                }
                catch (Exception ex)
                {
                    log.Error($"Unexpected exception while loading project [{projectPath}]", ex);
                }
            }

            // The asset listing evaluates the project with the default configuration and no extra property: the same evaluation
            // when the load uses them too (SkipInvalidConfigurations only sets the severity of a message). An upgrade may change
            // the project before the listing.
            if (loadProjectFiles is not null && msProject is not null && !restoredSinceEvaluation && pendingPackageUpgrades.Count == 0
                && loadParameters.BuildConfiguration == "Debug" && (loadParameters.ExtraCompileProperties is null || loadParameters.ExtraCompileProperties.Count == 0))
            {
                try
                {
                    loadProjectFiles[projectPath] = Package.ReadProjectFiles(msProject);
                }
                catch (Exception ex)
                {
                    // The listing evaluates the project again, and reports what fails there
                    log.Verbose($"Could not read the files of project [{projectPath}]: {ex.Message}");
                }
            }

            UpdateDependencies(project, true, true);

            // 1. Load store package
            LoadDependencyPackages(log, project, loadParameters);

            // 3. Update package state
            if (!packageDependencyErrors)
            {
                package.State = PackageState.DependenciesReady;
            }
        }
        finally
        {
            processingProjects.Remove(projectPath);
        }
    }

    // Adds to a session without a solution file the projects that its projects reference, as a solution lists them: they are then
    // restored and their code migrated with the others, and each one is upgraded before the projects that reference it.
    // Otherwise they would join through the restore of the projects that reference them, which keep the old packages.
    private void AddReferencedProjects(ILogger log, PackageLoadParameters loadParameters)
    {
        // Note: list grows as referenced projects are added
        for (var i = 0; i < Projects.Count; i++)
        {
            if (Projects[i] is not SolutionProject { FullPath: { } fullPath } project || project.Package.State >= PackageState.DependenciesReady)
                continue;
            var projectPath = fullPath.ToOSPath();
            if (!File.Exists(projectPath))
                continue;
            Microsoft.Build.Evaluation.Project msProject;
            try
            {
                msProject = LoadOrGetCachedProject(projectPath, loadParameters);
            }
            catch (Exception)
            {
                // A project that can't be evaluated is left to its load to report
                continue;
            }

            foreach (var projectReference in msProject.GetItems("ProjectReference").ToList())
            {
                var referencedPath = new UFile(Path.Combine(Path.GetDirectoryName(projectPath)!, projectReference.EvaluatedInclude));
                if (!SupportedProgrammingLanguages.IsProjectExtensionSupported(Path.GetExtension(referencedPath.ToOSPath()).ToLowerInvariant())
                    || !File.Exists(referencedPath) || Projects.OfType<SolutionProject>().Any(x => x.FullPath == referencedPath))
                    continue;
                Projects.Add(LoadProject(log, referencedPath.ToOSPath(), loadParameters));
            }
        }
    }

    /// <summary>
    /// Loads the packages of <paramref name="project"/>'s flattened dependencies that the session does not have yet.
    /// </summary>
    private void LoadDependencyPackages(ILogger log, SolutionProject project, PackageLoadParameters loadParameters)
    {
        foreach (var projectDependency in project.FlattenedDependencies)
        {
            // Make all the assemblies known to the container to ensure that later assembly loads succeed
            foreach (var assembly in projectDependency.Assemblies)
                AssemblyContainer.RegisterDependency(assembly);

            var loadedPackage = packages.Find(projectDependency);
            if (loadedPackage == null)
            {
                string? file = null;
                switch (projectDependency.Type)
                {
                    case DependencyType.Project:
                        if (SupportedProgrammingLanguages.IsProjectExtensionSupported(Path.GetExtension(projectDependency.MSBuildProject).ToLowerInvariant()))
                            file = UPath.Combine(project.FullPath.GetFullDirectory(), (UFile)projectDependency.MSBuildProject);
                        break;
                    case DependencyType.Package:
                        // The restore's packages folder can be another than the user's (globalPackagesFolder in a nuget.config).
                        // A dev package of a checkout is a stub without assets: they are in its project.
                        file = projectDependency.PackageDirectory is { } packageDirectory
                            ? PackageStore.FindPackageFile(NugetStore.GetRealPath(packageDirectory, projectDependency.Name, projectDependency.Version), projectDependency.Name)
                            : PackageStore.Instance.GetPackageFileName(projectDependency.Name, new PackageVersionRange(projectDependency.Version), constraintProvider);
                        break;
                }

                if (file != null && File.Exists(file))
                {
                    PackageContainer loadedProject;

                    // A Package-type dependency whose .sdpkg sits next to a .csproj is a dev-redirect to
                    // the in-tree source (a real nupkg ships its .sdpkg under stride/ with no sibling
                    // .csproj). Load it as a read-only external package: its assets/shaders are read live
                    // from source, but it must NOT become an editable SolutionProject — that would add the
                    // engine project to the consumer's .sln, force a full MSBuild evaluation per engine
                    // package on every session load, and wire dependency write-back into the engine source
                    // csproj. Project assets come from the build manifest (.sdbuild), not MSBuild.
                    var devRedirectProject = projectDependency.Type == DependencyType.Package
                        ? Path.ChangeExtension(file, ".csproj")
                        : null;
                    var isStubConfiguration = false;
                    var manifestFile = devRedirectProject != null && File.Exists(devRedirectProject)
                        ? FindDevRedirectManifest(devRedirectProject, projectDependency.PackageDirectory, out isStubConfiguration)
                        : null;

                    if (manifestFile != null)
                    {
                        var devPackage = Package.LoadRaw(log, file);
                        devPackage.AuthoredName ??= devPackage.Meta.Name;
                        devPackage.Meta.Name = projectDependency.Name;
                        devPackage.Meta.Version = projectDependency.Version;
                        var devManifest = LoadProjectAssetsFromManifest(devPackage, devRedirectProject!, manifestFile);
                        if (devManifest is not null)
                            devPackage.SetCompanionDeclarations(devManifest, Path.GetDirectoryName(manifestFile)!);

                        var devContainer = new StandalonePackage(devPackage) { IsDevRedirectPackage = true };
                        // Same namespace surface as a real nupkg (whose packed sdpkg stores the
                        // resolved name): the csproj-driven declarations come from the manifest,
                        // the identity from the authored sdpkg
                        devContainer.AssetNamespace = PackageContainer.ResolveAssetNamespace(devManifest?.AssetNamespace, devPackage.AuthoredName ?? devPackage.Meta.Name);
                        devContainer.Assemblies.AddRange(WithDevBuildAssemblies(projectDependency.Assemblies, isStubConfiguration ? devManifest : null, manifestFile));
                        // The consumer's flattened graph already covers this package's dependencies; mark it
                        // ready so we don't recurse the whole engine project tree into the session.
                        devPackage.State = PackageState.DependenciesReady;
                        loadedProject = devContainer;
                    }
                    else
                    {
                        // No build manifest (e.g. engine not built in manifest mode): fall back to the
                        // legacy load so assets still resolve, accepting the .sln/MSBuild cost.
                        loadedProject = LoadProject(log, file, loadParameters);
                        loadedProject.Package.Meta.Name = projectDependency.Name;
                        loadedProject.Package.Meta.Version = projectDependency.Version;

                        if (projectDependency.Type == DependencyType.Package && loadedProject is SolutionProject)
                            loadedProject.Package.State = PackageState.DependenciesReady;

                        if (loadedProject is StandalonePackage standalonePackage)
                            standalonePackage.Assemblies.AddRange(projectDependency.Assemblies);
                    }

                    Projects.Add(loadedProject);

                    loadedPackage = loadedProject.Package;
                }
                else if (projectDependency.Type == DependencyType.Package)
                {
                    var declared = LoadDevRedirectDeclarations(projectDependency);
                    if (declared != null)
                    {
                        Projects.Add(declared);
                        loadedPackage = declared.Package;
                    }
                }
            }

            if (loadedPackage != null)
                projectDependency.Package = loadedPackage;
        }
    }

    /// <summary>
    /// After a dependency was added and the projects restored: reads every project's dependencies again (a project
    /// referencing the changed one gets them too) and loads what the session does not have yet, their packages as a
    /// session load does, the companions they declare, then the assemblies and assets of everything new.
    /// </summary>
    public void LoadAddedDependencies(ILogger log, PackageLoadParameters? loadParametersArg = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        var loadParameters = loadParametersArg ?? PackageLoadParameters.Default();
        AssemblyLoadCheck ??= loadParameters.AssemblyLoadCheck;
        CompanionPackageFilter ??= loadParameters.CompanionPackageFilter;
        CompanionPackageSource ??= loadParameters.CompanionPackageSource;

        var loaded = new HashSet<Package>(Packages);
        try
        {
            foreach (var project in Projects.OfType<SolutionProject>().ToList())
            {
                UpdateDependencies(project, false, true);
                LoadDependencyPackages(log, project, loadParameters);
            }
            LoadCompanionPackages(RootDirectory, log, LoadEditorPackages, EditorToolkit);
        }
        finally
        {
            ClearAllCachedProjects();
        }

        var dependencyLoadParameters = loadParameters.Clone();
        dependencyLoadParameters.GenerateNewAssetIds = false;
        LoadMissingAssets(log, Packages.Where(p => !loaded.Contains(p)).ToList(), dependencyLoadParameters);
    }

    // Switching a project from a newer version to the editor's: with the same number, which means the same upgrader
    // gates, or when one of them is a local or nightly build and the editor isn't below the project's major.minor.
    internal static bool IsVersionSwitch(PackageVersion projectVersion, PackageVersion editorVersion)
    {
        if (projectVersion.Version == editorVersion.Version)
            return true;
        if (!projectVersion.IsLocalBuild && !projectVersion.IsNightly && !editorVersion.IsLocalBuild && !editorVersion.IsNightly)
            return false;
        return (editorVersion.Version.Major, editorVersion.Version.Minor).CompareTo((projectVersion.Version.Major, projectVersion.Version.Minor)) >= 0;
    }

    private Microsoft.Build.Evaluation.Project LoadOrGetCachedProject(string projectPath, PackageLoadParameters loadParameters)
    {
        if (projectLoadCache.TryGetValue(projectPath, out var cachedProject))
            return cachedProject;

        var extraProperties = new Dictionary<string, string>();
        if (loadParameters.ExtraCompileProperties != null)
        {
            foreach (var extraProperty in loadParameters.ExtraCompileProperties)
                extraProperties.Add(extraProperty.Key, extraProperty.Value);
        }
        extraProperties.Add("SkipInvalidConfigurations", "true");

        var msProject = VSProjectHelper.LoadProject(projectPath, loadParameters.BuildConfiguration, extraProperties: extraProperties);
        projectLoadCache[projectPath] = msProject;
        return msProject;
    }

    private void ClearCachedProject(string projectPath)
    {
        if (projectLoadCache.TryGetValue(projectPath, out var cachedProject))
        {
            cachedProject.ProjectCollection.UnloadAllProjects();
            cachedProject.ProjectCollection.Dispose();
            projectLoadCache.Remove(projectPath);
        }
    }

    // Call this to cleanup all cached projects when session loading is complete
    private void ClearAllCachedProjects()
    {
        foreach (var kvp in projectLoadCache)
        {
            try
            {
                kvp.Value.ProjectCollection.UnloadAllProjects();
                kvp.Value.ProjectCollection.Dispose();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
        projectLoadCache.Clear();
        processingProjects.Clear();
    }

    public static void UpdateDependencies(SolutionProject project, bool directDependencies, bool flattenedDependencies)
    {
        if (flattenedDependencies)
            project.FlattenedDependencies.Clear();
        if (directDependencies)
            project.DirectDependencies.Clear();
        var projectAssetsJsonPath = Path.Combine(project.FullPath.GetFullDirectory(), @"obj", LockFileFormat.AssetsFileName);
        if (File.Exists(projectAssetsJsonPath))
        {
            var format = new LockFileFormat();
            var projectAssets = format.Read(projectAssetsJsonPath);

            // Update dependencies
            if (flattenedDependencies)
            {
                project.HasRestoreErrors = projectAssets.LogMessages.Any(x => x.Level == NuGet.Common.LogLevel.Error);
                var libPaths = new Dictionary<(string?, NuGet.Versioning.NuGetVersion?), LockFileLibrary>();
                foreach (var lib in projectAssets.Libraries)
                {
                    libPaths.Add((lib.Name, lib.Version), lib);
                }

                foreach (var targetLibrary in projectAssets.Targets.Last().Libraries)
                {
                    if (!libPaths.TryGetValue((targetLibrary.Name, targetLibrary.Version), out var library))
                        continue;

                    var projectDependency = new Dependency(library.Name, library.Version.ToPackageVersion(), library.Type == "project" ? DependencyType.Project : DependencyType.Package) { MSBuildProject = library.Type == "project" ? library.MSBuildProject : null };

                    if (library.Type == "package")
                    {
                        // Find library path by testing with each PackageFolders
                        var libraryPath = projectAssets.PackageFolders
                            .Select(packageFolder => Path.Combine(packageFolder.Path, library.Path.Replace('/', Path.DirectorySeparatorChar)))
                            .FirstOrDefault(x => Directory.Exists(x));

                        if (libraryPath != null)
                        {
                            projectDependency.PackageDirectory = libraryPath;

                            // Build list of assemblies
                            foreach (var a in targetLibrary.RuntimeAssemblies)
                            {
                                if (!a.Path.EndsWith("_._", StringComparison.Ordinal) && !a.Path.Contains("/native/"))
                                {
                                    var assemblyFile = Path.Combine(libraryPath, a.Path.Replace('/', Path.DirectorySeparatorChar));
                                    projectDependency.Assemblies.Add(assemblyFile);
                                }
                            }
                            foreach (var a in targetLibrary.RuntimeTargets)
                            {
                                if (!a.Path.EndsWith("_._", StringComparison.Ordinal) && !a.Path.Contains("/native/"))
                                {
                                    var assemblyFile = Path.Combine(libraryPath, a.Path.Replace('/', Path.DirectorySeparatorChar));
                                    projectDependency.Assemblies.Add(assemblyFile);
                                }
                            }
                        }
                    }

                    project.FlattenedDependencies.Add(projectDependency);
                    // Try to resolve package if already loaded
                    projectDependency.Package = project.Session.Packages.Find(projectDependency);
                }

                // The lock file does not list companions
                project.Session.AddCompanionDependencies(project);
            }

            if (directDependencies)
            {
                foreach (var projectReference in projectAssets.PackageSpec.RestoreMetadata.TargetFrameworks.First().ProjectReferences)
                {
                    var projectName = new UFile(projectReference.ProjectUniqueName).GetFileNameWithoutExtension();
                    project.DirectDependencies.Add(new DependencyRange(projectName, null, DependencyType.Project) { MSBuildProject = projectReference.ProjectPath });
                }

                foreach (var dependency in projectAssets.PackageSpec.TargetFrameworks.First().Dependencies)
                {
                    if (dependency.AutoReferenced)
                        continue;
                    project.DirectDependencies.Add(new DependencyRange(dependency.Name, dependency.LibraryRange.VersionRange.ToPackageVersionRange(), DependencyType.Package));
                }
            }
        }
    }

    private static ExternalProjectReference ToExternalProjectReference(PackageSpec project)
    {
        return new ExternalProjectReference(
            project.Name,
            project,
            msbuildProjectPath: null,
            projectReferences: []);
    }

    private static List<ExternalProjectReference> GetProjectReferences(RestoreRequest _request, RemoteWalkContext context)
    {
        // External references
        var updatedExternalProjects = new List<ExternalProjectReference>();

        if (_request.ExternalProjects.Count == 0)
        {
            // If no projects exist add the current project.json file to the project
            // list so that it can be resolved.
            updatedExternalProjects.Add(ToExternalProjectReference(_request.Project));
        }
        else if (_request.ExternalProjects.Count > 0)
        {
            // There should be at most one match in the external projects.
            var rootProjectMatches = _request.ExternalProjects.Where(proj =>
                    string.Equals(
                        _request.Project.Name,
                        proj.PackageSpecProjectName,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();

            if (rootProjectMatches.Count > 1)
            {
                throw new InvalidOperationException($"Ambiguous project name '{_request.Project.Name}'.");
            }

            var rootProject = rootProjectMatches.SingleOrDefault();

            if (rootProject != null)
            {
                // Replace the project spec with the passed in package spec,
                // for installs which are done in memory first this will be
                // different from the one on disk
                updatedExternalProjects.AddRange(_request.ExternalProjects
                    .Where(project =>
                        !project.UniqueName.Equals(rootProject.UniqueName, StringComparison.Ordinal)));

                var updatedReference = new ExternalProjectReference(
                    rootProject.UniqueName,
                    _request.Project,
                    rootProject.MSBuildProjectPath,
                    rootProject.ExternalProjectReferences);

                updatedExternalProjects.Add(updatedReference);
            }
        }
        else
        {
            // External references were passed, but the top level project wasn't found.
            // This is always due to an internal issue and typically caused by errors
            // building the project closure.
            throw new InvalidOperationException($"Missing external reference metadata for {_request.Project.Name}");
        }

        return updatedExternalProjects;
    }
}
