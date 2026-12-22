// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Templates.Tests;

/// <summary>
/// The packages in <c>bin/packages</c>: the authoring package Stride.Templates.Build, and the shape the engine's template
/// packages keep. A package that is not there yet is built first.
/// </summary>
public sealed class TemplateBuildPackageTests(ITestOutputHelper output)
{
    private static readonly string[] Platforms = ["Windows", "Linux", "macOS", "iOS", "Android"];

    [Fact]
    public void TheAuthoringPackageHasItsParts()
    {
        using var package = Open("Stride.Templates.Build");
        var entries = package.Entries.Select(e => e.FullName).ToList();

        Assert.Contains("build/Stride.Templates.Build.props", entries);
        Assert.Contains("build/Stride.Templates.Build.targets", entries);
        Assert.Contains("build/Stride.Templates.Build.PackageIdentity.targets", entries);
        Assert.Contains("build/Stride.Templates.Build.Version.props", entries);
        Assert.Contains("tools/net10.0/Stride.TemplateGenerator.dll", entries);
        Assert.Contains("tools/net10.0/Stride.TemplateGenerator.runtimeconfig.json", entries);
        Assert.Contains("tools/net10.0/Stride.TemplateGenerator.deps.json", entries);
        Assert.Contains("tools/net10.0/Stride.Core.dll", entries);
        foreach (var platform in Platforms)
            Assert.Single(entries, e => e.StartsWith($"platforms/MyTemplate.{platform}/", StringComparison.Ordinal) && e.EndsWith(".csproj", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.EndsWith(".pdb", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.StartsWith("lib/", StringComparison.Ordinal) || e.StartsWith("content/", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.StartsWith("platforms/MyTemplate.Game/", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Contains("/bin/", StringComparison.Ordinal) || e.Contains("/obj/", StringComparison.Ordinal));
        // The native launcher of the generator: the package's dotnet runs the dll
        Assert.DoesNotContain(entries, e => e is "tools/net10.0/Stride.TemplateGenerator" or "tools/net10.0/Stride.TemplateGenerator.exe");
    }

    [Fact]
    public void ItNamesItsOwnVersion()
    {
        using var package = Open("Stride.Templates.Build");
        var version = VersionOf(package);

        // The engine version the templates are stamped with: the package version without its build metadata
        var props = XDocument.Load(package.GetEntry("build/Stride.Templates.Build.Version.props")!.Open());
        Assert.Equal(version.Split('+')[0], props.Descendants().Single(e => e.Name.LocalName == "StrideTemplatesBuildVersion").Value);

        using var games = Open("Stride.Templates.Games");
        Assert.Equal(VersionOf(games), version);
    }

    [Fact]
    public void ItIsADevelopmentDependencyWithNoDependency()
    {
        using var package = Open("Stride.Templates.Build");
        var metadata = Metadata(package);

        Assert.Equal("true", metadata.Elements().Single(e => e.Name.LocalName == "developmentDependency").Value);
        Assert.DoesNotContain(metadata.Descendants(), e => e.Name.LocalName == "dependency");
        Assert.DoesNotContain(metadata.Descendants(), e => e.Name.LocalName == "packageType" && (string?)e.Attribute("name") == "Template");
    }

    [Fact]
    public void TheGeneratorRunsOnANewerRuntime()
    {
        using var package = Open("Stride.Templates.Build");
        using var config = JsonDocument.Parse(package.GetEntry("tools/net10.0/Stride.TemplateGenerator.runtimeconfig.json")!.Open());

        Assert.Equal("Major", config.RootElement.GetProperty("runtimeOptions").GetProperty("rollForward").GetString());
    }

    [Fact]
    public void TheEnginesTemplatePackagesKeepTheirShape()
    {
        foreach (var packageId in new[] { "Stride.Templates.Games", "Stride.Templates.Games.Starters", "Stride.Templates.Samples", "Stride.Templates.AssetPacks" })
        {
            using var package = Open(packageId);
            var metadata = Metadata(package);

            Assert.Contains(metadata.Descendants(), e => e.Name.LocalName == "packageType" && (string?)e.Attribute("name") == "Template");
            Assert.Contains("stride-template", metadata.Elements().Single(e => e.Name.LocalName == "tags").Value.Split(' '));
            Assert.Contains(metadata.Descendants(), e => e.Name.LocalName == "dependency" && (string?)e.Attribute("id") == "Stride.Core");
            Assert.NotNull(package.GetEntry("content/templates.sdtpls"));

            var shortNames = package.Entries.Select(e => e.FullName.Split('/'))
                .Where(parts => parts.Length > 2 && parts[0] == "content")
                .Select(parts => parts[1])
                .Distinct()
                .ToList();
            Assert.NotEmpty(shortNames);
            foreach (var shortName in shortNames)
            {
                var templateJson = package.GetEntry($"content/{shortName}/.template.config/template.json");
                Assert.True(templateJson is not null, $"{packageId}: {shortName} has no template.json");
                using var json = JsonDocument.Parse(templateJson.Open(), new JsonDocumentOptions { AllowTrailingCommas = true });
                Assert.Equal("Stride", json.RootElement.GetProperty("author").GetString());
            }
        }
    }

    private ZipArchive Open(string packageId) => ZipFile.OpenRead(TemplatePackages.FindOrBuild(output, packageId));

    private static string VersionOf(ZipArchive package) => Metadata(package).Elements().Single(e => e.Name.LocalName == "version").Value;

    private static XElement Metadata(ZipArchive package)
    {
        var nuspec = package.Entries.Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.Ordinal));
        using var stream = nuspec.Open();
        return XDocument.Load(stream).Root!.Elements().Single(e => e.Name.LocalName == "metadata");
    }
}
