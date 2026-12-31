// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Stride.Core.Assets.Tests.Helpers;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// Stride.PackAssets.targets: the pack program runs when an input or an argument differs from its last successful run,
    /// or a packed file is missing, and the files it packed go in the package either way.
    /// </summary>
    public sealed class TestPackAssetsTargets : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-pack-assets-{Guid.NewGuid():N}");
        private readonly string project;
        private readonly string assets;
        private readonly string asset;
        private readonly string packed;
        private readonly string program;
        private readonly string runs;

        public TestPackAssetsTargets()
        {
            Stride.Core.Assets.PackageSessionPublicHelper.FindAndSetMSBuildVersion();

            var plugin = Path.Combine(directory, "Plugin");
            project = Path.Combine(plugin, "Plugin.csproj");
            assets = Path.Combine(plugin, "Assets");
            asset = Path.Combine(assets, "Spin.sdspin");
            packed = Path.Combine(plugin, "obj", "stride", "pack", "Assets", "Spin.sdspin");
            runs = Path.Combine(directory, "runs.txt");
            Directory.CreateDirectory(assets);
            Directory.CreateDirectory(Path.GetDirectoryName(packed)!);
            File.WriteAllText(asset, "spin");
            File.SetLastWriteTimeUtc(asset, DateTime.UtcNow.AddHours(-1));

            // A file of the program, as the compiler's own output folder of a source checkout holds
            var tool = Path.Combine(directory, "Tool");
            Directory.CreateDirectory(tool);
            program = Path.Combine(tool, "Program.dll");
            File.WriteAllText(program, "program");
            File.SetLastWriteTimeUtc(program, DateTime.UtcNow.AddHours(-1));

            // A fake program: like the real one, it writes the packed file and the lists of its inputs and of the files to pack
            var fileBase = Path.Combine(plugin, "obj", "stride", "pack-uptodatecheck");
            var inputs = Path.Combine(directory, "inputs.txt");
            var outputs = Path.Combine(directory, "outputs.txt");
            File.WriteAllLines(inputs, [Path.Combine(assets, "**", "*.*")]);
            File.WriteAllLines(outputs, [$"{packed}|{Path.Combine("stride", "Assets", "Spin.sdspin")}"]);
            string command;
            if (OperatingSystem.IsWindows())
            {
                var script = Path.Combine(directory, "pack.cmd");
                command = $"call \"{script}\"";
                File.WriteAllLines(script, [
                    "@echo off",
                    $"echo run>>\"{runs}\"",
                    $"copy /y \"{asset}\" \"{packed}\" >nul",
                    $"copy /y \"{inputs}\" \"{fileBase}.inputs\" >nul",
                    $"copy /y \"{outputs}\" \"{fileBase}.outputs\" >nul",
                ]);
            }
            else
            {
                var script = Path.Combine(directory, "pack.sh");
                command = $"sh \"{script}\"";
                File.WriteAllLines(script, [
                    $"echo run >> \"{runs}\"",
                    $"cp \"{asset}\" \"{packed}\"",
                    $"cp \"{inputs}\" \"{fileBase}.inputs\"",
                    $"cp \"{outputs}\" \"{fileBase}.outputs\"",
                ]);
            }

            File.WriteAllText(project, $"""
                <Project>
                  <PropertyGroup>
                    <BaseIntermediateOutputPath>obj{Path.DirectorySeparatorChar}</BaseIntermediateOutputPath>
                    <IntermediateOutputPath>obj{Path.DirectorySeparatorChar}</IntermediateOutputPath>
                    <NoBuild>true</NoBuild>
                    <StridePackAssets>true</StridePackAssets>
                  </PropertyGroup>
                  {RepositoryFiles.BuildTasksImport}
                  <Import Project="{RepositoryFiles.Find("sources", "assets", "Stride.AssetCompiler", "build", "Stride.PackAssets.targets")}" />
                  <Target Name="_StrideGetPackAssetsCommand">
                    <PropertyGroup>
                      <_StridePackAssetsCommand>{command}</_StridePackAssetsCommand>
                      <_StridePackAssetsToolFiles>{tool}{Path.DirectorySeparatorChar}*.dll</_StridePackAssetsToolFiles>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_StrideInferEditorToolkit" />
                  <Target Name="_StrideResolveCompanionProjects" />
                  <Target Name="_StrideResolveTemplatesCompanions" />
                </Project>
                """);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Fact]
        public void PackWithNoChangeSkipsTheProgramAndPacksItsFiles()
        {
            Assert.Equal(PackedItem, Pack());
            Assert.Equal(PackedItem, Pack());
            Assert.Equal(PackedItem, Pack());
            Assert.Equal(1, Runs());
        }

        [Fact]
        public void OlderAssetRunsTheProgram()
        {
            Pack();

            File.WriteAllText(asset, "older spin");
            File.SetLastWriteTimeUtc(asset, File.GetLastWriteTimeUtc(asset).AddDays(-1));
            Pack();
            Assert.Equal(2, Runs());

            Pack();
            Assert.Equal(2, Runs());
        }

        [Fact]
        public void NewAssetRunsTheProgram()
        {
            Pack();

            // Copied in, so with a date older than the last run
            var other = Path.Combine(assets, "Other.sdspin");
            File.WriteAllText(other, "other");
            File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-1));
            Pack();
            Assert.Equal(2, Runs());
        }

        [Fact]
        public void NewVersionRunsTheProgram()
        {
            Pack("1.0.0");
            Pack("1.0.0");
            Assert.Equal(1, Runs());

            Pack("1.0.1");
            Assert.Equal(2, Runs());
        }

        [Fact]
        public void NewProgramFileRunsTheProgram()
        {
            Pack();

            // The engine is rebuilt, the plugin is not
            File.WriteAllText(program, "rebuilt program");
            Pack();
            Assert.Equal(2, Runs());
        }

        [Fact]
        public void MissingPackedFileRunsTheProgram()
        {
            Pack();

            File.Delete(packed);
            Pack();
            Assert.Equal(2, Runs());
            Assert.True(File.Exists(packed));
        }

        private (string SourcePath, string PackagePath) PackedItem => (packed, Path.Combine("stride", "Assets", "Spin.sdspin"));

        /// <returns>The packed item of the project.</returns>
        private (string SourcePath, string PackagePath) Pack(string version = null)
        {
            var properties = new Dictionary<string, string>();
            if (version is not null)
                properties["PackageVersion"] = version;
            var instance = new ProjectInstance(project, properties, null, new ProjectCollection());
            Assert.True(instance.Build("_StridePrepareAssetsForPack", null));
            var item = Assert.Single(instance.GetItems("None"), x => x.GetMetadataValue("Pack") == "true");
            return (item.EvaluatedInclude, item.GetMetadataValue("PackagePath"));
        }

        private int Runs() => File.Exists(runs) ? File.ReadAllLines(runs).Length : 0;
    }
}
