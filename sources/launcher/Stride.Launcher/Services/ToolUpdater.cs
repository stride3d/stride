// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Stride.Core;
using Stride.Core.Packages;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Presentation.Windows;
using Stride.DotNetEnvironment;
using Stride.Launcher.Assets.Localization;

namespace Stride.Launcher.Services;

/// <summary>
/// The self-update of the launcher as the .NET tool (<see cref="ToolMode"/>), at each start: it reports how the update of the
/// previous run ended, updates the tool when a newer version is published, and otherwise brings the bootstrapper's setup
/// (Windows) or the menu entry (Linux and macOS) up to date.
/// </summary>
internal static class ToolUpdater
{
    /// <summary>The steps of the launcher; the output of the update itself is in <see cref="ToolUpdateScript.Log"/>.</summary>
    public static StrideLog Log { get; } = new("launcher");

    /// <summary>
    /// The update test of CI (<c>/UpdateTest</c>, which the update passes to the launcher it starts again): the launcher updates
    /// without the box that says it closes, and once it has nothing to update, it exits, with 0 after a successful update.
    /// </summary>
    public static bool Test { get; set; }

    /// <param name="showDownload">
    /// Shows how far the download of an update is: its text, the size downloaded so far, and the percentage (-1 while unknown);
    /// a null text once it ended.
    /// </param>
    public static async Task RunAsync(IViewModelServiceProvider services, NugetStore store, ToolMode tool, bool includePrerelease, Action<string?, string?, int> showDownload)
    {
        var dialogs = services.Get<IDialogService>();
        Log.Write($"Stride Launcher {SelfUpdater.Version} runs as a .NET tool from {Environment.ProcessPath}.");
        var previous = ToolUpdateScript.ConsumeResult();
        try
        {
            ToolUpdateDownload.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not delete {ToolUpdateDownload.Folder}: {e.Message}");
        }
        if (previous != null)
        {
            Log.Write($"The update of the previous run to {previous.Version} ended with {previous.Code}.");
            if (!previous.Succeeded)
            {
                if (previous.Version is { } failedVersion)
                    SaveFailure(new FailedUpdate(failedVersion));
                if (Test)
                    ExitTest(1);
                // No new attempt in this run: the script would start the launcher again, which would try again.
                await dialogs.MessageBoxAsync(string.Format(Strings.ToolUpdateFailed, SelfUpdater.DisplayVersion, ToolUpdateScript.Log.Path), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            ClearFailure();
        }

        if (DotNetInstall.Current() is not { } dotnet)
        {
            Log.Write("The launcher runs on no shared .NET: it can't update itself.");
            return;
        }

        var version = new PackageVersion(SelfUpdater.Version!);
        var (packages, rules) = await SelfUpdater.FindUpdatesAsync(store, version, includePrerelease, CancellationToken.None);
        if (SelfUpdater.ChooseUpdate(rules) is { } index)
        {
            var package = packages[index];
            var failed = FailedUpdate.Read(ToolUpdateScript.FailurePath);
            switch (FailedUpdate.Offer(failed, package.Version.ToString(), DateTime.UtcNow))
            {
                case UpdateOffer.Mandatory:
                    await UpdateAsync(dialogs, store, tool, dotnet, package, rules[index].RequiredSdkMajor, askedAfterFailure: false, showDownload);
                    return;
                case UpdateOffer.Ask when await AskRetryAsync(dialogs, package.Version):
                    await UpdateAsync(dialogs, store, tool, dotnet, package, rules[index].RequiredSdkMajor, askedAfterFailure: true, showDownload);
                    return;
                case UpdateOffer.Ask:
                    SaveFailure(failed! with { PutOffUntil = DateTime.UtcNow + FailedUpdate.PutOffTime });
                    Log.Write($"The user put the update to {package.Version} off for {FailedUpdate.PutOffTime.Days} days.");
                    break;
                case UpdateOffer.PutOff:
                    Log.Write($"The update to {package.Version} failed on this machine and is put off until {failed!.PutOffUntil:u}.");
                    break;
            }
        }

        if (Test)
            ExitTest(previous?.Succeeded == true ? 0 : 2);

        // Neither step may stop the launcher: they are done again at the next start.
        try
        {
            if (OperatingSystem.IsWindows())
                await BootstrapperSetup.RunAsync(dialogs, Log);
            else if (OperatingSystem.IsLinux())
                DesktopEntry.Register(tool, dotnet, Log);
        }
        catch (Exception e)
        {
            Log.Write($"Could not bring the setup or the menu entry up to date: {e}");
        }
    }

    /// <summary>
    /// Downloads <paramref name="package"/>, then starts the update script and exits, once the .NET SDK that it needs is there.
    /// <paramref name="askedAfterFailure"/>: the user already chose to try again, in a box that says the launcher closes.
    /// </summary>
    static async Task UpdateAsync(IDialogService dialogs, NugetStore store, ToolMode tool, DotNetInstall dotnet, NugetPackage package, int requiredSdkMajor, bool askedAfterFailure, Action<string?, string?, int> showDownload)
    {
        if (!dotnet.HasUsableSdk(requiredSdkMajor))
        {
            Log.Write($"{package.Version} needs an SDK {requiredSdkMajor} or later; {dotnet}.");
            if (await InstallSdkAsync(dialogs, package.Version, requiredSdkMajor) is not { } withSdk)
                return;
            dotnet = withSdk;
        }

        var downloaded = await DownloadAsync(store, package, tool.RidPackage, showDownload);

        // The update runs after the launcher has exited, without a window: without a word, it would look like a crash.
        if (!askedAfterFailure && !Test)
            await dialogs.MessageBoxAsync(string.Format(Strings.ToolUpdateRestart, package.Version), MessageBoxButton.OK, MessageBoxImage.Information);

        // A quote can't go through the Windows script.
        var relaunch = Environment.GetCommandLineArgs().Skip(1).Where(x => !x.Contains('"')).ToList();
        if (!await ToolUpdateScript.StartAsync(tool, dotnet, package.Id, package.Version.ToString(), downloaded, relaunch, OperatingSystem.IsMacOS() ? LauncherBundle.Bundle.BundlePath : null))
        {
            SaveFailure(new FailedUpdate(package.Version.ToString()));
            if (Test)
                ExitTest(1);
            await dialogs.MessageBoxAsync(string.Format(Strings.ToolUpdateNotStarted, package.Version, ToolUpdateScript.Log.Path), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        Log.Write($"Exiting for the update to {package.Version}.");
        Launcher.Mutex?.Dispose();
        Environment.Exit(0);
    }

    /// <summary>
    /// Downloads <paramref name="package"/> while the main window shows how far it is, and takes no input: the launcher closes
    /// right after. Returns the folder of the packages, or null when the script must download them.
    /// </summary>
    static async Task<string?> DownloadAsync(NugetStore store, NugetPackage package, string? installedPackage, Action<string?, string?, int> showDownload)
    {
        var text = string.Format(Strings.ToolUpdateDownloading, package.Version);
        string? shown = null;
        void Show(long downloaded, long total)
        {
            var size = DownloadSize.Format(downloaded, total);
            if (size == shown)
                return;
            shown = size;
            showDownload(text, size, total > 0 ? (int)(100 * downloaded / total) : -1);
        }

        Show(0, 0);
        try
        {
            return await ToolUpdateDownload.DownloadAsync(store, package, installedPackage, Show, Log);
        }
        finally
        {
            showDownload(null, null, 0);
        }
    }

    /// <summary>Ends the update test (<see cref="Test"/>) with <paramref name="code"/>, which the log says.</summary>
    [DoesNotReturn]
    static void ExitTest(int code)
    {
        Log.Write($"Update test: exiting with {code}.");
        Environment.Exit(code);
    }

    /// <summary>Asks whether to try again the update to <paramref name="version"/>, which failed on this machine. "Not now" puts it off.</summary>
    static async Task<bool> AskRetryAsync(IDialogService dialogs, PackageVersion version)
    {
        const int TryAgain = 1;
        const int NotNow = 2;
        var buttons = new[]
        {
            new DialogButtonInfo { Content = Strings.ToolUpdateTryAgain, IsDefault = true, Result = TryAgain },
            new DialogButtonInfo { Content = Strings.ToolUpdateNotNow, IsCancel = true, Key = "Escape", Result = NotNow },
        };
        var message = string.Format(Strings.ToolUpdateFailedBefore, version, FailedUpdate.PutOffTime.Days, ToolUpdateScript.Log.Path);
        return await dialogs.MessageBoxAsync(message, buttons, MessageBoxImage.Question) == TryAgain;
    }

    static void SaveFailure(FailedUpdate failed)
    {
        try
        {
            failed.Write(ToolUpdateScript.FailurePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not write {ToolUpdateScript.FailurePath}: {e.Message}");
        }
    }

    static void ClearFailure()
    {
        try
        {
            File.Delete(ToolUpdateScript.FailurePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not delete {ToolUpdateScript.FailurePath}: {e.Message}");
        }
    }

    /// <summary>
    /// Offers to install the SDK <paramref name="major"/>, which <paramref name="version"/> needs. On Windows that is Microsoft's
    /// installer, machine-wide; elsewhere the user installs it. Returns the .NET with the new SDK, or null to stay on this version.
    /// </summary>
    static async Task<DotNetInstall?> InstallSdkAsync(IDialogService dialogs, PackageVersion version, int major)
    {
        if (!OperatingSystem.IsWindows())
        {
            await dialogs.MessageBoxAsync(string.Format(Strings.ToolUpdateNeedsSdkManual, version, major, SelfUpdater.DisplayVersion, $"https://dotnet.microsoft.com/download/dotnet/{major}.0"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (await dialogs.MessageBoxAsync(string.Format(Strings.ToolUpdateNeedsSdk, version, major, SelfUpdater.DisplayVersion), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            Log.Write("The user stays on this version.");
            return null;
        }

        string reason;
        string logPath;
        try
        {
            var sdk = await DotNetSdkInstaller.FindAsync(LauncherHttpClient.Instance, major);
            var result = await DotNetSdkInstaller.InstallAsync(LauncherHttpClient.Instance, sdk, Log);
            if (result.Install is { } install)
                return install;
            if (result.Outcome == SdkInstallOutcome.Cancelled)
                return null;
            reason = $"exit code {result.ExitCode}";
            logPath = result.LogPath;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or Win32Exception or InvalidOperationException)
        {
            Log.Write($"The SDK {major} could not be installed: {e}");
            reason = e.Message;
            logPath = Log.Path;
        }
        await dialogs.MessageBoxAsync(string.Format(Strings.SdkInstallFailed, major, reason, logPath), MessageBoxButton.OK, MessageBoxImage.Error);
        return null;
    }
}
