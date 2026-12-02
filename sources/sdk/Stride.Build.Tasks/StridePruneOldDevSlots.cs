// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Removes the packages of this package id with the same -devN suffix and another number: in the pack output folder, the
/// feed and the NuGet cache.
/// </summary>
/// <remarks>
/// The suffix identifies the checkout, which is on one number at a time.
/// </remarks>
public class StridePruneOldDevSlots : Task
{
    [Required]
    public string PackageFile { get; set; }

    [Required]
    public string PackageId { get; set; }

    [Required]
    public string Suffix { get; set; }

    [Required]
    public string Feed { get; set; }

    public string Cache { get; set; }

    public override bool Execute()
    {
        // The number comes right after the id, which leaves out a longer id: Stride.Core.Assets, or Stride.Importer.3D.
        var version = @"\d+\.\d+\.\d+([.+-].*)?" + Regex.Escape(Suffix);
        var fileSlot = new Regex("^" + Regex.Escape(PackageId) + @"\." + version + @"\.nupkg$", RegexOptions.IgnoreCase);
        var freshFile = Path.GetFileName(PackageFile);
        if (!fileSlot.IsMatch(freshFile))
            return true;

        foreach (var folder in new[] { Path.GetDirectoryName(PackageFile), Feed })
        {
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.GetFiles(folder, PackageId + ".*.nupkg"))
            {
                var name = Path.GetFileName(file);
                if (!fileSlot.IsMatch(name) || name.Equals(freshFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    File.Delete(file);
                    Log.LogMessage("Removed old dev package " + file);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    Log.LogMessage("Old dev package in use, left for the next pack: " + file);
                }
            }
        }

        var cacheFolder = string.IsNullOrEmpty(Cache) ? null : Path.Combine(Cache, PackageId.ToLowerInvariant());
        if (cacheFolder == null || !Directory.Exists(cacheFolder))
            return true;
        var freshVersion = Path.GetFileNameWithoutExtension(freshFile).Substring(PackageId.Length + 1);
        var folderSlot = new Regex("^" + version + "$", RegexOptions.IgnoreCase);
        foreach (var slot in Directory.GetDirectories(cacheFolder))
        {
            var name = Path.GetFileName(slot);
            if (!folderSlot.IsMatch(name) || name.Equals(freshVersion, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                // All or nothing: Directory.Delete alone would leave a loaded DLL in a folder without its .nupkg,
                // and NuGet can't reinstall over that.
                foreach (var file in Directory.GetFiles(slot, "*", SearchOption.AllDirectories))
                    using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Directory.Delete(slot, true);
                Log.LogMessage("Removed old dev package " + slot);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Log.LogMessage("Old dev package in use, left for the next pack: " + slot);
            }
        }
        return !Log.HasLoggedErrors;
    }
}
