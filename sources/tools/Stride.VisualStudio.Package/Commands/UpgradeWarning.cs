// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Versioning;

namespace Stride.VisualStudio.Commands;

/// <summary>
/// A step a project still has to do, for the Error List: those the build of the project warns about (Stride.Upgrade.targets),
/// in the same words, with the command of this extension added to what does them.
/// </summary>
/// <param name="ProjectFile">The project file.</param>
/// <param name="Line">The line of its upgrade record, from 1, or 0 when unknown.</param>
/// <param name="Code">The ID of the step, or <c>null</c> for a part of the upgrade that isn't a step.</param>
/// <param name="HelpLink">The page of the step in the upgrade guide, or <c>null</c>.</param>
/// <param name="Message">What is left, and what does it.</param>
internal sealed record UpgradeWarning(string ProjectFile, int Line, string? Code, Uri? HelpLink, string Message)
{
    private const string Command = "Update Stride Version in the Extensions menu";

    /// <summary>
    /// The steps <paramref name="projectFile"/> has to do, from its upgrade <paramref name="records"/>: those its last upgrade kept
    /// unfinished, and those gated above the version of a record, skipped by references raised by hand to
    /// <paramref name="references"/>. The <paramref name="steps"/> its packages list give their titles and links.
    /// </summary>
    public static IEnumerable<UpgradeWarning> Of(string projectFile, IReadOnlyList<UpgradeRecord> records, NuGetVersion references, IReadOnlyList<UpgradeStep> steps)
    {
        var project = Path.GetFileNameWithoutExtension(projectFile);
        foreach (var record in records)
        {
            // Compared without their labels, as the build compares them
            if (NuGetVersion.TryParse(record.Version, out var recorded))
            {
                foreach (var step in steps.Where(step => string.Equals(step.Upgrader, record.Upgrader, StringComparison.OrdinalIgnoreCase) && step.Gate > recorded.Version))
                {
                    yield return new(projectFile, record.Line, step.Id, step.HelpLink,
                        $"{project} references {record.Upgrader} {references.ToNormalizedString()}, but its {record.Upgrader} upgrade record (StrideUpgradeRecord) says {record.Version}, "
                        + $"so this upgrade step didn't run: {step.Title}. Run the upgrade ({Command}, Game Studio, or 'stride upgrade'), "
                        + "or do the step by hand and set the Version of its StrideUpgradeRecord to the version it references.");
                }
            }

            const string markFinished = $"Once done, mark the upgrade as finished ({Command}, Game Studio, or 'stride upgrade --mark-finished').";
            foreach (var entry in record.Unfinished)
            {
                var kept = $"{project} kept its upgrade to {record.Upgrader} {record.Version} unfinished";
                // A part of the upgrade that isn't a step is named by its title, such as "Put the files back as they were"
                yield return steps.FirstOrDefault(step => string.Equals(step.Id, entry, StringComparison.OrdinalIgnoreCase)) is { } known
                    ? new(projectFile, record.Line, known.Id, known.HelpLink, $"{kept}, and this step is still to do by hand: {known.Title}. {markFinished}")
                    : entry.Contains(' ')
                        ? new(projectFile, record.Line, null, null, $"{kept}, and this is still to do by hand: {entry}. {markFinished}")
                        : new(projectFile, record.Line, entry, null, $"{kept}, and this step is still to do by hand. {markFinished}");
            }
        }
    }
}
