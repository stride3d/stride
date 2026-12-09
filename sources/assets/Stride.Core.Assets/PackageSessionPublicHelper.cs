// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Build.Locator;

namespace Stride.Core.Assets;

/// <summary>
/// Helper class to load/save a VisualStudio solution.
/// </summary>
public static class PackageSessionPublicHelper
{
    /// <summary>
    /// The current major .NET version that Stride will use.
    /// </summary>
    public static int NetMajorVersion => Environment.Version.Major;

    private static readonly string[] s_msBuildAssemblies =
    [
        "Microsoft.Build",
        "Microsoft.Build.Framework",
        "Microsoft.Build.Tasks.Core",
        "Microsoft.Build.Utilities.Core"
    ];

    private static readonly Lock MSBuildLock = new();
    private static string? MSBuildPath;

    /// <summary>
    /// Finds a compatible version of MSBuild, from the .NET SDK that <c>dotnet</c> uses in the current folder.
    /// </summary>
    public static void FindAndSetMSBuildVersion() => FindAndSetMSBuildVersion(Environment.CurrentDirectory);

    /// <summary>
    /// Finds a compatible version of MSBuild, from the .NET SDK that <c>dotnet build</c> uses in <paramref name="workingDirectory"/>.
    /// Only the first call that succeeds loads one; the next ones keep it.
    /// </summary>
    /// <remarks>
    /// The SDK's MSBuild needs a .NET major at least as high as its own. A process on a lower major (Game Studio and the asset
    /// compiler are moved to the SDK's major before they get here) takes the newest SDK of its own major instead.
    /// </remarks>
    public static void FindAndSetMSBuildVersion(string workingDirectory)
    {
        lock (MSBuildLock)
        {
            if (MSBuildPath != null)
                return;
            var msBuildPath = FindMSBuildPath(workingDirectory);

            // Make sure it is not already loaded (otherwise MSBuildLocator.RegisterDefaults() throws an exception)
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(IsMSBuildAssembly))
            {
                // Equivalent to MSBuildLocator.RegisterInstance, except that MSBuild loads in a context of its own, where it gets
                // the NuGet assemblies of its SDK and Stride keeps its own (https://github.com/microsoft/MSBuildLocator/issues/127).

                ApplyDotNetSdkEnvironmentVariables(msBuildPath);

                var msbuildAssemblyLoadContext = new MSBuildLoadContext(msBuildPath);

                // Fall back to the SDK directory for MSBuild assemblies. Runs after the NuGet resolver
                // (registered earlier) so Stride's pinned versions win over name-colliding SDK copies.
                // On the default context, so that a session's package assemblies get these before their own files.
                AssemblyLoadContext.Default.Resolving += (_, assemblyName) =>
                {
                    string path = Path.Combine(msBuildPath, assemblyName.Name + ".dll");
                    if (File.Exists(path))
                    {
                        return msbuildAssemblyLoadContext.LoadFromAssemblyPath(path);
                    }

                    return null;
                };
            }

            CheckMSBuildToolset();

            // Reset MSBUILD_EXE_PATH once MSBuild is resolved, to not spook child process (had issues with ThisProcess(MSBuild)->CompilerApp(net472): CompilerApp couldn't load MSBuild project properly)
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", null);
            MSBuildPath = msBuildPath;
        }
    }

    /// <summary>
    /// Whether the MSBuild already loaded is the one <see cref="FindAndSetMSBuildVersion(string)"/> picks for
    /// <paramref name="workingDirectory"/>; true when none is loaded yet.
    /// </summary>
    public static bool IsLoadedMSBuildFor(string workingDirectory)
    {
        lock (MSBuildLock)
        {
            return MSBuildPath == null || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(FindMSBuildPath(workingDirectory))),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(MSBuildPath)), StringComparison.OrdinalIgnoreCase);
        }
    }

    // The SDK the build gave (asset compiler targets), else the one dotnet resolves, when this process's major can load it;
    // else the newest SDK of this process's major.
    private static string FindMSBuildPath(string workingDirectory)
    {
        var isNETCore = !RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal);
        DotNetSdkResolver.Sdk? sdk = null;
        if (isNETCore)
        {
            var given = Environment.GetEnvironmentVariable(DotNetSdkResolver.SdkDirectoryEnv);
            if (!string.IsNullOrEmpty(given) && Directory.Exists(given))
                sdk = new DotNetSdkResolver.Sdk(given, null, null);
            else if (DotNetSdkResolver.CurrentDotNetRoot() is { } root)
                sdk = DotNetSdkResolver.Resolve(root, workingDirectory);
            if (sdk?.Directory != null && sdk.Major <= NetMajorVersion)
                return sdk.Directory;
        }

        var instance = MSBuildLocator.QueryVisualStudioInstances().FirstOrDefault(x => isNETCore
            ? x.DiscoveryType == DiscoveryType.DotNetSdk && x.Version.Major == NetMajorVersion
            : (x.DiscoveryType == DiscoveryType.VisualStudioSetup || x.DiscoveryType == DiscoveryType.DeveloperConsole) && x.Version.Major >= 16);
        if (instance != null)
            return instance.MSBuildPath;

        var resolved = sdk switch
        {
            { Directory: not null } => $"The .NET {sdk.Version} SDK that dotnet uses in {workingDirectory} needs .NET {sdk.Major}, but this process runs on .NET {NetMajorVersion}, and no .NET {NetMajorVersion} SDK is installed. ",
            { GlobalJsonPath: not null } => $"The global.json file {sdk.GlobalJsonPath} asks for the .NET SDK {sdk.RequestedVersion}, which is not installed. ",
            _ => "",
        };
        throw new InvalidOperationException($"Could not find a MSBuild installation (expected 16.0 or later). {resolved}" +
            $"Please ensure you have the .NET {NetMajorVersion} SDK installed from Microsoft's website");
    }

    // MSBuild evaluates property functions such as GetTargetFrameworkIdentifier with NuGet.Frameworks: it gets the NuGet
    // assemblies of its SDK, which can be newer than Stride's. Its other dependencies come from the default context.
    private sealed class MSBuildLoadContext(string msBuildPath) : AssemblyLoadContext("MSBuild")
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name?.StartsWith("NuGet.", StringComparison.Ordinal) != true)
                return null;

            var path = Path.Combine(msBuildPath, assemblyName.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    // Function copied from MSBuildLocator.ApplyDotNetSdkEnvironmentVariables. Copyright (c) Microsoft. All rights reserved. Licensed under the MIT license.
    private static void ApplyDotNetSdkEnvironmentVariables(string dotNetSdkPath)
    {
        const string MSBUILD_EXE_PATH = nameof(MSBUILD_EXE_PATH);
        const string MSBuildExtensionsPath = nameof(MSBuildExtensionsPath);
        const string MSBuildSDKsPath = nameof(MSBuildSDKsPath);

        var variables = new Dictionary<string, string>
        {
            [MSBUILD_EXE_PATH] = Path.Combine(dotNetSdkPath, "MSBuild.dll"),
            [MSBuildExtensionsPath] = dotNetSdkPath,
            [MSBuildSDKsPath] = Path.Combine(dotNetSdkPath, "Sdks")
        };

        foreach (var kvp in variables)
        {
            Environment.SetEnvironmentVariable(kvp.Key, kvp.Value);
        }

        // MSBuild starts .NET task hosts (TaskHostFactory) with the dotnet of DOTNET_HOST_PATH: set it as the dotnet CLI and MSBuildLocator do.
        const string DOTNET_HOST_PATH = nameof(DOTNET_HOST_PATH);
        var dotnet = Path.GetFullPath(Path.Combine(dotNetSdkPath, "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DOTNET_HOST_PATH)) && File.Exists(dotnet))
        {
            Environment.SetEnvironmentVariable(DOTNET_HOST_PATH, dotnet);
        }
    }

    private static bool IsMSBuildAssembly(System.Reflection.Assembly assembly)
    {
        return IsMSBuildAssembly(assembly.GetName());
    }

    private static bool IsMSBuildAssembly(System.Reflection.AssemblyName assemblyName)
    {
        return s_msBuildAssemblies.Contains(assemblyName.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static void CheckMSBuildToolset()
    {
        // Check that we can create a project
        using var projectCollection = new Microsoft.Build.Evaluation.ProjectCollection();
        if (projectCollection.GetToolset("Current") == null) // VS 2019+ (https://github.com/Microsoft/msbuild/issues/3778)
        {
            throw new InvalidOperationException("Could not find a supported MSBuild toolset version (expected 16.0 or later)");
        }
    }
}
