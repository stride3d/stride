// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.Json;
using Stride.Core.Diagnostics;
using Stride.TemplateGenerator;
using Xunit;

namespace Stride.Templates.Tests;

/// <summary>
/// The author and the identity written in the <c>template.json</c> of a game and of an asset pack.
/// </summary>
public sealed class TemplatePreprocessorIdentityTests : IDisposable
{
    private const string PackId = "0a1b2c3d-0000-4000-8000-000000000051";

    private readonly TemplateWorkspace workspace = new();

    public void Dispose() => workspace.Dispose();

    [Fact]
    public void TheDefaultsAreStrides()
    {
        Game();
        Pack(withId: false);

        var game = Run("Game", "acme-game", null, null);
        var pack = Run("Pack", "acme-pack", null, null);

        Assert.Equal("Stride", game.GetProperty("author").GetString());
        Assert.Equal("Stride.Templates.acme-game", game.GetProperty("identity").GetString());
        Assert.Equal("Stride", pack.GetProperty("author").GetString());
        Assert.Equal("Stride.Templates.acme-pack", pack.GetProperty("identity").GetString());
    }

    [Fact]
    public void TheAuthorAndThePrefixAreWritten()
    {
        Game();
        Pack(withId: false);

        var game = Run("Game", "acme-game", "Color-Rise \"CR\"", "ColorRise.Tessera.Templates");
        var pack = Run("Pack", "acme-pack", "Color-Rise \"CR\"", "ColorRise.Tessera.Templates");

        Assert.Equal("Color-Rise \"CR\"", game.GetProperty("author").GetString());
        Assert.Equal("ColorRise.Tessera.Templates.acme-game", game.GetProperty("identity").GetString());
        Assert.Equal("Color-Rise \"CR\"", pack.GetProperty("author").GetString());
        Assert.Equal("ColorRise.Tessera.Templates.acme-pack", pack.GetProperty("identity").GetString());
    }

    [Fact]
    public void AnIdInTheSdtplIsKept()
    {
        Pack(withId: true);

        var pack = Run("Pack", "acme-pack", "Color-Rise", "ColorRise.Tessera.Templates");

        Assert.Equal(PackId, pack.GetProperty("identity").GetString());
    }

    // A game made of a package and a project, with no Id in its .sdtpl.
    private void Game()
    {
        workspace.Write("Game/Acme.sdtpl", """
            !TemplateSample
            Name: Acme
            Scope: Session
            DefaultOutputName: Acme
            """);
        workspace.Write("Game/Acme.Game/Acme.Game.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        workspace.Write("Game/Acme.Game/Acme.Game.sdpkg", """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: Acme.Game
                Version: 1.0.0
            """);
    }

    private void Pack(bool withId)
    {
        workspace.Write("Pack/Rocks.sdtpl", $"""
            !TemplateAssetPack
            {(withId ? $"Id: {PackId}" : "")}
            Name: Rocks
            Scope: Package
            """);
        workspace.Write("Pack/Assets/Rock.sdm3d", "!Model\nId: 0a1b2c3d-0000-4000-8000-000000000052\n");
    }

    private JsonElement Run(string input, string shortName, string? author, string? identityPrefix)
    {
        var log = new LoggerResult();
        var output = workspace.FullPath($"out/{shortName}");
        var preprocessor = new TemplatePreprocessor { InputPath = workspace.FullPath(input), OutputDirectory = output, TemplateName = shortName, SkipPrune = true };
        if (author is not null)
            preprocessor.Author = author;
        if (identityPrefix is not null)
            preprocessor.IdentityPrefix = identityPrefix;

        Assert.True(preprocessor.Run(log), log.ToText());
        // The template engine reads template.json with trailing commas allowed, and the generator writes some
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, ".template.config", "template.json")), new JsonDocumentOptions { AllowTrailingCommas = true });
        return document.RootElement.Clone();
    }
}
