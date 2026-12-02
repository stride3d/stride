// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Keeps the first item of each file name, or of each value of <see cref="KeyMetadata"/>.
/// </summary>
/// <remarks>
/// The same .a (libNativePath.a, libCelt.a) often ships in several packages, and the iOS linker rejects duplicate symbols.
/// The built-in RemoveDuplicates task can't do it: it compares whole items.
/// </remarks>
public class StrideDistinct : Task
{
    [Required]
    public ITaskItem[] Items { get; set; }

    public string KeyMetadata { get; set; }

    [Output]
    public ITaskItem[] Distinct { get; set; }

    public override bool Execute()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ITaskItem>();
        foreach (var item in Items)
        {
            if (seen.Add(string.IsNullOrEmpty(KeyMetadata) ? Path.GetFileName(item.ItemSpec) : item.GetMetadata(KeyMetadata)))
                result.Add(item);
        }
        Distinct = result.ToArray();
        return !Log.HasLoggedErrors;
    }
}
