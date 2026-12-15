// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using Stride.Core.Packages;

// Writes the warnings and errors of the package store to stderr, as the other messages of the CLI. Its other messages,
// such as each request of a restore, are left out.
internal sealed class ConsolePackagesLogger : IPackagesLogger
{
    public void Log(MessageLevel level, string message)
    {
        var prefix = level switch
        {
            MessageLevel.Warning => "Warning: ",
            MessageLevel.Error => "Error: ",
            _ => null,
        };
        if (prefix is null)
            return;

        // One write, so the progress line of another thread (InstallProgressConsole, RestoreIndicator) can't cut it: the
        // message takes the place of that line, which is drawn again below it.
        Console.Error.Write(ClearLine() + prefix + message + Environment.NewLine);
    }

    public Task LogAsync(MessageLevel level, string message)
    {
        Log(level, message);
        return Task.CompletedTask;
    }

    // Returns to the start of the console line and blanks it.
    private static string ClearLine()
    {
        if (Console.IsErrorRedirected)
            return "";

        try
        {
            return '\r' + new string(' ', Math.Max(Console.WindowWidth - 1, 0)) + '\r';
        }
        catch (IOException)
        {
            return "";
        }
    }
}
