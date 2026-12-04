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
/// Chooses the copy-local files of the graphics APIs an output holds: flat for one API, in an <c>&lt;Api&gt;\</c> subfolder
/// of each API for a multi-API host.
/// </summary>
/// <remarks>
/// One rule for each item:
/// <list type="bullet">
/// <item>A package assembly built per API (its <c>lib/&lt;tfm&gt;/</c> has <c>&lt;Api&gt;/</c> folders) is replaced by the
/// .dll/.exe of the folder of each output API. When that folder is missing (a package built without the API), the
/// top-level copy, the default API's, stays.</item>
/// <item>In a host, a project-built assembly of <c>bin/&lt;cfg&gt;[/&lt;tfm&gt;]/&lt;Api&gt;/</c> is replaced by the variant
/// of each output API, with its .pdb and .xml.</item>
/// <item>A package of <see cref="ApiPackages"/> is dropped when none of its APIs is an output API and no non-Stride source
/// asks for it (<see cref="KeepPackages"/>). In a host, a package of one API goes to that API's folder, or is dropped
/// when the host doesn't lay it out; a package of several APIs stays flat.</item>
/// </list>
/// An added item keeps the metadata of the item it replaces (package id, copy-local, asset type), so that the dev-redirect
/// packages still find it.
/// </remarks>
public class StrideSelectGraphicsApiFiles : Task
{
    [Required]
    public ITaskItem[] Items { get; set; }

    [Required]
    public string OutputApis { get; set; }

    /// <summary>
    /// Every API name, to tell a per-API folder.
    /// </summary>
    [Required]
    public string KnownApis { get; set; }

    public bool MultiApiHost { get; set; }

    /// <summary>
    /// The API-specific packages, with their APIs in the <c>GraphicsApis</c> metadata.
    /// </summary>
    public ITaskItem[] ApiPackages { get; set; }

    /// <summary>
    /// The ids of the API-specific packages that the output keeps whatever its APIs.
    /// </summary>
    public string KeepPackages { get; set; }

    [Output]
    public ITaskItem[] Removed { get; set; }

    [Output]
    public ITaskItem[] Added { get; set; }

    public override bool Execute()
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var split = new[] { ';' };
        var apis = OutputApis.Split(split, StringSplitOptions.RemoveEmptyEntries);
        var known = new HashSet<string>(KnownApis.Split(split, StringSplitOptions.RemoveEmptyEntries), comparer);
        var keep = new HashSet<string>((KeepPackages ?? "").Split(split, StringSplitOptions.RemoveEmptyEntries), comparer);
        var packageApis = new Dictionary<string, string[]>(comparer);
        foreach (var package in ApiPackages ?? Array.Empty<ITaskItem>())
            packageApis[package.ItemSpec] = package.GetMetadata("GraphicsApis").Split(split, StringSplitOptions.RemoveEmptyEntries);

        var removed = new List<ITaskItem>();
        var added = new List<ITaskItem>();
        var destinations = new HashSet<string>(comparer);

        void Add(ITaskItem template, string file, string api)
        {
            var subDirectory = MultiApiHost ? api + "\\" : "";
            var fileName = Path.GetFileName(file);
            if (!destinations.Add(subDirectory + fileName))
                return;
            var item = new TaskItem(file);
            template.CopyMetadataTo(item);
            item.SetMetadata("DestinationSubDirectory", subDirectory);
            item.SetMetadata("DestinationSubPath", subDirectory + fileName);
            item.SetMetadata("StrideGraphicsApi", api);
            var pathInPackage = template.GetMetadata("PathInPackage");
            if (pathInPackage.Length > 0)
                item.SetMetadata("PathInPackage", pathInPackage.Substring(0, pathInPackage.LastIndexOf('/') + 1) + api + "/" + fileName);
            added.Add(item);
        }

        foreach (var item in Items)
        {
            var path = item.GetMetadata("FullPath");
            var directory = Path.GetDirectoryName(path);
            var packageId = item.GetMetadata("NuGetPackageId");
            // A project reference to a packable project has a NuGetPackageId too: only a package asset has a PathInPackage.
            var fromPackage = item.GetMetadata("PathInPackage").Length > 0;

            if (fromPackage && known.Any(api => Directory.Exists(Path.Combine(directory, api))))
            {
                var withFolder = Array.FindAll(apis, api => Directory.Exists(Path.Combine(directory, api)));
                if (withFolder.Length == 0)
                    continue;
                removed.Add(item);
                foreach (var api in withFolder)
                {
                    var apiDirectory = Path.Combine(directory, api);
                    foreach (var file in Directory.GetFiles(apiDirectory, "*.dll").Concat(Directory.GetFiles(apiDirectory, "*.exe")))
                        Add(item, file, api);
                }
                continue;
            }

            if (MultiApiHost && !fromPackage && known.Contains(Path.GetFileName(directory)))
            {
                removed.Add(item);
                var root = Path.GetDirectoryName(directory);
                var fileName = Path.GetFileName(path);
                foreach (var api in apis)
                {
                    var file = Path.Combine(root, api, fileName);
                    foreach (var sibling in new[] { file, Path.ChangeExtension(file, ".pdb"), Path.ChangeExtension(file, ".xml") })
                    {
                        if (File.Exists(sibling))
                            Add(item, sibling, api);
                    }
                }
                continue;
            }

            if (packageId.Length == 0 || !packageApis.TryGetValue(packageId, out var ofPackage) || keep.Contains(packageId))
                continue;
            var inOutput = Array.FindAll(ofPackage, api => Array.IndexOf(apis, api) >= 0);
            if (MultiApiHost && ofPackage.Length > 1)
                continue;
            if (inOutput.Length == 0)
                removed.Add(item);
            else if (MultiApiHost)
            {
                removed.Add(item);
                Add(item, path, inOutput[0]);
            }
        }

        Removed = removed.ToArray();
        Added = added.ToArray();
        return !Log.HasLoggedErrors;
    }
}
