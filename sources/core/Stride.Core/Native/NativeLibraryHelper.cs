// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// Uncomment the following line to enable debug logging for native library loading
//#define DEBUG_NATIVE_LOADING

using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Stride.Core;

/// <summary>
///   Provides helper methods for locating, preloading, registering, and unloading
///   native libraries and executables across different platforms.
/// </summary>
/// <remarks>
///   <see cref="NativeLibraryHelper"/> is designed to support scenarios where managed assemblies
///   depend on platform-specific native binaries, such as when distributing .NET assemblies
///   with associated CPU-architecture-specific libraries.
///   It abstracts the complexity of locating and loading these native libraries from
///   various runtime and environment-specific locations, and ensures that libraries are
///   loaded and unloaded in a thread-safe manner.
///   <para/>
///   Methods in this class are particularly useful for applications that need to dynamically resolve
///   and manage native dependencies at runtime, such as plugins or cross-platform frameworks.
/// </remarks>
public static partial class NativeLibraryHelper
{
    // Map of loaded libraries to their handles
    private static readonly Dictionary<string, nint> loadedLibraries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock loadedLibrariesLock = new();
    private static readonly HashSet<string> registeredDirectories = new(StringComparer.OrdinalIgnoreCase);
    // Registered directories searched only when a library is asked for (see RegisterDependenciesFrom)
    private static readonly List<string> flatDirectories = [];
    private static bool globalResolverRegistered;
#if STRIDE_PLATFORM_DESKTOP
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Runtime.Loader.AssemblyLoadContext, object> resolvedLoadContexts = new();
#endif

    private static readonly Dictionary<string, string> nativeDependenciesWithoutExtensions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> nativeDependenciesWithExtensions = new(StringComparer.OrdinalIgnoreCase);

    // The expected library extension for the current platform.
    // iOS statically links everything via [DllImport("__Internal")] so the
    // PreloadLibrary code path is #if'd out; ".a" / "ios" just keep the
    // field initializers from throwing at type load.
    private static readonly string libExtension = Platform.Type switch
    {
        PlatformType.Windows => ".dll",
        PlatformType.Linux or PlatformType.Android => ".so",
        PlatformType.macOS => ".dylib",
        PlatformType.iOS => ".a",

        _ => throw new PlatformNotSupportedException()
    };

    // The expected RID platform name for the current platform (used in NuGet runtimes folder)
    private static readonly string platform = Platform.Type switch
    {
        PlatformType.Windows => "win",
        PlatformType.Linux => "linux",
        PlatformType.macOS => "osx",
        PlatformType.Android => "android",
        PlatformType.iOS => "ios",

        _ => throw new PlatformNotSupportedException()
    };

    // The expected RID CPU name for the current platform (used in NuGet runtimes folder)
    private static readonly string cpu = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "x86",
        Architecture.X64 => "x64",
        Architecture.Arm => "arm",
        Architecture.Arm64 => "arm64",

        _ => throw new PlatformNotSupportedException()
    };

    // The expected folder for native libraries for the current platform and CPU
    private static readonly string platformNativeLibsDir =
        Path.Combine("runtimes", $"{platform}-{cpu}", "native");


    /// <summary>
    ///   Locates the full path to a native executable file by searching known locations and
    ///   runtime-specific directories.
    /// </summary>
    /// <param name="executableName">The name of the executable file to locate, including the extension.</param>
    /// <param name="ownerType">
    ///   The type whose assembly is used to determine runtime-specific search paths for the executable.
    /// </param>
    /// <returns>The full path to the located executable file.</returns>
    /// <exception cref="FileNotFoundException">
    ///   Thrown if the executable file cannot be found in any of the searched locations.
    /// </exception>
    /// <remarks>
    ///   This method is typically used to resolve platform-specific native binaries required by managed code.
    /// </remarks>
    public static string LocateExecutable(string executableName, Type ownerType)
    {
        // NuGet native libraries
        if (nativeDependenciesWithExtensions.TryGetValue(executableName, out string? knownExePath))
            return knownExePath;

        // Try in current path
        if (File.Exists(executableName))
            return executableName;

        // Try runtimes specific path
        if (TryFindLibraryPath(ownerType, executableName, out knownExePath))
            return knownExePath;

        throw new FileNotFoundException($"Could not locate native executable {executableName}");
    }

    /// <summary>
    ///   Locates the full path to a native library, appending the current platform's library
    ///   extension (<c>.dll</c>, <c>.so</c>, <c>.dylib</c>) to <paramref name="libraryName"/> before
    ///   searching. On Linux/macOS, SONAME-versioned variants (for example, <c>libfoo.so.6</c> or
    ///   <c>libfoo.6.dylib</c>) are matched and the highest version is returned; the <c>lib</c> prefix
    ///   is also tried when omitted, matching the conventions <see cref="PreloadLibrary"/> uses.
    /// </summary>
    /// <param name="libraryName">The library name without extension (for example, <c>"libassimp"</c> or <c>"assimp"</c>).</param>
    /// <param name="ownerType">
    ///   The type whose assembly is used to determine runtime-specific search paths for the library.
    /// </param>
    /// <returns>The full path to the located native library.</returns>
    /// <exception cref="FileNotFoundException">
    ///   Thrown if the library cannot be found in any of the searched locations.
    /// </exception>
    public static string LocateLibrary(string libraryName, Type ownerType)
    {
        // Native libs on Linux/macOS conventionally carry a 'lib' prefix that callers often omit,
        // so try the name as given and, on those platforms, the 'lib'-prefixed variant too.
        string[] candidates = Platform.Type != PlatformType.Windows && !libraryName.StartsWith("lib", StringComparison.Ordinal)
            ? [libraryName, "lib" + libraryName]
            : [libraryName];

        foreach (var name in candidates)
        {
            var nameWithExtension = name + libExtension;

            // Resolver-registered natives: the extension-less map is keyed by SONAME-stripped base name
            // (matches libassimp.so.6); the with-extension map only matches an exact unversioned filename.
            if (nativeDependenciesWithoutExtensions.TryGetValue(name, out string? knownPath)
                || nativeDependenciesWithExtensions.TryGetValue(nameWithExtension, out knownPath)
                || TryFindInRegisteredDirectories(name, out knownPath))
                return knownPath;

            // Try in current path
            if (File.Exists(nameWithExtension))
                return nameWithExtension;

            // Try runtimes specific path (globs SONAME-versioned variants, picks highest)
            if (TryFindLibraryPath(ownerType, nameWithExtension, out knownPath))
                return knownPath;
        }

        throw new FileNotFoundException($"Could not locate native library {libraryName}");
    }

    /// <summary>
    ///   Preloads a native library (or returns the handle of one already loaded), so subsequent P/Invoke
    ///   calls use it instead of triggering their own load. The returned OS module handle also lets callers
    ///   that resolve exports themselves (for example, libraries with their own function-pointer binding)
    ///   share the engine's native resolution.
    /// </summary>
    /// <param name="libraryName">The name of the library, without the extension.</param>
    /// <param name="ownerType">
    ///   The <see cref="Type"/> whose Assembly location is related to the native library.
    ///   This is needed because <see cref="Assembly.GetCallingAssembly"/> cannot be used,
    ///   as it might be wrong due to optimizations.
    /// </param>
    /// <returns>The OS module handle of the loaded library.</returns>
    /// <exception cref="DllNotFoundException">
    ///   The library with name <paramref name="libraryName"/> could not be loaded.
    /// </exception>
    /// <remarks>
    ///   <para>
    ///     Preloading native libraries can be useful when we want to have a .NET assembly
    ///     for the <c>AnyCPU</c> platform, and an associated CPU-specific native library.
    ///   </para>
    ///   <para>
    ///     By preloading the native library, we ensure that it is loaded before any P/Invoke calls,
    ///     so those calls use the already loaded library instead of trying to load it again.
    ///   </para>
    /// </remarks>
    public static nint PreloadLibrary(string libraryName, Type ownerType)
    {
#if STRIDE_PLATFORM_DESKTOP
        lock (loadedLibrariesLock)
        {
            EnsureGlobalResolverRegistered();

            // If already loaded, return the existing handle as we want to load it just once
            if (loadedLibraries.TryGetValue(libraryName, out nint existingHandle))
            {
                return existingHandle;
            }

            // Was the dependency registered beforehand?
            if ((nativeDependenciesWithoutExtensions.TryGetValue(libraryName, out string? path)
                 || TryFindInRegisteredDirectories(libraryName, out path)) &&
                NativeLibrary.TryLoad(path, out nint knownLibHandle))
            {
                return AddLoadedLibrary(libraryName, knownLibHandle);
            }

            var libraryNameWithExtension = libraryName + libExtension;

            if (Platform.Type != PlatformType.Windows)
            {
                // On Linux / MacOS opening a library without a path will look it up in the global library locations:
                // e.g., /lib/x86_64-linux-gnu, /lib, /usr/lib, etc.
                if (NativeLibrary.TryLoad(libraryNameWithExtension, out nint result))
                {
                    return AddLoadedLibrary(libraryName, result);
                }
                // Also try with 'lib' prefix common on Linux / MacOS
                else if (!libraryName.StartsWith("lib", StringComparison.Ordinal) &&
                          NativeLibrary.TryLoad("lib" + libraryNameWithExtension, out result))
                {
                    return AddLoadedLibrary(libraryName, result);
                }
            }

            // Try to load the DLL from the directory where its containing type's assembly is located
            if (TryFindLibraryPath(ownerType, libraryNameWithExtension, out string? libraryFilename))
            {
                if (NativeLibrary.TryLoad(libraryFilename!, out nint result))
                {
                    return AddLoadedLibrary(libraryName, result);
                }
            }

            // Also try with 'lib' prefix in runtimes path (Linux/macOS native libs use lib prefix)
            if (Platform.Type != PlatformType.Windows && !libraryName.StartsWith("lib", StringComparison.Ordinal))
            {
                if (TryFindLibraryPath(ownerType, "lib" + libraryNameWithExtension, out libraryFilename))
                {
                    if (NativeLibrary.TryLoad(libraryFilename!, out nint result))
                    {
                        return AddLoadedLibrary(libraryName, result);
                    }
                }
            }

            // Finally, try the default loading mechanism (https://docs.microsoft.com/en-us/dotnet/core/dependency-loading/loading-unmanaged)
            if (NativeLibrary.TryLoad(libraryName, ownerType.Assembly, searchPath: null, out nint handle))
            {
                return AddLoadedLibrary(libraryName, handle);
            }

            // Attempt to load it from PATH
            nint envHandle = TryLoadFromEnvironment(libraryNameWithExtension);
            if (envHandle != 0)
                return envHandle;

            throw new DllNotFoundException($"Could not locate or load native library {libraryName}");
        }

        //
        // Attempts to load the library from the paths defined in the environment's PATH variable.
        // Returns the loaded handle, or 0 if not found.
        //
        nint TryLoadFromEnvironment(string libraryNameWithExtension)
        {
            var envPaths = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator);
            foreach (var pathDir in envPaths)
            {
                var libraryFilePath = Path.Combine(pathDir, libraryNameWithExtension);
                if (NativeLibrary.TryLoad(libraryFilePath, out var result))
                    return AddLoadedLibrary(libraryName, result);
            }

            // Not found
            return 0;
        }

        //
        // Adds the loaded library to the dictionary, logs the loading event, and returns the handle.
        //
        nint AddLoadedLibrary(string name, nint handle)
        {
            loadedLibraries.Add(name, handle);
            LogLibraryLoaded(name, handle);
            return handle;
        }
#else
        return 0;
#endif
    }

    /// <summary>
    ///   Attempts to locate the full file path of a native library associated with the specified owner type.
    ///   The search includes several directories relative to the owner's assembly, the current process,
    ///   and the current working directory.
    /// </summary>
    /// <param name="ownerType">
    ///   The type whose assembly location is used as a reference point for searching the library path.
    ///   Cannot be <see langword="null"/>.
    /// </param>
    /// <param name="libraryNameWithExtension">
    ///   The file name of the native library to locate, including its extension
    ///   (for example, <c>"mylib.dll"</c> or <c>"libmylib.so"</c>).
    ///   Cannot be <see langword="null"/> or empty.
    /// </param>
    /// <param name="result">
    ///   When this method returns, contains the full file path to the located library if found;
    ///   otherwise, <see langword="null"/>.
    /// </param>
    /// <returns>
    ///   <see langword="true"/> if the library file is found and its path is assigned to <paramref name="result"/>;
    ///   otherwise, <see langword="false"/>.
    /// </returns>
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Falls back to the Environment.ProcessPath directory when Location is empty.")]
    private static bool TryFindLibraryPath(Type ownerType, string libraryNameWithExtension,
                                           [NotNullWhen(true)] out string? result)
    {
        string ownerAssemblyDir = Path.GetDirectoryName(ownerType.Assembly.Location) ?? string.Empty;
        // The app base differs from the owner dir when the assembly is staged in a per-API
        // subfolder (multi-graphics-API hosts), and from the exe dir under `dotnet app.dll`.
        string baseDir = AppContext.BaseDirectory;
        string currentExeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty;

        result = ProbeDirectory(Path.Combine(ownerAssemblyDir, platformNativeLibsDir), libraryNameWithExtension) ??
                 ProbeDirectory(Path.Combine(baseDir, platformNativeLibsDir), libraryNameWithExtension) ??
                 ProbeDirectory(Path.Combine(Environment.CurrentDirectory, platformNativeLibsDir), libraryNameWithExtension) ??
                 ProbeDirectory(Path.Combine(currentExeDir, platformNativeLibsDir), libraryNameWithExtension) ??
                 // .NET flattens runtimes/<rid>/native/ to the publish root when RuntimeIdentifier
                 // is set, so probe the bare directories too.
                 ProbeDirectory(ownerAssemblyDir, libraryNameWithExtension) ??
                 ProbeDirectory(baseDir, libraryNameWithExtension) ??
                 ProbeDirectory(Environment.CurrentDirectory, libraryNameWithExtension) ??
                 ProbeDirectory(currentExeDir, libraryNameWithExtension) ??
                 // Also try without platform for Windows-only packages (backwards compatible for editor packages)
                 ProbeDirectory(Path.Combine(ownerAssemblyDir, cpu), libraryNameWithExtension) ??
                 ProbeDirectory(Path.Combine(baseDir, cpu), libraryNameWithExtension) ??
                 ProbeDirectory(Path.Combine(Environment.CurrentDirectory, cpu), libraryNameWithExtension) ??
                 ProbeDirectory(Path.Combine(currentExeDir, cpu), libraryNameWithExtension);

        return result is not null;
    }

    /// <summary>
    ///   Probes the specified directory for the presence of the native library file.
    /// </summary>
    private static string? ProbeDirectory(string path, string libraryNameWithExtension)
    {
        // A relative path comes from an assembly without a location (loaded from bytes). It resolves against the
        // current directory, which dlopen does not search: the current directory is probed by its full path instead.
        if (!Path.IsPathRooted(path))
            return null;

        var libraryFilePath = Path.Combine(path, libraryNameWithExtension);
        if (File.Exists(libraryFilePath))
            return libraryFilePath;

        if (!Directory.Exists(path))
            return null;

        // NuGet packages often ship only the SONAME-versioned variant (libfoo.so.5,
        // libfoo.5.dylib). Glob for it; pick the highest version on multiple matches.
        // Windows/Android/iOS/UWP require unversioned names, so they don't glob.
        var (pattern, versionPrefix) = Platform.Type switch
        {
            PlatformType.Linux => (libraryNameWithExtension + ".*", libraryNameWithExtension),
            PlatformType.macOS => (Path.GetFileNameWithoutExtension(libraryNameWithExtension) + ".*" + libExtension,
                                   Path.GetFileNameWithoutExtension(libraryNameWithExtension)),
            _ => (null, null),
        };
        if (pattern is null)
            return null;

        return Directory.EnumerateFiles(path, pattern)
            .OrderByDescending(f => ParseVersion(f, versionPrefix!))
            .FirstOrDefault();

        static Version ParseVersion(string file, string prefix)
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(prefix)) name = name[prefix.Length..];
            if (Platform.Type == PlatformType.macOS && name.EndsWith(libExtension))
                name = name[..^libExtension.Length];
            var s = name.TrimStart('.');
            // System.Version.TryParse requires at least 2 numeric components.
            if (!s.Contains('.')) s += ".0";
            return Version.TryParse(s, out var v) ? v : new Version();
        }
    }

    /// <summary>
    ///   Unloads a native library that was loaded previously by <see cref="PreloadLibrary"/>.
    /// </summary>
    /// <param name="libraryName">The name of the library to unload.</param>
    public static void Unload(string libraryName)
    {
#if STRIDE_PLATFORM_DESKTOP
        lock (loadedLibrariesLock)
        {
            if (loadedLibraries.TryGetValue(libraryName, out nint libHandle))
            {
                NativeLibrary.Free(libHandle);
                loadedLibraries.Remove(libraryName);
            }
        }
#endif
    }

    /// <summary>
    ///   Unloads all native libraries that were loaded previously by <see cref="PreloadLibrary"/>.
    /// </summary>
    public static void UnloadAll()
    {
#if STRIDE_PLATFORM_DESKTOP
        lock (loadedLibrariesLock)
        {
            foreach (var libraryItem in loadedLibraries)
            {
                NativeLibrary.Free(libraryItem.Value);
            }
            loadedLibraries.Clear();
        }
#endif
    }

    /// <summary>
    ///   Registers a native library as a dependency.
    /// </summary>
    /// <param name="libraryPath">The full path to the native library.</param>
    /// <exception cref="ArgumentNullException"><paramref name="libraryPath"/> is <see langword="null"/>.</exception>
    public static void RegisterDependency(string libraryPath)
    {
        ArgumentNullException.ThrowIfNull(libraryPath);

        lock (loadedLibrariesLock)
        {
            var libraryNameWithExtension = Path.GetFileName(libraryPath);
            // Strip the full platform extension (.so[.N] / [.N].dylib / .dll) so the key matches
            // what PreloadLibrary/LocateLibrary look up regardless of SONAME-versioned filenames.
            var libraryNameWithoutExtension = StripPlatformNativeExtension(libraryNameWithExtension);
            nativeDependenciesWithExtensions[libraryNameWithExtension] = libraryPath;

            // When a package ships several SONAMEs (Ultz.Native.Assimp 6.x has libassimp.so.5 + .so.6),
            // keep the highest so the current lib wins, not a stale compat copy.
            SetHighestVersion(libraryNameWithoutExtension);

            // Native libs on Linux/macOS are conventionally named "lib<X>.so/.dylib" but
            // [DllImport] strings typically drop the prefix ("X"). Register the stripped
            // form too so the resolver finds it under either spelling.
            if (Platform.Type != PlatformType.Windows
                && libraryNameWithoutExtension.StartsWith("lib", StringComparison.Ordinal))
            {
                SetHighestVersion(libraryNameWithoutExtension[3..]);
            }

            void SetHighestVersion(string key)
            {
                if (!nativeDependenciesWithoutExtensions.TryGetValue(key, out var existing)
                    || GetNativeSonameVersion(libraryPath) >= GetNativeSonameVersion(existing))
                {
                    nativeDependenciesWithoutExtensions[key] = libraryPath;
                }
            }
#if STRIDE_PLATFORM_DESKTOP
            EnsureGlobalResolverRegistered();
#endif
        }
    }

    /// <summary>
    ///   Registers every native library shipped for the current platform under <paramref name="directory"/>
    ///   (its <c>runtimes/&lt;rid&gt;/native</c> folder, or the directory itself, where a build for a runtime
    ///   identifier puts them), so <see cref="PreloadLibrary"/> and <c>[DllImport]</c> find them for assemblies
    ///   loaded from that directory without a file location of their own.
    /// </summary>
    /// <param name="directory">A package root or the directory holding a package assembly.</param>
    public static void RegisterDependenciesFrom(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var fullDirectory = Path.GetFullPath(directory);
        lock (loadedLibrariesLock)
        {
            if (!registeredDirectories.Add(fullDirectory))
                return;
        }

        var nativeDirectory = Path.Combine(directory, platformNativeLibsDir);
        if (Directory.Exists(nativeDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(nativeDirectory))
                RegisterDependency(file);
        }

        // The directory itself is searched only when a library is asked for: listing it here meant opening each of
        // its DLLs to skip the managed ones (on Windows they share the extension), tens of milliseconds each with an
        // antivirus, for the dozens of assemblies a build folder holds
        if (Directory.Exists(directory))
        {
            lock (loadedLibrariesLock)
            {
                flatDirectories.Add(fullDirectory);
#if STRIDE_PLATFORM_DESKTOP
                EnsureGlobalResolverRegistered();
#endif
            }
        }
    }

    /// <summary>
    ///   Looks for <paramref name="libraryName"/> in the directories <see cref="RegisterDependenciesFrom"/> searches on
    ///   demand, and registers it when found.
    /// </summary>
    private static bool TryFindInRegisteredDirectories(string libraryName, [NotNullWhen(true)] out string? libraryPath)
    {
        lock (loadedLibrariesLock)
        {
            foreach (var directory in flatDirectories)
            {
                libraryPath = ProbeDirectory(directory, libraryName + libExtension);
                // Native libs on Linux/macOS are conventionally named "lib<X>", which [DllImport] strings often drop
                if (libraryPath is null && Platform.Type != PlatformType.Windows && !libraryName.StartsWith("lib", StringComparison.Ordinal))
                    libraryPath = ProbeDirectory(directory, "lib" + libraryName + libExtension);

                // On Windows, the managed assemblies next to the native libraries share their extension
                if (libraryPath is not null && (Platform.Type != PlatformType.Windows || !IsManagedAssembly(libraryPath)))
                {
                    RegisterDependency(libraryPath);
                    return true;
                }
            }
        }

        libraryPath = null;
        return false;

        static bool IsManagedAssembly(string file)
        {
            try
            {
                using var stream = File.OpenRead(file);
                using var peReader = new PEReader(stream);
                return peReader.HasMetadata;
            }
            catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>SONAME version of a native filename (libfoo.so.6 → 6.0, libfoo.6.dylib → 6.0; else 0.0).</summary>
    private static Version GetNativeSonameVersion(string path)
    {
        var name = Path.GetFileName(path);
        string version;
        var soIndex = name.IndexOf(".so.", StringComparison.Ordinal);
        if (soIndex >= 0)
        {
            version = name[(soIndex + ".so.".Length)..];
        }
        else if (name.EndsWith(".dylib", StringComparison.Ordinal))
        {
            var trimmed = name[..^".dylib".Length];
            var dot = trimmed.LastIndexOf('.');
            version = dot >= 0 && dot + 1 < trimmed.Length && char.IsDigit(trimmed[dot + 1]) ? trimmed[(dot + 1)..] : "";
        }
        else
        {
            version = "";
        }
        if (version.Length == 0)
            return new Version(0, 0);
        if (!version.Contains('.'))
            version += ".0";
        return Version.TryParse(version, out var parsed) ? parsed : new Version(0, 0);
    }

    /// <summary>
    /// Strips the native-library extension from <paramref name="fileName"/>, returning the bare
    /// library name. Handles all four conventions: Windows <c>foo.dll</c>, Linux <c>libfoo.so</c>
    /// and SONAME-versioned <c>libfoo.so.5</c>, macOS <c>libfoo.dylib</c> and versioned
    /// <c>libfoo.5.dylib</c>.
    /// </summary>
    private static string StripPlatformNativeExtension(string fileName)
    {
        switch (Platform.Type)
        {
            case PlatformType.Linux:
                var soIdx = fileName.IndexOf(".so", StringComparison.Ordinal);
                return soIdx >= 0 ? fileName[..soIdx] : fileName;
            case PlatformType.macOS:
                // .dylib at end: trim it; then trim a trailing ".N" version component if present.
                if (fileName.EndsWith(".dylib", StringComparison.Ordinal))
                {
                    var trimmed = fileName[..^".dylib".Length];
                    var lastDot = trimmed.LastIndexOf('.');
                    if (lastDot > 0)
                    {
                        var allDigits = true;
                        for (int i = lastDot + 1; i < trimmed.Length; i++)
                            if (!char.IsDigit(trimmed[i])) { allDigits = false; break; }
                        if (allDigits) trimmed = trimmed[..lastDot];
                    }
                    return trimmed;
                }
                return fileName;
            default: // Windows + everything else: standard single-extension semantics.
                return Path.GetFileNameWithoutExtension(fileName);
        }
    }

#if STRIDE_PLATFORM_DESKTOP
    // Register a global resolver once so [DllImport] from any assembly can find libraries
    // by name even when only the full path is known (NuGet runtimes/<RID>/native lookup).
    // Must be called inside loadedLibrariesLock.
    private static void EnsureGlobalResolverRegistered()
    {
        if (!globalResolverRegistered)
        {
            globalResolverRegistered = true;
            System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolvePreloadedLibrary;
        }
    }
#endif

    /// <summary>
    ///   Makes the <c>[DllImport]</c> calls of <paramref name="assembly"/> find the native libraries known here
    ///   (preloaded or registered) when it lives outside the default load context, which the global resolver
    ///   covers: an assembly loaded from bytes gets a load context of its own. On Windows a library already
    ///   loaded by full path is found again by name anyway; on Linux and macOS it is not.
    /// </summary>
    /// <param name="assembly">The assembly whose load context gets the resolver.</param>
    public static void RegisterResolverFor(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
#if STRIDE_PLATFORM_DESKTOP
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly);
        if (context is null || context == System.Runtime.Loader.AssemblyLoadContext.Default)
            return;
        lock (loadedLibrariesLock)
        {
            if (resolvedLoadContexts.TryGetValue(context, out _))
                return;
            resolvedLoadContexts.Add(context, new object());
            context.ResolvingUnmanagedDll += ResolvePreloadedLibrary;
        }
#endif
    }

#if STRIDE_PLATFORM_IOS
    // iOS-only: a single main-binary handle, populated lazily by ResolveIOSMainBinary.
    private static nint iosMainBinaryHandle;

    // [DllImport("X")] resolver for third-party wrappers (Silk.NET.SDL, Vortice.*) we can't switch
    // to "__Internal": on iOS all native code is statically linked, so any DLL name resolves to the
    // main executable and dlsym finds symbols exported via NativeReference LinkerFlags.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RegisterIOSResolver()
    {
        System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveIOSMainBinary;
    }

    private static nint ResolveIOSMainBinary(Assembly assembly, string name)
    {
        // Cache the main-binary handle on first call. Returning a non-zero handle tells the
        // runtime to retry dlsym on it; if the symbol isn't exported the runtime falls through
        // to other handlers / the original DllNotFoundException.
        if (iosMainBinaryHandle == 0)
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
                NativeLibrary.TryLoad(path, out iosMainBinaryHandle);
        }
        return iosMainBinaryHandle;
    }
#endif

    /// <summary>
    /// Global resolver for [DllImport] calls — returns preloaded library handles, and lazily
    /// loads from a registered dependency path on first use otherwise.
    /// On Linux, dlopen with a full path doesn't make the library findable by bare name,
    /// so DllImport("freetype") won't find a preloaded "/path/to/libfreetype.so" without this.
    /// </summary>
    private static IntPtr ResolvePreloadedLibrary(Assembly assembly, string name)
    {
        lock (loadedLibrariesLock)
        {
            if (loadedLibraries.TryGetValue(name, out var handle))
                return handle;

            if ((nativeDependenciesWithoutExtensions.TryGetValue(name, out var path)
                 || TryFindInRegisteredDirectories(name, out path)) &&
                NativeLibrary.TryLoad(path, out var loadedHandle))
            {
                loadedLibraries.Add(name, loadedHandle);
                LogLibraryLoaded(name, loadedHandle);
                return loadedHandle;
            }

            return IntPtr.Zero;
        }
    }

    #region Debug helpers

    //
    // Logs the loading of a native library in debug mode.
    //
    [Conditional("DEBUG_NATIVE_LOADING")]
    private static void LogLibraryLoaded(string libraryName, nint handle)
    {
#if DEBUG_NATIVE_LOADING
        var libraryPath = GetLibraryPath(handle);
        Debug.WriteLine($"Native library \"{libraryName}\" loaded from \"{libraryPath}\"");
#endif
    }

#if DEBUG && DEBUG_NATIVE_LOADING

    /// <summary>
    ///   Retrieves the file system path of a native library associated with the specified handle,
    ///   if available for the current operating system.
    /// </summary>
    /// <param name="handle">
    ///   A handle to the native library whose file system path is to be retrieved. Must not be zero.
    /// </param>
    /// <returns>
    ///   The file system path of the native library if it can be determined; otherwise, <see langword="null"/>.
    /// </returns>
    /// <remarks>
    ///   This method supports Windows, Linux, and macOS platforms.
    ///   On unsupported platforms or if the handle is zero, the method returns <see langword="null"/>.
    /// </remarks>
    private static string? GetLibraryPath(nint handle)
    {
        if (handle == 0)
            return null;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return GetWindowsPath(handle);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return GetPosixPath(handle);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return GetPosixPath(handle);

        return null;
    }

    /// <summary>
    ///   Attempts to retrieve the file system path of a native library on Windows.
    /// </summary>
    /// <param name="handle">The handle (hMODULE) of the loaded native library.</param>
    /// <returns>
    ///   The file system path of the native library if it can be determined; otherwise, <see langword="null"/>.
    /// </returns>
    private static unsafe string? GetWindowsPath(nint handle)
    {
        // We use max length of UNICODE_STRING, assuming long-path-aware application
        const int LENGTH_FOR_BUFFER = 32_767;

        char[] buffer = ArrayPool<char>.Shared.Rent(LENGTH_FOR_BUFFER);
        uint length;
        fixed (char* pBuffer = buffer)
        {
            length = GetModuleFileNameW(handle, pBuffer, (uint)buffer.Length);
        }

        string? result = length > 0
            ? new string(buffer.AsSpan(0, (int)length))
            : null;

        ArrayPool<char>.Shared.Return(buffer);
        return result;
    }

    // From Windows SDK (libloaderapi.h):
    //   DWORD GetModuleFileNameW(HMODULE hModule, LPWSTR lpFilename, DWORD nSize);
    [LibraryImport("kernel32")]
    private static unsafe partial uint GetModuleFileNameW(nint hModule, char* lpFilename, uint nSize);


    /// <summary>
    ///   Attempts to retrieve the file system path of a native library on POSIX platforms
    ///   (Linux and macOS).
    /// </summary>
    /// <param name="address">The address of the loaded native library.</param>
    /// <returns>
    ///   The file system path of the native library if it can be determined; otherwise, <see langword="null"/>.
    /// </returns>
    private static string? GetPosixPath(IntPtr address)
    {
        if (dladdr(address, out Dl_info info) != 0 &&
            info.dli_fname != IntPtr.Zero)
        {
            return Marshal.PtrToStringAnsi(info.dli_fname);
        }

        return null;
    }

    // From POSIX <dlfcn.h>, valid for Linux and macOS:
    //   int dladdr(void *addr, Dl_info *info);
    [LibraryImport("libdl", EntryPoint = "dladdr")]
    private static partial int dladdr(IntPtr address, out Dl_info info);

    // Struct equivalent to Dl_info in <dlfcn.h>
    [StructLayout(LayoutKind.Sequential)]
    public struct Dl_info
    {
        public IntPtr dli_fname;  // Pathname of shared object
        public IntPtr dli_fbase;  // Base address
        public IntPtr dli_sname;  // Name of nearest symbol
        public IntPtr dli_saddr;  // Address of nearest symbol
    }

#endif

    #endregion
}
