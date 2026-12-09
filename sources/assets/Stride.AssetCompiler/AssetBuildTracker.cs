// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Stride.Assets.Effect;
using Stride.Core.Assets;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;

namespace Stride.AssetCompiler
{
    /// <summary>
    /// Shows the progress of an asset build while it runs.
    /// </summary>
    internal interface IAssetBuildProgressDisplay
    {
        /// <summary>
        /// The time between two progresses.
        /// </summary>
        TimeSpan ProgressInterval { get; }

        /// <summary>
        /// Shows the phase of the build, before or after the assets compile.
        /// </summary>
        void ShowPhase(AssetBuildPhase phase);

        void ShowProgress(AssetBuildProgress progress);
    }

    /// <summary>
    /// The phases of an asset build, as the MSBuild task passes them to Game Studio (<c>progress: &lt;phase&gt;</c>).
    /// </summary>
    internal enum AssetBuildPhase
    {
        Loading,
        Assets,
        Bundles,
        Done,
    }

    /// <summary>
    /// Where an asset build is, counted in assets.
    /// </summary>
    internal readonly record struct AssetBuildProgress(int Done, int Total, int Compiled, int Failed, TimeSpan Elapsed, string LongestRunning, TimeSpan LongestRunningTime)
    {
        // An asset that runs for a shorter time isn't worth naming
        private static readonly TimeSpan LongestRunningThreshold = TimeSpan.FromSeconds(5);

        public override string ToString()
        {
            var text = $"Assets: {Done} of {Total} done ({Compiled} compiled{(Failed > 0 ? $", {Failed} failed" : null)}), {BuildDuration.Format(Elapsed)}";
            if (LongestRunning != null && LongestRunningTime >= LongestRunningThreshold)
                text += $"; running the longest: {LongestRunning} ({BuildDuration.Format(LongestRunningTime)})";
            return text;
        }
    }

    /// <summary>
    /// Follows the build of each asset through the commands of its build steps: logs when an asset is done, shows the progress of the
    /// build, and sums it up at the end.
    /// </summary>
    internal sealed class AssetBuildTracker
    {
        // A build shorter than this doesn't list its slowest assets
        private static readonly TimeSpan SlowestThreshold = TimeSpan.FromSeconds(30);
        private const int SlowestCount = 5;

        private enum AssetResult
        {
            UpToDate,
            Compiled,
            Failed,
            Skipped,
            Cancelled,
        }

        private sealed class AssetState(AssetItem asset)
        {
            public readonly AssetItem Asset = asset;
            public readonly bool IsEffectLog = asset.Asset is EffectLogAsset;
            // The lists of build steps of the asset still running: usually one
            public int PendingLists;
            public bool Compiled;
            public bool Failed;
            public bool Skipped;
            public bool Cancelled;
            // When its first command started: an asset runs from then until it is done, also between its commands
            public long? StartTimestamp;
            public TimeSpan Time;
            public AssetResult? Result;
        }

        private readonly ILogger logger;
        private readonly IAssetBuildProgressDisplay display;
        private readonly object sync = new();
        private readonly Dictionary<AssetId, AssetState> assets = [];
        private readonly List<(AssetItem Asset, BuildStep BuildSteps)> registeredSteps = [];
        private readonly Dictionary<BuildStep, AssetState> listAssets = [];
        private readonly Dictionary<BuildStep, AssetState> commandAssets = [];
        private readonly HashSet<AssetState> runningAssets = [];
        private readonly int[] results = new int[Enum.GetValues<AssetResult>().Length];
        private int effectsCompiled;
        private Stopwatch buildClock;
        private Timer timer;

        public AssetBuildTracker(ILogger logger, IAssetBuildProgressDisplay display)
        {
            this.logger = logger;
            this.display = display;
        }

        /// <summary>
        /// Gets the number of assets of the build.
        /// </summary>
        public int AssetCount => assets.Count;

        /// <summary>
        /// Registers the build steps of an asset: <see cref="Start"/> reads them.
        /// </summary>
        public void Register(AssetItem asset, BuildStep buildSteps)
        {
            if (!assets.ContainsKey(asset.Id))
                assets.Add(asset.Id, new AssetState(asset));
            registeredSteps.Add((asset, buildSteps));
        }

        /// <summary>
        /// Follows the commands that <paramref name="builder"/> runs, and starts showing the progress.
        /// </summary>
        public void Start(Builder builder)
        {
            // Read when the build starts: the compiler of the assets adds steps after it reports them. The list of the steps of an asset
            // gives its result, also when it has no command (its preparation failed); its commands give its time.
            foreach (var (asset, buildSteps) in registeredSteps)
            {
                var state = assets[asset.Id];
                if (listAssets.TryAdd(buildSteps, state))
                    state.PendingLists++;
                foreach (var buildStep in buildSteps.EnumerateRecursively())
                {
                    buildStep.Tag = asset;
                    if (buildStep is CommandBuildStep)
                        commandAssets.TryAdd(buildStep, state);
                }
            }

            builder.StepStarted += OnStepStarted;
            builder.StepProcessed += OnStepProcessed;
            buildClock = Stopwatch.StartNew();
            if (display != null)
                timer = new Timer(_ => display.ShowProgress(GetProgress()), null, TimeSpan.Zero, display.ProgressInterval);
        }

        /// <summary>
        /// Stops following <paramref name="builder"/> and showing the progress.
        /// </summary>
        public void Stop(Builder builder)
        {
            builder.StepStarted -= OnStepStarted;
            builder.StepProcessed -= OnStepProcessed;
            if (timer != null)
            {
                // Waits for a progress that is being shown, so that nothing shows it after the summary
                using var stopped = new ManualResetEvent(false);
                timer.Dispose(stopped);
                stopped.WaitOne();
                timer = null;
            }
        }

        /// <summary>
        /// Logs what the build did with the assets, in one line, and its slowest assets when it took long.
        /// </summary>
        /// <param name="result">The result of the build.</param>
        /// <param name="totalTime">The time from the start of the compiler to the end of the build.</param>
        public void LogSummary(BuildResultCode result, TimeSpan totalTime)
        {
            var compiled = results[(int)AssetResult.Compiled];
            if (result == BuildResultCode.Cancelled)
            {
                logger.Info($"Assets: cancelled after {BuildDuration.Format(totalTime)} ({compiled} compiled)");
                return;
            }

            var failed = results[(int)AssetResult.Failed];
            var skipped = results[(int)AssetResult.Skipped];
            var counts = new List<string>();
            if (failed > 0)
                counts.Add($"{failed} failed");
            if (skipped > 0)
                counts.Add($"{skipped} skipped (a dependency failed)");
            if (compiled > 0)
                counts.Add($"{compiled} compiled");
            if (results[(int)AssetResult.UpToDate] > 0)
                counts.Add($"{results[(int)AssetResult.UpToDate]} up to date");

            var summary = "Assets: " + (counts.Count > 0 ? string.Join(", ", counts) : "none");
            if (effectsCompiled > 0)
                summary += $"; {effectsCompiled} effects compiled";
            summary += $" ({BuildDuration.Format(totalTime)})";
            if (result != BuildResultCode.Successful)
                summary += ": see the errors above";
            logger.Info(summary);

            if (totalTime >= SlowestThreshold)
            {
                var slowest = assets.Values
                    .Where(x => x.Result is AssetResult.Compiled or AssetResult.Failed && x.Time >= TimeSpan.FromSeconds(0.1))
                    .OrderByDescending(x => x.Time)
                    .Take(SlowestCount)
                    .Select(x => $"{x.Asset.Location} {BuildDuration.Format(x.Time)}")
                    .ToList();
                if (slowest.Count > 0)
                    logger.Info($"Slowest: {string.Join(", ", slowest)}");
            }
        }

        private void OnStepStarted(BuildStep buildStep)
        {
            if (buildStep is not CommandBuildStep)
                return;
            lock (sync)
            {
                if (commandAssets.TryGetValue(buildStep, out var state) && state.StartTimestamp == null)
                {
                    state.StartTimestamp = Stopwatch.GetTimestamp();
                    runningAssets.Add(state);
                }
            }
        }

        private void OnStepProcessed(BuildStep buildStep)
        {
            AssetState finished = null;
            lock (sync)
            {
                if (commandAssets.TryGetValue(buildStep, out var commandState) && buildStep.Status == ResultStatus.Successful && commandState.IsEffectLog)
                    effectsCompiled++;

                // A list ends after its steps: it gives the result of the asset
                if (listAssets.TryGetValue(buildStep, out var state))
                {
                    switch (buildStep.Status)
                    {
                        case ResultStatus.Successful:
                            state.Compiled = true;
                            break;
                        case ResultStatus.Cancelled:
                            state.Cancelled = true;
                            break;
                        // The list holds the logs of its steps: without an error, only a prerequisite failed, in another asset
                        case ResultStatus.Failed or ResultStatus.NotTriggeredPrerequisiteFailed when buildStep.Logger.HasErrors:
                            state.Failed = true;
                            break;
                        case ResultStatus.Failed or ResultStatus.NotTriggeredPrerequisiteFailed:
                            state.Skipped = true;
                            break;
                    }
                    if (--state.PendingLists == 0)
                        finished = state;
                }
            }

            if (finished != null)
                Finish(finished);
        }

        // Counts an asset whose build steps all ran, and logs how it went
        private void Finish(AssetState state)
        {
            AssetResult result;
            lock (sync)
            {
                result = state.Failed ? AssetResult.Failed
                    : state.Cancelled ? AssetResult.Cancelled
                    : state.Skipped ? AssetResult.Skipped
                    : state.Compiled ? AssetResult.Compiled
                    : AssetResult.UpToDate;
                state.Result = result;
                results[(int)result]++;
                if (state.StartTimestamp is { } start)
                    state.Time = Stopwatch.GetElapsedTime(start);
                runningAssets.Remove(state);
            }

            // Its errors are already logged, by its preparation, its commands or the builder
            var location = state.Asset.Location;
            switch (result)
            {
                case AssetResult.Compiled:
                    logger.Verbose($"{location}: compiled in {BuildDuration.Format(state.Time)}");
                    break;
                case AssetResult.UpToDate:
                    logger.Verbose($"{location}: up to date");
                    break;
                case AssetResult.Failed:
                    logger.Verbose($"{location}: failed");
                    break;
                case AssetResult.Skipped:
                    logger.Verbose($"{location}: skipped, a dependency failed");
                    break;
                case AssetResult.Cancelled:
                    logger.Verbose($"{location}: cancelled");
                    break;
            }
        }

        private AssetBuildProgress GetProgress()
        {
            lock (sync)
            {
                var done = results.Sum();
                string longestRunning = null;
                var longestRunningTime = TimeSpan.Zero;
                if (runningAssets.Count > 0)
                {
                    var longest = runningAssets.MinBy(x => x.StartTimestamp.Value);
                    longestRunning = longest.Asset.Location;
                    longestRunningTime = Stopwatch.GetElapsedTime(longest.StartTimestamp.Value);
                }
                return new AssetBuildProgress(done, assets.Count, results[(int)AssetResult.Compiled], results[(int)AssetResult.Failed], buildClock.Elapsed, longestRunning, longestRunningTime);
            }
        }
    }
}
