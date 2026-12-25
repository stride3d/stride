// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Mathematics;

namespace Stride.Rendering
{
    /// <summary>
    /// Contains information related to the <see cref="Rendering.Model"/> so that the <see cref="RenderMesh"/> can access it.
    /// </summary>
    public class RenderModel
    {
        public Model Model;
        public RenderMesh[] Meshes;
        public MaterialInfo[] Materials;

        /// <summary>
        /// The number of <see cref="Mesh"/>es when <see cref="Meshes"/> was generated.
        /// </summary>
        /// <remarks>
        /// A single mesh may be split into multiple RenderMeshes due to multiple material passes.
        /// </remarks>
        public int UniqueMeshCount;

        /// <summary>
        /// Deforms the meshes of this model when a view collects them, or <c>null</c>.
        /// </summary>
        internal IModelDeformer Deformer;

        /// <summary>
        /// The sphere in world space which gives the Screen size of the model. Its center follows the animation.
        /// No animation changes its radius.
        /// </summary>
        internal BoundingSphere BoundingSphere;

        /// <summary>
        /// The highest <see cref="Mesh.LodLevel"/> of the meshes, plus one.
        /// </summary>
        internal int LodLevelCount;

        /// <summary>
        /// Whether a view has to pick a LOD level before it collects the meshes.
        /// </summary>
        internal bool UsesLod => LodLevelCount > 1 || (Model.Lods.Count > 0 && Model.Lods[0].ScreenSize > 0);

        /// <summary>
        /// Draws this model more than once, or <c>null</c>.
        /// </summary>
        internal RenderInstancing Instancing;

        /// <summary>
        /// Whether each instance picks its own LOD level.
        /// </summary>
        internal bool UsesInstanceLod => UsesLod && Instancing != null && Instancing.InstanceCount > 0 && !Instancing.BuffersManagedByUser;

        private List<ViewLod> viewLods;

        /// <summary>
        /// The level of a view in which the model, or an instance of it, is below the Cull size. No mesh has it.
        /// </summary>
        internal const int CulledLevel = -1;

        /// <summary>
        /// A view keeps its LOD level, for the margin and the freeze, while its last pick is at most this many frames old.
        /// A view which is not collected every frame so keeps it across the frames it skips.
        /// </summary>
        internal const int LodStateFrames = 8;

        /// <summary>
        /// Picks the LOD level of this model for a view and stores it, once per frame. Only one thread at a time may call this for a model.
        /// </summary>
        internal void SelectLodLevel(RenderView view, float screenSize, float screenSizeScale, float lodMargin, int? forcedLevel, bool freeze, int frame)
        {
            viewLods ??= new List<ViewLod>(1);

            bool hasPreviousLevel = false;
            int previousLevel = 0;
            for (int i = viewLods.Count - 1; i >= 0; i--)
            {
                var viewLod = viewLods[i];
                if (viewLod.Frame < frame - LodStateFrames)
                    viewLods.RemoveAt(i);
                else if (viewLod.View == view)
                {
                    // Already picked, for a shadow view which was collected before this view
                    if (viewLod.Frame == frame)
                        return;

                    hasPreviousLevel = true;
                    previousLevel = viewLod.Level;
                    viewLods.RemoveAt(i);
                }
            }

            int level = PickLodLevel(screenSize, hasPreviousLevel, previousLevel, screenSizeScale, lodMargin, forcedLevel, freeze);
            // The sphere of the model says nothing about instances which only the GPU knows, so never cull them
            if (Instancing != null && Instancing.InstanceCount > 0 && Instancing.BuffersManagedByUser)
                level = Math.Clamp(forcedLevel ?? 0, 0, LodLevelCount - 1);

            viewLods.Add(new ViewLod { View = view, Level = level, Frame = frame });
        }

        /// <summary>
        /// Picks the LOD level for a Screen size, or <see cref="CulledLevel"/> when the Screen size is below the Cull size.
        /// </summary>
        /// <param name="previousLevel">The level of the previous frame, or 0 when there is none.</param>
        /// <param name="lodMargin">The value of <see cref="RenderSystem.LodMargin"/>.</param>
        internal int PickLodLevel(float screenSize, bool hasPreviousLevel, int previousLevel, float screenSizeScale, float lodMargin, int? forcedLevel, bool freeze)
        {
            var lods = Model.Lods;
            int lastLevel = LodLevelCount - 1;

            // An entry which is 0 or missing stops the levels there
            int maxLevel = 0;
            while (maxLevel < lastLevel && maxLevel < lods.Count && lods[maxLevel].ScreenSize > 0)
                maxLevel++;

            // Without a previous level, there is no margin
            float margin = hasPreviousLevel ? lodMargin : 0;

            // A culled model comes back from the coarsest level
            bool wasCulled = previousLevel == CulledLevel;
            int level = wasCulled ? maxLevel : Math.Clamp(previousLevel, 0, maxLevel);

            // The Screen size of the last level is the Cull size
            float cullSize = 0;
            if (maxLevel == lastLevel && lastLevel < lods.Count)
                cullSize = lods[lastLevel].ScreenSize * screenSizeScale;
            float cullMargin = wasCulled ? 1 + margin : 1 - margin;
            if (forcedLevel.HasValue)
            {
                level = Math.Clamp(forcedLevel.Value, 0, lastLevel);
            }
            else if (freeze && hasPreviousLevel)
            {
                level = previousLevel;
            }
            else if (screenSize < cullSize * cullMargin)
            {
                level = CulledLevel;
            }
            else
            {
                while (level < maxLevel && screenSize < lods[level].ScreenSize * screenSizeScale * (1 - margin))
                    level++;
                while (level > 0 && screenSize > lods[level - 1].ScreenSize * screenSizeScale * (1 + margin))
                    level--;
            }

            return level;
        }

        /// <summary>
        /// Gets the LOD level which <see cref="SelectLodLevel"/> stored for a view.
        /// Returns 0 when the view has no entry, and <see cref="CulledLevel"/> (-1) when the view culls the model.
        /// </summary>
        internal int GetLodLevel(RenderView view)
        {
            if (viewLods != null)
            {
                foreach (var viewLod in viewLods)
                {
                    if (viewLod.View == view)
                        return viewLod.Level;
                }
            }
            return 0;
        }

        private struct ViewLod
        {
            public RenderView View;
            public int Level;
            public int Frame;
        }

        public struct MaterialInfo
        {
            public Material Material;
            public int MeshStartIndex;
            public int MeshCount;
        }
    }
}
