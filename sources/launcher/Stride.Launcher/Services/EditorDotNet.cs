// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Stride.Core.Assets;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.Windows;
using Stride.DotNetEnvironment;
using Stride.Launcher.Assets.Localization;

namespace Stride.Launcher.Services;

/// <summary>
/// The .NET of an editor built for another processor than the launcher, as the x64 Game Studio on Windows on Arm. It runs
/// under emulation on the x64 .NET, a separate install that the prerequisites of a Stride version skip when the machine
/// already has an arm64 SDK of that major.
/// </summary>
internal static class EditorDotNet
{
    /// <summary>
    /// Whether the editor of <paramref name="appDllPath"/> can start on its own .NET major: an editor of the launcher's
    /// processor always can; another one needs a .NET of its processor with the frameworks and the SDK of that major,
    /// which this offers to install.
    /// </summary>
    public static async Task<bool> EnsureAsync(IDialogService dialogs, string appDllPath)
    {
        if (!OperatingSystem.IsWindows())
            return true;
        var apphost = Path.ChangeExtension(appDllPath, ".exe");
        if (DotNetInstall.ReadArchitecture(apphost) is not { } architecture || architecture == RuntimeInformation.ProcessArchitecture)
            return true;

        var major = DotNetHostSelector.ReadNativeMajor(appDllPath);
        var frameworks = DotNetHostSelector.ReadFrameworks(appDllPath);
        var search = DotNetInstall.Find(install => Fits(install, frameworks, major), architecture);
        if (search.Install is { } found)
        {
            ToolUpdater.Log.Write($"{apphost} is {architecture}: it runs on {found}.");
            return true;
        }
        ToolUpdater.Log.Write($"{apphost} is {architecture}, and no {architecture} .NET has the frameworks and the SDK of .NET {major}.{string.Concat(search.Skipped.Select(s => "\n" + s))}");

        var processor = architecture.ToString().ToLowerInvariant();
        var question = string.Format(Strings.EditorNeedsSdk, processor, major, $"https://dotnet.microsoft.com/download/dotnet/{major}.0");
        if (await dialogs.MessageBoxAsync(question, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        string reason;
        string logPath;
        try
        {
            var sdk = await DotNetSdkInstaller.FindAsync(LauncherHttpClient.Instance, major, architecture);
            var result = await DotNetSdkInstaller.InstallAsync(LauncherHttpClient.Instance, sdk, ToolUpdater.Log);
            if (result.Install is { } install && Fits(install, frameworks, major))
                return true;
            if (result.Outcome == SdkInstallOutcome.Cancelled)
                return false;
            reason = $"exit code {result.ExitCode}";
            logPath = result.LogPath;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or Win32Exception or InvalidOperationException)
        {
            ToolUpdater.Log.Write($"The {processor} SDK {major} could not be installed: {e}");
            reason = e.Message;
            logPath = ToolUpdater.Log.Path;
        }
        await dialogs.MessageBoxAsync(string.Format(Strings.SdkInstallFailed, $"{major} {processor}", reason, logPath), MessageBoxButton.OK, MessageBoxImage.Error);
        return false;
    }

    static bool Fits(DotNetInstall install, IReadOnlyList<string> frameworks, int major)
        => install.HasSdk(major) && frameworks.All(framework => install.Highest(framework, major) != null);
}
