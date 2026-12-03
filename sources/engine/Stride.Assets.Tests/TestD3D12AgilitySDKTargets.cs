// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Stride.Core.Assets.Tests.Helpers;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// _StrideAddD3D12AgilitySDK (Stride.GraphicsApiSpecificPackages.targets): an output that holds Direct3D12 gets the
    /// D3D12 Agility SDK of the Microsoft.Direct3D.D3D12 version that restore resolved for its framework and runtime.
    /// </summary>
    public sealed class TestD3D12AgilitySDKTargets : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-d3d12-agility-sdk-{Guid.NewGuid():N}");

        public TestD3D12AgilitySDKTargets()
        {
            Stride.Core.Assets.PackageSessionPublicHelper.FindAndSetMSBuildVersion();
            Directory.CreateDirectory(directory);

            // The graph of net10.0, first in the file, resolves another version than the graph of net10.0-windows
            File.WriteAllText(Path.Combine(directory, "project.assets.json"), """
                {
                  "version": 3,
                  "targets": {
                    "net10.0": { "Microsoft.Direct3D.D3D12/1.614.1": { "type": "package" } },
                    "net10.0-windows7.0": { "Microsoft.Direct3D.D3D12/1.619.3": { "type": "package" }, "Stride.Graphics/1.0.0": { "type": "project" } },
                    "net10.0-windows7.0/win-arm64": { "Microsoft.Direct3D.D3D12/1.619.3": { "type": "package" } }
                  },
                  "project": {
                    "frameworks": {
                      "net10.0": { "targetAlias": "net10.0" },
                      "net10.0-windows7.0": { "targetAlias": "net10.0-windows" }
                    }
                  }
                }
                """);
            foreach (var (version, architecture) in new[] { ("1.614.1", "x64"), ("1.619.3", "x64"), ("1.619.3", "arm64") })
            {
                var bin = Path.Combine(directory, "packages", "microsoft.direct3d.d3d12", version, "build", "native", "bin", architecture);
                Directory.CreateDirectory(bin);
                File.WriteAllText(Path.Combine(bin, "D3D12Core.dll"), "");
                File.WriteAllText(Path.Combine(bin, "D3D12SDKLayers.dll"), "");
            }
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Theory]
        [InlineData("net10.0-windows", "", "Direct3D12", "", @"D3D12\", "1.619.3", "x64")]
        [InlineData("net10.0", "", "Direct3D12", "", @"D3D12\", "1.614.1", "x64")]
        [InlineData("net10.0-windows", "win-arm64", "Direct3D12", "", @"D3D12\", "1.619.3", "arm64")]
        [InlineData("net10.0-windows", "", "", "Direct3D11;Direct3D12", @"Direct3D12\D3D12\", "1.619.3", "x64")]
        public void OutputWithDirect3D12GetsTheResolvedVersion(string targetFramework, string runtimeIdentifier, string graphicsApi, string hostApis,
            string folder, string version, string architecture)
        {
            var project = Build(targetFramework, runtimeIdentifier, graphicsApi, hostApis);

            var source = Path.Combine(directory, "packages", "microsoft.direct3d.d3d12", version, "build", "native", "bin", architecture);
            var files = project.GetItems("None").ToDictionary(item => item.GetMetadataValue("Link"), item => Path.GetFullPath(item.EvaluatedInclude));
            Assert.Equal(2, files.Count);
            Assert.Equal(Path.Combine(source, "D3D12Core.dll"), files[folder + "D3D12Core.dll"]);
            Assert.Equal(Path.Combine(source, "D3D12SDKLayers.dll"), files[folder + "D3D12SDKLayers.dll"]);
        }

        [Theory]
        [InlineData("Direct3D11", "")]
        [InlineData("", "Direct3D11;Vulkan")]
        public void OutputWithoutDirect3D12GetsNothing(string graphicsApi, string hostApis)
        {
            Assert.Empty(Build("net10.0-windows", "", graphicsApi, hostApis).GetItems("None"));
        }

        private ProjectInstance Build(string targetFramework, string runtimeIdentifier, string graphicsApi, string hostApis)
        {
            var path = Path.Combine(directory, "Game.csproj");
            File.WriteAllText(path, $"""
                <Project>
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    <RuntimeIdentifier>{runtimeIdentifier}</RuntimeIdentifier>
                    <ProjectAssetsFile>{Path.Combine(directory, "project.assets.json")}</ProjectAssetsFile>
                    <NuGetPackageRoot>{Path.Combine(directory, "packages")}</NuGetPackageRoot>
                    <StrideGraphicsApi>{graphicsApi}</StrideGraphicsApi>
                    <StrideMultiGraphicsApiHost>{(hostApis != "" ? "true" : "")}</StrideMultiGraphicsApiHost>
                    <StrideMultiGraphicsApiHostApis>{hostApis}</StrideMultiGraphicsApiHostApis>
                  </PropertyGroup>
                  {RepositoryFiles.BuildTasksImport}
                  <Import Project="{RepositoryFiles.Find("sources", "engine", "Stride.Graphics", "build", "Stride.GraphicsApiSpecificPackages.targets")}" />
                </Project>
                """);
            var project = new ProjectInstance(path, null, null, new ProjectCollection());
            Assert.True(project.Build("_StrideAddD3D12AgilitySDK", null));
            return project;
        }
    }
}
