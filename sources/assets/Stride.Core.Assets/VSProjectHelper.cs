// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Construction;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using NuGet.ProjectModel;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using ILogger = Stride.Core.Diagnostics.ILogger;
using MicrosoftProject = Microsoft.Build.Evaluation.Project;

namespace Stride.Core.Assets;

public interface ICancellableAsyncBuild
{
    string AssemblyPath { get; }

    Task<BuildResult> BuildTask { get; }

    bool IsCanceled { get; }

    void Cancel();
}

public static class VSProjectHelper
{
    private const string StridePlatform = "StridePlatform";
    private const string StridePlatformPortable = "StridePlatformPortable";

    private static readonly BuildManager mainBuildManager = new();

    // A BuildManager runs one build session at a time; builds come from several places (project loading,
    // the debugging view's build and assembly reload, restores), so they queue here instead of failing
    private static readonly SemaphoreSlim buildGate = new(1, 1);

    private static BuildResult RunBuild(BuildParameters parameters, BuildRequestData request)
    {
        buildGate.Wait();
        try
        {
            UseOwnBuildNodes();
            return mainBuildManager.Build(parameters, request);
        }
        finally
        {
            buildGate.Release();
        }
    }

    /// <summary>
    /// Gives the MSBuild nodes of this process a handshake salt of its own: its builds reuse only the idle nodes it started, not those of other builds.
    /// </summary>
    /// <remarks>MSBuild reads the salt from the environment, so the processes this process starts inherit it.</remarks>
    public static void UseOwnBuildNodes()
    {
        Environment.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", $"Stride.{Environment.ProcessId}");
    }

    /// <summary>Shuts down the idle MSBuild nodes kept for reuse that this process can connect to.</summary>
    public static void ShutdownBuildNodes()
    {
        buildGate.Wait();
        try
        {
            mainBuildManager.ShutdownAllNodes();
        }
        finally
        {
            buildGate.Release();
        }
    }

    public static Guid GetProjectGuid(MicrosoftProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return Guid.Parse(project.GetPropertyValue("ProjectGuid"));
    }

    /// <summary>The platform a project builds for, or <c>null</c> when its evaluation names none (a library, or a project not restored yet).</summary>
    /// <remarks>A portable executable (net10.0 with no platform and no runtime identifier) runs on the machine that builds it: it gets the platform of this process.</remarks>
    public static PlatformType? GetPlatformTypeFromProject(MicrosoftProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.GetPropertyValue(StridePlatformPortable).Equals("true", StringComparison.OrdinalIgnoreCase) && GetProjectTypeFromProject(project) == ProjectType.Executable)
            return Platform.Type;
        var platform = GetEnumFromProperty<PlatformType>(project, StridePlatform);
        // The Stride.Core.targets of 4.1 to 4.3, which a project not upgraded yet still imports, give Windows for an osx runtime
        if (platform == PlatformType.Windows && project.GetPropertyValue("RuntimeIdentifier").StartsWith("osx", StringComparison.Ordinal))
            return PlatformType.macOS;
        return platform;
    }

    public static ProjectType GetProjectTypeFromProject(MicrosoftProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var outputType = project.GetPropertyValue("OutputType");
        return outputType.Equals("winexe", StringComparison.InvariantCultureIgnoreCase)
            || outputType.Equals("exe", StringComparison.InvariantCultureIgnoreCase)
            || outputType.Equals("appcontainerexe", StringComparison.InvariantCultureIgnoreCase) // UWP
            || project.GetPropertyValue("AndroidApplication").Equals("true", StringComparison.InvariantCultureIgnoreCase) // Android
            ? ProjectType.Executable
            : ProjectType.Library;
    }

    /// <summary>The target framework, of a ';'-separated list, whose build a host (the asset compiler, Game Studio) loads: the plain netX.0 one wherever it is, else the first net*-windows* one, else <c>null</c>.</summary>
    /// <remarks>Stride.AssetBuildManifest.targets picks the same one.</remarks>
    public static string? GetHostTargetFramework(string targetFrameworks)
    {
        ArgumentNullException.ThrowIfNull(targetFrameworks);
        var entries = targetFrameworks.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return entries.FirstOrDefault(IsPlainTargetFramework)
            ?? entries.FirstOrDefault(x => Regex.IsMatch(x, @"^net\d+\.\d+-windows", RegexOptions.IgnoreCase));
    }

    /// <summary>Whether a target framework is a plain netX.0 one, which names no platform.</summary>
    public static bool IsPlainTargetFramework(string targetFramework) => Regex.IsMatch(targetFramework, @"^net\d+\.\d+$", RegexOptions.IgnoreCase);

    private static T? GetEnumFromProperty<T>(MicrosoftProject project, string propertyName) where T : struct
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(propertyName);
        var value = project.GetPropertyValue(propertyName);
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        return Enum.Parse<T>(value);
    }

    public static string GetOrCompileProjectAssembly(string fullProjectLocation, ILogger logger, string targets, bool autoCompileProject, string configuration, string platform = "AnyCPU", Dictionary<string, string>? extraProperties = null, bool onlyErrors = false, BuildRequestDataFlags flags = BuildRequestDataFlags.None)
    {
        ArgumentNullException.ThrowIfNull(fullProjectLocation);
        ArgumentNullException.ThrowIfNull(logger);

        var project = LoadProject(fullProjectLocation, configuration, platform, extraProperties);
        var assemblyPath = project.GetPropertyValue("TargetPath");
        try
        {
            if (!string.IsNullOrWhiteSpace(assemblyPath))
            {
                if (autoCompileProject)
                {
                    var asyncBuild = new CancellableAsyncBuild(project, assemblyPath);
                    asyncBuild.Build(project, targets, flags, new LoggerRedirect(logger, onlyErrors));
                    var buildResult = asyncBuild.BuildTask.Result;
                    if (buildResult.Exception != null)
                        logger.Error("Build failed", buildResult.Exception);
                }
            }
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }

        return assemblyPath;
    }

    /// <summary>
    /// Starts building a project with the MSBuild of the editor.
    /// </summary>
    /// <param name="progress">Receives what the build does, the progress of its asset compilers included, or <c>null</c>.</param>
    public static ICancellableAsyncBuild? CompileProjectAssemblyAsync(string fullProjectLocation, ILogger logger, string targets = "Build", string configuration = "Debug", string platform = "AnyCPU", Dictionary<string, string>? extraProperties = null, BuildRequestDataFlags flags = BuildRequestDataFlags.None, IProgress<GameBuildProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(fullProjectLocation);
        ArgumentNullException.ThrowIfNull(logger);

        var project = LoadProject(fullProjectLocation, configuration, platform, extraProperties);
        var assemblyPath = project.GetPropertyValue("TargetPath");
        try
        {
            if (!string.IsNullOrWhiteSpace(assemblyPath))
            {
                var asyncBuild = new CancellableAsyncBuild(project, assemblyPath);
                asyncBuild.Build(project, targets, flags, new LoggerRedirect(logger, progress: progress));
                return asyncBuild;
            }
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }

        return null;
    }

    public static async Task<DependencyGraphSpec> GenerateRestoreGraphFile(ILogger logger, string projectPath)
    {
        DependencyGraphSpec? spec = null;
        using (var restoreGraphResult = new TemporaryFile())
        {
            await Task.Run(() =>
            {
                var pc = new Microsoft.Build.Evaluation.ProjectCollection();

                try
                {
                    var parameters = new BuildParameters(pc)
                    {
                        Loggers = [new LoggerRedirect(logger, true)], //Instance of ILogger instantiated earlier
                        DisableInProcNode = true,
                    };

                    // Run a MSBuild /t:Restore <projectfile>
                    var request = new BuildRequestData(projectPath, new Dictionary<string, string> { { "RestoreGraphOutputPath", restoreGraphResult.Path }, { "RestoreRecursive", "false" } }, null, ["GenerateRestoreGraphFile"], null, BuildRequestDataFlags.None);

                    RunBuild(parameters, request);
                }
                finally
                {
                    pc.UnloadAllProjects();
                    pc.Dispose();
                }
            });

            if (File.Exists(restoreGraphResult.Path) && new FileInfo(restoreGraphResult.Path).Length != 0)
            {
                spec = DependencyGraphSpec.Load(restoreGraphResult.Path);
                File.Delete(restoreGraphResult.Path);
            }
            else
            {
                spec = new DependencyGraphSpec();
            }
        }

        return spec;
    }

    /// <summary>
    /// The global properties that let a project on a .NET or a workload out of support, as an upgrade finds them, restore and
    /// load under the current .NET SDK: the mobile workloads make their out-of-support warning an error.
    /// </summary>
    public static IReadOnlyDictionary<string, string> OutOfSupportFrameworkProperties { get; } = new Dictionary<string, string>
    {
        ["CheckEolTargetFramework"] = "false",
        ["CheckEolWorkloads"] = "false",
    };

    /// <summary>
    /// Restore NuGet packages for a project
    /// </summary>
    /// <param name="logger">The logger for restore output.</param>
    /// <param name="projectPath">The path of the project to restore.</param>
    /// <param name="tolerateDowngrade">Suppress NU1605 (package downgrade) for this restore — used by the in-place
    /// upgrade flow, where the graph is transiently mixed. Off for normal loads so real downgrades fail.</param>
    /// <param name="ignoreFailedSources">Make a source that can't be read a warning (NU1801): the restore then takes what the
    /// NuGet packages of this computer have, and fails with an error per package they lack (NU1101), which names it.</param>
    /// <exception cref="InvalidOperationException">The restore failed; the message holds its errors, which <paramref name="logger"/> also gets.</exception>
    public static async Task RestoreNugetPackages(ILogger logger, string projectPath, bool tolerateDowngrade = false, bool ignoreFailedSources = false)
    {
        await Task.Run(() =>
        {
            var pc = new Microsoft.Build.Evaluation.ProjectCollection();

            try
            {
                var errors = new List<string>();
                var parameters = new BuildParameters(pc)
                {
                    Loggers = [new LoggerRedirect(logger, true, errors)],
                    DisableInProcNode = true,
                };

                // Run a MSBuild /t:Restore on the project or solution.
                // RestoreUseStaticGraphEvaluation evaluates the project graph once in a separate NuGet process: about
                // 0.45 s to start, then little per project, against about 20-40 ms per project without it. It only
                // pays off for large solutions (51 projects: 1.3 s against 2.35 s without obj; 2 projects: 0.9 s
                // against 0.37 s), so a game with a few projects restores without it.
                var globalProperties = new Dictionary<string, string>(OutOfSupportFrameworkProperties);
                if (UseStaticGraphRestore(projectPath))
                    globalProperties["RestoreUseStaticGraphEvaluation"] = "true";
                // NoWarn=NU1605 lets a transient upgrade-time downgrade resolve to the higher version instead of
                // erroring (an empty WarningsAsErrors doesn't take effect via the MSBuild API, unlike the CLI).
                if (tolerateDowngrade)
                    globalProperties["NoWarn"] = "NU1605";
                if (ignoreFailedSources)
                    globalProperties["RestoreIgnoreFailedSources"] = "true";
                var request = new BuildRequestData(projectPath, globalProperties, null, ["Restore"], null, BuildRequestDataFlags.None);

                var result = RunBuild(parameters, request);
                if (result.OverallResult == BuildResultCode.Failure)
                    throw new InvalidOperationException($"The NuGet restore of [{Path.GetFileName(projectPath)}] failed.{string.Concat(errors.Select(x => Environment.NewLine + x))}", result.Exception);
            }
            finally
            {
                pc.UnloadAllProjects();
                pc.Dispose();
            }
        });
    }

    // The number of C# projects above which a solution restore is faster with static graph evaluation (see above)
    private const int StaticGraphRestoreMinProjects = 16;

    private static bool UseStaticGraphRestore(string projectPath)
    {
        if (!Stride.Core.Solutions.Solution.IsSolutionFile(projectPath))
            return false;

        try
        {
            var projectCount = Stride.Core.Solutions.Solution.FromFile(projectPath).Projects
                .Count(project => project.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
            return projectCount > StaticGraphRestoreMinProjects;
        }
        catch (Exception)
        {
            // A solution we can't read: keep static graph, as before, and let the restore report the problem
            return true;
        }
    }

    /// <summary>
    /// Records in a project that the upgrader <paramref name="upgraderName"/> moved it to <paramref name="version"/> (see
    /// <see cref="PackageUpgrader.UpgradeRecordItem"/>), always in the project file: a record the project imports (from a
    /// <c>Directory.Build.props</c>, for example) gets an <c>Update</c> of its version there.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    /// <param name="upgraderName">The <see cref="PackageUpgraderAttribute.Name"/> of the upgrader.</param>
    /// <param name="version">The version the upgrader moved the project to.</param>
    /// <param name="backup">The upgrade backup, which gets the project file before it is written; <c>null</c> for none.</param>
    /// <param name="unfinished">
    /// The steps an upgrade kept after a failure left to finish by hand (see <see cref="PackageUpgrader.UnfinishedMetadata"/>),
    /// or <c>null</c> or empty for an upgrade that completed.
    /// </param>
    /// <param name="backupFolder">
    /// The backup folder of an upgrade that left items to do by hand (see <see cref="PackageUpgrader.BackupMetadata"/>), or
    /// <c>null</c> for none.
    /// </param>
    public static void SetUpgradeRecord(string projectPath, string upgraderName, string version, UpgradeBackup? backup = null, IReadOnlyList<string>? unfinished = null, string? backupFolder = null)
    {
        const string VersionMetadata = "Version";
        var unfinishedValue = string.Join(";", unfinished ?? []);
        var backupValue = backupFolder is not null ? Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, backupFolder) : "";
        var project = LoadProject(projectPath);
        try
        {
            var record = project.GetItems(PackageUpgrader.UpgradeRecordItem).LastOrDefault(x => string.Equals(x.EvaluatedInclude, upgraderName, StringComparison.OrdinalIgnoreCase));
            if (record?.GetMetadataValue(VersionMetadata) == version && record.GetMetadataValue(PackageUpgrader.UnfinishedMetadata) == unfinishedValue
                && record.GetMetadataValue(PackageUpgrader.BackupMetadata) == backupValue)
                return;

            backup?.Snapshot(project.Xml.FullPath);
            if (record is not null && record.Xml.ContainingProject == project.Xml && !string.Equals(record.Xml.Include.Trim(), record.EvaluatedInclude, StringComparison.OrdinalIgnoreCase))
            {
                // An element of several items: MSBuild splits it
                record.SetMetadataValue(VersionMetadata, version).Xml.ExpressedAsAttribute = true;
                if (unfinishedValue.Length > 0)
                    record.SetMetadataValue(PackageUpgrader.UnfinishedMetadata, unfinishedValue).Xml.ExpressedAsAttribute = true;
                else
                    record.RemoveMetadata(PackageUpgrader.UnfinishedMetadata);
                if (backupValue.Length > 0)
                    record.SetMetadataValue(PackageUpgrader.BackupMetadata, backupValue).Xml.ExpressedAsAttribute = true;
                else
                    record.RemoveMetadata(PackageUpgrader.BackupMetadata);
            }
            else
            {
                // A file the project imports may be shared by projects whose upgrade did not complete, and isn't always under
                // the backup: an imported record is updated in the project file
                var element = record is null ? project.Xml.AddItem(PackageUpgrader.UpgradeRecordItem, upgraderName)
                    : record.Xml.ContainingProject == project.Xml ? record.Xml
                    : FindUpdateItem(project.Xml, upgraderName) ?? AddUpdateItem(project.Xml, PackageUpgrader.UpgradeRecordItem, upgraderName);
                SetMetadata(element, VersionMetadata, version);
                // An imported record that is unfinished is finished by an empty value in the project file
                if (unfinishedValue.Length > 0 || (record is not null && record.Xml.ContainingProject != project.Xml && record.GetMetadataValue(PackageUpgrader.UnfinishedMetadata).Length > 0))
                    SetMetadata(element, PackageUpgrader.UnfinishedMetadata, unfinishedValue);
                else
                    RemoveMetadata(element, PackageUpgrader.UnfinishedMetadata);
                if (backupValue.Length > 0)
                    SetMetadata(element, PackageUpgrader.BackupMetadata, backupValue);
                else
                    RemoveMetadata(element, PackageUpgrader.BackupMetadata);
            }
            Save(project.Xml);
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
    }

    /// <summary>
    /// The upgrades a project records as kept unfinished (see <see cref="PackageUpgrader.UnfinishedMetadata"/>), each with the
    /// steps left to finish by hand.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    public static IReadOnlyList<UnfinishedUpgrade> GetUnfinishedUpgrades(string projectPath)
    {
        var project = LoadProject(projectPath);
        try
        {
            return GetUnfinishedUpgrades(project);
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
    }

    /// <summary>
    /// The upgrades a project records as kept unfinished (see <see cref="PackageUpgrader.UnfinishedMetadata"/>), and the backup
    /// folders its records name (see <see cref="PackageUpgrader.BackupMetadata"/>), from one evaluation of the project.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    public static (IReadOnlyList<UnfinishedUpgrade> Unfinished, IReadOnlyList<string> Backups) GetUpgradeRecords(string projectPath)
    {
        var project = LoadProject(projectPath);
        try
        {
            return (GetUnfinishedUpgrades(project), GetUpgradeBackups(project));
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
    }

    /// <summary>
    /// Removes from the records of a project the backup folders they name (see <see cref="PackageUpgrader.BackupMetadata"/>):
    /// the last upgrade can no longer be reverted. The folders stay on disk.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    /// <returns>The full paths of the backup folders the records named.</returns>
    public static IReadOnlyList<string> RemoveUpgradeBackups(string projectPath)
    {
        var project = LoadProject(projectPath);
        try
        {
            var folders = GetUpgradeBackups(project);
            var records = project.GetItems(PackageUpgrader.UpgradeRecordItem).Where(x => x.GetMetadata(PackageUpgrader.BackupMetadata)?.Xml.ContainingProject == project.Xml).ToList();
            if (records.Count == 0)
                return folders;
            foreach (var record in records)
                record.RemoveMetadata(PackageUpgrader.BackupMetadata);
            Save(project.Xml);
            return folders;
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
    }

    /// <summary>
    /// The version each upgrader records in a project (see <see cref="PackageUpgrader.UpgradeRecordItem"/>), by the
    /// <see cref="PackageUpgraderAttribute.Name"/> of the upgrader, the last record of an upgrader winning.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    public static IReadOnlyDictionary<string, string> GetUpgradeRecordVersions(string projectPath)
    {
        var project = LoadProject(projectPath);
        try
        {
            var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in project.GetItems(PackageUpgrader.UpgradeRecordItem))
                versions[record.EvaluatedInclude] = record.GetMetadataValue("Version");
            return versions;
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
    }

    /// <summary>
    /// The version the upgrader <paramref name="upgraderName"/> records in the evaluated <paramref name="project"/> (see
    /// <see cref="PackageUpgrader.UpgradeRecordItem"/>), the last record winning, or <c>null</c> when it has none.
    /// </summary>
    public static string? GetUpgradeRecordVersion(MicrosoftProject project, string upgraderName)
        => project.GetItems(PackageUpgrader.UpgradeRecordItem).LastOrDefault(x => string.Equals(x.EvaluatedInclude, upgraderName, StringComparison.OrdinalIgnoreCase))?.GetMetadataValue("Version") is { Length: > 0 } version
            ? version : null;

    // The full paths of the backup folders the records of the project name, the last record of an upgrader winning
    private static IReadOnlyList<string> GetUpgradeBackups(MicrosoftProject project)
        => project.GetItems(PackageUpgrader.UpgradeRecordItem)
            .GroupBy(x => x.EvaluatedInclude, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Last().GetMetadataValue(PackageUpgrader.BackupMetadata))
            .Where(x => x.Length > 0)
            .Select(x => Path.GetFullPath(Path.Combine(project.DirectoryPath, x)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The upgrades the evaluated <paramref name="project"/> records as kept unfinished (see <see cref="PackageUpgrader.UnfinishedMetadata"/>),
    /// each with the steps left to finish by hand.
    /// </summary>
    /// <param name="project">The evaluated project.</param>
    public static IReadOnlyList<UnfinishedUpgrade> GetUnfinishedUpgrades(MicrosoftProject project)
    {
        // The last record of an upgrader wins, as an Update of an imported one does
        var result = new Dictionary<string, UnfinishedUpgrade?>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in project.GetItems(PackageUpgrader.UpgradeRecordItem))
        {
            var steps = record.GetMetadataValue(PackageUpgrader.UnfinishedMetadata).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var backup = record.GetMetadataValue(PackageUpgrader.BackupMetadata);
            result[record.EvaluatedInclude] = steps.Length > 0
                ? new UnfinishedUpgrade(record.EvaluatedInclude, record.GetMetadataValue("Version"), steps, backup.Length > 0 ? Path.GetFullPath(Path.Combine(project.DirectoryPath, backup)) : null)
                : null;
        }
        return result.Values.OfType<UnfinishedUpgrade>().ToList();
    }

    /// <summary>
    /// Marks the unfinished upgrades of a project as finished: its records keep their version and their backup, without the steps left.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    /// <param name="backup">The upgrade backup, which gets the project file before it is written; <c>null</c> for none.</param>
    /// <returns>The upgrades the project recorded as unfinished, or empty.</returns>
    public static IReadOnlyList<UnfinishedUpgrade> MarkUpgradesFinished(string projectPath, UpgradeBackup? backup = null)
    {
        var project = LoadProject(projectPath);
        try
        {
            var finished = GetUnfinishedUpgrades(project);
            var unfinished = project.GetItems(PackageUpgrader.UpgradeRecordItem).Where(x => x.GetMetadataValue(PackageUpgrader.UnfinishedMetadata).Length > 0).ToList();
            if (unfinished.Count == 0)
                return [];

            backup?.Snapshot(project.Xml.FullPath);
            foreach (var record in unfinished)
            {
                if (record.Xml.ContainingProject == project.Xml && record.GetMetadata(PackageUpgrader.UnfinishedMetadata)?.Xml.ContainingProject == project.Xml)
                    record.RemoveMetadata(PackageUpgrader.UnfinishedMetadata);
                else
                    SetMetadata(FindUpdateItem(project.Xml, record.EvaluatedInclude) ?? AddUpdateItem(project.Xml, PackageUpgrader.UpgradeRecordItem, record.EvaluatedInclude), PackageUpgrader.UnfinishedMetadata, "");
            }
            Save(project.Xml);
            return finished;
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
        }
    }

    private static ProjectItemElement? FindUpdateItem(ProjectRootElement project, string upgraderName)
        => project.Items.LastOrDefault(x => x.ItemType == PackageUpgrader.UpgradeRecordItem && string.Equals(x.Update?.Trim(), upgraderName, StringComparison.OrdinalIgnoreCase));

    private static void SetMetadata(ProjectItemElement element, string name, string value)
    {
        if (element.Metadata.LastOrDefault(x => x.Name == name) is { } metadata)
            metadata.Value = value;
        else
            element.AddMetadata(name, value, expressAsAttribute: true);
    }

    private static void RemoveMetadata(ProjectItemElement element, string name)
    {
        if (element.Metadata.LastOrDefault(x => x.Name == name) is { } metadata)
            element.RemoveChild(metadata);
    }

    private static ProjectItemElement AddUpdateItem(ProjectRootElement project, string itemType, string update)
    {
        var element = project.CreateItemElement(itemType);
        element.Update = update;
        project.AddItemGroup().AppendChild(element);
        return element;
    }

    /// <summary>
    /// The text of a project file without what no build reads, so that two project files with the same text here build the same
    /// code: the formatting, the comments, the order of the attributes, the upgrade records (see
    /// <see cref="PackageUpgrader.UpgradeRecordItem"/>) and the <c>Folder</c> items (Visual Studio writes one for an empty folder).
    /// </summary>
    /// <param name="projectFileText">The text of the project file.</param>
    /// <returns>The project as XML on one line, or the text as it is when it is not XML, such as a file being written.</returns>
    public static string WithoutBuildNeutralItems(string projectFileText)
    {
        XDocument document;
        try
        {
            // Drops the whitespace between elements
            document = XDocument.Parse(projectFileText);
        }
        catch (XmlException)
        {
            return projectFileText;
        }
        document.DescendantNodes().OfType<XComment>().Remove();
        var items = document.Descendants()
            .Where(x => x.Name.LocalName is PackageUpgrader.UpgradeRecordItem or "Folder" && x.Parent?.Name.LocalName == "ItemGroup")
            .ToList();
        var groups = items.Select(x => x.Parent!).Distinct().ToList();
        items.Remove();
        groups.Where(x => !x.HasElements).Remove();
        // The order of the attributes means nothing in XML; the order of the elements stays (the order of Compile items changes the build)
        foreach (var element in document.Descendants().ToList())
            element.ReplaceAttributes(element.Attributes().OrderBy(x => x.Name.ToString(), StringComparer.Ordinal).ToList());
        return document.ToString(SaveOptions.DisableFormatting);
    }

    public static MicrosoftProject LoadProject(string fullProjectLocation, string configuration = "Debug", string platform = "AnyCPU", Dictionary<string, string>? extraProperties = null)
    {
        configuration ??= "Debug";
        platform ??= "AnyCPU";

        var globalProperties = new Dictionary<string, string>
        {
            ["Configuration"] = configuration,
            ["Platform"] = platform
        };

        if (extraProperties != null)
        {
            foreach (var extraProperty in extraProperties)
            {
                globalProperties[extraProperty.Key] = extraProperty.Value;
            }
        }

        // With its formatting: the callers that change the project save it (Save), and the file is the user's
        var collection = new Microsoft.Build.Evaluation.ProjectCollection(globalProperties);
        var project = new MicrosoftProject(ProjectRootElement.Open(fullProjectLocation, collection, preserveFormatting: true), null, null, collection);
        PickCrossTargetingValues(project);
        return project;
    }

    /// <summary>
    /// Saves the changes of a project file opened with its formatting, as <see cref="LoadProject"/> opens it, with the line endings
    /// of the file.
    /// </summary>
    public static void Save(MicrosoftProject project) => Save(project.Xml);

    /// <inheritdoc cref="Save(MicrosoftProject)"/>
    public static void Save(ProjectRootElement project)
    {
        // MSBuild ends the lines of an element it adds as the only child of a new one, such as the item of a new group, with the
        // line ending of the machine (Environment.NewLine), having no line of the file to copy: a file with the other one, an LF
        // file on Windows or a CRLF file on Linux and macOS, gets its own back
        var path = project.FullPath;
        var lineEnding = File.Exists(path) ? LineEndingOf(File.ReadAllBytes(path)) : null;
        project.Save();
        if (lineEnding is null)
            return;

        var saved = File.ReadAllBytes(path);
        var matched = WithLineEnding(saved, lineEnding.Value);
        if (!matched.AsSpan().SequenceEqual(saved))
            File.WriteAllBytes(path, matched);
    }

    // Whether every line of a text in UTF-8 or ASCII ends with \r\n (true) or with \n (false); null when they are mixed, or when
    // there is no line or the text is in UTF-16, whose bytes this doesn't read
    internal static bool? LineEndingOf(byte[] text)
    {
        if (text is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])
            return null;
        var (carriageReturns, lineFeedsOnly) = (0, 0);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
                continue;
            if (i > 0 && text[i - 1] == '\r')
                carriageReturns++;
            else
                lineFeedsOnly++;
        }
        return (carriageReturns, lineFeedsOnly) switch
        {
            ( > 0, 0) => true,
            (0, > 0) => false,
            _ => null,
        };
    }

    // The text with every line ending with \r\n (carriageReturns) or with \n
    internal static byte[] WithLineEnding(byte[] text, bool carriageReturns)
    {
        var result = new List<byte>(text.Length + text.Length / 32);
        foreach (var value in text)
        {
            if (value == '\n')
            {
                var afterCarriageReturn = result.Count > 0 && result[^1] == '\r';
                if (carriageReturns && !afterCarriageReturn)
                    result.Add((byte)'\r');
                else if (!carriageReturns && afterCarriageReturn)
                    result.RemoveAt(result.Count - 1);
            }
            result.Add(value);
        }
        return [.. result];
    }

    /// <summary>
    /// Evaluates again a project that <see cref="LoadProject"/> loaded, with one value of each of its <c>TargetFrameworks</c>,
    /// <c>RuntimeIdentifiers</c> and <c>StrideGraphicsApis</c> lists as the change of the project left them.
    /// </summary>
    /// <param name="project">The project, with its changes.</param>
    public static void UpdateCrossTargetingValues(MicrosoftProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        PickCrossTargetingValues(project);
    }

    // Evaluates the project with one value of each list, as a build of it: the values the caller gave stay, and so do the ones
    // the project sets itself. In place, so that the evaluations share the parsed imports of the collection.
    private static void PickCrossTargetingValues(MicrosoftProject project)
    {
        // One by one, as a condition of a list may depend on the value picked before
        foreach (var (valuePropertyName, valuesPropertyName) in CrossTargetingProperties)
        {
            if (project.ProjectCollection.GlobalProperties.ContainsKey(valuePropertyName))
                continue;

            project.ReevaluateIfNecessary();
            var propertyValues = project.GetPropertyValue(valuesPropertyName);
            var entries = propertyValues.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (entries.Length == 0)
                continue;
            var isKept = project.GlobalProperties.TryGetValue(valuePropertyName, out var value)
                ? entries.Contains(value, StringComparer.OrdinalIgnoreCase)
                : !string.IsNullOrWhiteSpace(project.GetPropertyValue(valuePropertyName));
            if (!isKept)
                project.SetGlobalProperty(valuePropertyName, PickCrossTargetingValue(project, valuePropertyName, propertyValues, entries));
        }
        project.ReevaluateIfNecessary();
    }

    // The properties that a project lists several values of, with the property of one value, which a build of it sets
    private static readonly (string Value, string Values)[] CrossTargetingProperties =
    [
        ("TargetFramework", "TargetFrameworks"),
        ("RuntimeIdentifier", "RuntimeIdentifiers"),
        ("StrideGraphicsApi", "StrideGraphicsApis"),
    ];

    // The value of the list that the project is evaluated with. Of TargetFrameworks, a library gets the build the editor and the asset
    // compiler load; an executable gets the first, whose platform the editor shows.
    private static string PickCrossTargetingValue(MicrosoftProject project, string valuePropertyName, string propertyValues, string[] entries)
    {
        var value = valuePropertyName == "TargetFramework" && GetProjectTypeFromProject(project) == ProjectType.Library ? GetHostTargetFramework(propertyValues) : null;
        return value ?? entries[0];
    }

    /// <summary>
    /// Reads a property explicitly declared in the project file (not SDK/import defaults), or null if absent.
    /// Only matches an element carrying the given <paramref name="condition"/> (empty for an unconditioned one),
    /// so a Windows-scoped value isn't confused with a portable-TFM default.
    /// </summary>
    public static string? GetProjectPropertyValue(string fullProjectLocation, string propertyName, string? condition = null)
    {
        var projectCollection = new Microsoft.Build.Evaluation.ProjectCollection();
        try
        {
            var root = ProjectRootElement.Open(fullProjectLocation, projectCollection, preserveFormatting: true);
            var property = root.Properties.LastOrDefault(p => Matches(p, propertyName, condition));
            return property?.Value;
        }
        finally
        {
            projectCollection.UnloadAllProjects();
            projectCollection.Dispose();
        }
    }

    /// <summary>
    /// Writes a property (carrying the given <paramref name="condition"/>) to the project file, or removes it
    /// when <paramref name="value"/> is null/empty. Preserves formatting and only saves when something changed.
    /// </summary>
    public static void SetProjectPropertyValue(string fullProjectLocation, string propertyName, string? value, string? condition = null)
    {
        var projectCollection = new Microsoft.Build.Evaluation.ProjectCollection();
        try
        {
            var root = ProjectRootElement.Open(fullProjectLocation, projectCollection, preserveFormatting: true);
            var existing = root.Properties.Where(p => Matches(p, propertyName, condition)).ToList();
            var dirty = false;

            if (string.IsNullOrEmpty(value))
            {
                foreach (var property in existing)
                {
                    var group = property.Parent;
                    group.RemoveChild(property);
                    // Don't leave behind an empty property group we created earlier.
                    if (group.Count == 0)
                        group.Parent?.RemoveChild(group);
                    dirty = true;
                }
            }
            else if (existing.Count > 0)
            {
                if (existing[^1].Value != value)
                {
                    existing[^1].Value = value;
                    dirty = true;
                }
            }
            else
            {
                var property = root.AddProperty(propertyName, value);
                if (!string.IsNullOrEmpty(condition))
                    property.Condition = condition;
                dirty = true;
            }

            if (dirty)
                Save(root);
        }
        finally
        {
            projectCollection.UnloadAllProjects();
            projectCollection.Dispose();
        }
    }

    private static bool Matches(ProjectPropertyElement property, string propertyName, string? condition)
        => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(property.Condition?.Trim() ?? string.Empty, condition?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private class LoggerRedirect : Microsoft.Build.Utilities.Logger
    {
        // The ExtendedType of the progress of the asset compiler, as StrideExecWithLogLevels (Stride.Build.Tasks) logs it
        private const string AssetCompilerProgressType = "StrideAssetCompilerProgress";

        private readonly ILogger logger;
        private readonly bool onlyErrors;
        private readonly List<string>? errors;
        private readonly IProgress<GameBuildProgress>? progress;
        // The name of each project the build runs, by its project context, for the progress of its messages
        private readonly Dictionary<int, string> projectNames = [];

        /// <param name="errors">Gets the errors too, when not <c>null</c>.</param>
        /// <param name="progress">Receives the projects the build runs and the progress of their asset compilers, when not <c>null</c>.</param>
        public LoggerRedirect(ILogger logger, bool onlyErrors = false, List<string>? errors = null, IProgress<GameBuildProgress>? progress = null)
        {
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
            this.onlyErrors = onlyErrors;
            this.errors = errors;
            this.progress = progress;
        }

        public override void Initialize(IEventSource eventSource)
        {
            ArgumentNullException.ThrowIfNull(eventSource);
            if (!onlyErrors)
            {
                eventSource.MessageRaised += MessageRaised;
                eventSource.WarningRaised += WarningRaised;
            }
            eventSource.ErrorRaised += ErrorRaised;
            if (progress != null)
                eventSource.ProjectStarted += ProjectStarted;
        }

        void ProjectStarted(object sender, ProjectStartedEventArgs e)
        {
            if (Path.GetFileNameWithoutExtension(e.ProjectFile) is not { Length: > 0 } name || e.BuildEventContext is null)
                return;
            lock (projectNames)
                projectNames[e.BuildEventContext.ProjectContextId] = name;
            // The builds of a project's default targets: not the calls of other projects for their paths and properties
            if (string.IsNullOrEmpty(e.TargetNames) || e.TargetNames.Split(';').Contains("Build", StringComparer.OrdinalIgnoreCase))
                progress!.Report(new GameBuildProgress(name, GameBuildPhase.Project));
        }

        // The progress of an asset compiler: "loading", "assets" with its counts and the running asset, "bundles", "done"
        private bool TryReportAssetCompilerProgress(BuildMessageEventArgs e)
        {
            if (e is not ExtendedBuildMessageEventArgs { ExtendedType: AssetCompilerProgressType, ExtendedMetadata: { } metadata })
                return false;
            if (progress == null || e.BuildEventContext is null)
                return true;

            string? project;
            lock (projectNames)
                projectNames.TryGetValue(e.BuildEventContext.ProjectContextId, out project);
            if (project == null)
                return true;

            metadata.TryGetValue("Phase", out var phase);
            int.TryParse(metadata.TryGetValue("Done", out var done) ? done : null, out var doneCount);
            int.TryParse(metadata.TryGetValue("Total", out var total) ? total : null, out var totalCount);
            metadata.TryGetValue("Running", out var running);
            GameBuildPhase? buildPhase = phase switch
            {
                "loading" => GameBuildPhase.LoadingAssets,
                "assets" => GameBuildPhase.Assets,
                "bundles" => GameBuildPhase.Bundles,
                "done" => GameBuildPhase.AssetsDone,
                _ => null,
            };
            if (buildPhase is { } knownPhase)
                progress.Report(new GameBuildProgress(project, knownPhase, doneCount, totalCount, running));
            return true;
        }

        /// <summary>
        /// Prefixes the message with the origin MSBuild reported for it, in the canonical
        /// <c>file(line,column)</c>, <c>file(line)</c> or <c>file</c> form (line 0 means no position).
        /// </summary>
        private static string WithLocation(string? file, int line, int column, string message)
        {
            if (string.IsNullOrEmpty(file))
                return message;
            if (line <= 0)
                return $"{file}: {message}";
            return column > 0 ? $"{file}({line},{column}): {message}" : $"{file}({line}): {message}";
        }

        /// <summary>
        /// Prefixes a diagnostic with its code, which the message text alone doesn't carry.
        /// </summary>
        private static string WithCode(string? code, string message)
            => string.IsNullOrEmpty(code) ? message : $"{code}: {message}";

        void MessageRaised(object sender, BuildMessageEventArgs e)
        {
            // Shown as a progress, not in the log
            if (TryReportAssetCompilerProgress(e))
                return;

            var message = WithLocation(e.File, e.LineNumber, e.ColumnNumber, e.Message);

            // Redirect task execution messages to verbose output
            switch (e is TaskCommandLineEventArgs ? MessageImportance.Normal : e.Importance)
            {
                case MessageImportance.High:
                    logger.Info(message);
                    break;
                case MessageImportance.Normal:
                    logger.Verbose(message);
                    break;
                case MessageImportance.Low:
                    logger.Debug(message);
                    break;
            }
        }

        void WarningRaised(object sender, BuildWarningEventArgs e)
        {
            logger.Warning(WithLocation(e.File, e.LineNumber, e.ColumnNumber, WithCode(e.Code, e.Message)));
        }

        void ErrorRaised(object sender, BuildErrorEventArgs e)
        {
            string message;
            if (e.Code == "NETSDK1045")
            {
                var netVersion = Regex.Match(e.Message, @"\.(NET|net) ?(\d+\.\d+)");
                message = netVersion.Success
                    ? $"{e.Code}: this project requires {netVersion} SDK, please go to https://dotnet.microsoft.com/download and download {netVersion} SDK."
                    : $"{e.Code}: {e.Message}";
            }
            else
            {
                message = WithLocation(e.File, e.LineNumber, e.ColumnNumber, WithCode(e.Code, e.Message));
            }
            logger.Error(message);
            errors?.Add(message);
        }
    }

    public static void Reset()
    {
        mainBuildManager.ResetCaches();
    }

    private class CancellableAsyncBuild : ICancellableAsyncBuild
    {
        public CancellableAsyncBuild(MicrosoftProject project, string assemblyPath)
        {
            Project = project;
            AssemblyPath = assemblyPath;
        }

        public string AssemblyPath { get; }

        public MicrosoftProject Project { get; }

        public Task<BuildResult> BuildTask { get; private set; }

        public bool IsCanceled { get; private set; }

        internal void Build(MicrosoftProject project, string targets, BuildRequestDataFlags flags, Microsoft.Build.Utilities.Logger logger)
        {
            ArgumentNullException.ThrowIfNull(project);
            ArgumentNullException.ThrowIfNull(logger);

            // Make sure that we are using the project collection from the loaded project, otherwise we are getting
            // weird cache behavior with the msbuild system. The project's global properties hold the values LoadProject picked.
            var projectInstance = new ProjectInstance(project.Xml, project.GlobalProperties, project.ToolsVersion, project.ProjectCollection);

            BuildTask = Task.Run(() =>
            {
                buildGate.Wait();
                try
                {
                    isRunning = true;
                    // Canceled while queued: nothing to build
                    if (IsCanceled)
                        return new BuildResult();

                    UseOwnBuildNodes();
                    return mainBuildManager.Build(
                        new BuildParameters(project.ProjectCollection)
                        {
                            Loggers = [logger],
                            DisableInProcNode = true,
                        },
                        new BuildRequestData(projectInstance, targets.Split(';'), null, flags));
                }
                finally
                {
                    isRunning = false;
                    buildGate.Release();
                }
            });
        }

        private volatile bool isRunning;

        public void Cancel()
        {
            IsCanceled = true;
            // Builds run one at a time, so the manager's submissions are this build's
            if (isRunning)
                mainBuildManager.CancelAllSubmissions();
        }
    }
}
