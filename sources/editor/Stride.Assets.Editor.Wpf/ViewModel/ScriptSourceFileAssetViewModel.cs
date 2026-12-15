// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Utils;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynPad.Editor;
using Stride.Assets.Presentation.AssetEditors.ScriptEditor;
using Stride.Assets.Scripts;
using Stride.Core.Annotations;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Annotations;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.TextAccessors;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.Windows;
using Stride.Core.Translation;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Assets.Presentation.Annotations;
using TextDocument = ICSharpCode.AvalonEdit.Document.TextDocument;

namespace Stride.Assets.Presentation.ViewModel
{
    [AssetViewModel<ScriptSourceFileAsset>]
    public class ScriptSourceFileAssetViewModel : CodeAssetViewModel<ScriptSourceFileAsset>
    {
        private Rope<char> mirroredText;
        private RoslynWorkspace workspace;
        private bool textReloading;
        private bool existsOnDisk;
        private bool hasExternalChanges;
        // The text that the last save wrote to the file
        private string savedText;
        private CancellationTokenSource cancellationToken = new CancellationTokenSource();

        public ScriptSourceFileAssetViewModel(AssetViewModelConstructionParameters parameters) : base(parameters)
        {
        }

        /// <summary>
        /// The document id. It is built asynchronously when Roslyn workspace is ready.
        /// </summary>
        /// <remarks>
        /// Meant to be used from code, not WPF binding.
        /// </remarks>
        public Task<DocumentId> DocumentId { get; private set; }

        public AvalonEditTextContainer TextContainer { get; private set; }

        public TextDocument TextDocument => TextContainer.Document;

        protected override void Initialize(ILogger log)
        {
            base.Initialize(log);

            // Duplicate the text so it is more easily accessible from a different thread
            mirroredText = new Rope<char>(Asset.TextAccessor.Get());

            // Text document and container needs to be owned by the UI thread
            TextContainer = Dispatcher.Invoke(() =>
            {
                // Load initial text from asset and create a text document
                var textDocument = new TextDocument(Asset.TextAccessor.Get());
                textDocument.UndoStack.PropertyChanged += UndoStackOnPropertyChanged;

                // Replace the text accessor with one using custom save logic
                Asset.TextAccessor = new ScriptTextAccessor(this, Asset.TextAccessor);

                textDocument.Changed += TextDocumentOnChanged;

                return new AvalonEditTextContainer(textDocument);
            });

            // Track document
            TrackDocument();
        }

        private void TextDocumentOnChanged(object sender, DocumentChangeEventArgs documentChangeEventArgs)
        {
            lock (mirroredText)
            {
                mirroredText.RemoveRange(documentChangeEventArgs.Offset, documentChangeEventArgs.RemovalLength);
                mirroredText.InsertRange(documentChangeEventArgs.Offset, documentChangeEventArgs.InsertedText.Text);
            }
        }

        /// <inheritdoc/>
        public override void Destroy()
        {
            if (DocumentId != null)
                UntrackDocument();

            DocumentId = null;

            // Dispose of text container
            TextContainer.Dispose();

            // Restore text accessor on the asset
            if (Asset.TextAccessor is ScriptTextAccessor)
                Asset.TextAccessor = null;

            base.Destroy();
        }

        protected override void UpdateIsDeletedStatus()
        {
            base.UpdateIsDeletedStatus();

            if (IsDeleted)
            {
                var documentIdToRemove = DocumentId?.Result;
                if (documentIdToRemove != null)
                {
                    UntrackDocument();
                    workspace.RemoveDocument(documentIdToRemove);
                }
            }
            else
            {
                if (!Initializing && DocumentId == null)
                {
                    // This will create document if necessary
                    TrackDocument();
                }
            }
        }

        protected override async Task<Action> PrepareUpdateFromSource(Logger logger)
        {
            await DocumentId;

            var document = workspace.GetDocument(DocumentId?.Result);
            if (document == null)
                return null;

            object reloadState = null;
            if (!AllowReload(document, ref reloadState))
                return null;

            // The loader the workspace would take, read here: the workspace gets the text in the change
            var file = await new FileTextLoader(document.FilePath, null).LoadTextAndVersionAsync(new LoadTextOptions(SourceHashAlgorithm.Sha256), CancellationToken.None);

            return () =>
            {
                // Reset file
                workspace.UpdateDocument(DocumentId.Result, TextLoader.From(file));

                // Set new text
                TextDocument.Text = file.Text.ToString();

                // Update dirty state
                hasExternalChanges = false;
                existsOnDisk = File.Exists(FullPath);

                // Tris will trigger UpdateDirtiness
                TextDocument.UndoStack.MarkAsOriginalFile();
            };
        }

        private async Task ReloadFromSource()
        {
            var update = await PrepareUpdateFromSource(new LoggerResult());
            update?.Invoke();
        }

        protected override void UpdateDirtiness(bool value)
        {
            // Completely ignore dirty state that is given and use IsTextDocumentDirty instead
            //  if we don't the file will still be marked dirty after saving it from the text editor, 
            //  since it doesn't update the action stack save point when saving only a single asset
            UpdateDirtiness();
        }

        /// <summary>
        /// Updates the dirtyness based on the value of <see cref="IsTextDocumentDirty"/>
        /// </summary>
        protected void UpdateDirtiness()
        {
            base.UpdateDirtiness(IsTextDocumentDirty());
        }

        protected override void OnPropertyChanged(params string[] propertyNames)
        {
            base.OnPropertyChanged(propertyNames);

            if (propertyNames.Contains(nameof(Url)))
            {
                OnFileMoved();
            }
        }

        protected override void OnSessionSaved()
        {
            base.OnSessionSaved();
            OnFileSaved();
        }

        internal void OnFileMoved()
        {
            Dispatcher.Invoke(() =>
            {
                // Update source file location with latest FullPath (in case it changed)
                workspace.UpdateFilePath(DocumentId?.Result, FullPath.ToOSPath());

                // TODO: This doesn't take into account the case where you move and then undo,
                //  to fix this case the file would need to check for modifications after it has been moved
                hasExternalChanges = true;
                UpdateDirtiness();
            });
        }

        /// <summary>
        /// Should be called when the contents of the file on disk are synchronized with it's contents currently in memory
        /// </summary>
        private void OnFileSaved()
        {
            TextDocument?.UndoStack.MarkAsOriginalFile();

            existsOnDisk = true;
            hasExternalChanges = false;
            UpdateDirtiness();
        }

        private void UndoStackOnPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!IsDestroyed && !textReloading && e.PropertyName == nameof(UndoStack.IsOriginalFile))
            {
                UpdateDirtiness();
            }
        }

        private bool IsTextDocumentDirty()
        {
            // Force dirty state when the file does not exist on disk
            if (!existsOnDisk)
                return true;

            if (hasExternalChanges)
                return true;

            return !TextDocument.UndoStack.IsOriginalFile;
        }

        private void TrackDocument()
        {
            // Make sure the path is correct
            AssetItem.UpdateSourceFolders();

            // Capture full path before going in a Task (might be renamed in between)
            var fullPath = AssetItem.FullPath.ToOSPath();

            DocumentId = Task.Run(async () =>
            {
                // Find DocumentId
                var strideAssets = await StrideAssetsViewModel.InstanceTask;
                workspace = await strideAssets.Code.Workspace;

                AssetItem.UpdateSourceFolders();
                var sourceProject = ((SolutionProject)AssetItem.Package.Container).FullPath.ToOSPath();
                if (sourceProject == null)
                    throw new InvalidOperationException($"Could not find project associated to asset [{AssetItem}]");

                // Wait for project to be loaded, but bounded: a project that never appears (e.g. one that
                // isn't in the workspace) must not spin forever and freeze callers that block on DocumentId.
                Project project = null;
                for (var retries = 0; retries < 500; retries++)
                {
                    cancellationToken.Token.ThrowIfCancellationRequested();

                    // Wait for project to be available (case-insensitive: MSBuild and SolutionProject paths may differ in casing)
                    project = workspace.CurrentSolution.Projects.FirstOrDefault(x => string.Equals(x.FilePath, sourceProject, StringComparison.OrdinalIgnoreCase));
                    if (project != null)
                        break;
                    await Task.Delay(10);
                }

                if (project == null)
                {
                    // Couldn't locate the project; leave the asset untracked rather than hang.
                    return null;
                }

                // If possible, we use AbsoluteSourceLocation which is the path from where it was loaded (in case it moved afterwise)
                var foundDocumentId = workspace.CurrentSolution.GetDocumentIdsWithFilePath(fullPath).FirstOrDefault();
                if (foundDocumentId == null)
                {
                    // New asset, let's create it in the workspace
                    // TODO: Differentiate document (newly created should be added in the project by the asset creation code) and additional documents (not in project)?
                    // When opening document, loads it from the asset
                    foundDocumentId = workspace.AddDocument(project.Id, fullPath, loader: new ScriptTextLoader(this));
                }

                // Register to notifications in case of reloading or text updated
                workspace.TrackDocument(foundDocumentId, AllowReload, TextUpdated, ExternalChangesDetected);

                // This is to make sure that the file will stay dirty until saved after just creating it (since it will only be stored in memory)
                existsOnDisk = File.Exists(FullPath);

                // Check if the file changed from the file on the disk
                if (existsOnDisk)
                {
                    try
                    {
                        var diskContent = File.ReadAllText(FullPath);
                        if (diskContent != Asset.Text)
                        {
                            // Prompt for reload from source file
                            Dispatcher.Invoke(ReloadFromSource);
                        }
                    }
                    catch (Exception)
                    {
                        // In this case the file either does not exist anymore or can somehow not be read, just mark file as dirty and continue as usual
                        hasExternalChanges = true;
                    }
                }

                UpdateDirtiness();

                return foundDocumentId;
            });
        }

        private void UntrackDocument()
        {
            if (DocumentId == null)
                return;

            DocumentId.ContinueWith(documentId => workspace.UntrackDocument(documentId.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
            DocumentId = null;
        }

        #region Workspace events

        internal class ReloadState
        {
            public bool? AutoReloadDirty;
        }

        private bool AllowReload(Document newDocument, ref object state)
        {
            // Allow non-dirty files to reload automatically
            if (!IsDirty)
                return true;

            // Don't reload removed files
            if (!File.Exists(FullPath))
                return false;

            // The session writes the file before it marks the script saved: its own write is not a change of another program
            if (TryReadFile() is { } fileText)
            {
                string editorText;
                lock (mirroredText)
                    editorText = mirroredText.ToString();

                // The reload changes no text, and marks the script saved
                if (fileText == editorText)
                    return true;

                // The file holds what the last save wrote, and the editor has edits made since
                if (fileText == savedText)
                    return false;
            }

            var reloadState = state as ReloadState;
            if (reloadState == null)
                state = reloadState = new ReloadState();

            var reloadMode = reloadState.AutoReloadDirty;

            var reloadAllowed = true;

            // User pressed YesToAll or NoToAll before
            // Let's return same value
            if (reloadMode.HasValue)
                reloadAllowed = reloadMode.Value;
            else
            {
                // Ask user
                var buttons = DialogHelper.CreateButtons(new[]
                {
                    "Yes", "Yes to all", "No", "No to all"
                });
                var message = string.Format(
                            Tr._p("Message", "{0}\r\n\r\nThis file has been changed externally and has unsaved changes inside the editor.\r\nDo you want to reload it and lose your changes?"),
                            newDocument.FilePath);
                var dialogResult = ServiceProvider.Get<IDialogService2>().BlockingMessageBox(message, buttons, MessageBoxImage.Question);

                switch (dialogResult)
                {
                    case 1:
                        reloadAllowed = true;
                        break;

                    case 2:
                        reloadState.AutoReloadDirty = reloadAllowed = true;
                        break;

                    case 3:
                        reloadAllowed = false;
                        break;

                    case 0:
                    case 4:
                        reloadState.AutoReloadDirty = reloadAllowed = false;
                        break;
                }
            }

            // Mark the document as dirty since we didn't update to external changed
            if (!reloadAllowed)
            {
                hasExternalChanges = true;
                UpdateDirtiness();
            }

            return reloadAllowed;
        }

        private string TryReadFile()
        {
            try
            {
                using var stream = new FileStream(FullPath.ToOSPath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        // The text was updated
        private void TextUpdated(SourceText newSourceText, bool external)
        {
            Dispatcher.Invoke(() =>
            {
                textReloading = true;
                // If text didn't change, ignore (that's probably because we are the one who saved the new version of the file, or it's a "touch")
                if (TextContainer.CurrentText != newSourceText && !TextContainer.CurrentText.ContentEquals(newSourceText))
                {
                    TextContainer.UpdateText(newSourceText);
                }

                // On external changes, reset the file to a non-dirty state
                if (external)
                {
                    TextDocument.UndoStack.MarkAsOriginalFile();
                    hasExternalChanges = false;
                }

                textReloading = false;

                UpdateDirtiness();
            });

        }

        private void ExternalChangesDetected()
        {
            existsOnDisk = File.Exists(FullPath);
            UpdateDirtiness();
        }

        #endregion

        /// <summary>
        /// A Roslyn <see cref="TextLoader"/> that uses the text container on the view model
        /// </summary>
        private class ScriptTextLoader : TextLoader
        {
            private readonly ScriptSourceFileAssetViewModel script;

            public ScriptTextLoader(ScriptSourceFileAssetViewModel script)
            {
                this.script = script;
            }

            public override Task<TextAndVersion> LoadTextAndVersionAsync(Workspace workspace, DocumentId documentId, CancellationToken cancellationToken)
            {
                lock (script.mirroredText)
                {
                    var sourceText = SourceText.From(script.mirroredText.ToString());
                    return Task.FromResult(TextAndVersion.Create(sourceText, VersionStamp.Create()));
                }
            }
        }

        /// <summary>
        /// Class that uses the script's content through <see cref="TextDocument"/>
        /// </summary>
        private class ScriptTextAccessor : ITextAccessor
        {
            private readonly ScriptSourceFileAssetViewModel asset;
            // The accessor this one replaces: it writes the text in the encoding of the file.
            private readonly ITextAccessor fileAccessor;

            public ScriptTextAccessor(ScriptSourceFileAssetViewModel asset, ITextAccessor fileAccessor)
            {
                this.asset = asset;
                this.fileAccessor = fileAccessor;
            }

            [NotNull]
            public string Get()
            {
                // Retrieve text from the editor thread
                lock (asset.mirroredText)
                {
                    return asset.mirroredText.ToString();
                }
            }

            public void Set([NotNull] string value)
            {
                if (value == null) throw new ArgumentNullException(nameof(value));

                // Set text on the editor thread
                if (asset.Dispatcher.CheckAccess())
                    asset.TextDocument.Text = value;
                else
                    asset.Dispatcher.InvokeAsync(() => asset.TextDocument.Text = value).Wait();
            }

            public async Task Save(Stream stream)
            {
                await asset.Session.Dispatcher.InvokeTask(async () =>
                {
                    var text = Get();
                    fileAccessor.Set(text);
                    await fileAccessor.Save(stream);
                    asset.savedText = text;
                });
            }

            [NotNull]
            public ISerializableTextAccessor GetSerializableVersion()
            {
                return new StringTextAccessor { Text = Get() };
            }
        }
    }
}
