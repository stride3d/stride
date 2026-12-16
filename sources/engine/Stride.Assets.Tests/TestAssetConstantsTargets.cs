// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Stride.Core.Assets.Tests.Helpers;
using Stride.Core.Diagnostics;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// Stride.AssetConstants.targets: assets are exposed through StrideAssetPaths and shaders through AdditionalFiles.
    /// </summary>
    public class TestAssetConstantsTargets : IDisposable
    {
        private static readonly string TargetsPath = Path.Combine(AppContext.BaseDirectory, "MSBuild", "Stride.AssetConstants.targets");

        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-asset-constants-{Guid.NewGuid():N}");

        public TestAssetConstantsTargets()
        {
            // A game library with its sdpkg next to it, and an asset and a shader in its asset folders
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Game", "Assets"));
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Game", "Effects"));
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Windows"));
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "MyGame.Game.sdpkg"), """
                !Package
                Meta:
                    Name: MyGame.Game
                AssetFolders:
                    -   Path: !dir Assets
                    -   Path: !dir Effects
                """);
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "Assets", "Texture.sdtex"), "!Texture");
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "Assets", "Readme.txt"), "Not an asset");
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "Effects", "MyShader.sdsl"), "shader MyShader { };");
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Fact]
        public void GameLibraryCollectsItsPackage()
        {
            var outputs = CollectOutputs("MyGame.Game", "MyGame.Game", @"$(MSBuildThisFileDirectory)MyGame.Game.sdpkg", projectReference: null);

            Assert.Equal("Texture.sdtex", outputs.AssetPaths); // Files whose extension is not prefixed with "sd" are ignored
            Assert.Equal(["MyShader.sdsl"], outputs.ShaderFiles);
        }

        [Fact]
        public void PlatformHeadDoesNotCollectItsGameLibraryPackage()
        {
            // Generating the game's shaders again in the head duplicates their keys and effects
            var outputs = CollectOutputs("MyGame.Windows", "MyGame.Windows", @"$(MSBuildThisFileDirectory)..\MyGame.Game\MyGame.Game.sdpkg", @"..\MyGame.Game\MyGame.Game.csproj");

            Assert.Empty(outputs.AssetPaths);
            Assert.Empty(outputs.ShaderFiles);
        }

        [Fact]
        public void PlatformHeadCollectsItsOwnPackage()
        {
            File.WriteAllText(Path.Combine(directory, "MyGame.Windows", "MyGame.Windows.sdpkg"), """
                !Package
                Meta:
                    Name: MyGame.Windows
                AssetFolders:
                    -   Path: !dir Assets
                """);
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Windows", "Assets"));
            File.WriteAllText(Path.Combine(directory, "MyGame.Windows", "Assets", "HeadTexture.sdtex"), "!Texture");

            var outputs = CollectOutputs("MyGame.Windows", "MyGame.Windows", @"$(MSBuildThisFileDirectory)..\MyGame.Game\MyGame.Game.sdpkg", @"..\MyGame.Game\MyGame.Game.csproj");

            Assert.Equal("HeadTexture.sdtex", outputs.AssetPaths);
            Assert.Empty(outputs.ShaderFiles);
        }

        [Fact]
        public async Task DeletingOrRenamingAShaderCompilesAgain()
        {
            // The shader generator writes a keys class per shader: the DLL must change with the list of shaders
            var game = Path.Combine(directory, "MyGame.Game");
            var project = Path.Combine(game, "MyGame.Game.csproj");
            var targetFramework = $"net{Environment.Version.Major}.0";
            File.WriteAllText(Path.Combine(game, "Effects", "OtherShader.sdsl"), "shader OtherShader { };");
            File.WriteAllText(project, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    <UseSharedCompilation>false</UseSharedCompilation>
                  </PropertyGroup>
                  {RepositoryFiles.BuildTasksImport}
                  <Import Project="{TargetsPath}" />
                </Project>
                """);
            var assembly = Path.Combine(game, "obj", "Debug", targetFramework, "MyGame.Game.dll");

            // As Game Studio builds a game: in an MSBuild node of its own, where the tasks of the SDK load the NuGet
            // assemblies of that SDK, not the ones of the test host
            await Stride.Core.Assets.VSProjectHelper.RestoreNugetPackages(new LoggerResult(), project);
            await Build(project);
            Assert.True(File.Exists(assembly));
            var compiled = File.GetLastWriteTimeUtc(assembly);

            await Build(project);
            Assert.Equal(compiled, File.GetLastWriteTimeUtc(assembly));

            File.Delete(Path.Combine(game, "Effects", "OtherShader.sdsl"));
            await Build(project);
            Assert.True(File.GetLastWriteTimeUtc(assembly) > compiled, "Deleting a shader did not compile again.");
            compiled = File.GetLastWriteTimeUtc(assembly);

            // A renamed file keeps its date: only the list of shaders changes
            File.Move(Path.Combine(game, "Effects", "MyShader.sdsl"), Path.Combine(game, "Effects", "RenamedShader.sdsl"));
            await Build(project);
            Assert.True(File.GetLastWriteTimeUtc(assembly) > compiled, "Renaming a shader did not compile again.");
        }

        private static async Task Build(string path)
        {
            var logger = new LoggerResult();
            var build = Stride.Core.Assets.VSProjectHelper.CompileProjectAssemblyAsync(path, logger);
            Assert.NotNull(build);
            var result = await build.BuildTask;
            Assert.True(result.OverallResult == BuildResultCode.Success, string.Join(Environment.NewLine, logger.Messages));
        }

        private (string AssetPaths, string[] ShaderFiles) CollectOutputs(string projectDirectory, string projectName, string currentPackagePath, string? projectReference)
        {
            var path = Path.Combine(directory, projectDirectory, projectName + ".csproj");
            var reference = projectReference is not null ? $"""<ProjectReference Include="{projectReference}" />""" : "";
            File.WriteAllText(path, $"""
                <Project>
                  <PropertyGroup>
                    <StrideCurrentPackagePath>{currentPackagePath}</StrideCurrentPackagePath>
                  </PropertyGroup>
                  <ItemGroup>
                    {reference}
                  </ItemGroup>
                  {RepositoryFiles.BuildTasksImport}
                  <Import Project="{TargetsPath}" />
                </Project>
                """);

            var project = new ProjectInstance(path, null, null, new ProjectCollection());
            Assert.True(project.Build("StrideCollectAssetConstants", null));
            var assetPaths = project.GetPropertyValue("StrideAssetPaths");
            var shaderFiles = project.GetItems("AdditionalFiles").Select(x => Path.GetFileName(x.EvaluatedInclude)).Order(StringComparer.Ordinal).ToArray();
            return (assetPaths, shaderFiles);
        }
    }
}
