// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Translation;

namespace Stride.Core.Assets.Editor.Components.Build;

/// <summary>
/// Describes what a build does, for the status bar: the project MSBuild builds, then the assets of the asset compilers that run.
/// </summary>
/// <remarks>
/// MSBuild doesn't say how much is left of the code, so that part has no count. An asset compiler gives its count once it has
/// prepared the assets; several run at once when the build has several games: their counts add up.
/// </remarks>
internal sealed class GameBuildStatus : IProgress<GameBuildProgress>
{
    private readonly Action<string, int, int> show;
    private readonly Lock gate = new();
    // The asset compilers that run, by project
    private readonly Dictionary<string, GameBuildProgress> assetCompilers = new(StringComparer.OrdinalIgnoreCase);
    private string? project;

    /// <param name="show">Shows the message, the count done and the total, which is negative when there is no count.</param>
    public GameBuildStatus(Action<string, int, int> show)
    {
        this.show = show;
    }

    /// <inheritdoc/>
    public void Report(GameBuildProgress value)
    {
        string message;
        int done;
        int total;
        lock (gate)
        {
            switch (value.Phase)
            {
                case GameBuildPhase.Project:
                    project = value.Project;
                    break;
                case GameBuildPhase.AssetsDone:
                    assetCompilers.Remove(value.Project);
                    break;
                default:
                    assetCompilers[value.Project] = value;
                    break;
            }
            (message, done, total) = Describe();
        }
        show(message, done, total);
    }

    private (string Message, int Done, int Total) Describe()
    {
        var compiling = assetCompilers.Values.Where(x => x.Phase == GameBuildPhase.Assets).ToList();
        if (compiling.Count > 0)
        {
            var done = compiling.Sum(x => x.Done);
            var total = compiling.Sum(x => x.Total);
            var message = compiling.Count > 1
                ? string.Format(Tr._p("Status", "Building: assets {0} of {1} in {2} games"), done, total, compiling.Count)
                : string.Format(Tr._p("Status", "Building: assets {0} of {1}"), done, total);
            if (compiling.Select(x => x.Running).FirstOrDefault(x => x != null) is { } running)
                message += $" ({running})";
            return (message, done, total);
        }

        if (assetCompilers.Values.FirstOrDefault() is { Project: not null } other)
        {
            return (other.Phase == GameBuildPhase.Bundles
                ? string.Format(Tr._p("Status", "Building: the bundles of {0}"), other.Project)
                : string.Format(Tr._p("Status", "Building: loading the assets of {0}"), other.Project), 0, -1);
        }

        return (project != null ? string.Format(Tr._p("Status", "Building {0}..."), project) : Tr._p("Status", "Building..."), 0, -1);
    }
}
