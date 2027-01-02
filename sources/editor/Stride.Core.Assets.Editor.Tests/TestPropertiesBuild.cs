// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Presentation.Quantum.Presenters;

namespace Stride.Core.Assets.Editor.Tests;

/// <summary>
/// The property grid builds its nodes on another thread, while the user can go on changing the selected objects.
/// </summary>
public sealed class TestPropertiesBuild
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AnUndoDuringTheBuildShowsTheUndoneObject()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Textures/Wood", "wood"));
        var asset = new TestListEditorAsset { FixedOrder = { "first" } };
        var lists = fixture.Package.CreateAsset(fixture.Package.AssetMountPoint, new AssetItem("Lists", asset), false, null);
        var undoRedo = fixture.Session.UndoRedoService!;
        using (undoRedo.CreateTransaction())
        {
            lists.PropertyGraph.RootNode[nameof(TestListEditorAsset.FixedOrder)].Target.Add("second");
        }
        using var updater = new PausingUpdater();
        fixture.Session.AssetViewProperties.RegisterNodePresenterUpdater(updater);

        var request = fixture.Session.AssetViewProperties.GenerateSelectionPropertiesAsync([lists]);
        await updater.Paused.WaitAsync(Timeout);
        undoRedo.Undo();
        updater.Resume();
        var graph = await request.WaitAsync(Timeout);

        Assert.Equal(["first"], asset.FixedOrder);
        Assert.NotNull(graph);
        Assert.Equal("first", Assert.Single(graph.RootNode.GetChild(nameof(TestListEditorAsset.FixedOrder))!.Children).NodeValue);
    }

    /// <summary>
    /// Pauses the first build while it enumerates the items of the list.
    /// </summary>
    private sealed class PausingUpdater : NodePresenterUpdaterBase, IDisposable
    {
        private readonly TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim resumed = new();

        public Task Paused => paused.Task;

        public void Resume() => resumed.Set();

        public void Dispose() => resumed.Dispose();

        public override void UpdateNode(INodePresenter node)
        {
            if (node.Name != nameof(TestListEditorAsset.FixedOrder))
                return;

            foreach (var _ in node.Children)
            {
                if (paused.TrySetResult())
                    resumed.Wait(Timeout);
            }
        }
    }
}
