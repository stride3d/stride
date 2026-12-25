// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Tebjan Halm
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Buffer = Stride.Graphics.Buffer;
using System.Numerics;

namespace Stride.Rendering
{
    /// <summary>
    /// Contains information for model instancing. Used by the <see cref="InstancingRenderFeature"/>
    /// </summary>
    public class RenderInstancing
    {
        public int InstanceCount;
        public int ModelTransformUsage;

        // Data
        public Matrix4x4[] WorldMatrices;
        public Matrix4x4[] WorldInverseMatrices;

        // GPU buffers
        public bool BuffersManagedByUser;
        public Buffer InstanceWorldBuffer;
        public Buffer InstanceWorldInverseBuffer;

        /// <summary>
        /// The bounding sphere of each instance in world space.
        /// </summary>
        internal BoundingSphere[] InstanceSpheres;

        /// <summary>
        /// The LOD levels of the instances, for each view which picked them.
        /// </summary>
        internal readonly List<ViewInstances> Views = new List<ViewInstances>();

        /// <summary>
        /// The last frame in which <see cref="DisposeStaleViews"/> looked for stale views.
        /// </summary>
        private int staleCheckFrame = -1;

        /// <summary>
        /// Picks the LOD level of each instance for a view and stores them, once per frame. Only one thread at a time may call this.
        /// </summary>
        /// <remarks>
        /// The previous level of an instance, which the margin and the freeze use, follows its index. Reordering the instances
        /// can therefore change a level for one frame.
        /// </remarks>
        internal void SelectLevels(RenderView view, Vector3 viewPosition, in Matrix4x4 projection, RenderModel renderModel, float screenSizeScale, int? forcedLevel, bool freeze, int frame)
        {
            var entry = GetViewInstances(view);
            if (entry == null)
            {
                entry = new ViewInstances { View = view, UploadedFrame = -1, Levels = [], Counts = [], WorldBuffers = [], WorldInverseBuffers = [] };
                Views.Add(entry);
            }
            else if (entry.Frame == frame)
            {
                // Already picked, for a shadow view which was collected before this view
                return;
            }

            // Levels of an older frame are not previous levels
            int previousCount = entry.Frame >= frame - RenderModel.LodStateFrames ? entry.InstanceCount : 0;

            if (entry.Levels.Length < InstanceCount)
                Array.Resize(ref entry.Levels, InstanceCount);
            if (entry.Counts.Length < renderModel.LodLevelCount)
                Array.Resize(ref entry.Counts, renderModel.LodLevelCount);
            Array.Clear(entry.Counts);

            for (int i = 0; i < InstanceCount; i++)
            {
                var screenSize = VisibilityGroup.ComputeScreenSize(in projection, viewPosition, in InstanceSpheres[i]);
                bool hasPreviousLevel = i < previousCount;
                int previousLevel = hasPreviousLevel ? entry.Levels[i] : 0;
                int level = renderModel.PickLodLevel(screenSize, hasPreviousLevel, previousLevel, screenSizeScale, forcedLevel, freeze);
                entry.Levels[i] = level;

                // A culled instance has no level
                if (level != RenderModel.CulledLevel)
                    entry.Counts[level]++;
            }

            entry.InstanceCount = InstanceCount;
            entry.Frame = frame;
        }

        /// <summary>
        /// Gets what <see cref="SelectLevels"/> stored for a view, or <c>null</c>.
        /// </summary>
        internal ViewInstances GetViewInstances(RenderView view)
        {
            foreach (var entry in Views)
            {
                if (entry.View == view)
                    return entry;
            }
            return null;
        }

        /// <summary>
        /// Gets the number of instances which a view draws at a LOD level.
        /// </summary>
        internal int GetInstanceCount(RenderView view, int level)
        {
            var entry = GetViewInstances(view);
            if (entry == null || level < 0 || level >= entry.Counts.Length)
                return 0;
            return entry.Counts[level];
        }

        /// <summary>
        /// Removes the views which did not pick levels in the last <see cref="RenderModel.LodStateFrames"/> frames, and disposes
        /// their buffers. Only the first call of a frame does this.
        /// </summary>
        internal void DisposeStaleViews(int frame)
        {
            if (staleCheckFrame == frame)
                return;
            staleCheckFrame = frame;

            for (int i = Views.Count - 1; i >= 0; i--)
            {
                if (Views[i].Frame < frame - RenderModel.LodStateFrames)
                {
                    Views[i].DisposeBuffers();
                    Views.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Disposes the buffers of all views and forgets their levels.
        /// </summary>
        internal void DisposeLodBuffers()
        {
            foreach (var entry in Views)
                entry.DisposeBuffers();
            Views.Clear();
        }

        internal sealed class ViewInstances
        {
            public RenderView View;
            public int Frame;

            /// <summary>
            /// The number of entries of <see cref="Levels"/> which are in use.
            /// </summary>
            public int InstanceCount;

            /// <summary>
            /// The LOD level of each instance, or <see cref="RenderModel.CulledLevel"/> when the view culls the instance.
            /// </summary>
            public int[] Levels;

            /// <summary>
            /// The number of instances at each LOD level.
            /// </summary>
            public int[] Counts;

            /// <summary>
            /// The frame whose matrices are in the buffers.
            /// </summary>
            public int UploadedFrame;

            /// <summary>
            /// The world matrices of the instances of each LOD level, or <c>null</c> for a level which never had one.
            /// </summary>
            public Buffer<Matrix4x4>[] WorldBuffers;

            /// <summary>
            /// The inverses of <see cref="WorldBuffers"/>.
            /// </summary>
            public Buffer<Matrix4x4>[] WorldInverseBuffers;

            public void DisposeBuffers()
            {
                foreach (var buffer in WorldBuffers)
                    buffer?.Dispose();
                foreach (var buffer in WorldInverseBuffers)
                    buffer?.Dispose();
            }
        }
    }
}
