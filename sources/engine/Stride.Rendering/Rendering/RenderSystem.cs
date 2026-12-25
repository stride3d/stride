// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Threading;
using Stride.Core;
using Stride.Core.Collections;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Core.Threading;
using Stride.Graphics;

namespace Stride.Rendering
{
    /// <summary>
    /// Facility to perform rendering: extract rendering data from scene, determine effects and GPU states, compute and prepare data (i.e. matrices, buffers, etc...) and finally draw it.
    /// </summary>
    public class RenderSystem : ComponentBase
    {
        private readonly ThreadLocal<ExtractThreadLocals> extractThreadLocals = new ThreadLocal<ExtractThreadLocals>(() => new ExtractThreadLocals());
        private readonly ConcurrentPool<PrepareThreadLocals> prepareThreadLocals = new ConcurrentPool<PrepareThreadLocals>(() => new PrepareThreadLocals());

        private readonly ConcurrentPool<ConcurrentCollector<RenderNodeFeatureReference>> renderNodePool = new ConcurrentPool<ConcurrentCollector<RenderNodeFeatureReference>>(() => new ConcurrentCollector<RenderNodeFeatureReference>());
        private readonly ConcurrentPool<List<RenderNodeFeatureReference>> sortedRenderNodePool = new ConcurrentPool<List<RenderNodeFeatureReference>>(() => []);

        private CompiledCommandList[] commandLists;
        private bool[] recordedBatches;
        private Texture[] renderTargets;

        private readonly Dictionary<Type, List<RootRenderFeature>> renderFeaturesByType = new Dictionary<Type, List<RootRenderFeature>>();

        private static readonly ProfilingKey CreateObjectNodesKey = new ProfilingKey($"{nameof(RenderSystem)}.CreateObjectNodes");
        private static readonly ProfilingKey SortRenderObjectsKey = new ProfilingKey($"{nameof(RenderSystem)}.Sort Render Objects");
        private static readonly ProfilingKey CollectObjectKey = new ProfilingKey($"{nameof(RenderSystem)}.CollectObject");
        private static readonly ProfilingKey SortRenderNodesKey = new ProfilingKey($"{nameof(RenderSystem)}.SortRenderNodes");
        private static readonly ProfilingKey RenderFeatureExtractKey = new ProfilingKey($"{nameof(RenderSystem)}.RenderFeature.Extract");
        private static readonly ProfilingKey PrepareEffectPermutationsKey = new ProfilingKey($"{nameof(RenderSystem)}.PrepareEffectPermutations");
        private static readonly ProfilingKey PrepareSortKey = new ProfilingKey($"{nameof(RenderSystem)}.Prepare.Sort");
        private static readonly ProfilingKey UpdateRenderViewsKey = new ProfilingKey($"{nameof(RenderSystem)}.UpdateRenderViews");
        private static readonly ProfilingKey DrawRootRenderFeaturesKey = new ProfilingKey($"{nameof(RenderSystem)}.DrawRootRenderFeatures");
        private static readonly ProfilingKey DrawRenderFeatureChunksKey = new ProfilingKey($"{nameof(RenderSystem)}.DrawRenderFeatureChunks");
        private static readonly ProfilingKey DrawKey = new ProfilingKey($"{nameof(RenderSystem)}.Draw");
        private static readonly ProfilingKey PrepareDataArraysKey = new ProfilingKey($"{nameof(RenderSystem)}.PrepareDataArrays");

        private IServiceRegistry registry;

        // TODO GRAPHICS REFACTOR should probably be controlled by graphics compositor?
        /// <summary>
        /// List of render stages.
        /// </summary>
        public FastTrackingCollection<RenderStage> RenderStages { get; } = new FastTrackingCollection<RenderStage>();

        /// <summary>
        /// Frame counter, mostly for internal use.
        /// </summary>
        public int FrameCounter { get; private set; } = 1;

        /// <summary>
        /// List of render features
        /// </summary>
        public FastTrackingCollection<RootRenderFeature> RenderFeatures { get; } = new FastTrackingCollection<RootRenderFeature>();

        /// <summary>
        /// The graphics device, used to create graphics resources.
        /// </summary>
        public GraphicsDevice GraphicsDevice { get; private set; }

        /// <summary>
        /// The effect system, used to compile effects.
        /// </summary>
        public EffectSystem EffectSystem { get; private set; }

        /// <summary>
        /// Scales every <see cref="ModelLod.ScreenSize"/> of the models, the Cull size too.
        /// </summary>
        /// <remarks>Applies to the models drawn by this render system; each graphics compositor has its own.</remarks>
        /// <value>
        /// The scale, 1 by default. A larger scale draws coarser levels and culls sooner. A change applies to the next frame.
        /// </value>
        public float LodScreenSizeScale { get; set; } = 1.0f;

        /// <summary>
        /// Draws every model with LOD at this level, whatever its Screen size and Cull size. For debugging.
        /// </summary>
        /// <remarks>Applies to the models drawn by this render system; each graphics compositor has its own.</remarks>
        /// <value>
        /// The LOD level, or <c>null</c> (default) to pick by Screen size. A model with fewer levels draws its last one.
        /// A change applies to the next frame.
        /// </value>
        public int? ForcedLodLevel { get; set; }

        /// <summary>
        /// Keeps the LOD level which every view has for each model, so that the camera can move without switches. For debugging.
        /// </summary>
        /// <remarks>Applies to the models drawn by this render system; each graphics compositor has its own.</remarks>
        /// <value>
        /// <c>false</c> by default. A culled model stays culled. A view without a level for a model picks one and keeps it.
        /// <see cref="ForcedLodLevel"/> has priority.
        /// </value>
        public bool FreezeLodLevels { get; set; }

        /// <summary>
        /// The margin around a LOD threshold, as a fraction of it, in which a view keeps its previous level (hysteresis).
        /// </summary>
        /// <remarks>Only tests change it.</remarks>
        internal float LodMargin { get; set; } = 0.1f;

        /// <summary>
        /// List of views.
        /// </summary>
        public FastTrackingCollection<RenderView> Views { get; } = new FastTrackingCollection<RenderView>();

        public RenderContext RenderContextOld { get; private set; }

        public event Action RenderStageSelectorsChanged;

        /// <summary>
        /// Gets the services registry.
        /// </summary>
        /// <value>The services registry.</value>
        public IServiceRegistry Services => registry;

        public RenderSystem()
        {
            RenderStages.CollectionChanged += RenderStages_CollectionChanged;
            RenderFeatures.CollectionChanged += RenderFeatures_CollectionChanged;
        }

        /// <summary>
        /// Performs pipeline initialization, enumerates views and populates visibility groups.
        /// </summary>
        /// <param name="context"></param>
        public void Collect(RenderContext context)
        {
            foreach (var renderFeature in RenderFeatures)
            {
                renderFeature.Collect();
            }
        }

        private readonly struct ExtractJob : Dispatcher.IBatchJob
        {
            public required RenderSystem RenderSystem { get; init; }
            public required RenderView View { get; init; }

            public void Process(int start, int endExclusive)
            {
                var batch = RenderSystem.extractThreadLocals.Value;
                try
                {
                    foreach (var renderObject in View.RenderObjects.Items.AsSpan(start..endExclusive))
                    {
                        var renderFeature = renderObject.RenderFeature;
                        var viewFeature = View.Features[renderFeature.Index];

                        // Create object node
                        renderFeature.GetOrCreateObjectNode(renderObject);

                        // Let's create the view object node
                        var renderViewNode = renderFeature.CreateViewObjectNode(View, renderObject);
                        viewFeature.ViewObjectNodes.Add(renderViewNode, batch.ViewFeatureObjectNodeCache);

                        // Collect object
                        // TODO: Check which stage it belongs to (and skip everything if it doesn't belong to any stage)
                        // TODO: For now, we build list and then copy. Another way would be to count and then fill (might be worse, need to check)

                        using (Profiler.Begin(CollectObjectKey))
                        {
                            var activeRenderStages = renderObject.ActiveRenderStages;
                            foreach (var renderViewStage in View.RenderStages)
                            {
                                // Check if this RenderObject wants to be rendered for this render stage
                                var renderStageIndex = renderViewStage.Index;
                                if (!activeRenderStages[renderStageIndex].Active)
                                    continue;

                                var renderStage = RenderSystem.RenderStages[renderStageIndex];
                                if (renderStage.Filter != null && !renderStage.Filter.IsVisible(renderObject, View, renderViewStage))
                                    continue;

                                var renderNode = renderFeature.CreateRenderNode(renderObject, View, renderViewNode, renderStage);

                                // Note: Used mostly during updating
                                viewFeature.RenderNodes.Add(renderNode, batch.ViewFeatureRenderNodeCache);

                                // Note: Used mostly during rendering
                                renderViewStage.RenderNodes.Add(new RenderNodeFeatureReference(renderFeature, renderNode, renderObject), batch.ViewStageRenderNodeCache);
                            }
                        }
                    }
                }
                finally
                {
                    batch.Flush();
                }
            }
        }

        /// <summary>
        /// Extract data from entities, should be as fast as possible to not block simulation loop. It should be mostly copies, and the actual processing should be part of Prepare().
        /// </summary>
        public void Extract(RenderContext context)
        {
            // Prepare views
            for (int index = 0; index < Views.Count; index++)
            {
                // Update indices
                var view = Views[index];
                view.Index = index;

                // Create missing RenderViewFeature
                while (view.Features.Count < RenderFeatures.Count)
                {
                    view.Features.Add(new RenderViewFeature());
                }

                for (int i = 0; i < RenderFeatures.Count; i++)
                {
                    var renderViewFeature = view.Features[i];
                    renderViewFeature.RootFeature = RenderFeatures[i];
                }
            }

            foreach (var view in Views)
            {
                for (int index = 0; index < view.RenderStages.Count; index++)
                {
                    var renderViewStage = view.RenderStages[index];
                    renderViewStage.RenderNodes = renderNodePool.Acquire();
                    renderViewStage.SortedRenderNodes = sortedRenderNodePool.Acquire();
                    view.RenderStages[index] = renderViewStage;
                }
            }

            // Create nodes for objects to render
            Dispatcher.ForEach(Views, this, ProcessView);

            static void ProcessView(RenderSystem renderSystem, RenderView view)
            {
                using var _ = Profiler.Begin(CreateObjectNodesKey);
                // Sort per render feature (used for later sorting)
                // We'll be able to process data more efficiently for the next steps
                using (Profiler.Begin(SortRenderObjectsKey, "Sorting {0} RenderObjects", view.RenderObjects.Count))
                {
                    Dispatcher.Sort(view.RenderObjects, RenderObjectFeatureComparer.Default);
                }

                Dispatcher.ForBatched(view.RenderObjects.Count, new ExtractJob { RenderSystem = renderSystem, View = view });

                // Finish collecting of view feature nodes
                foreach (var viewFeature in view.Features)
                {
                    viewFeature.ViewObjectNodes.Close();
                    viewFeature.RenderNodes.Close();
                }

                // Also sort view|stage per render feature
                foreach (var renderViewStage in view.RenderStages)
                {
                    renderViewStage.RenderNodes.Close();
                    using (Profiler.Begin(SortRenderNodesKey))
                    {
                        Dispatcher.Sort(renderViewStage.RenderNodes, RenderNodeFeatureReferenceComparer.Default);
                    }
                }
            }

            // Finish collection of render feature nodes
            foreach (var renderFeature in RenderFeatures)
            {
                renderFeature.CloseNodeCollectors();
            }

            // Ensure size of data arrays per objects
            PrepareDataArrays();

            // Generate and execute extract jobs
            foreach (var renderFeature in RenderFeatures)
            // We might be able to parallelize too as long as we resepect render feature dependency graph (probably very few dependencies in practice)
            {
                using var _ = Profiler.Begin(RenderFeatureExtractKey);
                // Divide into task chunks for parallelism
                renderFeature.Extract();
            }

            // Ensure size of all other data arrays
            PrepareDataArrays();
        }

        /// <summary>
        /// Finalizes the render features work and releases temporary resources if necessary.
        /// </summary>
        /// <param name="context"></param>
        public void Flush(RenderDrawContext context)
        {
            foreach (var renderFeature in RenderFeatures)
            {
                renderFeature.Flush(context);
            }
        }

        /// <summary>
        /// Performs most of the work (computation and resource preparation). Later game simulation might be running during that step.
        /// </summary>
        /// <param name="context"></param>
        public unsafe void Prepare(RenderDrawContext context)
        {
            // Sync point: after extract, before prepare (game simulation could resume now)

            using (Profiler.Begin(PrepareEffectPermutationsKey))
            {
                // Generate and execute prepare effect jobs
                foreach (var renderFeature in RenderFeatures)
                // We might be able to parallelize too as long as we resepect render feature dependency graph (probably very few dependencies in practice)
                {
                    // Divide into task chunks for parallelism
                    renderFeature.PrepareEffectPermutations(context);
                }
            }

            // Generate and execute prepare jobs
            foreach (var renderFeature in RenderFeatures)
            // We might be able to parallelize too as long as we resepect render feature dependency graph (probably very few dependencies in practice)
            {
                // Divide into task chunks for parallelism
                renderFeature.Prepare(context);
            }

            using (Profiler.Begin(PrepareSortKey))
            {
                // Sort
                Dispatcher.ForEach(Views, this, SortView);

                static void SortView(RenderSystem renderSystem, RenderView view)
                {
                    Dispatcher.ForBatched(view.RenderStages.Count, new SortRenderStagesJob { RenderSystem = renderSystem, View = view });
                }
            }

            // Flush the resources uploaded during Prepare
            context.ResourceGroupAllocator.Flush();
            context.RenderContext.Flush();
        }

        private readonly struct SortRenderStagesJob : Dispatcher.IBatchJob
        {
            public required RenderSystem RenderSystem { get; init; }
            public required RenderView View { get; init; }

            public unsafe void Process(int start, int endExclusive)
            {
                var local = RenderSystem.prepareThreadLocals.Acquire();
                try
                {
                    for (int index = start; index < endExclusive; index++)
                    {
                        var renderViewStage = View.RenderStages[index];

                        var renderNodes = renderViewStage.RenderNodes;
                        if (renderNodes.Count == 0)
                            continue;

                        var renderStage = RenderSystem.RenderStages[renderViewStage.Index];
                        var sortedRenderNodes = renderViewStage.SortedRenderNodes;

                        CollectionsMarshal.SetCount(sortedRenderNodes, renderNodes.Count);

                        if (renderStage.SortMode != null)
                        {
                            // Make sure sortKeys is big enough
                            if (local.SortKeys == null || local.SortKeys.Length < renderNodes.Count)
                                Array.Resize(ref local.SortKeys, renderNodes.Count);

                            // renderNodes[start..end] belongs to the same render feature
                            fixed (SortKey* sortKeysPtr = local.SortKeys)
                                renderStage.SortMode.GenerateSortKey(View, renderViewStage, sortKeysPtr);

                            Dispatcher.Sort(local.SortKeys, 0, renderNodes.Count, Comparer<SortKey>.Default);

                            // Reorder list
                            for (int i = 0; i < renderNodes.Count; ++i)
                            {
                                sortedRenderNodes[i] = renderNodes[local.SortKeys[i].Index];
                            }
                        }
                        else
                        {
                            // No sorting, copy as is
                            for (int i = 0; i < renderNodes.Count; ++i)
                            {
                                sortedRenderNodes[i] = renderNodes[i];
                            }
                        }
                    }
                }
                finally
                {
                    RenderSystem.prepareThreadLocals.Release(local);
                }
            }
        }

        /// <summary>
        /// Scans a stage's render nodes for whether any/all pipelines write depth. Used to pick a
        /// pre-pass depth layout (Read or Write) on the main CB before worker fan-out so the depth
        /// layout transition isn't left to racing workers.
        /// </summary>
        private static RenderStageDepthAccess DetectStageDepthAccess(System.Collections.Generic.List<RenderNodeFeatureReference> sortedRenderNodes, int renderNodeCount)
        {
            bool hasRead = false, hasWrite = false;
            for (int i = 0; i < renderNodeCount; i++)
            {
                var nodeRef = sortedRenderNodes[i];
                var node = nodeRef.RootRenderFeature.GetRenderNode(nodeRef.RenderNode);
                var effect = node.RenderEffect;
                // RootRenderFeatures that don't use RenderEffect (e.g. SpriteRenderFeature) leave
                // it null. Conservatively treat those as Mixed — we can't know their depth mode.
                if (effect == null) return RenderStageDepthAccess.Mixed;
                if (effect.WritesDepth) hasWrite = true;
                else hasRead = true;
                if (hasWrite && hasRead) return RenderStageDepthAccess.Mixed;
            }
            if (hasWrite) return RenderStageDepthAccess.Write;
            if (hasRead) return RenderStageDepthAccess.Read;
            return RenderStageDepthAccess.Mixed; // empty stage: nothing to pre-transition
        }

        private readonly struct DrawJob : Dispatcher.IBatchJob
        {
            public required RenderSystem RenderSystem { get; init; }
            public required RenderDrawContext RenderDrawContext { get; init; }
            public required RenderView RenderView { get; init; }
            public required RenderViewStage RenderViewStage { get; init; }
            public required int BatchSize { get; init; }
            public required int RenderNodeCount { get; init; }
            public required Texture DepthStencilBuffer { get; init; }
            public required int RenderTargetCount { get; init; }
            public required Viewport Viewport { get; init; }
            public required Rectangle Scissor { get; init; }
            public required DepthStencilAccess DepthStencilAccess { get; init; }

            public void Process(int start, int endExclusive)
            {
                var threadContext = RenderDrawContext.RenderContext.GetThreadContext();
                var renderNodes = RenderViewStage.SortedRenderNodes;
                for (int batchIndex = start; batchIndex < endExclusive; batchIndex++)
                {
                    using var _ = Profiler.Begin(DrawRenderFeatureChunksKey);
                    threadContext.CommandList.Reset();
                    threadContext.CommandList.ClearState();

                    // Transfer state to all command lists
                    scoped ReadOnlySpan<Texture> renderTargetsToSet = RenderSystem.renderTargets.AsSpan(0, RenderTargetCount);
                    threadContext.CommandList.SetRenderTargets(DepthStencilBuffer, renderTargetsToSet);
                    threadContext.CommandList.SetViewport(Viewport);
                    threadContext.CommandList.SetScissorRectangle(Scissor);
                    threadContext.CommandList.DepthStencilAccess = DepthStencilAccess;

                    // Closed also when a draw throws: a list left open would make the next Reset on this thread
                    // keep it, and the next frame would submit what this one recorded
                    try
                    {
                        var currentStart = BatchSize * batchIndex;
                        int currentEnd;

                        var nodesEndExclusive = int.Min(RenderNodeCount, currentStart + BatchSize);

                        for (; currentStart < nodesEndExclusive; currentStart = currentEnd)
                        {
                            var currentRenderFeature = renderNodes[currentStart].RootRenderFeature;
                            currentEnd = currentStart + 1;
                            while (currentEnd < nodesEndExclusive && renderNodes[currentEnd].RootRenderFeature == currentRenderFeature)
                            {
                                currentEnd++;
                            }

                            // Divide into task chunks for parallelism
                            currentRenderFeature.Draw(threadContext, RenderView, RenderViewStage, currentStart, currentEnd);
                        }
                    }
                    finally
                    {
                        RenderSystem.commandLists[batchIndex + 1] = threadContext.CommandList.Close();
                        RenderSystem.recordedBatches[batchIndex + 1] = true;
                    }
                }
            }
        }

        /// <summary>
        ///   The fewest render nodes one command list draws when a render stage is drawn in parallel.
        /// </summary>
        /// <remarks>
        ///   Each command list has a fixed GPU cost (on Direct3D 12 also a descriptor heap change), so a stage of a hundred
        ///   draws split into one list per processor was slower on the GPU and the CPU than a few lists of 64.
        /// </remarks>
        private const int MinRenderNodesPerBatch = 64;

        public void Draw(RenderDrawContext renderDrawContext, RenderView renderView, RenderStage renderStage)
        {
            using var _ = Profiler.Begin(DrawKey);
            // Sync point: draw (from now, we should execute with a graphics device context to perform rendering)

            // Look for the RenderViewStage corresponding to this RenderView | RenderStage combination
            var renderViewStage = RenderViewStage.Invalid;
            foreach (var currentRenderViewStage in renderView.RenderStages)
            {
                if (currentRenderViewStage.Index == renderStage.Index)
                {
                    renderViewStage = currentRenderViewStage;
                    break;
                }
            }

            if (renderViewStage.Index == -1)
            {
                throw new InvalidOperationException("Requested RenderView|RenderStage combination doesn't exist. Please add it to RenderView.RenderStages.");
            }

            using (Profiler.Begin(UpdateRenderViewsKey))
            {
                // Perform updates once per change of RenderView
                foreach (var renderFeature in RenderFeatures)
                {
                    renderFeature.Draw(renderDrawContext, renderView, renderViewStage);
                }
            }

            // Generate and execute draw jobs
            var renderNodes = renderViewStage.SortedRenderNodes;
            var renderNodeCount = renderViewStage.RenderNodes.Count;

            if (renderNodeCount == 0)
                return;

            // Stages with heterogeneous depth access can't be safely pre-transitioned on the main
            // CB before parallel worker dispatch (workers would race on the Write↔Read transition).
            // Run them sequentially on the main CB — no cross-CB race by construction.
            var stageDepthAccess = renderStage.DepthAccess;
            if (stageDepthAccess == RenderStageDepthAccess.Auto)
                stageDepthAccess = DetectStageDepthAccess(renderNodes, renderNodeCount);

            if (!GraphicsDevice.IsDeferred || stageDepthAccess == RenderStageDepthAccess.Mixed)
            {
                using (Profiler.Begin(DrawRootRenderFeaturesKey))
                {
                    int currentStart, currentEnd;
                    for (currentStart = 0; currentStart < renderNodeCount; currentStart = currentEnd)
                    {
                        var currentRenderFeature = renderNodes[currentStart].RootRenderFeature;
                        currentEnd = currentStart + 1;
                        while (currentEnd < renderNodeCount && renderNodes[currentEnd].RootRenderFeature == currentRenderFeature)
                        {
                            currentEnd++;
                        }

                        // Divide into task chunks for parallelism
                        currentRenderFeature.Draw(renderDrawContext, renderView, renderViewStage, currentStart, currentEnd);
                    }
                }
            }
            else
            {
                // Create at most one batch per processor, of at least MinRenderNodesPerBatch render nodes
                int batchCount = Math.Min(Dispatcher.MaxDegreeOfParallelism, (renderNodeCount + (MinRenderNodesPerBatch - 1)) / MinRenderNodesPerBatch);
                int batchSize = (renderNodeCount + (batchCount - 1)) / batchCount;
                batchCount = (renderNodeCount + (batchSize - 1)) / batchSize;

                var commandList = renderDrawContext.CommandList;

                // Remember state
                var depthStencilBuffer = commandList.DepthStencilBuffer;

                int renderTargetCount = commandList.RenderTargetCount;
                renderTargets ??= new Texture[CommandList.MaxRenderTargetCount];
                commandList.RenderTargets.CopyTo(renderTargets);

                var viewport = commandList.Viewport;
                var scissor = commandList.Scissor;

                // Pass-entry barriers on the main CB (single-threaded, submitted first). Worker CBs
                // that follow see the RT/depth layouts already at their target and issue no
                // transitions of their own. Depth transition follows the stage's declared access mode.
                for (int i = 0; i < renderTargetCount; i++)
                {
                    if (renderTargets[i] != null)
                        commandList.ResourceBarrierTransition(renderTargets[i], BarrierLayout.RenderTarget);
                }
                if (depthStencilBuffer != null)
                {
                    // stageDepthAccess here is Write or Read (Mixed was routed to the sequential branch above)
                    commandList.ResourceBarrierTransition(depthStencilBuffer,
                        stageDepthAccess == RenderStageDepthAccess.Read
                            ? BarrierLayout.DepthStencilRead
                            : BarrierLayout.DepthStencilWrite);
                }

                // Let command lists know the depth buffer stays readable during this stage, so the
                // depth attachment layout and descriptors can declare it (e.g. sampling the depth
                // while it stays bound)
                var depthStencilAccess = stageDepthAccess == RenderStageDepthAccess.Read
                    ? DepthStencilAccess.Read
                    : DepthStencilAccess.Write;
                commandList.DepthStencilAccess = depthStencilAccess;

                // Collect one command list per batch and the main one up to this point
                if (commandLists == null || (commandLists.Length < batchCount + 1))
                {
                    Array.Resize(ref commandLists, batchCount + 1);
                    Array.Resize(ref recordedBatches, batchCount + 1);
                }
                Array.Clear(recordedBatches, 0, batchCount + 1);
                commandLists[0] = commandList.Close();

                try
                {
                    Dispatcher.ForBatched(batchCount, new DrawJob
                    {
                        RenderSystem = this,
                        RenderDrawContext = renderDrawContext,
                        RenderView = renderView,
                        RenderViewStage = renderViewStage,
                        BatchSize = batchSize,
                        RenderNodeCount = renderNodeCount,
                        DepthStencilBuffer = depthStencilBuffer,
                        RenderTargetCount = renderTargetCount,
                        Viewport = viewport,
                        Scissor = scissor,
                        DepthStencilAccess = depthStencilAccess,
                    });
                }
                catch
                {
                    // ForBatched rethrows once the running jobs end, each with its list closed: submit them, so the lists go
                    // back to their pools, and open the frame's list again, or the caller's EndDraw records on a closed list
                    // and its error hides this one. Batches that never started recorded nothing.
                    int recordedCount = 1;
                    for (int i = 1; i <= batchCount; i++)
                    {
                        if (recordedBatches[i])
                            commandLists[recordedCount++] = commandLists[i];
                    }
                    GraphicsDevice.ExecuteCommandLists(recordedCount, commandLists);
                    commandList.Reset();
                    commandList.ClearState();
                    throw;
                }

                GraphicsDevice.ExecuteCommandLists(batchCount + 1, commandLists);

                commandList.Reset();
                commandList.ClearState();

                // Reapply previous state
                scoped ReadOnlySpan<Texture> renderTargetsToSet = renderTargets.AsSpan(0, renderTargetCount);
                commandList.SetRenderTargets(depthStencilBuffer, renderTargetsToSet);
                commandList.SetViewport(viewport);
                commandList.SetScissorRectangle(scissor);
            }
        }

        /// <summary>
        /// Initializes the render system.
        /// </summary>
        /// <param name="context">The render context.</param>
        public void Initialize(RenderContext context)
        {
            registry = context.Services;

            // Get graphics device service
            var graphicsDeviceService = Services.GetSafeServiceAs<IGraphicsDeviceService>();

            EffectSystem = Services.GetSafeServiceAs<EffectSystem>();

            // Be notified when a RenderObject is added or removed
            Views.CollectionChanged += Views_CollectionChanged;

            GraphicsDevice = graphicsDeviceService.GraphicsDevice;
            RenderContextOld = context;

            // Initializes existing render features
            foreach (var renderFeature in RenderFeatures)
            {
                renderFeature.Initialize(RenderContextOld);
            }
        }

        protected override void Destroy()
        {
            RenderFeatures.CollectionChanged -= RenderFeatures_CollectionChanged;
            Views.CollectionChanged -= Views_CollectionChanged;
            RenderStages.CollectionChanged -= RenderStages_CollectionChanged;

            foreach (var renderFeature in RenderFeatures)
            {
                renderFeature.Dispose();
            }

            base.Destroy();
        }

        /// <summary>
        /// Reset render objects and features. Should be called at beginning of Extract phase.
        /// </summary>
        public void Reset()
        {
            FrameCounter++;

            try
            {
                // Clear render features node lists
                foreach (var renderFeature in RenderFeatures)
                {
                    renderFeature.Reset();
                }
            }
            finally
            {
                // Clear views
                foreach (var view in Views)
                {
                    // Clear nodes
                    view.RenderObjects?.Clear(false);

                    foreach (var renderViewFeature in view.Features)
                    {
                        renderViewFeature.RenderNodes?.Clear(true);
                        renderViewFeature.ViewObjectNodes?.Clear(true);
                        renderViewFeature.Layouts?.Clear(false);
                    }

                    foreach (var renderViewStage in view.RenderStages)
                    {
                        // Slow clear, since type contains references
                        renderViewStage.RenderNodes?.Clear(false);
                        renderViewStage.SortedRenderNodes?.Clear();

                        if (renderViewStage.RenderNodes != null) renderNodePool.Release(renderViewStage.RenderNodes);
                        if (renderViewStage.SortedRenderNodes != null) sortedRenderNodePool.Release(renderViewStage.SortedRenderNodes);
                    }

                    // Clear view stages
                    view.RenderStages?.Clear();
                }

                // Clear views
                Views?.Clear();
            }
        }

        /// <summary>
        /// Adds a <see cref="RenderObject"/> to the rendering.
        /// </summary>
        /// An appropriate <see cref="RootRenderFeature"/> will be found and the object will be initialized with it.
        /// If nothing could be found, <see cref="RenderObject.RenderFeature"/> will be null.
        /// <param name="renderObject"></param>
        public void AddRenderObject(RenderObject renderObject)
        {
            List<RootRenderFeature> renderFeatures;

            if (renderFeaturesByType.TryGetValue(renderObject.GetType(), out renderFeatures))
            {
                // Try each available compatible render feature
                foreach (var renderFeature in renderFeatures)
                {
                    if (renderFeature.TryAddRenderObject(renderObject))
                        break;
                }
            }
        }

        /// <summary>
        /// Removes a <see cref="RenderObject"/> from the rendering.
        /// </summary>
        /// <param name="renderObject"></param>
        public void RemoveRenderObject(RenderObject renderObject)
        {
            var renderFeature = renderObject.RenderFeature;
            renderFeature?.RemoveRenderObject(renderObject);
        }

        private void PrepareDataArrays()
        {
            using var _ = Profiler.Begin(PrepareDataArraysKey);
            // Also do it for each render feature
            foreach (var renderFeature in RenderFeatures)
            {
                renderFeature.PrepareDataArrays();
            }
        }

        private void RenderStages_CollectionChanged(object sender, ref FastTrackingCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    ((RenderStage)e.Item).Index = e.Index;
                    break;
            }
        }

        private void RenderFeatures_CollectionChanged(object sender, ref FastTrackingCollectionChangedEventArgs e)
        {
            var renderFeature = (RootRenderFeature)e.Item;

            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                {
                    renderFeature.Index = e.Index;
                    renderFeature.RenderSystem = this;

                    if (RenderContextOld != null)
                        renderFeature.Initialize(RenderContextOld);

                    renderFeature.RenderStageSelectors.CollectionChanged += RenderStageSelectors_CollectionChanged;

                    List<RootRenderFeature> renderFeatures;
                    if (!renderFeaturesByType.TryGetValue(renderFeature.SupportedRenderObjectType, out renderFeatures))
                        renderFeaturesByType.Add(renderFeature.SupportedRenderObjectType, renderFeatures = new List<RootRenderFeature>());

                    renderFeatures.Add(renderFeature);
                    break;
                }
                case NotifyCollectionChangedAction.Remove:
                {
                    renderFeature.RenderStageSelectors.CollectionChanged -= RenderStageSelectors_CollectionChanged;

                    List<RootRenderFeature> renderFeatures;
                    if (renderFeaturesByType.TryGetValue(renderFeature.SupportedRenderObjectType, out renderFeatures))
                    {
                        renderFeatures.Remove(renderFeature);
                        if (renderFeatures.Count == 0)
                            renderFeaturesByType.Remove(renderFeature.SupportedRenderObjectType);
                    }
                    renderFeature.Unload();
                    break;
                }
            }
        }

        private void RenderStageSelectors_CollectionChanged(object sender, ref FastTrackingCollectionChangedEventArgs e)
        {
            RenderStageSelectorsChanged?.Invoke();
        }

        private void Views_CollectionChanged(object sender, ref FastTrackingCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    ((RenderView)e.Item).Index = e.Index;
                    break;
            }
        }

        private class ExtractThreadLocals
        {
            public readonly ConcurrentCollectorCache<ViewObjectNodeReference> ViewFeatureObjectNodeCache = new ConcurrentCollectorCache<ViewObjectNodeReference>(16);
            public readonly ConcurrentCollectorCache<RenderNodeReference> ViewFeatureRenderNodeCache = new ConcurrentCollectorCache<RenderNodeReference>(16);
            public readonly ConcurrentCollectorCache<RenderNodeFeatureReference> ViewStageRenderNodeCache = new ConcurrentCollectorCache<RenderNodeFeatureReference>(16);

            public void Flush()
            {
                ViewFeatureObjectNodeCache.Flush();
                ViewFeatureRenderNodeCache.Flush();
                ViewStageRenderNodeCache.Flush();
            }
        }

        private class PrepareThreadLocals
        {
            public SortKey[] SortKeys;
        }

        private class RenderNodeFeatureReferenceComparer : IComparer<RenderNodeFeatureReference>
        {
            public static readonly RenderNodeFeatureReferenceComparer Default = new RenderNodeFeatureReferenceComparer();

            public int Compare(RenderNodeFeatureReference x, RenderNodeFeatureReference y)
            {
                return x.RootRenderFeature.Index - y.RootRenderFeature.Index;
            }
        }

        private class RenderObjectFeatureComparer : IComparer<RenderObject>
        {
            public static readonly RenderObjectFeatureComparer Default = new RenderObjectFeatureComparer();

            public int Compare(RenderObject x, RenderObject y)
            {
                return x.RenderFeature.Index - y.RenderFeature.Index;
            }
        }
    }
}
