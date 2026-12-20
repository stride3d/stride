// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.CommandLine;
using System.CommandLine.Completions;
using Stride;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Cli.Core;

// upgrade: migrate a project's assets to a newer installed Stride version (what Game Studio does on open). The command
// chooses the version, and so the Asset Compiler that runs: its own options are those that choose it. The other options
// go to that Asset Compiler, which lists them (AssetCompilerOptions).
internal static class UpgradeCommand
{
    public static Command Create(StrideVersionManager manager)
    {
        var path = new Argument<string?>("path")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Project or solution to upgrade. Defaults to the solution or project in the current directory.",
        };
        var versionOptions = new CliVersion.Options($"Stride version to upgrade to (4.4.0 or newer), installed first when it isn't; {CliVersion.Options.LineHelp}. Defaults to the newest installed release (nightlies: project upgrades might not be fully tested).");
        var revert = new Option<bool>("--revert") { Description = "Put back every file the last upgrade changed, in every project, as it was before it, and don't upgrade: for an upgrade that left items to do by hand, whose records name its backup. The files as they are now are kept in a reverted folder of the backup. It runs the Asset Compiler of the project's version, the one that made the upgrade (Stride 4.5 and newer)." };
        // Its own option, not one passed on: a tool such as the Visual Studio extension passes it whatever the version, and
        // only an Asset Compiler that has it gets it
        var askOnFailure = new Option<bool>(UpgradeFailureQuestion.Option) { Description = "After a failed step, ask on the output whether to keep the files or put them back, and read the answer on the input, keep or revert, when the Asset Compiler of the version can: see its option of that name. With an older one, the files are put back, or kept with --keep-partial." };
        var askWithoutCodeSteps = new Option<bool>(CodeStepsQuestion.Option) { Description = "When the code steps of a project can't run, ask on the output whether to upgrade it without them, and read the answer on the input, upgrade or stop, when the Asset Compiler of the version can: see its option of that name. With an older one, the upgrade of the project stops." };

        // The path argument is asked for the completions of the word being typed, also of an option: those of the Asset
        // Compiler it would run.
        path.CompletionSources.Add(context =>
        {
            if (!context.WordToComplete.StartsWith('-') || InstalledCompiler(manager, versionOptions, context.ParseResult) is not { Compiler: { } compiler })
                return [];
            return AssetCompilerOptions.Read(compiler)?.SelectMany(option => option.Names).Select(name => new CompletionItem(name)) ?? [];
        });

        var command = new CommandWithMoreHelp("upgrade", "Upgrade a project to a newer installed Stride version. The other options go to the Asset Compiler of that version: they are listed below.")
        {
            MoreHelp = parseResult => WriteCompilerOptions(manager, versionOptions, parseResult),
        };
        command.Arguments.Add(path);
        versionOptions.AddTo(command);
        command.Options.Add(revert);
        command.Options.Add(askOnFailure);
        command.Options.Add(askWithoutCodeSteps);
        command.TreatUnmatchedTokensAsErrors = false;
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            // The path argument takes the first token no option of this command takes, which may be an option passed on,
            // or its value. With the tokens left over, the path and what is passed on are told apart once the options of
            // the Asset Compiler are known (SplitPath).
            List<string> tokens = parseResult.GetValue(path) is { } first ? [first, .. parseResult.UnmatchedTokens] : [.. parseResult.UnmatchedTokens];
            var revertUpgrade = parseResult.GetValue(revert);
            if (revertUpgrade && versionOptions.IsGiven(parseResult))
            {
                Console.Error.WriteLine("--revert puts back the files of the last upgrade with the Asset Compiler that made it: it takes no version.");
                return 1;
            }

            PackageVersion target;
            string compiler;
            string input;
            List<string> passedOn;
            var filter = versionOptions.Filter(parseResult);
            var onTarget = false;
            IReadOnlyList<UpgradeOption>? compilerOptions = null;
            if (revertUpgrade)
            {
                // The Asset Compiler of the version the last upgrade went to reads its records: the path first. It refuses
                // the other upgrade options, values or not.
                (var explicitInput, passedOn) = SplitPath(tokens, options: null);
                if (FindInput(manager, explicitInput, OptionBefore(tokens, explicitInput)) is not { } found)
                    return 1;
                input = found;
                var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(input))!;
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
                if (await LocateOrInstallCompiler(manager, target, filter, cancellationToken) is not { } located)
                    return 1;
                compiler = located;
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

                // The options of the Asset Compiler tell its values from the path
                if (await LocateOrInstallCompiler(manager, target, filter, cancellationToken) is not { } located)
                    return 1;
                compiler = located;
                compilerOptions = AssetCompilerOptions.Read(compiler);
                (var explicitInput, passedOn) = SplitPath(tokens, compilerOptions);
                if (FindInput(manager, explicitInput, compilerOptions is null ? OptionBefore(tokens, explicitInput) : null) is not { } found)
                    return 1;
                input = found;

                // A project on a newer version is never downgraded. One on the target version is upgraded no further, but
                // the options passed on may end an upgrade kept unfinished, which its Asset Compiler tells. Best-effort since
                // the current version can't always be determined.
                PackageVersion? current = null;
                try { current = manager.ResolveVersion(null, Path.GetDirectoryName(Path.GetFullPath(input))!); } catch { /* current unknown; proceed */ }
                // References raised by hand above the version the last upgrade recorded (a NuGet update), or an upgrade asked from
                // a version (--from), are upgraded although the packages are on the target
                var record = current is not null ? StrideVersionManager.FindOldestUpgradeRecord(Path.GetDirectoryName(Path.GetFullPath(input))!) : null;
                var raisedByHand = passedOn.Contains("--from") || passedOn.Any(x => x.StartsWith("--from=", StringComparison.Ordinal))
                    || (record is not null && record.Version < current!.Version);
                onTarget = current is not null && target.CompareTo(current) == 0 && !raisedByHand;
                if (current is not null && (target.CompareTo(current) < 0 || onTarget && passedOn.Count == 0))
                {
                    Console.WriteLine(AlreadyOn(current, target, record));
                    return 0;
                }
            }

            var args = new List<string> { "upgrade", input };
            if (AssetCompilerOptions.TakesAny(compiler))
            {
                if (revertUpgrade)
                    args.Add("--revert");
                if (onTarget)
                    args.Add("--unfinished-only");
                if (Asks(UpgradeFailureQuestion.Option, parseResult.GetValue(askOnFailure), compilerOptions))
                    args.Add(UpgradeFailureQuestion.Option);
                if (Asks(CodeStepsQuestion.Option, parseResult.GetValue(askWithoutCodeSteps), compilerOptions))
                    args.Add(CodeStepsQuestion.Option);
                args.AddRange(passedOn);
            }
            else
            {
                if (revertUpgrade)
                {
                    Console.Error.WriteLine(RevertUnsupported(target));
                    return 1;
                }
                if (onTarget)
                {
                    Console.WriteLine(AlreadyOn(target, target));
                    return 0;
                }
                if (passedOn.FirstOrDefault(token => !AssetCompilerOptions.Of44.Any(option => option.Names.Contains(token))) is { } unknown)
                {
                    Console.Error.WriteLine($"The Asset Compiler of Stride {target} doesn't take '{unknown}': it takes {string.Join(", ", AssetCompilerOptions.Of44.Select(option => option.Names[^1]))}. The other options need a newer version.");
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

    // Whether the Asset Compiler gets the option that asks a question: asked for, and listed among its options, which are read for
    // an upgrade only (a revert asks nothing)
    internal static bool Asks(string question, bool asked, IReadOnlyList<UpgradeOption>? compilerOptions)
        => asked && compilerOptions?.Any(option => option.Names.Contains(question)) == true;

    // The path among the tokens left over: the first that is neither an option nor the value of one (--report out.md). The
    // others are passed on in their order. Without the options of the compiler, a value is after = only.
    internal static (string? Path, List<string> PassedOn) SplitPath(IReadOnlyList<string> tokens, IReadOnlyList<UpgradeOption>? options)
    {
        string? path = null;
        var passedOn = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-') && path is null)
            {
                path = token;
                continue;
            }
            passedOn.Add(token);
            if (i + 1 < tokens.Count && options?.FirstOrDefault(option => option.Names.Contains(token)) is { TakesValue: true })
                passedOn.Add(tokens[++i]);
        }
        return (path, passedOn);
    }

    // The option just before the path among the tokens, whose value the path may be when the options of the compiler are
    // unknown.
    private static string? OptionBefore(List<string> tokens, string? path)
        => path is not null && tokens.IndexOf(path) is > 0 and var index && tokens[index - 1].StartsWith('-') ? tokens[index - 1] : null;

    // The given path, else the solution or project in the current directory (like `dotnet build` — current directory only,
    // no walking up). The asset compiler resolves a bare .csproj to its solution. Null, with the error printed, when none.
    private static string? FindInput(StrideVersionManager manager, string? explicitInput, string? optionBefore)
    {
        if (explicitInput is not null)
        {
            if (File.Exists(explicitInput))
                return explicitInput;
            Console.Error.WriteLine(optionBefore is null
                ? $"'{explicitInput}' does not exist."
                : $"'{explicitInput}' does not exist. If it is the value of {optionBefore}, write {optionBefore}={explicitInput}: the options of this Asset Compiler are unknown, so a value after a space is taken for the path.");
            return null;
        }

        var cwd = Environment.CurrentDirectory;
        var input = manager.FindSolution(cwd) ?? manager.FindProject(cwd);
        if (string.IsNullOrEmpty(input))
            Console.Error.WriteLine("No solution or project found in the current directory. Run it from the project folder, or pass a path.");
        return input;
    }

    // The Asset Compiler of the version, installing the version first when it isn't. Null, with the error printed, on failure.
    private static async Task<string?> LocateOrInstallCompiler(StrideVersionManager manager, PackageVersion target, VersionFilter filter, CancellationToken cancellationToken)
    {
        if (manager.LocateAssetCompiler(target) is { } compiler)
            return compiler;

        // Installed by the launcher, which installs only the Game Studios
        if (manager.GetInstalled().Any(installed => installed.Version == target))
        {
            compiler = await manager.LocateOrInstallAssetCompiler(target, progress: null, cancellationToken);
            if (compiler is null)
                Console.Error.WriteLine($"Stride {target} is installed, but its Asset Compiler isn't and couldn't be installed.");
            return compiler;
        }

        Console.WriteLine($"Stride {target} isn't installed; installing it first...");
        if (target.IsNightly && !SdkCommand.AddNightlyFeed(manager))
            return null;
        var progress = new InstallProgressConsole();
        try
        {
            await manager.Install(target.ToString(), filter.Prerelease, filter.Nightly, filter.Tag, progress, cancellationToken);
        }
        catch (Exception exception)
        {
            progress.Dispose();
            Console.Error.WriteLine(exception.Message);
            return null;
        }

        progress.Dispose();
        compiler = manager.LocateAssetCompiler(target);
        if (compiler is null)
            Console.Error.WriteLine($"Installed Stride {target} but couldn't locate its Asset Compiler.");
        return compiler;
    }

    // The version the command would upgrade to among the installed ones, and its Asset Compiler: for help and completion,
    // which install nothing. The compiler is null when that version isn't installed.
    private static (PackageVersion? Target, string? Compiler) InstalledCompiler(StrideVersionManager manager, CliVersion.Options versionOptions, ParseResult parseResult)
    {
        var versionSpec = parseResult.GetValue(versionOptions.Version);
        var target = !string.IsNullOrEmpty(versionSpec) && !VersionRules.TryParseLine(versionSpec, out _)
            ? new PackageVersion(versionSpec)
            : manager.FindUpgradeTarget(versionSpec, versionOptions.Filter(parseResult));
        return (target, target is not null && StrideVersionManager.SupportsUpgrade(target) ? manager.LocateAssetCompiler(target) : null);
    }

    // After the help of the command: the options of the Asset Compiler it would run.
    private static void WriteCompilerOptions(StrideVersionManager manager, CliVersion.Options versionOptions, ParseResult parseResult)
    {
        var (target, compiler) = InstalledCompiler(manager, versionOptions, parseResult);
        if (target is null || compiler is null)
        {
            Console.WriteLine(target is null
                ? "Install Stride 4.4 or newer to list the options of its Asset Compiler."
                : $"Install Stride {target} to list the options of its Asset Compiler.");
            return;
        }

        Console.WriteLine($"Options of the Asset Compiler of Stride {target} (another version may have others: pass --version for its own):");
        if (AssetCompilerOptions.TakesAny(compiler))
        {
            Tools.Run(compiler, $"the Asset Compiler for Stride {target}", ["upgrade", "--help"], wait: true, toolReadsHostArgs: false);
            return;
        }
        foreach (var option in AssetCompilerOptions.Of44)
            Console.WriteLine($"  {string.Join(", ", option.Names),-16}{option.Description}");
    }

    // With references raised by hand above the target and an upgrade record below them, going back below them is safe
    internal static string AlreadyOn(PackageVersion current, PackageVersion target, PackageVersion? record = null)
        => record is not null && record.Version < current.Version && target.CompareTo(current) < 0
            ? $"The project's Stride package references were raised by hand to {current}, above the requested {target}, and its Stride upgrade record says {record}: no upgrade ran past {record}. "
              + $"To use {current}, run 'stride upgrade --version {current}'. To stay on {target}, put its Stride package references back to {target} or lower, then run 'stride upgrade' again."
            : $"Project is already on Stride {current}; nothing to upgrade (requested {target}).";

    private static string RevertUnsupported(PackageVersion version)
        => $"The project is on Stride {version}, whose Asset Compiler can't revert an upgrade: --revert reverts an upgrade to a newer version, made with a backup. When the upgrade has a backup folder, copy its files back by hand.";
}
