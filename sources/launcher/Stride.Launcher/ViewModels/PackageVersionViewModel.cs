// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp) 
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics;
using Stride.Core;
using Stride.Core.Extensions;
using Stride.Core.Packages;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Launcher.Assets.Localization;
using Stride.Launcher.Services;

namespace Stride.Launcher.ViewModels;

/// <summary>
/// A view model class that represents a Nuget package, as it exists both locally and on a remote server.
/// </summary>
public abstract class PackageVersionViewModel : DispatcherViewModel
{
    protected NugetLocalPackage? LocalPackage;
    protected NugetServerPackage? ServerPackage;
    private ProgressAction currentProgressAction;
    private int currentProgress;
    private bool isProcessing;
    private bool canBeDownloaded;
    private bool canDelete;
    private string? currentProcessStatus;

    /// <summary>
    /// Initializes a new instance of the <see cref="PackageVersionViewModel"/> class.
    /// </summary>
    /// <param name="launcher">The parent <see cref="MainViewModel"/> instance.</param>
    /// <param name="store">The related <see cref="NugetStore"/> instance.</param>
    /// <param name="localPackage">The local package of this version, if a local package exists.</param>
    internal PackageVersionViewModel(MainViewModel launcher, NugetStore store, NugetLocalPackage? localPackage)
        : base(launcher.SafeArgument(nameof(launcher)).ServiceProvider)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(store);

        Launcher = launcher;
        Store = store;
        LocalPackage = localPackage;
        DownloadCommand = new AnonymousTaskCommand(ServiceProvider, () => Download(true));
        DeleteCommand = new AnonymousTaskCommand(ServiceProvider, () => Delete(true, true)) { IsEnabled = CanDelete };
        UpdateStatusInternal();
    }

    /// <summary>
    /// Gets the short name of this version.
    /// </summary>
    public abstract string Name { get; }

    /// <summary>
    /// Gets the full name of this version.
    /// </summary>
    public abstract string FullName { get; }

    /// <summary>
    /// Gets the installation path of this version, or <c>null</c> if it is not installed.
    /// </summary>
    public virtual string? InstallPath => LocalPackage?.Path;

    /// <summary>
    /// Gets the installed version of this package, or <c>null</c> if it is not installed.
    /// </summary>
    public PackageVersion? InstalledVersion => LocalPackage?.Version;

    /// <summary>
    /// Gets whether a download is available for this version, being an update or a first install.
    /// </summary>
    public virtual bool CanBeDownloaded { get { return canBeDownloaded; } private set { SetValue(ref canBeDownloaded, value); } }

    /// <summary>
    /// Gets whether this package is installed and can be deleted.
    /// </summary>
    public virtual bool CanDelete { get { return canDelete; } private set { SetValue(ref canDelete, value); } }

    /// <summary>
    /// Gets the progress of the current download, in percents.
    /// </summary>
    public ProgressAction CurrentProgressAction { get { return currentProgressAction; } private set { SetValue(ref currentProgressAction, value); } }

    /// <summary>
    /// Gets the progress of the current download, in percents.
    /// </summary>
    public int CurrentProgress { get { return currentProgress; } private set { SetValue(ref currentProgress, value); } }

    /// <summary>
    /// Gets whether this version is being processed, being installed, upgraded or deleted.
    /// </summary>
    public bool IsProcessing { get { return isProcessing; } protected set { SetValue(ref isProcessing, value); } }

    /// <summary>
    /// Gets a string representing the current status while this version is being installed, upgraded or deleted.
    /// </summary>
    public string? CurrentProcessStatus { get { return currentProcessStatus; } protected set { SetValue(ref currentProcessStatus, value); } }

    /// <summary>
    /// Gets the command that will download the latest version of the associated package and deploy it.
    /// </summary>
    public ICommandBase DownloadCommand { get; }

    /// <summary>
    /// Gets the command that will delete the associated package.
    /// </summary>
    public CommandBase DeleteCommand { get; }

    public MainViewModel Launcher { get; }

    /// <summary>
    /// Gets the related <see cref="NugetStore"/> instance.
    /// </summary>
    protected NugetStore Store { get; }

    /// <summary>
    /// Gets the message to display when an error occurs during the install of this package.
    /// </summary>
    protected abstract string InstallErrorMessage { get; }

    /// <summary>
    /// Gets the message to display when an error occurs during the uninstall of this package.
    /// </summary>
    protected abstract string UninstallErrorMessage { get; }

    /// <summary>
    /// Updates all the versions of this type from the store. This method should update the <see cref="LocalPackage"/> and <see cref="ServerPackage"/>
    /// for each version of the same type, remove versions that do not exist anymore, and add new versions.
    /// </summary>
    /// <param name="unusedPackagesProgress">Called before each package that no version uses anymore is removed, with the count removed so far and the total.</param>
    /// <returns>A task that completes when the versions are updated.</returns>
    protected abstract Task UpdateVersionsFromStore(Action<int, int>? unusedPackagesProgress = null);

    /// <summary>
    /// Updates the status of this version, synchronizing the different properties and command state of the view model with the local and server packages status.
    /// </summary>
    protected virtual void UpdateStatus()
    {
        UpdateStatusInternal();
    }

    protected void UpdateProgress(ProgressAction action, int progress)
    {
        CurrentProgressAction = action;
        CurrentProgress = progress;
        UpdateInstallStatus();
    }

    /// <summary>
    /// Updates the <see cref="CurrentProcessStatus"/> property according to the <see cref="CurrentProgress"/> value.
    /// </summary>
    protected abstract void UpdateInstallStatus();

    /// <summary>
    /// Executes some actions before starting to download this version.
    /// </summary>
    protected virtual void BeforeDownload()
    {
        // Intentionally does nothing.
    }

    /// <summary>
    /// Executes some actions after downloading and installing this version.
    /// </summary>
    protected virtual void AfterDownload()
    {
        // Intentionally does nothing.
    }

    /// <summary>
    /// Attempts to install companion packages alongside the primary one (e.g. the Avalonia
    /// editor alongside the WPF one, or vice versa). Failures are silently ignored so that
    /// missing companions — which is the normal state once only one editor flavour is
    /// published — do not block the install.
    /// </summary>
    /// <param name="version">The version that was just installed.</param>
    /// <param name="progress">The progress report of the install, which the companion installs report to as well.</param>
    protected virtual Task TryInstallCompanionsAsync(PackageVersion version, ProgressReport progress) => Task.CompletedTask;

    /// <summary>
    /// Downloads the latest version of this package. If a version is already in the local store, it will be deleted first.
    /// </summary>
    /// <param name="displayErrorMessage">Indicates whether to display error message boxes when an error occurs.</param>
    /// <returns>A task that completes when the latest version has been downloaded.</returns>
    /// <remarks>
    /// This method will invoke, from a worker thread, <see cref="BeforeDownload"/> before doing anything, and <see cref="AfterDownload"/>
    /// if the download successfully completed without exception. In every case, it will also invoke <see cref="UpdateVersionsFromStore"/>
    /// before completing.
    /// </remarks>
    public Task Download(bool displayErrorMessage)
    {
        BeforeDownload();

        return Task.Run(async () =>
        {
            IsProcessing = true;
            Debug.Assert(ServerPackage is not null);

            // Uninstall previous version first, if it exists
            if (LocalPackage is not null)
            {
                try
                {
                    CurrentProcessStatus = null;
                    using var progressReport = new ProgressReport(Store, ServerPackage);
                    progressReport.ProgressChanged += (action, progress) => { Dispatcher.InvokeAsync(() => { UpdateProgress(action, progress); }).Forget(); };
                    progressReport.UpdateProgress(ProgressAction.Delete, -1);
                    await UninstallLocalPackage(progressReport);
                    CurrentProcessStatus = null;
                }
                catch (OperationCanceledException)
                {
                    // The user kept the running version: nothing was removed, so nothing is installed over it.
                    CurrentProcessStatus = null;
                    await UpdateVersionsFromStore();
                    IsProcessing = false;
                    return;
                }
                catch (Exception e)
                {
                    if (displayErrorMessage)
                    {
                        var message = $"{UninstallErrorMessage}{e.FormatSummary(true)}";
                        await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Error);
                        await UpdateVersionsFromStore();
                        IsProcessing = false;
                        return;
                    }

                    IsProcessing = false;
                    throw;
                }
            }

            // Then download and install the latest version.
            bool downloadCompleted = false;
            try
            {
                using (var progressReport = new ProgressReport(Store, ServerPackage))
                {
                    progressReport.ProgressChanged += (action, progress) => { Dispatcher.InvokeAsync(() => { UpdateProgress(action, progress); }).Forget(); };
                    TrackInstallProgress(progressReport);
                    progressReport.UpdateProgress(ProgressAction.Install, -1);
                    await Store.InstallPackage(ServerPackage.Id, ServerPackage.Version, ServerPackage.TargetFrameworks, progressReport);
                    downloadCompleted = true;

                    await TryInstallCompanionsAsync(ServerPackage.Version, progressReport);
                }

                AfterDownload();
            }
            catch (Exception e)
            {
                // Rollback: try to delete the broken package (i.e. if it is installed with NuGet but had a failure during Install scripts)
                try
                {
                    var localPackage = Store.FindLocalPackage(ServerPackage.Id, ServerPackage.Version);
                    if (localPackage is not null)
                    {
                        await Store.UninstallPackage(localPackage, null);
                    }
                }
                catch
                {
                    // Note: quite a bad state: rollback (uninstall) failed
                    //       we don't display the message to not confuse the user even more with an intermediate uninstall error message before the install error message
                }

                if (displayErrorMessage)
                {
                    var message = $@"**{InstallErrorMessage}**
### Log
```
{Launcher.LogMessages}
```

### Exception
```
{e.FormatSummary(false).TrimEnd(Environment.NewLine.ToCharArray())}
```";
                    await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                throw;
            }
            finally
            {
                await UpdateVersionsFromStore(ReportUnusedPackagesRemoval);
                IsProcessing = false;
            }
        });
    }

    /// <summary>
    /// Gets the question asked before <see cref="DeleteCommand"/> deletes this version.
    /// </summary>
    protected virtual string DeleteConfirmationMessage => string.Format(Strings.ConfirmUninstall, FullName);

    /// <summary>
    /// Executes some actions once <see cref="DeleteCommand"/> uninstalled the package of this version.
    /// </summary>
    protected virtual void AfterUninstall()
    {
        // Intentionally does nothing.
    }

    /// <summary>
    /// Uninstalls the packages of this version, for <see cref="DeleteCommand"/> and before an update installs another build.
    /// </summary>
    /// <param name="progressReport">The progress of the uninstallation.</param>
    protected virtual Task UninstallLocalPackage(ProgressReport progressReport) => Store.UninstallPackage(LocalPackage!, progressReport);

    protected async Task Delete(bool displayErrorMessage, bool askConfirmation)
    {
        bool proceed = !askConfirmation;
        if (askConfirmation)
        {
            var message = DeleteConfirmationMessage;
            var confirmResult = await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.YesNo);
            proceed = confirmResult == MessageBoxResult.Yes;
        }
        if (proceed)
        {
            await Task.Run(() => DeleteInternal(displayErrorMessage));
        }
    }

    private async Task DeleteInternal(bool displayErrorMessage)
    {
        IsProcessing = true;
        Debug.Assert(LocalPackage is not null);
        try
        {
            using var progressReport = new ProgressReport(Store, ServerPackage);
            progressReport.ProgressChanged += (action, progress) => { Dispatcher.InvokeAsync(() => { UpdateProgress(action, progress); }).Forget(); };
            progressReport.UpdateProgress(ProgressAction.Delete, -1);
            CurrentProcessStatus = string.Format(Strings.ReportDeletingVersion, FullName);
            await UninstallLocalPackage(progressReport);
            AfterUninstall();
            GameStudioEditors.RemoveMacBundleWhenNoneInstalled(Store, ToolUpdater.Log.Write);
        }
        catch (OperationCanceledException)
        {
            // The user kept the version: it is still installed.
            CurrentProcessStatus = null;
        }
        catch (Exception e)
        {
            if (displayErrorMessage)
            {
                var message = $"{UninstallErrorMessage}{e.FormatSummary(true)}";
                await ServiceProvider.Get<IDialogService>().MessageBoxAsync(message, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            throw;
        }
        finally
        {
            await UpdateVersionsFromStore(ReportUnusedPackagesRemoval);
            CurrentProcessStatus = null;
            IsProcessing = false;
        }
    }

    // As the CLI shows it: the size downloaded so far (no total: NuGet learns each size only as its download starts),
    // then the packages installed. Without the version: the row is that version's, and narrow.
    private void TrackInstallProgress(ProgressReport progressReport)
    {
        progressReport.DownloadProgressChanged += downloadedBytes => Dispatcher.InvokeAsync(() =>
        {
            CurrentProgress = 0;
            CurrentProcessStatus = string.Format(Strings.ReportDownloadingSize, DownloadSize.Format(downloadedBytes));
        }).Forget();
        progressReport.InstallProgressChanged += (installed, total) => Dispatcher.InvokeAsync(() =>
        {
            CurrentProgress = 100 * installed / total;
            CurrentProcessStatus = string.Format(Strings.ReportInstallingPackages, installed, total);
        }).Forget();
    }

    // The packages the removed version used go too, one by one: the row shows how far it is, rather than an empty bar
    private void ReportUnusedPackagesRemoval(int removed, int total)
        => Dispatcher.InvokeAsync(() =>
        {
            CurrentProgress = 100 * removed / total;
            CurrentProcessStatus = string.Format(Strings.ReportRemovingUnusedPackages, removed, total);
        }).Forget();

    private void UpdateStatusInternal()
    {
        CanBeDownloaded = (LocalPackage is null && ServerPackage is not null) || (LocalPackage is not null && ServerPackage is not null && LocalPackage.Version < ServerPackage.Version);
        CanDelete = LocalPackage is not null;
        DownloadCommand.IsEnabled = CanBeDownloaded;
    }
}
