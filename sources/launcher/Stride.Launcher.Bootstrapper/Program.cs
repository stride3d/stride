// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Bootstrapper;

/// <summary>
/// The Windows bootstrapper, installed by the setup as <c>Stride.Launcher.exe</c>: it installs a .NET SDK and the launcher
/// tool when they are missing, then starts the tool's executable with the same arguments. It doesn't look for updates: the
/// launcher does, and it brings a newer bootstrapper with its setup.
/// </summary>
internal static partial class Program
{
    const int Succeeded = 0;
    const int Failed = 1;
    const int Cancelled = 2;

    static readonly StrideLog Log = new("bootstrapper");

    [STAThread]
    static int Main(string[] args)
    {
        Log.Write($"Stride Launcher bootstrapper {FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).FileVersion} at {Environment.ProcessPath}, arguments: {string.Join(' ', args)}");
        try
        {
            if (StartRules.Has(args, BootstrapperContract.SelfTestArgument))
                return SelfTest();
            if (StartRules.Has(args, StartRules.UninstallArgument))
            {
                var (exitCode, failure) = Task.Run(() => UninstallAsync(args)).GetAwaiter().GetResult();
                if (failure != null && !StartRules.Has(args, StartRules.QuietArgument))
                    TaskDialogs.ShowFailure(failure, Log.Path, repairFirst: false);
                return exitCode;
            }

            // Not the launcher's lock: the launcher takes it while this waits for its window.
            using var mutex = new Mutex(initiallyOwned: true, @"Local\Stride.Launcher.Bootstrapper", out var createdNew);
            if (!createdNew)
            {
                Log.Write("Another bootstrapper runs: showing its window, if it has one.");
                ShowOtherInstance();
                return Succeeded;
            }
            DeleteSwapLeftovers(afterSwap: StartRules.Has(args, StartRules.UpdateTargetsArgument));
            if (ToolUpdateState.IsRunning())
            {
                Log.Write("The tool's update script runs: it starts the launcher again once it is done.");
                if (!StartRules.Has(args, StartRules.QuietArgument))
                    TaskDialogs.ShowInformation(ToolUpdateState.RunningMessage);
                return Succeeded;
            }
            return Start(args);
        }
        catch (Exception e)
        {
            Log.Write($"Unexpected error: {e}");
            if (!StartRules.Has(args, StartRules.QuietArgument) && !StartRules.Has(args, BootstrapperContract.SelfTestArgument))
                TaskDialogs.ShowFailure(new Failure("Stride Launcher could not start", e.Message, e.ToString(), OfferRepair: false), Log.Path, repairFirst: false);
            return Failed;
        }
    }

    static int Start(string[] args)
    {
        using var http = CreateHttpClient();
        var start = new LauncherStart(Log, http, args);
        var repair = false;
        while (true)
        {
            StartAttempt attempt;
            try
            {
                attempt = TaskDialogs.RunWithProgress((progress, cancellationToken) => start.RunAsync(progress, repair, cancellationToken), "Starting Stride Launcher");
            }
            catch (OperationCanceledException)
            {
                Log.Write("Cancelled by the user.");
                return Cancelled;
            }
            if (attempt.Failure is not { } failure)
                return Succeeded;

            var failures = StartHandshake.RecordFailedStart();
            Log.Write($"Failed start {failures} in a row: {failure.Instruction}. {failure.Content}{(failure.Details != null ? $"\n{failure.Details}" : "")}");
            if (TaskDialogs.ShowFailure(failure, Log.Path, repairFirst: failures >= 2) != FailureChoice.Repair)
            {
                attempt.Launcher?.Dispose();
                return Failed;
            }
            if (attempt.Launcher is { } launcher)
            {
                using (launcher)
                {
                    Log.Write($"Ending process {launcher.Id} before the repair.");
                    try
                    {
                        launcher.Kill(entireProcessTree: true);
                        launcher.WaitForExit(10_000);
                    }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException)
                    {
                        // It exited meanwhile.
                    }
                }
            }
            repair = true;
        }
    }

    static HttpClient CreateHttpClient()
    {
        var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
        http.DefaultRequestHeaders.UserAgent.TryParseAdd($"Stride-Launcher-Bootstrapper/{FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductVersion}");
        return http;
    }

    /// <summary>
    /// <see cref="BootstrapperContract.SelfTestArgument"/>: finds the tool's executable and a .NET that runs it, without UI.
    /// The launcher runs it after it installed this bootstrapper's setup.
    /// </summary>
    static int SelfTest()
    {
        var shim = ToolShim.Find();
        if (shim.State != ShimState.Found)
        {
            Log.Write($"Self-test: the tool is {shim.State}, {shim.ExecutablePath ?? shim.ShimPath}.");
            return Failed;
        }
        if (ToolShim.FindRuntime(shim.ExecutablePath!, Log) == null)
            return Failed;
        Log.Write("Self-test passed.");
        return Succeeded;
    }

    /// <summary>
    /// <c>/uninstall</c> (from the setup's uninstall): the tool's own uninstall, then <c>dotnet tool uninstall</c>, unless the
    /// user cancelled. Returns the exit code, and the failure to show unless <c>/quiet</c>.
    /// </summary>
    static async Task<(int ExitCode, Failure? Failure)> UninstallAsync(string[] args)
    {
        var shim = ToolShim.Find();
        if (shim.State == ShimState.NoShim)
        {
            Log.Write($"Uninstall: no tool at {shim.ShimPath}.");
            return (Succeeded, null);
        }

        if (shim.State == ShimState.Found && ToolShim.FindRuntime(shim.ExecutablePath!, Log) is { } runtime)
        {
            var startInfo = new ProcessStartInfo(shim.ExecutablePath!) { UseShellExecute = false };
            foreach (var argument in StartRules.LauncherArguments(args))
                startInfo.ArgumentList.Add(argument);
            runtime.SetRootVariables(startInfo);
            Log.Write($"Running {shim.ExecutablePath} {string.Join(' ', startInfo.ArgumentList)}");
            int exitCode;
            try
            {
                using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The process did not start.");
                // No timeout: the user answers its questions.
                await process.WaitForExitAsync();
                exitCode = process.ExitCode;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                Log.Write($"Could not start it: {e.Message}");
                exitCode = -1;
            }
            Log.Write($"The launcher's uninstall exited with {StartRules.FormatExitCode(exitCode)}.");
            if (exitCode == BootstrapperContract.UninstallCancelledExitCode)
                return (exitCode, null);
        }

        var search = DotNetInstall.Find(x => x.HasUsableSdk(0));
        if (search.Install == null)
        {
            Log.Write("Uninstall: no .NET SDK to run dotnet tool uninstall.");
            return (Failed, new Failure("Stride Launcher could not be removed", $"No .NET SDK was found to remove it. Once one is installed, run:\n\ndotnet tool uninstall -g {ToolShim.LauncherPackageId}", OfferRepair: false));
        }
        var result = await new DotNetTool(search.Install, Log).UninstallAsync(ToolShim.LauncherPackageId);
        if (!result.Succeeded)
            return (Failed, new Failure("Stride Launcher could not be removed", $"dotnet tool exited with code {StartRules.FormatExitCode(result.ExitCode)}.", result.Output, OfferRepair: false));
        return (Succeeded, null);
    }

    /// <summary>
    /// Deletes the files that a 6.x launcher renamed to <c>.old</c> when it swapped itself for this bootstrapper: its exe and
    /// its <c>.config</c>, the migration package having no other file. Right after the swap, that launcher is still exiting
    /// and its exe stays locked for a moment: it waits for it. A file left there would keep the setup's upgrade from removing
    /// the folder, and with it the write access for everyone of 6.x setups.
    /// </summary>
    static void DeleteSwapLeftovers(bool afterSwap)
    {
        var executable = Environment.ProcessPath!;
        foreach (var file in new[] { executable + ".old", executable + ".config.old" })
        {
            for (var attempt = 1; File.Exists(file); attempt++)
            {
                try
                {
                    File.Delete(file);
                    Log.Write($"Deleted {file}{(attempt > 1 ? $" after {attempt} attempts" : "")}");
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (afterSwap && attempt < 20)
                    {
                        Thread.Sleep(500);
                        continue;
                    }
                    // The next start tries again
                    Log.Write($"Could not delete {file}: {e.Message}");
                    break;
                }
            }
        }
    }

    /// <summary>Brings the window of the other bootstrapper to the front, so that a second start doesn't end without a word.</summary>
    static unsafe void ShowOtherInstance()
    {
        var path = Environment.ProcessPath!;
        var others = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (process)
            {
                try
                {
                    // The launcher's own executable has the same name.
                    if (process.Id != Environment.ProcessId && string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
                        others.Add((uint)process.Id);
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException)
                {
                    // Exited meanwhile, or of another user.
                }
            }
        }
        if (others.Count == 0)
            return;

        var search = new WindowSearch(others);
        var handle = GCHandle.Alloc(search);
        try
        {
            EnumWindows(&FindVisibleWindow, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        if (search.Found == 0)
            return;
        if (IsIconic(search.Found))
            ShowWindow(search.Found, SW_RESTORE);
        SetForegroundWindow(search.Found);
    }

    sealed class WindowSearch(HashSet<uint> processIds)
    {
        public HashSet<uint> ProcessIds { get; } = processIds;
        public nint Found { get; set; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int FindVisibleWindow(nint window, nint data)
    {
        var search = (WindowSearch)GCHandle.FromIntPtr(data).Target!;
        GetWindowThreadProcessId(window, out var processId);
        if (!search.ProcessIds.Contains(processId) || !IsWindowVisible(window))
            return 1;
        search.Found = window;
        return 0;
    }

    const int SW_RESTORE = 9;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint data);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
