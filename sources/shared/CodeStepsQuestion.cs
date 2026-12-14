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
///   The question an Asset Compiler started with <see cref="Option"/> asks before an upgrade changes anything, when the code steps
///   of some projects can't run, as Game Studio asks it: whether to upgrade these projects without their code steps, or to stop
///   their upgrade. It writes the question as one line of its output, and reads the answer, <see cref="Upgrade"/> or
///   <see cref="Stop"/>, as one line of its input.
/// </summary>
internal static class CodeStepsQuestion
{
    /// <summary>The option of the upgrade verb of the Asset Compiler that asks the question.</summary>
    public const string Option = "--ask-without-code-steps";

    /// <summary>The answer that upgrades the projects without their code steps.</summary>
    public const string Upgrade = "upgrade";

    /// <summary>The answer that stops the upgrade of the projects before it changes anything.</summary>
    public const string Stop = "stop";

    private const string Prefix = "stride-upgrade-code-steps-unavailable: ";

    /// <summary>A project whose code steps can't run.</summary>
    /// <param name="Name">The name of the project.</param>
    /// <param name="Reason">Why, as a clause without its final period.</param>
    public sealed record Project(string Name, string Reason);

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
