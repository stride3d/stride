// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Copies a file when the destination doesn't exist, atomically: through a temp file moved into place.
/// </summary>
/// <remarks>
/// The move is atomic (MoveFileEx on NTFS, rename(2) on Unix), so parallel builds never see a half-written file. The
/// losers of the race delete their temp file.
/// </remarks>
public class StrideAtomicCopyIfMissing : Task
{
    [Required]
    public string SourceFile { get; set; }

    [Required]
    public string DestinationFile { get; set; }

    [Output]
    public bool DidCreate { get; set; }

    public override bool Execute()
    {
        DidCreate = false;
        if (File.Exists(DestinationFile))
            return true;
        var tmp = DestinationFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(SourceFile, tmp);
            // File.Move(src, dst) throws IOException when dst already exists — the race-loser arm.
            File.Move(tmp, DestinationFile);
            DidCreate = true;
        }
        catch (IOException)
        {
            // Another parallel build won; clean up our temp.
            try { File.Delete(tmp); } catch { }
        }
        return !Log.HasLoggedErrors;
    }
}
