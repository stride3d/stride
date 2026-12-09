// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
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
/// </remarks>
public class StrideExecWithLogLevels : Exec
{
    private const string VerbosePrefix = "verbose: ";
    private const string DebugPrefix = "debug: ";

    protected override void LogEventsFromTextOutput(string singleLine, MessageImportance messageImportance)
    {
        if (singleLine.StartsWith(VerbosePrefix, StringComparison.Ordinal))
            Log.LogMessage(MessageImportance.Normal, singleLine.Substring(VerbosePrefix.Length));
        else if (singleLine.StartsWith(DebugPrefix, StringComparison.Ordinal))
            Log.LogMessage(MessageImportance.Low, singleLine.Substring(DebugPrefix.Length));
        else
            base.LogEventsFromTextOutput(singleLine, messageImportance);
    }
}
