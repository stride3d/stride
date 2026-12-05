// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using NuGet.Packaging;
using Stride.Core;
using Stride.Core.Packages;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Services;

/// <summary>
/// Downloads the packages of an update while the launcher still runs, into a folder that the update script installs from
/// first: the launcher then closes for the install only. When anything goes wrong, the script downloads them as it would
/// without this folder.
/// </summary>
internal static class ToolUpdateDownload
{
    /// <summary>How long a download may go without receiving anything before the launcher gives up on it.</summary>
    static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The folder of the downloaded packages, deleted before each download and at the next start.</summary>
    public static string Folder => Path.Combine(ToolUpdateState.Folder, "packages");

    /// <summary>
    /// Downloads <paramref name="package"/>, the pointer package of the tool, and its package for this machine, from the source
    /// the launcher found it on. Returns <see cref="Folder"/>, or null when that failed (why is in <paramref name="log"/>).
    /// </summary>
    /// <param name="installedPackage">The RID package of the installed version (<see cref="ToolMode.RidPackage"/>).</param>
    /// <param name="progress">Called as the package of this RID downloads, with the bytes downloaded so far and its size (0 while unknown).</param>
    public static async Task<string?> DownloadAsync(NugetStore store, NugetPackage package, string? installedPackage, Action<long, long> progress, StrideLog log)
    {
        if (package is not NugetServerPackage { Source: { } source })
            return null;
        using var stall = new CancellationTokenSource(StallTimeout);
        try
        {
            Delete();
            Directory.CreateDirectory(Folder);
            var pointer = Path.Combine(Folder, FileName(package.Id, package.Version));
            if (!await store.DownloadPackageFileAsync(source, package.Id, package.Version, pointer, (_, _) => stall.CancelAfter(StallTimeout), stall.Token))
            {
                log.Write($"{source} has no file for {package.Id} {package.Version}.");
                return null;
            }

            var rid = RuntimeInformation.RuntimeIdentifier;
            if (RidPackageId(pointer, installedPackage, rid) is not { } ridPackageId)
            {
                log.Write($"{package.Id} {package.Version} lists no valid package for {(installedPackage != null ? $"{installedPackage} or " : "")}{rid}.");
                return null;
            }
            var ridPackage = Path.Combine(Folder, FileName(ridPackageId, package.Version));
            if (!await store.DownloadPackageFileAsync(source, ridPackageId, package.Version, ridPackage, (downloaded, total) =>
                {
                    stall.CancelAfter(StallTimeout);
                    progress(downloaded, total);
                }, stall.Token))
            {
                log.Write($"{source} has no file for {ridPackageId} {package.Version}.");
                return null;
            }

            log.Write($"Downloaded {package.Id} and {ridPackageId} {package.Version} from {source} to {Folder}.");
            return Folder;
        }
        // Whatever it is, a stalled download included: the update script then downloads them itself.
        catch (Exception e)
        {
            log.Write($"Could not download the update: {e}");
            return null;
        }
    }

    /// <summary>Deletes <see cref="Folder"/>.</summary>
    public static void Delete()
    {
        if (Directory.Exists(Folder))
            Directory.Delete(Folder, recursive: true);
    }

    /// <summary>
    /// The id of the package that the pointer package <paramref name="pointerPackage"/> lists in its <c>DotnetToolSettings.xml</c>
    /// for this machine: <paramref name="installedPackage"/> when it lists it, as <c>dotnet tool</c> chose it for the installed
    /// version, else the package of exactly <paramref name="rid"/>; null when it lists neither.
    /// </summary>
    /// <remarks>
    /// <c>dotnet tool</c> also takes the package of a RID that <paramref name="rid"/> is compatible with, such as <c>linux-x64</c>
    /// for the <c>ubuntu.24.04-x64</c> of a .NET that a Linux distribution builds: the installed package covers that case.
    /// An id that is not a valid package id gives null too: it names the file of the download, so a <c>../</c> would write
    /// outside <see cref="Folder"/>.
    /// </remarks>
    internal static string? RidPackageId(string pointerPackage, string? installedPackage, string rid)
    {
        using var zip = ZipFile.OpenRead(pointerPackage);
        if (zip.Entries.FirstOrDefault(x => x.Name == "DotnetToolSettings.xml") is not { } settings)
            return null;
        using var stream = settings.Open();
        var packages = XDocument.Load(stream).Root?.Element("RuntimeIdentifierPackages")?.Elements("RuntimeIdentifierPackage")
            .Select(x => (Rid: (string?)x.Attribute("RuntimeIdentifier"), Id: (string?)x.Attribute("Id"))).ToList() ?? [];
        var id = packages.FirstOrDefault(x => installedPackage != null && string.Equals(x.Id, installedPackage, StringComparison.OrdinalIgnoreCase)).Id
            ?? packages.FirstOrDefault(x => x.Rid == rid).Id;
        return id != null && PackageIdValidator.IsValidPackageId(id) ? id : null;
    }

    static string FileName(string packageId, PackageVersion version) => $"{packageId}.{version}.nupkg";
}
