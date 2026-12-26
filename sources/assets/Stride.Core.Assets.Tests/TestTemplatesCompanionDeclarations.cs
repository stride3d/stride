// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Stride.AssetCompiler.Tasks;
using Stride.Core.Assets.Tests.Helpers;
using Stride.Core.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// How a runtime package declares its template package (<c>Kind="Templates"</c>), evaluated by MSBuild on a fixture project
/// that imports Stride.AssetBuildManifest.targets and its tasks only, and what the packed sdpkg states.
/// </summary>
public sealed class TestTemplatesCompanionDeclarations : IDisposable
{
    private const string TemplatesProject = "Acme.Templates.csproj";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "stride-templates-declarations", Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper output;

    public TestTemplatesCompanionDeclarations(ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        Directory.Delete(directory, recursive: true);
    }

    [Theory]
    [InlineData("""<StrideCompanionPackage Include="Acme.Templates" Version="1.2.0" Kind="Templates" />""", true)]
    [InlineData("""<StrideCompanionPackage Include="Acme.Templates" Version="1.2.0" Kind="Templates" Replaces="X" />""", false)]
    [InlineData("""<StrideCompanionPackage Include="Acme.Templates" Version="1.2.0" Kind="Templates" Toolkit="Wpf" />""", false)]
    [InlineData("""<StrideCompanionProject Include="Acme.Templates.csproj" Kind="Templates" />""", true)]
    [InlineData("""<StrideCompanionProject Include="Acme.Templates.csproj" Kind="Templates" Replaces="X" />""", false)]
    [InlineData("""<StrideCompanionProject Include="Acme.Templates.csproj" Kind="Templates" Toolkit="Wpf" />""", false)]
    public void ATemplatesPackageIsAccepted(string declaration, bool accepted)
    {
        Write(TemplatesProject, Answering("Templates"));

        var (exitCode, text) = MSBuild(declaration, "_StrideCheckCompanionDeclarations");

        if (accepted)
        {
            Assert.True(exitCode == 0, text);
        }
        else
        {
            Assert.NotEqual(0, exitCode);
            AssertError(text, "Acme.Templates", "kind Templates");
        }
    }

    [Theory]
    [InlineData("Editor")]
    [InlineData("Banana")]
    public void AnotherKindOnAProjectIsRefused(string kind)
    {
        Write(TemplatesProject, Answering("Templates"));

        var (exitCode, text) = MSBuild($"""<StrideCompanionProject Include="{TemplatesProject}" Kind="{kind}" />""", "_StrideResolveCompanionProjects");

        Assert.NotEqual(0, exitCode);
        AssertError(text, TemplatesProject, kind, "StridePackageKind");
    }

    [Fact]
    public void ABuildNeverOpensATemplatesProject()
    {
        Write(TemplatesProject, "not a project");

        var (exitCode, text) = MSBuild(
            $"""
            <StrideCompanionProject Include="{TemplatesProject}" Kind="Templates" />
            <StrideCompanionPackage Include="Acme.MoreTemplates" Version="1.3.0" Kind="Templates" />
            <StrideCompanionPackage Include="Acme.Assets" Version="1.0.0" Kind="Assets" />
            """,
            "_StrideResolveCompanionProjects", "_StrideCompanion");

        Assert.True(exitCode == 0, text);
        Assert.Equal(["Acme.Assets 1.0.0 Assets"], Companions(text, "_StrideCompanion"));
    }

    [Fact]
    public void ABuildWithATemplatesCompanionOnlyHasNoCompanion()
    {
        var (exitCode, text) = MSBuild("""<StrideCompanionPackage Include="Acme.Templates" Version="1.2.0" Kind="Templates" />""", "_StrideResolveCompanionProjects", "_StrideCompanion");

        Assert.True(exitCode == 0, text);
        Assert.Empty(Companions(text, "_StrideCompanion"));
    }

    [Fact]
    public void APackReadsTheTemplatesProject()
    {
        Write(TemplatesProject, Answering("Templates"));
        var project = $"""<StrideCompanionProject Include="{TemplatesProject}" Kind="Templates" />""";

        var (exitCode, text) = MSBuild(project, "_StrideResolveTemplatesCompanions", "_StrideTemplatesCompanion");

        Assert.True(exitCode == 0, text);
        Assert.Equal(["Acme.Templates 1.2.0 Templates"], Companions(text, "_StrideTemplatesCompanion"));

        (exitCode, text) = MSBuild(
            project + """
            <StrideCompanionPackage Include="Acme.MoreTemplates" Version="1.3.0" Kind="Templates" />
            <StrideCompanionPackage Include="Acme.Assets" Version="1.0.0" Kind="Assets" />
            """,
            "_StrideResolveTemplatesCompanions", "_StrideTemplatesCompanion");

        Assert.True(exitCode == 0, text);
        Assert.Equal(["Acme.Templates 1.2.0 Templates", "Acme.MoreTemplates 1.3.0 Templates"], Companions(text, "_StrideTemplatesCompanion"));
    }

    [Fact]
    public void APackRestoresATemplatesProjectThatDoesNotAnswer()
    {
        // As a package does: the restore brings the targets that answer
        Write("package.targets", Answering("Templates"));
        Write(TemplatesProject,
            """
            <Project>
              <Import Project="restored.targets" Condition="Exists('restored.targets')" />
              <Target Name="Restore">
                <Copy SourceFiles="package.targets" DestinationFiles="restored.targets" />
              </Target>
            </Project>
            """);

        var (exitCode, text) = MSBuild($"""<StrideCompanionProject Include="{TemplatesProject}" Kind="Templates" />""", "_StrideResolveTemplatesCompanions", "_StrideTemplatesCompanion");

        Assert.True(exitCode == 0, text);
        Assert.Equal(["Acme.Templates 1.2.0 Templates"], Companions(text, "_StrideTemplatesCompanion"));
    }

    [Fact]
    public void ATemplatesProjectThatNeverAnswersIsRefused()
    {
        Write(TemplatesProject, """<Project><Target Name="Restore" /></Project>""");

        var (exitCode, text) = MSBuild($"""<StrideCompanionProject Include="{TemplatesProject}" Kind="Templates" />""", "_StrideResolveTemplatesCompanions");

        Assert.NotEqual(0, exitCode);
        AssertError(text, Path.Combine(directory, TemplatesProject), "Stride.Templates.Build");
    }

    [Fact]
    public void AMissingTemplatesProjectIsRefused()
    {
        var (exitCode, text) = MSBuild($"""<StrideCompanionProject Include="{TemplatesProject}" Kind="Templates" />""", "_StrideResolveTemplatesCompanions");

        Assert.NotEqual(0, exitCode);
        AssertError(text, TemplatesProject, "does not exist");
    }

    [Fact]
    public void AProjectOfAnotherKindIsRefused()
    {
        Write(TemplatesProject, Answering("Assets"));

        var (exitCode, text) = MSBuild($"""<StrideCompanionProject Include="{TemplatesProject}" Kind="Templates" />""", "_StrideResolveTemplatesCompanions");

        Assert.NotEqual(0, exitCode);
        AssertError(text, Path.Combine(directory, TemplatesProject), "Assets", "Kind Templates");
    }

    [Fact]
    public void ATemplatesProjectWithoutTheKindIsRefused()
    {
        Write(TemplatesProject, Answering("Templates"));

        var (exitCode, text) = MSBuild($"""<StrideCompanionProject Include="{TemplatesProject}" />""", "_StrideResolveCompanionProjects");

        Assert.NotEqual(0, exitCode);
        AssertError(text, Path.Combine(directory, TemplatesProject), "Assets or Editor", "Kind=\"Templates\"");
    }

    [Fact]
    public void ATemplatesCompanionIsPacked()
    {
        Write("Acme.Plugin.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (result, logger, packed) = Pack("Templates:Acme.Templates:1.2.0::");

        Assert.True(result, string.Join(Environment.NewLine, logger.Messages));
        var companion = Assert.Single(packed!.CompanionPackages);
        Assert.Equal("Acme.Templates", companion.Name);
        Assert.Equal(new PackageVersion("1.2.0"), companion.Version);
        Assert.Equal(PackageKind.Templates, companion.Kind);
    }

    [Theory]
    [InlineData("Templates:Acme.Templates:1.2.0:Other:", "Templates")]
    [InlineData("Templates:Acme.Templates:1.2.0::Wpf", "Templates")]
    [InlineData("Banana:Acme.Templates:1.2.0::", "Assets, Editor or Templates")]
    public void AWrongTemplatesCompanionIsNotPacked(string declaration, string expected)
    {
        Write("Acme.Plugin.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var (result, logger, _) = Pack(declaration);

        Assert.False(result);
        var error = Assert.Single(logger.Messages, x => x.Type == LogMessageType.Error);
        Assert.Contains($"[{declaration}]", error.Text);
        Assert.Contains(expected, error.Text.Replace(declaration, string.Empty, StringComparison.Ordinal));
    }

    private (bool Result, LoggerResult Logger, Package? Packed) Pack(string companion)
    {
        var logger = new LoggerResult();
        var items = new List<(string SourcePath, string PackagePath)>();
        var result = PackAssetsHelper.Run(logger, Path.Combine(directory, "Acme.Plugin.csproj"), Path.Combine(directory, "obj", "pack"), items, companionPackages: [companion]);
        var packedFile = items.Select(x => x.SourcePath).SingleOrDefault(x => x.EndsWith(".sdpkg", StringComparison.OrdinalIgnoreCase));
        return (result, logger, packedFile is not null ? Package.LoadRaw(new LoggerResult(), packedFile) : null);
    }

    // A project that says what it is, as Stride.Templates.Build and Stride.Core do
    private static string Answering(string kind)
        => $"""
            <Project>
              <Target Name="GetStridePackageIdentity" Returns="@(_Identity)">
                <ItemGroup>
                  <_Identity Include="Acme.Templates" Version="1.2.0" Kind="{kind}" Toolkit="" />
                </ItemGroup>
              </Target>
            </Project>
            """;

    private static List<string> Companions(string text, string itemType)
    {
        using var json = JsonDocument.Parse(text[text.IndexOf('{')..]);
        return json.RootElement.GetProperty("Items").GetProperty(itemType).EnumerateArray()
            .Select(x => $"{x.GetProperty("PackageId").GetString()} {x.GetProperty("PackageVersion").GetString()} {x.GetProperty("Kind").GetString()}")
            .ToList();
    }

    private static void AssertError(string text, params string[] parts)
    {
        var error = text.Split('\n').FirstOrDefault(x => x.Contains(": error", StringComparison.Ordinal));
        Assert.True(error is not null, text);
        // The message comes after the place of the error, which names the project too
        var message = error[error.IndexOf(": error", StringComparison.Ordinal)..];
        foreach (var part in parts)
            Assert.Contains(part, message);
    }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(directory, name), content);

    // Runs a target on a runtime project with these items; with an item type, the output is its items as JSON
    private (int ExitCode, string Output) MSBuild(string items, string target, string? itemType = null)
    {
        Write("Acme.Plugin.csproj",
            $"""
            <Project>
              <ItemGroup>{items}</ItemGroup>
              {RepositoryFiles.BuildTasksImport}
              <Import Project="{RepositoryFiles.Find("sources", "core", "Stride.Core", "build", "Stride.AssetBuildManifest.targets")}" />
            </Project>
            """);

        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "msbuild", "Acme.Plugin.csproj", "-nologo", "-nodeReuse:false", $"-t:{target}" })
            psi.ArgumentList.Add(argument);
        if (itemType is not null)
            psi.ArgumentList.Add($"-getItem:{itemType}");
        // The test host's MSBuild settings (set by dotnet test) must not leak into this build
        foreach (var name in new[] { "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
            psi.Environment.Remove(name);

        using var process = Process.Start(psi)!;
        // Read both streams at once: reading one to the end first can deadlock once the other's pipe fills
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var text = (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()).Trim();
        output.WriteLine($"$ dotnet msbuild -t:{target} ({items})");
        output.WriteLine(text);
        return (process.ExitCode, text);
    }
}
