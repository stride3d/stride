// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Editor.Quantum.NodePresenters.Commands;
using Stride.Assets.Presentation.ViewModels;
using Stride.Core.Extensions;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Presentation.Quantum.ViewModels;

namespace Stride.Assets.Editor.ViewModels;

/// <summary>
/// Sets a component property to the component of a dropped entity.
/// </summary>
/// <param name="contentReference">The reference of a property that can also hold an asset; it takes the drops that are not entities.</param>
internal sealed class ComponentReferenceViewModel(IAddReferenceViewModel? contentReference = null) : AddReferenceViewModel
{
    public override void SetTargetNode(NodeViewModel node)
    {
        base.SetTargetNode(node);
        contentReference?.SetTargetNode(node);
    }

    public override bool CanAddChildren(IReadOnlyCollection<object> children, AddChildModifiers modifiers, out string message)
    {
        if (contentReference is not null && !children.Any(x => x is EntityViewModel))
            return contentReference.CanAddChildren(children, modifiers, out message);

        EntityViewModel? entity = null;
        bool singleChild = true;
        foreach (var child in children)
        {
            if (!singleChild)
            {
                message = "Multiple entities selected";
                return false;
            }
            entity = child as EntityViewModel;
            if (entity == null)
            {
                message = "The selection is not an entity";
                return false;
            }

            if (!EntityReferenceViewModel.IsInAssetOf(entity, TargetNode))
            {
                message = EntityReferenceViewModel.OtherAssetMessage;
                return false;
            }

            bool isCompatible = entity.AssetSideEntity.Components.Any(TargetNode.Type.IsInstanceOfType);
            if (!isCompatible)
            {
                message = "The selected entity does not have the required component";
                return false;
            }

            singleChild = false;
        }
        if (entity == null)
        {
            message = "The selection is not an entity";
            return false;
        }
        message = $"Reference {entity.Name}";
        return true;
    }

    public override void AddChildren(IReadOnlyCollection<object> children, AddChildModifiers modifiers)
    {
        if (contentReference is not null && !children.Any(x => x is EntityViewModel))
        {
            contentReference.AddChildren(children, modifiers);
            return;
        }

        var subEntity = (EntityViewModel)children.First();
        var index = subEntity.Components.IndexOf(TargetNode.Type.IsInstanceOfType);
        if (index >= 0)
        {
            var command = TargetNode.GetCommand(SetComponentReferenceCommand.CommandName);
            command?.Execute(new SetComponentReferenceCommand.Parameter { Entity = subEntity, Index = index });
        }
    }
}
