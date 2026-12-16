// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Xunit;

namespace Stride.Packaging.Tests;

/// <summary>
/// Smoke-tests the packed Stride packages as a real external consumer: generate a sample,
/// pin Stride.* to the locally-built bin/packages feed via a strict nuget.config, then
/// <c>dotnet build</c> it as a subprocess. Catches what editor screenshot tests can't —
/// the <c>dotnet build</c> CLI path (vs Stride's in-process VSProjectHelper), and packaging
/// integrity: a package missing from the pack or a broken nuspec fails restore here.
/// </summary>
public class NuGetConsumerTests
{
    private readonly ITestOutputHelper output;
    public NuGetConsumerTests(ITestOutputHelper output) => this.output = output;

    /// <summary>
    /// CustomEffect sample — smallest TemplateSample whose asset build runs the full
    /// SDSL → SPIR-V → SPIRV-Cross → HLSL → FXC shader pipeline, so the consumer build
    /// exercises real shader compilation, not just a C# project build.
    /// </summary>
    [Fact]
    public void BuildCustomEffectAsExternalConsumer()
    {
        var templateGuid = new Guid("16476A4C-C131-4F48-865A-288EC7D5445F");
        var sampleName = "ConsumerBuild_CustomEffect";
        TestEnvironment.EnsureSharedPackages();
        var slnPath = TestEnvironment.GenerateSample(templateGuid, sampleName);
        try
        {
            var sampleDir = Path.GetDirectoryName(slnPath)!;

            // Build the host-platform executable project directly: it triggers asset compilation
            // and references .Game.
            var platformSuffix = TestEnvironment.HostPlatform == "linux" ? "Linux"
                               : TestEnvironment.HostPlatform == "macos" ? "macOS"
                               : "Windows";
            var exeProject = Path.Combine(sampleDir, $"{sampleName}.{platformSuffix}", $"{sampleName}.{platformSuffix}.csproj");
            if (!File.Exists(exeProject))
                throw new FileNotFoundException($"Generated executable project not found: {exeProject}");

            NuGetConsumerFeed.WriteStrictNuGetConfig(sampleDir);

            var result = ConsumerBuild.Run(exeProject, sampleDir, output, timeoutMin: 10);
            Assert.True(result.ExitCode == 0, $"Consumer build of {sampleName} exited with {result.ExitCode}");

            // The game gets only the native libraries of its OS (_StrideTrimRuntimeAssets). The trim filters NuGet's
            // RuntimeTargetsCopyLocalItems, so a .NET SDK that renames them shows here as extra folders.
            var runtimes = Path.Combine(sampleDir, "Bin", platformSuffix, "Debug", "runtimes");
            Assert.True(Directory.Exists(runtimes), $"The game output has no runtimes folder: {runtimes}");
            string[] keptPrefixes = platformSuffix switch
            {
                "Windows" => ["win"],
                "Linux" => ["linux", "unix"],
                _ => ["osx", "unix"],
            };
            var otherPlatforms = Directory.GetDirectories(runtimes).Select(dir => Path.GetFileName(dir))
                .Where(rid => !keptPrefixes.Any(prefix => rid.StartsWith(prefix, StringComparison.Ordinal)))
                .ToList();
            Assert.True(otherPlatforms.Count == 0, $"The {platformSuffix} game output has the native libraries of other platforms: {string.Join(", ", otherPlatforms)}");
        }
        finally
        {
            TestEnvironment.DeleteCaseDirectory(TestEnvironment.CaseDirectory(slnPath), output);
        }
    }

    /// <summary>
    /// A net10.0 game that names no platform and no runtime identifier, and asks for Vulkan, is portable: it gets the
    /// native libraries of every desktop OS and the Vulkan engine, and its content compiles and loads. The game is a copy
    /// of the Consumer fixture without its plugin (a scene of its own and a package reference).
    /// </summary>
    [Fact]
    public void BuildPortableConsumer()
    {
        TestEnvironment.EnsureSharedPackages();
        var version = TestEnvironment.ResolveStrideVersion();
        var caseDir = Path.Combine(TestEnvironment.CasesRoot, $"portable-consumer-{Guid.NewGuid():N}");
        try
        {
            TestEnvironment.CopyDirectory(Path.Combine(TestEnvironment.FixturesDir(), "Consumer"), caseDir);
            File.WriteAllText(Path.Combine(caseDir, "Consumer.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <RootNamespace>Consumer</RootNamespace>
                    <Nullable>enable</Nullable>
                    <StrideContainsAssetTypes>false</StrideContainsAssetTypes>
                    <StrideGraphicsApi>Vulkan</StrideGraphicsApi>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="Consumer.Game\Consumer.Game.csproj" />
                    <Compile Remove="Consumer.Game\**" />
                  </ItemGroup>
                </Project>
                """);
            var gameDir = Path.Combine(caseDir, "Consumer.Game");
            File.WriteAllText(Path.Combine(gameDir, "Consumer.Game.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <RootNamespace>Consumer</RootNamespace>
                    <Nullable>enable</Nullable>
                    <StrideContainsAssetTypes>false</StrideContainsAssetTypes>
                  </PropertyGroup>
                  <ItemGroup>
                    <StrideAssetNamespaceUsing Include="Consumer" />
                  </ItemGroup>
                  <ItemGroup>
                    <PackageReference Include="Stride.Engine" Version="$(StrideEngineVersion)" />
                    <PackageReference Include="Stride.UI" Version="$(StrideEngineVersion)" />
                    <PackageReference Include="Stride.AssetCompiler" Version="$(StrideEngineVersion)" IncludeAssets="build;buildTransitive" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(gameDir, "Consumer.Game.sdpkg"), """
                !Package
                SerializedVersion: {Assets: 3.1.0.0}
                Meta:
                    Name: Consumer
                    Version: 1.0.0
                    Authors: []
                    Owners: []
                    Dependencies: null
                AssetFolders:
                    -   Path: !dir Assets
                RootAssets:
                    - a69b780a-731e-4601-820c-518a13624311:Page
                """);
            File.Delete(Path.Combine(gameDir, "Assets", "MainScene.sdscene"));
            NuGetConsumerFeed.WriteStrictNuGetConfig(caseDir);

            var result = ConsumerBuild.Run(Path.Combine(caseDir, "Consumer.csproj"), caseDir, output, timeoutMin: 10, $"-p:StrideEngineVersion={version}");
            Assert.True(result.ExitCode == 0, $"Portable consumer build exited with {result.ExitCode}");

            var binDir = Path.Combine(caseDir, "bin", "Debug", "net10.0");
            var runtimes = Directory.GetDirectories(Path.Combine(binDir, "runtimes")).Select(dir => Path.GetFileName(dir)!).ToList();
            string[] desktopPrefixes = ["win", "linux", "osx", "unix"];
            Assert.All(new[] { "win", "linux", "osx" }, prefix => Assert.Contains(runtimes, rid => rid.StartsWith(prefix, StringComparison.Ordinal)));
            var otherPlatforms = runtimes.Where(rid => !desktopPrefixes.Any(prefix => rid.StartsWith(prefix, StringComparison.Ordinal))).ToList();
            Assert.True(otherPlatforms.Count == 0, $"The portable game output has the native libraries of non-desktop platforms: {string.Join(", ", otherPlatforms)}");

            // The engine is the Vulkan one. A Windows build packs the APIs of StrideGraphicsApis only: without Vulkan, the
            // game falls back to another API's Stride.Graphics.dll, and only its Vulkan interop tells.
            Assert.Contains("Vortice.Vulkan.dll", File.ReadAllText(Path.Combine(binDir, "Consumer.deps.json")));
            using (var graphicsPackage = ZipFile.OpenRead(Path.Combine(TestEnvironment.BinPackages(), $"Stride.Graphics.{version}.nupkg")))
            {
                if (graphicsPackage.GetEntry("lib/net10.0/Vulkan/Stride.Graphics.dll") is { } vulkanGraphics)
                {
                    using var packed = new MemoryStream();
                    using (var stream = vulkanGraphics.Open())
                        stream.CopyTo(packed);
                    Assert.True(packed.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(binDir, "Stride.Graphics.dll"))),
                        "The Stride.Graphics.dll of the portable game is not the Vulkan one of the package.");
                }
                else
                {
                    output.WriteLine("The packages hold no Vulkan build of Stride.Graphics (StrideGraphicsApis): its copy in the game is not checked.");
                }
            }

            var run = Dotnet.Exec(["exec", Path.Combine(binDir, "Consumer.dll"), "/Consumer/Page", "Page"], binDir, output, timeoutMin: 2);
            Assert.True(run.ExitCode == 0, $"Portable consumer runtime content check failed (exit {run.ExitCode}).");
            Assert.Contains("CONTENT OK Page", run.Output);
        }
        finally
        {
            TestEnvironment.DeleteCaseDirectory(caseDir, output);
        }
    }

    /// <summary>
    /// A rebuild of the same project with another graphics API must list that API's packages in the deps.json,
    /// not keep the one of the previous build: the API is not an input of the restore.
    /// </summary>
    [Fact]
    public void RebuildWithAnotherGraphicsApiRegeneratesDepsFile()
    {
        TestEnvironment.EnsureSharedPackages();
        var caseDir = Path.Combine(TestEnvironment.CasesRoot, $"graphics-api-deps-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(caseDir);
            File.WriteAllText(Path.Combine(caseDir, "Consumer.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <StridePlatform Condition="$([MSBuild]::IsOSPlatform('Windows'))">Windows</StridePlatform>
                    <StridePlatform Condition="$([MSBuild]::IsOSPlatform('Linux'))">Linux</StridePlatform>
                    <StridePlatform Condition="$([MSBuild]::IsOSPlatform('OSX'))">macOS</StridePlatform>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Stride.Graphics" Version="$(StrideEngineVersion)" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(caseDir, "Program.cs"), "System.Console.WriteLine();");
            NuGetConsumerFeed.WriteStrictNuGetConfig(caseDir);

            var version = TestEnvironment.ResolveStrideVersion();
            var project = Path.Combine(caseDir, "Consumer.csproj");
            var depsFile = Path.Combine(caseDir, "bin", "Debug", "net10.0", "Consumer.deps.json");

            string Build(string api)
            {
                var result = ConsumerBuild.Run(project, caseDir, output, timeoutMin: 10,
                    $"-p:StrideGraphicsApi={api}", $"-p:StrideEngineVersion={version}");
                Assert.True(result.ExitCode == 0, $"Consumer build with {api} exited with {result.ExitCode}");
                return File.ReadAllText(depsFile);
            }

            var direct3D11 = Build("Direct3D11");
            Assert.Contains("Silk.NET.Direct3D.Compilers.dll", direct3D11);
            Assert.DoesNotContain("Vortice.Vulkan.dll", direct3D11);

            var vulkan = Build("Vulkan");
            Assert.Contains("Vortice.Vulkan.dll", vulkan);
            Assert.DoesNotContain("Silk.NET.Direct3D.Compilers.dll", vulkan);
        }
        finally
        {
            TestEnvironment.DeleteCaseDirectory(caseDir, output);
        }
    }

    /// <summary>
    /// A Direct3D11 executable keeps the interop package of another API when its game library asks for it, as in the
    /// layout of the game templates, and still drops the ones only Stride asks for.
    /// </summary>
    [Fact]
    public void GameLibraryRequestKeepsInteropPackage()
    {
        TestEnvironment.EnsureSharedPackages();
        var caseDir = Path.Combine(TestEnvironment.CasesRoot, $"graphics-api-library-request-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(caseDir, "Game"));
            File.WriteAllText(Path.Combine(caseDir, "Game", "Game.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Stride.Graphics" Version="$(StrideEngineVersion)" />
                    <PackageReference Include="Vortice.Vulkan" Version="$(VorticeVulkanVersion)" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(caseDir, "Consumer.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <StridePlatform Condition="$([MSBuild]::IsOSPlatform('Windows'))">Windows</StridePlatform>
                    <StridePlatform Condition="$([MSBuild]::IsOSPlatform('Linux'))">Linux</StridePlatform>
                    <StridePlatform Condition="$([MSBuild]::IsOSPlatform('OSX'))">macOS</StridePlatform>
                    <DefaultItemExcludes>$(DefaultItemExcludes);Game/**</DefaultItemExcludes>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="Game/Game.csproj" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(caseDir, "Program.cs"), "System.Console.WriteLine();");
            NuGetConsumerFeed.WriteStrictNuGetConfig(caseDir);

            var result = ConsumerBuild.Run(Path.Combine(caseDir, "Consumer.csproj"), caseDir, output, timeoutMin: 10,
                "-p:StrideGraphicsApi=Direct3D11", $"-p:StrideEngineVersion={TestEnvironment.ResolveStrideVersion()}",
                $"-p:VorticeVulkanVersion={TestEnvironment.PinnedPackageVersion("Vortice.Vulkan")}");
            Assert.True(result.ExitCode == 0, $"Consumer build exited with {result.ExitCode}");

            var depsFile = File.ReadAllText(Path.Combine(caseDir, "bin", "Debug", "net10.0", "Consumer.deps.json"));
            Assert.Contains("Vortice.Vulkan.dll", depsFile);
            Assert.DoesNotContain("Silk.NET.Direct3D12.dll", depsFile);
        }
        finally
        {
            TestEnvironment.DeleteCaseDirectory(caseDir, output);
        }
    }
}
