// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Picks the companion projects an executable builds out of the declarations.
/// </summary>
/// <remarks>
/// Each project once, not one that a declaration replaces (Replaces of any entry), and the Assets kind only: the asset
/// compiler never loads an Editor companion.
/// </remarks>
public class StrideSelectCompanionProjects : Task
{
    public ITaskItem[] Companions { get; set; }

    [Output]
    public ITaskItem[] Selected { get; set; }

    public override bool Execute()
    {
        var companions = Companions ?? new ITaskItem[0];
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var companion in companions)
        {
            foreach (var name in companion.GetMetadata("Replaces").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                replaced.Add(name.Trim());
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ITaskItem>();
        foreach (var companion in companions)
        {
            var project = companion.GetMetadata("Project");
            if (string.IsNullOrWhiteSpace(project))
                continue;
            var path = Path.GetFullPath(project);
            if (!seen.Add(path))
                continue;
            if (replaced.Contains(companion.GetMetadata("PackageId")) || !string.Equals(companion.GetMetadata("Kind"), "Assets", StringComparison.OrdinalIgnoreCase))
                continue;
            // Only the companion metadata: an item that came back from another project's targets also carries
            // MSBuildSourceProjectFile, which the answers to the calls below would keep (the join goes by it)
            var item = new TaskItem(path);
            foreach (var name in new[] { "Project", "PackageId", "PackageVersion", "Kind", "Replaces" })
                item.SetMetadata(name, companion.GetMetadata(name));
            result.Add(item);
        }
        Selected = result.ToArray();
        return !Log.HasLoggedErrors;
    }
}
