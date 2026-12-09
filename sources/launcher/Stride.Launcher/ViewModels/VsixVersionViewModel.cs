// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core;
using Stride.Core.CodeEditorSupport.VisualStudio;
using Stride.Core.Extensions;
using Stride.Core.Packages;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Launcher.Assets.Localization;

namespace Stride.Launcher.ViewModels;

public sealed class VsixVersionViewModel : PackageVersionViewModel
{
    private readonly string packageId;
    private bool isLatestVersionInstalled;
    private string status = "";
    private string? toolTip;
    private readonly NugetStore.VsixSupportedVsVersion vsixSupportedVsVersion;

    internal VsixVersionViewModel(MainViewModel launcher, NugetStore store, string packageId, NugetStore.VsixSupportedVsVersion vsixSupportedVsVersion)
        : base(launcher, store, null)
    {
        this.packageId = packageId;
        this.vsixSupportedVsVersion = vsixSupportedVsVersion;
        SetStatus(Strings.ReportChecking, isAction: false);
        ExecuteActionCommand = new AnonymousTaskCommand(ServiceProvider, ExecuteAction) { IsEnabled = false };
    }

    /// <inheritdoc/>
    public override string Name => Strings.VisualStudioExtension;

    /// <inheritdoc/>
    public override string FullName => Name;

    /// <summary>
    /// Gets whether the latest version of the VSIX package is installed.
    /// </summary>
    /// <remarks>This property is updated by <see cref="UpdateFromStore"/> and requires the latest Nuget package to be in the local store.</remarks>
    public bool IsLatestVersionInstalled { get { return isLatestVersionInstalled; } private set { SetValue(ref isLatestVersionInstalled, value); } }

    /// <summary>
    /// Gets the current status of the VSIX package.
    /// </summary>
    public string Status { get { return status; } private set { SetValue(ref status, value); } }

    /// <summary>
    /// Gets the tooltip of the button: the action to do and the Visual Studio version, in full.
    /// </summary>
    public string? ToolTip { get { return toolTip; } private set { SetValue(ref toolTip, value); } }

    /// <summary>
    /// Gets a command that will download the latest version of the VSIX and install it on all compatible versions of Visual Studio.
    /// </summary>
    public ICommandBase ExecuteActionCommand { get; }

    /// <summary>
    /// Gets whether this is the extension of an older Visual Studio, for older Stride projects.
    /// </summary>
    public bool IsLegacy => vsixSupportedVsVersion == NugetStore.VsixSupportedVsVersion.VS2022;

    /// <summary>
    /// Gets whether a Visual Studio this extension installs on is installed.
    /// </summary>
    public bool IsVisualStudioInstalled => VisualStudioVersions.AvailableInstances.Any(ide => InstallsOn(vsixSupportedVsVersion, ide.InstallationVersion));

    /// <summary>
    /// Gets the link to download Visual Studio, for when <see cref="IsVisualStudioInstalled"/> is false.
    /// </summary>
    public string VisualStudioDownloadText => string.Format(Strings.VisualStudioDownloadPage, VisualStudioVersion, MinimumVisualStudioVersion);

    /// <inheritdoc/>
    protected override string InstallErrorMessage => Strings.ErrorInstallingVSIX;

    /// <inheritdoc/>
    protected override string UninstallErrorMessage => Strings.ErrorUninstallingVSIX;

    public async Task UpdateFromStore()
    {
        Dispatcher.Invoke(() => SetStatus(Strings.ReportChecking, isAction: false));
        await UpdateVersionsFromStore();
        await Dispatcher.InvokeAsync(UpdateStatus);
    }

    /// <inheritdoc/>
    protected override void UpdateStatus()
    {
        base.UpdateStatus();
        // No package for this Visual Studio, installed or on the feeds: one not published yet
        var isAvailable = LocalPackage is not null || ServerPackage is not null;
        var newStatus = isAvailable ? Strings.VSIXVerbReinstall : Strings.VSIXNotAvailable;
        if (CanBeDownloaded)
        {
            newStatus = LocalPackage is null ? Strings.VSIXVerbInstall : Strings.VSIXVerbUpdate;
            IsLatestVersionInstalled = false;
        }

        // Enable the control only if there is an eligible package for the VS extension, and a Visual Studio to install it in.
        ExecuteActionCommand.IsEnabled = IsVisualStudioInstalled && isAvailable;
        SetStatus(newStatus, isAction: isAvailable);
    }

    /// <summary>
    /// Whether the extension for <paramref name="vsVersion"/> installs on a Visual Studio of <paramref name="installationVersion"/>.
    /// </summary>
    internal static bool InstallsOn(NugetStore.VsixSupportedVsVersion vsVersion, Version? installationVersion) => vsVersion switch
    {
        NugetStore.VsixSupportedVsVersion.VS2022 => installationVersion?.Major == 17,
        NugetStore.VsixSupportedVsVersion.VS2026 => installationVersion is not null && installationVersion >= VisualStudioVersions.StrideExtensionMinimumVersion,
        _ => false,
    };

    /// <summary>
    /// Whether <paramref name="version"/> of the package is one for <paramref name="vsVersion"/>. A pre-release belongs to
    /// the line of its version: 4.4.0-beta1 is a package for Visual Studio 2026, as 4.4.0 is.
    /// </summary>
    internal static bool IsFor(NugetStore.VsixSupportedVsVersion vsVersion, PackageVersion version)
    {
        var (minVersion, maxVersion) = NugetStore.VsixPackageVersions[vsVersion];
        return version.Version >= minVersion.Version && version.Version < maxVersion.Version;
    }

    private string VisualStudioVersion => vsixSupportedVsVersion switch
    {
        NugetStore.VsixSupportedVsVersion.VS2022 => "2022",
        NugetStore.VsixSupportedVsVersion.VS2026 => "2026",
        _ => "",
    };

    private string MinimumVisualStudioVersion => vsixSupportedVsVersion switch
    {
        NugetStore.VsixSupportedVsVersion.VS2022 => "17.0",
        _ => VisualStudioVersions.StrideExtensionMinimumVersion.ToString(),
    };

    /// <param name="status">An action verb (Install, Update...), or a status (Checking...).</param>
    private void SetStatus(string status, bool isAction)
    {
        // Short: the tooltip says it in full
        Status = IsLegacy ? string.Format(Strings.VisualStudioLegacyExtensionStatus, VisualStudioVersion, status) : $"VS {VisualStudioVersion}: {status}";
        ToolTip = !isAction ? null
            : !IsVisualStudioInstalled ? string.Format(Strings.ToolTipVisualStudioNotInstalled, VisualStudioVersion, MinimumVisualStudioVersion)
            : IsLegacy ? string.Format(Strings.ToolTipVisualStudioLegacyExtension, status, VisualStudioVersion)
            : string.Format(Strings.ToolTipVisualStudioExtension, status, VisualStudioVersion);
    }

    /// <inheritdoc/>
    protected override void UpdateInstallStatus()
    {
        switch (CurrentProgressAction)
        {
            case ProgressAction.Download:
                CurrentProcessStatus = string.Format(Strings.ReportDownloadingVSIX, CurrentProgress);
                break;
            case ProgressAction.Install:
                CurrentProcessStatus = string.Format(Strings.ReportInstallingVSIX, CurrentProgress);
                break;
            case ProgressAction.Delete:
                CurrentProcessStatus = string.Format(Strings.ReportDeletingVersion, FullName, CurrentProgress);
                break;
        }
    }

    /// <inheritdoc/>
    protected override async Task UpdateVersionsFromStore(Action<int, int>? unusedPackagesProgress = null)
    {
        LocalPackage = await Launcher.RunLockTask(() => Store.GetLocalPackages(packageId).Where(package => IsFor(vsixSupportedVsVersion, package.Version)).OrderByDescending(p => p.Version).FirstOrDefault());
        ServerPackage = await Launcher.RunLockTask(() => Store.FindSourcePackagesById(packageId, CancellationToken.None).Result.Where(package => IsFor(vsixSupportedVsVersion, package.Version)).OrderByDescending(p => p.Version).FirstOrDefault());
    }

    public async Task ExecuteAction()
    {
        await Task.Run(async () =>
        {
            await Download(false);

            IsProcessing = true;
            string checkingStatus = Strings.ReportChecking;
            try
            {
                CurrentProcessStatus = checkingStatus;
                IsProcessing = false;
                await ServiceProvider.Get<IDialogService>().MessageBoxAsync(Strings.VSIXInstallSucessful, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception e)
            {
                CurrentProcessStatus = checkingStatus;
                IsProcessing = false;
                var message = $"{Strings.ErrorInstallingVSIX}{e.FormatSummary(true)}";
                await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            UpdateStatus();
        });
    }
}
