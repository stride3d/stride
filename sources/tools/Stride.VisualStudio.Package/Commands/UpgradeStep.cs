// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml;
using System.Xml.Linq;
using NuGet.Configuration;
using NuGet.Versioning;

namespace Stride.VisualStudio.Commands;

/// <summary>
/// A step of an upgrader, as the package of the upgrader lists it for the build of the projects (Stride.UpgradeSteps.props,
/// which Stride.Upgrade.targets reads).
/// </summary>
/// <param name="Id">Its ID, such as <c>Stride-4.5.0-P2</c>.</param>
/// <param name="Upgrader">The name of its upgrader, such as <see cref="UpgradeRecord.StrideUpgrader"/>.</param>
/// <param name="Gate">The version from which a project needs it.</param>
/// <param name="Title">What it does.</param>
/// <param name="HelpLink">Its page of the upgrade guide, or <c>null</c>.</param>
internal sealed record UpgradeStep(string Id, string Upgrader, Version Gate, string Title, Uri? HelpLink)
{
    /// <summary>
    /// The steps of the Stride upgrader, from the Stride.Engine package of <paramref name="references"/> in the NuGet packages
    /// folder: none when it isn't there (not restored yet), or lists none (before Stride 4.5).
    /// </summary>
    public static IReadOnlyList<UpgradeStep> ReadStride(string solutionDirectory, NuGetVersion references)
    {
        try
        {
            var packages = SettingsUtility.GetGlobalPackagesFolder(Settings.LoadDefaultSettings(solutionDirectory));
            var props = Path.Combine(packages, "stride.engine", references.ToNormalizedString().ToLowerInvariant(), "buildTransitive", "Stride.UpgradeSteps.props");
            if (!File.Exists(props))
                return [];

            return XDocument.Load(props).Descendants()
                .Where(x => x.Name.LocalName == "StrideUpgradeStep")
                .Select(x => (Id: (string?)x.Attribute("Include"), Upgrader: (string?)x.Attribute("Upgrader"), Gate: (string?)x.Attribute("Gate"),
                    Title: (string?)x.Attribute("Title"), HelpLink: (string?)x.Attribute("HelpLink")))
                .Where(x => x.Id is { Length: > 0 } && x.Upgrader is { Length: > 0 } && Version.TryParse(x.Gate, out _))
                .Select(x => new UpgradeStep(x.Id!, x.Upgrader!, Version.Parse(x.Gate!), x.Title ?? x.Id!,
                    Uri.TryCreate(x.HelpLink, UriKind.Absolute, out var link) ? link : null))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or NuGetConfigurationException)
        {
            return [];
        }
    }
}
