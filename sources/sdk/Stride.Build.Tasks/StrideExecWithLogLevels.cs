// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Microsoft.Build.Framework;
using Microsoft.Build.Tasks;

namespace Stride.Build.Tasks;

/// <summary>
/// Runs a command as <see cref="Exec"/> does, and logs each line of its output with the importance its prefix names.
/// </summary>
/// <remarks>
/// A line that starts with <c>verbose: </c> is logged at Normal importance, one that starts with <c>debug: </c> at Low, without
/// the prefix; any other line at <see cref="Exec.StandardOutputImportance"/>. Errors and warnings in the canonical format are
/// recognized as <see cref="Exec"/> recognizes them. Hosts that relay MSBuild messages, such as Game Studio, then file each line
/// at the level of the tool that wrote it.
/// A line <c>progress: &lt;phase&gt; [&lt;done&gt; &lt;total&gt; [&lt;running&gt;]]</c> is the progress of the asset compiler: it is logged at Low
/// importance as an <see cref="ExtendedBuildMessageEventArgs"/> of type <see cref="ProgressType"/>, with its values as metadata, for a
/// host that shows it (Game Studio).
/// </remarks>
public class StrideExecWithLogLevels : Exec
{
    /// <summary>
    /// The <see cref="ExtendedBuildMessageEventArgs.ExtendedType"/> of the progress of the asset compiler: Game Studio reads it
    /// (VSProjectHelper).
    /// </summary>
    public const string ProgressType = "StrideAssetCompilerProgress";

    private const string VerbosePrefix = "verbose: ";
    private const string DebugPrefix = "debug: ";
    private const string ProgressPrefix = "progress: ";

    protected override void LogEventsFromTextOutput(string singleLine, MessageImportance messageImportance)
    {
        if (singleLine.StartsWith(VerbosePrefix, StringComparison.Ordinal))
            Log.LogMessage(MessageImportance.Normal, singleLine.Substring(VerbosePrefix.Length));
        else if (singleLine.StartsWith(DebugPrefix, StringComparison.Ordinal))
            Log.LogMessage(MessageImportance.Low, singleLine.Substring(DebugPrefix.Length));
        else if (singleLine.StartsWith(ProgressPrefix, StringComparison.Ordinal))
            LogProgress(singleLine.Substring(ProgressPrefix.Length));
        else
            base.LogEventsFromTextOutput(singleLine, messageImportance);
    }

    private void LogProgress(string progress)
    {
        var parts = progress.Split([' '], 4);
        var metadata = new Dictionary<string, string> { ["Phase"] = parts[0] };
        if (parts.Length >= 3)
        {
            metadata["Done"] = parts[1];
            metadata["Total"] = parts[2];
        }
        if (parts.Length == 4)
            metadata["Running"] = parts[3];

        BuildEngine.LogMessageEvent(new ExtendedBuildMessageEventArgs(ProgressType, "Asset compiler progress: " + progress, null, nameof(StrideExecWithLogLevels), MessageImportance.Low)
        {
            ExtendedMetadata = metadata,
        });
    }
}
