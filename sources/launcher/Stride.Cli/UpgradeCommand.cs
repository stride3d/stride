// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.CommandLine;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Cli.Core;

// upgrade: migrate a project's assets to a newer installed Stride version (what Game Studio does on open). The command
// chooses the version, and so the Asset Compiler that upgrades; the options it doesn't know go to that Asset Compiler.
internal static class UpgradeCommand
{
    // The upgrade options of the Asset Compilers of Stride 4.4. They ignore the options they don't know, and would upgrade
    // without them, so only these are passed on to them.
    private static readonly (string[] Names, string Description)[] OptionsOf44 =
    [
        (["-v", "--verbose"], "Show more verbose progress logs."),
        (["--no-backup"], "Skip backing up the files the upgrade overwrites (backup is on by default)."),
        (["--resave-all"], "Save every asset in the current format, also the ones the upgrade did not change."),
    ];

    public static Command Create(StrideVersionManager manager)
    {
        var path = new Argument<string?>("path")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Project or solution to upgrade. Defaults to the solution or project in the current directory.",
        };
        var versionOptions = new CliVersion.Options($"Stride version to upgrade to (4.4.0 or newer), installed first when it isn't; {CliVersion.Options.LineHelp}. Defaults to the newest installed release (nightlies: project upgrades might not be fully tested).");
        // Its own option, as it takes a value: passed on, the file would be taken for the path
        var report = new Option<string?>("--report") { Description = "Write what the upgrade did to each project, in Markdown, to this file (Stride 4.5 and newer). It doesn't change the upgrade-report.md next to the solution." };
        var revert = new Option<bool>("--revert") { Description = "Put back every file the last upgrade changed, in every project, as it was before it, and don't upgrade: for an upgrade that left items to do by hand, whose records name its backup. The files as they are now are kept in a reverted folder of the backup (Stride 4.5 and newer)." };

        var command = new CommandWithMoreHelp("upgrade", "Upgrade a project to a newer installed Stride version. The other options go to the Asset Compiler of that version: they are listed below.")
        {
            MoreHelp = parseResult => WriteCompilerOptions(manager, versionOptions, parseResult),
        };
        command.Arguments.Add(path);
        versionOptions.AddTo(command);
        command.Options.Add(report);
        command.Options.Add(revert);
        command.TreatUnmatchedTokensAsErrors = false;
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var cwd = Environment.CurrentDirectory;
            // The path argument takes the first token no option of this command takes, also an option of the Asset
            // Compiler: the path is the first token that isn't an option, and the others are passed on.
            List<string> passedOn = parseResult.GetValue(path) is { } first ? [first, .. parseResult.UnmatchedTokens] : [.. parseResult.UnmatchedTokens];
            var pathIndex = passedOn.FindIndex(token => !token.StartsWith('-'));
            var explicitInput = pathIndex >= 0 ? passedOn[pathIndex] : null;
            if (pathIndex >= 0)
                passedOn.RemoveAt(pathIndex);
            var revertUpgrade = parseResult.GetValue(revert);
            if (revertUpgrade && versionOptions.IsGiven(parseResult))
            {
                Console.Error.WriteLine("--revert puts back the files of the last upgrade with the Asset Compiler that made it: it takes no version.");
                return 1;
            }

            if (explicitInput is not null && !File.Exists(explicitInput))
            {
                Console.Error.WriteLine($"'{explicitInput}' does not exist.");
                return 1;
            }

            // Use an explicit path, else the solution or project in the current directory (like `dotnet build` —
            // current directory only, no walking up). The asset compiler resolves a bare .csproj to its solution.
            var input = explicitInput ?? manager.FindSolution(cwd) ?? manager.FindProject(cwd);
            if (string.IsNullOrEmpty(input))
            {
                Console.Error.WriteLine("No solution or project found in the current directory. Run it from the project folder, or pass a path.");
                return 1;
            }

            var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(input))!;

            PackageVersion target;
            var filter = versionOptions.Filter(parseResult);
            var onTarget = false;
            if (revertUpgrade)
            {
                // The asset compiler of the version the last upgrade went to reads its records
                if (manager.FindProjectVersion(projectDirectory) is not { } upgraded)
                {
                    Console.Error.WriteLine($"Could not determine the Stride version of the project in '{projectDirectory}'. Run 'dotnet restore' there to see if it restores.");
                    return 1;
                }
                target = upgraded;
                // A project back on its version before the upgrade, or never upgraded to 4.5, has no upgrade to revert
                if (target.Version < new Version(4, 5, 0))
                {
                    Console.Error.WriteLine(RevertUnsupported(target));
                    return 1;
                }
            }
            else
            {
                // Target version: an exact --version, else the newest installed that a line and the options allow, as
                // install takes them. Upgrade is only supported to Stride 4.4.0+ (older asset compilers lack the 'upgrade' verb).
                var versionSpec = parseResult.GetValue(versionOptions.Version);
                string? line = null;
                // A line by its first version: no version of 4.3 can be upgraded to
                if (!string.IsNullOrEmpty(versionSpec)
                    && !StrideVersionManager.SupportsUpgrade(new PackageVersion(VersionRules.TryParseLine(versionSpec, out line) ? $"{line}.0" : versionSpec)))
                {
                    Console.Error.WriteLine($"'stride upgrade' supports Stride 4.4.0 and newer only; {versionSpec} is older.");
                    return 1;
                }
                if (!string.IsNullOrEmpty(versionSpec) && line is null)
                {
                    target = new PackageVersion(versionSpec);
                }
                else if (manager.FindUpgradeTarget(versionSpec, filter) is { } newest)
                {
                    target = newest;
                }
                else
                {
                    Console.Error.WriteLine(string.IsNullOrEmpty(versionSpec) && filter == default
                        ? "No Stride 4.4.0 or newer is installed to upgrade to. Install one with 'stride sdk install', or pass --version or --prerelease / --nightly."
                        : VersionRules.NoInstalledMatch(versionSpec, filter));
                    return 1;
                }

                // A project on a newer version is never downgraded. One on the target version is upgraded no further, but
                // the options passed on may end an upgrade kept unfinished, which its Asset Compiler tells. Best-effort since
                // the current version can't always be determined.
                PackageVersion? current = null;
                try { current = manager.ResolveVersion(null, projectDirectory); } catch { /* current unknown; proceed */ }
                onTarget = current is not null && target.CompareTo(current) == 0;
                if (current is not null && (target.CompareTo(current) < 0 || onTarget && passedOn.Count == 0))
                {
                    Console.WriteLine(AlreadyOn(current, target));
                    return 0;
                }
            }

            var compiler = manager.LocateAssetCompiler(target);
            if (compiler is null)
            {
                // Auto-install the target version's tooling, then locate its Asset Compiler again.
                Console.WriteLine($"Stride {target} isn't installed; installing it first...");
                if (target.IsNightly && !SdkCommand.AddNightlyFeed(manager))
                    return 1;
                var progress = new InstallProgressConsole();
                try
                {
                    await manager.Install(target.ToString(), filter.Prerelease, filter.Nightly, filter.Tag, progress, cancellationToken);
                }
                catch (Exception exception)
                {
                    progress.Dispose();
                    Console.Error.WriteLine(exception.Message);
                    return 1;
                }

                progress.Dispose();
                compiler = manager.LocateAssetCompiler(target);
                if (compiler is null)
                {
                    Console.Error.WriteLine($"Installed Stride {target} but couldn't locate its Asset Compiler.");
                    return 1;
                }
            }

            var args = new List<string> { "upgrade", input };
            if (TakesAnyOption(compiler))
            {
                if (parseResult.GetValue(report) is { Length: > 0 } reportPath)
                    args.Add($"--report={Path.GetFullPath(reportPath)}");
                if (revertUpgrade)
                    args.Add("--revert");
                if (onTarget)
                    args.Add("--unfinished-only");
                args.AddRange(passedOn);
            }
            else
            {
                if (revertUpgrade)
                {
                    Console.Error.WriteLine(RevertUnsupported(target));
                    return 1;
                }
                if (parseResult.GetValue(report) is { Length: > 0 })
                {
                    Console.Error.WriteLine($"The Asset Compiler of Stride {target} can't write an upgrade report: --report needs a newer version.");
                    return 1;
                }
                if (onTarget)
                {
                    Console.WriteLine(AlreadyOn(target, target));
                    return 0;
                }
                if (passedOn.FirstOrDefault(token => !OptionsOf44.Any(option => option.Names.Contains(token))) is { } unknown)
                {
                    Console.Error.WriteLine($"The Asset Compiler of Stride {target} doesn't take '{unknown}': it takes {string.Join(", ", OptionsOf44.Select(option => option.Names[^1]))}. The other options need a newer version.");
                    return 1;
                }
                args.AddRange(passedOn);
            }

            if (revertUpgrade)
                Console.WriteLine($"Reverting the last upgrade of {Path.GetFileName(input)}, the upgrade to Stride {target}...");
            else if (!onTarget)
                Console.WriteLine($"Upgrading {Path.GetFileName(input)} to Stride {target}...");
            return Tools.Run(compiler, $"the Asset Compiler for Stride {target}", args, wait: true, sessionPath: input, toolReadsHostArgs: false);
        });

        return command;
    }

    // An Asset Compiler that rejects the options it doesn't know, and so can take any: those of Stride 4.5, which writes
    // upgrade reports.
    private static bool TakesAnyOption(string compiler) => DotNetHostSelector.ReferencesType(compiler, "UpgradeReportWriter");

    // After the help of the command: the options of the Asset Compiler it would run, among the installed versions (help
    // installs nothing).
    private static void WriteCompilerOptions(StrideVersionManager manager, CliVersion.Options versionOptions, ParseResult parseResult)
    {
        var versionSpec = parseResult.GetValue(versionOptions.Version);
        var target = !string.IsNullOrEmpty(versionSpec) && !VersionRules.TryParseLine(versionSpec, out _)
            ? new PackageVersion(versionSpec)
            : manager.FindUpgradeTarget(versionSpec, versionOptions.Filter(parseResult));
        var compiler = target is not null && StrideVersionManager.SupportsUpgrade(target) ? manager.LocateAssetCompiler(target) : null;
        if (target is null || compiler is null)
        {
            Console.WriteLine(target is null
                ? "Install Stride 4.4 or newer to list the options of its Asset Compiler."
                : $"Install Stride {target} to list the options of its Asset Compiler.");
            return;
        }

        Console.WriteLine($"Options of the Asset Compiler of Stride {target} (another version may have others: pass --version for its own):");
        if (TakesAnyOption(compiler))
        {
            Tools.Run(compiler, $"the Asset Compiler for Stride {target}", ["upgrade", "--help"], wait: true, toolReadsHostArgs: false);
            return;
        }
        foreach (var (names, description) in OptionsOf44)
            Console.WriteLine($"  {string.Join(", ", names),-16}{description}");
    }

    private static string AlreadyOn(PackageVersion current, PackageVersion target)
        => $"Project is already on Stride {current}; nothing to upgrade (requested {target}).";

    private static string RevertUnsupported(PackageVersion version)
        => $"The project is on Stride {version}, whose Asset Compiler can't revert an upgrade: --revert reverts an upgrade to a newer version, made with a backup. When the upgrade has a backup folder, copy its files back by hand.";
}
