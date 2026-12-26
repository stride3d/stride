// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.Yaml;
using Stride.Core.Yaml.Serialization;

namespace Stride.TemplateGenerator;

/// <summary>A project that a template references as a package: its path, and the id and version of its package.</summary>
public sealed record TemplatePackageProject(string ProjectPath, string PackageId, string Version);

/// <summary>
/// Transforms a raw sample dir into a staged tree that the dotnet new template engine can pack.
/// See <see cref="Run"/> for the inline-documented step sequence.
/// </summary>
internal class TemplatePreprocessor
{
    /// <summary>The default content of sample .gitignore files</summary>
    private const string GitIgnoreContent = @"# Common files
*.suo
*.user
*.VC.db
*.sdf
*.lock
*.log

# IDE files
_ReSharper*
.vs/
.vscode/*
!.vscode/settings.json
!.vscode/tasks.json
!.vscode/launch.json
!.vscode/extensions.json
*.code-workspace
*.lscache
.idea/

# Building
[Bb]in/
[Oo]bj/

# Backups and cache
Cache/
.stride-backup-*/
";

    /// <summary>Standard dashed GUID format: 8-4-4-4-12 hex digits.</summary>
    private static readonly Regex GuidRegex = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled);

    /// <summary>
    /// Well-known constant GUIDs that look like instance identifiers but are actually fixed type
    /// markers — replacing them with per-instantiation values would break tooling. Skipped by both
    /// the scan and the substitution passes.
    /// </summary>
    private static readonly HashSet<Guid> ReservedGuids = new()
    {
        // .sln project type GUIDs (Microsoft well-knowns).
        new("9A19103F-16F7-4668-BE54-9A1E7A4F7556"), // SDK-style C# project
        new("FAE04EC0-301F-11D3-BF4B-00C04F79EFBC"), // Legacy C# project
        new("2150E333-8FDC-42A3-9474-1A3956D46DE8"), // Solution folder
    };

    /// <summary>
    /// Non-Stride file extensions treated as text for the GUID placeholder + line-ending passes.
    /// Stride assets (any <c>.sd*</c> extension) are picked up via <see cref="IsTextFile"/> so
    /// plugin-defined asset types stay covered without explicit listing.
    /// </summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".targets", ".props", ".config",
        ".json", ".yaml", ".yml",
        ".xml", ".html", ".htm",
        ".md", ".txt", ".gitignore", ".gitattributes", ".editorconfig",
    };

    /// <summary>
    /// Stride asset extensions that store binary payload (rather than the typical YAML).
    /// Anything <c>.sd*</c> not in this set is treated as text.
    /// </summary>
    private static readonly HashSet<string> BinaryStrideExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sdimg",
    };

    /// <summary>
    /// True for files whose content the preprocessor may safely read + rewrite (GUID substitution,
    /// line-ending normalization). Covers non-Stride text extensions plus all <c>.sd*</c> asset
    /// extensions except the known-binary ones.
    /// </summary>
    private static bool IsTextFile(string path)
    {
        var ext = Path.GetExtension(path);
        if (TextExtensions.Contains(ext))
            return true;
        if (ext.StartsWith(".sd", StringComparison.OrdinalIgnoreCase))
            return !BinaryStrideExtensions.Contains(ext);
        return false;
    }

    public string? InputPath { get; set; }
    public string? OutputDirectory { get; set; }
    public string? TemplateName { get; set; }

    /// <summary>
    /// When set, staged <c>.csproj</c> files get this engine version stamped in: every literal
    /// <c>$EngineVersion$</c> (NewGame starter) and every concrete engine-family <c>Stride.*</c>
    /// <c>PackageReference</c> version of this engine's number (a sample commits the release, as
    /// <c>4.5.4-beta</c>, which doesn't restore against a <c>4.5.4-dev2</c> build of it), and every one given by an
    /// MSBuild property alone (<c>$(AcmeStrideVersion)</c>, as a plugin's sample writes it). That content
    /// instantiates as it is for every consumer, including plain <c>dotnet new</c>, which has no
    /// Stride-side rewrite hook.
    /// </summary>
    /// <remarks>
    /// A version of another number stays as the sample commits it: it records the upgrader gates the sample had, so
    /// a project made from a sample behind the engine runs the gates above its version when it is upgraded. The package
    /// of a project of <see cref="PackageProjects"/> keeps its own version, whatever its name.
    /// </remarks>
    public string? EngineVersion { get; set; }

    /// <summary>
    /// Parsed from the input's <c>.sdtpl</c> file (if present). Drives template.json metadata
    /// (Name, Description, identity, etc.) and per-template parameter opt-in via the
    /// <see cref="SdtplMetadata.Parameters"/> list. Null when the input dir has no .sdtpl —
    /// preprocessor falls back to default behavior in that case.
    /// </summary>
    public SdtplMetadata? Sdtpl { get; private set; }

    /// <summary>
    /// Original literal name to rename to <c>MyTemplate</c> across all staged content (file
    /// contents, file names, dir names). When null, auto-detected from the first <c>.sdpkg</c>'s
    /// <c>Name</c> field with any <c>.Game</c> / <c>.Windows</c> / etc. suffix stripped. Set
    /// explicitly via <c>--source-name=X</c> to override.
    ///
    /// No-op when the detected name is already <c>MyTemplate</c> (e.g. NewGame scaffold case).
    /// Required for sample templates: their content is full of literal <c>CSharpBeginner</c>
    /// (or whatever) refs in .cs namespaces, .sd* script type refs, .csproj RootNamespace, etc.,
    /// none of which the dotnet new template engine's <c>sourceName</c> mechanism can substitute
    /// because they don't match the sourceName literal.
    /// </summary>
    public string? SourceName { get; set; }

    /// <summary>
    /// When true, skip the asset prune step. Templates ship larger (unreachable assets included);
    /// escape hatch for the "minimal" pack mode and for diagnostics.
    /// </summary>
    public bool SkipPrune { get; set; }

    /// <summary>
    /// Reference template (NewGame) whose <c>MyTemplate.{Platform}/</c> exec-project folders are
    /// copied verbatim into the staged tree for any platform the input sample doesn't already ship.
    /// Null disables injection.
    /// </summary>
    public string? PlatformTemplatePath { get; set; }

    /// <summary>
    /// Folders of the sample that the template leaves out, relative to <see cref="InputPath"/>, with either separator.
    /// </summary>
    public List<string> ExcludeFolders { get; } = [];

    /// <summary>
    /// Projects outside the sample that ship as packages of their own: a staged project's reference to one becomes a
    /// reference to its package.
    /// </summary>
    public List<TemplatePackageProject> PackageProjects { get; } = [];

    /// <summary>The author written in <c>template.json</c>.</summary>
    public string Author { get; set; } = "Stride";

    /// <summary>The identity of a template whose <c>.sdtpl</c> has no <c>Id</c> is this prefix, a dot and its short name.</summary>
    public string IdentityPrefix { get; set; } = "Stride.Templates";

    /// <summary>
    /// Map of original GUID → placeholder index (1-based). Populated by the GUID scan pass,
    /// consumed by the placeholder substitution pass and template.json emission.
    /// </summary>
    public Dictionary<Guid, int> GuidMap { get; } = new();

    public bool Run(ILogger logger)
    {
        if (string.IsNullOrEmpty(InputPath))
        {
            logger.Error("--preprocess-template requires --input-path=<dir>");
            return false;
        }
        if (string.IsNullOrEmpty(OutputDirectory))
        {
            logger.Error("--preprocess-template requires --output-path=<dir>");
            return false;
        }
        if (!Directory.Exists(InputPath))
        {
            logger.Error($"Input path does not exist: {InputPath}");
            return false;
        }
        if (!ResolveExcludeFolders(logger))
            return false;

        // Parse the sample's .sdtpl if present. Drives template.json metadata + per-template
        // parameter opt-in. Absent .sdtpl is fine — defaults apply.
        var sdtplPath = Directory.EnumerateFiles(InputPath, "*.sdtpl", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (sdtplPath != null)
        {
            Sdtpl = SdtplMetadata.Parse(sdtplPath);
            logger.Info($"Loaded metadata from {Path.GetFileName(sdtplPath)} (Name='{Sdtpl.Name}', Parameters=[{string.Join(", ", Sdtpl.Parameters)}])");
        }

        // Asset packs (!TemplateAssetPack) are content drops, not projects — they take a reduced
        // pipeline: stage Assets/ + Resources/, emit an item-template template.json, done.
        if (Sdtpl?.Type == TemplateType.AssetPack)
            return RunAssetPack(sdtplPath, logger);

        if (Sdtpl?.Requires.Count > 0)
            logger.Warning($"{Path.GetFileName(sdtplPath)}: Requires is for an asset pack; it is ignored here. A game's projects reference their packages themselves.");

        // Stage: recursively mirror input → output. Clean output first to avoid leftover files
        // from prior runs polluting the staged tree.
        if (Directory.Exists(OutputDirectory))
            Directory.Delete(OutputDirectory, recursive: true);
        CopyDirectory(InputPath, OutputDirectory, ExcludedPaths);
        logger.Info($"Staged {InputPath} → {OutputDirectory}");

        // .sdtpl is metadata for the package, not content for the user. Strip from the staged
        // output (the orchestrator's aggregation step reads .sdtpl directly from sample inputs).
        foreach (var stagedSdtpl in Directory.EnumerateFiles(OutputDirectory, "*.sdtpl", SearchOption.TopDirectoryOnly))
            File.Delete(stagedSdtpl);

        // Icon/Screenshot files declared in .sdtpl may point OUTSIDE the sample dir (e.g. the
        // genre starters share samples/Templates/.sdtpl/Icon2*.png). The recursive copy above
        // only mirrors what's inside the sample dir, so external assets need an explicit copy
        // into the staged tree. We deposit them under <output>/.sdtpl/<filename> — sibling to
        // sample-local screenshots — and the GameStudio bridge tries that fallback location
        // when the as-declared relative path doesn't resolve. Sample-local paths need no work
        // (already mirrored by CopyDirectory).
        CopyExternalSdtplAssets(sdtplPath, logger);

        // Dep collapse: for sample templates whose .csproj references shared external asset packs
        // (e.g. Templates/Packs/PrototypingBlocks), inline those packs' Assets/ and Resources/
        // content into the folders of the referencing package and strip the ProjectReference; a
        // project listed in PackageProjects becomes a PackageReference to its package. Intra-template refs (e.g. MyTemplate.Windows → MyTemplate) are preserved. No-op when no
        // .csproj contains an external ProjectReference (e.g. the NewGame scaffold).
        if (!CollapseProjectReferences(logger))
            return false;

        // Asset pruning: drop any asset under the staged tree that isn't reachable from a root
        // (RootAsset, always-mark-as-root type, or transitively depended on by such). For
        // dep-collapsed sample templates this typically prunes 80%+ of inlined-pack assets that
        // the sample doesn't actually use, and then the inlined resources no asset left uses.
        // Pure-text scan (no PackageSession.Load), so it has no engine-assembly dependency and
        // runs in milliseconds.
        if (!SkipPrune)
        {
            DumbPruneUnreachableAssets(logger);
            PruneUnusedPackResources(logger);
        }
        else
            logger.Info("Skipping asset prune");

        // Clean up obj/ and bin/ dirs before the rename pass — the obj/project.nuget.cache files
        // contain stale sample-name references that would confuse the diff, and walking them is
        // slow.
        CleanBuildArtifacts(logger);

        // Sample-name → MyTemplate rename. Replaces the sample's literal name (CSharpBeginner /
        // SpriteStudioDemo / ...) with the sourceName placeholder "MyTemplate" across file
        // contents, file names, and directory names. The template engine then sourceName-
        // substitutes "MyTemplate" → user's -n value at instantiation. No-op when the detected
        // source name is already "MyTemplate" (NewGame scaffold case).
        if (!CheckSourceNameInPackageIds(logger))
            return false;
        RenameSourceName(logger);

        // Copy MyTemplate.{Platform}/ from --platform-template-path for any platform the sample
        // didn't author. EmitTemplateJson's per-platform modifiers then gate the result by the
        // platforms parameter at instantiation. No-op when the flag isn't set.
        if (!InjectMissingPlatforms(logger))
            return false;

        if (Sdtpl?.Type == TemplateType.Sample)
        {
            GenerateSlnx(logger);
            GenerateGitignoreIfMissing(logger);
        }

        // Inject a BasicCameraController placeholder component into the Camera entity, BEFORE
        // the GUID scan so the injected component's Id gets caught by the placeholder pass
        // (fresh GUID per dotnet new instantiation). The type/assembly prefix is the literal
        // "MyTemplate" which the template engine substitutes via sourceName.
        InjectCameraScript(logger);

        // Rewrite the Android activity ScreenOrientation and the engine GameSettings
        // DisplayOrientation into placeholders consumed by the orientation template.json symbols.
        // Only when the template opts into the orientation parameter.
        if (Sdtpl?.HasParameter("orientation") == true)
            InjectOrientationPlaceholders(logger);

        // Scan all text files for unique GUIDs, then rewrite with placeholders. A pre-pass
        // indexes every Id explicitly declared in the staged .sd* tree (the asset's own Id at
        // the top of each file, plus sub-asset Ids like entity / component / render-stage Ids
        // declared within); during the GUID rewrite pass, only Ids in that locally-defined set
        // are placeholdered. Anything else is a reference to something external (engine
        // archetypes like `Archetype: 823a81bf...:DefaultGraphicsCompositorLevel10`, engine
        // compositor camera slot Ids referenced bare from `Slot:` fields, etc.) and must survive
        // intact through instantiation — otherwise the reference dangles at runtime.
        ScanLocallyDefinedIds(logger);
        ScanGuids();
        ApplyPlaceholders();
        logger.Info($"Replaced {GuidMap.Count} unique GUIDs with placeholders");

        // Emit .template.config/template.json with one generated/guid symbol per placeholder,
        // plus multichoice Platforms, HDR/LDR choice, and per-platform sources/modifiers.
        EmitTemplateJson();
        logger.Info($"Wrote template.json with {GuidMap.Count} generated/guid symbols");

        // Each project records the Stride version its content is written for, before the stamp moves its references (see
        // RecordStrideVersion).
        RecordStrideVersion(logger);

        // Engine-version stamp: $EngineVersion$ literals (NewGame) plus concrete Stride.*
        // PackageReference versions (samples), so packed content instantiates against the
        // engine it shipped with. See the EngineVersion property doc.
        if (!string.IsNullOrEmpty(EngineVersion))
            SubstituteEngineVersion(logger);

        // Normalize line endings so the nupkg is byte-identical regardless of build host
        // (Windows checkout = CRLF, Linux CI = LF) and regardless of which step wrote each
        // file. Binary files are excluded via the TextExtensions whitelist.
        NormalizeLineEndings(logger);

        return true;
    }

    /// <summary>
    /// Reduced pipeline for <c>!TemplateAssetPack</c> inputs. An asset pack is a set of assets a
    /// user can add to an existing game (the "Building blocks" / "Materials" checkboxes of the
    /// New Game flow): its <c>Assets/</c> and <c>Resources/</c> subdirs are staged verbatim and
    /// packed as a dotnet new <em>item</em> template, so instantiating into a project dir drops
    /// the content in place. No sourceName rename (asset files keep their names/URLs), no GUID
    /// placeholdering (every instantiation gets the same asset Ids, like the pre-dotnet-new
    /// CopyAssetPacks flow), no prune (pack content is leaf content by design), no platform or
    /// solution machinery.
    /// </summary>
    private bool RunAssetPack(string? sdtplPath, ILogger logger)
    {
        if (!TryResolveRequirements(Path.GetFileName(sdtplPath), logger, out var requirements))
            return false;

        // The top-level folders are what the pack contains. The input is a real project, so its build output is not content.
        var unknownFolders = Directory.EnumerateDirectories(InputPath!)
            .Where(path => !ExcludedPaths.Contains(Path.GetFullPath(path)))
            .Select(path => Path.GetFileName(path))
            .Where(name => name is not ("Assets" or "Resources") && !name.StartsWith('.')
                && !name.Equals("bin", StringComparison.OrdinalIgnoreCase) && !name.Equals("obj", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (unknownFolders.Count > 0)
        {
            logger.Error($"Asset pack input has folders other than Assets/ and Resources/: {string.Join(", ", unknownFolders)} ({InputPath})");
            return false;
        }

        if (Directory.Exists(OutputDirectory))
            Directory.Delete(OutputDirectory, recursive: true);
        Directory.CreateDirectory(OutputDirectory!);

        var staged = 0;
        foreach (var subdir in new[] { "Assets", "Resources" })
        {
            var source = Path.Combine(InputPath!, subdir);
            if (!Directory.Exists(source))
                continue;
            CopyDirectory(source, Path.Combine(OutputDirectory!, subdir), ExcludedPaths);
            staged++;
        }
        if (staged == 0)
        {
            logger.Error($"Asset pack input has no Assets/ or Resources/ dir: {InputPath}");
            return false;
        }
        logger.Info($"Staged asset pack {InputPath} → {OutputDirectory}");

        // Icon/screenshots declared in the .sdtpl (possibly outside the pack dir) land in .sdtpl/.
        CopyExternalSdtplAssets(sdtplPath, logger);

        EmitAssetPackTemplateJson(requirements);
        logger.Info("Wrote item-template template.json");

        NormalizeLineEndings(logger);
        return true;
    }

    /// <summary>
    /// The packages the pack requires, each with a version: the one written with its name, else the one of the
    /// <see cref="PackageProjects"/> project that makes it.
    /// </summary>
    private bool TryResolveRequirements(string? sdtplName, ILogger logger, out IReadOnlyList<AssetPackRequirement> requirements)
    {
        var resolved = new List<AssetPackRequirement>();
        requirements = resolved;
        foreach (var entry in Sdtpl!.Requires)
        {
            var parts = entry.Split('/', 2, StringSplitOptions.TrimEntries);
            if (parts[0].Length == 0)
            {
                logger.Error($"{sdtplName}: Requires has an entry without a package name: '{entry}'.");
                return false;
            }

            var project = PackageProjects.FirstOrDefault(project => project.PackageId.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
            var version = parts is [_, { Length: > 0 } written] ? written : project?.Version;
            if (version is null)
            {
                logger.Error($"{sdtplName}: Requires names '{parts[0]}' without a version, and no StrideTemplatePackageProject makes that package. Write it as {parts[0]}/<version>, or list its project as a StrideTemplatePackageProject.");
                return false;
            }

            var requirement = new AssetPackRequirement(project?.PackageId ?? parts[0], version);
            if (AssetPackRequirements.FindOddVersion([requirement]) is not null)
            {
                logger.Error($"{sdtplName}: Requires names '{requirement.PackageId}' at '{version}', which is not a version. Write a full version, such as 1.2.0.");
                return false;
            }

            var same = resolved.FirstOrDefault(other => other.PackageId.Equals(requirement.PackageId, StringComparison.OrdinalIgnoreCase));
            if (same is null)
            {
                resolved.Add(requirement);
            }
            else if (same.Version != requirement.Version)
            {
                logger.Error($"{sdtplName}: Requires names '{same.PackageId}' at two versions, {same.Version} and {requirement.Version}.");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// template.json for an asset pack: a dotnet new item template with no parameters and no
    /// symbols. Content is copied as-is into the output directory (the game library dir when
    /// driven by GameStudio / the stride CLI). The host reads <paramref name="requirements"/> from a tag and adds the
    /// references to the project that receives the pack.
    /// </summary>
    private void EmitAssetPackTemplateJson(IReadOnlyList<AssetPackRequirement> requirements)
    {
        var configDir = Path.Combine(OutputDirectory!, ".template.config");
        Directory.CreateDirectory(configDir);

        var shortName = TemplateName ?? "stride-pack";
        var identity = Sdtpl?.Id?.ToString() ?? $"{IdentityPrefix}.{shortName}";
        var displayName = JsonEscape(Sdtpl?.Name ?? shortName);
        var description = JsonEscape(Sdtpl?.Description ?? string.Empty);
        var classifications = Sdtpl?.Group is { Length: > 0 } g
            ? string.Join(", ", g.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => $"\"{JsonEscape(p.Trim())}\""))
            : "\"AssetPacks\"";

        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"$schema\": \"http://json.schemastore.org/template\",");
        sb.AppendLine($"  \"author\": \"{JsonEscape(Author)}\",");
        sb.AppendLine($"  \"classifications\": [{classifications}],");
        sb.AppendLine($"  \"identity\": \"{JsonEscape(identity)}\",");
        sb.AppendLine($"  \"name\": \"{displayName}\",");
        sb.AppendLine($"  \"shortName\": \"{shortName}\",");
        if (description.Length > 0)
            sb.AppendLine($"  \"description\": \"{description}\",");
        var requirementsTag = requirements.Count > 0 ? $", \"{AssetPackRequirements.Tag}\": \"{JsonEscape(AssetPackRequirements.Format(requirements))}\"" : "";
        sb.AppendLine($"  \"tags\": {{ \"type\": \"item\"{requirementsTag} }},");
        sb.AppendLine("""
          "sources": [
            {
              "modifiers": [
                { "exclude": [ ".sdtpl/**" ] }
              ]
            }
          ]
        """);
        sb.AppendLine("}");

        File.WriteAllText(Path.Combine(configDir, "template.json"), sb.ToString());
    }

    /// <summary>
    /// Final-pass line-ending normalization. <c>.sln</c>/<c>.slnx</c> → CRLF (VS/dotnet write CRLF on
    /// edit; matching avoids the "Inconsistent line endings" prompt on first save). Everything
    /// else → LF (modern cross-platform convention, matches what <c>dotnet/sdk</c> templates
    /// ship). Only files in the <see cref="TextExtensions"/> whitelist are touched — binaries
    /// (.dds/.png/.fbx/.wav/...) are left untouched.
    /// </summary>
    private void NormalizeLineEndings(ILogger logger)
    {
        var rewritten = 0;
        foreach (var path in EnumerateTextFiles(OutputDirectory!))
        {
            var content = File.ReadAllText(path);
            var normalized = content.Replace("\r\n", "\n");
            var ext = Path.GetExtension(path);
            if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Replace("\n", "\r\n");
            if (normalized != content)
            {
                File.WriteAllText(path, normalized);
                rewritten++;
            }
        }
        logger.Info($"Normalized line endings in {rewritten} text file(s)");
    }

    /// <summary>
    /// Copies any Icon/Screenshot file referenced by the parsed <see cref="Sdtpl"/> whose
    /// canonical location is OUTSIDE <see cref="InputPath"/> into the staged output's
    /// <c>.sdtpl/</c> dir. Sample-local references (path resolves inside the sample dir) are
    /// already covered by the prior recursive copy and need no further action.
    /// </summary>
    private void CopyExternalSdtplAssets(string? sdtplPath, ILogger logger)
    {
        if (Sdtpl == null || sdtplPath == null)
            return;
        var baseDir = Path.GetFullPath(InputPath!);
        var sdtplDir = Path.GetDirectoryName(sdtplPath)!;
        var destDir = Path.Combine(OutputDirectory!, ".sdtpl");

        void Copy(string? relPath)
        {
            if (string.IsNullOrEmpty(relPath))
                return;
            var src = Path.GetFullPath(Path.Combine(sdtplDir, relPath));
            if (!File.Exists(src))
            {
                logger.Warning($"sdtpl asset not found: {relPath} (resolved {src})");
                return;
            }
            // If the asset already lives inside the sample dir, the recursive stage already
            // copied it — skip.
            if (src.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith(baseDir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return;
            Directory.CreateDirectory(destDir);
            var dest = Path.Combine(destDir, Path.GetFileName(src));
            File.Copy(src, dest, overwrite: true);
            logger.Info($"Copied external sdtpl asset {Path.GetFileName(src)} → .sdtpl/");
        }

        Copy(Sdtpl.Icon);
        foreach (var screenshot in Sdtpl.Screenshots)
            Copy(screenshot);
    }

    /// <summary>
    /// Community/third-party <c>Stride.*</c>-prefixed packages that version independently of the
    /// engine; their references pass through the engine-version stamp untouched.
    /// </summary>
    private static readonly string[] NonEnginePackagePrefixes =
    {
        "Stride.Awesome.Shaders", "Stride.Community", "Stride.Dependencies.", "Stride.GNU.",
        "Stride.Mono.", "Stride.OpenTK",
    };

    private static bool IsNonEnginePackage(string packageId)
        => NonEnginePackagePrefixes.Any(prefix => packageId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>The <c>Stride*</c> package references of a project, with their version (an attribute or a child element).</summary>
    private static IEnumerable<(string Include, XObject Version)> StrideReferences(XDocument doc)
    {
        foreach (var reference in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
        {
            var include = (string?)reference.Attribute("Include");
            var version = (XObject?)reference.Attribute("Version") ?? reference.Elements().FirstOrDefault(e => e.Name.LocalName == "Version");
            if (include is not null && version is not null && include.StartsWith("Stride", StringComparison.Ordinal))
                yield return (include, version);
        }
    }

    private static string GetValue(XObject node) => node is XAttribute attribute ? attribute.Value : ((XElement)node).Value;

    /// <summary>
    /// True when a version is only an MSBuild property, <c>$(Name)</c>: the way a plugin's projects share one Stride version.
    /// </summary>
    private static bool IsPropertyVersion(string version)
        => version.Length > 3 && version.StartsWith("$(", StringComparison.Ordinal) && version.EndsWith(')')
            && version.AsSpan(2, version.Length - 3).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-") < 0
            && (char.IsAsciiLetter(version[2]) || version[2] == '_');

    /// <summary>The number of a version, without its prerelease label and build metadata: <c>4.5.4</c> of <c>4.5.4-beta</c>.</summary>
    private static string NumberPart(string version) => version.Split('-', '+')[0];

    /// <summary>Writes a project parsed from <paramref name="content"/> as authored: no added declaration, no reformatting, same newlines.</summary>
    private static void SaveProject(string path, XDocument doc, string content)
    {
        var settings = new XmlWriterSettings { OmitXmlDeclaration = doc.Declaration is null, Indent = false, NewLineHandling = NewLineHandling.None };
        // A declaration names the writer's encoding: UTF-8, as the file is written
        var output = new Utf8StringWriter();
        using (var writer = XmlWriter.Create(output, settings))
            doc.Save(writer);
        // The parser normalizes line ends to LF
        var text = content.Contains("\r\n", StringComparison.Ordinal) ? output.ToString().Replace("\n", "\r\n") : output.ToString();
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }

    private void SubstituteEngineVersion(ILogger logger)
    {
        var files = 0;
        var references = 0;
        foreach (var csproj in Directory.EnumerateFiles(OutputDirectory!, "*.csproj", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(csproj);
            var updated = content.Replace("$EngineVersion$", EngineVersion);
            var doc = XDocument.Parse(updated, LoadOptions.PreserveWhitespace);
            var stamped = 0;
            foreach (var (include, version) in StrideReferences(doc))
            {
                var value = GetValue(version);
                // A version given by a property is the engine's. A remaining $placeholder$ is someone else's substitution
                // point; community packages and listed projects keep their version, and so does a sample on another number.
                if (IsNonEnginePackage(include) || PackageReferenceIds.Contains(include) || value == EngineVersion)
                    continue;
                if (!IsPropertyVersion(value) && (value.Contains('$') || NumberPart(value) != NumberPart(EngineVersion!)))
                    continue;
                if (version is XAttribute versionAttribute)
                    versionAttribute.Value = EngineVersion;
                else
                    ((XElement)version).Value = EngineVersion;
                stamped++;
            }

            if (stamped > 0)
            {
                SaveProject(csproj, doc, content);
                references += stamped;
                files++;
            }
            else if (updated != content)
            {
                File.WriteAllText(csproj, updated);
                files++;
            }
        }
        if (files > 0)
            logger.Info($"Stamped engine version {EngineVersion} into {files} .csproj file(s) ({references} Stride.* reference(s) rewritten)");
    }

    // PackageUpgrader.UpgradeRecordItem and StridePackageUpgrader.UpgraderName: this tool doesn't reference Stride.Assets
    private const string UpgradeRecordItem = "StrideUpgradeRecord";
    private const string StrideUpgraderName = "Stride";

    /// <summary>
    /// Records in every staged <c>.csproj</c> the Stride version its content is written for, in its
    /// <c>StrideUpgradeRecord</c> item of the Stride upgrader: the version of its engine references before the
    /// engine-version stamp (<c>$EngineVersion$</c> is the engine being packed), or, in a project that gets Stride through a
    /// project reference, the version of the template's other projects. A sample stamped to a newer engine thus keeps the
    /// version it went through the upgrade to, as an upgrade records the version it moved a project to.
    /// </summary>
    private void RecordStrideVersion(ILogger logger)
    {
        var projects = Directory.EnumerateFiles(OutputDirectory!, "*.csproj", SearchOption.AllDirectories)
            .Select(path => (Path: path, Content: File.ReadAllText(path)))
            .Select(x => (x.Path, x.Content, Document: XDocument.Parse(x.Content, LoadOptions.PreserveWhitespace)))
            .ToList();

        // A version given by a property is the engine being packed; another $placeholder$ is no version yet
        string? EngineVersionOf(XDocument doc)
            => StrideReferences(doc).Where(x => !IsNonEnginePackage(x.Include) && !PackageReferenceIds.Contains(x.Include))
                .Select(x => GetValue(x.Version))
                .Select(x => string.IsNullOrEmpty(EngineVersion) ? x : IsPropertyVersion(x) ? EngineVersion : x.Replace("$EngineVersion$", EngineVersion))
                .FirstOrDefault(x => !x.Contains('$'));
        var templateVersion = projects.Select(x => EngineVersionOf(x.Document)).FirstOrDefault(x => x is not null);

        var files = 0;
        foreach (var (path, content, doc) in projects)
        {
            if ((EngineVersionOf(doc) ?? templateVersion) is { } version && SetUpgradeRecord(doc, StrideUpgraderName, version))
            {
                SaveProject(path, doc, content);
                files++;
            }
        }
        if (files > 0)
            logger.Info($"Recorded the Stride version in {files} .csproj file(s)");
    }

    /// <summary>
    /// Sets the version in the upgrade record of an upgrader: in its item, else in a new item group at the end of the
    /// project. Returns false when the record already has that version.
    /// </summary>
    private static bool SetUpgradeRecord(XDocument doc, string upgrader, string version)
    {
        var root = doc.Root!;
        var record = root.Descendants().LastOrDefault(e => e.Name.LocalName == UpgradeRecordItem
            && string.Equals((string?)e.Attribute("Include"), upgrader, StringComparison.OrdinalIgnoreCase));
        if (record is not null)
        {
            var current = (XObject?)record.Attribute("Version") ?? record.Elements().LastOrDefault(e => e.Name.LocalName == "Version");
            if (current is not null && GetValue(current) == version)
                return false;
            if (current is XElement element)
                element.Value = version;
            else
                record.SetAttributeValue("Version", version);
            return true;
        }

        var ns = root.Name.Namespace;
        var group = new XElement(ns + "ItemGroup",
            new XText("\n    "),
            new XElement(ns + UpgradeRecordItem, new XAttribute("Include", upgrader), new XAttribute("Version", version)),
            new XText("\n  "));
        if (root.Elements().LastOrDefault() is { } last)
            last.AddAfterSelf(new XText("\n  "), group);
        else
            root.Add(new XText("\n  "), group, new XText("\n"));
        return true;
    }

    /// <summary>
    /// Every Guid the staged tree declares via an <c>Id:</c> line — the asset's own Id at
    /// the top of each .sd* file plus every sub-asset Id nested inside (entity, component,
    /// render-stage, etc.). Populated by <see cref="ScanLocallyDefinedIds"/>; consulted by
    /// <see cref="ScanGuids"/> to distinguish sample-internal Ids (which get rotated per
    /// instantiation via template.json's generated/guid symbols) from external references
    /// (engine archetypes, engine camera-slot Ids, anything else this sample doesn't own —
    /// kept intact so the reference still resolves at runtime).
    /// </summary>
    private readonly HashSet<Guid> LocallyDefinedIds = new();

    /// <summary>
    /// Walks every .sd* file in the staged output and records every Guid declared via an
    /// <c>Id:</c> line (any indent). The top-level <c>Id:</c> declares the asset itself; the
    /// nested ones declare sub-assets that are sample-internal but addressable by Id from
    /// other parts of the file (or other files in the same sample). Both flavors need
    /// placeholdering at instantiation time; everything else (engine refs, cross-pack refs)
    /// stays intact.
    /// </summary>
    private void ScanLocallyDefinedIds(ILogger logger)
    {
        foreach (var path in EnumerateTextFiles(OutputDirectory!))
        {
            // Only .sd* asset files declare assets / sub-assets via "Id:". Other text files
            // (.csproj, .sln, .json) carry GUIDs but they're not declarations — anything
            // there is treated as an external reference and preserved.
            if (!Path.GetExtension(path).StartsWith(".sd", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith("Id:", StringComparison.Ordinal))
                    continue;
                var idStr = trimmed.Substring(3).Trim();
                if (Guid.TryParse(idStr, out var g))
                    LocallyDefinedIds.Add(g);
            }
        }
        logger.Info($"Indexed {LocallyDefinedIds.Count} locally-defined Id(s)");
    }

    private void ScanGuids()
    {
        // Sort for determinism: same input layout produces the same placeholder assignment.
        // Only Ids declared locally (asset's own + sub-asset Ids) get placeholdered. GUIDs
        // not in LocallyDefinedIds are external references (engine archetypes / slots / etc.)
        // and stay intact through preprocessing.
        foreach (var path in EnumerateTextFiles(OutputDirectory!))
        {
            var content = File.ReadAllText(path);
            foreach (Match m in GuidRegex.Matches(content))
            {
                if (Guid.TryParse(m.Value, out var g)
                    && !ReservedGuids.Contains(g)
                    && LocallyDefinedIds.Contains(g)
                    && !GuidMap.ContainsKey(g))
                    GuidMap[g] = GuidMap.Count + 1;
            }
        }
    }

    private void ApplyPlaceholders()
    {
        foreach (var path in EnumerateTextFiles(OutputDirectory!))
        {
            var content = File.ReadAllText(path);
            var rewritten = GuidRegex.Replace(content, m =>
                Guid.TryParse(m.Value, out var g) && GuidMap.TryGetValue(g, out var idx)
                    ? MakePlaceholder(idx)
                    : m.Value);
            if (!ReferenceEquals(rewritten, content))
                File.WriteAllText(path, rewritten);
        }
    }

    /// <summary>
    /// Walks all <c>.csproj</c> files under the staged output and resolves each
    /// <c>&lt;ProjectReference&gt;</c> whose target is outside the sample: a project of
    /// <see cref="PackageProjects"/> becomes a reference to its package, an asset pack is inlined into
    /// the package of that <c>.csproj</c> (see <see cref="InlinePack"/>), and a project that does not exist is
    /// dropped with a warning. Intra-template references (e.g. exec → game library, same staging tree) are left
    /// untouched, unless their target is in a folder the template leaves out.
    /// </summary>
    /// <returns>False when a reference can't be resolved, as the template would not compile.</returns>
    private bool CollapseProjectReferences(ILogger logger)
    {
        var stagedRoot = new DirectoryInfo(OutputDirectory!).FullName;
        var inputRoot = new DirectoryInfo(InputPath!).FullName;
        var totalCopied = 0;
        var totalRefsRemoved = 0;
        var totalPackageReferences = 0;

        foreach (var csprojPath in Directory.EnumerateFiles(OutputDirectory!, "*.csproj", SearchOption.AllDirectories))
        {
            XDocument doc;
            try
            {
                doc = XDocument.Load(csprojPath, LoadOptions.PreserveWhitespace);
            }
            catch (Exception ex)
            {
                logger.Warning($"Could not parse {csprojPath} as XML; skipping dep-collapse: {ex.Message}");
                continue;
            }

            // ProjectReference is always under the default namespace (i.e. no xmlns prefix on SDK
            // csprojs). Match by local name to be robust against either form.
            var refsToRemove = new List<XElement>();
            var changed = false;
            foreach (var refElem in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference").ToList())
            {
                var include = refElem.Attribute("Include")?.Value;
                if (string.IsNullOrEmpty(include))
                    continue;

                // .csproj files conventionally use backslash separators (Windows convention) even
                // when authored cross-platform. Normalize to the current platform so Path.Combine
                // resolves them correctly on Linux/macOS.
                var normalizedInclude = include.Replace('\\', Path.DirectorySeparatorChar);
                // Resolve relative to the ORIGINAL csproj location, not the staged one. The
                // staged copy strips parent dirs, so a sample's "..\..\..\..\Packs\Foo" reference
                // can't resolve from staging. Map the staged path back to its input counterpart.
                var relCsproj = Path.GetRelativePath(stagedRoot, csprojPath);
                var originalCsproj = Path.Combine(inputRoot, relCsproj);
                var refDir = Path.GetDirectoryName(originalCsproj)!;
                var resolved = Path.GetFullPath(Path.Combine(refDir, normalizedInclude));
                var resolvedDir = Path.GetDirectoryName(resolved)!;

                if (IsInFolder(resolvedDir, inputRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                {
                    if (ExcludedPaths.FirstOrDefault(folder => IsInFolder(resolved, folder)) is { } excludedFolder)
                    {
                        logger.Error($"'{Path.GetFileName(csprojPath)}' references '{include}' ({resolved}), which is in the folder '{Path.GetRelativePath(inputRoot, excludedFolder)}' that the template leaves out. Remove the reference, or keep the folder.");
                        return false;
                    }

                    // Intra-template reference — keep. The pre-collapse input tree may contain
                    // multiple csprojs that ref each other (e.g. Foo.Windows → Foo.Game); those
                    // are part of the template, not external packs.
                    continue;
                }

                // Before the check on disk: a listed project needs only its package id and version.
                if (PackageProjects.FirstOrDefault(project => PathComparer.Equals(Path.GetFullPath(project.ProjectPath.Replace('\\', Path.DirectorySeparatorChar)), resolved)) is { } packageProject)
                {
                    ReplaceWithPackageReference(doc, refElem, packageProject);
                    totalPackageReferences++;
                    changed = true;
                    logger.Info($"Replaced ProjectReference '{include}' with the package {packageProject.PackageId} {packageProject.Version}");
                    continue;
                }

                if (!File.Exists(resolved))
                {
                    logger.Warning($"ProjectReference target does not exist on disk: {resolved} (in {csprojPath})");
                    refsToRemove.Add(refElem);
                    continue;
                }

                if (!IsPack(resolved))
                {
                    logger.Error($"'{Path.GetFileName(csprojPath)}' references '{include}' ({resolved}), a project that is neither an asset pack (it has no Assets or Resources folder) nor listed as a StrideTemplatePackageProject. List it, so that the template references its package, or remove the reference.");
                    return false;
                }

                int copiedCount;
                try
                {
                    copiedCount = InlinePack(csprojPath, resolved);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    logger.Error($"Could not inline the pack '{include}' into '{Path.GetFileName(csprojPath)}': {ex.Message}");
                    return false;
                }
                totalCopied += copiedCount;
                logger.Info($"Inlined ProjectReference '{include}' → {copiedCount} files");
                refsToRemove.Add(refElem);
            }

            if (refsToRemove.Count == 0 && !changed)
                continue;

            // Remove the ProjectReference nodes (and their immediate trailing whitespace, if any,
            // to keep the .csproj XML tidy).
            foreach (var elem in refsToRemove)
            {
                if (elem.NextNode is XText whitespace && string.IsNullOrWhiteSpace(whitespace.Value))
                    whitespace.Remove();
                elem.Remove();
                totalRefsRemoved++;
            }
            doc.Save(csprojPath);
        }

        if (totalRefsRemoved > 0)
            logger.Info($"Dep-collapse: removed {totalRefsRemoved} external ProjectReference(s), inlined {totalCopied} files");
        if (totalPackageReferences > 0)
            logger.Info($"Dep-collapse: replaced {totalPackageReferences} ProjectReference(s) with package references");
        return true;
    }

    /// <summary>
    /// Puts a reference to the package of <paramref name="packageProject"/> in the place of a project reference to it,
    /// or only removes the project reference when the project already references the package.
    /// </summary>
    private void ReplaceWithPackageReference(XDocument doc, XElement projectReference, TemplatePackageProject packageProject)
    {
        PackageReferenceIds.Add(packageProject.PackageId);
        var hasPackage = doc.Descendants().Any(e => e.Name.LocalName == "PackageReference"
            && string.Equals((string?)e.Attribute("Include"), packageProject.PackageId, StringComparison.OrdinalIgnoreCase));
        if (hasPackage)
        {
            if (projectReference.NextNode is XText whitespace && string.IsNullOrWhiteSpace(whitespace.Value))
                whitespace.Remove();
            projectReference.Remove();
            return;
        }
        var packageReference = new XElement(projectReference.Name.Namespace + "PackageReference",
            new XAttribute("Include", packageProject.PackageId),
            new XAttribute("Version", packageProject.Version));
        foreach (var attribute in projectReference.Attributes())
        {
            if (attribute.Name.LocalName == "Condition" || PackageReferenceMetadata.Contains(attribute.Name.LocalName))
                packageReference.Add(new XAttribute(attribute));
        }
        foreach (var metadata in projectReference.Elements())
        {
            if (PackageReferenceMetadata.Contains(metadata.Name.LocalName))
                packageReference.Add(new XElement(metadata));
        }
        projectReference.ReplaceWith(packageReference);
    }

    /// <summary>The metadata of a project reference that a package reference also takes.</summary>
    private static readonly HashSet<string> PackageReferenceMetadata = new(StringComparer.Ordinal)
    {
        "PrivateAssets", "IncludeAssets", "ExcludeAssets", "Aliases", "NoWarn",
    };

    /// <summary>The package ids that <see cref="ReplaceWithPackageReference"/> wrote: their versions are the packages' own.</summary>
    private readonly HashSet<string> PackageReferenceIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when a project is an asset pack: its folder has an <c>Assets</c> folder, or resource files.</summary>
    private static bool IsPack(string projectPath)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        var resources = Path.Combine(directory, "Resources");
        return Directory.Exists(Path.Combine(directory, "Assets"))
            || (Directory.Exists(resources) && Directory.EnumerateFiles(resources, "*", SearchOption.AllDirectories).Any());
    }

    /// <summary>
    /// Adds a pack to the package of a staged project as <c>stride new</c> adds one: its
    /// <c>Assets/*</c> into the first asset folder of the package, its <c>Resources/*</c> into the
    /// first resource folder, and the paths of its assets rewritten to lead to its resources there.
    /// Records the resources it writes for <see cref="PruneUnusedPackResources"/>.
    /// </summary>
    /// <returns>The number of files inlined.</returns>
    private int InlinePack(string stagedProjectPath, string packProjectPath)
    {
        var packDirectory = Path.GetDirectoryName(packProjectPath)!;
        var packResources = Path.Combine(packDirectory, "Resources");
        var resources = Directory.Exists(packResources)
            ? Directory.EnumerateFiles(packResources, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(packResources, file)).ToList()
            : [];

        var folders = AssetPackPlacement.GetFolders(new AssetPackPlacement.PackageProject(stagedProjectPath, IsHead: false));
        var upgrade = $"Run 'Stride.AssetCompiler upgrade \"{Path.ChangeExtension(packProjectPath, ".sdpkg")}\" --resave-all' on the pack";
        var advice = new AssetPackPlacement.RefusalAdvice($"{upgrade}, or change the folders of the sample.");
        var copied = 0;
        // The staged project is a copy that the build just made, so no file the user edited can be in the way.
        AssetPackPlacement.AddAsync(staging =>
        {
            copied = CopyContentSubdir(packDirectory, staging, "Assets") + CopyContentSubdir(packDirectory, staging, "Resources");
            return Task.CompletedTask;
        }, Path.GetFileName(packDirectory), folders, replace: true, advice).GetAwaiter().GetResult();

        foreach (var resource in resources)
            InlinedResources.Add(Path.GetFullPath(Path.Combine(folders.Resources!, resource)));
        return copied;
    }

    /// <summary>
    /// Maps a per-platform exec project's suffix to the template parameter name guarding its
    /// inclusion. Mirrors the *Active computed bools emitted by <see cref="EmitParameterSymbols"/>;
    /// the <c>iOS</c> entry uses <c>iOsActive</c> (mixed case) to dodge the customOperations
    /// C++-evaluator clash with the <c>iOS</c> quoteless choice literal.
    /// </summary>
    private static readonly Dictionary<string, string> PlatformActiveSymbol = new(StringComparer.Ordinal)
    {
        { "Windows", "WindowsActive" },
        { "Linux",   "LinuxActive"   },
        { "macOS",   "MacOSActive"   },
        { "iOS",     "iOsActive"     },
        { "Android", "AndroidActive" },
    };

    // Default-startup priority: desktop platforms first, then mobile. The highest-priority platform the
    // user keeps gets the .slnx DefaultStartup. PlatformType (not strings) so the names stay
    // compile-checked; covers every PlatformActiveSymbol platform.
    private static readonly PlatformType[] StartupPlatformPriority =
        [PlatformType.Windows, PlatformType.Linux, PlatformType.macOS, PlatformType.Android, PlatformType.iOS];

    /// <summary>
    /// Synthesizes a <c>MyTemplate.slnx</c> at the staged root, in the place of any solution the sample
    /// ships: that one is written for the samples tree (BepuSample's lists the pack it references by its
    /// path there) and doesn't follow the platforms the user picks. Walks <c>*.csproj</c> under the tree and emits a <c>&lt;Project&gt;</c> for each, wrapping
    /// per-platform exec projects (those whose dir name ends in a known platform suffix) in
    /// <c>#if (XActive)</c> markers so the template engine's SpecialCustomOperations strips
    /// unselected platforms at instantiation. Exactly one exec — the highest-priority platform the
    /// user keeps (<see cref="StartupPlatformPriority"/>) — is marked <c>DefaultStartup</c>, since
    /// .slnx, unlike classic .sln, doesn't pick the startup project from file order.
    /// </summary>
    private void GenerateSlnx(ILogger logger)
    {
        foreach (var shipped in Directory.EnumerateFiles(OutputDirectory!, "*", SearchOption.TopDirectoryOnly).Where(Stride.Core.Solutions.Solution.IsSolutionFile).ToList())
        {
            File.Delete(shipped);
            logger.Info($"Dropped the sample's own solution {Path.GetFileName(shipped)}");
        }

        // Discover csprojs and classify by per-platform suffix (null = the shared game library).
        var projects = new List<(string Csproj, string DirName, string? Platform)>();
        foreach (var csproj in Directory.EnumerateFiles(OutputDirectory!, "*.csproj", SearchOption.AllDirectories))
        {
            var dirName = Path.GetFileName(Path.GetDirectoryName(csproj)!);
            string? platform = null;
            foreach (var p in PlatformActiveSymbol.Keys)
            {
                if (dirName.EndsWith("." + p, StringComparison.Ordinal))
                {
                    platform = p;
                    break;
                }
            }
            projects.Add((csproj, dirName, platform));
        }
        if (projects.Count == 0)
            return;

        string Rel(string csproj) => Path.GetRelativePath(OutputDirectory!, csproj).Replace('\\', '/');

        var sb = new StringBuilder();
        sb.AppendLine("<Solution>");

        // Game library (and any other non-platform project) first; .slnx project order is irrelevant —
        // the startup project is the DefaultStartup below, not the first entry.
        foreach (var p in projects.Where(p => p.Platform == null))
            sb.AppendLine($"  <Project Path=\"{Rel(p.Csproj)}\" />");

        // Per-platform execs in startup priority order. DefaultStartup goes on the first active one: each
        // lower-priority exec claims it only when no higher-priority platform is active, so exactly one
        // DefaultStartup survives whatever set of platforms the user selects.
        var higherPriority = new List<string>();
        foreach (var p in projects.Where(p => p.Platform != null)
                     .OrderBy(p => Enum.TryParse<PlatformType>(p.Platform, out var pt) ? Array.IndexOf(StartupPlatformPriority, pt) : int.MaxValue))
        {
            var rel = Rel(p.Csproj);
            var symbol = PlatformActiveSymbol[p.Platform!];
            if (higherPriority.Count == 0)
            {
                sb.AppendLine($"#if ({symbol})");
                sb.AppendLine($"  <Project Path=\"{rel}\" DefaultStartup=\"true\" />");
                sb.AppendLine("#endif");
            }
            else
            {
                var noneHigher = string.Join(" && ", higherPriority.Select(s => $"!{s}"));
                sb.AppendLine($"#if ({symbol} && {noneHigher})");
                sb.AppendLine($"  <Project Path=\"{rel}\" DefaultStartup=\"true\" />");
                sb.AppendLine($"#elseif ({symbol})");
                sb.AppendLine($"  <Project Path=\"{rel}\" />");
                sb.AppendLine("#endif");
            }
            higherPriority.Add(symbol);
        }

        sb.AppendLine("</Solution>");

        var slnxPath = Path.Combine(OutputDirectory!, "MyTemplate.slnx");
        File.WriteAllText(slnxPath, sb.ToString());
        logger.Info($"Generated MyTemplate.slnx with {projects.Count} project(s)");
    }

    /// <summary>Generates a .gitignore file if it's missing.</summary>
    private void GenerateGitignoreIfMissing(ILogger logger)
    {
        var gitignorePath = Path.Combine(OutputDirectory!, ".gitignore");
        if (!File.Exists(gitignorePath))
        {
            File.WriteAllText(gitignorePath, GitIgnoreContent);
            logger.Info($"Added .gitignore file.");
        }
    }

    /// <summary>
    /// Copies any platform exec-project folder (<c>MyTemplate.{Linux,macOS,iOS,Android,Windows}</c>)
    /// from <see cref="PlatformTemplatePath"/> into the staged output when the sample didn't ship
    /// its own. Verbatim copy: the injected csprojs reference <c>MyTemplate.Game/MyTemplate.Game.csproj</c>
    /// and <c>.sdpkg</c>, so a game without them is an error.
    /// </summary>
    private bool InjectMissingPlatforms(ILogger logger)
    {
        if (string.IsNullOrEmpty(PlatformTemplatePath))
            return true;
        if (!Directory.Exists(PlatformTemplatePath))
        {
            logger.Warning($"--platform-template-path does not exist: {PlatformTemplatePath}");
            return true;
        }
        // Only inject into templates that look like runnable games (have a MyTemplate.Game/
        // shared-library dir). Library-only templates (stride-library) use bare MyTemplate/
        // and shouldn't gain platform exec projects.
        var gameDir = Path.Combine(OutputDirectory!, "MyTemplate.Game");
        if (!Directory.Exists(gameDir))
        {
            logger.Info("No MyTemplate.Game/ shared-library dir in staged tree; skipping platform injection (looks like a library, not a game).");
            return true;
        }
        foreach (var extension in new[] { ".csproj", ".sdpkg" })
        {
            if (!File.Exists(Path.Combine(gameDir, "MyTemplate.Game" + extension)))
            {
                logger.Error($"{InputPath}: the <Name>.Game folder has no <Name>.Game{extension}, which the injected platform projects reference.");
                return false;
            }
        }

        var injected = 0;
        foreach (var srcDir in Directory.EnumerateDirectories(PlatformTemplatePath, "MyTemplate.*", SearchOption.TopDirectoryOnly))
        {
            var dirName = Path.GetFileName(srcDir);
            // Only inject directories that match a known platform suffix (Linux/macOS/iOS/Android/Windows).
            if (!dirName.StartsWith("MyTemplate.", StringComparison.Ordinal))
                continue;
            var suffix = dirName["MyTemplate.".Length..];
            if (!PlatformActiveSymbol.ContainsKey(suffix))
                continue;
            var destDir = Path.Combine(OutputDirectory!, dirName);
            if (Directory.Exists(destDir))
                continue;

            CopyDirectory(srcDir, destDir);
            injected++;
            logger.Info($"Injected platform folder: {dirName}");
        }

        if (injected > 0)
            logger.Info($"Injected {injected} platform folder(s) from {PlatformTemplatePath}");
        return true;
    }

    /// <summary>
    /// Removes <c>obj/</c> and <c>bin/</c> dirs anywhere under the staged tree so stale build
    /// artifacts don't get walked by the rename pass and don't ship in the final template.
    /// </summary>
    private void CleanBuildArtifacts(ILogger logger)
    {
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(OutputDirectory!, "*", SearchOption.AllDirectories).ToList())
        {
            var name = Path.GetFileName(dir);
            if ((name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals("bin", StringComparison.OrdinalIgnoreCase))
                && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
                removed++;
            }
        }
        if (removed > 0)
            logger.Info($"Removed {removed} obj/bin build artifact dir(s) from staged tree");
    }

    /// <summary>
    /// The rename of <see cref="RenameSourceName"/> also reaches the references to the packages of
    /// <see cref="PackageProjects"/>: a sample named <c>Fog</c> that references <c>Acme.Fog</c> would make a template
    /// that references <c>Acme.MyTemplate</c>, then the name of the user's project, which does not restore.
    /// </summary>
    /// <returns>False, with an error, when the sample's name is a part of the id of a package it references.</returns>
    private bool CheckSourceNameInPackageIds(ILogger logger)
    {
        var sourceName = SourceName ?? DetectSourceNameFromSdpkg(logger);
        if (string.IsNullOrEmpty(sourceName) || sourceName == "MyTemplate")
            return true;
        var pattern = SourceNamePattern(sourceName);
        var clashes = PackageReferenceIds.Where(id => pattern.IsMatch(id)).Order(StringComparer.Ordinal).ToList();
        if (clashes.Count == 0)
            return true;
        logger.Error($"The sample's name '{sourceName}' is a part of the package id {string.Join(", ", clashes.Select(id => $"'{id}'"))}, which the template references. "
            + "The template replaces that name with the name of the user's project everywhere, the reference included, so it would name a package that does not exist. Give the sample another name.");
        return false;
    }

    /// <summary>
    /// The sample's name as a word, optionally followed by a Stride executable project's suffix (only the name is
    /// matched: <c>SampleNameApp</c> becomes <c>MyTemplateApp</c>).
    /// </summary>
    private static Regex SourceNamePattern(string sourceName)
        => new($@"\b{Regex.Escape(sourceName)}(?=(App|AppDelegate|Activity)?\b)", RegexOptions.Compiled);

    /// <summary>
    /// Replaces the sample's original literal name with <c>MyTemplate</c> across the staged
    /// tree: text file contents (word-boundary match so prefixed identifiers aren't mangled),
    /// file names, and directory names. Auto-detected from the first <c>.sdpkg</c>'s <c>Name</c>
    /// field if <see cref="SourceName"/> is unset.
    /// </summary>
    private void RenameSourceName(ILogger logger)
    {
        var sourceName = SourceName ?? DetectSourceNameFromSdpkg(logger);
        if (string.IsNullOrEmpty(sourceName))
        {
            logger.Info("No source name detected; skipping rename pass");
            return;
        }
        if (sourceName == "MyTemplate")
        {
            logger.Info("Detected source name is already 'MyTemplate'; skipping rename pass");
            return;
        }

        // Word-boundary regex with optional Stride exec-project suffix lookahead. Matches:
        //   - SampleName             (followed by non-word — covered by \b in lookahead)
        //   - SampleNameApp          (App suffix preserved)
        //   - SampleNameAppDelegate  (iOS pattern)
        //   - SampleNameActivity     (Android pattern)
        // The lookahead means only "SampleName" is consumed; the suffix stays intact, so
        // CSharpBeginnerApp.cs → MyTemplateApp.cs (then sourceName substitutes at instantiation).
        // CSharpBeginnerExtraFoo stays untouched because no boundary follows "SampleName" there.
        var pattern = SourceNamePattern(sourceName);

        // Rewrite file contents first (paths still valid during this pass).
        var filesRewritten = 0;
        foreach (var path in EnumerateTextFiles(OutputDirectory!))
        {
            var content = File.ReadAllText(path);
            var rewritten = pattern.Replace(content, "MyTemplate");
            if (!ReferenceEquals(rewritten, content) && rewritten != content)
            {
                File.WriteAllText(path, rewritten);
                filesRewritten++;
            }
        }

        // Rename files. Collect first, mutate after — modifying a dir while enumerating it is
        // implementation-defined.
        var fileRenames = new List<(string from, string to)>();
        foreach (var path in Directory.EnumerateFiles(OutputDirectory!, "*", SearchOption.AllDirectories))
        {
            var basename = Path.GetFileName(path);
            var newBasename = pattern.Replace(basename, "MyTemplate");
            if (newBasename != basename)
                fileRenames.Add((path, Path.Combine(Path.GetDirectoryName(path)!, newBasename)));
        }
        foreach (var (from, to) in fileRenames)
            File.Move(from, to, overwrite: true);

        // Rename directories bottom-up so parent renames don't invalidate child paths mid-walk.
        var dirRenames = new List<(string from, string to)>();
        foreach (var dir in Directory.EnumerateDirectories(OutputDirectory!, "*", SearchOption.AllDirectories))
        {
            var basename = Path.GetFileName(dir);
            var newBasename = pattern.Replace(basename, "MyTemplate");
            if (newBasename != basename)
                dirRenames.Add((dir, Path.Combine(Path.GetDirectoryName(dir)!, newBasename)));
        }
        // Sort by descending path depth so deepest dirs rename first.
        dirRenames.Sort((a, b) => b.from.Length.CompareTo(a.from.Length));
        foreach (var (from, to) in dirRenames)
            Directory.Move(from, to);

        logger.Info($"Renamed '{sourceName}' → 'MyTemplate' in {filesRewritten} file(s), {fileRenames.Count} file name(s), {dirRenames.Count} dir name(s)");
    }

    /// <summary>
    /// Reads the <c>.sdpkg</c>s' <c>Name:</c> fields, strips a trailing <c>.Game</c> /
    /// <c>.Windows</c> / <c>.Linux</c> / <c>.macOS</c> / <c>.iOS</c> / <c>.Android</c> suffix and
    /// keeps the shortest. Stride convention is <c>SampleName.Game</c> for the library package; the
    /// base name is what gets referenced in code namespaces. The shortest, not the first found: a
    /// plugin's <c>Plugin.Assets</c> package comes before <c>Plugin</c> on some file systems.
    /// </summary>
    private string? DetectSourceNameFromSdpkg(ILogger logger)
    {
        return Directory.EnumerateFiles(OutputDirectory!, "*.sdpkg", SearchOption.AllDirectories)
            .Select(ReadBaseName)
            .Where(x => x != null)
            .OrderBy(x => x!.Length)
            .ThenBy(x => x, StringComparer.Ordinal)
            .FirstOrDefault();

        static string? ReadBaseName(string sdpkg)
        {
            var nameLine = File.ReadLines(sdpkg)
                .FirstOrDefault(l => l.TrimStart().StartsWith("Name:", StringComparison.Ordinal));
            if (nameLine == null)
                return null;

            var name = nameLine.Substring(nameLine.IndexOf(':') + 1).Trim();
            foreach (var suffix in new[] { ".Game", ".Windows", ".Linux", ".macOS", ".iOS", ".Android" })
            {
                if (name.EndsWith(suffix, StringComparison.Ordinal))
                    return name.Substring(0, name.Length - suffix.Length);
            }
            return name;
        }
    }

    /// <summary>
    /// Asset type tags (the YAML <c>!Foo</c> first-line marker) that are always treated as roots,
    /// mirroring the engine's <c>[AssetDescription(AlwaysMarkAsRoot = true)]</c>-decorated types
    /// plus the canonical scene/prefab/compositor entry points that usually anchor a sample.
    /// Hardcoded so the dumb-scan pruner doesn't need an engine ProjectReference to query
    /// <see cref="AssetRegistry"/> at runtime.
    /// </summary>
    private static readonly HashSet<string> AlwaysRootAssetTypeTags = new(StringComparer.Ordinal)
    {
        "GameSettingsAsset",       // [AssetDescription(AlwaysMarkAsRoot = true)]
        "EffectShader",            // [AssetDescription(AlwaysMarkAsRoot = true)]
        "EffectLibrary",           // [AssetDescription(AlwaysMarkAsRoot = true)] (EffectLogAsset)
        "EffectCompositorAsset",   // [AssetDescription(AlwaysMarkAsRoot = true)]
        "ScriptSourceFileAsset",   // [AssetDescription(AlwaysMarkAsRoot = true)] (not normally a .sd file)
    };

    /// <summary>Matches a top-level <c>Id: &lt;dashed-guid&gt;</c> field (no indent).</summary>
    private static readonly Regex TopLevelIdRegex = new(
        @"^Id:\s+([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// Matches a Stride asset reference in <c>&lt;guid&gt;:&lt;location&gt;</c> form. Location can
    /// contain letters, digits, <c>/</c>, <c>.</c>, <c>_</c>, <c>-</c>, and spaces; we stop at
    /// whitespace, comma, or YAML container closers so we don't accidentally swallow trailing
    /// punctuation. The <c>ref!! &lt;guid&gt;</c> intra-asset object reference form has no
    /// <c>:location</c> suffix and therefore can't match.
    /// </summary>
    private static readonly Regex AssetRefRegex = new(
        @"\b([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}):[^\s,}\]]+",
        RegexOptions.Compiled);

    /// <summary>
    /// Pure-text asset pruner: walks every <c>*.sd*</c> file under the staged tree (anything with
    /// a leading <c>!Type</c> YAML tag and top-level <c>Id:</c>), parses outgoing
    /// <c>&lt;guid&gt;:&lt;location&gt;</c> references with a regex, BFS-marks reachable from
    /// RootAssets + always-root types, deletes the unmarked. No engine assemblies, no MSBuild
    /// project resolution. False negatives (pruning a still-referenced asset) are bounded because
    /// Stride YAML uses exactly two cross-asset reference forms (the <c>&lt;guid&gt;:&lt;location&gt;</c>
    /// asset ref and the intra-file <c>ref!! &lt;guid&gt;</c>); only the first is cross-asset and
    /// both <c>BasePartAsset:</c>-style derived refs use the same syntax.
    /// </summary>
    private void DumbPruneUnreachableAssets(ILogger logger)
    {
        var sdpkgPaths = Directory.EnumerateFiles(OutputDirectory!, "*.sdpkg", SearchOption.AllDirectories).ToList();
        var rootIds = new HashSet<Guid>();
        foreach (var sdpkg in sdpkgPaths)
            CollectRootAssets(sdpkg, rootIds);

        // Discover every asset file: any *.sd* file other than .sdpkg that opens with a !Type YAML
        // tag and has a top-level Id field. Filter on extension prefix to avoid reading binaries
        // (and ignore .sdpkg itself, which is the package manifest, not an asset).
        var assetFiles = new Dictionary<Guid, string>();
        var assetTypes = new Dictionary<Guid, string>();
        var outgoing = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var path in Directory.EnumerateFiles(OutputDirectory!, "*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(path);
            if (ext.Length < 3 || !ext.StartsWith(".sd", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ext.Equals(".sdpkg", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ext.Equals(".sdtpl", StringComparison.OrdinalIgnoreCase))
                continue;

            string content;
            try { content = File.ReadAllText(path); }
            catch { continue; }

            // Type tag: very first line, must start with !.
            var newlineIdx = content.IndexOf('\n');
            if (newlineIdx <= 1 || content[0] != '!')
                continue;
            var typeTag = content.Substring(1, newlineIdx - 1).Trim();

            var idMatch = TopLevelIdRegex.Match(content);
            if (!idMatch.Success)
                continue;
            var selfId = Guid.Parse(idMatch.Groups[1].Value);

            assetFiles[selfId] = path;
            assetTypes[selfId] = typeTag;
            if (AlwaysRootAssetTypeTags.Contains(typeTag))
                rootIds.Add(selfId);

            var refs = new HashSet<Guid>();
            foreach (Match m in AssetRefRegex.Matches(content))
            {
                if (Guid.TryParse(m.Groups[1].Value, out var refId) && refId != selfId)
                    refs.Add(refId);
            }
            outgoing[selfId] = refs;
        }

        // BFS from roots, restricted to ids we actually have files for (refs may point to engine
        // assets that aren't in the staged tree — that's expected).
        var reachable = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        foreach (var id in rootIds)
        {
            if (assetFiles.ContainsKey(id) && reachable.Add(id))
                queue.Enqueue(id);
        }
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!outgoing.TryGetValue(id, out var refs))
                continue;
            foreach (var refId in refs)
            {
                if (assetFiles.ContainsKey(refId) && reachable.Add(refId))
                    queue.Enqueue(refId);
            }
        }

        var deleted = 0;
        foreach (var (id, path) in assetFiles)
        {
            if (reachable.Contains(id))
                continue;
            File.Delete(path);
            deleted++;
        }
        if (deleted > 0)
            logger.Info($"Pruned {deleted} unreachable asset file(s) from staged tree");
    }

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or is under it (full paths).</summary>
    private static bool IsInFolder(string path, string folder)
        => path.StartsWith(folder, PathComparison)
            && (path.Length == folder.Length || path[folder.Length] == Path.DirectorySeparatorChar || path[folder.Length] == Path.AltDirectorySeparatorChar);

    /// <summary>Full paths of the folders of <see cref="ExcludeFolders"/>, filled by <see cref="ResolveExcludeFolders"/>.</summary>
    private readonly HashSet<string> ExcludedPaths = new(PathComparer);

    /// <summary>
    /// Checks each entry of <see cref="ExcludeFolders"/>: a folder that exists inside the sample, given by a relative path.
    /// A typo would otherwise ship the folder it meant to leave out.
    /// </summary>
    /// <returns>False when an entry is not such a folder; each one is logged.</returns>
    private bool ResolveExcludeFolders(ILogger logger)
    {
        var inputRoot = Path.GetFullPath(InputPath!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var valid = true;
        foreach (var entry in ExcludeFolders)
        {
            var relative = entry.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
            if (relative.Length == 0 || Path.IsPathRooted(relative))
            {
                logger.Error($"The folder to leave out '{entry}' must be a path relative to the sample folder {inputRoot}.");
                valid = false;
                continue;
            }
            var folder = Path.GetFullPath(Path.Combine(inputRoot, relative));
            if (folder.Length == inputRoot.Length || !IsInFolder(folder, inputRoot))
            {
                logger.Error($"The folder to leave out '{entry}' is not inside the sample folder {inputRoot}.");
                valid = false;
            }
            else if (!Directory.Exists(folder))
            {
                logger.Error($"The folder to leave out '{entry}' does not exist in the sample folder {inputRoot}.");
                valid = false;
            }
            else if (Path.GetRelativePath(inputRoot, folder) is var written && OnDiskName(inputRoot, written) is var onDisk && !string.Equals(written, onDisk, StringComparison.Ordinal))
            {
                // A file system that ignores case finds the folder, but the copy compares full paths as written.
                logger.Error($"The folder to leave out '{entry}' is written '{onDisk}' in the sample folder {inputRoot}: write it the same way.");
                valid = false;
            }
            else
            {
                ExcludedPaths.Add(folder);
            }
        }
        return valid;
    }

    /// <summary>The path of an existing folder under <paramref name="root"/>, with the letter case of each folder on disk.</summary>
    private static string OnDiskName(string root, string relative)
    {
        var current = root;
        var names = new List<string>();
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            var children = Directory.EnumerateDirectories(current).Select(Path.GetFileName).ToList();
            var name = children.FirstOrDefault(child => string.Equals(child, segment, StringComparison.Ordinal))
                ?? children.FirstOrDefault(child => string.Equals(child, segment, StringComparison.OrdinalIgnoreCase))
                ?? segment;
            names.Add(name!);
            current = Path.Combine(current, name!);
        }
        return string.Join(Path.DirectorySeparatorChar, names);
    }

    /// <summary>Full paths of the pack resources <see cref="InlinePack"/> wrote.</summary>
    private readonly HashSet<string> InlinedResources = new(PathComparer);

    /// <summary>
    /// Deletes the inlined pack resources that no asset left after the prune refers to. A pack
    /// asset refers to its resources by relative paths: tagged <c>!file</c>, in the keys of
    /// <c>~SourceHashes</c>. Every key and value of
    /// every asset is tried as such a path, so no form of reference is missed. The sample's own
    /// resources stay: its code may use them.
    /// </summary>
    private void PruneUnusedPackResources(ILogger logger)
    {
        if (InlinedResources.Count == 0)
            return;

        var used = new HashSet<string>(PathComparer);
        foreach (var path in Directory.EnumerateFiles(OutputDirectory!, "*", SearchOption.AllDirectories))
        {
            if (!Path.GetExtension(path).StartsWith(".sd", StringComparison.OrdinalIgnoreCase) || !IsTextFile(path))
                continue;

            var stream = new YamlStream();
            try
            {
                stream.Load(new StringReader(File.ReadAllText(path)));
            }
            catch (YamlException)
            {
                continue;
            }

            var folder = Path.GetDirectoryName(path)!;
            foreach (var scalar in stream.Documents.SelectMany(document => Scalars(document.RootNode)))
            {
                // A key of ~SourceHashes is the hash of the file, '~', then its path.
                foreach (var candidate in new[] { scalar, scalar[(scalar.IndexOf('~') + 1)..] })
                {
                    if (ResolveInlinedResource(folder, candidate) is { } resource)
                        used.Add(resource);
                }
            }
        }

        var deleted = 0;
        foreach (var resource in InlinedResources.Where(resource => !used.Contains(resource) && File.Exists(resource)))
        {
            File.Delete(resource);
            deleted++;
        }
        if (deleted > 0)
            logger.Info($"Pruned {deleted} pack resource file(s) no asset uses from staged tree");
    }

    private static IEnumerable<string> Scalars(YamlNode node) => node switch
    {
        YamlScalarNode scalar => [scalar.Value],
        YamlSequenceNode sequence => sequence.Children.SelectMany(Scalars),
        YamlMappingNode mapping => mapping.Children.SelectMany(child => Scalars(child.Key).Concat(Scalars(child.Value))),
        _ => [],
    };

    private string? ResolveInlinedResource(string folder, string path)
    {
        // Windows drops these from the end of a path, and they aren't part of a file name.
        if (path.Length == 0 || path[^1] == '.' || char.IsWhiteSpace(path[^1]))
            return null;

        try
        {
            var resolved = Path.GetFullPath(Path.Combine(folder, path.Replace('\\', '/')));
            return InlinedResources.Contains(resolved) ? resolved : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses the <c>RootAssets:</c> section of a <c>.sdpkg</c> and adds each entry's leading GUID
    /// to <paramref name="rootIds"/>. Entries are YAML list items of form
    /// <c>- &lt;guid&gt;:&lt;location&gt;</c>; we stop on the next top-level key.
    /// </summary>
    private static void CollectRootAssets(string sdpkgPath, HashSet<Guid> rootIds)
    {
        var inSection = false;
        foreach (var rawLine in File.ReadLines(sdpkgPath))
        {
            if (!inSection)
            {
                if (rawLine.StartsWith("RootAssets:", StringComparison.Ordinal))
                    inSection = true;
                continue;
            }
            // End of section: any non-blank line that's not a list-item entry (indented dash).
            if (rawLine.Length > 0 && !char.IsWhiteSpace(rawLine[0]) && !rawLine.StartsWith("- ", StringComparison.Ordinal))
                break;
            var m = AssetRefRegex.Match(rawLine);
            if (m.Success && Guid.TryParse(m.Groups[1].Value, out var id))
                rootIds.Add(id);
        }
    }

    private static int CopyContentSubdir(string sourceProjectDir, string stagedRoot, string subdirName)
    {
        var sourceSubdir = Path.Combine(sourceProjectDir, subdirName);
        if (!Directory.Exists(sourceSubdir))
            return 0;

        var destSubdir = Path.Combine(stagedRoot, subdirName);
        Directory.CreateDirectory(destSubdir);

        var copied = 0;
        foreach (var srcFile in Directory.EnumerateFiles(sourceSubdir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceSubdir, srcFile);
            var dest = Path.Combine(destSubdir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(srcFile, dest, overwrite: true);
            copied++;
        }
        return copied;
    }

    /// <summary>
    /// Injects a BasicCameraController script component into the Camera entity's Components dict
    /// of the staged MainScene.sdscene. The type/assembly is written as
    /// <c>!MyTemplate.BasicCameraController,MyTemplate</c>; <c>MyTemplate</c> is the
    /// <c>sourceName</c> declared in template.json, which the template engine substitutes with the
    /// user's <c>-n</c> value at instantiation. The component's <c>Id</c> uses a hardcoded GUID
    /// that will be caught by the subsequent GUID-placeholder pass and replaced per-instance; the
    /// 32-hex Components dict key stays literal (file-scoped uniqueness is all that's required).
    /// Skipped silently if no <c>MainScene.sdscene</c> exists (e.g. when preprocessing a sample
    /// that doesn't have a Camera entity).
    /// </summary>
    private void InjectCameraScript(ILogger logger)
    {
        // Skip when BasicCameraController.cs isn't staged (samples, not the NewGame starter): the
        // injected component would reference a missing type and load as unloadable.
        if (!Directory.EnumerateFiles(OutputDirectory!, "BasicCameraController.cs", SearchOption.AllDirectories).Any())
        {
            logger.Info("No BasicCameraController.cs in staged output; skipping camera-script injection");
            return;
        }

        // Inject into every MainScene variant — the dual-pass HDR/LDR orchestrator emits both
        // MainScene.sdscene (HDR) and MainScene.LDR.sdscene (LDR). Each variant has its own
        // Camera entity that needs the script wired up; template.json sources/modifiers picks
        // one variant at instantiation.
        foreach (var scenePath in Directory.EnumerateFiles(OutputDirectory!, "MainScene*.sdscene", SearchOption.AllDirectories))
            InjectCameraScriptInto(scenePath, logger);
    }

    // 32-hex form for the Components-dict key, dashed form for the entity Id field. Caught and
    // replaced per-instance by the subsequent GUID-placeholder pass.
    private const string CameraScriptKeyHex = "ca3e7a5c012aff45b1d7e89014bd58cf";
    private const string CameraScriptIdDashed = "ca3e7a5c-012a-ff45-b1d7-e89014bd58cf";

    private static void InjectCameraScriptInto(string scenePath, ILogger logger)
    {
        // Normalize CRLF → LF so the LF-only markers below work uniformly on both Windows
        // (autocrlf checkouts) and Unix sources.
        var content = File.ReadAllText(scenePath).Replace("\r\n", "\n");

        // Find "Name: Camera" at the canonical entity-field indent (16 spaces) inside Parts.
        const string nameMarker = "\n                Name: Camera\n";
        var nameIdx = content.IndexOf(nameMarker, StringComparison.Ordinal);
        if (nameIdx < 0)
        {
            logger.Warning($"{Path.GetFileName(scenePath)} has no Camera entity at expected indent; skipping camera-script injection");
            return;
        }

        // The Camera's Components block runs from after Name: through to the next entity in Parts
        // (or end of file if Camera is last).
        const string nextEntityMarker = "\n        -   Entity:";
        var nextEntityIdx = content.IndexOf(nextEntityMarker, nameIdx + nameMarker.Length, StringComparison.Ordinal);
        var insertPoint = nextEntityIdx > 0 ? nextEntityIdx : content.Length;

        // Components-dict entries are at indent 20, sub-fields at indent 24.
        var injection =
            $"\n                    {CameraScriptKeyHex}: !MyTemplate.BasicCameraController,MyTemplate.Game"
            + $"\n                        Id: {CameraScriptIdDashed}";

        var rewritten = content.Substring(0, insertPoint) + injection + content.Substring(insertPoint);
        File.WriteAllText(scenePath, rewritten);
        logger.Info($"Injected BasicCameraController placeholder into {Path.GetFileName(scenePath)}");
    }

    /// <summary>
    /// Rewrites orientation values in the staged tree into placeholders the orientation
    /// template.json symbols replace at instantiation: the engine-wide <c>DisplayOrientation</c>
    /// in every GameSettings variant (→ <c>STRIDE_ORIENTATION</c>), the Android activity's
    /// <c>ScreenOrientation</c> (→ <c>STRIDE_ANDROID_ORIENTATION</c>), and the iOS Info.plist's
    /// <c>UIInterfaceOrientation*</c> entry (→ <c>UIInterfaceOrientationSTRIDE_IOS_ORIENTATION</c>).
    /// The source scaffold keeps real, buildable values; only the staged copy is tokenized.
    /// </summary>
    private void InjectOrientationPlaceholders(ILogger logger)
    {
        foreach (var settingsPath in Directory.EnumerateFiles(OutputDirectory!, "GameSettings*.sdgamesettings", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(settingsPath);
            var rewritten = Regex.Replace(content, @"DisplayOrientation:\s*\w+", "DisplayOrientation: STRIDE_ORIENTATION");
            if (rewritten != content)
            {
                File.WriteAllText(settingsPath, rewritten);
                logger.Info($"Injected DisplayOrientation placeholder into {Path.GetFileName(settingsPath)}");
            }
        }

        // ScreenOrientation is an Android-only type, so only the Android activity carries it.
        foreach (var csPath in Directory.EnumerateFiles(OutputDirectory!, "*.cs", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(csPath);
            if (!content.Contains("ScreenOrientation.Landscape", StringComparison.Ordinal))
                continue;
            File.WriteAllText(csPath, content.Replace("ScreenOrientation.Landscape", "ScreenOrientation.STRIDE_ANDROID_ORIENTATION"));
            logger.Info($"Injected ScreenOrientation placeholder into {Path.GetFileName(csPath)}");
        }

        // iOS Info.plist carries UISupportedInterfaceOrientations. The scaffold ships
        // UIInterfaceOrientationLandscapeRight (matching the choice's Default branch); rewrite
        // the orientation token so the iosInterfaceOrientation switch symbol can swap it in.
        foreach (var plistPath in Directory.EnumerateFiles(OutputDirectory!, "Info.plist", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(plistPath);
            if (!content.Contains("UIInterfaceOrientationLandscapeRight", StringComparison.Ordinal))
                continue;
            File.WriteAllText(plistPath, content.Replace("UIInterfaceOrientationLandscapeRight", "UIInterfaceOrientationSTRIDE_IOS_ORIENTATION"));
            logger.Info($"Injected UIInterfaceOrientation placeholder into {Path.GetFileName(plistPath)}");
        }
    }

    private static IEnumerable<string> EnumerateTextFiles(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (IsTextFile(path))
                yield return path;
        }
    }

    /// <summary>
    /// Returns a GUID-shaped placeholder string for the given 1-based index, e.g.
    /// <c>00000000-0000-0000-0000-000000000001</c>. Guaranteed parseable as a Guid; matches the
    /// dashed format the engine YAML uses.
    /// </summary>
    private static string MakePlaceholder(int index) =>
        $"00000000-0000-0000-0000-{index.ToString("x12", CultureInfo.InvariantCulture)}";

    /// <summary>Minimal escaping for embedding a string into a JSON string literal.</summary>
    private static string JsonEscape(string s) => s
        .Replace("\\", "\\\\")
        .Replace("\"", "\\\"")
        .Replace("\n", "\\n")
        .Replace("\r", "\\r")
        .Replace("\t", "\\t");

    private void EmitTemplateJson()
    {
        var configDir = Path.Combine(OutputDirectory!, ".template.config");
        Directory.CreateDirectory(configDir);

        var shortName = TemplateName ?? "stride-template";
        // Identity stable across reinstalls — prefer the .sdtpl Id (UI state survives engine
        // version bumps) and fall back to a name-derived literal for templates without an
        // explicit Id.
        var identity = Sdtpl?.Id?.ToString() ?? $"{IdentityPrefix}.{shortName}";
        var displayName = JsonEscape(Sdtpl?.Name ?? shortName);
        var description = JsonEscape(Sdtpl?.Description ?? string.Empty);
        var defaultName = JsonEscape(Sdtpl?.DefaultOutputName ?? "MyGame");
        var type = Sdtpl?.Type == TemplateType.Sample ? "solution" : "project";
        // Classifications: split "Samples/Graphics" into ["Samples", "Graphics"]; falls back to
        // a flat ["Stride", "Game"] tag when no Group is declared.
        var classifications = Sdtpl?.Group is { Length: > 0 } g
            ? string.Join(", ", g.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => $"\"{JsonEscape(p.Trim())}\""))
            : "\"Stride\", \"Game\"";

        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"$schema\": \"http://json.schemastore.org/template\",");
        sb.AppendLine($"  \"author\": \"{JsonEscape(Author)}\",");
        sb.AppendLine($"  \"classifications\": [{classifications}],");
        sb.AppendLine($"  \"identity\": \"{JsonEscape(identity)}\",");
        sb.AppendLine($"  \"name\": \"{displayName}\",");
        sb.AppendLine($"  \"shortName\": \"{shortName}\",");
        if (description.Length > 0)
            sb.AppendLine($"  \"description\": \"{description}\",");
        sb.AppendLine($"  \"defaultName\": \"{defaultName}\",");
        sb.AppendLine($"  \"tags\": {{ \"language\": \"C#\", \"type\": \"{type}\" }},");
        sb.AppendLine("  \"preferNameDirectory\": true,");
        // sourceName: every literal occurrence of "MyTemplate" in template content + file paths
        // gets replaced with the user's -n value at instantiation. The source tree uses
        // MyTemplate.Game/ for the shared lib and MyTemplate.{Platform}/ for exec projects, so
        // a user running e.g. `dotnet new stride-game -n JumpyClone` lands JumpyClone.Game/ +
        // JumpyClone.Windows/ + JumpyClone.Linux/ — the .Game suffix on the shared lib is
        // preserved to mirror what samples already use.
        sb.AppendLine("  \"sourceName\": \"MyTemplate\",");
        var typeNames = ScanTypeNames();
        EmitCompactNameForm(sb, typeNames);
        sb.AppendLine("  \"symbols\": {");

        EmitCompactNameSymbol(sb);
        EmitTypeNameSymbols(sb, typeNames);
        EmitBaseParameterSymbols(sb);
        if (Sdtpl?.HasParameter("HDR") == true)             EmitHDRSymbol(sb);
        if (Sdtpl?.HasParameter("graphicsProfile") == true) EmitGraphicsProfileSymbol(sb);
        if (Sdtpl?.HasParameter("orientation") == true)     EmitOrientationSymbol(sb);
        // EffectiveHDR depends on both — only meaningful when both are opted-in.
        if (Sdtpl?.HasParameter("HDR") == true && Sdtpl?.HasParameter("graphicsProfile") == true)
            EmitEffectiveHDRComputed(sb);
        EmitGuidSymbols(sb);

        sb.AppendLine("  },");
        EmitSourcesModifiers(sb);
        sb.AppendLine("}");

        File.WriteAllText(Path.Combine(configDir, "template.json"), sb.ToString());
        EmitHostJson(configDir);
    }

    /// <summary>
    /// Emits the sibling <c>dotnetcli.host.json</c> hiding internal params: <c>updateOnly</c>
    /// (Update Platforms) and <c>skipSolution</c> (New Game) are set programmatically by GameStudio,
    /// so <c>isVisible:false</c> keeps them out of the UI/help.
    /// </summary>
    private static void EmitHostJson(string configDir)
    {
        File.WriteAllText(Path.Combine(configDir, "dotnetcli.host.json"), """
            {
              "$schema": "http://json.schemastore.org/dotnetcli.host",
              "symbolInfo": {
                "updateOnly": {
                  "isVisible": "false"
                },
                "skipSolution": {
                  "isVisible": "false"
                }
              }
            }
            """);
    }

    /// <summary>
    /// The form of the name used for project names, namespaces and assembly names: whitespace
    /// removed ("My Test 2" → <c>MyTest2</c>), a dot before a digit turned into an underscore
    /// ("Game 1.5" → <c>Game1_5</c>, where the engine alone would give <c>Game1._5</c>), then the
    /// engine's <c>safe_namespace</c> pass for the remaining characters a C# identifier cannot
    /// contain ("2D Game" → <c>_2DGame</c>).
    /// </summary>
    private static void EmitCompactNameForm(StringBuilder sb, IReadOnlyCollection<string> typeNames)
    {
        var forms = new List<string>
        {
            """    "stripWhitespace": { "identifier": "replace", "pattern": "\\s+", "replacement": "" }""",
            """    "dotBeforeDigit":  { "identifier": "replace", "pattern": "\\.(?=[0-9])", "replacement": "_" }""",
            """    "compactName":     { "identifier": "chain", "steps": [ "stripWhitespace", "dotBeforeDigit", "safe_namespace" ] }""",
            // The type name forms (EmitTypeNameSymbols)
            """    "lastSegment":     { "identifier": "replace", "pattern": "^.*\\.", "replacement": "" }""",
            """    "lowerCase":       { "identifier": "lowerCase" }""",
            """    "typeName":        { "identifier": "chain", "steps": [ "compactName", "lastSegment" ] }""",
            """    "lowerTypeName":   { "identifier": "chain", "steps": [ "typeName", "lowerCase" ] }""",
        };
        foreach (var typeName in typeNames.Where(t => t != LowerTypeNameToken))
        {
            var suffix = typeName["MyTemplate".Length..];
            forms.Add($$"""    "suffix{{suffix}}": { "identifier": "replace", "pattern": "$", "replacement": "{{suffix}}" }""");
            forms.Add($$"""    "typeName{{suffix}}": { "identifier": "chain", "steps": [ "typeName", "suffix{{suffix}}" ] }""");
        }
        sb.AppendLine("  \"forms\": {");
        sb.AppendLine(string.Join("," + Environment.NewLine, forms));
        sb.AppendLine("  },");
    }

    private const string LowerTypeNameToken = "mytemplate";

    // An identifier built on the name (MyTemplateComponent, MyTemplateApp), or the lowercase name (an asset file extension)
    private static readonly Regex TypeNameRegex = new(@"MyTemplate[A-Z][A-Za-z0-9_]*|mytemplate", RegexOptions.Compiled);

    /// <summary>
    /// The identifiers built on the name in the staged tree, in file contents and file names.
    /// </summary>
    private SortedSet<string> ScanTypeNames()
    {
        var typeNames = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(OutputDirectory!, "*", SearchOption.AllDirectories))
        {
            foreach (Match match in TypeNameRegex.Matches(Path.GetFileName(path)))
                typeNames.Add(match.Value);
            if (IsTextFile(path))
            {
                foreach (Match match in TypeNameRegex.Matches(File.ReadAllText(path)))
                    typeNames.Add(match.Value);
            }
        }
        return typeNames;
    }

    /// <summary>
    /// Substitutes the last segment of the compact name for <c>MyTemplate</c> where it starts an identifier, in file
    /// contents and file names: a dotted name keeps its dots in project names and namespaces, while its types are
    /// named after the last segment ("Acme.Fog" gives <c>Acme.Fog.FogComponent</c>, not <c>Acme.FogComponent</c>).
    /// The lowercase <c>mytemplate</c> (an asset file extension) takes the lowercase last segment. A longer token
    /// wins over <c>MyTemplate</c> where both match.
    /// </summary>
    private static void EmitTypeNameSymbols(StringBuilder sb, IReadOnlyCollection<string> typeNames)
    {
        foreach (var typeName in typeNames)
        {
            var transform = typeName == LowerTypeNameToken ? "lowerTypeName" : "typeName" + typeName["MyTemplate".Length..];
            sb.AppendLine($$"""
                    "{{transform}}Symbol": { "type": "derived", "valueSource": "name", "valueTransform": "{{transform}}", "replaces": "{{typeName}}", "fileRename": "{{typeName}}" },
            """);
        }
    }

    /// <summary>
    /// Substitutes the compact form of the name (<see cref="EmitCompactNameForm"/>) for
    /// <c>MyTemplate</c> in both file contents and file names. Left to sourceName alone, the
    /// engine uses its <c>safe_namespace</c> form in contents but the raw <c>-n</c> value in file
    /// names, so "The Quiet Archive" produced <c>The Quiet Archive.Game/The Quiet Archive.Game.csproj</c>
    /// while the .slnx, the ProjectReferences and the sdpkg path all said
    /// <c>The_Quiet_Archive.Game</c>, and the project could not load (#3356). A symbol whose
    /// <c>replaces</c> / <c>fileRename</c> token equals sourceName overrides the engine's own
    /// substitutions (the later operation wins for an identical token). The root directory
    /// (<c>preferNameDirectory</c>) keeps the raw name.
    /// </summary>
    private static void EmitCompactNameSymbol(StringBuilder sb)
    {
        sb.AppendLine("""
                "projectName": { "type": "derived", "valueSource": "name", "valueTransform": "compactName", "replaces": "MyTemplate", "fileRename": "MyTemplate" },
        """);
    }

    /// <summary>
    /// Always-emitted: Platforms multichoice + env-bind / computed-bool chain turning the "Host"
    /// sentinel into per-platform Active bools used by sources/modifiers, plus the
    /// <c>updateOnly</c> flag UpdatePlatforms uses to skip the game library + .sln and the
    /// <c>skipSolution</c> flag New Game uses to skip the .sln alone (both hidden from the UI via
    /// dotnetcli.host.json).
    /// </summary>
    private static void EmitBaseParameterSymbols(StringBuilder sb)
    {
        sb.AppendLine("""
                "platforms": {
                  "type": "parameter",
                  "datatype": "choice",
                  "allowMultipleValues": true,
                  "enableQuotelessLiterals": true,
                  "defaultValue": "host",
                  "choices": [
                    { "choice": "host",    "description": "Detect host OS automatically" },
                    { "choice": "windows", "description": "Windows x64 desktop" },
                    { "choice": "linux",   "description": "Linux x64 desktop" },
                    { "choice": "macos",   "description": "macOS arm64" },
                    { "choice": "ios",     "description": "iOS arm64" },
                    { "choice": "android", "description": "Android arm64/x64" }
                  ]
                },
                "updateOnly": {
                  "type": "parameter",
                  "datatype": "bool",
                  "description": "Emit only per-platform exec projects (skip game library + .sln). Used by GameStudio's Update Platforms flow.",
                  "defaultValue": "false"
                },
                "skipSolution": {
                  "type": "parameter",
                  "datatype": "bool",
                  "description": "Do not emit the .sln; the caller writes its own. Used by GameStudio's New Game flow.",
                  "defaultValue": "false"
                },
                "envOS":     { "type": "bind", "binding": "env:OS",     "defaultValue": "" },
                "envOSTYPE": { "type": "bind", "binding": "env:OSTYPE", "defaultValue": "" },
                "envHOME":   { "type": "bind", "binding": "env:HOME",   "defaultValue": "" },
                "IsMacOS":   { "type": "computed", "value": "(envOSTYPE == \"darwin\")" },
                "IsLinux":   { "type": "computed", "value": "(!IsMacOS && envHOME != \"\" && envOS != \"Windows_NT\")" },
                "IsWindows": { "type": "computed", "value": "(!IsMacOS && !IsLinux)" },
                "WindowsActive": { "type": "computed", "value": "(platforms == \"windows\") || ((platforms == \"host\") && IsWindows)" },
                "LinuxActive":   { "type": "computed", "value": "(platforms == \"linux\")   || ((platforms == \"host\") && IsLinux)"   },
                "MacOSActive":   { "type": "computed", "value": "(platforms == \"macos\")   || ((platforms == \"host\") && IsMacOS)"   },
                "iOsActive":     { "type": "computed", "value": "(platforms == \"ios\")"     },
                "AndroidActive": { "type": "computed", "value": "(platforms == \"android\")" },
        """);
    }

    /// <summary>Per-template opt-in HDR bool parameter.</summary>
    private static void EmitHDRSymbol(StringBuilder sb) => sb.AppendLine("""
                "HDR": {
                  "type": "parameter",
                  "datatype": "bool",
                  "description": "Use HDR rendering pipeline (requires graphicsProfile >= 10.0)",
                  "defaultValue": "true"
                },
    """);

    /// <summary>Per-template opt-in GraphicsProfile choice.</summary>
    private static void EmitGraphicsProfileSymbol(StringBuilder sb) => sb.AppendLine("""
                "graphicsProfile": {
                  "type": "parameter",
                  "datatype": "choice",
                  "description": "Graphics feature level",
                  "defaultValue": "10.0",
                  "choices": [
                    { "choice": "9.0",  "description": "Shader Model 3 (D3D9, no HDR)" },
                    { "choice": "10.0", "description": "Shader Model 4 (D3D10)" },
                    { "choice": "11.0", "description": "Shader Model 5 (D3D11)" }
                  ]
                },
    """);

    /// <summary>
    /// Per-template opt-in mobile display Orientation choice. The choice values match the engine's
    /// <c>RequiredDisplayOrientation</c> enum names, so the parameter replaces the GameSettings
    /// placeholder verbatim. Android and iOS use platform-native enums (<c>ScreenOrientation</c> /
    /// <c>UIInterfaceOrientation*</c>), so a switch symbol maps the choice onto each:
    /// Android — Default/LandscapeRight → Landscape, LandscapeLeft → ReverseLandscape, Portrait → Portrait;
    /// iOS     — Default/LandscapeRight → LandscapeRight, LandscapeLeft → LandscapeLeft, Portrait → Portrait.
    /// </summary>
    private static void EmitOrientationSymbol(StringBuilder sb) => sb.AppendLine("""
                "orientation": {
                  "type": "parameter",
                  "datatype": "choice",
                  "description": "Display orientation (mobile)",
                  "defaultValue": "Default",
                  "replaces": "STRIDE_ORIENTATION",
                  "choices": [
                    { "choice": "Default"        },
                    { "choice": "LandscapeLeft"  },
                    { "choice": "LandscapeRight" },
                    { "choice": "Portrait"       }
                  ]
                },
                "androidScreenOrientation": {
                  "type": "generated",
                  "generator": "switch",
                  "replaces": "STRIDE_ANDROID_ORIENTATION",
                  "parameters": {
                    "evaluator": "C++",
                    "datatype": "string",
                    "cases": [
                      { "condition": "(orientation == \"LandscapeLeft\")", "value": "ReverseLandscape" },
                      { "condition": "(orientation == \"Portrait\")",      "value": "Portrait" },
                      { "condition": "",                                   "value": "Landscape" }
                    ]
                  }
                },
                "iosInterfaceOrientation": {
                  "type": "generated",
                  "generator": "switch",
                  "replaces": "STRIDE_IOS_ORIENTATION",
                  "parameters": {
                    "evaluator": "C++",
                    "datatype": "string",
                    "cases": [
                      { "condition": "(orientation == \"LandscapeLeft\")", "value": "LandscapeLeft" },
                      { "condition": "(orientation == \"Portrait\")",      "value": "Portrait" },
                      { "condition": "",                                   "value": "LandscapeRight" }
                    ]
                  }
                },
    """);

    /// <summary>Computed bool used by HDR/LDR scene-variant sources/modifiers. Requires both HDR + GraphicsProfile.</summary>
    private static void EmitEffectiveHDRComputed(StringBuilder sb) => sb.AppendLine("""
                "EffectiveHDR":  { "type": "computed", "value": "(HDR && (graphicsProfile != \"9.0\"))" },
    """);

    /// <summary>
    /// Emits the <c>sources/modifiers</c> block that excludes per-platform exec-project
    /// directories when their corresponding <c>*Active</c> computed bool is false. Each modifier
    /// fires independently, so any combination of <c>--Platforms</c> selections produces a tree
    /// containing exactly the chosen per-platform projects (plus the platform-agnostic library
    /// project with its nested <c>Assets/</c> / <c>Resources/</c>). Per-platform <c>.sln</c>
    /// Project blocks are stripped at instantiation by the conditional <c>#if</c> markers
    /// processed via SpecialCustomOperations.
    /// </summary>
    private void EmitSourcesModifiers(StringBuilder sb)
    {
        sb.AppendLine("""
          "sources": [
            {
              "modifiers": [
                { "condition": "(!WindowsActive)", "exclude": [ "MyTemplate.Windows/**" ] },
                { "condition": "(!LinuxActive)",   "exclude": [ "MyTemplate.Linux/**"   ] },
                { "condition": "(!MacOSActive)",   "exclude": [ "MyTemplate.macOS/**"   ] },
                { "condition": "(!iOsActive)",     "exclude": [ "MyTemplate.iOS/**"     ] },
                { "condition": "(!AndroidActive)", "exclude": [ "MyTemplate.Android/**" ] },
                { "condition": "(updateOnly)",     "exclude": [ "MyTemplate.Game/**", "*.slnx" ] },
                { "condition": "(skipSolution)",   "exclude": [ "*.slnx" ] },
                { "exclude": [ ".sdtpl/**" ] }
        """);
        if (Sdtpl?.HasParameter("HDR") == true && Sdtpl?.HasParameter("GraphicsProfile") == true)
        {
            // HDR/LDR scene-variant selection. References EffectiveHDR computed bool; only
            // emitted when both HDR + GraphicsProfile are opted in (EffectiveHDR depends on
            // both).
            sb.AppendLine("""
                ,
                { "condition": "(EffectiveHDR)",  "exclude": [ "**/*.LDR.*" ] },
                { "condition": "(!EffectiveHDR)",
                  "exclude": [
                    "MyTemplate.Game/Assets/Sphere Material.sdmat",
                    "MyTemplate.Game/Assets/Ground Material.sdmat",
                    "MyTemplate.Game/Assets/Sphere.sdpromodel",
                    "MyTemplate.Game/Assets/Ground.sdpromodel",
                    "MyTemplate.Game/Assets/Skybox texture.sdtex",
                    "MyTemplate.Game/Assets/Skybox.sdsky",
                    "MyTemplate.Game/Assets/MainScene.sdscene",
                    "MyTemplate.Game/Assets/GameSettings.sdgamesettings",
                    "MyTemplate.Game/Assets/GraphicsCompositor.sdgfxcomp"
                  ],
                  "rename": {
                    "MyTemplate.Game/Assets/Sphere Material.LDR.sdmat":            "MyTemplate.Game/Assets/Sphere Material.sdmat",
                    "MyTemplate.Game/Assets/Ground Material.LDR.sdmat":            "MyTemplate.Game/Assets/Ground Material.sdmat",
                    "MyTemplate.Game/Assets/Sphere.LDR.sdpromodel":                "MyTemplate.Game/Assets/Sphere.sdpromodel",
                    "MyTemplate.Game/Assets/Ground.LDR.sdpromodel":                "MyTemplate.Game/Assets/Ground.sdpromodel",
                    "MyTemplate.Game/Assets/Skybox texture.LDR.sdtex":             "MyTemplate.Game/Assets/Skybox texture.sdtex",
                    "MyTemplate.Game/Assets/Skybox.LDR.sdsky":                     "MyTemplate.Game/Assets/Skybox.sdsky",
                    "MyTemplate.Game/Assets/MainScene.LDR.sdscene":                "MyTemplate.Game/Assets/MainScene.sdscene",
                    "MyTemplate.Game/Assets/GameSettings.LDR.sdgamesettings":      "MyTemplate.Game/Assets/GameSettings.sdgamesettings",
                    "MyTemplate.Game/Assets/GraphicsCompositor.LDR.sdgfxcomp":     "MyTemplate.Game/Assets/GraphicsCompositor.sdgfxcomp"
                  }
                }
            """);
        }
        sb.AppendLine("""
              ]
            }
          ],
          "SpecialCustomOperations": {
            "**/*.slnx": {
              "operations": [
                {
                  "type": "conditional",
                  "configuration": {
                    "if":     [ "#if" ],
                    "else":   [ "#else" ],
                    "elseif": [ "#elseif" ],
                    "endif":  [ "#endif" ],
                    "trim":      true,
                    "wholeLine": true,
                    "evaluator": "C++"
                  }
                }
              ]
            }
          }
        """);
    }

    private void EmitGuidSymbols(StringBuilder sb)
    {
        // One generated/guid symbol per GUID in the map. Each gets a fresh GUID at instantiation,
        // applied consistently everywhere the placeholder appears (the template engine does a
        // literal string replace).
        var entries = new List<KeyValuePair<int, string>>();
        foreach (var kv in GuidMap)
            entries.Add(new KeyValuePair<int, string>(kv.Value, MakePlaceholder(kv.Value)));
        entries.Sort((a, b) => a.Key.CompareTo(b.Key));
        for (var i = 0; i < entries.Count; i++)
        {
            var idx = entries[i].Key;
            var placeholder = entries[i].Value;
            var trailingComma = i < entries.Count - 1 ? "," : "";
            sb.AppendLine($"    \"g{idx}\": {{ \"type\": \"generated\", \"generator\": \"guid\", \"replaces\": \"{placeholder}\", \"parameters\": {{ \"format\": \"D\" }} }}{trailingComma}");
        }
    }

    /// <summary>Directory names never staged into a template: build outputs and editor/VS state.</summary>
    private static readonly HashSet<string> ExcludedCopyDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".vs",
    };

    /// <summary>Prefix of the timestamped folders an upgrade leaves next to a project, also never staged.</summary>
    private const string UpgradeBackupDirPrefix = ".stride-backup-";

    /// <summary>
    /// Copies a folder and its subfolders, without build outputs, editor state and the folders of <paramref name="skip"/>
    /// (full paths).
    /// </summary>
    public static void CopyDirectory(string source, string dest, IReadOnlySet<string>? skip = null)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            // A sample's nuget.config names feeds of its own repository, which a project made from the template doesn't have.
            if (string.Equals(Path.GetFileName(file), "nuget.config", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var subdir in Directory.EnumerateDirectories(source))
        {
            // Skip build outputs / editor state: they bloat the package and their deep asset-build
            // cache paths blow past Windows MAX_PATH once nested under the staging dir.
            var name = Path.GetFileName(subdir);
            if (ExcludedCopyDirs.Contains(name) || name.StartsWith(UpgradeBackupDirPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (skip is { Count: > 0 } && skip.Contains(Path.GetFullPath(subdir)))
                continue;
            CopyDirectory(subdir, Path.Combine(dest, name), skip);
        }
    }
}
