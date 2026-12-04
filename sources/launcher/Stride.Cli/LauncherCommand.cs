// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Stride.DotNetEnvironment;

// launcher: start Stride Launcher, the .NET tool Stride.Launcher, installing it first as a global tool when it is missing.
// It updates itself at each start, so an installed one is started as it is.
internal static class LauncherCommand
{
    public static Command Create()
    {
        var command = new Command("launcher", "Start Stride Launcher, and install it first when it is missing (arguments are forwarded).");
        command.TreatUnmatchedTokensAsErrors = false;
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            if (ToolUpdateState.IsRunning())
            {
                Console.WriteLine(ToolUpdateState.RunningMessage);
                return 0;
            }
            var shim = ToolShim.Find();
            if (shim.State != ShimState.Found)
            {
                if (!await InstallAsync(shim, cancellationToken))
                    return 1;
                shim = ToolShim.Find();
                if (shim.State != ShimState.Found)
                {
                    Console.Error.WriteLine($"Stride Launcher was installed, but its command {shim.ShimPath} {(shim.State == ShimState.ExecutableMissing ? $"points to {shim.ExecutablePath}, which is missing" : "can't be read")}.");
                    return 1;
                }
            }
            return Start(shim.ExecutablePath!, parseResult.UnmatchedTokens);
        });
        return command;
    }

    private static async Task<bool> InstallAsync(ShimLookup shim, CancellationToken cancellationToken)
    {
        // As the bootstrapper: without a version, dotnet tool takes the newest release, which is not a tool before 7.0.0.
        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
        var release = await ToolRelease.FindAsync(http, log: null, cancellationToken);
        var sdkMajor = release?.Rules.RequiredSdkMajor ?? UpdateLine.MinimumSdkMajor;
        if (DotNetInstall.Find(x => x.HasUsableSdk(sdkMajor)).Install is not { } dotnet)
        {
            Console.Error.WriteLine($"Stride Launcher needs the .NET {sdkMajor} SDK or later to install it: get it from https://dotnet.microsoft.com/download.");
            return false;
        }

        var tool = new DotNetTool(dotnet);
        if (shim.State != ShimState.NoShim)
        {
            Console.WriteLine($"Removing the broken Stride Launcher at {shim.ShimPath}...");
            // A broken install may fail to uninstall; the update below then says why.
            await tool.UninstallAsync(ToolShim.LauncherPackageId, cancellationToken);
        }
        var version = release?.Version.ToString();
        Console.WriteLine($"Installing Stride Launcher with 'dotnet tool update -g {ToolShim.LauncherPackageId}{(version != null ? $" --version {version}" : "")}'...");
        var result = await tool.UpdateAsync(ToolShim.LauncherPackageId, version, cancellationToken);
        if (!result.Succeeded)
        {
            Console.Error.WriteLine(result.Output.TrimEnd());
            Console.Error.WriteLine($"Stride Launcher could not be installed: dotnet tool exited with code {result.ExitCode}.");
        }
        return result.Succeeded;
    }

    private static int Start(string executable, IReadOnlyList<string> arguments)
    {
        if (ToolShim.FindRuntime(executable) is not { } dotnet)
        {
            Console.Error.WriteLine($"No .NET {ToolShim.TargetFrameworkMajor(executable) ?? UpdateLine.MinimumSdkMajor} or later was found to run {executable}.");
            return 1;
        }

        // A windowed app that outlives this command, with none of its handles: a caller that reads the output of this
        // command would wait for the launcher to exit. Its apphost doesn't look at the PATH: a dotnet only in ~/.dotnet is
        // found through the root variables.
        ProcessStartInfo startInfo;
        if (OperatingSystem.IsWindows())
        {
            // A shell execute passes no handle, and the variables of this process, which exits next.
            foreach (var (name, value) in dotnet.RootVariables())
                Environment.SetEnvironmentVariable(name, value);
            startInfo = new ProcessStartInfo(executable) { UseShellExecute = true };
        }
        else
        {
            // Pipes that are closed right away, in place of this command's input and output.
            startInfo = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            dotnet.SetRootVariables(startInfo);
        }
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return 1;
            if (!OperatingSystem.IsWindows())
            {
                process.StandardInput.Close();
                process.StandardOutput.Close();
                process.StandardError.Close();
            }
            return 0;
        }
        catch (Win32Exception e)
        {
            Console.Error.WriteLine($"Could not start {executable}: {e.Message}");
            return 1;
        }
    }
}
