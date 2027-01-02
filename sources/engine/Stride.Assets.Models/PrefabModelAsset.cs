// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Collections.Generic;
using Stride.Core.Assets;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Engine;
using Stride.Rendering;

namespace Stride.Assets.Models
{
    /// <summary>
    /// A model asset that is generated from a prefab, combining and merging meshes by materials and layout.
    /// </summary>
    [DataContract("PrefabModelAsset")]
    [AssetDescription(FileExtension)]
    [AssetContentType(typeof(Model))]
    [Display((int)AssetDisplayPriority.Models + 60, "Prefab model")]
    [AssetFormatVersion(StrideConfig.LogicalPackageName, CurrentVersion, "2.0.0.0")]
    public sealed class PrefabModelAsset : Asset, IModelAsset
    {
        private const string CurrentVersion = "2.0.0.0";

        /// <summary>
        /// The default file extension used by the <see cref="ProceduralModelAsset"/>.
        /// </summary>
        public const string FileExtension = ".sdprefabmodel";

        /// <inheritdoc/>
        [DataMemberIgnore] // materials are not exposed in prefab models
        public List<ModelMaterial> Materials { get; } = new List<ModelMaterial>();

        [DataMember]
        public Prefab Prefab { get; set; }

        /// <summary>
        /// Gets the settings of the LOD levels (<see cref="Model.Lods"/>): entry <c>i</c> belongs to level <c>i</c>.
        /// </summary>
        /// <value>
        /// Level <c>i + 1</c> is built only if the entries <c>0</c> to <c>i</c> exist and are above 0, up to the highest level of
        /// the source models. At each level, a source model gives the meshes of this level, or of its highest level if this is
        /// lower. The entries of the source models are not used.
        /// </value>
        /// <userdoc>
        /// One entry for each LOD level, the first for level 0. A level is drawn down to its Screen size (the height of the model on
        /// screen, divided by the height of the view), then the next, less detailed level is drawn. Enter the Screen sizes from the
        /// largest to the smallest. The model is not drawn below the Screen size of the last level; 0 never culls it. A missing entry
        /// counts as 0. When empty, the model always draws level 0. The whole prefab model changes level at once, from its combined
        /// bounds. For a prefab that is spread out, separate models are the better choice.
        /// </userdoc>
        [DataMember(70)]
        [Display("LOD levels")]
        [MemberCollection(NotNullItems = true)]
        public List<ModelLod> Lods { get; } = new();

        // A prefab model without LOD settings saves no list of them
        private bool ShouldSerializeLods() => Lods.Count > 0;
    }
}
