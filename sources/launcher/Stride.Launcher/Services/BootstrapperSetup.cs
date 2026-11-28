// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Stride.Core.Presentation.Services;
using Stride.DotNetEnvironment;
using Stride.Launcher.Assets.Localization;

namespace Stride.Launcher.Services;

/// <summary>What <see cref="BootstrapperSetup.Decide"/> does with the setup that the tool carries.</summary>
internal enum SetupAction { None, InstallPerUser, UpgradePerUser, AskPerMachine }

/// <summary>An installed product of the setup's UpgradeCode.</summary>
/// <param name="BootstrapperVersion">The file version of its bootstrapper executable, when it is there.</param>
internal sealed record InstalledSetup(string ProductCode, Version Version, bool PerMachine, string? BootstrapperPath, Version? BootstrapperVersion);

/// <summary>
/// Keeps the Windows bootstrapper up to date from the tool: each Windows package of the tool carries the bootstrapper's
/// setup, <c>StrideSetup.msi</c>, next to the launcher executable. With no setup installed (a tool installed with
/// <c>dotnet tool install</c>) or an older one per-user, it installs it per-user, silently. A per-machine install with an
/// older bootstrapper needs administrator rights: it asks first. The MSI makes the Start Menu and apps-list entries, and
/// the bootstrapper needs no update mechanism of its own.
/// </summary>
internal static partial class BootstrapperSetup
{
    const string SetupFileName = "StrideSetup.msi";

    /// <summary>The file of the bootstrapper in the setup.</summary>
    const string BootstrapperFileName = "Stride.Launcher.exe";

    /// <summary>The first bootstrapper; the setups of the 6.x launchers are 6.0.x99, and the tool never installs one.</summary>
    static readonly Version FirstBootstrapperVersion = new(7, 0, 0);

    /// <summary>
    /// Decides what to do with the setup of <paramref name="carried"/> given the installed one, if any. Only the
    /// bootstrapper's file version counts per-machine: installs migrated by swapping the 6.x launcher's files still have a
    /// 6.0.x product, and get no question until the bootstrapper changes.
    /// </summary>
    /// <param name="skipped">The version the user refused, or whose install failed: nothing is done again up to it.</param>
    internal static SetupAction Decide(Version carried, InstalledSetup? installed, Version? skipped)
    {
        if (skipped != null && Normalize(skipped) >= Normalize(carried))
            return SetupAction.None;
        if (installed == null)
            return SetupAction.InstallPerUser;
        if (!installed.PerMachine)
            return Normalize(installed.Version) < Normalize(carried) ? SetupAction.UpgradePerUser : SetupAction.None;
        return installed.BootstrapperVersion is not { } bootstrapper || Normalize(bootstrapper) < Normalize(carried) ? SetupAction.AskPerMachine : SetupAction.None;
    }

    /// <summary>The per-user install when there is one, since it needs no administrator rights, else the per-machine one.</summary>
    internal static InstalledSetup? Choose(IReadOnlyList<InstalledSetup> installed)
        => installed.FirstOrDefault(x => !x.PerMachine) ?? installed.FirstOrDefault();

    // Versions of three fields: an MSI's ProductVersion has three, a file version four.
    static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    /// <summary>
    /// Installs or upgrades the setup that the tool carries, when it should, after the bootstrapper that started the launcher
    /// has exited. Failures go to <paramref name="log"/> and to a message.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task RunAsync(IDialogService dialogs, StrideLog log)
    {
        var setup = Path.Combine(Program.GetExecutableDirectory(), SetupFileName);
        if (!File.Exists(setup))
            return;
        if (ReadSetup(setup, log) is not { } package)
            return;
        if (Normalize(package.Version) < FirstBootstrapperVersion)
        {
            log.Write($"{setup} is version {package.Version}, not a bootstrapper's setup: not installed.");
            return;
        }

        await WaitForBootstrapperExitAsync(log);
        var installed = Choose(FindInstalled(package.UpgradeCode, package.BootstrapperComponent));
        var skipped = Version.TryParse(LauncherSettings.SkippedSetupVersion, out var version) ? version : null;
        var action = Decide(package.Version, installed, skipped);
        log.Write($"Setup {package.Version} carried; installed: {(installed != null ? $"{installed.Version} {(installed.PerMachine ? "per-machine" : "per-user")}, bootstrapper {installed.BootstrapperVersion?.ToString() ?? "missing"}" : "none")}; skipped: {skipped?.ToString() ?? "none"}: {action}.");
        if (action == SetupAction.None)
            return;

        var perMachine = action == SetupAction.AskPerMachine;
        if (perMachine && await dialogs.MessageBoxAsync(Strings.SetupNeedsAdministrator, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            log.Write($"The user refused the per-machine install of {package.Version}: asked again for a newer setup only.");
            Skip(package.Version);
            return;
        }

        var setupLog = Path.Combine(StrideFolders.Logs, $"setup-{package.Version}.log");
        var exitCode = await RunMsiexecAsync(setup, perMachine, setupLog, log);
        switch (exitCode)
        {
            case 0 or 3010:
                break;
            case 1602 or 1223:
                log.Write("The user cancelled the setup.");
                Skip(package.Version);
                return;
            case 1618:
                log.Write("Another install runs: the next start tries again.");
                return;
            default:
                Skip(package.Version);
                await dialogs.MessageBoxAsync(string.Format(Strings.SetupFailed, exitCode, setupLog), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
        }

        // A failed bootstrapper only shows when it is started from its shortcut: check it now.
        var bootstrapper = Choose(FindInstalled(package.UpgradeCode, package.BootstrapperComponent))?.BootstrapperPath;
        var selfTest = bootstrapper != null ? await SelfTestAsync(bootstrapper, log) : (int?)null;
        if (selfTest != 0)
        {
            log.Write(bootstrapper != null ? $"{bootstrapper} {BootstrapperContract.SelfTestArgument} exited with {selfTest}." : "The setup installed no bootstrapper.");
            await dialogs.MessageBoxAsync(string.Format(Strings.SetupSelfTestFailed, selfTest?.ToString() ?? "-", log.Path, setupLog), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    static void Skip(Version version)
    {
        LauncherSettings.SkippedSetupVersion = version.ToString();
        LauncherSettings.Save();
    }

    /// <summary>
    /// Waits until the bootstrapper that started the launcher (<see cref="BootstrapperContract.PathVariable"/>) has exited: it
    /// exits after the start handshake, and the setup replaces its executable.
    /// </summary>
    static async Task WaitForBootstrapperExitAsync(StrideLog log)
    {
        if (Environment.GetEnvironmentVariable(BootstrapperContract.PathVariable) is not { Length: > 0 } bootstrapper)
            return;
        var stopwatch = Stopwatch.StartNew();
        while (IsRunning(bootstrapper))
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(60))
            {
                log.Write($"{bootstrapper} still runs after a minute: the setup may need a restart of Windows.");
                return;
            }
            await Task.Delay(500);
        }

        static bool IsRunning(string path)
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
            {
                using (process)
                {
                    try
                    {
                        // The launcher's own executable has the same name.
                        if (process.Id != Environment.ProcessId && string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException)
                    {
                        // Exited meanwhile, or of another user.
                    }
                }
            }
            return false;
        }
    }

    static async Task<int> RunMsiexecAsync(string setup, bool perMachine, string setupLog, StrideLog log)
    {
        Directory.CreateDirectory(StrideFolders.Logs);
        var context = perMachine ? "ALLUSERS=1" : "ALLUSERS=2 MSIINSTALLPERUSER=1";
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
        {
            Arguments = $"/i \"{setup}\" {context} /qn /norestart /l*v \"{setupLog}\"",
            // Per-machine, runas shows the UAC prompt; a silent msiexec can't ask for it.
            UseShellExecute = perMachine,
            Verb = perMachine ? "runas" : "",
            CreateNoWindow = true,
        };
        log.Write($"Running {startInfo.FileName} {startInfo.Arguments}");
        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("msiexec did not start.");
            await process.WaitForExitAsync();
            log.Write($"msiexec exited with {process.ExitCode}.");
            return process.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: the UAC prompt was refused.
            return 1223;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            log.Write($"msiexec could not start: {e.Message}");
            return -1;
        }
    }

    static async Task<int?> SelfTestAsync(string bootstrapper, StrideLog log)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(bootstrapper, BootstrapperContract.SelfTestArgument) { UseShellExecute = false, CreateNoWindow = true });
            if (process == null)
                return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                log.Write($"{bootstrapper} {BootstrapperContract.SelfTestArgument} did not exit within a minute.");
                return null;
            }
            return process.ExitCode;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            log.Write($"{bootstrapper} could not start: {e.Message}");
            return null;
        }
    }

    /// <summary>What the tool reads in its setup: the version, the UpgradeCode, and the component of the bootstrapper's executable.</summary>
    internal sealed record SetupPackage(Version Version, string UpgradeCode, string? BootstrapperComponent);

    static SetupPackage? ReadSetup(string path, StrideLog log)
    {
        if (MsiOpenDatabase(path, 0 /* MSIDBOPEN_READONLY */, out var database) != 0)
        {
            log.Write($"Could not open {path}.");
            return null;
        }
        try
        {
            var version = Query(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'ProductVersion'").FirstOrDefault()?[0];
            var upgradeCode = Query(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'UpgradeCode'").FirstOrDefault()?[0];
            // FileName is "<short>|<long>" or one name.
            var component = Query(database, "SELECT `File`.`FileName`, `Component`.`ComponentId` FROM `File`, `Component` WHERE `File`.`Component_` = `Component`.`Component`")
                .FirstOrDefault(row => string.Equals(row[0].Split('|')[^1], BootstrapperFileName, StringComparison.OrdinalIgnoreCase))?[1];
            if (!Version.TryParse(version, out var productVersion) || string.IsNullOrEmpty(upgradeCode))
            {
                log.Write($"{path} has no valid ProductVersion ({version}) or UpgradeCode ({upgradeCode}).");
                return null;
            }
            return new SetupPackage(productVersion, upgradeCode, component);
        }
        finally
        {
            MsiCloseHandle(database);
        }
    }

    static List<string[]> Query(nint database, string sql)
    {
        var rows = new List<string[]>();
        if (MsiDatabaseOpenView(database, sql, out var view) != 0)
            return rows;
        try
        {
            if (MsiViewExecute(view, 0) != 0)
                return rows;
            while (MsiViewFetch(view, out var record) == 0)
            {
                try
                {
                    var fields = MsiRecordGetFieldCount(record);
                    var row = new string[fields];
                    for (var i = 0; i < fields; i++)
                        row[i] = ReadString((char[] buffer, ref uint size) => MsiRecordGetString(record, (uint)i + 1, buffer, ref size)) ?? "";
                    rows.Add(row);
                }
                finally
                {
                    MsiCloseHandle(record);
                }
            }
        }
        finally
        {
            MsiCloseHandle(view);
        }
        return rows;
    }

    /// <summary>The products of <paramref name="upgradeCode"/> that this user sees: their own per-user ones and the per-machine ones.</summary>
    static List<InstalledSetup> FindInstalled(string upgradeCode, string? bootstrapperComponent)
    {
        var products = new List<InstalledSetup>();
        var productCode = new char[39];
        for (uint index = 0; MsiEnumRelatedProducts(upgradeCode, 0, index, productCode) == 0; index++)
        {
            var code = new string(productCode, 0, 38);
            var version = ProductInfo(code, "VersionString");
            // AssignmentType: 0 per-user, 1 per-machine.
            var perMachine = ProductInfo(code, "AssignmentType") == "1";
            var bootstrapper = bootstrapperComponent != null
                ? ReadString((char[] buffer, ref uint size) => MsiGetComponentPath(code, bootstrapperComponent, buffer, ref size) switch
                {
                    3 /* INSTALLSTATE_LOCAL */ => 0u,
                    -3 /* INSTALLSTATE_MOREDATA */ => 234u,
                    _ => 1u,
                })
                : null;
            var bootstrapperVersion = bootstrapper != null && File.Exists(bootstrapper) && Version.TryParse(FileVersionInfo.GetVersionInfo(bootstrapper).FileVersion, out var fileVersion) ? fileVersion : null;
            if (Version.TryParse(version, out var productVersion))
                products.Add(new InstalledSetup(code, productVersion, perMachine, bootstrapper, bootstrapperVersion));
        }
        return products;

        static string? ProductInfo(string product, string property)
            => ReadString((char[] buffer, ref uint size) => MsiGetProductInfo(product, property, buffer, ref size));
    }

    delegate uint StringGetter(char[] buffer, ref uint size);

    /// <summary>Calls an MSI function that fills a string buffer, again with a larger buffer when it says ERROR_MORE_DATA.</summary>
    static string? ReadString(StringGetter getter)
    {
        var buffer = new char[260];
        var size = (uint)buffer.Length;
        var result = getter(buffer, ref size);
        if (result == 234 /* ERROR_MORE_DATA */)
        {
            buffer = new char[++size];
            result = getter(buffer, ref size);
        }
        return result == 0 ? new string(buffer, 0, (int)size) : null;
    }

    [LibraryImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiOpenDatabase(string databasePath, nint persist, out nint database);

    [LibraryImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiDatabaseOpenView(nint database, string query, out nint view);

    [LibraryImport("msi.dll")]
    private static partial uint MsiViewExecute(nint view, nint record);

    [LibraryImport("msi.dll")]
    private static partial uint MsiViewFetch(nint view, out nint record);

    [LibraryImport("msi.dll")]
    private static partial uint MsiRecordGetFieldCount(nint record);

    [LibraryImport("msi.dll", EntryPoint = "MsiRecordGetStringW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiRecordGetString(nint record, uint field, [Out] char[] value, ref uint size);

    [LibraryImport("msi.dll")]
    private static partial uint MsiCloseHandle(nint handle);

    [LibraryImport("msi.dll", EntryPoint = "MsiEnumRelatedProductsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, [Out] char[] productCode);

    [LibraryImport("msi.dll", EntryPoint = "MsiGetProductInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint MsiGetProductInfo(string product, string property, [Out] char[] value, ref uint size);

    [LibraryImport("msi.dll", EntryPoint = "MsiGetComponentPathW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MsiGetComponentPath(string product, string component, [Out] char[] path, ref uint size);
}
