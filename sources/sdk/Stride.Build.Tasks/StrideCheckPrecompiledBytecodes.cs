// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Lists the checked-in effect bytecodes whose magic header is not the current one of EffectBytecode.
/// </summary>
public class StrideCheckPrecompiledBytecodes : Task
{
    [Required]
    public string EffectBytecodeSource { get; set; }

    [Required]
    public ITaskItem[] BytecodeFiles { get; set; }

    [Output]
    public string StaleFiles { get; set; }

    [Output]
    public string ExpectedHeader { get; set; }

    public override bool Execute()
    {
        StaleFiles = string.Empty;
        ExpectedHeader = string.Empty;

        // MagicHeader is a hex uint literal in EffectBytecode.cs; the bytecode files hold it as the
        // first four decimal bytes of their array (little-endian, as BinarySerializationWriter wrote it).
        var headerMatch = Regex.Match(File.ReadAllText(EffectBytecodeSource), @"MagicHeader\s*=\s*0x([0-9A-Fa-f]{8})");
        if (!headerMatch.Success)
            return true;

        var magic = uint.Parse(headerMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        ExpectedHeader = "0x" + magic.ToString("X8", CultureInfo.InvariantCulture);
        var expected = string.Format(CultureInfo.InvariantCulture, "{0}, {1}, {2}, {3}",
            magic & 0xFF, (magic >> 8) & 0xFF, (magic >> 16) & 0xFF, (magic >> 24) & 0xFF);

        var stale = new List<string>();
        foreach (var file in BytecodeFiles)
        {
            var path = file.GetMetadata("FullPath");
            if (!File.Exists(path))
                continue;

            // The first line of the byte array, if any: an API the effect was not compiled for
            // (Null) writes an empty array, which carries no header and is not stale.
            var arrayMatch = Regex.Match(File.ReadAllText(path), @"new byte\[\]\s*\{\s*(\d+,\s*\d+,\s*\d+,\s*\d+)");
            if (!arrayMatch.Success)
                continue;

            var actual = Regex.Replace(arrayMatch.Groups[1].Value, @"\s+", " ");
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                stale.Add(Path.GetFileName(path));
        }

        StaleFiles = string.Join(", ", stale);
        return !Log.HasLoggedErrors;
    }
}
