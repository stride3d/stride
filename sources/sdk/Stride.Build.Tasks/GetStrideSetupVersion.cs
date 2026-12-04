// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// Used by sources/launcher/Stride.Launcher.Release.targets

using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Checks that NuGet orders a launcher version as intended, and gives the ProductCode of the bootstrapper's setup for it.
/// </summary>
public class GetStrideSetupVersion : Task
{
    /// <summary>The version, e.g. 7.0.1 or 7.0.1-beta1.</summary>
    [Required]
    public string Version { get; set; }

    /// <summary>The RID of a setup of the bootstrapper, e.g. win-arm64: each architecture has its own ProductCode.</summary>
    public string RuntimeIdentifier { get; set; }

    /// <summary>The ProductCode, e.g. {09258CCE-DD8B-5D9C-9923-1517620CF070} for 7.0.0 and win-x64.</summary>
    [Output]
    public string ProductCode { get; set; }

    public override bool Execute()
    {
        // NuGet compares "beta10" before "beta2" (text), so N stays a single digit
        var match = Regex.Match(Version, @"^(\d+)\.(\d+)\.(\d+)(?:-(alpha|beta|preview|rc)([1-9]))?$");
        if (!match.Success)
        {
            Log.LogError("Launcher version '" + Version + "' must be X.Y.Z or X.Y.Z-(alpha|beta|preview|rc)N, with N from 1 to 9.");
            return false;
        }
        // An MSI version: major and minor up to 255, build up to 65535
        if (int.Parse(match.Groups[1].Value) > 255 || int.Parse(match.Groups[2].Value) > 255 || int.Parse(match.Groups[3].Value) > 65535)
        {
            Log.LogError("Launcher version '" + Version + "' doesn't fit in an MSI version (major and minor up to 255, patch up to 65535).");
            return false;
        }

        // Name-based UUID (RFC 4122 version 5) of the version and RID: a new ProductCode for each version
        // (MSI major upgrade), the same one when a version is built again
        var namespaceBytes = new Guid("A74B936D-BB1A-4633-A140-A51FCFD372EA").ToByteArray();
        Array.Reverse(namespaceBytes, 0, 4);
        Array.Reverse(namespaceBytes, 4, 2);
        Array.Reverse(namespaceBytes, 6, 2);
        var nameBytes = Encoding.UTF8.GetBytes("Stride.Launcher.Setup/" + Version + (string.IsNullOrEmpty(RuntimeIdentifier) ? "" : "/" + RuntimeIdentifier));
        var data = new byte[namespaceBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(namespaceBytes, 0, data, 0, namespaceBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, data, namespaceBytes.Length, nameBytes.Length);
        byte[] hash;
        using (var sha1 = SHA1.Create())
            hash = sha1.ComputeHash(data);
        var uuid = new byte[16];
        Array.Copy(hash, uuid, 16);
        uuid[6] = (byte)((uuid[6] & 0x0F) | 0x50);
        uuid[8] = (byte)((uuid[8] & 0x3F) | 0x80);
        Array.Reverse(uuid, 0, 4);
        Array.Reverse(uuid, 4, 2);
        Array.Reverse(uuid, 6, 2);
        ProductCode = new Guid(uuid).ToString("B").ToUpperInvariant();
        return true;
    }
}
