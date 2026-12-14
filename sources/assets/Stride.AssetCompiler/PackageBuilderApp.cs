// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

using Mono.Options;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.Assets.Quantum;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.Yaml;
using Stride.Assets.Models;
using Stride.Assets.SpriteFont;
using Stride.Rendering.Materials;
using Stride.Rendering.ProceduralModels;
using Stride.AssetCompiler.Tasks;
using Stride.Core.IO;
using Stride.CrashReport;

namespace Stride.AssetCompiler
{
    class PackageBuilderApp : IPackageBuilderApp
    {
        private enum BuilderMode
        {
            Build,
            Pack,
            UpgradeAssets,
            AdoptCrashes,
        }

        private static Stopwatch clock;

        private BuildLogWriter consoleLogWriter;

        private PackageBuilder builder;

        public bool IsSlave { get; private set; }

        public int Run(string[] args)
        {
            clock = Stopwatch.StartNew();

            // TODO this is hardcoded. Check how to make this dynamic instead.
            RuntimeHelpers.RunModuleConstructor(typeof(IProceduralModel).Module.ModuleHandle);
            RuntimeHelpers.RunModuleConstructor(typeof(MaterialKeys).Module.ModuleHandle);
            RuntimeHelpers.RunModuleConstructor(typeof(SpriteFontAsset).Module.ModuleHandle);
            RuntimeHelpers.RunModuleConstructor(typeof(ModelAsset).Module.ModuleHandle);
            //var project = new Package();
            //project.Save("test.sdpkg");

            //Thread.Sleep(10000);
            //var spriteFontAsset = StaticFontAsset.New();
            //Content.Save("test.sdfnt", spriteFontAsset);
            //project.Refresh();

            //args = new string[] { "test.sdpkg", "-o:app_data", "-b:tmp", "-t:1" };

            var exeName = Path.GetFileName(Assembly.GetExecutingAssembly().Location);
            var showHelp = false;
            var mode = BuilderMode.Build;
            var buildEngineLogger = GlobalLogger.GetLogger("BuildEngine");
            var options = new PackageBuilderOptions(new ForwardingLoggerResult(buildEngineLogger));

            // The top-level catch only sees the main thread; capture other-thread crashes (which never reach it) here.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception unhandled)
                {
                    var snapshot = ThreadSnapshot.CaptureAtCurrentThread(out var id, out var name);
                    CompilerCrashCapture.CaptureTopLevel(options, unhandled, snapshot, id, name);
                }
            };

            // The options of the upgrade verb, which 'upgrade --help' lists without the others
            var listUpgradeOptions = false;
            var upgradeOptions = new OptionSet
            {
                // Hidden: 'stride upgrade' reads them to complete them, and to tell the path from the values of the options it passes on
                { "list-options", "List the prototypes of these options, one per line: a trailing = takes a value.", v => listUpgradeOptions = v != null, true },
                { "no-backup", "Skip backing up the files the upgrade overwrites (backup is on by default).", v => options.NoBackup = v != null },
                { "resave-all", "Save every asset in the current format, also the ones the upgrade did not change.", v => options.ResaveAll = v != null },
                { "no-record", "Don't record in the projects the version a completed upgrade moved them to (StrideUpgradeRecord), for projects that keep none, such as the samples of the Stride repository.", v => options.NoUpgradeRecord = v != null },
                { "report=", "Write what the upgrade did to each project, in Markdown, to this file. It doesn't change the upgrade-report.md next to the solution.", v => options.UpgradeReportPath = v },
                { "keep-partial", "After a failed step, keep the files as the upgrade left them, and record the steps to finish by hand. By default, every file it changed is put back, in every project. Without a backup, the files are always kept.", v => options.KeepPartialUpgrade = v != null },
                { "ask-on-failure", "After a failed step, ask whether to keep the files or put them back, for a tool that runs the upgrade, such as the Visual Studio extension: the question is a line of the output that starts with 'stride-upgrade-failed: ', the answer a line of the input, keep or revert. Without an answer, as --keep-partial says.", v => options.AskOnUpgradeFailure = v != null },
                { "without-code-steps", "When the code steps of a project can't run, as no feed, nor the NuGet packages of this computer, has a build of Stride that its code binds with, or it can't be restored: upgrade it without them, and fix its code by hand, from the build errors and the places the upgrade report lists. By default, its upgrade stops before changing anything.", v => options.UpgradeWithoutCodeSteps = v != null },
                { "ask-without-code-steps", "When the code steps of a project can't run, ask whether to upgrade it without them, for a tool that runs the upgrade, such as the Visual Studio extension: the question is a line of the output that starts with 'stride-upgrade-code-steps-unavailable: ', the answer a line of the input, upgrade or stop. Without an answer, as --without-code-steps says.", v => options.AskWithoutCodeSteps = v != null },
                { "mark-finished", "Mark the upgrades kept unfinished as finished once their steps are done by hand, and upgrade.", v => options.MarkUpgradeFinished = v != null },
                { "from=", "The Stride version the upgrade starts from, for projects whose Stride references were raised by hand (a NuGet update): it overrides the version of their Stride upgrade record (StrideUpgradeRecord), or stands in for a missing one, as for a Stride 4.4 project updated to 4.5 packages. Give the version of the references to count the steps up to them as done by hand.", v => options.UpgradeFromVersion = v },
                { "retry", "Run again the project steps the upgrades kept unfinished left, and upgrade once none is left. Code steps don't run again: do them by hand.", v => options.RetryUnfinishedUpgrade = v != null },
                // Hidden: 'stride upgrade' passes it when the project is on the version of this asset compiler
                { "unfinished-only", "The project is on the version to upgrade to: don't upgrade, only end the upgrade kept unfinished with --mark-finished or --retry.", v => options.UnfinishedUpgradeOnly = v != null, true },
                { "revert", "Put back every file the last upgrade changed, in every project, from the backups its records name, and don't upgrade: for an upgrade that left items to do by hand. The files as they are now are kept in a reverted folder of the backup.", v => options.RevertUpgrade = v != null },
            };

            var p = new OptionSet
            {
                "Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp) All Rights Reserved",
                $"Stride {StrideVersion.NuGetVersion} asset compiler [{Stride.Graphics.GraphicsDevice.Platform}]",
                string.Format("Usage: {0} <command> <input> [options]*", exeName),
                string.Empty,
                "Commands: build | pack | upgrade",
                string.Empty,
                "=== Options ===",
                string.Empty,
                { "h|help", "Show this message and exit", v => showHelp = v != null },
                { "v|verbose", "Show more verbose progress logs", v => options.Verbose = v != null },
                { "d|debug", "Show debug logs (imply verbose)", v => options.Debug = v != null },
                // Hidden: the MSBuild task that runs the compiler (StrideExecWithLogLevels) passes it
                { "log-level-prefixes", "Write the verbose lines too, prefixed with 'verbose: ', and the debug lines with 'debug: ', for the MSBuild task that logs each line at the importance of its level.", v => options.LogLevelPrefixes = v != null, true },
                { "log", "Enable file logging", v => options.EnableFileLogging = v != null },
                { "disable-auto-compile", "Disable auto-compile of projects", v => options.DisableAutoCompileProjects = v != null},
                { "project-configuration=", "Project configuration", v => options.ProjectConfiguration = v },
                { "platform=", "Platform name", v => options.Platform = Enum.Parse<PlatformType>(v) },
                { "solution-file=", "Solution File Name", v => options.SolutionFile = v },
                { "package-id=", "Package Id from the solution file", v => options.PackageId = Guid.Parse(v) },
                { "msbuild-uptodatecheck-filebase=", "BuildUpToDate File base for MSBuild; it will create one .inputs and one .outputs files", v => options.MSBuildUpToDateCheckFileBase = v },
                { "o|output-path=", "Output path", v => options.OutputDirectory = v },
                { "b|build-path=", "Build path", v => options.BuildDirectory = v },
                { "log-file=", "Log build in a custom file.", v =>
                {
                    options.EnableFileLogging = v != null;
                    options.CustomLogFileName = v;
                } },
                { "monitor-pipe=", "Monitor pipe.", v =>
                {
                    if (!string.IsNullOrEmpty(v))
                        options.MonitorPipeNames.Add(v);
                } },
                { "slave=", "Slave pipe", v => options.SlavePipe = v }, // Benlitz: I don't think this should be documented
                { "crash-dir=", "Slave only: shared crash run directory the master collects crashes from", v => options.CrashRunDirectory = v },
                { "dump-dir=", "crash-adopt only: directory of createdump minidumps to adopt into the crash store", v => options.NativeDumpDirectory = v },
                { "server=", "This Compiler is launched as a server", v => { } },
                { "graphics-api=", "Graphics API to load (Direct3D11|Direct3D12|Vulkan). Applied at startup by GraphicsApiSelector.", v => { } },
                { "pack-host-assembly=", "Host-loadable assembly (package-relative path) to declare in the packed sdpkg; repeat for each", v => options.PackHostAssemblies.Add(v) },
                { "pack-asset-namespace=", "Asset URL namespace declaration to resolve into the packed sdpkg (true/false/name)", v => options.PackAssetNamespace = v },
                { "pack-companion=", "Companion package to declare in the packed sdpkg, as Kind:Name:Version[:Replaces[:Toolkit]] (Kind = Assets or Editor; Replaces = ';'-separated package ids; Toolkit = the UI toolkit of an Editor companion's views); repeat for each", v => options.PackCompanionPackages.Add(v) },
                { "pack-kind=", "What the packed package carries (Assets or Editor); a companion package states it", v => options.PackPackageKind = v },
                { "pack-toolkit=", "The UI toolkit of an Editor package's views (e.g. Wpf); a view package states it", v => options.PackPackageToolkit = v },
                { "pack-version=", "The version of the NuGet package the packed sdpkg goes in (PackageVersion)", v => options.PackPackageVersion = v },
                { "t|threads=", "Number of threads to create. Default value is the number of hardware threads available.", v => options.ThreadCount = int.Parse(v) },
                { "test=", "Run a test session.", v => options.TestName = v },
                { "property:", "Properties. Format is name1=value1;name2=value2", v =>
                {
                    if (!string.IsNullOrEmpty(v))
                    {
                        foreach (var nameValue in v.Split(new [] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var equalIndex = nameValue.IndexOf('=');
                            if (equalIndex == -1)
                                throw new OptionException("Expect name1=value1;name2=value2 format.", "property");

                            var name = nameValue.Substring(0, equalIndex);
                            var value = nameValue.Substring(equalIndex + 1);
                            if (value != string.Empty)
                                options.Properties.Add(name, value);
                        }
                    }
                }
                },
                { "compile-property:", "Compile properties. Format is name1=value1;name2=value2", v =>
                {
                    if (!string.IsNullOrEmpty(v))
                    {
                        if (options.ExtraCompileProperties == null)
                            options.ExtraCompileProperties = new Dictionary<string, string>();

                        foreach (var nameValue in v.Split(new [] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var equalIndex = nameValue.IndexOf('=');
                            if (equalIndex == -1)
                                throw new OptionException("Expect name1=value1;name2=value2 format.", "property");

                            options.ExtraCompileProperties.Add(nameValue.Substring(0, equalIndex), nameValue.Substring(equalIndex + 1));
                        }
                    }
                }
                },
                string.Empty,
                "=== Options of the upgrade command ===",
                string.Empty,
            };
            foreach (var option in upgradeOptions)
                p.Add(option);

            BuildLogWriter fileLogListener = null;
            StreamWriter fileLogWriter = null;

            BuildResultCode exitCode;

            try
            {
                // First argument selects the command; the rest are options + the input file.
                var commandArgs = args;
                if (args.Length == 0)
                {
                    showHelp = true;
                }
                else if (!args[0].StartsWith('-'))
                {
                    switch (args[0])
                    {
                        case "build": mode = BuilderMode.Build; break;
                        case "pack": mode = BuilderMode.Pack; break;
                        case "upgrade": mode = BuilderMode.UpgradeAssets; break;
                        // Internal: the MSBuild targets run this after a build to adopt any createdump minidumps.
                        case "crash-adopt": mode = BuilderMode.AdoptCrashes; break;
                        case "help": showHelp = true; break;
                        default:
                            Console.Error.WriteLine($"Unknown command '{args[0]}'. Expected: build, pack, upgrade.");
                            return (int)BuildResultCode.CommandLineError;
                    }
                    commandArgs = args[1..];
                }
                else if (args.Contains("-h") || args.Contains("--help"))
                {
                    showHelp = true;
                }
                else
                {
                    Console.Error.WriteLine("A command is required: build, pack, upgrade.");
                    return (int)BuildResultCode.CommandLineError;
                }

                var unexpectedArgs = p.Parse(commandArgs);

                if ((showHelp || listUpgradeOptions) && mode == BuilderMode.UpgradeAssets)
                {
                    // Options only: 'stride upgrade --help' prints it under its own usage
                    var upgradeHelp = new OptionSet { p["help"], p["verbose"] };
                    foreach (var option in upgradeOptions)
                        upgradeHelp.Add(option);
                    if (showHelp)
                        upgradeHelp.WriteOptionDescriptions(Console.Out);
                    else
                    {
                        // Not help, which 'stride upgrade' answers itself
                        foreach (var option in upgradeHelp.Where(option => option != p["help"] && !option.Hidden))
                            Console.WriteLine(option.Prototype);
                    }
                    return (int)BuildResultCode.Successful;
                }
                if (showHelp)
                {
                    p.WriteOptionDescriptions(Console.Out);
                    return (int)BuildResultCode.Successful;
                }

                // The lone positional argument is the input file, routed by extension.
                if (options.SlavePipe == null && unexpectedArgs.Count > 0)
                {
                    var input = unexpectedArgs[0];
                    unexpectedArgs.RemoveAt(0);
                    if (input.EndsWith(AssetBuildManifest.FileExtension, StringComparison.OrdinalIgnoreCase))
                        options.PackageManifestFile = input;
                    else
                        options.PackageFile = input;
                }

                // upgrade bypasses ValidateOptions but still needs an input file.
                if (mode == BuilderMode.UpgradeAssets && string.IsNullOrEmpty(options.PackageFile))
                {
                    Console.Error.WriteLine("This command requires an input package/project file.");
                    return (int)BuildResultCode.CommandLineError;
                }

                // Activate proper log level
                buildEngineLogger.ActivateLog(options.LoggerType);

                // Output logs to the console; a slave sends its logs to the master
                if (options.SlavePipe == null)
                {
                    consoleLogWriter = BuildLogWriter.ForConsole(options.LogLevelPrefixes, clock);
                    consoleLogWriter.MinimumLevel = options.LoggerType;
                    GlobalLogger.GlobalMessageLogged += consoleLogWriter;
                    options.ProgressDisplay = consoleLogWriter;
                }

                // Before any verb runs: a misspelled option must not run the verb with its defaults
                if (unexpectedArgs.Count > 0)
                {
                    throw new OptionException("Unexpected arguments [{0}]".ToFormat(string.Join(", ", unexpectedArgs)), "args");
                }

                if (mode == BuilderMode.AdoptCrashes)
                {
                    // Post-build native-crash adoption (Linux/macOS): read createdump's minidumps, sign and store
                    // them, then send on CI or leave for 'stride crash send'. No session/builder needed.
                    return CompilerCrashCapture.AdoptNativeDumps(options);
                }

                if (mode == BuilderMode.UpgradeAssets)
                {
                    PackageSessionPublicHelper.FindAndSetMSBuildVersion();

                    // The MSBuild nodes of the upgrade end with it: a node kept for reuse would hold the console or the output
                    // pipes of whoever started the compiler for minutes. The salt keeps them apart from the nodes of other builds.
                    Environment.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", $"Stride.AssetCompiler.{Environment.ProcessId}");
                    try
                    {
                        return UpgradeAssets(options);
                    }
                    finally
                    {
                        VSProjectHelper.ShutdownBuildNodes();
                    }
                }

                try
                {
                    options.ValidateOptions();
                }
                catch (ArgumentException ex)
                {
                    throw new OptionException(ex.Message, ex.ParamName);
                }

                if (mode == BuilderMode.Pack)
                {
                    PackageSessionPublicHelper.FindAndSetMSBuildVersion();

                    if (string.IsNullOrEmpty(options.MSBuildUpToDateCheckFileBase))
                        throw new OptionException("The pack command needs --msbuild-uptodatecheck-filebase, where it lists its inputs and the files to pack.", "msbuild-uptodatecheck-filebase");

                    var csprojFile = options.PackageFile;
                    var intermediatePackagePath = options.BuildDirectory;
                    var generatedItems = new List<(string SourcePath, string PackagePath)>();
                    var inputs = new List<string>();
                    var logger = new LoggerResult();
                    if (!PackAssetsHelper.Run(logger, csprojFile, intermediatePackagePath, generatedItems, options.PackHostAssemblies, options.PackAssetNamespace, options.PackCompanionPackages, options.PackPackageKind, options.PackPackageToolkit, options.PackPackageVersion, inputs))
                    {
                        foreach (var message in logger.Messages)
                        {
                            Console.WriteLine(message);
                        }
                        return (int)BuildResultCode.BuildError;
                    }
                    PackAssetsHelper.WriteUpToDateCheckFiles(options.MSBuildUpToDateCheckFileBase, generatedItems, inputs);
                    return (int)BuildResultCode.Successful;
                }

                // Also write logs from master process into a file
                if (options.SlavePipe == null)
                {
                    if (options.EnableFileLogging)
                    {
                        string logFileName = options.CustomLogFileName;
                        if (string.IsNullOrEmpty(logFileName))
                        {
                            string inputName = Path.GetFileNameWithoutExtension(options.PackageFile);
                            logFileName = "Logs/Build-" + inputName + "-" + DateTime.Now.ToString("yy-MM-dd-HH-mm") + ".txt";
                        }

                        string dirName = Path.GetDirectoryName(logFileName);
                        if (dirName != null)
                            Directory.CreateDirectory(dirName);

                        fileLogWriter = new StreamWriter(new FileStream(logFileName, FileMode.Create));
                        fileLogListener = BuildLogWriter.ForFile(fileLogWriter, clock);
                        fileLogListener.MinimumLevel = options.LoggerType;
                        GlobalLogger.GlobalMessageLogged += fileLogListener;
                    }

                    // MSBuild logs the command line of the compiler itself, as its Exec task does
                    options.Logger.Info(DescribeBuild(options));
                }
                else
                {
                    IsSlave = true;
                }

                if (!string.IsNullOrEmpty(options.TestName))
                {
                    var test = new TestSession();
                    test.RunTest(options.TestName, options.Logger);
                    exitCode = BuildResultCode.Successful;
                }
                else
                {
                    builder = new PackageBuilder(options);
                    if (!IsSlave)
                    {
                        Console.CancelKeyPress += OnConsoleOnCancelKeyPress;
                    }
                    exitCode = builder.Build();
                }
            }
            catch (OptionException e)
            {
                options.Logger.Error($"Command option '{e.OptionName}': {e.Message}");
                exitCode = BuildResultCode.CommandLineError;
            }
            catch (Exception e) when (CaptureCrashThreads(out var crashThreads, out var crashedThreadId, out var crashedThreadName))
            {
                options.Logger.Error($"Unhandled exception", e);
                // A crash that escaped the whole build (not a single command); the filter snapshotted the other threads.
                CompilerCrashCapture.CaptureTopLevel(options, e, crashThreads, crashedThreadId, crashedThreadName);
                exitCode = BuildResultCode.BuildError;
            }
            finally
            {
                if (fileLogListener != null)
                {
                    GlobalLogger.GlobalMessageLogged -= fileLogListener;
                    fileLogWriter.Close();
                }

                if (consoleLogWriter != null)
                {
                    GlobalLogger.GlobalMessageLogged -= consoleLogWriter;
                    consoleLogWriter.Dispose();
                }
                if (builder != null && !IsSlave)
                {
                    Console.CancelKeyPress -= OnConsoleOnCancelKeyPress;
                }

                // Reset cache hold by YamlSerializer
                YamlSerializer.Default.ResetCache();
            }
            return (int)exitCode;
        }

        // Exception filter: runs pre-unwind, so it snapshots the other threads at the crash moment. Returns true to take the catch.
        private static bool CaptureCrashThreads(out List<StoredThread> threads, out int? crashedThreadId, out string crashedThreadName)
        {
            threads = ThreadSnapshot.CaptureAtCurrentThread(out var id, out var name);
            crashedThreadId = id;
            crashedThreadName = name;
            return true;
        }

        private void OnConsoleOnCancelKeyPress(object _, ConsoleCancelEventArgs e)
        {
            e.Cancel = builder.Cancel();
        }

        // Restores the solution or project, loads it with every upgrade accepted, reconciles the assets with their bases and saves them
        private static int UpgradeAssets(PackageBuilderOptions options)
        {
            // Prefer the whole solution: a project referencing Stride only transitively is detected only
            // while every project is still pre-bump. Resolve a bare .csproj to its .sln, else upgrade it alone.
            var upgradeTarget = options.PackageFile;
            if (upgradeTarget.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var containingSolution = Stride.Core.Solutions.Solution.FindContaining(upgradeTarget);
                if (containingSolution != null)
                {
                    options.Logger.Info($"Resolved [{System.IO.Path.GetFileName(upgradeTarget)}] to its solution [{System.IO.Path.GetFileName(containingSolution)}] — upgrading the whole solution.");
                    upgradeTarget = containingSolution;
                }
                else
                {
                    options.Logger.Warning($"No solution found for [{System.IO.Path.GetFileName(upgradeTarget)}] — upgrading this project alone; projects that reference it may need upgrading separately.");
                }
            }

            if (options.RetryUnfinishedUpgrade && options.MarkUpgradeFinished)
            {
                options.Logger.Error("--retry and --mark-finished are alternatives: run the steps left again, or mark the upgrade as finished once they are done by hand.");
                return (int)BuildResultCode.CommandLineError;
            }

            if (options.UpgradeFromVersion is not null && !PackageVersion.TryParse(options.UpgradeFromVersion, out _))
            {
                options.Logger.Error($"--from takes a version, such as 4.4.3: '{options.UpgradeFromVersion}' isn't one.");
                return (int)BuildResultCode.CommandLineError;
            }

            if (options.RevertUpgrade)
            {
                if (options.RetryUnfinishedUpgrade || options.MarkUpgradeFinished || options.KeepPartialUpgrade || options.NoBackup || options.ResaveAll || options.UnfinishedUpgradeOnly
                    || !string.IsNullOrEmpty(options.UpgradeReportPath) || options.UpgradeFromVersion is not null)
                {
                    options.Logger.Error("--revert puts back the files of the last upgrade and doesn't upgrade: it takes none of the other upgrade options.");
                    return (int)BuildResultCode.CommandLineError;
                }
                return RevertLastUpgrade(upgradeTarget, options.Logger);
            }

            if (options.UnfinishedUpgradeOnly && !options.MarkUpgradeFinished && !options.RetryUnfinishedUpgrade)
            {
                options.Logger.Info($"[{System.IO.Path.GetFileName(upgradeTarget)}] is already on Stride {StrideVersion.NuGetVersion}: nothing to upgrade.");
                return (int)BuildResultCode.Successful;
            }

            // Marked before the load, the upgrades kept unfinished no longer stop the upgrade of their projects. Without an
            // upgrade, the project files are all that change: no load.
            if (options.MarkUpgradeFinished)
            {
                PackageSession.MarkUpgradesFinished(ProjectFilesOf(upgradeTarget, options.Logger), options.Logger);
                if (options.UnfinishedUpgradeOnly)
                {
                    // No upgrade runs: the marks are in the upgrade-report.md of the projects
                    WriteUpgradeReport(options, new UpgradeReport(), upgradeTarget);
                    return (int)(options.Logger.HasErrors ? BuildResultCode.BuildError : BuildResultCode.Successful);
                }
            }

            // Reconcile reproduces a GameStudio open+save, so load the session the way GameStudio
            // does — using the defaults, which compile and load the project assemblies. Without that,
            // assets referencing user script types (e.g. a sample's own components) fail to
            // deserialize. Reconcile also pulls archetype/base values from dependency packages (e.g.
            // the engine's default compositor); those load read-only, so Save (LocalPackages only)
            // never writes back to them.
            var loadParameters = new PackageLoadParameters
            {
                PackageUpgradeRequested = (pkg, upgrades) => PackageUpgradeRequestedAnswer.UpgradeAll,
                // Whole-solution upgrade may start mixed (e.g. a shared pack already bumped); tolerate the transient NU1605.
                AllowUpgradeDowngradeRestore = true,
                // Snapshot every file the upgrade overwrites into a timestamped backup folder unless opted out.
                BackupBeforeUpgrade = !options.NoBackup,
                RecordUpgradedVersions = !options.NoUpgradeRecord,
                PackageUpgradeFailed = reports => (options.AskOnUpgradeFailure ? AskUpgradeFailed(reports) : null)
                    ?? (options.KeepPartialUpgrade ? PackageUpgradeFailedAnswer.Keep : PackageUpgradeFailedAnswer.Revert),
                CodeStepsUnavailable = projects => (options.AskWithoutCodeSteps ? AskCodeStepsUnavailable(projects) : null)
                    ?? (options.UpgradeWithoutCodeSteps ? CodeStepsUnavailableAnswer.UpgradeWithoutCodeSteps : CodeStepsUnavailableAnswer.Stop),
                RetryUnfinishedUpgrades = options.RetryUnfinishedUpgrade,
                // A Stride version: plugin upgraders keep their own records
                UpgradeFromVersions = options.UpgradeFromVersion is { } from ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Stride.Assets.StridePackageUpgrader.UpgraderName] = from } : null,
            };

            // Load (compiling the project assemblies) is the slow phase; forward each message it logs live.
            options.Logger.Info($"Loading [{System.IO.Path.GetFileName(upgradeTarget)}] (compiling and loading project assemblies)...");
            var sessionResult = new PackageSessionResult();
            void ForwardLog(object sender, MessageLoggedEventArgs e) => options.Logger.Log(e.Message);
            sessionResult.MessageLogged += ForwardLog;
            try
            {
                PackageSession.Load(upgradeTarget, sessionResult, loadParameters);
            }
            finally
            {
                sessionResult.MessageLogged -= ForwardLog;
            }
            if (sessionResult.Session == null)
                return (int)BuildResultCode.BuildError;

            // Be lenient like Game Studio: load errors (e.g. a project that won't build against the new
            // version, so its script-referencing assets load as IUnloadable) don't abort the upgrade.
            // Reconcile and save whatever loaded — IUnloadable round-trips its original YAML, so nothing
            // is lost — and let the exit code below still report the errors.
            if (sessionResult.HasErrors)
                options.Logger.Warning("The session loaded with errors; upgrading and saving the assets that loaded. Fix the errors and re-run for a complete upgrade.");

            // The steps run again wrote their files: nothing of the assets changes without an upgrade
            if (options.UnfinishedUpgradeOnly)
            {
                WriteUpgradeReport(options, sessionResult.Session.UpgradeReport, upgradeTarget);
                return (int)(options.Logger.HasErrors ? BuildResultCode.BuildError : BuildResultCode.Successful);
            }

            ReconcileBases(sessionResult.Session, options.Logger);

            if (options.ResaveAll)
            {
                foreach (var assetItem in sessionResult.Session.LocalPackages.SelectMany(package => package.Assets))
                {
                    // A source file holds user text, not a serialized asset.
                    if (assetItem.Asset is not SourceCodeAsset)
                        assetItem.IsDirty = true;
                }
            }

            sessionResult.Session.Save(options.Logger);
            WriteUpgradeReport(options, sessionResult.Session.UpgradeReport, upgradeTarget);
            return (int)(options.Logger.HasErrors ? BuildResultCode.BuildError : BuildResultCode.Successful);
        }

        // Writes what the upgrade did to each project to the file of --report, if any
        private static void WriteUpgradeReport(PackageBuilderOptions options, UpgradeReport report, string upgradeTarget)
        {
            if (string.IsNullOrEmpty(options.UpgradeReportPath))
                return;
            try
            {
                System.IO.File.WriteAllText(options.UpgradeReportPath, UpgradeReportWriter.FormatUpgrade(report, upgradeTarget, DateTime.Now));
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
            {
                options.Logger.Error($"Could not write the upgrade report [{options.UpgradeReportPath}]", e);
            }
        }

        // Asks the tool that runs the upgrade, as Game Studio asks the user, whether to keep the files of a failed upgrade: the
        // question on the output, the answer on the input. Null without an answer, the input closed.
        private static PackageUpgradeFailedAnswer? AskUpgradeFailed(IReadOnlyList<ProjectUpgradeReport> reports)
        {
            var projects = reports.Select(report => new UpgradeFailureQuestion.Project(
                report.ProjectFullPath.GetFileNameWithoutExtension(),
                report.Stop is { } stop ? [UpgradeFailureQuestion.Stopped(stop.ToString())]
                    : report.Upgraders.SelectMany(upgrader => upgrader.Steps).Where(step => step.IsLeftover)
                        .Select(step => new UpgradeFailureQuestion.Step(step.Status.ToString(), step.Id, step.Title, step.Error))
                        .ToList())).ToList();
            Console.Out.WriteLine(UpgradeFailureQuestion.Write(projects));
            Console.Out.Flush();
            return Console.In.ReadLine()?.Trim() switch
            {
                UpgradeFailureQuestion.Keep => PackageUpgradeFailedAnswer.Keep,
                UpgradeFailureQuestion.Revert => PackageUpgradeFailedAnswer.Revert,
                _ => null,
            };
        }

        // Asks the tool that runs the upgrade, as Game Studio asks the user, whether to upgrade without their code steps the projects
        // whose code steps can't run: the question on the output, the answer on the input. Null without an answer, the input closed.
        private static CodeStepsUnavailableAnswer? AskCodeStepsUnavailable(IReadOnlyList<(UFile Project, UpgradeStop Reason)> projects)
        {
            Console.Out.WriteLine(CodeStepsQuestion.Write(projects.Select(x => new CodeStepsQuestion.Project(x.Project.GetFileNameWithoutExtension(), x.Reason.Reason)).ToList()));
            Console.Out.Flush();
            return Console.In.ReadLine()?.Trim() switch
            {
                CodeStepsQuestion.Upgrade => CodeStepsUnavailableAnswer.UpgradeWithoutCodeSteps,
                CodeStepsQuestion.Stop => CodeStepsUnavailableAnswer.Stop,
                _ => null,
            };
        }

        // Puts back every file the last upgrade changed, from the backups the records of the projects name, as Revert in Game
        // Studio does: the project files are all that is read, no load
        private static int RevertLastUpgrade(string upgradeTarget, LoggerResult logger)
        {
            var folders = new List<string>();
            foreach (var projectPath in ProjectFilesOf(upgradeTarget, logger))
            {
                try
                {
                    folders.AddRange(VSProjectHelper.GetUpgradeRecords(projectPath).Backups);
                }
                catch (Exception e)
                {
                    logger.Error($"Could not read the upgrade records of [{projectPath}]", e);
                }
            }
            folders = folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (folders.Count == 0)
            {
                logger.Error($"The records of [{System.IO.Path.GetFileName(upgradeTarget)}] name no backup of the last upgrade: only an upgrade that left items to do by hand names its backup, until its report is removed. Copy the files back from its backup folder by hand.");
                return (int)BuildResultCode.BuildError;
            }
            var missing = folders.Where(x => !UpgradeBackup.CanOpen(x)).ToList();
            if (missing.Count == folders.Count)
            {
                // Version control has the records, not the backup folders
                logger.Error($"The records of [{System.IO.Path.GetFileName(upgradeTarget)}] name the backup {string.Join(", ", missing.Select(x => $"[{x}]"))} of the last upgrade, which is not on this computer, or can't be read. Revert on the computer that ran the upgrade, or restore the files from version control.");
                return (int)BuildResultCode.BuildError;
            }
            folders = [.. folders.Except(missing)];
            PackageSession.RevertUpgrades(folders, logger);
            return (int)(logger.HasErrors ? BuildResultCode.BuildError : BuildResultCode.Successful);
        }

        // The project files of a solution, or the project file itself
        private static IEnumerable<string> ProjectFilesOf(string path, ILogger logger)
        {
            if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                return [path];
            try
            {
                return Stride.Core.Solutions.Solution.FromFile(path).Projects
                    .Select(x => x.FullPath)
                    .Where(x => !string.IsNullOrEmpty(x) && x.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(x))
                    .ToList();
            }
            catch (Exception e)
            {
                logger.Error($"Could not read the projects of [{path}]", e);
                return [];
            }
        }

        // Re-applies changed archetype/base values to derived assets, the way GameStudio does on load.
        // Asset format migration alone only updates the serialized format; opening + saving in the editor
        // additionally runs Quantum's ReconcileWithBase, which is what materialises base-propagated changes
        // (e.g. an engine default-compositor change) into the derived sample assets.
        private static void ReconcileBases(PackageSession session, ILogger logger)
        {
            var nodeContainer = new AssetNodeContainer { NodeBuilder = { NodeFactory = new AssetNodeFactory() } };
            var graphContainer = new AssetPropertyGraphContainer(nodeContainer);

            // First pass: build + register every asset's graph so cross-asset archetype links resolve.
            var graphs = new List<(AssetPropertyGraph Graph, AssetItem AssetItem)>();
            foreach (var package in session.Packages)
            {
                foreach (var assetItem in package.Assets)
                {
                    try
                    {
                        var graph = graphContainer.InitializeAsset(assetItem, logger);
                        if (graph != null)
                            graphs.Add((graph, assetItem));
                    }
                    catch (Exception ex)
                    {
                        logger.Warning($"Could not build property graph for [{assetItem.Location}]: {ex.Message}");
                    }
                }
            }

            // Second pass: reconcile each graph; a content change flags the asset dirty so Save persists it.
            var changedCount = 0;
            foreach (var (graph, assetItem) in graphs)
            {
                var changed = false;
                graph.Changed += (_, _) => { assetItem.IsDirty = true; changed = true; };
                graph.ItemChanged += (_, _) => { assetItem.IsDirty = true; changed = true; };
                try
                {
                    graph.Initialize();
                }
                catch (Exception ex)
                {
                    logger.Warning($"Could not reconcile [{assetItem.Location}] with its base: {ex.Message}");
                }
                if (changed)
                    changedCount++;
            }
            logger.Info($"Reconciled {changedCount} asset(s) with their base out of {graphs.Count}.");
        }

        // The first line of a build: which Stride compiles which assets, for what
        private static string DescribeBuild(PackageBuilderOptions options)
        {
            var project = Path.GetFileNameWithoutExtension(options.PackageManifestFile ?? options.PackageFile);
            var target = options.Platform.ToString();
            if (options.ExtraCompileProperties != null && options.ExtraCompileProperties.TryGetValue("StrideGraphicsApi", out var graphicsApi) && !string.IsNullOrEmpty(graphicsApi))
                target += ", " + graphicsApi;
            return $"Stride {StrideVersion.NuGetVersion} asset compiler ({DescribeOrigin()}): compiling the assets of {project} for {target}";
        }

        // A checkout (a source build, or a game redirected to it) runs the compiler from its build output
        private static string DescribeOrigin()
        {
            var separator = Path.DirectorySeparatorChar;
            var directory = AppContext.BaseDirectory;
            var index = directory.IndexOf($"{separator}sources{separator}assets{separator}Stride.AssetCompiler{separator}bin{separator}", StringComparison.OrdinalIgnoreCase);
            return index >= 0 ? $"checkout {directory[..index]}" : "NuGet package";
        }
    }
}
