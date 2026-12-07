// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// Stride.AssetConstants.targets: which package's assets a project passes to its generators as AdditionalFiles.
    /// </summary>
    public class TestAssetConstantsTargets : IDisposable
    {
        private static readonly string TargetsPath = Path.Combine(AppContext.BaseDirectory, "MSBuild", "Stride.AssetConstants.targets");

        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-asset-constants-{Guid.NewGuid():N}");

        [ModuleInitializer]
        internal static void RegisterMSBuild()
        {
            Stride.Core.Assets.PackageSessionPublicHelper.FindAndSetMSBuildVersion();
        }

        public TestAssetConstantsTargets()
        {
            // A game library with its sdpkg next to it, and an asset in its asset folder
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Game", "Assets"));
            Directory.CreateDirectory(Path.Combine(directory, "MyGame.Windows"));
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "MyGame.Game.sdpkg"), """
                !Package
                Meta:
                    Name: MyGame.Game
                AssetFolders:
                    -   Path: !dir Assets
                """);
            File.WriteAllText(Path.Combine(directory, "MyGame.Game", "Assets", "Texture.sdtex"), "!Texture");
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Fact]
        public void GameLibraryCollectsItsPackage()
        {
            var files = CollectAdditionalFiles("MyGame.Game", "MyGame.Game", @"$(MSBuildThisFileDirectory)MyGame.Game.sdpkg", projectReference: null);

            Assert.Equal(["Texture.sdtex"], files);
        }

        [Fact]
        public void PlatformHeadDoesNotCollectItsGameLibraryPackage()
        {
            // Generating the game's asset URL constants again in the head duplicates them
            var files = CollectAdditionalFiles("MyGame.Windows", "MyGame.Windows", @"$(MSBuildThisFileDirectory)..\MyGame.Game\MyGame.Game.sdpkg", @"..\MyGame.Game\MyGame.Game.csproj");

            Assert.Empty(files);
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

            var files = CollectAdditionalFiles("MyGame.Windows", "MyGame.Windows", @"$(MSBuildThisFileDirectory)..\MyGame.Game\MyGame.Game.sdpkg", @"..\MyGame.Game\MyGame.Game.csproj");

            Assert.Equal(["HeadTexture.sdtex"], files);
        }

        [Fact]
        public void DeletingOrRenamingAShaderCompilesAgain()
        {
            // The shader generator writes a keys class per shader: the DLL must change with the list of shaders
            var game = Path.Combine(directory, "MyGame.Game");
            var project = Path.Combine(game, "MyGame.Game.csproj");
            var targetFramework = $"net{Environment.Version.Major}.0";
            Directory.CreateDirectory(Path.Combine(game, "Effects"));
            File.WriteAllText(Path.Combine(game, "Effects", "MyShader.sdsl"), "shader MyShader { };");
            File.WriteAllText(Path.Combine(game, "Effects", "OtherShader.sdsl"), "shader OtherShader { };");
            File.WriteAllText(project, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    <UseSharedCompilation>false</UseSharedCompilation>
                  </PropertyGroup>
                  <!-- A game gets its shaders as AdditionalFiles from Stride.Shaders.Compilers.targets -->
                  <ItemGroup>
                    <AdditionalFiles Include="Effects\*.sdsl" />
                  </ItemGroup>
                  <Import Project="{TargetsPath}" />
                </Project>
                """);
            var assembly = Path.Combine(game, "obj", "Debug", targetFramework, "MyGame.Game.dll");

            // Compile, not Build: the later SDK tasks clash with the assemblies the test host has loaded.
            // BuildOnlySettings turns the change hash on, as Build does.
            void Compile() => Build(project, ["BuildOnlySettings", "Compile"]);

            Build(project, ["Restore"], new() { ["MSBuildRestoreSessionId"] = Guid.NewGuid().ToString() });
            Compile();
            Assert.True(File.Exists(assembly));
            var compiled = File.GetLastWriteTimeUtc(assembly);

            Compile();
            Assert.Equal(compiled, File.GetLastWriteTimeUtc(assembly));

            File.Delete(Path.Combine(game, "Effects", "OtherShader.sdsl"));
            Compile();
            Assert.True(File.GetLastWriteTimeUtc(assembly) > compiled, "Deleting a shader did not compile again.");
            compiled = File.GetLastWriteTimeUtc(assembly);

            // A renamed file keeps its date: only the list of shaders changes
            File.Move(Path.Combine(game, "Effects", "MyShader.sdsl"), Path.Combine(game, "Effects", "RenamedShader.sdsl"));
            Compile();
            Assert.True(File.GetLastWriteTimeUtc(assembly) > compiled, "Renaming a shader did not compile again.");
        }

        private static void Build(string path, string[] targets, Dictionary<string, string> globalProperties = null)
        {
            var output = new StringBuilder();
            var logger = new ConsoleLogger(LoggerVerbosity.Minimal, message => output.Append(message), _ => { }, () => { });
            var project = new ProjectInstance(path, globalProperties, null, new ProjectCollection());
            Assert.True(project.Build(targets, [logger]), output.ToString());
        }

        private string[] CollectAdditionalFiles(string projectDirectory, string projectName, string currentPackagePath, string? projectReference)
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
                  <Import Project="{TargetsPath}" />
                </Project>
                """);

            var project = new ProjectInstance(path, null, null, new ProjectCollection());
            Assert.True(project.Build("StrideCollectAssetConstants", null));
            // The content type map is an AdditionalFile too, whatever the package
            return project.GetItems("AdditionalFiles")
                .Where(x => x.GetMetadataValue("StrideAssetContentTypeMap") != "true")
                .Select(x => Path.GetFileName(x.EvaluatedInclude))
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
    }
}
