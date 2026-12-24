// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Collections.Generic;
using System.Linq;

using Stride.Core.Assets.Editor.Quantum.NodePresenters;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.ViewModels;
using Stride.Assets.Presentation.NodePresenters.Commands;
using Stride.Assets.Presentation.ViewModel.Commands;

namespace Stride.Assets.Presentation.ViewModel
{
    public class EntityReferenceViewModel : AddReferenceViewModel
    {
        internal const string OtherAssetMessage = "The entity is in another asset";

        /// <summary>
        /// Whether the entity is in the asset of the property, in each selected object: a reference can't cross assets, not even to a
        /// child scene of the same editor.
        /// </summary>
        internal static bool IsInAssetOf(EntityViewModel entity, NodeViewModel property)
        {
            return property.NodePresenters.All(x => x is IAssetNodePresenter node && node.Asset == entity.Asset);
        }

        public override bool CanAddChildren(IReadOnlyCollection<object> children, AddChildModifiers modifiers, out string message)
        {
            EntityViewModel entity = null;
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
                if (!IsInAssetOf(entity, TargetNode))
                {
                    message = OtherAssetMessage;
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
            var subEntity = (EntityViewModel)children.First();
            var command = TargetNode.GetCommand(SetEntityReferenceCommand.CommandName);
            command.Execute(subEntity);
        }
    }
}
