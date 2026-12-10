// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Diagnostics;
using Stride.Core.CodeEditorSupport.VisualStudio;

namespace Stride.VisualStudio.PackageInstall;

static class Program
{
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                throw new Exception("Expecting a parameter such as /install, /repair or /uninstall");
            }

            const string vsixFile = "Stride.vsix";
            const string shadersVsixFile = "Stride.Shaders.vsix";

            // The Visual Studio instances the extension installs on, newest first: their VSIX installer is the most recent.
            // Visual Studio 2022 keeps the extension of package 4.3: every call below names these instances, so that it
            // neither removes the old extension from Visual Studio 2022 nor puts the shaders companion next to it there.
            var instances = VisualStudioVersions.AvailableInstances
                .Where(x => x.InstallationVersion >= VisualStudioVersions.StrideExtensionMinimumVersion && x.InstanceId is not null && File.Exists(x.VsixInstallerPath))
                .OrderByDescending(x => x.InstallationVersion)
                .ToList();
            var vsixInstallerPath = instances.FirstOrDefault()?.VsixInstallerPath;
            var target = "/instanceIds:" + string.Join(",", instances.Select(x => x.InstanceId));

            switch (args[0])
            {
                case "/install":
                case "/repair":
                {
                    // Checked before this removes anything. An update by an older launcher has already run the previous
                    // package's uninstall, though: the current launcher offers this package only for Visual Studio 2026.
                    if (vsixInstallerPath is null)
                    {
                        throw new InvalidOperationException($"The Stride extension needs Visual Studio 2026 {VisualStudioVersions.StrideExtensionMinimumVersion} or later, and none is installed. "
                            + "For Visual Studio 2022, install Stride.VisualStudio.Package 4.3, the extension for Stride 4.3 and older.");
                    }

                    // The old package's own uninstall removes its extension only while that package is still in the NuGet
                    // folder: remove the legacy extensions here too, so they don't stay next to the new one.
                    UninstallLegacyExtensions(vsixInstallerPath, target);
                    // Two separate extensions: the out-of-process package and the classic shader-grammar companion.
                    // Install each in its own call so one already being present doesn't block the other.
                    InstallVsix(vsixInstallerPath, vsixFile, target);
                    InstallVsix(vsixInstallerPath, shadersVsixFile, target);
                    break;
                }

                case "/uninstall":
                {
                    // Nothing of this package is installed without such a Visual Studio
                    if (vsixInstallerPath is null)
                        break;

                    // Allowed to fail: not installed for this VS version.
                    RunVsixInstaller(vsixInstallerPath, $"/uninstall:Stride.VisualStudio.Package /quiet {target}");
                    RunVsixInstaller(vsixInstallerPath, $"/uninstall:Stride.VisualStudio.Package.Shaders /quiet {target}");
                    UninstallLegacyExtensions(vsixInstallerPath, target);
                    break;
                }
            }

            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine($"Error: {e}");
            return 1;
        }
    }

    /// <summary>
    /// Uninstalls the in-process net472 extensions of Stride 4.1-4.3 from the instances of <paramref name="target"/>, which
    /// have the same commands as the current one. Each is allowed to fail: not installed.
    /// </summary>
    private static void UninstallLegacyExtensions(string vsixInstallerPath, string target)
    {
        // .2022: packages 4.1-4.3.x (4.3.0 installed in VS 2026 too). .2026: development builds before 4.3.0.
        RunVsixInstaller(vsixInstallerPath, $"/uninstall:Stride.VisualStudio.Package.2022 /quiet {target}");
        RunVsixInstaller(vsixInstallerPath, $"/uninstall:Stride.VisualStudio.Package.2026 /quiet {target}");
    }

    /// <summary>
    /// Installs a single VSIX in the instances of <paramref name="target"/>, treating "already installed" (exit code 1001)
    /// as success so a package that is already present doesn't fail the install of the other.
    /// </summary>
    private static void InstallVsix(string vsixInstallerPath, string vsixFile, string target)
    {
        const int alreadyInstalled = 1001;
        var exitCode = RunVsixInstaller(vsixInstallerPath, $"{target} \"{vsixFile}\"");
        if (exitCode != 0 && exitCode != alreadyInstalled)
            throw new InvalidOperationException($"VSIX Installer didn't run properly for {vsixFile}: exit code {exitCode}");
    }

    /// <summary>
    /// Starts the VSIX installer at the given path with the given argument, and waits for the process to exit before returning.
    /// </summary>
    /// <param name="pathToVsixInstaller">The path to a VSIX installer provided by a version of Visual Studio.</param>
    /// <param name="arguments">The arguments to pass to the VSIX installer.</param>
    /// <returns><c>True</c> if the VSIX installer exited with code 0, <c>False</c> otherwise.</returns>
    private static int RunVsixInstaller(string pathToVsixInstaller, string arguments)
    {
        var process = Process.Start(pathToVsixInstaller, arguments);
        if (process == null)
        {
            return -1;
        }
        process.WaitForExit();
        return process.ExitCode;
    }
}
