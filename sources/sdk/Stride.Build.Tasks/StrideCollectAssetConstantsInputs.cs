// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Reads the asset folders of a package (.sdpkg) and gives its asset files, its shaders and its URL namespace, the inputs
/// of the asset constants generator.
/// </summary>
public class StrideCollectAssetConstantsInputs : Task
{
    [Required]
    public string PackagePath { get; set; }

    public string AssetNamespace { get; set; }

    public string PackageName { get; set; }

    [Output]
    public ITaskItem[] ShaderFiles { get; set; }

    [Output]
    public string AssetFiles { get; set; }

    [Output]
    public string ResolvedNamespace { get; set; }

    public override bool Execute()
    {
        Func<string, string> unquote = s =>
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                s = s.Substring(1, s.Length - 2).Replace("\\\\", "\\").Replace("\\\"", "\"");
            return s;
        };

        // Line-based scan of the authored sdpkg: Meta.Name + AssetFolders paths.
        var authoredName = (string)null;
        var folderPaths = new List<string>();
        string topLevelKey = null;
        foreach (var rawLine in File.ReadAllLines(PackagePath))
        {
            if (rawLine.Length == 0)
                continue;
            if (!char.IsWhiteSpace(rawLine[0]) && rawLine[0] != '-')
            {
                var colon = rawLine.IndexOf(':');
                topLevelKey = colon > 0 ? rawLine.Substring(0, colon).Trim() : null;
                continue;
            }
            var line = rawLine.TrimStart(' ', '-');
            if (topLevelKey == "Meta" && authoredName == null && line.StartsWith("Name:", StringComparison.Ordinal))
                authoredName = unquote(line.Substring("Name:".Length));
            else if (topLevelKey == "AssetFolders" && line.StartsWith("Path:", StringComparison.Ordinal))
            {
                var value = line.Substring("Path:".Length).Trim();
                if (value.StartsWith("!dir", StringComparison.Ordinal))
                    value = value.Substring("!dir".Length);
                value = unquote(value);
                if (value.Length > 0)
                    folderPaths.Add(value);
            }
        }

        // URL namespace, mirroring the session loader: explicit custom value wins;
        // true/false/unset resolve to the authored package name, then the project's.
        var ns = (AssetNamespace ?? "").Trim();
        if (ns.Length == 0 || string.Equals(ns, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(ns, "false", StringComparison.OrdinalIgnoreCase))
            ns = !string.IsNullOrEmpty(authoredName) ? authoredName : (PackageName ?? "");
        ResolvedNamespace = ns;

        var baseDir = Path.GetDirectoryName(Path.GetFullPath(PackagePath));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assets = new List<string>();
        var shaders = new List<ITaskItem>();
        var excludedDirectories = new HashSet<string>(new[] { "bin", "obj", ".git", ".vs" }, StringComparer.OrdinalIgnoreCase);
        foreach (var folderPath in folderPaths)
        {
            var folder = Path.GetFullPath(Path.Combine(baseDir, folderPath));
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (!seen.Add(file))
                    continue;
                // Skip package files and build/VCS directories (an asset folder can be '.')
                var extension = Path.GetExtension(file);
                if (string.Equals(extension, ".sdpkg", StringComparison.OrdinalIgnoreCase))
                    continue;
                var folderPrefix = folder.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar.ToString();
                if (!file.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var relativePath = file.Substring(folderPrefix.Length).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                var relativeDirectory = Path.GetDirectoryName(relativePath) ?? "";
                if (relativeDirectory.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries).Any(excludedDirectories.Contains))
                    continue;
                if (string.Equals(extension, ".sdsl", StringComparison.OrdinalIgnoreCase) || string.Equals(extension, ".sdfx", StringComparison.OrdinalIgnoreCase))
                {
                    shaders.Add(new TaskItem(file));
                }
                else if (extension.StartsWith(".sd", StringComparison.OrdinalIgnoreCase))
                {
                    // Only .sd* files can be asset files
                    assets.Add(Uri.EscapeDataString(relativePath));
                }
            }
        }
        assets.Sort(StringComparer.OrdinalIgnoreCase);
        AssetFiles = string.Join("|", assets);
        ShaderFiles = shaders.ToArray();
        return !Log.HasLoggedErrors;
    }
}
