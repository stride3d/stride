// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Gives the state of each file as "full path|last write time (UTC)|size", and a missing file as its path alone.
/// </summary>
/// <remarks>
/// Sorted ordinally, so the list changes only when a file does (the order of a glob is unspecified).
/// </remarks>
public class StrideGetFileStates : Task
{
    [Required]
    public ITaskItem[] Files { get; set; }

    [Output]
    public string[] States { get; set; }

    public override bool Execute()
    {
        States = Files
          .Select(x => new FileInfo(x.GetMetadata("FullPath")))
          .Select(x => x.Exists ? x.FullName + "|" + x.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture) + "|" + x.Length.ToString(CultureInfo.InvariantCulture) : x.FullName)
          .OrderBy(x => x, StringComparer.Ordinal)
          .ToArray();
        return !Log.HasLoggedErrors;
    }
}
