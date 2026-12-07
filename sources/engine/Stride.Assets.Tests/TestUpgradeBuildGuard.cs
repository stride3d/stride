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
    /// Stride.Upgrade.targets: the build of a game warns about the upgrade steps that didn't run, a pack fails on them, and the
    /// checks of a project's real condition are errors.
    /// </summary>
    public sealed class TestUpgradeBuildGuard : IDisposable
    {
        private const string EngineReference = """<ReferencePath Include="C:\packages\stride.engine\Stride.Engine.dll" NuGetPackageId="Stride.Engine" NuGetPackageVersion="4.5.9" />""";

        private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-upgrade-guard-{Guid.NewGuid():N}");

        public TestUpgradeBuildGuard()
        {
            Stride.Core.Assets.PackageSessionPublicHelper.FindAndSetMSBuildVersion();
            Directory.CreateDirectory(directory);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }

        [Fact]
        public void ARecordBehindWarnsAboutEachStepNotRun()
        {
            var logger = Build("_StrideCheckUpgradeRecord", $"""
                <StrideUpgradeRecord Include="Stride" Version="4.5.4" />
                <PackageReference Include="Stride.Engine" Version="4.5.9" />
                {EngineReference}
                """);

            var codes = logger.Warnings.Select(x => x.Code).ToList();
            Assert.Contains("Stride-4.5.5-P1", codes);
            Assert.Contains("Stride-4.5.9-P1", codes);
            Assert.DoesNotContain("Stride-4.5.4-C1", codes);
            var macOS = logger.Warnings.Single(x => x.Code == "Stride-4.5.5-P1");
            Assert.Equal("https://doc.stride3d.net/en/upgrade/4.5.html#stride-4.5.5-p1", macOS.HelpLink);
            Assert.Equal("MyGame references Stride 4.5.9, but its Stride upgrade record (StrideUpgradeRecord) says 4.5.4, so this upgrade step didn't run: Change the `osx-x64` runtime of macOS projects to `osx-arm64`. Run the upgrade (Game Studio, or 'stride upgrade'), or do the step by hand and set the Version of its StrideUpgradeRecord to the version it references.", macOS.Message);
            Assert.Empty(logger.Errors);
        }

        [Fact]
        public void TheSuffixOfTheRecordIsIgnored()
        {
            var codes = Build("_StrideCheckUpgradeRecord", $"""
                <StrideUpgradeRecord Include="Stride" Version="4.5.5-beta" />
                {EngineReference}
                """).Warnings.Select(x => x.Code).ToList();

            Assert.DoesNotContain("Stride-4.5.5-P1", codes);
            Assert.Contains("Stride-4.5.7-P1", codes);
        }

        [Fact]
        public void ACurrentRecordIsQuiet()
        {
            var logger = Build("_StrideCheckUpgradeRecord", $"""
                <StrideUpgradeRecord Include="Stride" Version="1000.0.0" />
                <PackageReference Include="Stride.Engine" Version="4.5.9" />
                {EngineReference}
                """);

            Assert.Empty(logger.Warnings);
        }

        [Fact]
        public void TheStepsKeptUnfinishedWarn()
        {
            var logger = Build("_StrideCheckUpgradeRecord", $"""
                <StrideUpgradeRecord Include="Stride" Version="1000.0.0" Unfinished="Stride-4.5.0-P2;Stride-4.5.0-C3;Put the files back as they were;Stride-0.1.0-P1" />
                {EngineReference}
                """);

            var plugins = logger.Warnings.Single(x => x.Code == "Stride-4.5.0-P2");
            Assert.Equal("https://doc.stride3d.net/en/upgrade/4.5.html#stride-4.5.0-p2", plugins.HelpLink);
            Assert.Equal("MyGame kept its upgrade to Stride 1000.0.0 unfinished, and this step is still to do by hand: Add the plugin packages whose assets the project has. Once done, mark the upgrade as finished (Game Studio, or 'stride upgrade --mark-finished').", plugins.Message);
            Assert.Contains(logger.Warnings, x => x.Code == "Stride-4.5.0-C3");
            Assert.Contains(logger.Warnings, x => x.Code == "Stride-0.1.0-P1" && string.IsNullOrEmpty(x.HelpLink));
            Assert.Contains(logger.Warnings, x => string.IsNullOrEmpty(x.Code) && x.Message.Contains("this is still to do by hand: Put the files back as they were."));
            Assert.Equal(4, logger.Warnings.Count);
        }

        [Fact]
        public void NoRecordIsQuiet()
        {
            var logger = Build("_StrideCheckUpgradeRecord", $"""
                <PackageReference Include="Stride.Engine" Version="4.5.9" />
                {EngineReference}
                """);

            Assert.Empty(logger.Warnings);
        }

        [Fact]
        public void TheCheckCanBeTurnedOff()
        {
            var logger = Build("_StrideCheckUpgradeRecord", $"""
                <StrideUpgradeRecord Include="Stride" Version="4.5.4" Unfinished="Stride-4.5.0-P2" />
                {EngineReference}
                """, new() { ["StrideUpgradeCheck"] = "false" });

            Assert.Empty(logger.Warnings);
        }

        [Fact]
        public void APackFailsOnTheStepsNotRun()
        {
            var behind = Build("_StrideCheckUpgradeRecordForPack", $"""
                <StrideUpgradeRecord Include="Stride" Version="4.5.4" />
                {EngineReference}
                """);
            var unfinished = Build("_StrideCheckUpgradeRecordForPack", $"""
                <StrideUpgradeRecord Include="Stride" Version="1000.0.0" Unfinished="Stride-4.5.0-P2" />
                {EngineReference}
                """);
            var noRecord = Build("_StrideCheckUpgradeRecordForPack", $"""
                <PackageReference Include="Stride.Engine" Version="4.5.9" />
                {EngineReference}
                """);

            Assert.False(behind.Result);
            Assert.Contains(behind.Errors, x => x.Code == "Stride-4.5.5-P1");
            Assert.False(unfinished.Result);
            Assert.Equal("Stride-4.5.0-P2", Assert.Single(unfinished.Errors).Code);
            Assert.True(noRecord.Result);
            Assert.Empty(noRecord.Errors);
        }

        [Theory]
        [InlineData("osx-x64", null, true)]
        [InlineData(null, "osx-arm64;osx-x64", true)]
        [InlineData("osx-arm64", null, false)]
        public void AMacOSProjectForOsxX64IsAnError(string runtimeIdentifier, string runtimeIdentifiers, bool fails)
        {
            var properties = new Dictionary<string, string> { ["StridePlatform"] = "macOS", ["StrideUpgradeCheck"] = "false" };
            if (runtimeIdentifier is not null)
                properties["RuntimeIdentifier"] = runtimeIdentifier;
            if (runtimeIdentifiers is not null)
                properties["RuntimeIdentifiers"] = runtimeIdentifiers;

            var logger = Build("_StrideCheckMacOSRuntime", "", properties);

            Assert.Equal(!fails, logger.Result);
            if (fails)
            {
                var error = Assert.Single(logger.Errors);
                Assert.Equal("Stride-4.5.5-P1", error.Code);
                Assert.Equal("https://doc.stride3d.net/en/upgrade/4.5.html#stride-4.5.5-p1", error.HelpLink);
                Assert.StartsWith("MyGame builds for osx-x64, but Stride's native libraries are osx-arm64 only", error.Message);
            }
        }

        [Fact]
        public void TheAssemblyIsStampedWithTheRecord()
        {
            var project = Evaluate("""<StrideUpgradeRecord Include="Stride" Version="4.5.8-beta" />""");

            Assert.True(project.Build(["_StrideStampUpgradeRecord"], [new BuildLogger()]));
            var attribute = Assert.Single(project.GetItems("AssemblyAttribute"));
            Assert.Equal("System.Reflection.AssemblyMetadataAttribute", attribute.EvaluatedInclude);
            Assert.Equal("Stride.UpgradedTo", attribute.GetMetadataValue("_Parameter1"));
            Assert.Equal("4.5.8-beta", attribute.GetMetadataValue("_Parameter2"));
        }

        private BuildLogger Build(string target, string items, Dictionary<string, string> properties = null)
        {
            var logger = new BuildLogger();
            logger.Result = Evaluate(items, properties).Build([target], [logger]);
            return logger;
        }

        private ProjectInstance Evaluate(string items, Dictionary<string, string> properties = null)
        {
            var path = Path.Combine(directory, "MyGame.csproj");
            var propertyElements = string.Join(Environment.NewLine, (properties ?? []).Select(x => $"<{x.Key}>{x.Value}</{x.Key}>"));
            File.WriteAllText(path, $"""
                <Project>
                  <PropertyGroup>
                    {propertyElements}
                  </PropertyGroup>
                  <ItemGroup>
                    {items}
                  </ItemGroup>
                  <Import Project="{Path.Combine(CheckoutRoot(), "sources", "engine", "Stride.Engine", "buildTransitive", "Stride.Upgrade.targets")}" />
                </Project>
                """);

            return new ProjectInstance(path, null, null, new ProjectCollection());
        }

        private sealed record Diagnostic(string Code, string HelpLink, string Message);

        private sealed class BuildLogger : ILogger
        {
            public bool Result { get; set; }

            public List<Diagnostic> Warnings { get; } = [];

            public List<Diagnostic> Errors { get; } = [];

            public LoggerVerbosity Verbosity { get; set; }

            public string Parameters { get; set; }

            public void Initialize(IEventSource eventSource)
            {
                eventSource.WarningRaised += (_, e) => Warnings.Add(new(e.Code, e.HelpLink, e.Message));
                eventSource.ErrorRaised += (_, e) => Errors.Add(new(e.Code, e.HelpLink, e.Message));
            }

            public void Shutdown()
            {
            }
        }

        private static string CheckoutRoot()
        {
            for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "sources", "engine", "Stride.Engine", "buildTransitive", "Stride.Upgrade.targets")))
                    return current.FullName;
            }
            throw new InvalidOperationException($"Could not find Stride.Upgrade.targets above {AppContext.BaseDirectory}.");
        }
    }
}
