// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Assets.Entities.ComponentChecks;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Engine;

namespace Stride.Assets.Entities
{
    public abstract class EntityHierarchyCompilerBase<T> : AssetCompilerBase where T : EntityHierarchyAssetBase
    {
        public override IEnumerable<Type> GetRuntimeTypes(AssetItem assetItem)
        {
            yield return typeof(Entity);
        }

        protected override void Prepare(AssetCompilerContext context, AssetItem assetItem, string targetUrlInStorage, AssetCompilerResult result)
        {
            var asset = (T)assetItem.Asset;
            foreach (var rootEntity in asset.Hierarchy.RootParts)
            {
                if (rootEntity is null)
                    result.Error($"[{targetUrlInStorage}] lists a root entity that it does not contain. Its file might be damaged.");
                else if (rootEntity.Transform is null)
                    result.Error($"The root entity [{targetUrlInStorage}:{rootEntity.Name}] has no TransformComponent.");
            }

            foreach (var entityData in asset.Hierarchy.Parts.Values)
            {
                foreach (var component in entityData.Entity.Components)
                {
                    foreach(var check in componentChecks)
                    {
                        if (check.AppliesTo(component.GetType()))
                            check.Check(component, entityData.Entity, assetItem, targetUrlInStorage, result);
                    }
                }
            }

            result.BuildSteps = new AssetBuildStep(assetItem);
            result.BuildSteps.Add(Create(targetUrlInStorage, asset, assetItem.Package));
        }

        private static List<IEntityComponentCheck> componentChecks = new List<IEntityComponentCheck>
        {
            // TODO: How to make this code pluggable?
            new ModelComponentCheck(),
            new ModelNodeLinkComponentCheck(),
            new RequiredMembersCheck(),
        };

        protected abstract AssetCommand<T> Create(string url, T assetParameters, Package package);
    }
}
