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
/// Joins the companion projects with the identities they answered, and appends the companions declared by package.
/// </summary>
/// <remarks>
/// The join goes by MSBuildSourceProjectFile. Each companion gives one item with Project (empty for a package), PackageId,
/// PackageVersion, Kind, Toolkit and Replaces.
/// </remarks>
public class StrideJoinCompanionPackages : Task
{
    public ITaskItem[] CompanionProjects { get; set; }

    public ITaskItem[] CompanionPackages { get; set; }

    public ITaskItem[] Identities { get; set; }

    [Output]
    public ITaskItem[] Companions { get; set; }

    public override bool Execute()
    {
        var result = new List<ITaskItem>();
        var identities = Identities ?? new ITaskItem[0];
        foreach (var project in CompanionProjects ?? new ITaskItem[0])
        {
            var path = Path.GetFullPath(project.GetMetadata("FullPath"));
            var identity = identities.FirstOrDefault(i => string.Equals(Path.GetFullPath(i.GetMetadata("MSBuildSourceProjectFile")), path, StringComparison.OrdinalIgnoreCase));
            var item = new TaskItem(path);
            item.SetMetadata("Project", path);
            item.SetMetadata("PackageId", identity != null ? identity.ItemSpec : "");
            item.SetMetadata("PackageVersion", identity != null ? identity.GetMetadata("Version") : "");
            item.SetMetadata("Kind", identity != null ? identity.GetMetadata("Kind") : "");
            item.SetMetadata("Toolkit", identity != null ? identity.GetMetadata("Toolkit") : "");
            item.SetMetadata("Replaces", project.GetMetadata("Replaces"));
            result.Add(item);
        }
        foreach (var package in CompanionPackages ?? new ITaskItem[0])
        {
            var item = new TaskItem(package.ItemSpec);
            item.SetMetadata("Project", "");
            item.SetMetadata("PackageId", package.ItemSpec);
            item.SetMetadata("PackageVersion", package.GetMetadata("Version"));
            item.SetMetadata("Kind", package.GetMetadata("Kind"));
            item.SetMetadata("Toolkit", package.GetMetadata("Toolkit"));
            item.SetMetadata("Replaces", package.GetMetadata("Replaces"));
            result.Add(item);
        }
        Companions = result.ToArray();
        return !Log.HasLoggedErrors;
    }
}
