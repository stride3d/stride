// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.CommandLine;
using System.Text;

// completion: the shell script that completes stride's commands, options and values on Tab. The script asks stride itself,
// through the [suggest] directive of System.CommandLine, so it stays right when stride gets new commands.
internal static class CompletionCommand
{
    private const string Bash = "bash";
    private const string Pwsh = "pwsh";
    private const string WindowsPowerShell = "powershell";

    // The Windows stride.exe ends its lines with \r, which bash would keep in the words.
    private const string BashScript = """
        _stride_complete() {
            local IFS=$'\n'
            COMPREPLY=( $(stride "[suggest:${COMP_POINT}]" "${COMP_LINE}" 2>/dev/null | tr -d '\r') )
        }
        complete -o default -F _stride_complete stride
        """;

    // The cursor position is in the whole input, and the command may not start it ($x = 1; stride ...). Past the end of the
    // command, as after a space, the line is padded to the cursor.
    private const string PowerShellScript = """
        Register-ArgumentCompleter -Native -CommandName stride -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $position = $cursorPosition - $commandAst.Extent.StartOffset
            $line = $commandAst.ToString().PadRight($position)
            stride "[suggest:$position]" $line | ForEach-Object {
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
            }
        }
        """;

    // The scripts as files have them, whatever the line endings of this source file: bash fails on a \r.
    private static string BashText => BashScript.ReplaceLineEndings("\n") + "\n";
    private static string PowerShellText => PowerShellScript.ReplaceLineEndings() + Environment.NewLine;

    public static Command Create()
    {
        var shell = new Argument<string>("shell") { Description = "bash, pwsh (PowerShell 7 and later) or powershell (Windows PowerShell 5.1)." };
        shell.AcceptOnlyFromAmong(Bash, Pwsh, WindowsPowerShell);
        var install = new Option<bool>("--install") { Description = "Install the script instead of printing it: for bash, in the folder bash-completion loads it from; for PowerShell, next to the profile, with a line in the profile that loads it." };

        var command = new Command("completion", "Print the script that completes stride's commands and options on Tab in a shell, or install it.");
        command.Arguments.Add(shell);
        command.Options.Add(install);
        command.SetAction(parseResult =>
        {
            var name = parseResult.GetValue(shell)!;
            if (!parseResult.GetValue(install))
            {
                Console.Write(name == Bash ? BashText : PowerShellText);
                return 0;
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            try
            {
                if (name == Bash)
                {
                    var file = InstallBash(BashCompletionFolder(Environment.GetEnvironmentVariable("XDG_DATA_HOME"), home));
                    Console.WriteLine($"Wrote {file}. bash-completion loads it in the next shell, the first time Tab completes stride.");
                    if (!OperatingSystem.IsWindows() && !File.Exists("/usr/share/bash-completion/bash_completion") && !File.Exists("/etc/bash_completion"))
                        Console.WriteLine($"bash-completion doesn't seem to be installed: install it, or add 'source {file}' to ~/.bashrc.");
                    return 0;
                }

                if (name == WindowsPowerShell && !OperatingSystem.IsWindows())
                {
                    Console.Error.WriteLine("Windows PowerShell is only on Windows: use pwsh.");
                    return 1;
                }
                var (script, profile, added) = InstallPowerShell(PowerShellProfileFolder(name == WindowsPowerShell, Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"), home));
                Console.WriteLine(added
                    ? $"Wrote {script}, and added the line that loads it to {profile}: open a new {(name == Pwsh ? "PowerShell" : "Windows PowerShell")} to use it."
                    : $"Wrote {script}, which {profile} already loads: open a new {(name == Pwsh ? "PowerShell" : "Windows PowerShell")} to use it.");
                if (name == WindowsPowerShell)
                    Console.WriteLine("Windows PowerShell runs the profile only when its execution policy allows scripts: see 'Get-ExecutionPolicy'.");
                return 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not install the completion of {name}: {exception.Message}");
                return 1;
            }
        });
        return command;
    }

    // The folder of the user's completions of bash-completion 2, which it loads on the first completion of a command.
    internal static string BashCompletionFolder(string? xdgDataHome, string home)
        => Path.Combine(string.IsNullOrEmpty(xdgDataHome) ? Path.Combine(home, ".local", "share") : xdgDataHome, "bash-completion", "completions");

    // The folder of the profiles of PowerShell for the current user, as $PROFILE names it.
    internal static string PowerShellProfileFolder(bool windowsPowerShell, string? xdgConfigHome, string home)
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), windowsPowerShell ? "WindowsPowerShell" : "PowerShell");
        return Path.Combine(string.IsNullOrEmpty(xdgConfigHome) ? Path.Combine(home, ".config") : xdgConfigHome, "powershell");
    }

    internal static string InstallBash(string folder)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "stride");
        File.WriteAllText(file, BashText);
        return file;
    }

    // Writes the script next to the profile of all the hosts (profile.ps1), and adds the line that loads it to that profile
    // unless it is there: added says whether it was.
    internal static (string Script, string Profile, bool Added) InstallPowerShell(string profileFolder)
    {
        const string LoadLine = ". (Join-Path $PSScriptRoot 'stride-completion.ps1')";

        Directory.CreateDirectory(profileFolder);
        var script = Path.Combine(profileFolder, "stride-completion.ps1");
        File.WriteAllText(script, PowerShellText);

        // The line is added in the encoding of the profile, which Windows PowerShell may have written in UTF-16 ('>'), or in
        // ANSI: the line is ASCII, so the same bytes in UTF-8 and in any ANSI code page.
        var profile = Path.Combine(profileFolder, "profile.ps1");
        var bytes = File.Exists(profile) ? File.ReadAllBytes(profile) : [];
        Encoding encoding = bytes switch
        {
            [0xFF, 0xFE, ..] => Encoding.Unicode,
            [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode,
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        var text = encoding.GetString(bytes);
        if (text.ReplaceLineEndings("\n").Split('\n').Any(existing => existing.Trim() == LoadLine))
            return (script, profile, false);
        File.AppendAllText(profile, (text.Length > 0 && !text.EndsWith('\n') ? Environment.NewLine : "") + LoadLine + Environment.NewLine, encoding);
        return (script, profile, true);
    }
}
