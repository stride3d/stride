// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Stride.AssetCompiler;
using Stride.Assets.Effect;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.Serialization;

namespace Stride.Core.Assets.Tests.Compilers;

public class TestAssetBuildTracker
{
    private const int CommandCount = 40;
    private static readonly TimeSpan CommandTime = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void AnAssetOfManyShortCommandsIsTimedAsAWhole()
    {
        // An effect log compiles each permutation in a command of its own: none is long, but the asset is
        var package = new Package();
        var asset = new AssetItem("Effects", new EffectLogAsset(), package);
        var buildSteps = new AssetBuildStep(asset);
        for (var i = 0; i < CommandCount; i++)
            buildSteps.Add(new CommandBuildStep(new WaitCommand(i)));

        var logger = new LoggerResult();
        var display = new RecordingDisplay();
        var tracker = new AssetBuildTracker(logger, display);
        tracker.Register(asset, buildSteps);

        var builder = new Builder(logger, Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), "") { ThreadCount = 4 };
        builder.Root.Add(buildSteps);
        tracker.Start(builder);
        var buildTime = Stopwatch.StartNew();
        BuildResultCode result;
        try
        {
            result = builder.Run(Builder.Mode.Build, false);
        }
        finally
        {
            tracker.Stop(builder);
        }
        buildTime.Stop();
        Assert.Equal(BuildResultCode.Successful, result);

        // The progress names the asset for longer than any of its commands runs
        var longest = display.Progresses.Where(x => x.LongestRunning == "Effects").Select(x => x.LongestRunningTime).DefaultIfEmpty().Max();
        Assert.True(longest >= 3 * CommandTime, $"The asset ran for {longest} at most in the progress, in a build of {buildTime.Elapsed}");

        // Its time in the slowest assets is the time it ran, not the sum of its commands, which run in parallel
        tracker.LogSummary(result, TimeSpan.FromSeconds(31));
        var messages = logger.Messages.Select(x => x.Text).ToList();
        Assert.Contains($"Assets: 1 compiled; {CommandCount} effects compiled (31.0s)", messages);
        var slowest = Assert.Single(messages, x => x.StartsWith("Slowest: ", StringComparison.Ordinal));
        var match = Regex.Match(slowest, @"^Slowest: Effects (\d+\.\d)s$");
        Assert.True(match.Success, slowest);
        var assetTime = TimeSpan.FromSeconds(double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.True(assetTime <= buildTime.Elapsed, $"{slowest}, in a build of {buildTime.Elapsed}");
    }

    private sealed class WaitCommand(int id) : Command
    {
        public override string Title => ToString();

        public override string ToString() => $"Wait {id}";

        // Keeps its thread, as a compile does: the builder runs as many of them at once as it has threads
        protected override Task<ResultStatus> DoCommandOverride(ICommandContext commandContext)
        {
            Thread.Sleep(CommandTime);
            return Task.FromResult(ResultStatus.Successful);
        }

        protected override void ComputeParameterHash(BinarySerializationWriter writer)
        {
            base.ComputeParameterHash(writer);
            writer.Write(id);
        }
    }

    private sealed class RecordingDisplay : IAssetBuildProgressDisplay
    {
        public ConcurrentQueue<AssetBuildProgress> Progresses { get; } = new();

        public TimeSpan ProgressInterval => TimeSpan.FromMilliseconds(10);

        public void ShowPhase(AssetBuildPhase phase)
        {
        }

        public void ShowProgress(AssetBuildProgress progress) => Progresses.Enqueue(progress);
    }
}
