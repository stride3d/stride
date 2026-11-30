// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// Stride.Core.Platform.targets, through Stride.Core.targets: the platform of a project that references Stride's packages,
    /// and the graphics API Stride.Graphics.targets gives it.
    /// </summary>
    public sealed class TestStrideCorePlatformTargets : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-core-platform-{Guid.NewGuid():N}");

        public TestStrideCorePlatformTargets()
        {
            Stride.Core.Assets.PackageSessionPublicHelper.FindAndSetMSBuildVersion();
            Directory.CreateDirectory(directory);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Fact]
        public void ProjectWithoutPlatformIsPortable()
        {
            // A plain library (net10.0, no runtime identifier) runs on every desktop OS
            var project = Evaluate(new() { ["TargetFramework"] = "net10.0" });

            Assert.Equal("", project.GetPropertyValue("StridePlatform"));
            Assert.Equal("true", project.GetPropertyValue("StridePlatformPortable"));
        }

        [Theory]
        [InlineData("win-x64", "Windows")]
        [InlineData("linux-x64", "Linux")]
        [InlineData("osx-arm64", "macOS")]
        public void RuntimeIdentifierGivesThePlatform(string runtimeIdentifier, string expected)
        {
            var project = Evaluate(new() { ["TargetFramework"] = "net10.0", ["RuntimeIdentifier"] = runtimeIdentifier });

            Assert.Equal(expected, project.GetPropertyValue("StridePlatform"));
            Assert.Equal("", project.GetPropertyValue("StridePlatformPortable"));
        }

        [Theory]
        [InlineData("net10.0-windows", "Windows")]
        [InlineData("net10.0-windows10.0.19041.0", "Windows")]
        [InlineData("net10.0-android", "Android")]
        [InlineData("net10.0-ios", "iOS")]
        [InlineData("net10.0-macos", "macOS")]
        public void FrameworkGivesThePlatform(string targetFramework, string expected)
        {
            Assert.Equal(expected, Evaluate(new() { ["TargetFramework"] = targetFramework }).GetPropertyValue("StridePlatform"));
        }

        [Fact]
        public void ProjectPlatformWinsOverRuntimeIdentifier()
        {
            var project = Evaluate(new() { ["TargetFramework"] = "net10.0", ["StridePlatform"] = "Linux", ["RuntimeIdentifier"] = "win-x64" });

            Assert.Equal("Linux", project.GetPropertyValue("StridePlatform"));
        }

        [Theory]
        [InlineData("Windows", "Android", true)]
        [InlineData("Android", "Android", false)]
        public void FrameworkWinsOverProjectPlatform(string stridePlatform, string expected, bool warns)
        {
            var project = Evaluate(new() { ["TargetFramework"] = "net10.0-android", ["StridePlatform"] = stridePlatform });
            var logger = new BuildLogger();

            Assert.True(project.Build(["_StrideCheckPlatform"], [logger]));
            Assert.Equal(expected, project.GetPropertyValue("StridePlatform"));
            Assert.Equal(warns, logger.Warnings.Any(x => x.Contains("StridePlatform is Windows")));
        }

        [Theory]
        [InlineData("Exe", null, "names no platform:")]
        [InlineData("WinExe", "Direct3D11", "its StrideGraphicsApi is Direct3D11")]
        [InlineData("Exe", "Vulkan", null)]
        [InlineData("Library", null, null)]
        public void PortableExecutableMustAskForVulkan(string outputType, string graphicsApi, string error)
        {
            var properties = new Dictionary<string, string> { ["TargetFramework"] = "net10.0", ["OutputType"] = outputType };
            if (graphicsApi is not null)
                properties["StrideGraphicsApi"] = graphicsApi;
            var project = Evaluate(properties, withGraphics: true);
            var logger = new BuildLogger();

            Assert.Equal(error is null, project.Build(["_StrideCheckPortableGraphicsApi"], [logger]));
            Assert.Equal(error is null ? 0 : 1, logger.Errors.Count);
            if (error is not null)
                Assert.Contains(error, logger.Errors[0]);
            Assert.Equal(graphicsApi ?? "Vulkan", project.GetPropertyValue("StrideGraphicsApi"));
        }

        [Fact]
        public void ExecutableWithPlatformTakesItsDefaultGraphicsApi()
        {
            var project = Evaluate(new() { ["TargetFramework"] = "net10.0", ["OutputType"] = "Exe", ["StridePlatform"] = "Windows" }, withGraphics: true);

            Assert.True(project.Build(["_StrideCheckPortableGraphicsApi"], [new BuildLogger()]));
            Assert.Equal("Direct3D11", project.GetPropertyValue("StrideGraphicsApi"));
        }

        [Fact]
        public void HostPlatformIsTheMachineThatBuilds()
        {
            var expected = OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Windows";

            Assert.Equal(expected, Evaluate(new() { ["TargetFramework"] = "net10.0-android" }).GetPropertyValue("StrideHostPlatform"));
        }

        private ProjectInstance Evaluate(Dictionary<string, string> properties, bool withGraphics = false)
        {
            var root = CheckoutRoot();
            var path = Path.Combine(directory, "MyLibrary.csproj");
            var propertyElements = string.Join(Environment.NewLine, properties.Select(x => $"<{x.Key}>{x.Value}</{x.Key}>"));
            var graphicsImport = withGraphics
                ? $"""<Import Project="{Path.Combine(root, "sources", "engine", "Stride.Graphics", "build", "Stride.Graphics.targets")}" />"""
                : "";
            File.WriteAllText(path, $"""
                <Project>
                  <PropertyGroup>
                    <StrideRoot>{root}{Path.DirectorySeparatorChar}</StrideRoot>
                    {propertyElements}
                  </PropertyGroup>
                  <Import Project="{Path.Combine(root, "sources", "core", "Stride.Core", "build", "Stride.Core.targets")}" />
                  {graphicsImport}
                </Project>
                """);

            return new ProjectInstance(path, null, null, new ProjectCollection());
        }

        private sealed class BuildLogger : ILogger
        {
            public List<string> Warnings { get; } = [];

            public List<string> Errors { get; } = [];

            public LoggerVerbosity Verbosity { get; set; }

            public string Parameters { get; set; }

            public void Initialize(IEventSource eventSource)
            {
                eventSource.WarningRaised += (_, e) => Warnings.Add(e.Message);
                eventSource.ErrorRaised += (_, e) => Errors.Add(e.Message);
            }

            public void Shutdown()
            {
            }
        }

        private static string CheckoutRoot()
        {
            for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "sources", "core", "Stride.Core", "build", "Stride.Core.targets")))
                    return current.FullName;
            }
            throw new InvalidOperationException($"Could not find Stride.Core.targets above {AppContext.BaseDirectory}.");
        }
    }
}
