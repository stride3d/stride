// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable

using System.Collections;
using System.Collections.Generic;
using Stride.Assets.Models;
using Stride.Assets.Presentation.ViewModels;
using Stride.Core;
using Stride.Core.Assets.Editor.Quantum.NodePresenters.Keys;
using Stride.Core.Assets.Presentation.Quantum.NodePresenters;

namespace Stride.Assets.Editor.Quantum.NodePresenters.Updaters;

internal sealed class ModelAssetNodeUpdater : AssetNodePresenterUpdaterBase
{
    protected override void UpdateNode(IAssetNodePresenter node)
    {
        // Models and prefab models have the same LOD level entries, a LOD model has one entry per level too
        var levelsName = node.Asset?.Asset switch
        {
            ModelAsset or PrefabModelAsset => nameof(ModelAsset.Lods),
            LodModelAsset => nameof(LodModelAsset.Levels),
            _ => null,
        };
        if (levelsName is not null && node.Parent?.Name == levelsName && !node.Index.IsEmpty)
        {
            var level = node.Index.Int;
            var isLast = level == ((ICollection)node.Parent.Value).Count - 1;
            // Only a LOD model knows that its last entry is the last level
            var cullSize = node.Asset?.Asset is LodModelAsset ? "Cull size" : "Cull size if last level";
            node.DisplayName = isLast ? $"Level {level} ({cullSize})" : $"Level {level}";
            // The entry of a Model is edited as its Screen size, the entry of a LOD model holds it next to the model
            var screenSize = node.Value is LodModelLevel ? node[nameof(LodModelLevel.ScreenSize)] : node;
            screenSize.AttachedProperties.Set(NumericData.MinimumKey, 0f);
            // The entry of a LOD model shows its model and Screen size only when expanded
            if (node.Value is LodModelLevel)
                node.AttachedProperties.Set(DisplayData.AutoExpandRuleKey, ExpandRule.Once);
        }

        if (node.Asset is not ModelViewModel)
            return;

        if (typeof(ModelMaterial).IsAssignableFrom(node.Type) && node.IsVisible)
        {
            var materialInstance = node[nameof(ModelMaterial.MaterialInstance)];
            node.IsVisible = false;
            var name = ((ModelMaterial)node.Value).Name;
            name = !string.IsNullOrWhiteSpace(name) ? name : $"Material {node.Index}";
            materialInstance.Order = node.Index.Int;
            materialInstance.ChangeParent(node.Parent);
            materialInstance.Rename($"Material {node.Index}");
            materialInstance.DisplayName = name;
        }
        if (typeof(List<ModelMaterial>).IsAssignableFrom(node.Type) && node.IsVisible)
        {
            node.AttachedProperties.Set(DisplayData.AutoExpandRuleKey, ExpandRule.Always);
        }

        // If there is a skeleton, hide ScaleImport and PivotPosition (they are overriden by skeleton values)
        if (typeof(ModelAsset).IsAssignableFrom(node.Type))
        {
            if (node[nameof(ModelAsset.Skeleton)]?.Value is not null)
            {
                node[nameof(ModelAsset.PivotPosition)].IsVisible = false;
                node[nameof(ModelAsset.ScaleImport)].IsVisible = false;
            }

            // Add dependency to reevaluate if value changes
            node.AddDependency(node[nameof(ModelAsset.Skeleton)], false);

            // Morph delta options only apply when morph targets are imported
            var importMorphTargets = node[nameof(ModelAsset.ImportMorphTargets)].Value is true;
            node[nameof(ModelAsset.MorphNormals)].IsReadOnly = !importMorphTargets;
            node[nameof(ModelAsset.MorphTangents)].IsReadOnly = !importMorphTargets;
            node.AddDependency(node[nameof(ModelAsset.ImportMorphTargets)], false);
        }
    }
}
