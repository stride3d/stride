// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;

namespace Stride.Rendering
{
    /// <summary>
    /// The settings of one LOD level of a <see cref="Model"/>: entry <c>i</c> of <see cref="Model.Lods"/> belongs to level <c>i</c>.
    /// </summary>
    [DataContract("ModelLod")]
    public class ModelLod
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ModelLod"/> class.
        /// </summary>
        public ModelLod()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ModelLod"/> class with the settings of another one.
        /// </summary>
        /// <param name="lod">The entry to copy.</param>
        public ModelLod(ModelLod lod)
        {
            ArgumentNullException.ThrowIfNull(lod);
            ScreenSize = lod.ScreenSize;
        }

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
        [DataMember]
        [DefaultValue(0f)]
        [InlineProperty]
        public float ScreenSize { get; set; }

        /// <summary>
        /// Gets the coarsest level which a Screen size can select: an entry which is 0 or missing stops the levels there.
        /// </summary>
        /// <param name="lods">The entries of the model.</param>
        /// <param name="lastLevel">The last level of the model.</param>
        internal static int GetLastSelectableLevel(IReadOnlyList<ModelLod> lods, int lastLevel)
        {
            int level = 0;
            while (level < lastLevel && level < lods.Count && lods[level].ScreenSize > 0)
                level++;
            return level;
        }
    }
}
