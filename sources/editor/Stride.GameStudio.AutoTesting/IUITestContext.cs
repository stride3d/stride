// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.GameStudio.AutoTesting;

/// <summary>
/// Wait/screenshot/exit primitives handed to the test fixture by the AutoTesting runner.
/// </summary>
public interface IUITestContext
{
    /// <summary>Opens the .sln pre-positioned on disk by the runner. No-op when no project test is configured.</summary>
    Task OpenProject();

    /// <summary>Returns when the editor's asset build queue is empty for two consecutive frames.</summary>
    Task WaitForAssetBuild();

    /// <summary>Returns when the shader compile queue is empty for two consecutive frames.</summary>
    Task WaitForShaders();

    /// <summary>Returns when the WPF dispatcher has drained to ApplicationIdle priority.</summary>
    Task WaitDispatcherIdle();

    /// <summary>Awaits N successive render frames.</summary>
    Task WaitFrames(int n = 1);

    /// <summary>
    /// Convenience: awaits asset build, shaders, thumbnails, dispatcher idle, one trailing frame, and rendering.
    /// Throws when the thumbnails stop building before the last one.
    /// </summary>
    Task WaitIdle();

    /// <summary>
    /// Returns when every active <c>EditorServiceGame</c> instance — the embedded scene/prefab/UI/sprite
    /// document games and the shared asset-preview game — has advanced its <c>DrawTime.FrameCount</c>
    /// by at least <paramref name="frames"/> since the call started, ensuring swap-chains have
    /// presented real content. No-op if no games are active. Times out after
    /// <paramref name="timeoutSeconds"/> with a log message — never throws.
    /// </summary>
    Task WaitForRendering(int frames = 20, double timeoutSeconds = 30);

    /// <summary>Captures the active main window to a PNG named <paramref name="name"/>.</summary>
    Task Screenshot(string name);

    /// <summary>
    /// Resizes a top-level window (looked up by class name) to a fixed <paramref name="width"/> ×
    /// <paramref name="height"/> and centers it on the primary screen. Used by fixtures to pin the
    /// main editor window to a deterministic capture size before <see cref="Screenshot"/>.
    /// </summary>
    Task SetWindowSize(string windowTypeName, int width, int height);

    /// <summary>
    /// Floats a single docked panel or document into its own window sized to <paramref name="width"/>
    /// × <paramref name="height"/>, captures it via WGC, then restores its original docked / auto-hide
    /// state. Lookup by <c>ContentId</c> for anchorable panels (e.g. "AssetView", "PropertyGrid",
    /// "SolutionExplorer", "BuildLog", "References") or by <c>Title</c> for asset-editor documents
    /// (e.g. "MainScene") which are added with empty ContentId and Title=asset.Url.
    /// <paramref name="threshold"/> replaces the comparator's default LPIPS threshold for this capture.
    /// Before the capture, the property grid rows of the members <paramref name="revealProperties"/> are expanded,
    /// and the panel scrolls to the last of them.
    /// </summary>
    Task CapturePanel(string idOrTitle, string name, int width = 1200, int height = 900, float? threshold = null, string[]? revealProperties = null);

    /// <summary>
    /// Imports a model file into the open project with the Model template, as "Add asset" from a file does.
    /// </summary>
    /// <remarks>
    /// The file is first copied to the resource folder of the package; files it references are not. The template opens
    /// <c>ModelAssetTemplateWindow</c>: close it with <see cref="CloseModalWithOk"/> while this task runs. Returns the id of
    /// the Model asset, or <see cref="Guid.Empty"/> on failure.
    /// </remarks>
    Task<Guid> ImportModelFile(string path);

    /// <summary>
    /// Sets a member of an asset through its Quantum node, as one undoable change, and waits until the preview has updated.
    /// </summary>
    /// <remarks>
    /// For the LOD levels of a Model asset, <paramref name="value"/> is a list of floats: it replaces all the entries with one
    /// entry for each Screen size. Returns false on failure.
    /// </remarks>
    Task<bool> SetAssetMember(Guid assetId, string memberName, object value, double timeoutSeconds = 60);

    /// <summary>
    /// Sets the LOD levels of a LOD model asset through its Quantum node, as one undoable change.
    /// </summary>
    /// <remarks>
    /// The entries of <paramref name="levels"/> replace all the levels: each gives the id of a model asset and its Screen size.
    /// It does not wait for the preview: set the levels while the preview shows another asset, then select the LOD model.
    /// Returns false on failure.
    /// </remarks>
    Task<bool> SetLodModelLevels(Guid lodModelId, IReadOnlyList<(Guid ModelId, float ScreenSize)> levels);

    /// <summary>
    /// Selects the level choice of the Model preview: 0 is Auto, n+1 is level n. Returns false on timeout.
    /// </summary>
    Task<bool> SetPreviewLevelOption(int option, double timeoutSeconds = 30);

    /// <summary>
    /// Waits until the Model preview reports <paramref name="drawnLevelText"/> as what it draws. Returns false on timeout.
    /// </summary>
    Task<bool> WaitForPreviewDrawnLevel(string drawnLevelText, double timeoutSeconds = 60);

    /// <summary>
    /// Polls the WPF Application.Windows set until a Window of class name
    /// <paramref name="windowTypeName"/> is visible and loaded, or <paramref name="timeoutSeconds"/>
    /// elapses. Returns true on success.
    /// </summary>
    Task<bool> WaitForWindow(string windowTypeName, double timeoutSeconds = 120);

    /// <summary>
    /// Polls until any one of <paramref name="windowTypeNames"/> is visible and loaded, returning the
    /// class name of the first to appear (or <c>null</c> on timeout). Use to fast-fail when an
    /// alternative outcome window (e.g. the modal project picker after a failed open) shows instead of
    /// the expected one, rather than waiting out a single-window timeout.
    /// </summary>
    Task<string?> WaitForAnyWindow(string[] windowTypeNames, double timeoutSeconds = 180);

    /// <summary>
    /// Selects a template in the ProjectSelectionWindow by template id and returns true if found.
    /// Retries until <paramref name="timeoutSeconds"/> while the template list is still loading.
    /// The dialog stays open; close it via <see cref="CloseModalWithOk"/>.
    /// </summary>
    Task<bool> SelectTemplate(Guid templateId, double timeoutSeconds = 30);

    /// <summary>
    /// Closes a modal dialog with <c>DialogResult.Ok</c> (equivalent to clicking OK / Create).
    /// Returns true if the window was found and closed.
    /// </summary>
    Task<bool> CloseModalWithOk(string windowTypeName);

    /// <summary>
    /// Equivalent of pressing F5 in GameStudio: builds the current project and launches the resulting
    /// .exe. Returns the launched process id (or -1 on failure).
    /// </summary>
    Task<int> RunProject();

    /// <summary>
    /// Polls the process by id until its <see cref="System.Diagnostics.Process.MainWindowHandle"/> is
    /// non-zero, then calls <c>Process.WaitForInputIdle</c>. Returns the HWND or <c>IntPtr.Zero</c> on
    /// timeout / process exit.
    /// </summary>
    Task<IntPtr> WaitForGameWindow(int pid, double timeoutSeconds = 60);

    /// <summary>
    /// Returns when WGC has delivered <paramref name="minFrames"/> frames AND
    /// <paramref name="postFirstFrameDelaySeconds"/> have elapsed since the first one (lets TAA-style
    /// post-effects converge). Default timeout absorbs cold shader-cache builds.
    /// </summary>
    Task WaitForGameFrames(IntPtr hwnd, int minFrames = 30, double postFirstFrameDelaySeconds = 2.0, double timeoutSeconds = 90);

    /// <summary>Captures a specific HWND (e.g. a game window from a child process) to a PNG.</summary>
    Task ScreenshotHwnd(IntPtr hwnd, string name);

    /// <summary>
    /// Sends <c>WM_CLOSE</c> to the game window and waits for the process to exit. Force-kills if
    /// the process doesn't exit within the timeout.
    /// </summary>
    Task CloseGameWindow(int pid, double timeoutSeconds = 30);

    /// <summary>
    /// Invokes the same <c>RunAssetTemplate</c> path the asset-templates dialog uses on OK. Pass
    /// <paramref name="templateName"/> to disambiguate when several templates share an Id (e.g.
    /// procedural-model variants). Returns the created asset's id, or <see cref="Guid.Empty"/> on
    /// failure.
    /// </summary>
    Task<Guid> AddAssetFromTemplate(Guid templateId, string templateName = null);

    /// <summary>
    /// Opens the asset whose <c>Url</c> equals — or ends with — <paramref name="assetUrl"/> in its
    /// registered editor (e.g. a script source file in the RoslynPad-backed script editor), so the
    /// document docks. Returns the asset's actual <c>Url</c> (pass it to <see cref="CapturePanel"/>,
    /// which matches a document by its title = Url), or <c>null</c> if no such asset was found.
    /// </summary>
    Task<string?> OpenAssetEditor(string assetUrl);

    /// <summary>
    /// Polls the code-editor document titled <paramref name="title"/> (an AvalonEdit-based editor
    /// opened via <see cref="OpenAssetEditor"/>) until its visible text renders in at least three
    /// distinct foreground colors — i.e. Roslyn classification has been computed and applied, which
    /// happens asynchronously after the document opens. Returns false on timeout (editor missing,
    /// still monochrome, or blank).
    /// </summary>
    Task<bool> WaitForSyntaxHighlighting(string title, double timeoutSeconds = 60);

    /// <summary>
    /// Registers a one-shot handler for the next <c>AssetPickerWindow</c>: selects the asset by
    /// <c>Name</c> and confirms. Pass <c>null</c> to cancel the picker.
    /// </summary>
    Task QueueAssetPickerResponse(string assetName, double timeoutSeconds = 30);

    /// <summary>
    /// Adds an entity to the open scene with a <c>ModelComponent</c> referencing
    /// <paramref name="modelAssetId"/>, at <paramref name="position"/>. Goes through
    /// <c>CreateEntityInRootCommand</c> with a custom <c>IEntityFactory</c>.
    /// </summary>
    Task<bool> AddEntityToScene(string entityName, Guid modelAssetId, System.Numerics.Vector3 position);

    /// <summary>
    /// Waits until the preview panel shows the initialized preview of the asset <paramref name="assetId"/>. Returns false on
    /// timeout.
    /// </summary>
    Task<bool> WaitForPreview(Guid assetId, double timeoutSeconds = 60);

    /// <summary>
    /// Waits until the preview of the asset <paramref name="assetId"/> is being built, or already shown when its build was
    /// too short to see. Returns false on timeout.
    /// </summary>
    Task<bool> WaitForPreviewBuilding(Guid assetId, double timeoutSeconds = 60);

    /// <summary>
    /// Selects the asset named <paramref name="assetName"/> in the asset view, as a click does. Returns its id, or
    /// <see cref="Guid.Empty"/> if no such asset was found.
    /// </summary>
    Task<Guid> SelectAsset(string assetName);

    /// <summary>
    /// Walks the loaded session's assets and returns how many objects failed to deserialize (were
    /// replaced with <c>IUnloadable</c> placeholders) — e.g. a script component whose type/assembly
    /// couldn't be resolved. Returns 0 when no project/session is loaded. Call after the project's
    /// assemblies/assets have built so a correct reference resolves and only a genuine break counts.
    /// </summary>
    Task<int> CountUnloadable();

    /// <summary>
    /// Returns the warnings and errors that the Asset errors panel shows (its count is in the panel's title), one line each,
    /// and writes them to the log.
    /// </summary>
    Task<IReadOnlyList<string>> GetAssetLogMessages();

    /// <summary>Sets the process exit code; the editor shuts down when the test returns.</summary>
    void Exit(int exitCode = 0);
}
