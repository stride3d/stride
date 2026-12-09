// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Versioning;

namespace Stride.Core.Assets;

public static partial class NuGetAssemblyResolver
{
    /// <summary>The folder whose NuGet settings the restore reads, as a build of a project there does: set by the asset compiler targets to the project's folder.</summary>
    /// <remarks>Without it, only the settings of the user and of the machine apply.</remarks>
    public const string SettingsRootEnv = "STRIDE_NUGET_SETTINGS_ROOT";

    public static readonly string DevSource = Path.Combine("stride", "nugetdev");
#if STRIDE_NUGET_RESOLVER_UI
    public static string AvaloniaVersion = string.Empty;
#endif

    static bool assembliesResolved;
    static readonly object assembliesLock = new();
    static Dictionary<string, string>? assemblyNameToPath;

    /// <summary>
    /// Gets or sets the folder that the resolved assemblies are copied to and loaded from, or <see langword="null"/> to load them where the restore found them.
    /// </summary>
    /// <remarks>
    /// A process that keeps running sets it before its first assembly resolution, so that it locks neither the NuGet cache nor the build output of a checkout (dev-redirect packages).
    /// No other process may use the folder. Native libraries aren't copied: a loaded one keeps its file locked.
    /// </remarks>
    public static string? AssemblyCopyFolder { get; set; }

    public static void DisableAssemblyResolve()
    {
        assembliesResolved = true;
    }

    /// <summary>
    /// Set up an Assembly resolver which on first missing Assembly runs Nuget resolver over <paramref name="packageName"/>.
    /// </summary>
    /// <param name="packageName">Name of the root package for NuGet resolution.</param>
    /// <param name="packageVersion">Package version.</param>
    public static void SetupNuGet(string targetFramework, string packageName, string packageVersion)
    {
        SetupNuGet([(targetFramework, packageName, packageVersion)]);
    }

    public static void SetupNuGet(List<(string targetFramework, string packageName, string packageVersion)> packagesConfigs)
    {
        if (packagesConfigs.Count == 0) return;

        // Launch-time graphics API (one live API per process); shared by both host layouts.
        // Local build: wire the subfolder resolver before the deps.json early-return below. No-op on flat.
        var selectedGraphicsApi = GraphicsApiHostResolver.Setup(GraphicsApiSelector.Resolve());

        // Make sure our nuget local store is added to nuget config
        var executingPath = Assembly.GetExecutingAssembly().Location;
        var folder = Path.GetDirectoryName(executingPath);
        var devSourcePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), DevSource);

        while (folder != null)
        {
            // Stride source checkout root
            if (File.Exists(Path.Combine(folder, "Stride.slnx")) && Directory.Exists(Path.Combine(folder, "sources")))
            {
                var settings = Settings.LoadDefaultSettings(null);

                Directory.CreateDirectory(devSourcePath);
                CheckPackageSource(settings, "Stride Dev", devSourcePath);

                settings.SaveToDisk();
                break;
            }
            folder = Path.GetDirectoryName(folder);
        }

        // Sibling .deps.json present = standard .NET app layout (source-tree bin/, dev-redirected
        // install): the host's own probing already resolves transitive deps, our restore would be
        // redundant. Only the NuGet-cache pack path (no deps.json) needs the restore handler.
        var entryPath = Assembly.GetEntryAssembly()?.Location;
        if (entryPath != null && File.Exists(Path.ChangeExtension(entryPath, ".deps.json")))
            return;

        // Note: we perform nuget restore inside the assembly resolver rather than top level module ctor (otherwise it freezes)
        // The default context's resolver: a load context that falls back to the default one (a session's package
        // assemblies) gets the host's copy from here before trying its own files
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (_, aname) =>
        {
            if (!assembliesResolved)
            {
                lock (assembliesLock)
                {
                    // Note: using NuGet will try to recursively resolve NuGet.*.resources.dll, so set assembliesResolved right away so that it bypasses everything
                    assembliesResolved = true;

                    var logger = new Logger();

#if STRIDE_NUGET_RESOLVER_UI
                    var avaloniaLoaded = new TaskCompletionSource();
                    var dialogNotNeeded = new TaskCompletionSource();
                    var dialogClosed = new TaskCompletionSource();

                    // We need to make sure Avalonia has been restored before we can display the UI.
                    const string AvaloniaPackageName = "Avalonia.Desktop";
                    var i = 0;
                    packagesConfigs.Insert(i++, (packagesConfigs[0].targetFramework, "Stride.Core", packagesConfigs[0].packageVersion));
                    packagesConfigs.Insert(i++, (packagesConfigs[0].targetFramework, "Avalonia.Themes.Fluent", AvaloniaVersion));
                    packagesConfigs.Insert(i++, (packagesConfigs[0].targetFramework, AvaloniaPackageName, AvaloniaVersion));

                    var stopwatch = Stopwatch.StartNew();
                    var newWindowThread = new Thread(() =>
                    {
                        avaloniaLoaded.Task.Wait();
                        Thread.Sleep(Math.Max(0, 500 - (int)stopwatch.ElapsedMilliseconds));
                        // Display splash screen after a 500 msec (when NuGet takes some time to restore)
                        if (!dialogNotNeeded.Task.IsCompleted)
                        {
                            ResolverUILauncher.Run(dialogNotNeeded, dialogClosed, logger);
                        }
                    });
                    if (OperatingSystem.IsWindows())
                    {
                        newWindowThread.SetApartmentState(ApartmentState.STA);
                    }
                    newWindowThread.IsBackground = true;
                    newWindowThread.Start();
#endif

                    var previousSynchronizationContext = SynchronizationContext.Current;
                    try
                    {
                        // Since we execute restore synchronously, we don't want any surprise concerning synchronization context (i.e. Avalonia one doesn't work with this)
                        SynchronizationContext.SetSynchronizationContext(null);

                        foreach (var (targetFramework, packageName, packageVersion) in packagesConfigs)
                        {
                            // Parse current TFM
                            var nugetFramework = NuGetFramework.Parse(targetFramework);

                            // Only allow this specific version
                            var versionRange = new VersionRange(new NuGetVersion(packageVersion), true, new NuGetVersion(packageVersion), true);
                            var (request, result) = RestoreHelper.Restore(logger, nugetFramework, RuntimeInformation.RuntimeIdentifier, packageName, versionRange,
                                Environment.GetEnvironmentVariable(SettingsRootEnv));
                            if (!result.Success)
                            {
                                var diagnostics = string.Join(Environment.NewLine,
                                    logger.Logs
                                        .Where(l => l.Level >= LogLevel.Warning)
                                        .Select(l => $"  [{l.Level}] {l.Message}"));
                                throw new InvalidOperationException(
                                    $"Could not restore NuGet packages for {packageName} {packageVersion} ({targetFramework}).{Environment.NewLine}{diagnostics}");
                            }

                            // The packages folder this restore used, NuGet config included: the crash reporter is one of
                            // the packages it put there, and Stride.CrashReport finds it through this variable (it reads
                            // no NuGet config itself, so as not to load NuGet in a crashing process).
                            Environment.SetEnvironmentVariable("STRIDE_NUGET_PACKAGES", request.PackagesDirectory);

                            // Deployed path: pick the selected API's subfolder per package (null -> platform default).
                            var assemblies = RestoreHelper.ListAssemblies(result.LockFile, selectedGraphicsApi);

                            // Create a dictionary by assembly name
                            // note: we ignore case as filename might not be properly matching assembly name casing
                            assemblyNameToPath ??= new(StringComparer.OrdinalIgnoreCase);
                            foreach (var assembly in assemblies)
                            {
                                var extension = Path.GetExtension(assembly).ToLowerInvariant();
                                if (extension != ".dll")
                                    continue;
                                var assemblyName = Path.GetFileNameWithoutExtension(assembly);
                                // Ignore duplicates (however, make sure it's the same version otherwise display a warning)
                                if (assemblyNameToPath.TryGetValue(assemblyName, out var otherAssembly))
                                {
                                    if (!FileContentIsSame(new FileInfo(otherAssembly), new FileInfo(assembly)))
                                        logger.LogWarning($"Assembly {assemblyName} found in two locations with different content: {assembly} and {otherAssembly}");
                                    continue;
                                }
                                assemblyNameToPath.Add(assemblyName, assembly);
                            }

                            // Register the native libraries
                            var nativeLibs = RestoreHelper.ListNativeLibs(result.LockFile);
                            RegisterNativeDependencies(assemblyNameToPath, nativeLibs);

                            // The D3D12 Agility SDK is a native-only package: D3D12Runtime (Stride.Graphics) loads it from here
                            if (RestoreHelper.FindPackagePath(result.LockFile, "Microsoft.Direct3D.D3D12") is { } agilitySDKPackage)
                            {
                                var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
                                AppContext.SetData("Stride.Graphics.D3D12AgilitySDKPath", Path.Combine(agilitySDKPackage, "build", "native", "bin", architecture));
                            }

#if STRIDE_NUGET_RESOLVER_UI
                            if (packageName == AvaloniaPackageName)
                            {
                                LoadNativeDependencies(assemblyNameToPath, nativeLibs);
                                avaloniaLoaded.TrySetResult();
                            }
#endif
                        }
                    }
                    catch (Exception e)
                    {
#if STRIDE_NUGET_RESOLVER_UI
                        logger.LogError($"Error restoring NuGet packages: {e}");
                        dialogClosed.Task.Wait();
#else
                        // Display log in console
                        var logText = $@"Error restoring NuGet packages!

==== Exception details ====

{e}

==== Log ====

{string.Join(Environment.NewLine, logger.Logs.Select(x => $"[{x.Level}] {x.Message}"))}
";
                        Console.WriteLine(logText);
#endif
                        Environment.Exit(1);
                    }
                    finally
                    {
#if STRIDE_NUGET_RESOLVER_UI
                        dialogNotNeeded.TrySetResult();
#endif
                        SynchronizationContext.SetSynchronizationContext(previousSynchronizationContext);
                    }
                }
            }

            if (assemblyNameToPath != null)
            {
                if (aname.Name!.StartsWith("Microsoft.Build", StringComparison.Ordinal) && aname.Name != "Microsoft.Build.Locator")
                    return null;

                if (assemblyNameToPath.TryGetValue(aname.Name, out var assemblyPath))
                {
                    return LoadAssembly(assemblyPath);
                }
            }
            return null;
        };
    }

    /// <summary>
    /// Loads an assembly that the restore found, from a copy in <see cref="AssemblyCopyFolder"/> when it is set.
    /// </summary>
    static Assembly LoadAssembly(string assemblyPath)
    {
        return Assembly.LoadFrom(AssemblyCopyFolder is { } folder ? CopyAssembly(assemblyPath, folder) : assemblyPath);
    }

    /// <summary>
    /// Copies an assembly and its symbols to <paramref name="folder"/>, unless the copy is already there.
    /// </summary>
    /// <returns>The path of the copy, or of <paramref name="assembly"/> if it couldn't be copied.</returns>
    static string CopyAssembly(string assembly, string folder)
    {
        var source = new FileInfo(assembly);
        var copy = new FileInfo(Path.Combine(folder, source.Name));
        try
        {
            // A copy keeps the write time of its source
            if (!copy.Exists || copy.Length != source.Length || copy.LastWriteTimeUtc != source.LastWriteTimeUtc)
            {
                Directory.CreateDirectory(folder);
                source.CopyTo(copy.FullName, overwrite: true);
                var symbols = Path.ChangeExtension(source.FullName, ".pdb");
                if (File.Exists(symbols))
                    File.Copy(symbols, Path.ChangeExtension(copy.FullName, ".pdb"), overwrite: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return assembly;
        }

        return copy.FullName;
    }

    static bool FileContentIsSame(FileInfo file1, FileInfo file2)
    {
        if (file1.Length != file2.Length)
            return false;

        // Assume same size and same modified time means it's the same file
        if (file1.LastWriteTimeUtc == file2.LastWriteTimeUtc)
            return true;

        // Otherwise, full file compare
        using var fs1 = file1.OpenRead();
        using var fs2 = file2.OpenRead();
        for (int i = 0; i < file1.Length; i++)
        {
            if (fs1.ReadByte() != fs2.ReadByte())
                return false;
        }
        return true;
    }

    private static void RemoveSources(ISettings settings, string prefixName)
    {
        var packageSources = settings.GetSection("packageSources");
        if (packageSources != null)
        {
            foreach (var packageSource in packageSources.Items.OfType<SourceItem>().ToList())
            {
                if (packageSource.Key.StartsWith(prefixName, StringComparison.Ordinal))
                {
                    // Remove entry from packageSources
                    settings.Remove("packageSources", packageSource);
                }
            }
        }
    }

    private static void CheckPackageSource(ISettings settings, string name, string url)
    {
        settings.AddOrUpdate("packageSources", new SourceItem(name, url));
    }

    /// <summary>
    /// Registers the listed native libs in Stride.Core.NativeLibraryHelper using reflection to avoid a compile time dependency on Stride.Core
    /// </summary>
    private static void RegisterNativeDependencies(Dictionary<string, string> assemblyNameToPath, List<string> nativeLibs)
    {
        var strideCoreAssembly = LoadAssembly(assemblyNameToPath["Stride.Core"])
            ?? throw new InvalidOperationException("Couldn't find assembly 'Stride.Core' in restored packages");
        var nativeLibraryHelperType = strideCoreAssembly.GetType("Stride.Core.NativeLibraryHelper")
            ?? throw new InvalidOperationException($"Couldn't find type 'Stride.Core.NativeLibraryHelper' in {strideCoreAssembly}");
        var registerDependencyMethod = nativeLibraryHelperType.GetMethod("RegisterDependency")
            ?? throw new InvalidOperationException($"Couldn't find method 'RegisterDependency' in {nativeLibraryHelperType}");
        foreach (var lib in nativeLibs)
            registerDependencyMethod.Invoke(null, [lib]);
    }

    /// <summary>
    /// Loads the listed native libs in Stride.Core.NativeLibraryHelper using reflection to avoid a compile time dependency on Stride.Core
    /// </summary>
    private static void LoadNativeDependencies(Dictionary<string, string> assemblyNameToPath, List<string> nativeLibs)
    {
        var strideCoreAssembly = LoadAssembly(assemblyNameToPath["Stride.Core"])
            ?? throw new InvalidOperationException("Couldn't find assembly 'Stride.Core' in restored packages");
        var nativeLibraryHelperType = strideCoreAssembly.GetType("Stride.Core.NativeLibraryHelper")
            ?? throw new InvalidOperationException($"Couldn't find type 'Stride.Core.NativeLibraryHelper' in {strideCoreAssembly}");
        var preloadLibraryMethod = nativeLibraryHelperType.GetMethod("PreloadLibrary")
            ?? throw new InvalidOperationException($"Couldn't find method 'PreloadLibrary' in {nativeLibraryHelperType}");
        foreach (var lib in nativeLibs)
        {
            var libName = Path.GetFileNameWithoutExtension(lib);
            preloadLibraryMethod.Invoke(null, [libName, null]);
        }
    }

    public class Logger : ILogger
    {
        private readonly object logLock = new();
        private Action<LogLevel, string>? action;
        public List<(LogLevel Level, string Message)> Logs { get; } = [];

        public void SetupLogAction(Action<LogLevel, string> action)
        {
            lock (logLock)
            {
                this.action = action;
                foreach (var (Level, Message) in Logs)
                    action.Invoke(Level, Message);
            }
        }

        public void LogDebug(string data)
        {
            Log(LogLevel.Debug, data);
        }

        public void LogVerbose(string data)
        {
            Log(LogLevel.Verbose, data);
        }

        public void LogInformation(string data)
        {
            Log(LogLevel.Information, data);
        }

        public void LogMinimal(string data)
        {
            Log(LogLevel.Minimal, data);
        }

        public void LogWarning(string data)
        {
            Log(LogLevel.Warning, data);
        }

        public void LogError(string data)
        {
            Log(LogLevel.Error, data);
        }

        public void LogInformationSummary(string data)
        {
            Log(LogLevel.Information, data);
        }

        public void LogErrorSummary(string data)
        {
            Log(LogLevel.Error, data);
        }

        public void Log(LogLevel level, string data)
        {
            lock (logLock)
            {
                Debug.WriteLine($"[{level}] {data}");
                Logs.Add((level, data));
                action?.Invoke(level, data);
            }
        }

        public Task LogAsync(LogLevel level, string data)
        {
            Log(level, data);
            return Task.CompletedTask;
        }

        public void Log(ILogMessage message)
        {
            Log(message.Level, message.Message);
        }

        public Task LogAsync(ILogMessage message)
        {
            Log(message);
            return Task.CompletedTask;
        }
    }
}
