
// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.MicroThreading;
using System.Threading;
using System.Threading.Tasks;
using Stride.Core.Assets.Analysis;
using Stride.Core.Reflection;
using Stride.Core.Serialization.Contents;
using Stride.Assets;
using Stride.Graphics;
using Stride.Shaders.Compiler;
using ServiceWire.NamedPipes;
using System.IO;
using System.Text;
using Stride.CrashReport;

namespace Stride.AssetCompiler
{
    public class PackageBuilder
    {
        private readonly PackageBuilderOptions builderOptions;
        private Builder builder;

        public PackageBuilder(PackageBuilderOptions packageBuilderOptions)
        {
            builderOptions = packageBuilderOptions;
        }

        public BuildResultCode Build()
        {
            BuildResultCode result;

            if (builderOptions.IsValidForSlave())
            {
                // Sleeps one second so that debugger can attach
                //Thread.Sleep(1000);

                result = BuildSlave();
            }
            else
            {
                // build the project to the build path
                result = BuildMaster();
            }

            return result;
        }

        private BuildResultCode BuildMaster()
        {
            var graphicsPlatformResult = GetGraphicsPlatform(out var graphicsPlatform);
            if (graphicsPlatformResult != BuildResultCode.Successful)
                return graphicsPlatformResult;

            try
            {
                PackageSessionPublicHelper.FindAndSetMSBuildVersion();
            }
            catch (Exception e)
            {
                var message = "Could not find a compatible version of MSBuild.\r\n\r\n" +
                              "Check that you have a valid installation with the required workloads, or go to [www.visualstudio.com/downloads](https://www.visualstudio.com/downloads) to install a new one.\r\n\r\n" +
                              e;
                builderOptions.Logger.Error(message);
                return BuildResultCode.BuildError;
            }

            AssetCompilerContext context = null;
            PackageSession projectSession = null;
            CompilerCrashCapture crashCapture = null;
            try
            {
                var sessionLoadParameters = new PackageLoadParameters
                {
                    AutoCompileProjects = !builderOptions.DisableAutoCompileProjects,
                    ExtraCompileProperties = builderOptions.ExtraCompileProperties,
                    RemoveUnloadableObjects = true,
                    BuildConfiguration = builderOptions.ProjectConfiguration,
                };

                // Load the root Package from the .sdbuild manifest chain.
                if (string.IsNullOrEmpty(builderOptions.PackageManifestFile))
                {
                    builderOptions.Logger.Error("No build manifest provided; the build command requires a .sdbuild manifest as input.");
                    return BuildResultCode.BuildError;
                }
                // Root package = the built project's own package (may not exist on disk; FullPath is still set)
                var projectSessionResult = new PackageSessionResult();
                var package = PackageSession.LoadFromBuildManifest(builderOptions.PackageManifestFile, projectSessionResult, sessionLoadParameters);
                projectSessionResult.CopyTo(builderOptions.Logger);
                if (projectSessionResult.HasErrors)
                    return BuildResultCode.BuildError;
                projectSession = projectSessionResult.Session;

                // The session leaves out the asset files of a type no package of the build registers: report them
                var unknownTypeResult = new LoggerResult();
                foreach (var sessionPackage in projectSession.Packages)
                {
                    if (sessionPackage.Container is not StandalonePackage { IsDependencyPackage: true })
                        StridePackageUpgrader.ReportAssetFilesOfUnknownType(sessionPackage, unknownTypeResult);
                }
                unknownTypeResult.CopyTo(builderOptions.Logger);
                if (unknownTypeResult.HasErrors)
                    return BuildResultCode.BuildError;

                // Setup variables
                var buildDirectory = builderOptions.BuildDirectory;
                var outputDirectory = builderOptions.OutputDirectory;

                // Redirect ApplicationCache to the build directory so shader caches are per-project
                ((FileSystemProvider)VirtualFileSystem.ApplicationCache).ChangeBasePath(Path.Combine(buildDirectory, "cache"));

                // Swap replaced assets' content in the build session, so that id- and URL-based
                // resolution (including compile-time content baking) use the replacement
                var selfPackages = GetSelfPackages(projectSession, package);
                if (!AssetReplacementAnalysis.TryCollect(package, selfPackages, builderOptions.Logger, out var assetReplacements))
                    return BuildResultCode.BuildError;
                AssetReplacementAnalysis.Substitute(assetReplacements);

                // Process game settings asset
                var gameSettingsAsset = package.GetGameSettingsAsset();
                if (gameSettingsAsset == null)
                {
                    builderOptions.Logger.Warning($"Could not find game settings asset at location [{GameSettingsAsset.GameSettingsLocation}]. Use a Default One");
                    gameSettingsAsset = GameSettingsFactory.Create();
                }

                // Create context
                context = new AssetCompilerContext
                {
                    Platform = builderOptions.Platform,
                    CompilationContext = typeof(AssetCompilationContext),
                    BuildConfiguration = builderOptions.ProjectConfiguration,
                    Package = package,
                };

                // Command line properties
                foreach (var property in builderOptions.Properties)
                    context.OptionProperties.Add(property.Key, property.Value);
                if (graphicsPlatform is { } platform)
                    context.SetGraphicsPlatform(platform);

                // Set current game settings
                context.SetGameSettingsAsset(gameSettingsAsset);

                // Builds the project
                var assetBuilder = new PackageCompiler(new RootPackageAssetEnumerator(package));
                assetBuilder.AssetCompiled += RegisterBuildStepProcessedHandler;

                context.Properties.Set(BuildAssetNode.VisitRuntimeTypes, true);
                var assetBuildResult = assetBuilder.Prepare(context);
                assetBuildResult.CopyTo(builderOptions.Logger);
                if (assetBuildResult.HasErrors)
                    return BuildResultCode.BuildError;

                // Capture crashes to the on-disk store, unless disabled: managed exceptions escaping a command,
                // plus native access violations (which kill the process) via the native fault handler. Slaves
                // isolate some commands into their own process, so hand the capture to the remote helper too:
                // it shares this run directory with each slave, which writes its crashes there for us to collect.
                crashCapture = new CompilerCrashCapture(builderOptions);
                // Record each native crash's faulting frame beside createdump's dump (Windows only; see the method),
                // with the asset whose command was running on the faulting thread.
                crashCapture.InstallNativeFaultRecorder(() => CompilerCrashCapture.Breadcrumb(CommandBuildStep.Current));

                // Setup the remote process build
                var remoteBuilderHelper = new PackageBuilderRemoteHelper(projectSession.AssemblyContainer, builderOptions,
                    crashCapture.Enabled ? () => crashCapture.EnsureRun().Directory : null);

                var indexName = $"index.{package.Meta.Name}.{builderOptions.Platform}";
                // Add runtime identifier (if any) to avoid clash when building multiple at the same time (this happens when using ExtrasBuildEachRuntimeIdentifier feature of MSBuild.Sdk.Extras)
                if (builderOptions.Properties.TryGetValue("RuntimeIdentifier", out var runtimeIdentifier))
                    indexName += $".{runtimeIdentifier}";
                if (builderOptions.ExtraCompileProperties != null && builderOptions.ExtraCompileProperties.TryGetValue("StrideGraphicsApi", out var graphicsApi))
                    indexName += $".{graphicsApi}";

                // Create the builder
                builder = new Builder(builderOptions.Logger, buildDirectory, indexName) { ThreadCount = builderOptions.ThreadCount, TryExecuteRemote = remoteBuilderHelper.TryExecuteRemote };

                builder.MonitorPipeNames.AddRange(builderOptions.MonitorPipeNames);

                if (crashCapture.Enabled)
                    builder.CommandFailed = crashCapture.Capture;

                // Add build steps generated by AssetBuilder
                builder.Root.Add(assetBuildResult.BuildSteps);

                // Run builder
                var result = builder.Run(Builder.Mode.Build);
                builder.WriteIndexFile(false);
                builder.WriteClosureFile();

                // An asset failed: stop before bundling (a partial build only throws a cryptic missing-asset error).
                if (result != BuildResultCode.Successful)
                    return result;

                // Fill list of bundles
                var bundlePacker = new BundlePacker();
                var bundleFiles = new List<string>();
                bundlePacker.Build(builderOptions.Logger, projectSession, package, indexName, outputDirectory, builder.DisableCompressionIds, context.GetCompilationMode() != CompilationMode.AppStore, bundleFiles);

                var aliasesFile = WriteContentAliases(builderOptions.Logger, projectSession, selfPackages, outputDirectory);

                if (builderOptions.MSBuildUpToDateCheckFileBase != null)
                    SaveBuildUpToDateFile(builderOptions.MSBuildUpToDateCheckFileBase, builderOptions.PackageFile, package, bundleFiles, aliasesFile);

                return result;
            }
            finally
            {
                builder?.Dispose();
                // Dispose the session (in order to unload assemblies)
                projectSession?.Dispose();
                context?.Dispose();

                // Make sure that MSBuild doesn't hold anything else
                VSProjectHelper.Reset();

                // After the build, do something with whatever crashed: pop the reporter (attended), send
                // headlessly (CI), or just leave the files on disk (unattended / save).
                HandleCapturedCrashes(crashCapture);
            }
        }

        // The graphics API of the effects (--compile-property:StrideGraphicsApi), or null for the default of the platform.
        // Checked before anything is loaded: an API this version doesn't know, or that the effects can't be compiled for here, is an error.
        private BuildResultCode GetGraphicsPlatform(out GraphicsPlatform? graphicsPlatform)
        {
            graphicsPlatform = null;
            if (builderOptions.ExtraCompileProperties == null || !builderOptions.ExtraCompileProperties.TryGetValue("StrideGraphicsApi", out var graphicsApi) || graphicsApi.Length == 0)
                return BuildResultCode.Successful;

            var name = Enum.GetNames<GraphicsPlatform>().FirstOrDefault(x => string.Equals(x, graphicsApi, StringComparison.OrdinalIgnoreCase));
            if (name == null)
            {
                builderOptions.Logger.Error($"Unknown graphics API '{graphicsApi}' (StrideGraphicsApi): this version of Stride knows {string.Join(", ", Enum.GetNames<GraphicsPlatform>())}.");
                return BuildResultCode.CommandLineError;
            }

            var platform = Enum.Parse<GraphicsPlatform>(name);
            if (!EffectCompiler.CanCompile(platform, out var reason))
            {
                builderOptions.Logger.Error($"The assets can't be compiled for {name}: {reason}");
                return BuildResultCode.BuildError;
            }

            graphicsPlatform = platform;
            return BuildResultCode.Successful;
        }

        // Decides what to do with the build's captured crashes: spawn the reporter, send them, or leave them.
        private void HandleCapturedCrashes(CompilerCrashCapture crashCapture)
        {
            try
            {
                crashCapture?.HandleRun(builderOptions.Logger);
            }
            catch (Exception e)
            {
                builderOptions.Logger.Warning($"Crash reporting failed: {e.Message}");
            }
        }

        /// <summary>
        /// The built game's own packages: the root package, plus non-dependency packages owning
        /// GameSettings (the chain package when the root is a platform head).
        /// </summary>
        private static HashSet<Package> GetSelfPackages(PackageSession projectSession, Package rootPackage)
        {
            var selfPackages = new HashSet<Package> { rootPackage };
            foreach (var sessionPackage in projectSession.Packages)
            {
                if (sessionPackage.Container is not StandalonePackage { IsDependencyPackage: true }
                    && sessionPackage.Assets.Any(a => a.Asset is GameSettingsAsset))
                    selfPackages.Add(sessionPackage);
            }
            return selfPackages;
        }

        /// <summary>
        /// Writes the bare-to-rooted URL alias table (data/db/aliases) implementing using
        /// semantics: self namespaces are implicitly in scope, others enter via declared usings or
        /// their own global-using declaration. Self wins bare-name collisions; colliding imports
        /// get no alias.
        /// </summary>
        private static string WriteContentAliases(ILogger logger, PackageSession projectSession, HashSet<Package> selfPackages, string outputDirectory)
        {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            var selfAliases = new HashSet<string>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scopedPackage in projectSession.Packages.OrderBy(p => selfPackages.Contains(p) ? 0 : 1))
            {
                if (scopedPackage.Container.AssetNamespace is not { } assetNamespace)
                    continue;
                var isSelf = selfPackages.Contains(scopedPackage);
                if (!isSelf && !projectSession.AssetNamespaceUsings.Contains(assetNamespace))
                    continue;

                var namespaceRoot = "/" + assetNamespace;
                foreach (var assetItem in scopedPackage.Assets)
                {
                    if (!assetItem.Location.IsAbsolute)
                        continue;
                    var canonical = assetItem.Location.FullPath;
                    var bare = assetItem.Location.MakeRelative(namespaceRoot).FullPath;
                    if (ambiguous.Contains(bare))
                        continue;
                    if (aliases.TryGetValue(bare, out var existing))
                    {
                        if (existing == canonical)
                            continue;
                        if (selfAliases.Contains(bare))
                        {
                            logger.Warning($"Bare asset URL [{bare}] resolves to the game's own [{existing}]; qualify [{canonical}] explicitly to load it.");
                        }
                        else
                        {
                            aliases.Remove(bare);
                            ambiguous.Add(bare);
                            logger.Warning($"Bare asset URL [{bare}] is ambiguous between [{existing}] and [{canonical}]; qualify it explicitly.");
                        }
                        continue;
                    }
                    aliases.Add(bare, canonical);
                    if (isSelf)
                        selfAliases.Add(bare);
                }
            }

            // Always written (empty when no aliases) so it can be tracked as a build output
            var aliasesFile = Path.Combine(outputDirectory, "db", "aliases");
            Directory.CreateDirectory(Path.GetDirectoryName(aliasesFile));
            File.WriteAllLines(aliasesFile, aliases.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}|{x.Value}"));
            return aliasesFile;
        }

        private void SaveBuildUpToDateFile(string msbuildUpToDateCheckFileBase, string packageFile, Package rootPackage, List<string> bundleFiles, string aliasesFile)
        {
            var inputs = new List<string>();
            var outputs = new List<string>();

            // Namespace and usings declarations live only in the manifests (rewritten on change only,
            // so timestamps are stable)
            foreach (var manifest in rootPackage.Session.LoadedBuildManifests)
                inputs.Add(new UFile(manifest).ToOSPath());

            // The built package's user settings go into the built game settings (effect compilation mode, recorded effects).
            // The file can exist without its sdpkg (implicit package). Tracked through a wildcard, as an implicit sdpkg below:
            // it expands to the file when it exists, and the file appearing or going away changes the expanded list.
            if (rootPackage.FullPath is not null)
                inputs.Add(Path.Combine(rootPackage.FullPath.GetFullDirectory().ToOSPath(), "*" + Package.PackageFileExtension + PackageUserSettings.SettingsExtension));

            // List asset folders from projects
            foreach (var package in rootPackage.Session.Packages)
            {
                // An implicit package (from csproj, no sdpkg yet) is tracked through a wildcard: the
                // targets re-expand wildcards each build and diff the expanded list, so the sdpkg
                // appearing (e.g. the editor writing a platform head's first root asset) triggers a
                // rebuild, whereas a missing literal path never would.
                if (File.Exists(package.FullPath))
                    inputs.Add(package.FullPath.ToOSPath());
                else if (package.FullPath is not null)
                    inputs.Add(Path.Combine(package.FullPath.GetFullDirectory().ToOSPath(), "*" + Package.PackageFileExtension));

                // TODO: optimization: for nuget packages, directly use sha512 file rather than individual assets for faster checking

                // List assets
                foreach (var assetFolder in package.AssetFolders)
                {
                    if (Directory.Exists(assetFolder.Path))
                        inputs.Add(assetFolder.Path.ToOSPath() + "/**/*.*".Replace('/', Path.DirectorySeparatorChar));
                }

                // List project assets
                foreach (var assetItem in package.Assets)
                {
                    // Note: we skip .cs files, only serialization code hash should hopefully be enough (otherwise it would skip fast path at each code change)
                    // Let's see if it's robust enough or if some more data need to be hashed or files added
                    if (assetItem.Asset is IProjectAsset && !(assetItem.Asset is Stride.Assets.Scripts.ScriptSourceFileAsset))
                    {
                        // Make sure it is not already covered by one of the previously registered asset folders
                        if (!package.AssetFolders.Any(assetFolder => assetFolder.Path.Contains(assetItem.FullPath)))
                            inputs.Add(assetItem.FullPath.ToOSPath());
                    }
                }

                // Hash serialization code
                if (package.Container is SolutionProject project
                    && project.AssemblyProcessorSerializationHashFile != null
                    && File.Exists(project.AssemblyProcessorSerializationHashFile))
                {
                    inputs.Add(project.AssemblyProcessorSerializationHashFile);
                }

                // The assemblies of a NuGet dependency: in a source checkout, its build output, which changes with no change in the game
                if (package.Container is StandalonePackage { IsDependencyPackage: true } dependency)
                    inputs.AddRange(dependency.Assemblies);
            }

            // List input files
            foreach (var inputObject in builder.Root.InputObjects)
            {
                if (inputObject.Key.Type == UrlType.File)
                {
                    inputs.Add(new UFile(inputObject.Key.Path).ToOSPath());
                }
            }

            foreach (var bundleFile in bundleFiles)
            {
                outputs.Add(bundleFile);
            }
            outputs.Add(aliasesFile);

            // Read by the up-to-date check of Stride.AssetCompiler.targets
            File.WriteAllLines(msbuildUpToDateCheckFileBase + ".inputs", inputs, Encoding.UTF8);
            File.WriteAllLines(msbuildUpToDateCheckFileBase + ".outputs", outputs, Encoding.UTF8);
        }

        private void RegisterBuildStepProcessedHandler(object sender, AssetCompiledArgs e)
        {
            if (e.Result.BuildSteps == null)
                return;

            foreach (var buildStep in e.Result.BuildSteps.EnumerateRecursively())
            {
                buildStep.Tag = e.Asset;
                buildStep.StepProcessed += BuildStepProcessed;
            }
        }

        private void BuildStepProcessed(object sender, BuildStepEventArgs e)
        {
            var assetItem = (AssetItem)e.Step.Tag;
            var assetRef = assetItem.ToReference();
            var project = assetItem.Package;
            var assetFile = assetItem.FullPath.ToOSPath();
            var stepLogger = e.Step.Logger;
            // TODO: Big review of the log infrastructure of CompilerApp & BuildEngine!
            if (stepLogger != null)
            {
                // Attach the asset file so the console can print a navigable origin; a message that already
                // has one keeps it, along with its position.
                foreach (var message in stepLogger.Messages.Where(x => x.IsAtLeast(LogMessageType.Warning)))
                {
                    builderOptions.Logger.Log(message is AssetLogMessage { File.Length: > 0 } ? message : AssetLogMessage.From(project, assetRef, message, assetFile));
                }
            }
            var (type, code) = e.Step.Status switch
            {
                // This case should never happen
                ResultStatus.NotProcessed => (LogMessageType.Fatal, AssetMessageCode.InternalCompilerError),
                ResultStatus.Successful => (LogMessageType.Verbose, AssetMessageCode.CompilationSucceeded),
                ResultStatus.Failed => (LogMessageType.Error, AssetMessageCode.CompilationFailed),
                ResultStatus.Cancelled => (LogMessageType.Verbose, AssetMessageCode.CompilationCancelled),
                ResultStatus.NotTriggeredWasSuccessful => (LogMessageType.Verbose, AssetMessageCode.AssetUpToDate),
                ResultStatus.NotTriggeredPrerequisiteFailed => (LogMessageType.Error, AssetMessageCode.PrerequisiteFailed),
                _ => throw new ArgumentOutOfRangeException(),
            };
            builderOptions.Logger.Log(new AssetLogMessage(project, assetRef, type, code, assetRef.Location) { File = assetFile });
            e.Step.StepProcessed -= BuildStepProcessed;
        }

        private static void RegisterRemoteLogger(NpClient<IProcessBuilderRemote> processBuilderRemote)
        {
            // The pipe might be broken while we try to output log, so let's try/catch the call to prevent program for crashing here (it should crash at a proper location anyway if the pipe is broken/closed)
            // ReSharper disable EmptyGeneralCatchClause
            GlobalLogger.GlobalMessageLogged += logMessage =>
            {
                try
                {
                    var assetMessage = logMessage as AssetLogMessage;
                    var message = assetMessage != null ? new AssetSerializableLogMessage(assetMessage) : new SerializableLogMessage((LogMessage)logMessage);

                    processBuilderRemote.Proxy.ForwardLog(message);
                }
                catch
                {
                }
            };
            // ReSharper restore EmptyGeneralCatchClause
        }

        private BuildResultCode BuildSlave()
        {
            // Mount build path
            ((FileSystemProvider)VirtualFileSystem.ApplicationData).ChangeBasePath(builderOptions.BuildDirectory);
            ((FileSystemProvider)VirtualFileSystem.ApplicationCache).ChangeBasePath(Path.Combine(builderOptions.BuildDirectory, "cache"));

            VirtualFileSystem.CreateDirectory(VirtualFileSystem.ApplicationDatabasePath);

            // Open ServiceWire Client Channel
            using (var client = new NpClient<IProcessBuilderRemote>(new NpEndPoint(builderOptions.SlavePipe), new StrideServiceWireSerializer()))
            {
                RegisterRemoteLogger(client);

                // Make sure to laod all assemblies containing serializers
                // TODO: Review how costly it is to do so, and possibily find a way to restrict what needs to be loaded (i.e. only app plugins?)
                foreach (var assemblyLocation in client.Proxy.GetAssemblyContainerLoadedAssemblies())
                {
                    AssemblyContainer.Default.LoadAssemblyFromPath(assemblyLocation, builderOptions.Logger);
                }

                // Create scheduler
                var scheduler = new Scheduler();

                var status = ResultStatus.NotProcessed;

                // Schedule command
                string buildPath = builderOptions.BuildDirectory;

                Builder.OpenObjectDatabase(buildPath, VirtualFileSystem.ApplicationDatabaseIndexName);

                var logger = builderOptions.Logger;

                // Capture this slave's managed command failures into the master's shared run directory when the
                // master asked for it; the master collects and reports them at the end. Native crashes are captured
                // by the runtime's createdump, armed via the environment the slave inherits from the master.
                var crashCapture = string.IsNullOrEmpty(builderOptions.CrashRunDirectory) ? null : CompilerCrashCapture.ForSlave(builderOptions);
                // Record native fault frames beside createdump's dumps (Windows), named after this slave's one
                // command (the asset itself is only known on the master's side, as for managed failures).
                Command command = null;
                crashCapture?.InstallNativeFaultRecorder(() => CompilerCrashCapture.Breadcrumb(command, asset: null));

                MicroThread microthread = scheduler.Add(async () =>
                {
                    // Deserialize command and parameters
                    command = client.Proxy.GetCommandToExecute();

                    // Run command
                    var inputHashes = FileVersionTracker.GetDefault();
                    var builderContext = new BuilderContext(inputHashes, null);

                    var commandContext = new RemoteCommandContext(client.Proxy, command, builderContext, logger);
                    MicrothreadLocalDatabases.MountDatabase(commandContext.GetOutputObjectsGroups());
                    command.PreCommand(commandContext);
                    status = await command.DoCommand(commandContext);
                    command.PostCommand(commandContext, status);

                    // Returns result to master builder
                    client.Proxy.RegisterResult(commandContext.ResultEntry);
                });

                while (true)
                {
                    scheduler.Run();

                    // Exit loop if no more micro threads
                    lock (scheduler.MicroThreads)
                    {
                        if (!scheduler.MicroThreads.Any())
                            break;
                    }

                    Thread.Sleep(0);
                }

                // Rethrow any exception that happened in microthread
                if (microthread.Exception != null)
                {
                    crashCapture?.CaptureCommand(command, microthread.Exception);
                    builderOptions.Logger.Fatal(microthread.Exception.ToString());
                    return BuildResultCode.BuildError;
                }

                if (status == ResultStatus.Successful || status == ResultStatus.NotTriggeredWasSuccessful)
                    return BuildResultCode.Successful;

                return BuildResultCode.BuildError;
            }
        }

        /// <summary>
        /// Cancels this build.
        /// </summary>
        /// <returns><c>true</c> if the build was cancelled, <c>false</c> otherwise.</returns>
        public bool Cancel()
        {
            if (builder != null && builder.IsRunning)
            {
                builder.CancelBuild();
                return true;
            }
            return false;
        }
    }

    public class PackageBuilderRemoteHelper
    {
        private readonly AssemblyContainer assemblyContainer;
        private readonly PackageBuilderOptions builderOptions;
        // Ensures and returns the master's shared crash run directory (null when crash capture is off), so each
        // spawned slave can be pointed at it to write its own crashes there.
        private readonly Func<string> ensureCrashDirectory;
        private int spawnedProcessCount;

        public PackageBuilderRemoteHelper(AssemblyContainer assemblyContainer, PackageBuilderOptions builderOptions, Func<string> ensureCrashDirectory = null)
        {
            this.assemblyContainer = assemblyContainer;
            this.builderOptions = builderOptions;
            this.ensureCrashDirectory = ensureCrashDirectory;
        }

        public async Task<ResultStatus> TryExecuteRemote(Command command, BuilderContext builderContext, IExecuteContext executeContext, LocalCommandContext commandContext)
        {
            while (!CanSpawnParallelProcess())
            {
                await Task.Delay(1, command.CancellationToken);
            }

            var address = "Stride/CompilerApp/PackageBuilderApp/" + Guid.NewGuid();
            var arguments = new List<string> { "build", $"--slave={address}", $"--build-path={builderOptions.BuildDirectory}" };

            // Let the slave capture its own crashes (managed exceptions and native access violations) into our
            // shared run directory, so a crash in an isolated command isn't lost when the slave process dies.
            var crashDir = ensureCrashDirectory?.Invoke();
            if (!string.IsNullOrEmpty(crashDir))
                arguments.Add($"--crash-dir={crashDir}");

            // Start ServiceWire pipe for communication with process
            var processBuilderRemote = new ProcessBuilderRemote(assemblyContainer, commandContext, command);
            var host = new NpHost(address,null,null, new StrideServiceWireSerializer());
            host.AddService<IProcessBuilderRemote>(processBuilderRemote);

            // The slave loads what we load, so it runs on our runtime: our apphost, or the muxer we were re-executed through.
            var startInfo = DotNetHostSelector.SiblingStartInfo(typeof(PackageBuilder).Assembly.Location, arguments);
            startInfo.WorkingDirectory = Environment.CurrentDirectory;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;

            host.Open();

            var output = new List<string>();

            var process = new Process { StartInfo = startInfo };
            process.Start();
            process.OutputDataReceived += (_, args) => LockProcessAndAddDataToList(process, output, args);
            process.ErrorDataReceived += (_, args) => LockProcessAndAddDataToList(process, output, args);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Note: we don't want the thread to schedule another job since the CPU core will be in use by the process, so we do a blocking WaitForExit.
            process.WaitForExit();

            host.Close();

            NotifyParallelProcessEnded();

            if (process.ExitCode != 0)
            {
                executeContext.Logger.Error($"Remote command crashed with output:{Environment.NewLine}{string.Join(Environment.NewLine, output)}");
            }

            if (processBuilderRemote.Result != null)
            {
                // Register results back locally
                foreach (var outputObject in processBuilderRemote.Result.OutputObjects)
                {
                    commandContext.RegisterOutput(outputObject.Key, outputObject.Value);
                }

                // Register log messages
                foreach (var logMessage in processBuilderRemote.Result.LogMessages)
                {
                    commandContext.Logger.Log(logMessage);
                }

                // Register tags
                foreach (var tag in processBuilderRemote.Result.TagSymbols)
                {
                    commandContext.AddTag(tag.Key, tag.Value);
                }
            }

            return command.CancellationToken.IsCancellationRequested ? ResultStatus.Cancelled : (process.ExitCode == 0 ? ResultStatus.Successful : ResultStatus.Failed);
        }

        public bool CanSpawnParallelProcess()
        {
            if (Interlocked.Increment(ref spawnedProcessCount) > builderOptions.ThreadCount)
            {
                Interlocked.Decrement(ref spawnedProcessCount);
                return false;
            }
            return true;
        }

        public void NotifyParallelProcessEnded()
        {
            Interlocked.Decrement(ref spawnedProcessCount);
        }


        private static void LockProcessAndAddDataToList(Process process, List<string> output, DataReceivedEventArgs args)
        {
            if (!string.IsNullOrEmpty(args.Data))
            {
                lock (process)
                {
                    output.Add(args.Data);
                }
            }
        }
    }
}
