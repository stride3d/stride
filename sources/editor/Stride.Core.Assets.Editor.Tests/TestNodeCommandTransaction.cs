// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Presentation.Quantum.ViewModels;
using Stride.Core.Presentation.Quantum.Presenters;

namespace Stride.Core.Assets.Editor.Tests;

/// <summary>
/// The undo transaction of a property grid command, which opens once the command got what it waits for (a picker, a dialog).
/// </summary>
public sealed class TestNodeCommandTransaction
{
    [Fact]
    public async Task AChangeThatStartsWhileAPickerIsOpenCanEndAfterTheCommand()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var asset = fixture.Session.AllAssets.Single(x => x.Url.EndsWith("Textures/Wood", StringComparison.Ordinal));
        var graph = await fixture.Session.AssetViewProperties.GenerateSelectionPropertiesAsync([asset]);
        var presenters = graph!.RootNode.GetChild(nameof(TestEditorAsset.Value))!.NodePresenters;
        var picked = new TaskCompletionSource<object?>();
        var command = new AssetNodePresenterCommandWrapper(fixture.Session.ServiceProvider, presenters, new PickValueCommand(picked.Task));

        // Another command opens a transaction while the picker is open, and ends it after this one
        var pick = command.Invoke(null);
        var change = fixture.Session.UndoRedoService!.CreateTransaction();
        picked.SetResult("oak");
        await pick;
        change.Dispose();

        Assert.Equal("oak", ((TestEditorAsset)asset.Asset).Value);
    }

    private sealed class PickValueCommand(Task<object?> picked) : SyncNodePresenterCommandBase
    {
        public override string Name => "PickValue";

        public override bool CanAttach(INodePresenter nodePresenter) => true;

        public override Task<object?> PreExecute(IReadOnlyCollection<INodePresenter> nodePresenters, object? parameter) => picked;

        protected override void ExecuteSync(INodePresenter nodePresenter, object? parameter, object? preExecuteResult) => nodePresenter.UpdateValue(preExecuteResult);
    }
}
