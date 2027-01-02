// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Assets;
using Stride.Rendering;

namespace Stride.Assets.Models
{
    /// <summary>
    /// A model asset that combines one model for each LOD level.
    /// </summary>
    [DataContract("LodModelAsset")]
    [AssetDescription(FileExtension)]
    [AssetContentType(typeof(Model))]
    [Display((int)AssetDisplayPriority.Models + 50, "LOD model")]
    [AssetFormatVersion(StrideConfig.LogicalPackageName, CurrentVersion, "2.0.0.0")]
    public sealed class LodModelAsset : Asset, IModelAsset
    {
        private const string CurrentVersion = "2.0.0.0";

        /// <summary>
        /// The default file extension used by the <see cref="LodModelAsset"/>.
        /// </summary>
        public const string FileExtension = ".sdlodmodel";

        /// <inheritdoc/>
        [DataMemberIgnore] // each source model has its own materials
        public List<ModelMaterial> Materials { get; } = new List<ModelMaterial>();

        /// <summary>
        /// Gets the LOD levels of the model: entry <c>i</c> becomes level <c>i</c>.
        /// </summary>
        /// <value>
        /// Each entry gives the model of its level and the Screen size down to which the level is drawn. Only the level 0 meshes
        /// of a source model are used.
        /// </value>
        /// <userdoc>
        /// One entry for each LOD level, the first for level 0. Enter the models from the most detailed to the least detailed,
        /// and the Screen sizes from the largest to the smallest.
        /// </userdoc>
        [DataMember(10)]
        [Display("LOD levels")]
        [MemberCollection(NotNullItems = true)]
        public List<LodModelLevel> Levels { get; } = new();
    }
}
