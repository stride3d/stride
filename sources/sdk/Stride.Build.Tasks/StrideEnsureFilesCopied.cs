// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Copies files into a folder once, safely when several MSBuild nodes do it at the same time.
/// </summary>
/// <remarks>
/// A <see cref="FileShare.None"/> lock file lets one node copy, and a marker file lets the others skip without taking the
/// lock. No node overwrites a DLL that another one has already loaded.
/// </remarks>
public class StrideEnsureFilesCopied : Task
{
    [Required]
    public ITaskItem[] SourceFiles { get; set; }

    [Required]
    public string DestinationFolder { get; set; }

    [Required]
    public string MarkerFile { get; set; }

    public override bool Execute()
    {
        if (File.Exists(MarkerFile))
            return true;
        Directory.CreateDirectory(DestinationFolder);
        var lockFile = MarkerFile + ".lock";
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (!File.Exists(MarkerFile))
        {
            try
            {
                using (new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    if (!File.Exists(MarkerFile))
                    {
                        foreach (var item in SourceFiles)
                        {
                            var src = item.ItemSpec;
                            var dest = Path.Combine(DestinationFolder, Path.GetFileName(src));
                            if (!File.Exists(dest))
                                File.Copy(src, dest, overwrite: false);
                        }
                        File.WriteAllText(MarkerFile, "");
                    }
                }
                break;
            }
            catch (IOException)
            {
                if (DateTime.UtcNow > deadline)
                    throw;
                Thread.Sleep(50);
            }
        }
        return !Log.HasLoggedErrors;
    }
}

/// <summary>
/// Copies this assembly into the folder the build loads it from: <see cref="StrideEnsureFilesCopied"/>, under a name of
/// its own so that Stride.BuildTasks.targets can run it in a task host.
/// </summary>
/// <remarks>
/// The task host loads the committed DLL and exits after the task, so no node keeps that file locked. MSBuild keeps one
/// registration per task name: the other calls of <see cref="StrideEnsureFilesCopied"/> stay in the node.
/// </remarks>
public class StrideCopyBuildTasks : StrideEnsureFilesCopied
{
}
