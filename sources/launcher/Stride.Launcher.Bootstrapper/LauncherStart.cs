// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Bootstrapper;

/// <summary>How a start ended: the launcher is up (or another one already ran), or <see cref="Failure"/> says why not.</summary>
/// <param name="Launcher">The launcher process when it still runs after a failure (no window in time): a repair ends it first.</param>
internal sealed record StartAttempt(Failure? Failure, Process? Launcher = null)
{
    public static StartAttempt Started { get; } = new((Failure?)null);
}

/// <summary>
/// Makes sure that the tool and a .NET to run it are installed, then starts the tool's executable and waits until its
/// window is shown. A .NET SDK is installed only when the tool must be installed: running the tool needs only a runtime.
/// </summary>
internal sealed class LauncherStart(StrideLog log, HttpClient http, IReadOnlyList<string> arguments)
{
    const string NoSdkHelp = "Stride, Visual Studio and Rider need the .NET SDK: install it from https://dotnet.microsoft.com/download, then start Stride Launcher again.";

    public async Task<StartAttempt> RunAsync(ProgressText progress, bool repair, CancellationToken cancellationToken)
    {
        var shim = ToolShim.Find();
        log.Write($"Tool: {shim.State}, {shim.ExecutablePath ?? shim.ShimPath}{(repair ? "; repairing it" : "")}.");
        if (!repair && shim.State == ShimState.Found && ToolShim.FindRuntime(shim.ExecutablePath!, log) is { } runtime)
            return await StartAsync(progress, shim.ExecutablePath!, runtime, cancellationToken);

        var installsTool = repair || shim.State != ShimState.Found;
        var removesTool = shim.State is not (ShimState.Found or ShimState.NoShim);
        bool RunsTool(DotNetInstall dotnet) => dotnet.CanRun(ToolShim.TargetFrameworkMajor(shim.ExecutablePath!) ?? UpdateLine.MinimumSdkMajor);

        // Until the release says which SDK it needs, the oldest one it can need gives the number of steps.
        progress.Total = StartRules.StepCount(DotNetInstall.Find(x => x.HasUsableSdk(UpdateLine.MinimumSdkMajor)).Install == null, installsTool, removesTool);
        progress.Next("Looking for the latest Stride Launcher");
        var release = await ToolRelease.FindAsync(http, log, cancellationToken);
        var sdkMajor = release?.Rules.RequiredSdkMajor ?? UpdateLine.MinimumSdkMajor;
        var search = DotNetInstall.Find(x => x.HasUsableSdk(sdkMajor));
        ToolShim.LogSkipped(search, log);
        var dotnet = search.Install;
        installsTool |= dotnet != null && !RunsTool(dotnet);
        progress.Total = StartRules.StepCount(dotnet == null, installsTool, removesTool);
        if (dotnet == null)
        {
            var installed = await InstallSdkAsync(progress, sdkMajor, cancellationToken);
            if (installed.Failure != null)
                return new StartAttempt(installed.Failure);
            dotnet = installed.Install!;
            // The tool that is there runs when the SDK brought a runtime for it.
            if (!installsTool && !RunsTool(dotnet))
            {
                installsTool = true;
                progress.Total = StartRules.StepCount(true, installsTool, removesTool);
            }
        }

        if (!installsTool)
            return await StartAsync(progress, shim.ExecutablePath!, dotnet, cancellationToken);

        var tool = new DotNetTool(dotnet, log);
        ToolBackup? backup = null;
        if (shim.State == ShimState.Found)
        {
            // A tool that is there stays usable until its new install is in place.
            try
            {
                backup = ToolBackup.MoveAside(Path.GetDirectoryName(shim.ShimPath)!, ToolShim.LauncherPackageId, shim.ShimPath);
                log.Write($"Moved the installed Stride Launcher to {ToolBackup.BackupDirectory(Path.GetDirectoryName(shim.ShimPath)!)}.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new StartAttempt(new Failure("Stride Launcher could not be repaired",
                    $"Its files are in use: {e.Message} Close Stride Launcher and Game Studio, then try again.", e.ToString()));
            }
        }
        else if (shim.State != ShimState.NoShim)
        {
            progress.Next("Removing the installed Stride Launcher");
            // A broken install may fail to uninstall; the update below then says why.
            await tool.UninstallAsync(ToolShim.LauncherPackageId, cancellationToken);
        }
        progress.Next(release != null ? $"Installing Stride Launcher {release.Version}" : "Installing Stride Launcher");
        ToolCommandResult result;
        try
        {
            result = await tool.UpdateAsync(ToolShim.LauncherPackageId, release?.Version.ToString(), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Restore(backup);
            throw;
        }
        if (!result.Succeeded)
        {
            var kept = Restore(backup) ? " The installed version was kept." : "";
            return new StartAttempt(new Failure("Stride Launcher could not be installed",
                $"dotnet tool exited with code {StartRules.FormatExitCode(result.ExitCode)}. Check the network connection and the NuGet sources, then try again.{kept}",
                result.Output));
        }
        try
        {
            backup?.Discard();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next repair replaces it.
            log.Write($"Could not delete the backup of the previous Stride Launcher: {e.Message}");
        }

        shim = ToolShim.Find();
        if (shim.State != ShimState.Found)
        {
            log.Write($"After the install: {shim.State}, {shim.ExecutablePath ?? shim.ShimPath}.");
            return new StartAttempt(new Failure("Stride Launcher was installed, but can't be found",
                $"Its command {shim.ShimPath} {(shim.State == ShimState.NoShim ? "is missing" : shim.State == ShimState.ExecutableMissing ? $"points to {shim.ExecutablePath}, which is missing" : "is not one that dotnet tool writes")}.",
                result.Output));
        }
        return await StartAsync(progress, shim.ExecutablePath!, dotnet, cancellationToken);
    }

    /// <summary>Puts the tool of <paramref name="backup"/> back after a failed install; false when there is none or it failed.</summary>
    bool Restore(ToolBackup? backup)
    {
        if (backup == null)
            return false;
        try
        {
            backup.Restore();
            log.Write("Put the installed Stride Launcher back.");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"Could not put the installed Stride Launcher back: {e.Message}");
            return false;
        }
    }

    async Task<(Failure? Failure, DotNetInstall? Install)> InstallSdkAsync(ProgressText progress, int major, CancellationToken cancellationToken)
    {
        log.Write($"No .NET SDK {major} or later: installing one.");
        progress.Next($"Downloading the .NET {major} SDK");
        SdkDownload sdk;
        try
        {
            sdk = await DotNetSdkInstaller.FindAsync(http, major, cancellationToken: cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or System.Text.Json.JsonException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            log.Write($"Could not find the SDK installer: {e}");
            return (new Failure($"Stride Launcher needs the .NET {major} SDK", $"Its installer could not be found: {e.Message}\n\n{NoSdkHelp}"), null);
        }

        progress.Change($"Installing the .NET {sdk.Version} SDK");
        SdkInstallResult result;
        try
        {
            result = await DotNetSdkInstaller.InstallAsync(http, sdk, log, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or Win32Exception || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            log.Write($"The SDK install failed: {e}");
            return (new Failure($"The .NET {sdk.Version} SDK could not be installed", $"{e.Message}\n\n{NoSdkHelp}"), null);
        }
        switch (result.Outcome)
        {
            case SdkInstallOutcome.Installed:
            case SdkInstallOutcome.RebootRequired:
                // The SDK works before the restart: the restart only finishes replacing files in use.
                return (null, result.Install);
            case SdkInstallOutcome.Cancelled:
                return (new Failure($"Stride Launcher needs the .NET {sdk.Version} SDK", $"Its installation was cancelled, or administrator rights were refused.\n\n{NoSdkHelp}", $"Installer log: {result.LogPath}", OfferRepair: false), null);
            default:
                return (new Failure($"The .NET {sdk.Version} SDK could not be installed", $"Its installer exited with code {StartRules.FormatExitCode(result.ExitCode)}.\n\n{NoSdkHelp}", $"Installer log: {result.LogPath}", OfferRepair: false), null);
        }
    }

    async Task<StartAttempt> StartAsync(ProgressText progress, string executable, DotNetInstall dotnet, CancellationToken cancellationToken)
    {
        progress.Next("Starting Stride Launcher");
        var token = StartHandshake.CreateToken();
        var startInfo = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in StartRules.LauncherArguments(arguments))
            startInfo.ArgumentList.Add(argument);
        dotnet.SetRootVariables(startInfo);
        startInfo.Environment[StartHandshake.TokenVariable] = token;
        startInfo.Environment[BootstrapperContract.PathVariable] = Environment.ProcessPath;
        log.Write($"Starting {executable} {string.Join(' ', startInfo.ArgumentList)} on {dotnet.Root}.");

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("The process did not start.");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            File.Delete(token);
            log.Write($"Could not start {executable}: {e.Message}");
            return new StartAttempt(new Failure("Stride Launcher could not start", $"{executable} did not start: {e.Message}"));
        }

        var result = await StartHandshake.WaitAsync(process, token, StartHandshake.DefaultTimeout, cancellationToken);
        log.Write($"Start: {result.Outcome}{(result.ExitCode is { } code ? $", exit code {StartRules.FormatExitCode(code)}" : "")}.");
        File.Delete(token);
        switch (result.Outcome)
        {
            case StartOutcome.Started:
                process.Dispose();
                return StartAttempt.Started;
            case StartOutcome.Exited:
                process.Dispose();
                return new StartAttempt(new Failure("Stride Launcher stopped before its window opened",
                    $"It exited with code {StartRules.FormatExitCode(result.ExitCode!.Value)}. Repair installs it again.",
                    $"Executable: {executable}\r\n.NET: {dotnet}"));
            default:
                return new StartAttempt(new Failure("Stride Launcher did not open its window",
                    $"It still runs, but showed no window within {StartHandshake.DefaultTimeout.TotalSeconds:0} seconds. Repair ends it and installs it again.",
                    $"Executable: {executable}\r\n.NET: {dotnet}"), process);
        }
    }
}
