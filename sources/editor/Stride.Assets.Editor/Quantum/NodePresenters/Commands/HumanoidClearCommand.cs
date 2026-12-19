// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable

using Stride.Assets.Models;
using Stride.Assets.Models.Humanoid;
using Stride.Core.Presentation.Quantum.Presenters;
using Stride.Core.Quantum;

namespace Stride.Assets.Editor.Quantum.NodePresenters.Commands;

/// <summary>
/// Removes all the humanoid bones of a skeleton.
/// </summary>
/// <remarks>The nodes stay preserved: an animation may still use them.</remarks>
public sealed class HumanoidClearCommand : SyncNodePresenterCommandBase
{
    /// <summary>
    /// The name of this command.
    /// </summary>
    public const string CommandName = "HumanoidClear";

    /// <inheritdoc/>
    public override string Name => CommandName;

    /// <inheritdoc/>
    public override bool CanAttach(INodePresenter nodePresenter)
    {
        return typeof(IList<HumanoidBoneMapping>).IsAssignableFrom(nodePresenter.Type) && nodePresenter.Root.Value is SkeletonAsset;
    }

    /// <inheritdoc/>
    protected override void ExecuteSync(INodePresenter nodePresenter, object? parameter, object? preExecuteResult)
    {
        var mappings = (IList<HumanoidBoneMapping>)nodePresenter.Value;
        // From the last entry, so the index of each entry still to remove stays the same
        for (var i = mappings.Count - 1; i >= 0; --i)
            nodePresenter.RemoveItem(mappings[i], new NodeIndex(i));
    }
}
