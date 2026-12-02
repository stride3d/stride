// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Sorts the copy-local items of a host that runs on several graphics APIs, and gives the files of each API to stage in a
/// subfolder of its own.
/// </summary>
public class StrideComputeMultiApiLayout : Task
{
    [Required]
    public ITaskItem[] CopyLocalItems { get; set; }

    [Required]
    public string Apis { get; set; }

    [Required]
    public string KnownApis { get; set; }

    public string ExclusiveApiPackages { get; set; }

    public ITaskItem[] ApiNatives { get; set; }

    [Output]
    public ITaskItem[] FlatToRemove { get; set; }

    [Output]
    public ITaskItem[] Staged { get; set; }

    public override bool Execute()
    {
        var apis = Apis.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        var known = new HashSet<string>(
            KnownApis.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);

        // PackageId -> single owning API (Silk.NET.Direct3D12=Direct3D12, Vortice.Vulkan=Vulkan, ...).
        var exclusive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in (ExclusiveApiPackages ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=');
            if (kv.Length == 2)
                exclusive[kv[0].Trim()] = kv[1].Trim();
        }

        var flat = new List<ITaskItem>();
        var staged = new List<ITaskItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Action<string, string> stageInto = (srcFile, api) =>
        {
            foreach (var f in new[] { srcFile, Path.ChangeExtension(srcFile, ".pdb"), Path.ChangeExtension(srcFile, ".xml") })
            {
                if (!File.Exists(f) || !seen.Add(api + "|" + Path.GetFileName(f)))
                    continue;
                var ti = new TaskItem(f);
                ti.SetMetadata("StageSubPath", Path.Combine(api, Path.GetFileName(f)));
                staged.Add(ti);
            }
        };

        // Natives of an API variant outside runtimes/<rid>/native/ (e.g. Direct3D12/D3D12/D3D12Core.dll): they are looked
        // up next to the variant's assembly. runtimes/ natives are shared and deployed flat.
        foreach (var native in ApiNatives ?? new ITaskItem[0])
        {
            var api = native.GetMetadata("StrideGraphicsApi");
            var relativePath = native.GetMetadata("TargetPath").Replace('/', Path.DirectorySeparatorChar);
            if (!Array.Exists(apis, a => string.Equals(a, api, StringComparison.OrdinalIgnoreCase)) || !seen.Add(api + "|" + relativePath))
                continue;
            var ti = new TaskItem(native.ItemSpec);
            ti.SetMetadata("StageSubPath", Path.Combine(api, relativePath));
            staged.Add(ti);
        }

        foreach (var item in CopyLocalItems)
        {
            var path = item.GetMetadata("FullPath");
            var fileName = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(path);

            // (1) Stride.* graphics assembly: same identity across APIs, produced under
            // bin/<cfg>[/<tfm>]/<Api>/<file> -> isolate all its sibling variants into subfolders.
            if (dir != null && known.Contains(Path.GetFileName(dir)))
            {
                flat.Add(item);
                var apiRoot = Path.GetDirectoryName(dir); // strip the <Api> segment
                foreach (var api in apis)
                    stageInto(Path.Combine(apiRoot, api, fileName), api);
                continue;
            }

            // (2) API-exclusive interop/native package: route this single file into its one API folder,
            // or drop it when this build doesn't lay that API out (the folder would look like a built API).
            // Match by NuGet package id (package-origin copy-local) or, as a fallback, by file name
            // (package id == assembly name for these interop packages).
            var pkgId = item.GetMetadata("NuGetPackageId");
            var nameNoExt = Path.GetFileNameWithoutExtension(fileName);
            string owningApi;
            if ((!string.IsNullOrEmpty(pkgId) && exclusive.TryGetValue(pkgId, out owningApi))
                || exclusive.TryGetValue(nameNoExt, out owningApi))
            {
                flat.Add(item);
                if (Array.Exists(apis, a => string.Equals(a, owningApi, StringComparison.OrdinalIgnoreCase)))
                    stageInto(path, owningApi);
            }
        }

        FlatToRemove = flat.ToArray();
        Staged = staged.ToArray();
        return !Log.HasLoggedErrors;
    }
}
