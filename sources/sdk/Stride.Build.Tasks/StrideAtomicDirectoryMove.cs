// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Renames a directory, and does nothing when the destination already exists.
/// </summary>
/// <remarks>
/// <see cref="Directory.Move"/> is atomic on POSIX (rename(2)) and on Windows NTFS (MoveFileEx without
/// MOVEFILE_REPLACE_EXISTING): the commit point of an extract into a temp folder, whose loser in a parallel race does nothing.
/// </remarks>
public class StrideAtomicDirectoryMove : Task
{
    [Required]
    public string Source { get; set; }

    [Required]
    public string Destination { get; set; }

    public override bool Execute()
    {
        try { Directory.Move(Source, Destination); }
        catch (IOException) { /* destination exists -- another process beat us */ }
        return !Log.HasLoggedErrors;
    }
}
