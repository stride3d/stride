// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Yaml;
using Stride.Assets.Models.Humanoid;
using Stride.Rendering;
using System.Numerics;

namespace Stride.Assets.Models
{
    [DataContract("Skeleton")]
    [AssetDescription(FileExtension, AllowArchetype = false)]
    [AssetContentType(typeof(Skeleton))]
    [Display((int)AssetDisplayPriority.Models, "Skeleton", "A skeleton (node hierarchy)")]
    [AssetFormatVersion(StrideConfig.LogicalPackageName, CurrentVersion, "2.0.0.0")]
    [AssetUpgrader(StrideConfig.LogicalPackageName, "2.0.0.0", "2.1.0.0", typeof(ImporterNodeNamesUpgrader))]
    public class SkeletonAsset : Asset, IAssetWithSource
    {
        private const string CurrentVersion = "2.1.0.0";

        /// <summary>
        /// The default file extension used by the <see cref="SkeletonAsset"/>.
        /// </summary>
        public const string FileExtension = ".sdskel";

        /// <summary>
        /// Gets or sets the source file of this asset.
        /// </summary>
        /// <value>The source.</value>
        /// <userdoc>
        /// The source file of this asset.
        /// </userdoc>
        [DataMember(-50)]
        [DefaultValue(null)]
        [SourceFileMember(true)]
        public UFile Source { get; set; } = new UFile("");

        /// <summary>
        /// Gets or sets the pivot position, that will be used as center of object.
        /// </summary>
        [DataMember(10)]
        public Vector3 PivotPosition { get; set; }

        /// <summary>
        /// Gets or sets the scale import.
        /// </summary>
        /// <value>The scale import.</value>
        /// <userdoc>The scale applied when importing a model.</userdoc>
        [DataMember(15)]
        [DefaultValue(1.0f)]
        public float ScaleImport { get; set; } = 1.0f;

        /// <summary>
        /// List that stores if a node should be preserved
        /// </summary>
        /// <userdoc>
        /// The mesh nodes of the model.
        /// When checked, the nodes are kept in the runtime version of the model. 
        /// Otherwise, all the meshes of model are merged and the node information is lost.
        /// Nodes should be preserved in order to be animated or linked to entities.
        /// </userdoc>
        [DataMember(20)]
        [MemberCollection(ReadOnly = true)]
        [Display(Expand = ExpandRule.Once)]
        public List<NodeInformation> Nodes { get; } = new List<NodeInformation>();

        /// <summary>
        /// Gets the standard humanoid bones of this skeleton, each mapped to one of its <see cref="Nodes"/>.
        /// </summary>
        /// <remarks>An empty list means the skeleton is not humanoid.</remarks>
        /// <userdoc>The standard humanoid bones of this skeleton. Used to retarget animations made for another humanoid skeleton.</userdoc>
        [DataMember(30)]
        public List<HumanoidBoneMapping> HumanoidBones { get; } = new();

        [DataMemberIgnore]
        public override UFile MainSource => Source;

        /// <summary>
        /// Gets or sets if the mesh will be compacted (meshes will be merged).
        /// </summary>
        [DataMemberIgnore]
        public bool Compact
        {
            get
            {
                return Nodes.Any(x => !x.Preserve);
            }
        }

        /// <summary>
        /// Returns to list of nodes that are preserved (they cannot be merged with other ones).
        /// </summary>
        /// <userdoc>
        /// Checking nodes will garantee them to be available at runtime. Otherwise, it may be merged with their parents (for optimization purposes).
        /// </userdoc>
        [DataMemberIgnore]
        public List<KeyValuePair<string, bool>> NodesWithPreserveInfo
        {
            get
            {
                return Nodes.Select(x => new KeyValuePair<string, bool>(x.Name, x.Preserve)).ToList();
            }
        }

        /// <summary>
        /// Preserve the nodes.
        /// </summary>
        /// <param name="nodesToPreserve">List of nodes to preserve.</param>
        public void PreserveNodes(List<string> nodesToPreserve)
        {
            foreach (var nodeName in nodesToPreserve)
            {
                foreach (var node in Nodes)
                {
                    if (node.Name.Equals(nodeName))
                        node.Preserve = true;
                }
            }
        }

        /// <summary>
        /// No longer preserve any node.
        /// </summary>
        public void PreserveNoNode()
        {
            foreach (var node in Nodes)
                node.Preserve = false;
        }

        /// <summary>
        /// Preserve all the nodes.
        /// </summary>
        public void PreserveAllNodes()
        {
            foreach (var node in Nodes)
                node.Preserve = true;
        }

        /// <summary>
        /// Invert the preservation of the nodes.
        /// </summary>
        public void InvertPreservation()
        {
            foreach (var node in Nodes)
                node.Preserve = !node.Preserve;
        }

        /// <summary>
        /// Renames the nodes as the importer names them (<see cref="NodeNames.CleanNodeName"/>), here and in the humanoid bones:
        /// the FBX SDK importer kept spaces, which the build then reports as nodes missing on both sides.
        /// </summary>
        private class ImporterNodeNamesUpgrader : AssetUpgraderBase
        {
            protected override void UpgradeAsset(AssetMigrationContext context, PackageVersion currentVersion, PackageVersion targetVersion, dynamic asset, PackageLoadingAssetFile assetFile, OverrideUpgraderHint overrideHint)
            {
                if (asset.Nodes is not DynamicYamlMapping nodes)
                    return;

                var names = new List<(dynamic Node, string Name, string Cleaned)>();
                foreach (dynamic item in nodes)
                {
                    var name = (string)item.Value.Name;
                    if (name != null)
                        names.Add((item.Value, name, name.CleanNodeName()));
                }

                // Two nodes that clean to the same name are told apart by a suffix the importer adds: left for a reimport
                var renames = names.Where(x => x.Cleaned != x.Name && names.Count(y => y.Cleaned == x.Cleaned) == 1).ToDictionary(x => x.Name, x => x.Cleaned);
                foreach (var (node, name, _) in names)
                {
                    if (renames.TryGetValue(name, out var cleaned))
                        node.Name = cleaned;
                }

                if (asset.HumanoidBones is DynamicYamlMapping bones)
                {
                    foreach (dynamic item in bones)
                    {
                        if ((string)item.Value.NodeName is { } nodeName && renames.TryGetValue(nodeName, out var cleaned))
                            item.Value.NodeName = cleaned;
                    }
                }
            }
        }
    }
}
