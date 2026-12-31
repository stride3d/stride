// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.TemplateEngine.Abstractions;
using Microsoft.TemplateEngine.Edge.Template;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;

namespace Stride.Assets.Templates;

/// <summary>
/// <see cref="SessionTemplateGenerator"/> that instantiates a
/// <see cref="TemplateDotNetNewDescription"/> through <see cref="DotNetNewTemplateRegistry"/> —
/// the same dotnet new flow CLI users get.
/// </summary>
/// <remarks>
/// Generation runs as three phases: <see cref="InstantiateFiles"/> →
/// <see cref="UpgradeGeneratedProjects"/> → <see cref="IntegrateIntoSession"/>. The editor-facing
/// <see cref="Generate"/> runs all three; the headless <see cref="GenerateFilesOnly"/> stops after
/// phase 2, so test runners and CLI tools get the file output without an
/// <see cref="Stride.Core.Reflection.AssemblyContainer"/> in the loop.
/// </remarks>
public class DotNetNewTemplateGenerator : SessionTemplateGenerator
{
    /// <summary>User-supplied parameter values from the parameter dialog (or unattended setup).</summary>
    private static readonly PropertyKey<IReadOnlyDictionary<string, string>> ParameterValuesKey
        = new("ParameterValues", typeof(DotNetNewTemplateGenerator));

    /// <summary>Identities of the asset-pack item templates to instantiate into the generated game library.</summary>
    private static readonly PropertyKey<IReadOnlyList<string>> AssetPacksKey
        = new("AssetPacks", typeof(DotNetNewTemplateGenerator));

    private readonly IDotNetNewParameterPrompt? prompt;

    /// <summary>Headless ctor (no UI). PrepareForRun returns true without collecting parameter values; callers must <see cref="SetParameters"/> on parameters.Unattended runs.</summary>
    public DotNetNewTemplateGenerator() : this(null) { }

    /// <summary>Editor ctor — <paramref name="prompt"/> collects parameter values via UI in attended PrepareForRun.</summary>
    public DotNetNewTemplateGenerator(IDotNetNewParameterPrompt? prompt)
    {
        this.prompt = prompt;
    }

    public override bool IsSupportingTemplate(TemplateDescription templateDescription)
    {
        ArgumentNullException.ThrowIfNull(templateDescription);
        return templateDescription is TemplateDotNetNewDescription;
    }

    /// <summary>
    /// Sets the parameter values for an unattended template run (CI / programmatic instantiation).
    /// When invoked, <see cref="PrepareForRun"/> bypasses the parameter dialog.
    /// </summary>
    public static void SetParameters(SessionTemplateGeneratorParameters parameters, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.SetTag(ParameterValuesKey, values);
    }

    /// <summary>
    /// Sets the asset packs (template identities) to add to the generated game for an unattended
    /// run. Attended runs collect them from the parameter dialog.
    /// </summary>
    public static void SetAssetPacks(SessionTemplateGeneratorParameters parameters, IReadOnlyList<string> assetPackIdentities)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.SetTag(AssetPacksKey, assetPackIdentities);
    }

    public override async Task<bool> PrepareForRun(SessionTemplateGeneratorParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate();

        // Skip the dialog when running unattended (e.g. CI / programmatic instantiation); the
        // caller is expected to have stuffed ParameterValues directly via SetParameters.
        if (parameters.Unattended || prompt == null)
            return true;

        var description = (TemplateDotNetNewDescription)parameters.Description;
        var template = await ResolveTemplate(description).ConfigureAwait(true);
        if (template == null)
        {
            parameters.Logger.Error($"Could not find dotnet new template '{description.TemplateIdentity}'. Is the matching Stride templates package (Stride.Templates.Games / Stride.Templates.Games.Starters / Stride.Templates.Samples) installed?");
            return false;
        }

        var result = await prompt.PromptAsync(template, description).ConfigureAwait(true);
        if (result == null)
            return false;

        parameters.SetTag(ParameterValuesKey, result.Parameters);
        parameters.SetTag(AssetPacksKey, result.AssetPackIdentities);
        return true;
    }

    public override bool Generate(SessionTemplateGeneratorParameters parameters)
    {
        // The session saves its own solution at Session.SolutionPath, named from the New Project
        // dialog, so the template's solution (named after the project) is not wanted here.
        var sdpkg = InstantiateFiles(parameters, skipSolution: true);
        if (sdpkg == null)
            return false;
        InstantiateAssetPacks(parameters, sdpkg);
        // Content written for an older engine keeps its version here: IntegrateIntoSession runs the package
        // upgraders on it, which migrate the assets and the code and stamp the version themselves.
        if (!UpgradeGeneratedProjects(parameters))
            return false;
        return IntegrateIntoSession(sdpkg, parameters);
    }

    /// <summary>
    /// Headless entry point: runs <see cref="InstantiateFiles"/> + <see cref="UpgradeGeneratedProjects"/>
    /// without touching the session graph or the <see cref="Stride.Core.Reflection.AssemblyContainer"/>.
    /// For test runners and CLI tools that only need the files on disk.
    /// </summary>
    /// <remarks>
    /// Content written for an older engine keeps its version (see <see cref="IsOlderContent"/>): the caller runs the
    /// package upgraders on it, with the asset compiler's <c>upgrade</c> verb.
    /// </remarks>
    public bool GenerateFilesOnly(SessionTemplateGeneratorParameters parameters)
    {
        var sdpkg = InstantiateFiles(parameters);
        if (sdpkg == null)
            return false;
        InstantiateAssetPacks(parameters, sdpkg);
        return UpgradeGeneratedProjects(parameters);
    }

    /// <summary>The templates the asset packs come from; null until the bridge registered them.</summary>
    protected virtual DotNetNewTemplateRegistry? Registry => DotNetNewTemplateBridge.Registry;

    /// <summary>
    /// Instantiates each selected asset-pack item template into the folders the generated game
    /// library lists, the way <c>stride new</c> does — the dotnet new equivalent of the legacy New
    /// Game asset-pack copy. A failing pack is logged but doesn't fail generation; the game itself
    /// is intact without it.
    /// </summary>
    protected virtual void InstantiateAssetPacks(SessionTemplateGeneratorParameters parameters, string sdpkgPath)
    {
        var identities = parameters.TryGetTag(AssetPacksKey);
        if (identities == null || identities.Count == 0)
            return;

        var log = parameters.Logger;
        if (Registry is not { } registry)
        {
            log.Error("DotNetNewTemplateBridge is not initialized; cannot add asset packs.");
            return;
        }

        var package = new AssetPackPlacement.PackageProject(Path.ChangeExtension(sdpkgPath, ".csproj"), IsHead: false);
        var templates = registry.GetTemplatesAsync().GetAwaiter().GetResult();
        var placedPacks = new List<ITemplateInfo>();
        foreach (var identity in identities)
        {
            var packTemplate = templates.FirstOrDefault(t => string.Equals(t.Identity, identity, StringComparison.Ordinal));
            if (packTemplate == null)
            {
                log.Error($"Asset pack template '{identity}' could not be resolved; skipping.");
                continue;
            }
            if (AssetPackRequirements.FindOddVersion(AssetPackRequirements.Of(packTemplate.TagsCollection)) is { } odd)
            {
                log.Error($"Asset pack '{packTemplate.Name}' is not added: it requires {odd.PackageId} {odd.Version}, which is not a version.");
                continue;
            }
            try
            {
                var name = packTemplate.ShortNameList.FirstOrDefault() ?? "asset-pack";
                // The game was just generated, so no file the user edited can be in the way.
                AssetPackPlacement.AddAsync(async staging =>
                {
                    var creation = await registry
                        .InstantiateAsync(packTemplate, name, staging, new Dictionary<string, string>())
                        .ConfigureAwait(false);
                    if (creation.Status != CreationResultStatus.Success)
                        throw new InvalidOperationException($"{creation.Status} — {creation.ErrorMessage}");
                }, name, AssetPackPlacement.GetFolders(package), replace: true).GetAwaiter().GetResult();
                log.Info($"Added asset pack '{packTemplate.Name}'.");
                placedPacks.Add(packTemplate);
            }
            catch (Exception ex)
            {
                log.Error($"Asset pack '{packTemplate.Name}' failed: {ex.Message}", ex);
            }
        }

        try
        {
            AddRequiredReferences(placedPacks, package, log);
        }
        catch (Exception ex)
        {
            log.Error($"Could not add the packages that the asset packs require: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// References in the game library's project the packages that the packs placed in it require, so that the game
    /// restores them with its own. Of the versions that the packs name for a package, the highest is referenced.
    /// </summary>
    private static void AddRequiredReferences(IReadOnlyList<ITemplateInfo> packs, AssetPackPlacement.PackageProject package, ILogger log)
    {
        var required = packs
            .SelectMany(pack => AssetPackRequirements.Of(pack.TagsCollection).Select(requirement => (Pack: pack, Requirement: requirement)))
            .GroupBy(x => x.Requirement.PackageId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MaxBy(x => new PackageVersion(x.Requirement.Version)))
            .ToList();
        var packOf = required.ToDictionary(x => x.Requirement, x => x.Pack);
        var edit = AssetPackRequirements.AddMissingReferences(package.ProjectPath, required.Select(x => x.Requirement).ToList());
        foreach (var requirement in edit.Added)
            log.Info($"Added the package reference {requirement.PackageId} {requirement.Version} to '{package.Name}', for asset pack '{packOf[requirement].Name}'.");
        foreach (var requirement in edit.NotWritten)
            log.Warning($"Asset pack '{packOf[requirement].Name}' requires {requirement.PackageId} {requirement.Version}. '{package.Name}' manages its package versions centrally: add the reference yourself.");
    }

    /// <summary>
    /// Phase 1 — invokes the dotnet new bootstrapper. Writes the project tree under
    /// <see cref="TemplateGeneratorParameters.OutputDirectory"/> and returns the generated .sdpkg path.
    /// <paramref name="skipSolution"/> asks the template not to emit its solution file.
    /// </summary>
    protected virtual string? InstantiateFiles(SessionTemplateGeneratorParameters parameters, bool skipSolution = false)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate();

        var description = (TemplateDotNetNewDescription)parameters.Description;
        var log = parameters.Logger;

        if (DotNetNewTemplateBridge.Registry == null)
        {
            log.Error("DotNetNewTemplateBridge is not initialized; cannot dispatch template.");
            return null;
        }

        var template = ResolveTemplate(description).GetAwaiter().GetResult();
        if (template == null)
        {
            log.Error($"Template '{description.TemplateIdentity}' could not be resolved from the bootstrapper.");
            return null;
        }

        var values = new Dictionary<string, string>(parameters.TryGetTag(ParameterValuesKey) ?? new Dictionary<string, string>());
        if (skipSolution)
            values["skipSolution"] = "true";

        // The dotnet new sourceName substitution is fed by the project name; this is the same
        // value the user typed in GameStudio's New-Project name field.
        var outputDir = parameters.OutputDirectory;
        Directory.CreateDirectory(outputDir);

        ITemplateCreationResult creation;
        try
        {
            creation = DotNetNewTemplateBridge.Registry.InstantiateAsync(template, parameters.Name, outputDir, values)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            log.Error($"Template instantiation failed: {ex.Message}", ex);
            return null;
        }

        if (creation.Status != CreationResultStatus.Success)
        {
            log.Error($"Template instantiation failed: {creation.Status} — {creation.ErrorMessage}");
            return null;
        }

        // Convention: the .sdpkg sits next to its owning .csproj (the game library); per-platform
        // exec csprojs live alongside in sibling directories.
        var sdpkg = Directory
            .EnumerateFiles(outputDir, "*.sdpkg", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (sdpkg == null)
            log.Error("Instantiated template contains no .sdpkg.");
        return sdpkg;
    }

    /// <summary>
    /// Phase 2 — moves the generated projects to this build of the engine: rewrites their Stride.*
    /// <c>PackageReference</c>s to <see cref="StridePackageUpgrader.CurrentVersion"/> (content of this engine's number
    /// names the release, which a <c>-devN</c> build is not), and records that version in each project
    /// (<see cref="PackageUpgrader.UpgradeRecordItem"/>). Runs without a session or
    /// AssemblyContainer — same standalone path the legacy session-load uses internally.
    /// </summary>
    /// <remarks>
    /// Content written for an older engine is left as it is: the package upgraders need the version it came from, and
    /// with this engine's version it would look current and never be upgraded.
    /// </remarks>
    protected virtual bool UpgradeGeneratedProjects(SessionTemplateGeneratorParameters parameters)
    {
        var log = parameters.Logger;
        var csprojs = Directory.EnumerateFiles(parameters.OutputDirectory, "*.csproj", SearchOption.AllDirectories).ToList();

        var contentVersion = GetContentEngineVersion(csprojs);
        if (IsOlder(contentVersion))
        {
            log.Info($"Template content is written for Stride {contentVersion}; the package upgrade brings it to {StridePackageUpgrader.CurrentVersion}.");
            return true;
        }

        foreach (var csproj in csprojs)
        {
            if (!StridePackageUpgrader.UpgradeProjectVersions(csproj, log))
                continue;
            try
            {
                VSProjectHelper.SetUpgradeRecord(csproj, StridePackageUpgrader.UpgraderName, StridePackageUpgrader.CurrentVersion);
            }
            catch (Exception e)
            {
                log.Warning($"Unable to record the Stride version in [{Path.GetFileName(csproj)}]", e);
            }
        }
        return true;
    }

    /// <summary>
    /// Gets whether the projects under <paramref name="directory"/> are written for an older engine than this one, so
    /// that the package upgraders have to run on them.
    /// </summary>
    public static bool IsOlderContent(string directory)
        => IsOlder(GetContentEngineVersion(Directory.EnumerateFiles(directory, "*.csproj", SearchOption.AllDirectories)));

    // Upgrades compare the numbers only: a release and a -devN build of one number hold the same content
    private static bool IsOlder(PackageVersion contentVersion)
        => contentVersion is not null && contentVersion.Version < new PackageVersion(StridePackageUpgrader.CurrentVersion).Version;

    /// <summary>
    /// The Stride.Engine version the instantiated content names, null when none of its projects references it
    /// (a template of assets alone). The prerelease suffix is part of it; upgrades compare the numbers only.
    /// </summary>
    internal static PackageVersion GetContentEngineVersion(IEnumerable<string> csprojPaths)
    {
        foreach (var csprojPath in csprojPaths)
        {
            if (ProjectVersionReader.ReadDeclaredVersion(csprojPath, "Stride.Engine") is { } text && PackageVersion.TryParse(text, out var version))
                return version;
        }

        return null;
    }

    /// <summary>
    /// Phase 3 — wires the generated package into <see cref="TemplateGeneratorParameters.Session"/>:
    /// <see cref="PackageSession.AddExistingProject"/>, per-platform exec registration,
    /// dependency resolution, and asset-reference fixup. Skipped by <see cref="GenerateFilesOnly"/>.
    /// </summary>
    protected virtual bool IntegrateIntoSession(string sdpkgPath, SessionTemplateGeneratorParameters parameters)
    {
        var log = parameters.Logger;

        var loadParams = PackageLoadParameters.Default();
        loadParams.GenerateNewAssetIds = false;  // GUIDs are already fresh per-instantiation via template.json's generated/guid symbols.
        var loaded = parameters.Session.AddExistingProject(sdpkgPath, log, loadParams);
        if (loaded == null)
        {
            log.Error("Failed to add generated project to session.");
            return false;
        }

        // AddExistingProject only registers the library project that owns the .sdpkg; per-platform
        // exec csprojs are siblings and aren't reachable via project references (the dep flow runs
        // exec -> library, not vice versa). Without explicit registration here, the session's
        // VSSolution drops them on save and Run/LivePlay can't find an exec target.
        RegisterPerPlatformExecutables(parameters, sdpkgPath, log);

        // Resolve dependencies for the per-platform exec projects: NuGet restore (so F5/build
        // finds obj/project.assets.json) and FlattenedDependencies graph (so editor flows that
        // walk the exec's deps find library-owned assets like GameSettings).
        parameters.Session.LoadMissingDependencies(log);

        // Remap stale asset references (incl. Archetype) via location fallback. Sample assets
        // can carry archetype refs whose Id was rotated in engine evolution (e.g. animatedmodel's
        // GraphicsCompositor archetype Id is 2E995C78... in the sample, but engine ships
        // 9af5337...). FixAssetReferences uses the existing FindAsset(id) → FindAsset(location)
        // fallback to rewrite the Id to the current engine asset, emitting a warning.
        AssetAnalysis.FixAssetReferences(loaded.Package.Assets);

        return true;
    }

    /// <summary>
    /// Per-platform exec project dir-suffix → <see cref="PlatformType"/>. Matches the
    /// preprocessor's dir naming convention: <c>&lt;Name&gt;.Windows</c>,
    /// <c>&lt;Name&gt;.Linux</c>, etc.
    /// </summary>
    private static readonly (string Suffix, PlatformType Type)[] PlatformSuffixes =
    {
        (".Windows", PlatformType.Windows),
        (".Linux",   PlatformType.Linux),
        (".macOS",   PlatformType.macOS),
        (".iOS",     PlatformType.iOS),
        (".Android", PlatformType.Android),
    };

    /// <summary>
    /// Discovers sibling per-platform exec csprojs (e.g. <c>MyGame.Windows</c> next to
    /// <c>MyGame.Game</c>) and registers each with the session so the session's VSSolution
    /// preserves them on save.
    /// </summary>
    private static void RegisterPerPlatformExecutables(SessionTemplateGeneratorParameters parameters, string sdpkg, LoggerResult log)
    {
        var sdpkgDir = Path.GetDirectoryName(sdpkg);
        var projectRoot = sdpkgDir != null ? Path.GetDirectoryName(sdpkgDir) : null;
        if (projectRoot == null || !Directory.Exists(projectRoot))
            return;
        SolutionProject? hostPlatformProject = null;
        SolutionProject? windowsProject = null;
        foreach (var platformDir in Directory.EnumerateDirectories(projectRoot))
        {
            var dirName = Path.GetFileName(platformDir);
            var match = PlatformSuffixes.FirstOrDefault(p => dirName.EndsWith(p.Suffix, StringComparison.Ordinal));
            if (match.Suffix == null)
                continue;
            var csproj = Path.Combine(platformDir, dirName + ".csproj");
            if (!File.Exists(csproj))
                continue;
            // Package.LoadProject returns a SolutionProject with an empty placeholder Package
            // (no sibling .sdpkg). Type/Platform stay at default until dep-resolution evaluates
            // the MSBuild project, but the session's RegisterProject already uses them for
            // VS-startup ordering — set them explicitly so solution save lists per-platform projects
            // in the same order the preprocessor's GenerateSlnxIfMissing produces.
            var execProject = (SolutionProject)Package.LoadProject(log, csproj);
            execProject.Type = ProjectType.Executable;
            execProject.Platform = match.Type;
            parameters.Session.Projects.Add(execProject);
            log.Info($"Registered platform exec project: {dirName} ({match.Type})");
            if (match.Type == PlatformType.Windows)
                windowsProject = execProject;
            if (hostPlatformProject == null && match.Type == CurrentHostPlatform())
                hostPlatformProject = execProject;
        }
        // Make Session.CurrentProject point at a runnable exec (host platform if among the
        // generated set, else Windows as the GameStudio-only fallback). Without this the
        // Run/LivePlay button can't dispatch (it asserts CurrentProject.Type == Executable),
        // and the solution on save loses the startup-project hint that RegisterProject sets via
        // the Windows-first VSSolution insertion.
        var startupProject = hostPlatformProject ?? windowsProject;
        if (startupProject != null)
            parameters.Session.CurrentProject = startupProject;
    }

    /// <summary>
    /// Maps the OS GameStudio is running on to the matching <see cref="PlatformType"/>. Used
    /// to pick which per-platform exec to surface as Session.CurrentProject after instantiation.
    /// Returns <see cref="PlatformType.Windows"/> as a last-resort fallback (GameStudio is
    /// Windows-only today, so callers can treat that as "the host is Windows").
    /// </summary>
    private static PlatformType CurrentHostPlatform()
    {
        if (OperatingSystem.IsWindows()) return PlatformType.Windows;
        if (OperatingSystem.IsLinux())   return PlatformType.Linux;
        if (OperatingSystem.IsMacOS())   return PlatformType.macOS;
        return PlatformType.Windows;
    }

    /// <summary>
    /// Resolves a <see cref="TemplateDotNetNewDescription"/> back to its <see cref="ITemplateInfo"/>
    /// via the registry. The bridge populates one description per installed template; the bootstrapper
    /// is the source of truth for the live <see cref="ITemplateInfo"/>.
    /// </summary>
    private static async Task<ITemplateInfo?> ResolveTemplate(TemplateDotNetNewDescription description)
    {
        if (DotNetNewTemplateBridge.Registry == null)
            return null;
        var templates = await DotNetNewTemplateBridge.Registry.GetTemplatesAsync().ConfigureAwait(true);
        return templates.FirstOrDefault(t => string.Equals(t.Identity, description.TemplateIdentity, StringComparison.Ordinal));
    }
}
