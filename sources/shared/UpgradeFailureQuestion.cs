// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;

// Shared by source between the Asset Compiler, which asks, the Stride CLI, which passes the option on, and the Visual Studio
// extension, which asks the user.
namespace Stride;

/// <summary>
///   The question an Asset Compiler started with <see cref="Option"/> asks when a step of an upgrade failed, as Game Studio asks
///   it: whether to keep the files as the upgrade left them, or to put them back. It writes the question as one line of its
///   output, and reads the answer, <see cref="Keep"/> or <see cref="Revert"/>, as one line of its input.
/// </summary>
internal static class UpgradeFailureQuestion
{
    /// <summary>The option of the upgrade verb of the Asset Compiler that asks the question.</summary>
    public const string Option = "--ask-on-failure";

    /// <summary>The answer that keeps the files and records the steps left.</summary>
    public const string Keep = "keep";

    /// <summary>The answer that puts back every file the upgrade changed.</summary>
    public const string Revert = "revert";

    private const string Prefix = "stride-upgrade-failed: ";

    /// <summary>A step the upgrade of a project left, or why it stopped (see <see cref="Stopped"/>).</summary>
    /// <param name="Status">
    /// How it ended: Failed, Partial or NotRun (<c>UpgradeStepStatus</c> of Stride.Core.Assets), or Stopped.
    /// </param>
    /// <param name="Id">Its ID, such as <c>Stride-4.5.0-P2</c>, or <c>null</c> for a part of the upgrade that isn't a step.</param>
    /// <param name="Title">What it does.</param>
    /// <param name="Error">Why a part of the upgrade that isn't a step failed, or <c>null</c>.</param>
    public sealed record Step(string Status, string? Id, string Title, string? Error);

    /// <summary>
    /// The only item of a project whose upgrade stopped before it changed anything. Read as a part of the upgrade that is not a
    /// step, it says "stopped before changing anything: reason".
    /// </summary>
    /// <param name="reason">Why it stopped, and what lets the next upgrade go on.</param>
    public static Step Stopped(string reason) => new("Stopped", null, "before changing anything", reason);

    /// <summary>A project whose upgrade failed, with the steps it left.</summary>
    public sealed record Project(string Name, IReadOnlyList<Step> StepsLeft);

    /// <summary>The line that asks the question about <paramref name="projects"/>.</summary>
    public static string Write(IReadOnlyList<Project> projects) => Prefix + JsonSerializer.Serialize(projects);

    /// <summary>The projects of the question <paramref name="line"/> asks, or <c>null</c> for any other line.</summary>
    public static IReadOnlyList<Project>? TryRead(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<Project>>(line[Prefix.Length..]);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
