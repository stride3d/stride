// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Stride.Core;
using Stride.Rendering;

namespace Stride.Assets.Models
{
    /// <summary>
    /// One LOD level of a <see cref="LodModelAsset"/>.
    /// </summary>
    [DataContract("LodModelLevel")]
    public sealed class LodModelLevel
    {
        /// <summary>
        /// Gets or sets the model that this level draws.
        /// </summary>
        /// <value>A reference to an asset which compiles to a <see cref="Stride.Rendering.Model"/>.</value>
        /// <userdoc>
        /// The model of this level. It keeps its own import settings and materials.
        /// </userdoc>
        [DataMember(10)]
        public Model Model { get; set; }

        /// <summary>
        /// Gets or sets the Screen size down to which the level is drawn.
        /// </summary>
        /// <value>
        /// The Screen size (the height of the model on screen, divided by the height of the view), or 0 (default) for no limit.
        /// Below it, the next level is drawn. For the last level of the model, it is the Cull size: below it, the model is not
        /// drawn, and 0 means that the model is never culled.
        /// </value>
        /// <userdoc>
        /// The level is drawn down to this Screen size (the height of the model on screen, divided by the height of the view).
        /// Below it, the next, less detailed level is drawn. Below the value of the last level, the model is not drawn; 0 never
        /// culls it.
        /// </userdoc>
        [DataMember(20)]
        [DefaultValue(0f)]
        public float ScreenSize { get; set; }
    }
}
