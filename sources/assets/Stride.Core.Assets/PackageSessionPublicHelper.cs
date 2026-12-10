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

    private static int MSBuildLocatorCount = 0;
    private static VisualStudioInstance? MSBuildInstance;

    /// <summary>
    /// This method finds a compatible version of MSBuild.
    /// </summary>
    public static void FindAndSetMSBuildVersion() => FindAndSetMSBuildVersion(null);

    /// <summary>Finds a compatible version of MSBuild for the specified directory.</summary>
    /// <param name="workingDirectory">Directory used to resolve the SDK, or the current directory if null.</param>
    public static void FindAndSetMSBuildVersion(string? workingDirectory)
    {
        // Note: this should be called only once
        if (MSBuildInstance == null && Interlocked.Increment(ref MSBuildLocatorCount) == 1)
        {
            MSBuildInstance = FindMSBuildInstance(workingDirectory);

            if (MSBuildInstance == null)
            {
                throw new InvalidOperationException("Could not find a MSBuild installation (expected 16.0 or later) " +
                    $"Please ensure you have the .NET {NetMajorVersion} SDK installed from Microsoft's website");
            }

            // Make sure it is not already loaded (otherwise MSBuildLocator.RegisterDefaults() throws an exception)
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(IsMSBuildAssembly))
            {
                // Equivalent to MSBuildLocator.RegisterInstance, except that MSBuild loads in a context of its own, where it gets
                // the NuGet assemblies of its SDK and Stride keeps its own (https://github.com/microsoft/MSBuildLocator/issues/127).

                ApplyDotNetSdkEnvironmentVariables(MSBuildInstance.MSBuildPath);

                var msbuildAssemblyLoadContext = new MSBuildLoadContext(MSBuildInstance.MSBuildPath);

                // Fall back to the SDK directory for MSBuild assemblies. Runs after the NuGet resolver
                // (registered earlier) so Stride's pinned versions win over name-colliding SDK copies.
                AppDomain.CurrentDomain.AssemblyResolve += (_, resolveArgs) =>
                {
                    var assemblyName = new System.Reflection.AssemblyName(resolveArgs.Name);
                    string path = Path.Combine(MSBuildInstance.MSBuildPath, assemblyName.Name + ".dll");
                    if (File.Exists(path))
                    {
                        return msbuildAssemblyLoadContext.LoadFromAssemblyPath(path);
                    }

                    return null;
                };
            }
        }

        SetupMSBuildCurrentHostForOutOfProc(MSBuildInstance.MSBuildPath);
        CheckMSBuildToolset();

        // Reset MSBUILD_EXE_PATH once MSBuild is resolved, to not spook child process (had issues with ThisProcess(MSBuild)->CompilerApp(net472): CompilerApp couldn't load MSBuild project properly)
        Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", null);
    }

    /// <summary>Checks whether the loaded SDK matches the SDK selected for a directory.</summary>
    /// <param name="workingDirectory">Directory used to resolve the SDK.</param>
    public static bool IsLoadedMSBuildFor(string workingDirectory)
    {
        var loaded = MSBuildInstance;
        var expected = FindMSBuildInstance(workingDirectory);
        return loaded == null || expected == null || string.Equals(loaded.MSBuildPath, expected.MSBuildPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static VisualStudioInstance? FindMSBuildInstance(string? workingDirectory)
    {
        var options = VisualStudioInstanceQueryOptions.Default;
        if (workingDirectory != null)
            options.WorkingDirectory = workingDirectory;
        var isNETCore = !RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal);
        return MSBuildLocator.QueryVisualStudioInstances(options).FirstOrDefault(x => isNETCore
            ? x.DiscoveryType == DiscoveryType.DotNetSdk && x.Version.Major == NetMajorVersion
            : (x.DiscoveryType == DiscoveryType.VisualStudioSetup || x.DiscoveryType == DiscoveryType.DeveloperConsole) && x.Version.Major >= 16);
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
    }

    private static bool IsMSBuildAssembly(System.Reflection.Assembly assembly)
    {
        return IsMSBuildAssembly(assembly.GetName());
    }

    private static bool IsMSBuildAssembly(System.Reflection.AssemblyName assemblyName)
    {
        return s_msBuildAssemblies.Contains(assemblyName.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static void SetupMSBuildCurrentHostForOutOfProc(string dotNetSdkPath)
    {
        // Workaround for https://github.com/dotnet/msbuild/pull/7013 (dotnet.exe not properly detected by MSBuild so it fallbacks to launching our own executable instead)
        var currentHostField = typeof(Microsoft.Build.Evaluation.Project).Assembly
            .GetType("Microsoft.Build.BackEnd.NodeProviderOutOfProcBase")?
            .GetField("CurrentHost", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        currentHostField?.SetValue(null, Path.Combine(new DirectoryInfo(dotNetSdkPath).Parent.Parent.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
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
