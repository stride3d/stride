// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.Json;
using Stride.Core.Diagnostics;
using Stride.TemplateGenerator;
using Xunit;

namespace Stride.Templates.Tests;

/// <summary>
/// The packages an asset pack requires: the <c>Requires</c> list of its <c>.sdtpl</c> becomes a tag of its
/// <c>template.json</c>, with the version of each.
/// </summary>
public sealed class TemplatePreprocessorRequiresTests : IDisposable
{
    private static readonly TemplatePackageProject Plugin = new("Plugin/Acme.Plugin.csproj", "Acme.Plugin", "0.1.0-dev");

    private readonly TemplateWorkspace workspace = new();

    public void Dispose() => workspace.Dispose();

    [Theory]
    [InlineData("[Acme.Plugin]", "Acme.Plugin/0.1.0-dev")]
    // A version written with the name wins over the project's
    [InlineData("[Acme.Plugin/0.2.0]", "Acme.Plugin/0.2.0")]
    // The id is written as the project writes it
    [InlineData("[acme.plugin]", "Acme.Plugin/0.1.0-dev")]
    [InlineData("[B/2, Acme.Plugin, A/1]", "B/2;Acme.Plugin/0.1.0-dev;A/1")]
    // The same line twice is one requirement
    [InlineData("[Acme.Plugin, acme.plugin/0.1.0-dev]", "Acme.Plugin/0.1.0-dev")]
    public void TheRequirementsAreATag(string requires, string tag)
    {
        Pack(requires);

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Equal([("type", "item"), ("stride-requires", tag)], Tags());
    }

    [Theory]
    [InlineData("Requires: []")]
    [InlineData("")]
    public void APackWithoutRequiresHasNoTag(string line)
    {
        PackWith(line);

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Contains("\n  \"tags\": { \"type\": \"item\" },\n", File.ReadAllText(TemplateJson));
    }

    [Theory]
    [InlineData("[Other.Plugin]")]
    [InlineData("[Other.Plugin/]")]
    public void ARequirementWithoutAVersionIsAnError(string requires)
    {
        Pack(requires);

        var (succeeded, log) = Run();

        Assert.False(succeeded);
        AssertError(log, "Other.Plugin", "Requires", "StrideTemplatePackageProject");
    }

    [Theory]
    // No host adds a floating version or a range: the pack names the version it was made with
    [InlineData("Other.Plugin/latest", "latest")]
    [InlineData("Other.Plugin/1.2.*", "1.2.*")]
    [InlineData("'Other.Plugin/[1.0,2.0)'", "[1.0,2.0)")]
    public void ARequirementWhoseVersionIsNoVersionIsAnError(string entry, string version)
    {
        Pack($"[{entry}]");

        var (succeeded, log) = Run();

        Assert.False(succeeded);
        AssertError(log, "TownTiles.sdtpl", "Requires", "Other.Plugin", version);
    }

    [Fact]
    public void ARequirementWithoutANameIsAnError()
    {
        Pack("[/1.0.0]");

        var (succeeded, log) = Run();

        Assert.False(succeeded);
        AssertError(log, "'/1.0.0'", "Requires");
    }

    [Fact]
    public void TwoVersionsOfOneRequirementAreAnError()
    {
        Pack("[Acme.Plugin/0.1.0, acme.plugin/0.2.0]");

        var (succeeded, log) = Run();

        Assert.False(succeeded);
        AssertError(log, "Acme.Plugin", "0.1.0", "0.2.0", "Requires");
    }

    [Fact]
    public void RequiresOnAGameIsIgnoredWithAWarning()
    {
        workspace.Write("Input/Demo.sdtpl", """
            !TemplateSample
            Name: Demo
            Scope: Session
            Requires: [Acme.Plugin]
            """);
        workspace.Write("Input/Demo.Game/Demo.Game.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (succeeded, log) = Run();

        Assert.True(succeeded, log.ToText());
        Assert.Contains(log.Messages, message => message.Type == LogMessageType.Warning && message.Text.Contains("Requires", StringComparison.Ordinal));
        Assert.DoesNotContain("stride-requires", File.ReadAllText(TemplateJson));
    }

    private string TemplateJson => workspace.FullPath("out/.template.config/template.json");

    private List<(string Name, string? Value)> Tags()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(TemplateJson), new JsonDocumentOptions { AllowTrailingCommas = true });
        return json.RootElement.GetProperty("tags").EnumerateObject().Select(tag => (tag.Name, tag.Value.GetString())).ToList();
    }

    private static void AssertError(LoggerResult log, params string[] parts)
    {
        var error = Assert.Single(log.Messages, message => message.Type == LogMessageType.Error);
        foreach (var part in parts)
            Assert.Contains(part, error.Text);
    }

    private void Pack(string requires) => PackWith($"Requires: {requires}");

    private void PackWith(string line)
    {
        workspace.Write("Input/TownTiles.sdtpl", $"""
            !TemplateAssetPack
            Name: Town tiles
            Scope: Package
            {line}
            """);
        workspace.Write("Input/Assets/Town.sdtex", "!Texture\nId: 0a1b2c3d-0000-4000-8000-000000000071\n");
    }

    private (bool Succeeded, LoggerResult Log) Run()
    {
        var log = new LoggerResult();
        var preprocessor = new TemplatePreprocessor { InputPath = workspace.FullPath("Input"), OutputDirectory = workspace.FullPath("out"), SkipPrune = true };
        preprocessor.PackageProjects.Add(Plugin);
        return (preprocessor.Run(log), log);
    }
}
