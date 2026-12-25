// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Collections;
using Stride.Core.Extensions;
using Stride.Core.Mathematics;
using Stride.Core.Threading;
using Stride.Core.Diagnostics;
using Stride.Rendering.Shadows;
using System.Numerics;

namespace Stride.Rendering
{
    /// <summary>
    /// Represents a group of visible <see cref="RenderObject"/>.
    /// </summary>
    public class VisibilityGroup : IDisposable
    {
        private readonly List<RenderObject> renderObjectsWithoutFeatures = new List<RenderObject>();
        private readonly ThreadLocal<ConcurrentCollectorCache<RenderObject>> collectorCache = new ThreadLocal<ConcurrentCollectorCache<RenderObject>>(() => new ConcurrentCollectorCache<RenderObject>(32));

        private static readonly ProfilingKey TryCollectKey = new ProfilingKey("VisibilityGroup.Collect");

        private int stageMaskMultiplier;

        // TODO GRAPHICS REFACTOR not thread-safe
        private uint[] viewRenderStageMask;

        internal bool NeedActiveRenderStageReevaluation;
        internal bool DisableCulling;

        public readonly StaticObjectPropertyKey<uint> RenderStageMaskKey;
        public const int RenderStageMaskSizePerEntry = 32; // 32 bits per uint

        public RenderSystem RenderSystem { get; }

        /// <summary>
        /// Stores render data.
        /// </summary>
        public RenderDataHolder RenderData;

        /// <summary>
        /// Gets the attached properties to this visibility group.
        /// </summary>
        public PropertyContainer Tags;

        /// <summary>
        /// List of objects registered in this group.
        /// </summary>
        public RenderObjectCollection RenderObjects { get; }

        public VisibilityGroup(RenderSystem renderSystem)
        {
            Tags = new PropertyContainer(this);

            RenderSystem = renderSystem;
            RenderObjects = new RenderObjectCollection(this);
            RenderData.Initialize(ComputeDataArrayExpectedSize);

            // Create RenderStageMask key, and keep track of number of RenderStages.Count for future resizing
            RenderStageMaskKey = RenderData.CreateStaticObjectKey<uint>(null, stageMaskMultiplier = (RenderSystem.RenderStages.Count + RenderStageMaskSizePerEntry - 1) / RenderStageMaskSizePerEntry);
            Array.Resize(ref viewRenderStageMask, stageMaskMultiplier);

            RenderSystem.RenderStages.CollectionChanged += RenderStages_CollectionChanged;
            RenderSystem.RenderStageSelectorsChanged += RenderSystem_RenderStageSelectorsChanged;
            RenderSystem.RenderFeatures.CollectionChanged += RenderFeatures_CollectionChanged;
        }

        public void Dispose()
        {
            RenderSystem.RenderStageSelectorsChanged -= RenderSystem_RenderStageSelectorsChanged;
            RenderSystem.RenderStages.CollectionChanged -= RenderStages_CollectionChanged;
        }

        public void Reset()
        {
            // Clear object data
            foreach (var renderObject in RenderObjects)
            {
                renderObject.ObjectNode = ObjectNodeReference.Invalid;
            }
        }

        /// <summary>
        /// Collects render objects visibile in a view (if not previously collected before).
        /// </summary>
        /// <param name="view"></param>
        public void TryCollect(RenderView view)
        {
            using var _ = Profiler.Begin(TryCollectKey);
            // Already colleted this frame?
            if (view.LastFrameCollected == RenderSystem.FrameCounter)
                return;

            view.LastFrameCollected = RenderSystem.FrameCounter;

            ReevaluateActiveRenderStages();

            // Collect objects, and perform frustum culling
            // TODO GRAPHICS REFACTOR Create "VisibilityObject" (could contain multiple RenderNode) and separate frustum culling from RenderSystem
            // TODO GRAPHICS REFACTOR optimization: maybe we could process all views at once (swap loop between per object and per view)

            // View bounds calculation
            view.MinimumDistance = float.PositiveInfinity;
            view.MaximumDistance = float.NegativeInfinity;

            Matrix4x4.InvertSafe(view.View, out var viewInverse);
            var planeNormal = viewInverse.Forward;
            var pointOnPlane = viewInverse.Translation + viewInverse.Forward * view.NearClipPlane;
            var plane = new Plane(planeNormal, -Vector3.Dot(planeNormal, pointOnPlane));

            // Prepare culling mask
            foreach (var renderViewStage in view.RenderStages)
            {
                var renderStageIndex = renderViewStage.Index;
                viewRenderStageMask[renderStageIndex / RenderStageMaskSizePerEntry] |= 1U << (renderStageIndex % RenderStageMaskSizePerEntry);
            }

            // Create the bounding frustum locally on the stack, so that frustum.Contains is performed with boundingBox that is also on the stack
            // TODO GRAPHICS REFACTOR frustum culling is currently hardcoded (cf previous TODO, we should make this more modular and move it out of here)
            var frustum = new BoundingFrustum(view.ViewProjection);
            var cullingMode = DisableCulling ? CameraCullingMode.None : view.CullingMode;

            // TODO GRAPHICS REFACTOR we currently forward SceneCameraRenderer.CullingMask
            // Note sure this is really a good mechanism long term (it forces to recreate multiple time the same view, instead of using RenderStage + selectors or a similar mechanism)
            // This is still supported so that existing gizmo code kept working with new graphics refactor. Might be reconsidered at some point.
            var cullingMask = view.CullingMask;

            // A shadow view draws the levels of its camera view, so that a model does not shadow itself with another shape
            var lodView = view;
            if (view is ShadowMapRenderView shadowView && shadowView.RenderView != null)
            {
                // The camera view can itself be a copy of another view
                var camera = shadowView.RenderView;
                lodView = camera.LodView ?? camera;
            }
            view.LodView = lodView;

            // Pick the LOD level of each model in this view, before the meshes are collected
            // A camera view which is not collected yet has no levels, so pick them now
            if (lodView == view)
            {
                var viewPosition = viewInverse.Translation;
                Dispatcher.ForBatched(RenderObjects.Count, new SelectLodJob(this, view, viewPosition));
            }
            else if (lodView.LastFrameCollected != RenderSystem.FrameCounter)
            {
                Matrix4x4.InvertSafe(lodView.View, out var lodViewInverse);
                var lodViewPosition = lodViewInverse.Translation;
                Dispatcher.ForBatched(RenderObjects.Count, new SelectLodJob(this, lodView, lodViewPosition));
            }

            // Process objects
            Dispatcher.ForBatched(RenderObjects.Count, new CollectJob(this, view, lodView, frustum, cullingMode, cullingMask, plane));

            view.RenderObjects.Close();
        }

        private readonly struct SelectLodJob(VisibilityGroup group, RenderView view, Vector3 viewPosition) : Dispatcher.IBatchJob
        {
            private readonly VisibilityGroup group = group;
            private readonly RenderView view = view;
            private readonly Vector3 viewPosition = viewPosition;

            public void Process(int start, int endExclusive)
            {
                for (int index = start; index < endExclusive; index++)
                {
                    // Each model is processed once, with its first mesh
                    if (group.RenderObjects[index] is RenderMesh renderMesh
                        && renderMesh.RenderModel != null
                        && renderMesh.RenderModel.UsesLod
                        && renderMesh.RenderModel.Meshes[0] == renderMesh)
                    {
                        var renderModel = renderMesh.RenderModel;
                        var system = group.RenderSystem;
                        if (renderModel.UsesInstanceLod)
                        {
                            renderModel.Instancing.SelectLevels(view, viewPosition, in view.Projection, renderModel, system.LodScreenSizeScale, system.LodMargin, system.ForcedLodLevel, system.FreezeLodLevels, system.FrameCounter);
                        }
                        else
                        {
                            var screenSize = ComputeScreenSize(in view.Projection, viewPosition, in renderModel.BoundingSphere);
                            renderModel.SelectLodLevel(view, screenSize, system.LodScreenSizeScale, system.LodMargin, system.ForcedLodLevel, system.FreezeLodLevels, system.FrameCounter);
                        }
                    }
                }
            }
        }

        internal static float ComputeScreenSize(in Matrix4x4 projection, Vector3 viewPosition, in BoundingSphere sphere)
        {
            // The length of this row stays the same when the projection is pre-rotated to the surface orientation
            var yScale = MathF.Sqrt(projection.M21 * projection.M21 + projection.M22 * projection.M22);

            // Orthographic
            if (projection.M44 == 1.0f)
                return sphere.Radius * yScale;

            var distance = Vector3.Distance(viewPosition, sphere.Center);
            if (distance <= sphere.Radius)
                return float.PositiveInfinity;

            return sphere.Radius * yScale / distance;
        }

        private readonly struct CollectJob(VisibilityGroup group, RenderView view, RenderView lodView, BoundingFrustum frustum, CameraCullingMode cullingMode, RenderGroupMask cullingMask, Plane plane) : Dispatcher.IBatchJob
        {
            private readonly VisibilityGroup group = group;
            private readonly RenderView view = view;
            private readonly RenderView lodView = lodView;
            private readonly BoundingFrustum frustum = frustum;
            private readonly CameraCullingMode cullingMode = cullingMode;
            private readonly RenderGroupMask cullingMask = cullingMask;
            private readonly Plane plane = plane;

            public void Process(int start, int endExclusive)
            {
                var cache = group.collectorCache.Value;
                try
                {
                    for (int index = start; index < endExclusive; index++)
                    {
                        var renderObject = group.RenderObjects[index];

                        // Skip not enabled objects
                        if (!renderObject.Enabled || ((RenderGroupMask)(1U << (int)renderObject.RenderGroup) & cullingMask) == 0)
                            continue;

                        var renderStageMask = group.RenderData.GetData(group.RenderStageMaskKey);
                        var renderStageMaskNode = renderObject.VisibilityObjectNode * group.stageMaskMultiplier;

                        // Determine if this render object belongs to this view
                        bool renderStageMatch = false;
                        unsafe
                        {
                            fixed (uint* viewRenderStageMaskStart = group.viewRenderStageMask)
                            fixed (uint* objectRenderStageMaskStart = renderStageMask.Data)
                            {
                                var viewRenderStageMaskPtr = viewRenderStageMaskStart;
                                var objectRenderStageMaskPtr = objectRenderStageMaskStart + renderStageMaskNode.Index;
                                for (int i = 0; i < group.viewRenderStageMask.Length; ++i)
                                {
                                    if ((*viewRenderStageMaskPtr++ & *objectRenderStageMaskPtr++) != 0)
                                    {
                                        renderStageMatch = true;
                                        break;
                                    }
                                }
                            }
                        }

                        // Object not part of this view because no render stages in this objects are visible in this view
                        if (!renderStageMatch)
                            continue;

                        // Fast AABB transform: http://zeuxcg.org/2010/10/17/aabb-from-obb-with-component-wise-abs/
                        // Compute transformed AABB (by world)
                        if (cullingMode == CameraCullingMode.Frustum
                            && renderObject.BoundingBox.Extent != Vector3.Zero
                            && !FrustumContainsBox(in frustum, in renderObject.BoundingBox, view.VisiblityIgnoreDepthPlanes))
                        {
                            continue;
                        }

                        // Skip the meshes of the other LOD levels, and all of them when the view culls the model
                        if (renderObject is RenderMesh renderMesh
                            && renderMesh.RenderModel != null
                            && renderMesh.RenderModel.UsesLod)
                        {
                            var renderModel = renderMesh.RenderModel;
                            var level = renderMesh.Mesh.LodLevel;
                            if (renderModel.UsesInstanceLod)
                            {
                                if (renderModel.Instancing.GetInstanceCount(lodView, level) == 0)
                                    continue;
                            }
                            else if (level != renderModel.GetLodLevel(lodView))
                            {
                                continue;
                            }
                        }

                        // Add object to list of visible objects
                        // TODO GRAPHICS REFACTOR we should be able to push multiple elements with future VisibilityObject
                        view.RenderObjects.Add(renderObject, cache);

                        // Calculate bounding box of all render objects in the view
                        if (renderObject.BoundingBox.Extent != Vector3.Zero)
                        {
                            CalculateMinMaxDistance(in plane, in renderObject.BoundingBox, ref view.MinimumDistance, ref view.MaximumDistance);
                        }
                    }
                }
                finally
                {
                    cache.Flush();
                }
            }
        }

        public void Copy(RenderView source, RenderView target)
        {
            // Mark view as collected
            target.LastFrameCollected = RenderSystem.FrameCounter;

            // Copy min and max distances
            target.MinimumDistance = source.MinimumDistance;
            target.MaximumDistance = source.MaximumDistance;

            // The nodes of the target view draw the LOD levels of the source view
            target.LodView = source.LodView;

            // Copy collected objects
            foreach (var renderObject in source.RenderObjects)
                target.RenderObjects.Add(renderObject);
            target.RenderObjects.Close();
        }

        public static bool FrustumContainsBox(ref readonly BoundingFrustum frustum, ref readonly BoundingBoxExt boundingBoxExt, bool ignoreDepthPlanes)
        {
            unsafe
            {
                fixed (Plane* planeStart = &frustum.LeftPlane)
                {
                    var plane = planeStart;
                    for (int i = 0; i < 6; ++i)
                    {
                        if (ignoreDepthPlanes && i > 3)
                            continue;

                        // Previous code:
                        if (Vector3.Dot(boundingBoxExt.Center, plane->Normal)
                            + boundingBoxExt.Extent.X * Math.Abs(plane->Normal.X)
                            + boundingBoxExt.Extent.Y * Math.Abs(plane->Normal.Y)
                            + boundingBoxExt.Extent.Z * Math.Abs(plane->Normal.Z)
                            <= -plane->D)
                            return false;
                        plane++;
                    }
                }

                return true;
            }
        }

        private static void CalculateMinMaxDistance(ref readonly Plane plane, ref readonly BoundingBoxExt boundingBox, ref float minDistance, ref float maxDistance)
        {
            var nearCorner = boundingBox.Minimum;
            var farCorner = boundingBox.Maximum;

            if (plane.Normal.X < 0)
                MemoryUtilities.Swap(ref nearCorner.X, ref farCorner.X);

            if (plane.Normal.Y < 0)
                MemoryUtilities.Swap(ref nearCorner.Y, ref farCorner.Y);

            if (plane.Normal.Z < 0)
                MemoryUtilities.Swap(ref nearCorner.Z, ref farCorner.Z);

            float oldDistance;

            // Interlocked exchange if lower
            var distance = CollisionHelper.DistancePlanePoint(plane, nearCorner);
            while ((oldDistance = minDistance) > distance && Interlocked.CompareExchange(ref minDistance, distance, oldDistance) != oldDistance) { }

            // Interlocked exchange if greater
            distance = CollisionHelper.DistancePlanePoint(plane, farCorner);
            while ((oldDistance = maxDistance) < distance && Interlocked.CompareExchange(ref maxDistance, distance, oldDistance) != oldDistance) { }
        }

        internal void AddRenderObject(List<RenderObject> renderObjects, RenderObject renderObject)
        {
            if (renderObject.VisibilityObjectNode != StaticObjectNodeReference.Invalid)
                return;

            renderObject.VisibilityObjectNode = new StaticObjectNodeReference(renderObjects.Count);

            renderObjects.Add(renderObject);

            // Resize arrays to accomodate for new data
            RenderData.PrepareDataArrays();

            RenderSystem.AddRenderObject(renderObject);
            if (renderObject.RenderFeature != null)
                ReevaluateActiveRenderStages(renderObject);
            else
                renderObjectsWithoutFeatures.Add(renderObject);
        }

        internal bool RemoveRenderObject(List<RenderObject> renderObjects, [NotNull] RenderObject renderObject)
        {
            if (renderObject.RenderFeature == null)
                renderObjectsWithoutFeatures.Remove(renderObject);

            RenderSystem.RemoveRenderObject(renderObject);

            // Get and clear ordered node index
            var orderedRenderNodeIndex = renderObject.VisibilityObjectNode.Index;
            if (renderObject.VisibilityObjectNode == StaticObjectNodeReference.Invalid)
                return false;

            renderObject.VisibilityObjectNode = StaticObjectNodeReference.Invalid;

            // SwapRemove each items in dataArrays
            RenderData.SwapRemoveItem(DataType.StaticObject, orderedRenderNodeIndex, renderObjects.Count - 1);

            // Remove entry from ordered node index
            renderObjects.SwapRemoveAt(orderedRenderNodeIndex);

            // If last item was moved, update its index
            if (orderedRenderNodeIndex < renderObjects.Count)
            {
                renderObjects[orderedRenderNodeIndex].VisibilityObjectNode = new StaticObjectNodeReference(orderedRenderNodeIndex);
            }

            return true;
        }

        private void ReevaluateActiveRenderStages(RenderObject renderObject)
        {
            var renderFeature = renderObject.RenderFeature;
            if (renderFeature == null)
                return;

            // Determine which render stages are activated for this object
            renderObject.ActiveRenderStages = new ActiveRenderStage[RenderSystem.RenderStages.Count];

            foreach (var renderStageSelector in renderFeature.RenderStageSelectors)
                renderStageSelector.Process(renderObject);

            // Compute render stage mask
            var renderStageMask = RenderData.GetData(RenderStageMaskKey);
            var renderStageMaskNode = renderObject.VisibilityObjectNode * stageMaskMultiplier;

            for (int index = 0; index < renderObject.ActiveRenderStages.Length; index++)
            {
                // TODO: Could easily be optimized to read and set value only once per uint
                var activeRenderStage = renderObject.ActiveRenderStages[index];
                if (activeRenderStage.Active)
                    renderStageMask[renderStageMaskNode + (index / RenderStageMaskSizePerEntry)] |= 1U << (index % RenderStageMaskSizePerEntry);
            }
        }

        private void ReevaluateActiveRenderStages()
        {
            if (!NeedActiveRenderStageReevaluation)
                return;

            NeedActiveRenderStageReevaluation = false;

            foreach (var renderObject in RenderObjects)
            {
                ReevaluateActiveRenderStages(renderObject);
            }
        }

        protected int ComputeDataArrayExpectedSize(DataType type)
        {
            switch (type)
            {
                case DataType.StaticObject:
                    return RenderObjects.Count;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        private void RenderSystem_RenderStageSelectorsChanged()
        {
            // Everything will need reevaluation
            // TODO GRAPHICS REFACTOR optimization: only reprocess object with the given RenderFeature?
            NeedActiveRenderStageReevaluation = true;
        }

        private void RenderFeatures_CollectionChanged(object sender, ref FastTrackingCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    for (int index = 0; index < renderObjectsWithoutFeatures.Count; index++)
                    {
                        var renderObject = renderObjectsWithoutFeatures[index];

                        // Try to reprocess object that didn't have any stage before
                        if (renderObject.RenderFeature == null)
                        {
                            RenderSystem.AddRenderObject(renderObject);
                            if (renderObject.RenderFeature != null)
                            {
                                renderObjectsWithoutFeatures.SwapRemoveAt(index--);
                                ReevaluateActiveRenderStages(renderObject);
                            }
                        }
                    }
                    break;
                case NotifyCollectionChangedAction.Remove:
                    foreach (var renderObject in RenderObjects)
                    {
                        if (renderObject.RenderFeature == e.Item)
                        {
                            RenderSystem.RemoveRenderObject(renderObject);
                            renderObjectsWithoutFeatures.Add(renderObject);
                        }
                    }
                    break;
            }
        }

        private void RenderStages_CollectionChanged(object sender, ref FastTrackingCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    // Make sure mask is big enough
                    RenderData.ChangeDataMultiplier(RenderStageMaskKey, stageMaskMultiplier = (RenderSystem.RenderStages.Count + RenderStageMaskSizePerEntry - 1) / RenderStageMaskSizePerEntry);
                    Array.Resize(ref viewRenderStageMask, stageMaskMultiplier);

                    // Everything will need reevaluation
                    NeedActiveRenderStageReevaluation = true;

                    break;
            }
        }
    }
}
