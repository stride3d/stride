// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.CodeAnalysis;
using Stride.Assets.Presentation.AssetEditors;
using Stride.Assets.Presentation.AssetEditors.ScriptEditor;
using Stride.Assets.Scripts;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.Core.Translation;
using RoslynWorkspace = Stride.Assets.Presentation.AssetEditors.ScriptEditor.RoslynWorkspace;

namespace Stride.Assets.Presentation.ViewModel
{
    /// <summary>
    /// Manages source code project and files, including change tracking, Roslyn workspace updates, etc...
    /// </summary>
    public class CodeViewModel : DispatcherViewModel, IDisposable
    {
        public LoggerResult Logger { get; } = new("Project");

        /// <summary>
        /// The editor minimum font size.
        /// </summary>
        public const int MinimumEditorFontSize = 8;

        /// <summary>
        /// The editor maximum font size.
        /// </summary>
        public const int MaximumEditorFontSize = 72;

        private readonly TaskCompletionSource<ProjectWatcher> projectWatcherCompletion = new();
        private readonly TaskCompletionSource<RoslynWorkspace> workspaceCompletion = new();
        private ProjectWatcher projectWatcher;
        private RoslynWorkspace roslynWorkspace;
        private int editorFontSize = ScriptEditorSettings.FontSize.GetValue(); // default size

        private readonly Brush keywordBrush;
        private readonly Brush typeBrush;

        public CodeViewModel(StrideAssetsViewModel strideAssetsViewModel)
            : base(strideAssetsViewModel.SafeArgument(nameof(strideAssetsViewModel)).ServiceProvider)
        {
            _ = InitializeAsync(strideAssetsViewModel);

            // Apply syntax highlighting for tooltips
            keywordBrush = new SolidColorBrush(ClassificationHighlightColorsDark.KeywordColor);
            typeBrush = new SolidColorBrush(ClassificationHighlightColorsDark.TypeColor);
            keywordBrush.Freeze();
            typeBrush.Freeze();

            // TODO: Update with latest RoslynPad
            //SymbolDisplayPartExtensions.StyleRunFromSymbolDisplayPartKind = StyleRunFromSymbolDisplayPartKind;
            //SymbolDisplayPartExtensions.StyleRunFromTextTag = StyleRunFromTextTag;
        }

        private async Task InitializeAsync(StrideAssetsViewModel strideAssetsViewModel)
        {
            try
            {
                var watcher = new ProjectWatcher(strideAssetsViewModel.Session, Logger);
                projectWatcher = watcher;
                await watcher.Initialize();
                var workspace = (await watcher.RoslynHost).Workspace;
                roslynWorkspace = workspace;

                // Add every project loaded in the solution (library packages, executable heads, any csproj
                // package) so scripts in any of them get a workspace project — required for diagnostics and
                // to avoid opening empty / freezing on delete when the project isn't in the workspace.
                foreach (var project in watcher.GetLoadedProjects())
                    workspace.AddOrUpdateProject(project);

                watcher.TrackedAssemblies.CollectionChanged += TrackedAssembliesCollectionChanged;

                _ = UpdateProjects(watcher, workspace, strideAssetsViewModel);

                projectWatcherCompletion.SetResult(watcher);
                workspaceCompletion.SetResult(workspace);
            }
            catch (Exception e)
            {
                // Surface the failure to consumers instead of leaving them awaiting forever.
                Logger.Error("Failed to initialize the script editor workspace", e);
                projectWatcherCompletion.TrySetException(e);
                workspaceCompletion.TrySetException(e);
            }
        }

        private void TrackedAssembliesCollectionChanged(object sender, Core.Collections.TrackingCollectionChangedEventArgs e)
        {
            if (roslynWorkspace == null)
                return;

            if (((ProjectWatcher.TrackedAssembly)e.Item).Project is { } project)
            {
                switch (e.Action)
                {
                    case NotifyCollectionChangedAction.Add:
                        roslynWorkspace.AddOrUpdateProject(project);
                        break;
                    case NotifyCollectionChangedAction.Remove:
                        roslynWorkspace.RemoveProject(project.Id);
                        break;
                }
            }
        }

        private async Task UpdateProjects(ProjectWatcher projectWatcher, RoslynWorkspace workspace, StrideAssetsViewModel strideAssetsViewModel)
        {
            var session = strideAssetsViewModel.Session;
            try
            {
                await foreach (var events in projectWatcher.SourceChange)
                {
                    // InvokeTask (not InvokeAsync) so the batch is actually awaited: no reentrancy, exceptions observed.
                    await Dispatcher.InvokeTask(async () =>
                    {
                        // A rename onto the file of a document replaces its text (a tool that saves through a temporary file).
                        // Found before the reconcile, which adds the documents of new files.
                        var textChanges = events.Where(x => x.ChangeType == AssemblyChangeType.Source
                            || (x.SourceChangeType == FileEventChangeType.Renamed && workspace.CurrentSolution.GetDocumentIdsWithFilePath(x.ChangedFile).Any()))
                            .ToList();

                        // Structural changes first: .csproj reloads and .cs add/remove/rename asset reconciliation.
                        foreach (var e in events.Where(x => x.ChangeType is AssemblyChangeType.Project or AssemblyChangeType.ProjectAssets))
                        {
                            if (e.Project == null)
                                continue;
                            try
                            {
                                await ReloadProject(session, e.Project, reloadWorkspace: e.ChangeType == AssemblyChangeType.Project);
                            }
                            catch (Exception ex)
                            {
                                Logger.Error($"Failed to reload project for '{e.ChangedFile}'", ex);
                            }
                        }

                        // Then document text reloads.
                        foreach (var e in textChanges)
                        {
                            try
                            {
                                var documentId = workspace.CurrentSolution.GetDocumentIdsWithFilePath(e.ChangedFile).FirstOrDefault();
                                if (documentId != null)
                                    await workspace.HostDocumentTextLoaderChanged(documentId, new FileTextLoader(e.ChangedFile, Encoding.UTF8));
                            }
                            catch (Exception ex)
                            {
                                Logger.Error($"Failed to reload document '{e.ChangedFile}'", ex);
                            }
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // The project watcher was disposed; stop listening for changes.
            }
        }

        /// <summary>
        /// Gets the project watcher which tracks source code changes on the disk; it is created asychronously.
        /// </summary>
        public Task<ProjectWatcher> ProjectWatcher => projectWatcherCompletion.Task;

        /// <summary>
        /// Gets the roslyn workspace; it is created asynchronously.
        /// </summary>
        public Task<RoslynWorkspace> Workspace => workspaceCompletion.Task;

        /// <summary>
        /// The editor current font size. It will be saved in the settings.
        /// </summary>
        public int EditorFontSize
        {
            get { return editorFontSize; }
            set
            {
                if (value < MinimumEditorFontSize || value > MaximumEditorFontSize) return;

                if (SetValue(ref editorFontSize, value))
                {
                    ScriptEditorSettings.FontSize.SetValue(editorFontSize);
                    ScriptEditorSettings.Save();
                }
            }
        }

        /// <inheritdoc/>
        public override void Destroy()
        {
            EnsureNotDestroyed(nameof(CodeViewModel));
            Cleanup();
            base.Destroy();
        }

        /// <summary>
        /// Reloads a project when a .csproj files changes on the hard drive.
        /// </summary>
        /// <remarks>
        /// In case of destructive changes (i.e. dirty files that disappeared), user confirmation will be asked to proceed.
        /// </remarks>
        private async Task ReloadProject(SessionViewModel session, Project project, bool reloadWorkspace = true)
        {
            var workspace = await Workspace;

            // Get assets and namespace from csproj
            // TODO: Use roslyn list of files? not sure we could have non .cs files easily though
            // However, if we load from file, it might not be in sync with Roslyn state
            string projectNamespace;
            var projectFiles = Package.FindAssetsInProject(project.FilePath, out projectNamespace);

            // Find associated ProjectViewModel
            var projectViewModel = session.LocalPackages.FirstOrDefault(y => y.Name == project.Name) as ProjectViewModel;
            if (projectViewModel == null)
                return;

            // List current assets
            var projectAssets = new List<AssetViewModel>();
            var isProjectDirty = GetAssets(projectViewModel.Code, projectAssets);

            // Project is dirty, ask user if he really wants to auto-reload
            if (isProjectDirty)
            {
                var dialogResult = projectViewModel.Session.Dialogs.BlockingMessageBox(
                    string.Format(
                        Tr._p("Message", "Game Studio can't auto-reload the project file {0} because you have local changes such as new or deleted scripts.\r\n\r\nClick OK to keep reloading or Cancel to keep the current version."),
                        Path.GetFileName(project.FilePath)), MessageBoxButton.OKCancel);
                if (dialogResult == MessageBoxResult.Cancel)
                    return;
            }

            // Remove deleted assets (and ask user if he really wants to proceed in case some of them were dirty?)
            bool continueReload = await DeleteRemovedProjectAssets(projectViewModel, projectAssets, project, projectFiles);
            if (!continueReload)
                return;

            // Update Roslyn project (only when the .csproj itself changed; for .cs add/remove the
            // asset view models add/remove their own documents, so no full workspace rebuild is needed).
            if (reloadWorkspace)
                workspace.AddOrUpdateProject(project);

            // Add new assets
            AddNewProjectAssets(projectViewModel, projectAssets, project, projectFiles);

            // Mark project as non dirty
            // TODO: Does that work properly with Undo/Redo?
            UpdateDirtiness(projectViewModel.Code, false);
        }

        /// <summary>
        /// // Handle Script asset deletion (from Visual Studio/HDD external changes to Game Studio).
        /// </summary>
        /// <returns>False if user refused to continue (in case deleted assets were dirty).</returns>
        private static async Task<bool> DeleteRemovedProjectAssets(ProjectViewModel projectViewModel, List<AssetViewModel> projectAssets, Project project, List<(UFile FilePath, UFile Link)> projectFiles)
        {
            // List IProjectAsset
            var currentProjectAssets = projectAssets.Where(x => x.AssetItem.Asset is IProjectAsset);

            var assetsToDelete = new List<AssetViewModel>();
            foreach (var asset in currentProjectAssets)
            {
                // Note: if file doesn't exist on HDD anymore (i.e. automatic csproj tracking for *.cs), no need to delete it anymore
                bool isDeleted = !projectFiles.Any(x => x.FilePath == asset.AssetItem.FullPath);
                if (isDeleted)
                {
                    assetsToDelete.Add(asset);
                }
            }

            var dirtyAssetsToDelete = assetsToDelete.Where(x => x.AssetItem.IsDirty).ToList();
            if (dirtyAssetsToDelete.Count > 0)
            {
                // Check if user is OK with deleting those dirty assets?
                var dialogResult = projectViewModel.Session.Dialogs.BlockingMessageBox(
                    string.Format(
                        Tr._p("Message", "The following source files in the {0} project have been deleted externally, but have unsaved changes in Game Studio. Do you want to delete these files?\r\n\r\n{1}"),
                       Path.GetFileName(project.FilePath), string.Join("\r\n", dirtyAssetsToDelete.Select(x => x.AssetItem.FullPath.ToOSPath()))),
                    MessageBoxButton.OKCancel);
                if (dialogResult == MessageBoxResult.Cancel)
                    return false;
            }

            // delete this asset
            if (assetsToDelete.Count > 0)
            {
                // TODO: this action (it should occur only during assembly releoad) will be undoable (undoing reload restores deleted script)
                if (!await projectViewModel.Session.ActiveAssetView.DeleteContent(assetsToDelete, true, deletedOutside: true))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Brings back the asset of a file that was deleted outside Game Studio and came back before a save. The asset
        /// follows the disk, so this is not a step of the undo stack.
        /// </summary>
        private static void RestoreDeletedOutside(ProjectViewModel projectViewModel, AssetViewModel asset)
        {
            asset.RestoreProjectAsset(projectViewModel.GetOrCreateProjectDirectory(projectViewModel.GetDisplayDirectory(asset.AssetItem.Location), false));
        }

        /// <summary>
        /// Reads the text of a source code asset from its file again.
        /// </summary>
        private void ReloadText(AssetViewModel asset, string filePath)
        {
            string text;
            try
            {
                using var stream = new FileStream(new UFile(filePath).ToOSPath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Warning($"Could not read the file '{filePath}'");
                return;
            }

            var sourceCode = (SourceCodeAsset)asset.Asset;
            if (sourceCode.Text != text)
                sourceCode.Text = text;
        }

        /// <summary>
        /// Handles project asset addition (from Visual Studio/HDD external changes to Game Studio).
        /// </summary>
        private void AddNewProjectAssets(ProjectViewModel projectViewModel, List<AssetViewModel> projectAssets, Project project, List<(UFile FilePath, UFile Link)> projectFiles)
        {
            // Nothing to add?
            if (projectFiles.Count == 0)
                return;

            var scriptAssets = projectAssets.Where(x => x.AssetItem.Asset is IProjectAsset).Select(x => x.AssetItem);

            var documentsToIgnore = (from scriptAsset in scriptAssets
                                     from document in projectFiles
                                     let ufileDoc = document.FilePath
                                     where ufileDoc == scriptAsset.FullPath
                                     select document).ToList();

            //remove what we have already
            var documentsCopy = new List<(UFile FilePath, UFile Link)>(projectFiles);
            foreach (var document in documentsToIgnore)
            {
                documentsCopy.Remove(document);
            }

            //add what we are missing
            if (documentsCopy.Count > 0)
            {
                var newScriptAssets = new List<AssetViewModel>();
                foreach (var document in documentsCopy)
                {
                    var docFile = new UFile(document.FilePath);

                    if (projectViewModel.DeletedAssetsSinceLastSave.FirstOrDefault(x => x.IsDeletedOutside && x.AssetItem.FullPath == docFile) is { } deletedOutside)
                    {
                        RestoreDeletedOutside(projectViewModel, deletedOutside);
                        ReloadText(deletedOutside, docFile.FullPath);
                        continue;
                    }

                    AssetItem assetItem;
                    if (string.Equals(docFile.GetFileExtension(), ScriptSourceFileAsset.Extension, StringComparison.OrdinalIgnoreCase))
                    {
                        var assetName = docFile.MakeRelative(projectViewModel.Package.RootDirectory).GetDirectoryAndFileNameWithoutExtension();

                        var asset = new ScriptSourceFileAsset();
                        assetItem = new AssetItem(assetName, asset)
                        {
                            IsDirty = true, //todo review / this is actually very important in the case of renaming, to propagate the change from VS to Game Studio, if we set it false here, during renaming the renamed asset won't be removed
                            SourceFolder = projectViewModel.Package.RootDirectory,
                        };
                    }
                    else
                    {
                        // A shader or a visual script: the same asset as when the project opens, and its file already holds its content
                        assetItem = projectViewModel.Package.LoadProjectAsset(Logger, docFile, document.Link, new UFile(project.FilePath).GetFullDirectory());
                        if (assetItem == null)
                            continue;
                    }

                    var directory = projectViewModel.GetOrCreateProjectDirectory(projectViewModel.GetDisplayDirectory(assetItem.Location), false);
                    var newScriptAsset = projectViewModel.CreateAsset(directory, assetItem, false, null);
                    newScriptAssets.Add(newScriptAsset);
                }

                // We're out of any transaction in this context so we have to manually notify that new assets were created.
                projectViewModel.Session.NotifyAssetPropertiesChanged(newScriptAssets);
            }
        }

        /// <summary>
        /// Enumerate assets.
        /// </summary>
        /// <param name="dir"></param>
        /// <param name="list"></param>
        /// <returns>Returns true if any of the (sub)directories is dirty.</returns>
        private static bool GetAssets(DirectoryBaseViewModel dir, List<AssetViewModel> list)
        {
            bool dirDirty = dir.IsDirty;

            foreach (var directory in dir.SubDirectories)
            {
                dirDirty |= GetAssets(directory, list);
            }

            //is dirty check is necessary to avoid unsaved scripts to be deleted
            list.AddRange(dir.Assets.Where(x => x.Asset is IProjectAsset));

            return dirDirty;
        }

        private void UpdateDirtiness(DirectoryBaseViewModel dir, bool isDirty)
        {
            if (dir.IsDirty)
                ((IDirtiable)dir).UpdateDirtiness(isDirty);

            foreach (var subdir in dir.SubDirectories)
            {
                UpdateDirtiness(subdir, isDirty);
            }
        }

        /// <inheritdoc/>
        void IDisposable.Dispose()
        {
            Cleanup();
        }

        private void Cleanup()
        {
            if (projectWatcher != null)
            {
                projectWatcher.TrackedAssemblies.CollectionChanged -= TrackedAssembliesCollectionChanged;
                // Cancels BatchChanges (ends the UpdateProjects loop) and disposes the directory watcher / dataflow links.
                projectWatcher.Dispose();
                projectWatcher = null;
            }
        }

        private void StyleRunFromSymbolDisplayPartKind(SymbolDisplayPartKind partKind, Run run)
        {
            switch (partKind)
            {
                case SymbolDisplayPartKind.Keyword:
                    run.Foreground = keywordBrush;
                    return;
                case SymbolDisplayPartKind.StructName:
                case SymbolDisplayPartKind.EnumName:
                case SymbolDisplayPartKind.TypeParameterName:
                case SymbolDisplayPartKind.ClassName:
                case SymbolDisplayPartKind.DelegateName:
                case SymbolDisplayPartKind.InterfaceName:
                    run.Foreground = typeBrush;
                    return;
            }
        }

        private void StyleRunFromTextTag(string textTag, Run run)
        {
            switch (textTag)
            {
                case TextTags.Keyword:
                    run.Foreground = keywordBrush;
                    break;
                case TextTags.Struct:
                case TextTags.Enum:
                case TextTags.TypeParameter:
                case TextTags.Class:
                case TextTags.Delegate:
                case TextTags.Interface:
                    run.Foreground = typeBrush;
                    break;
            }
        }
    }
}
