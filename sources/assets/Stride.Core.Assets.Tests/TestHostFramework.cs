// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Text.Json;
using Stride.Core.Assets.Tests.Helpers;
using Xunit.Abstractions;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// The build of a project that the asset compiler and Game Studio load, and whether they load it by default: the targets
/// (<c>_StrideHostFramework</c> and <c>StrideContainsAssetTypes</c> in Stride.AssetBuildManifest.targets, evaluated by MSBuild
/// on fixture projects that import that file only) and the editor (<see cref="VSProjectHelper.GetHostTargetFramework"/>,
/// <see cref="SolutionProject.ContainsAssetTypesDefault"/>) give the same answers.
/// </summary>
public class TestHostFramework : TestBase
{
    private readonly ITestOutputHelper output;

    public TestHostFramework(ITestOutputHelper output)
    {
        this.output = output;
        PackageSessionPublicHelper.FindAndSetMSBuildVersion();
    }

    [Theory]
    // A consumer's library with a plain netX.0 build, wherever it is in the list
    [InlineData("Library", "net10.0", "", "net10.0", true)]
    [InlineData("Library", "net10.0;net10.0-windows", "", "net10.0", true)]
    [InlineData("Library", "net10.0-windows;net10.0", "", "net10.0", true)]
    [InlineData("Library", "net10.0-android;net10.0;net10.0-ios", "", "net10.0", true)]
    // A Windows-only library: its build is the host build, loaded when it asks for it or is a companion
    [InlineData("Library", "net10.0-windows", "", "net10.0-windows", false)]
    [InlineData("Library", "net10.0-windows", "<StrideContainsAssetTypes>true</StrideContainsAssetTypes>", "net10.0-windows", true)]
    [InlineData("Library", "net10.0-windows", "<StridePackageKind>Editor</StridePackageKind>", "net10.0-windows", true)]
    // A mobile-only library has no host build
    [InlineData("Library", "net10.0-android;net10.0-ios", "", "", false)]
    // An executable opts in, as a head of a game does not
    [InlineData("Exe", "net10.0", "", "net10.0", false)]
    [InlineData("WinExe", "net10.0-windows", "", "net10.0-windows", false)]
    [InlineData("Exe", "net10.0-android", "", "", false)]
    [InlineData("Exe", "net10.0-ios", "", "", false)]
    [InlineData("Exe", "net10.0", "<StrideContainsAssetTypes>true</StrideContainsAssetTypes>", "net10.0", true)]
    // An opt-out
    [InlineData("Library", "net10.0", "<StrideContainsAssetTypes>false</StrideContainsAssetTypes>", "net10.0", false)]
    public void TargetsAndEditorPickTheSameHostBuild(string outputType, string targetFrameworks, string properties, string hostFramework, bool containsAssetTypes)
    {
        var frameworksProperty = targetFrameworks.Contains(';') ? "TargetFrameworks" : "TargetFramework";
        var projectXml = $"""
            <Project>
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                <{frameworksProperty}>{targetFrameworks}</{frameworksProperty}>
                {properties}
              </PropertyGroup>
              <Import Project="{RepositoryFiles.Find("sources", "core", "Stride.Core", "build", "Stride.AssetBuildManifest.targets")}" />
            </Project>
            """;

        // The outer build and each inner build agree on the host build
        foreach (var innerFramework in new[] { (string?)null }.Concat(targetFrameworks.Contains(';') ? targetFrameworks.Split(';') : []))
        {
            var evaluated = EvaluateTargets(projectXml, innerFramework);
            Assert.Equal(hostFramework, evaluated["_StrideHostFramework"]);
            Assert.Equal(containsAssetTypes ? "true" : properties.Contains(">false<", StringComparison.Ordinal) ? "false" : "", evaluated["StrideContainsAssetTypes"]);
        }

        // The editor: the explicit value of the project wins over its default, as the session reads it
        Assert.Equal(hostFramework.Length > 0 ? hostFramework : null, VSProjectHelper.GetHostTargetFramework(targetFrameworks));
        var project = new SolutionProject(new Package(), Guid.NewGuid(), "Game.csproj")
        {
            Type = outputType == "Library" ? ProjectType.Library : ProjectType.Executable,
            TargetFrameworks = targetFrameworks,
            IsCompanionProject = properties.Contains("StridePackageKind", StringComparison.Ordinal),
        };
        if (properties.Contains("StrideContainsAssetTypes", StringComparison.Ordinal))
            project.ContainsAssetTypes = properties.Contains(">true<", StringComparison.Ordinal);
        Assert.Equal(containsAssetTypes, project.ShouldLoadAssemblyInEditor);
    }

    [Fact]
    public void TheEngineSourceTreeGetsNoDefault()
    {
        var evaluated = EvaluateTargets("""
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <StrideRoot>C:\stride\</StrideRoot>
              </PropertyGroup>
              <Import Project="TARGETS" />
            </Project>
            """.Replace("TARGETS", RepositoryFiles.Find("sources", "core", "Stride.Core", "build", "Stride.AssetBuildManifest.targets"), StringComparison.Ordinal), null);

        Assert.Equal("", evaluated["StrideContainsAssetTypes"]);
    }

    [Fact]
    public void ALibraryNotEvaluatedYetLoadsAsBefore()
    {
        Assert.True(new SolutionProject(new Package(), Guid.NewGuid(), "Game.csproj") { Type = ProjectType.Library }.ShouldLoadAssemblyInEditor);
        Assert.False(new SolutionProject(new Package(), Guid.NewGuid(), "Game.Windows.csproj") { Type = ProjectType.Executable }.ShouldLoadAssemblyInEditor);
    }

    [Theory]
    [InlineData("Library", "net10.0-windows;net10.0", "net10.0")]
    [InlineData("Library", "net10.0-android;net10.0-windows", "net10.0-windows")]
    [InlineData("Library", "net10.0-android;net10.0-ios", "net10.0-android")]
    // An executable keeps its first framework, whose platform the editor shows
    [InlineData("Exe", "net10.0-windows;net10.0", "net10.0-windows")]
    public void LoadProjectEvaluatesTheHostBuildOfALibrary(string outputType, string targetFrameworks, string expected)
    {
        var directory = Path.Combine(DirectoryTestBase, nameof(TestHostFramework));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.csproj");
        File.WriteAllText(path, $"""
            <Project>
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                <TargetFrameworks>{targetFrameworks}</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);

        var project = VSProjectHelper.LoadProject(path);
        try
        {
            Assert.Equal(expected, project.GetPropertyValue("TargetFramework"));
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
            File.Delete(path);
        }
    }

    [Theory]
    // As the upgrade to 4.3 changes the Game library of a 4.1 New Game
    [InlineData("Library", "net6.0-windows;net6.0", "net10.0", "net10.0")]
    // A value still in the list stays, though a new load would pick net10.0
    [InlineData("Exe", "net10.0-windows;net10.0", "net10.0;net10.0-windows", "net10.0-windows")]
    public void UpdateCrossTargetingValuesPicksAValueOfTheChangedList(string outputType, string targetFrameworks, string changedTargetFrameworks, string expected)
    {
        var directory = Path.Combine(DirectoryTestBase, nameof(TestHostFramework));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.csproj");
        File.WriteAllText(path, $"""
            <Project>
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                <TargetFrameworks>{targetFrameworks}</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);

        var project = VSProjectHelper.LoadProject(path);
        try
        {
            project.Xml.Properties.Single(x => x.Name == "TargetFrameworks").Value = changedTargetFrameworks;
            VSProjectHelper.UpdateCrossTargetingValues(project);
            Assert.Equal(expected, project.GetPropertyValue("TargetFramework"));
        }
        finally
        {
            project.ProjectCollection.UnloadAllProjects();
            project.ProjectCollection.Dispose();
            File.Delete(path);
        }
    }

    // The properties the targets give a fixture project, for its outer build (null) or one inner build
    private Dictionary<string, string> EvaluateTargets(string projectXml, string? targetFramework)
    {
        var directory = Path.Combine(Path.GetTempPath(), "stride-host-framework", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var projectPath = Path.Combine(directory, "Game.csproj");
            File.WriteAllText(projectPath, projectXml);

            var psi = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in new[] { "msbuild", projectPath, "-nologo", "-nodeReuse:false", "-getProperty:_StrideHostFramework", "-getProperty:StrideContainsAssetTypes" })
                psi.ArgumentList.Add(argument);
            if (targetFramework is not null)
                psi.ArgumentList.Add($"-p:TargetFramework={targetFramework}");
            // The test host's MSBuild settings (set by dotnet test) must not leak into this build
            foreach (var name in new[] { "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
                psi.Environment.Remove(name);

            using var process = Process.Start(psi)!;
            // Read both streams at once: reading one to the end first can deadlock once the other's pipe fills
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var text = (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()).Trim();
            output.WriteLine($"$ dotnet msbuild -getProperty (TargetFramework={targetFramework})");
            output.WriteLine(text);
            Assert.True(process.ExitCode == 0, text);

            using var json = JsonDocument.Parse(text[text.IndexOf('{')..]);
            return json.RootElement.GetProperty("Properties").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString() ?? "");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
