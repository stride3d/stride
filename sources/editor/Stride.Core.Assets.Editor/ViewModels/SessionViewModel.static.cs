// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable

using System.Diagnostics;
using System.Text;
using Stride.Core.Assets.Editor.Components.TemplateDescriptions;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Templates;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Presentation.Commands;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Presentation.Windows;
using Stride.Core.Translation;
using Stride.Core.Assets.Editor.ViewModels.Progress;
using Stride.Core.Assets.Presentation.ViewModels.Logs;

namespace Stride.Core.Assets.Editor.ViewModels;

partial class SessionViewModel
{
    private static SessionViewModel? instance;
    private static readonly SemaphoreSlim semaphore = new(1, 1);

    /// <summary>
    /// The current instance of <see cref="SessionViewModel"/>.
    /// </summary>
    /// <remarks>Accessing this property is allowed only from view-side code, in places it would be hard to get otherwise.</remarks>
    public static SessionViewModel Instance
    {
        get
        {
            semaphore.Wait();
            try
            {
                // This getter should only be legitimately called when the session has been created.
                // Therefore we assume isn't null here.
                Debug.Assert(instance is not null);
                return instance!;
            }
            finally
            {
                semaphore.Release();
            }
        }
    }

    /// <summary>
    /// The current instance of <see cref="SessionViewModel"/>, or null when no session is open.
    /// </summary>
    /// <remarks>For view-side code that also runs without a session, such as a converter.</remarks>
    public static SessionViewModel? CurrentInstance
    {
        get
        {
            semaphore.Wait();
            try
            {
                return instance;
            }
            finally
            {
                semaphore.Release();
            }
        }
    }

    /// <summary>
    /// Creates a new session from a template (a new project), and opens it.
    /// </summary>
    /// <returns>The session, or <c>null</c> when the template could not be run.</returns>
    public static Task<SessionViewModel?> CreateNewSessionAsync(NewSessionParameters newSessionParameters, IMainViewModel main, IViewModelServiceProvider serviceProvider)
    {
        return WithLoadingMarkerAsync(serviceProvider, null, () => CreateNewSessionCoreAsync(newSessionParameters, main, serviceProvider));
    }

    private static async Task<SessionViewModel?> CreateNewSessionCoreAsync(NewSessionParameters newSessionParameters, IMainViewModel main, IViewModelServiceProvider serviceProvider)
    {
        var loggerResult = new LoggerResult();
        var session = new PackageSession
        {
            LoadEditorPackages = true,
            EditorToolkit = main.EditorToolkitName,
            // A plugin built for a newer editor is not loaded
            AssemblyLoadCheck = serviceProvider.TryGet<IAssetsPluginService>()?.AssemblyLoadCheck,
            // Nothing is switched off for a new project yet; in safe mode, only the built-in plugins load
            CompanionPackageFilter = serviceProvider.TryGet<IAssetsPluginService>()?.GetCompanionPackageFilter(null),
            // The user's extensions load with every session
            CompanionPackageSource = serviceProvider.TryGet<IAssetsPluginService>()?.GetCompanionPackageSource(),
        };

        var workProgress = new WorkProgressViewModel(serviceProvider, loggerResult)
        {
            Title = Tr._p("Title", "Creating session..."),
            KeepOpen = KeepOpen.OnWarningsOrErrors,
            IsIndeterminate = true,
            IsCancellable = false
        };
        workProgress.RegisterProgressStatus(loggerResult, true);

        // Solution dir is either the given solution location, or Output/Name
        var hasSolutionLocation = !string.IsNullOrWhiteSpace(newSessionParameters.SolutionLocation);
        var baseOutputDir = UPath.Combine<UDirectory>(newSessionParameters.OutputDirectory, newSessionParameters.OutputName);

        var solutionDir = hasSolutionLocation ? newSessionParameters.SolutionLocation : baseOutputDir;
        // Output dir is Output/Name/Name
        var outputDir = baseOutputDir;

        var parameters = new SessionTemplateGeneratorParameters
        {
            Name = newSessionParameters.OutputName,
            OutputDirectory = outputDir,
            Description = newSessionParameters.TemplateDescription,
            Session = session,
            Logger = loggerResult,
        };

        var generator = TemplateManager.FindTemplateGenerator(parameters);
        if (generator == null)
        {
            await serviceProvider.Get<IDialogService>().MessageBoxAsync(Tr._p("Message", "Unable to retrieve template generator for the selected template. Aborting."), MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        var solutionName = !string.IsNullOrWhiteSpace(newSessionParameters.SolutionName) ? newSessionParameters.SolutionName : newSessionParameters.OutputName;
        solutionName = solutionName.EndsWith(SolutionExtension, StringComparison.OrdinalIgnoreCase) ? solutionName : solutionName + SolutionExtension;
        session.SolutionPath = UPath.Combine<UFile>(solutionDir, solutionName);
        session.VisualStudioVersion = PackageSession.DefaultVisualStudioVersion;

        if (!await TemplateGeneratorHelper.RunTemplateGeneratorSafe(generator, parameters, workProgress))
        {
            await workProgress.NotifyWorkFinished(true, loggerResult.HasErrors);
            return null;
        }

        SessionViewModel sessionViewModel;
        try
        {
            var sessionServices = CreateSessionServices(serviceProvider, out var undoRedoService);

            // Create the actual session view model, which owns its services from now on
            try
            {
                sessionViewModel = new SessionViewModel(sessionServices, session, main, loggerResult);
            }
            catch
            {
                sessionServices.Dispose();
                throw;
            }

            try
            {
                // Load assets from packages
                sessionViewModel.LoadAssetsFromPackages(loggerResult, workProgress);

                // Automatically select a start-up package.
                sessionViewModel.AutoSelectCurrentProject();

                sessionViewModel.LoadDocumentation();

                // Copy the result of the asset loading to the log panel.
                sessionViewModel.AssetLog.AddLogger(LogKey.Get(AssetLogViewModel.SessionLogName), loggerResult);

                // Now resize the undo stack to the correct size.
                undoRedoService.Resize(200);

                // And initialize the actions view model
                sessionViewModel.ActionHistory.Initialize();
            }
            catch
            {
                sessionViewModel.Destroy();
                throw;
            }
        }
        finally
        {
            await workProgress.NotifyWorkFinished(false, loggerResult.HasErrors);
        }

        await SetInstanceAsync(sessionViewModel);
        return sessionViewModel;
    }

    /// <summary>
    /// Opens the session of the given solution or package file.
    /// </summary>
    /// <returns>The session, or <c>null</c> when it could not be opened or the opening was cancelled.</returns>
    public static Task<SessionViewModel?> OpenSessionAsync(UFile path, PackageSessionResult sessionResult, IMainViewModel main, IViewModelServiceProvider serviceProvider, CancellationToken token = default)
    {
        return OpenSessionAsync(path, loadParameters => PackageSession.Load(path, sessionResult, loadParameters), sessionResult, main, serviceProvider, token);
    }

    /// <summary>
    /// Opens the session of the given file that the given action loads into <paramref name="sessionResult"/>, such as
    /// <see cref="PackageSession.LoadWithoutMSBuild"/> for the projects that tests write.
    /// </summary>
    /// <param name="path">The solution or package file of the session.</param>
    /// <param name="load">Loads the session into <paramref name="sessionResult"/>, with the load parameters of the editor.</param>
    /// <returns>The session, or <c>null</c> when it could not be opened or the opening was cancelled.</returns>
    public static Task<SessionViewModel?> OpenSessionAsync(UFile path, Action<PackageLoadParameters> load, PackageSessionResult sessionResult, IMainViewModel main, IViewModelServiceProvider serviceProvider, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(load);
        return WithLoadingMarkerAsync(serviceProvider, path, () => OpenSessionCoreAsync(path, load, sessionResult, main, serviceProvider, token));
    }

    // The plugins join the session while it loads: the editor's marker says so until the session has opened (the plugin host
    // removes it once they have initialized it), so that a crash meanwhile is known at the next start. A session that failed
    // to open, or whose opening was cancelled, did not crash: its marker goes at once.
    private static async Task<SessionViewModel?> WithLoadingMarkerAsync(IViewModelServiceProvider serviceProvider, UFile? path, Func<Task<SessionViewModel?>> open)
    {
        var marker = serviceProvider.TryGet<IAssetsPluginService>()?.LoadingMarker;
        marker?.Write(path);
        SessionViewModel? session = null;
        try
        {
            session = await open();
            return session;
        }
        finally
        {
            if (session is null)
                marker?.Remove();
        }
    }

    private static async Task<SessionViewModel?> OpenSessionCoreAsync(UFile path, Action<PackageLoadParameters> load, PackageSessionResult sessionResult, IMainViewModel main, IViewModelServiceProvider serviceProvider, CancellationToken token)
    {
        // The services of the session: the session view model owns them once it is made, and they go if it is not
        var sessionServices = CreateSessionServices(serviceProvider, out var undoRedoService);
        try
        {
            var sessionViewModel = await OpenSessionCoreAsync(path, load, sessionResult, main, serviceProvider, sessionServices, undoRedoService, token);
            if (sessionViewModel is null)
                sessionServices.Dispose();
            return sessionViewModel;
        }
        catch
        {
            sessionServices.Dispose();
            throw;
        }
    }

    private static async Task<SessionViewModel?> OpenSessionCoreAsync(UFile path, Action<PackageLoadParameters> load, PackageSessionResult sessionResult, IMainViewModel main, IViewModelServiceProvider serviceProvider, ViewModelServiceProvider sessionServices, UndoRedoService undoRedoService, CancellationToken token)
    {
        var cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        token = cancellationSource.Token;
        var workProgress = new WorkProgressViewModel(serviceProvider, sessionResult)
        {
            Title = EditorPath.EditorEnvironment != null
                ? $"{Tr._p("Title", "Opening session...")} ({EditorPath.EditorEnvironment})"
                : Tr._p("Title", "Opening session..."),
            KeepOpen = KeepOpen.OnWarningsOrErrors,
            IsIndeterminate = true,
            IsCancellable = true,
            CancelCommand = new AnonymousCommand(serviceProvider, cancellationSource.Cancel)
        };
        workProgress.RegisterProgressStatus(sessionResult, true);

        serviceProvider.Get<IEditorDialogService>().ShowProgressWindow(workProgress);

        // Whether the user agreed to upgrade a package during the load (the upgrade question)
        var upgradeAccepted = false;
        // Whether the load threw, maybe once the session view model was made
        var loadFailed = false;

        // Ensure the loading is finished
        SessionViewModel? sessionViewModel;
        try
        {
            sessionViewModel = await Task.Run(() =>
            {
                SessionViewModel? result = null;
                try
                {
                    // Load the session file (package or solution)
                    var loadParameters = CreatePackageLoadParameters(serviceProvider, path, main.EditorToolkitName, token);
                    var requestUpgrade = loadParameters.PackageUpgradeRequested!;
                    loadParameters.PackageUpgradeRequested = (package, pendingUpgrades) =>
                    {
                        var answer = requestUpgrade(package, pendingUpgrades);
                        upgradeAccepted |= PackageLoadParameters.ShouldUpgrade(answer);
                        return answer;
                    };
                    load(loadParameters);
                    if (!token.IsCancellationRequested)
                    {
                        // Load references
                        sessionResult.Session.LoadMissingReferences(sessionResult);

                        // A revert of the last upgrade, kept unfinished, put back the files the session read: it loads again, to
                        // upgrade them again
                        if (sessionResult.Session.RevertedUnfinishedUpgrade is { } revert)
                        {
                            if (revert.NotPutBack.Count > 0)
                            {
                                sessionResult.Error(Tr._p("Log", "Some files of the last upgrade could not be put back as they were: copy them from the backup folder the log names, then open the project again."));
                                return null;
                            }
                            sessionResult.Info(Tr._p("Log", "The last upgrade is reverted: the project opens again, to upgrade it."));
                            sessionResult.Session.Dispose();
                            load(loadParameters);
                            sessionResult.Session.LoadMissingReferences(sessionResult);
                        }

                        // A failed upgrade didn't load what it failed on. A reverted one has something to fix before the project
                        // upgrades again: it doesn't open. A kept one opens again from its files, where the banner shows what is left.
                        var outcomes = sessionResult.Session.UpgradeReport.Projects.Select(x => x.Outcome).ToList();
                        if (outcomes.Contains(UpgradeOutcome.PartlyReverted))
                        {
                            sessionResult.Error(Tr._p("Log", "The upgrade failed, and some files could not be put back as they were: copy them from the backup folder the log names, then open the project again and mark its upgrade as finished."));
                            return null;
                        }
                        if (outcomes.Contains(UpgradeOutcome.Reverted))
                        {
                            sessionResult.Error(Tr._p("Log", "The upgrade failed and was reverted: every project is on its version again. Fix the errors of the log (the backup folder has the report of the upgrade), then open the project again to upgrade it."));
                            return null;
                        }
                        if (outcomes.Contains(UpgradeOutcome.Kept))
                        {
                            sessionResult.Info(Tr._p("Log", "The upgrade failed and was kept unfinished: the project opens again, with the steps left to retry or to do by hand."));
                            sessionResult.Session.Dispose();
                            load(loadParameters);
                            sessionResult.Session.LoadMissingReferences(sessionResult);
                        }

                        // Create the session view model (in the UI thread)
                        var dispatcher = serviceProvider.Get<IDispatcherService>();
                        result = dispatcher.Invoke(() => new SessionViewModel(sessionServices, sessionResult.Session, main, sessionResult));

                        // Build asset view models
                        result.LoadAssetsFromPackages(sessionResult, workProgress, token);
                    }
                }
                catch (Exception ex)
                {
                    sessionResult.Error(Tr._p("Log", "There was a problem opening the solution."), ex);
                    loadFailed = true;
                }
                return result;
            }, token);

            if (sessionViewModel is null || loadFailed || token.IsCancellationRequested)
            {
                // A view model made for a failed or cancelled open goes, with what it subscribed to and its session
                sessionViewModel?.Destroy();
                sessionResult.OperationCancelled = token.IsCancellationRequested;
                return null;
            }

            sessionViewModel.AutoSelectCurrentProject();

            sessionViewModel.LoadDocumentation();

            // Now resize the undo stack to the correct size.
            undoRedoService.Resize(200);

            // And initialize the actions view model
            sessionViewModel.ActionHistory.Initialize();

            // Copy the result of the asset loading to the log panel.
            sessionViewModel.AssetLog.AddLogger(LogKey.Get(AssetLogViewModel.SessionLogName), sessionResult);

            sessionViewModel.CheckConsistency();
            sessionViewModel.CheckAssetReplacements();

            sessionResult.OperationCancelled = token.IsCancellationRequested;
        }
        finally
        {
            // Always notify completion so the progress window can close, even if loading failed,
            // was cancelled, or threw. Otherwise it stays open as a blocking window and leaves the
            // main window disabled.
            await workProgress.NotifyWorkFinished(token.IsCancellationRequested, sessionResult.HasErrors);
        }

        await SetInstanceAsync(sessionViewModel);

        // A package upgrade that the user accepted has already rewritten some files (code, projects): the session is saved now,
        // so that its assets match them and the upgrade and its backup complete. The other changes of a load (assets in an
        // older format, or fixed up: a URL taken twice, a child scene that does not name its parent) are unsaved changes like
        // any other: the user saves them, or is asked on close, and the first save backs up the files it overwrites.
        var loadedSession = sessionResult.Session;
        var loadChangedPackages = loadedSession.LocalPackages.Any(package => package.IsDirty || package.Assets.IsDirty);
        if (loadChangedPackages && upgradeAccepted)
            await sessionViewModel.SaveSessionAsync();    // save persists the upgrade and disarms the backup
        else if (!loadChangedPackages)
            loadedSession.DisarmUpgradeBackup();         // clean load: nothing to back up

        sessionViewModel.UpdateHasUnsavedChanges();

        // A retry asked when the project opened, which still leaves steps: say which, as the banner does after its retry
        var retryLeft = loadedSession.UpgradeReport.Projects
            .Select(project => (project.ProjectFullPath.GetFileNameWithoutExtension(), Steps: (IReadOnlyList<UpgradeStepInfo>)project.Upgraders.Where(x => x.IsRetry)
                .SelectMany(x => x.Steps).Where(x => x.IsLeftover)
                .Select(x => x.Id is null ? new UpgradeStepInfo("", x.Title, null) : new UpgradeStepInfo(x.Id, x.Title, x.HelpLink)).ToList()))
            .Where(x => x.Steps.Count > 0)
            .ToList();
        if (retryLeft.Count > 0)
            await serviceProvider.Get<IDialogService>().MessageBoxAsync(UpgradeReportBannerViewModel.FormatRetryResult(retryLeft), MessageBoxButton.OK, MessageBoxImage.Warning);

        return sessionViewModel;
    }

    /// <summary>
    /// Creates the scope of the session, a child of the editor's services, with the services that live as long as the session:
    /// selection, copy/paste and undo/redo. The plugins add theirs when they join the session.
    /// </summary>
    /// <param name="serviceProvider">The services of the editor.</param>
    /// <param name="undoRedoService">The undo/redo service, sized to 0 so that the loading (asset upgrades) cannot be undone.</param>
    private static ViewModelServiceProvider CreateSessionServices(IViewModelServiceProvider serviceProvider, out UndoRedoService undoRedoService)
    {
        var sessionServices = new ViewModelServiceProvider(serviceProvider);

        // Create the service that handles selection
        var selectionService = new SelectionService(serviceProvider.Get<IDispatcherService>());

        // Create the service that handles copy/paste
        var copyPasteService = new CopyPasteService();

        // Create the undo/redo service for this session. We use an initial size of 0 to prevent asset upgrade to be cancellable.
        undoRedoService = new UndoRedoService(0);

        // Register the session-specific services
        sessionServices.RegisterService(undoRedoService);
        sessionServices.RegisterService(copyPasteService);
        sessionServices.RegisterService(selectionService);
        return sessionServices;
    }

    private static async Task SetInstanceAsync(SessionViewModel sessionViewModel)
    {
        await semaphore.WaitAsync();
        try
        {
            instance = sessionViewModel;
        }
        finally
        {
            semaphore.Release();
        }
    }

    // The session keeps the companion filter of its first load: later loads (a dependency or a project added) give none
    private static PackageLoadParameters CreatePackageLoadParameters(IViewModelServiceProvider serviceProvider, UFile? path, string editorToolkit, CancellationToken token)
    {
        // Snapshot every file the upgrade overwrites into a timestamped backup folder under the solution.
        // Copy-on-write, so it costs nothing unless an upgrade actually runs and modifies files. The dialog
        // checkbox below can opt out; the callback updates this flag, which the session honors. The choice
        // covers the whole upgrade: only the first dialog can change it, later ones show it greyed out.
        var loadParameters = new PackageLoadParameters
        {
            CancelToken = token,
            BackupBeforeUpgrade = true,
            LoadEditorPackages = true,
            EditorToolkit = editorToolkit,
            // A plugin built for a newer editor is not loaded
            AssemblyLoadCheck = serviceProvider.TryGet<IAssetsPluginService>()?.AssemblyLoadCheck,
            // Nor the plugins switched off for this session, nor in safe mode those that are not built-in
            CompanionPackageFilter = path is not null ? serviceProvider.TryGet<IAssetsPluginService>()?.GetCompanionPackageFilter(path) : null,
            // The user's extensions load with every session
            CompanionPackageSource = serviceProvider.TryGet<IAssetsPluginService>()?.GetCompanionPackageSource(),
            // An asset of a missing plugin stays in the session as an unloadable asset
            LoadAssetsOfUnknownType = true,
        };
        var backupChoiceMade = false;
        loadParameters.PackageUpgradeRequested = (package, pendingUpgrades) =>
        {
            // Generate message (in markdown, so we need to double line feeds)
            // Note: ** is markdown
            var message = new StringBuilder();
            message.AppendLine(string.Format(Tr._p("Message", "The following dependencies in the **{0}** package need to be upgraded:"), package.Meta.Name));
            message.AppendLine();

            foreach (var pendingUpgrade in pendingUpgrades)
            {
                var target = pendingUpgrade.PackageUpgrader.Attribute.UpdatedVersionRange!.MinVersion;
                message.AppendLine(pendingUpgrade.RaisedByHandTo is { } raisedTo
                    ? string.Format(Tr._p("Message", "- The package references to **{0}** were raised by hand to **{1}**, but the {2} upgrade record of the project says **{3}**: the upgrade steps between them didn't run."), pendingUpgrade.Dependency.Name, raisedTo, pendingUpgrade.PackageUpgrader.Attribute.Name, pendingUpgrade.Dependency.Version!.MinVersion)
                        + (raisedTo == target ? "" : " " + string.Format(Tr._p("Message", "It must also be upgraded to **{0}**."), target))
                    : string.Format(Tr._p("Message", "- Dependency to **{0}** must be upgraded from version **{1}** to **{2}**"), pendingUpgrade.Dependency.Name, pendingUpgrade.Dependency.Version, pendingUpgrade.PackageUpgrader.Attribute.UpdatedVersionRange!.MinVersion));
            }

            message.AppendLine();
            // References raised by hand: the upgrade starts from the record, or from the references when the user did those steps
            var raisedByHand = pendingUpgrades.Where(x => x.RaisedByHandTo is not null).ToList();
            var single = raisedByHand.Count == 1 ? raisedByHand[0] : null;
            // The version numbers only, which always differ here, so that a long suffix doesn't widen the dialog: the line above
            // gives the full versions
            static string Number(PackageVersion version) => version.Version.ToString(version.Version.Revision > 0 ? 4 : 3);
            var fromRecord = single is not null ? string.Format(Tr._p("Button", "Upgrade from {0}"), Number(single.Dependency.Version!.MinVersion)) : Tr._p("Button", "Upgrade from the record");
            var fromReferences = single is not null ? string.Format(Tr._p("Button", "Upgrade from {0}"), Number(single.RaisedByHandTo!)) : Tr._p("Button", "Upgrade from the references");
            if (raisedByHand.Count > 0)
            {
                message.AppendLine(string.Format(Tr._p("Message", "**{0}** runs the steps that were skipped. **{1}** counts them as done by hand, and runs only the steps after the references."), fromRecord, fromReferences));
                // A project whose references are below this version is not loaded when skipped, as for any upgrade
                if (pendingUpgrades.All(x => x.RaisedByHandTo is { } references && references == x.PackageUpgrader.Attribute.UpdatedVersionRange!.MinVersion))
                    message.AppendLine(Tr._p("Message", "**Skip** opens the project as it is: its build warns about the skipped steps."));
                message.AppendLine();
            }
            if (pendingUpgrades.Any(x => x.Dependency.Version!.MinVersion > x.PackageUpgrader.Attribute.UpdatedVersionRange!.MinVersion))
            {
                message.AppendLine(Tr._p("Message", "This moves the project to an older version. It may not load correctly, and upgrades can run again when you go back to a newer version."));
                message.AppendLine();
            }
            message.AppendLine(Tr._p("Message", "Upgrading assets might break them. We also recommend committing or backing up your project first."));

            // A question closed without a button (0) upgrades nothing, as Skip
            const int upgradeButton = 1;
            const int fromReferencesButton = 3;
            DialogButtonInfo[] buttons = raisedByHand.Count > 0
                ?
                [
                    new DialogButtonInfo { Content = fromRecord + "\n" + Tr._p("Button", "(recommended)"), Result = upgradeButton, IsDefault = true },
                    new DialogButtonInfo { Content = fromReferences, Result = fromReferencesButton },
                    new DialogButtonInfo { Content = Tr._p("Button", "Skip"), Result = 2 },
                ]
                :
                [
                    new DialogButtonInfo { Content = Tr._p("Button", "Upgrade"), Result = upgradeButton },
                    new DialogButtonInfo { Content = Tr._p("Button", "Skip"), Result = 2 },
                ];
            var applyToAll = new DialogCheckBoxInfo { Content = Tr._p("Message", "Do this for every package in the solution"), IsChecked = false };
            var backup = new DialogCheckBoxInfo { Content = Tr._p("Message", "Back up each modified file to a timestamped folder under the solution"), IsChecked = loadParameters.BackupBeforeUpgrade, IsEnabled = !backupChoiceMade };
            // The callback runs on the loading thread, not on the UI thread: waiting for the dialog is safe
            var buttonResult = serviceProvider.Get<IDialogService>().CheckedMessageBoxAsync(message.ToString(), [applyToAll, backup], buttons).Result;

            loadParameters.BackupBeforeUpgrade = backup.IsChecked == true;
            backupChoiceMade = true;
            var all = applyToAll.IsChecked == true;
            return buttonResult switch
            {
                upgradeButton => all ? PackageUpgradeRequestedAnswer.UpgradeAll : PackageUpgradeRequestedAnswer.Upgrade,
                fromReferencesButton => all ? PackageUpgradeRequestedAnswer.UpgradeAllFromReferences : PackageUpgradeRequestedAnswer.UpgradeFromReferences,
                _ => all ? PackageUpgradeRequestedAnswer.DoNotUpgradeAny : PackageUpgradeRequestedAnswer.DoNotUpgrade,
            };
        };
        // The callbacks run on the loading thread, not on the UI thread: waiting for the dialog is safe
        loadParameters.PackageUpgradeFailed = reports =>
        {
            var message = new StringBuilder();
            message.AppendLine(Tr._p("Message", "The upgrade failed:"));
            foreach (var report in reports)
            {
                message.AppendLine();
                message.AppendLine($"**{report.ProjectFullPath.GetFileNameWithoutExtension()}**");
                message.AppendLine();
                message.AppendLine(UpgradeReportWriter.FormatStepsLeftList(report));
            }
            message.AppendLine();
            message.AppendLine(Tr._p("Message", "**Revert** puts back as it was every file the upgrade changed, in every project: fix the errors of the log, then open the project again to upgrade it. **Keep** leaves the files as the upgrade left them, and opens the project: retry the steps left, or do them by hand, as upgrade-report.md lists them."));
            var buttons = new[]
            {
                new DialogButtonInfo { Content = Tr._p("Button", "Revert"), Result = (int)PackageUpgradeFailedAnswer.Revert, IsDefault = true },
                new DialogButtonInfo { Content = Tr._p("Button", "Keep"), Result = (int)PackageUpgradeFailedAnswer.Keep },
            };
            return (PackageUpgradeFailedAnswer)serviceProvider.Get<IDialogService>().MessageBoxAsync(message.ToString(), buttons, MessageBoxImage.Warning).Result;
        };
        loadParameters.CodeStepsUnavailable = projects =>
        {
            var message = new StringBuilder();
            message.AppendLine(Tr._p("Message", "The code steps of the upgrade can't run:"));
            message.AppendLine();
            foreach (var (project, reason) in projects)
                message.AppendLine($"- **{project.GetFileNameWithoutExtension()}**: {reason.Reason}.");
            message.AppendLine();
            message.AppendLine(Tr._p("Message", "**Stop** leaves the projects as they are, and opens them: upgrade them again once the code steps can run. **Upgrade without migrating code** upgrades them now: then fix their code by hand, from the build errors and the places upgrade-report.md lists."));
            var buttons = new[]
            {
                new DialogButtonInfo { Content = Tr._p("Button", "Stop"), Result = (int)CodeStepsUnavailableAnswer.Stop, IsDefault = true },
                new DialogButtonInfo { Content = Tr._p("Button", "Upgrade without migrating code"), Result = (int)CodeStepsUnavailableAnswer.UpgradeWithoutCodeSteps },
            };
            return (CodeStepsUnavailableAnswer)serviceProvider.Get<IDialogService>().MessageBoxAsync(message.ToString(), buttons, MessageBoxImage.Warning).Result;
        };
        loadParameters.UnfinishedUpgradeFound = (package, steps, backup) =>
        {
            var message = new StringBuilder();
            message.AppendLine(string.Format(Tr._p("Message", "**{0}** can't be upgraded: its last upgrade is unfinished, with these steps left:"), package.Meta.Name));
            message.AppendLine();
            message.AppendLine(UpgradeReportWriter.FormatStepList(steps));
            message.AppendLine();
            var canRetry = steps.Any(x => x.CanRetry);
            message.AppendLine(canRetry
                ? Tr._p("Message", "**Retry** runs the project steps again, and upgrades once none is left. Code steps are done by hand, as upgrade-report.md lists them, then **Mark as finished**. **Not now** opens the project as it is.")
                : Tr._p("Message", "None of these steps runs again: do them by hand, as upgrade-report.md lists them, then **Mark as finished**. **Not now** opens the project as it is."));
            if (backup is not null)
            {
                message.AppendLine();
                message.AppendLine(UpgradeReportBannerViewModel.FormatRevertQuestion([backup]));
            }
            var buttons = new List<DialogButtonInfo>();
            if (canRetry)
                buttons.Add(new DialogButtonInfo { Content = Tr._p("Button", "Retry"), Result = (int)UnfinishedUpgradeAnswer.Retry });
            if (backup is not null)
                buttons.Add(new DialogButtonInfo { Content = Tr._p("Button", "Revert"), Result = (int)UnfinishedUpgradeAnswer.Revert });
            buttons.Add(new DialogButtonInfo { Content = Tr._p("Button", "Mark as finished"), Result = (int)UnfinishedUpgradeAnswer.MarkFinished });
            buttons.Add(new DialogButtonInfo { Content = Tr._p("Button", "Not now"), Result = (int)UnfinishedUpgradeAnswer.Leave, IsDefault = true });
            return (UnfinishedUpgradeAnswer)serviceProvider.Get<IDialogService>().MessageBoxAsync(message.ToString(), buttons, MessageBoxImage.Question).Result;
        };
        return loadParameters;
    }
}
