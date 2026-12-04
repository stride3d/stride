// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Writes the asset build manifest (.sdbuild) of a project: what the asset compiler needs from it.
/// </summary>
/// <remarks>
/// The file is written only when its content changes, so the timestamps of what depends on it stay stable.
/// </remarks>
public class StrideWriteAssetBuildManifest : Task
{
    [Required]
    public string ManifestPath { get; set; }

    public string ProjectFile { get; set; }

    public string PackagePath { get; set; }

    public string PackageName { get; set; }

    public string PackageVersion { get; set; }

    public string TargetFramework { get; set; }

    public string ProjectAssetsFile { get; set; }

    public string RootNamespace { get; set; }

    public string AssetNamespace { get; set; }

    public string AssetNamespaceUsings { get; set; }

    public string PackageKind { get; set; }

    public string PackageToolkit { get; set; }

    public ITaskItem[] CompanionPackages { get; set; }

    [Required]
    public string ProjectDirectory { get; set; }

    public string ExcludeDirectory { get; set; }

    public string Extensions { get; set; }

    public ITaskItem[] HostAssemblies { get; set; }

    public ITaskItem[] ReferencedManifests { get; set; }

    public ITaskItem[] CompanionManifests { get; set; }

    public ITaskItem[] CandidateItems { get; set; }

    public override bool Execute()
    {
        var sep = Path.DirectorySeparatorChar;
        var manifestDir = Path.GetDirectoryName(Path.GetFullPath(ManifestPath));
        var manifestBaseUri = new Uri(manifestDir + sep);
        var projectDirPrefix = Path.GetFullPath(ProjectDirectory).TrimEnd(sep) + sep;
        var extensions = new HashSet<string>(
            Extensions.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim().ToLowerInvariant()),
            StringComparer.Ordinal);

        Func<string, string> rel = p => Uri.UnescapeDataString(manifestBaseUri.MakeRelativeUri(new Uri(Path.GetFullPath(p))).ToString());
        Func<string, string> q = s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        var sb = new StringBuilder();
        sb.AppendLine("!AssetBuildManifest");
        sb.AppendLine("Version: 1");
        if (!string.IsNullOrEmpty(ProjectFile))
            sb.AppendLine("ProjectFile: " + q(rel(ProjectFile)));
        if (!string.IsNullOrEmpty(PackagePath))
            sb.AppendLine("PackageFile: " + q(rel(PackagePath)));
        if (!string.IsNullOrEmpty(PackageName))
            sb.AppendLine("PackageName: " + q(PackageName));
        if (!string.IsNullOrEmpty(PackageVersion))
            sb.AppendLine("PackageVersion: " + q(PackageVersion));
        if (!string.IsNullOrEmpty(TargetFramework))
            sb.AppendLine("TargetFramework: " + q(TargetFramework));
        if (!string.IsNullOrEmpty(ProjectAssetsFile))
            sb.AppendLine("NuGetLockFile: " + q(rel(ProjectAssetsFile)));
        if (!string.IsNullOrEmpty(RootNamespace))
            sb.AppendLine("RootNamespace: " + q(RootNamespace));
        if (!string.IsNullOrEmpty(AssetNamespace))
            sb.AppendLine("AssetNamespace: " + q(AssetNamespace));
        var usings = new SortedSet<string>((AssetNamespaceUsings ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(u => u.Trim()).Where(u => u.Length > 0), StringComparer.Ordinal);
        if (usings.Count > 0)
        {
            sb.AppendLine("AssetNamespaceUsings:");
            foreach (var entry in usings)
                sb.AppendLine("    - " + q(entry));
        }
        if (!string.IsNullOrWhiteSpace(PackageKind))
            sb.AppendLine("PackageKind: " + PackageKind.Trim());
        if (!string.IsNullOrWhiteSpace(PackageToolkit))
            sb.AppendLine("PackageToolkit: " + q(PackageToolkit.Trim()));

        // Companions: the project path always for a project, the id, version, kind and toolkit when known
        var companions = new List<string[]>();
        foreach (var item in CompanionPackages ?? new ITaskItem[0])
        {
            var project = item.GetMetadata("Project");
            companions.Add(new[]
            {
                item.GetMetadata("Kind").Trim(),
                string.IsNullOrWhiteSpace(project) ? "" : rel(project),
                item.GetMetadata("PackageId").Trim(),
                item.GetMetadata("PackageVersion").Trim(),
                item.GetMetadata("Replaces"),
                item.GetMetadata("Toolkit").Trim(),
            });
        }
        companions.Sort((a, b) => string.CompareOrdinal(a[0] + "|" + a[1] + "|" + a[2], b[0] + "|" + b[1] + "|" + b[2]));
        if (companions.Count > 0)
        {
            sb.AppendLine("CompanionPackages:");
            foreach (var companion in companions)
            {
                var lines = new List<string>();
                if (companion[0].Length > 0)
                    lines.Add("Kind: " + companion[0]);
                if (companion[1].Length > 0)
                    lines.Add("Project: " + q(companion[1]));
                if (companion[2].Length > 0)
                    lines.Add("Package: " + q(companion[2]));
                if (companion[3].Length > 0)
                    lines.Add("Version: " + q(companion[3]));
                if (companion[5].Length > 0)
                    lines.Add("Toolkit: " + q(companion[5]));
                var replaces = companion[4].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(r => r.Trim()).Where(r => r.Length > 0).ToList();
                if (replaces.Count > 0)
                {
                    lines.Add("Replaces:");
                    foreach (var replaced in replaces)
                        lines.Add("  - " + q(replaced));
                }
                for (var i = 0; i < lines.Count; i++)
                    sb.AppendLine((i == 0 ? "    - " : "      ") + lines[i]);
            }
        }

        var assemblies = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in HostAssemblies ?? new ITaskItem[0])
        {
            var path = item.GetMetadata("FullPath");
            if (!string.IsNullOrEmpty(path))
                assemblies.Add(rel(path));
        }
        if (assemblies.Count > 0)
        {
            sb.AppendLine("HostAssemblies:");
            foreach (var assembly in assemblies)
                sb.AppendLine("    - " + q(assembly));
        }

        var manifests = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in ReferencedManifests ?? new ITaskItem[0])
        {
            var path = item.GetMetadata("FullPath");
            if (!string.IsNullOrEmpty(path))
                manifests.Add(rel(path));
        }
        if (manifests.Count > 0)
        {
            sb.AppendLine("ReferencedManifests:");
            foreach (var manifest in manifests)
                sb.AppendLine("    - " + q(manifest));
        }

        var companionManifests = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in CompanionManifests ?? new ITaskItem[0])
        {
            var path = item.GetMetadata("FullPath");
            if (!string.IsNullOrEmpty(path))
                companionManifests.Add(rel(path));
        }
        if (companionManifests.Count > 0)
        {
            sb.AppendLine("CompanionManifests:");
            foreach (var manifest in companionManifests)
                sb.AppendLine("    - " + q(manifest));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<KeyValuePair<string, string>>();
        var excludePrefix = string.IsNullOrEmpty(ExcludeDirectory) ? null : Path.GetFullPath(ExcludeDirectory).TrimEnd(sep) + sep;
        foreach (var item in CandidateItems ?? new ITaskItem[0])
        {
            if (!string.IsNullOrEmpty(item.GetMetadata("AutoGen")))
                continue;
            var full = item.GetMetadata("FullPath");
            if (string.IsNullOrEmpty(full))
                continue;
            var extension = Path.GetExtension(full);
            if (extension == null || !extensions.Contains(extension.ToLowerInvariant()))
                continue;
            full = Path.GetFullPath(full);
            if (excludePrefix != null && full.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seen.Add(full))
                continue;
            var link = item.GetMetadata("Link");
            // Items outside the project directory get a link
            if (string.IsNullOrEmpty(link) && !full.StartsWith(projectDirPrefix, StringComparison.OrdinalIgnoreCase))
                link = Path.GetFileName(full);
            entries.Add(new KeyValuePair<string, string>(rel(full), string.IsNullOrEmpty(link) ? null : link.Replace('\\', '/')));
        }
        entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        if (entries.Count > 0)
        {
            sb.AppendLine("ProjectAssets:");
            foreach (var entry in entries)
            {
                sb.AppendLine("    - Path: " + q(entry.Key));
                if (entry.Value != null)
                    sb.AppendLine("      Link: " + q(entry.Value));
            }
        }

        var text = sb.ToString();
        if (!File.Exists(ManifestPath) || File.ReadAllText(ManifestPath) != text)
        {
            Directory.CreateDirectory(manifestDir);
            File.WriteAllText(ManifestPath, text);
        }
        return !Log.HasLoggedErrors;
    }
}
