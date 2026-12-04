// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;

namespace Stride.Cli.Core;

// The help of every command: the default one, then what a CommandWithMoreHelp adds. System.CommandLine prints nothing
// for a Hidden command's help even when it's explicitly requested, so the target command is revealed just while the
// default help action renders it.
internal sealed class CliHelpAction : SynchronousCommandLineAction
{
    private readonly HelpAction inner = new();

    public override int Invoke(ParseResult parseResult)
    {
        var command = parseResult.CommandResult.Command;
        var wasHidden = command.Hidden;
        command.Hidden = false;
        int exitCode;
        try
        {
            exitCode = inner.Invoke(parseResult);
        }
        finally
        {
            command.Hidden = wasHidden;
        }
        if (command is CommandWithMoreHelp { MoreHelp: { } moreHelp })
            moreHelp(parseResult);
        return exitCode;
    }
}

// A command whose help goes on after the default one, with what only a run can tell, such as the options of the tool
// it passes its other options to.
internal sealed class CommandWithMoreHelp(string name, string? description = null) : Command(name, description)
{
    public Action<ParseResult>? MoreHelp { get; init; }
}
