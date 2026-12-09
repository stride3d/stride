// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Tests.Helpers;
using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Tests;

/// <summary>
/// The progress of the asset compiler reaches the editor: StrideExecWithLogLevels (Stride.Build.Tasks) turns its <c>progress: </c> lines
/// into events, and the logger of <see cref="VSProjectHelper.CompileProjectAssemblyAsync"/> passes them on, out of the log.
/// </summary>
public class TestGameBuildProgress : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"stride-build-progress-test-{Guid.NewGuid():N}");

    public TestGameBuildProgress()
    {
        Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    // Keeps what it receives, on the thread of the logger
    private sealed class Recorder : IProgress<GameBuildProgress>
    {
        public List<GameBuildProgress> Values { get; } = [];

        public void Report(GameBuildProgress value)
        {
            lock (Values)
                Values.Add(value);
        }
    }

    [Fact]
    public async Task TheProgressOfTheAssetCompilerReachesTheEditorAndStaysOutOfTheLog()
    {
        // The lines an asset compiler writes under the task
        var path = Path.Combine(directory, "Game.csproj");
        File.WriteAllText(path, $"""
            <Project>
              {RepositoryFiles.BuildTasksImport}
              <UsingTask TaskName="StrideExecWithLogLevels" AssemblyFile="$(StrideBuildTasksAssembly)" />
              <PropertyGroup>
                <TargetPath>$(MSBuildProjectDirectory)/Game.dll</TargetPath>
              </PropertyGroup>
              <Target Name="Build">
                <StrideExecWithLogLevels Command="echo progress: loading" />
                <StrideExecWithLogLevels Command="echo progress: assets 3 10 Textures/Wood" />
                <StrideExecWithLogLevels Command="echo verbose: a detail" />
                <StrideExecWithLogLevels Command="echo progress: done" />
              </Target>
            </Project>
            """);
        var logger = new LoggerResult();
        logger.ActivateLog(LogMessageType.Debug);
        var progress = new Recorder();

        var build = VSProjectHelper.CompileProjectAssemblyAsync(path, logger, progress: progress);
        Assert.NotNull(build);
        var result = await build.BuildTask;

        Assert.True(result.OverallResult == Microsoft.Build.Execution.BuildResultCode.Success, string.Join(Environment.NewLine, logger.Messages));
        lock (progress.Values)
        {
            Assert.Equal(
            [
                new GameBuildProgress("Game", GameBuildPhase.Project),
                new GameBuildProgress("Game", GameBuildPhase.LoadingAssets),
                new GameBuildProgress("Game", GameBuildPhase.Assets, 3, 10, "Textures/Wood"),
                new GameBuildProgress("Game", GameBuildPhase.AssetsDone),
            ], progress.Values);
        }
        // The command lines of the tasks show in the log, their progress doesn't
        Assert.DoesNotContain(logger.Messages, x => x.Text.Contains("Asset compiler progress", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, x => x.Type == LogMessageType.Verbose && x.Text == "a detail");
    }
}
