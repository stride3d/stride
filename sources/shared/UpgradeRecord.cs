// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

// Shared by source between the Stride CLI and the Visual Studio extension, which read the upgrades of the projects of any
// Stride version without loading them.
namespace Stride;

/// <summary>
///   An upgrade record of a project, the <c>StrideUpgradeRecord</c> item (<c>PackageUpgrader.UpgradeRecordItem</c> of
///   Stride.Core.Assets): the version an upgrader last moved the project to, the steps it left unfinished, and its backup.
/// </summary>
/// <param name="Upgrader">The name of the upgrader, such as <see cref="StrideUpgrader"/>.</param>
/// <param name="Version">The version the upgrader moved the project to.</param>
/// <param name="Unfinished">The IDs of the steps the upgrade left to finish by hand.</param>
/// <param name="Backup">The backup folder of the upgrade, relative to the project, when it left items to do by hand.</param>
/// <param name="Line">The line of the item in the project file, from 1, or 0 when unknown.</param>
internal sealed record UpgradeRecord(string Upgrader, string Version, IReadOnlyList<string> Unfinished, string? Backup, int Line = 0)
{
    /// <summary>The upgrader of the Stride packages.</summary>
    public const string StrideUpgrader = "Stride";

    /// <summary>
    ///   The records of <paramref name="projectFile"/>. Best-effort: it reads the project file, not the files it imports, and
    ///   a project that can't be read has none.
    /// </summary>
    public static IReadOnlyList<UpgradeRecord> Read(string projectFile)
    {
        try
        {
            return XDocument.Load(projectFile, LoadOptions.SetLineInfo).Descendants()
                .Where(x => x.Name.LocalName == "StrideUpgradeRecord" && (string?)x.Attribute("Include") is { Length: > 0 })
                .Select(x => new UpgradeRecord(
                    (string)x.Attribute("Include")!,
                    (string?)x.Attribute("Version") ?? string.Empty,
                    ((string?)x.Attribute("Unfinished") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    (string?)x.Attribute("Backup") is { Length: > 0 } backup ? backup : null,
                    ((IXmlLineInfo)x).HasLineInfo() ? ((IXmlLineInfo)x).LineNumber : 0))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return [];
        }
    }

    /// <summary>Whether the step of <paramref name="stepId"/> runs again on a retry: project steps (<c>-P</c>) do, code steps don't.</summary>
    public static bool IsRetryable(string stepId)
    {
        var kind = stepId.LastIndexOf('-');
        return kind >= 0 && stepId.Length > kind + 2 && stepId[kind + 1] == 'P' && stepId[(kind + 2)..].All(char.IsAsciiDigit);
    }
}
