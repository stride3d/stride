// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Tebjan Halm
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Core.Threading;
using Stride.Graphics;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering
{
    public struct InstancingData 
    {
        public int InstanceCount;
        public int ModelTransformUsage;

        // Data
        public Matrix[] WorldMatrices;
        public Matrix[] WorldInverseMatrices;

        // GPU buffers
        public bool BuffersManagedByUser;
        public Buffer InstanceWorldBuffer;
        public Buffer InstanceWorldInverseBuffer;
    }

    public class InstancingRenderFeature : SubRenderFeature
    {
        [DataMemberIgnore]
        public static readonly PropertyKey<Dictionary<RenderModel, RenderInstancing>> ModelToInstancingMap = new PropertyKey<Dictionary<RenderModel, RenderInstancing>>("InstancingRenderFeature.ModelToInstancingMap", typeof(InstancingRenderFeature));

        private static readonly ProfilingKey PrepareEffectPermutationsKey = new ProfilingKey("InstancingRenderFeature.PrepareEffectPermutations");

        private StaticObjectPropertyKey<InstancingData> renderObjectInstancingDataInfoKey;

        private StaticObjectPropertyKey<RenderEffect> renderEffectKey;
        private LogicalGroupReference instancingResourceGroupKey;

        private Dictionary<Buffer, bool> bufferUploaded = new Dictionary<Buffer, bool>();

        // Scratch arrays to pack the matrices of per-instance LOD by level
        private Matrix[] levelWorldMatrices = [];
        private Matrix[] levelWorldInverseMatrices = [];
        private int[] levelEnds = [];

        /// <inheritdoc/>
        protected override void InitializeCore()
        {
            renderObjectInstancingDataInfoKey = RootRenderFeature.RenderData.CreateStaticObjectKey<InstancingData>();
            renderEffectKey = ((RootEffectRenderFeature)RootRenderFeature).RenderEffectKey;
            instancingResourceGroupKey = ((RootEffectRenderFeature)RootRenderFeature).CreateDrawLogicalGroup("Instancing");
        }

        /// <inheritdoc/>
        public override void Extract()
        {
            if ((Context.VisibilityGroup == null) || (!Context.VisibilityGroup.Tags.TryGetValue(ModelToInstancingMap, out var modelToInstancingMap)))
                return;

            var renderObjectInstancingData = RootRenderFeature.RenderData.GetData(renderObjectInstancingDataInfoKey);
            bufferUploaded.Clear();

            foreach (var objectNodeReference in RootRenderFeature.ObjectNodeReferences)
            {
                var objectNode = RootRenderFeature.GetObjectNode(objectNodeReference);
                var renderMesh = objectNode.RenderObject as RenderMesh;
                if (renderMesh == null)
                    continue;

                var renderModel = renderMesh.RenderModel;
                if (renderModel == null)
                    continue;

                if (!modelToInstancingMap.TryGetValue(renderModel, out var renderInstancing))
                {
                    renderMesh.InstanceCount = 0;
                    continue;
                }

                ref var instancingData = ref renderObjectInstancingData[renderMesh.StaticObjectNode];

                // Instancing data
                if (renderInstancing.InstanceCount > 0)
                {
                    instancingData.InstanceCount = renderInstancing.InstanceCount;
                    instancingData.ModelTransformUsage = renderInstancing.ModelTransformUsage;
                    instancingData.BuffersManagedByUser = renderInstancing.BuffersManagedByUser;
                    instancingData.WorldMatrices = renderInstancing.WorldMatrices;
                    instancingData.WorldInverseMatrices = renderInstancing.WorldInverseMatrices;
                    instancingData.InstanceWorldBuffer = renderInstancing.InstanceWorldBuffer;
                    instancingData.InstanceWorldInverseBuffer = renderInstancing.InstanceWorldInverseBuffer;

                    // With per-instance LOD, the views draw from the buffers of their levels and not from these
                    bufferUploaded[renderInstancing.InstanceWorldBuffer] = renderInstancing.BuffersManagedByUser || renderModel.UsesInstanceLod;
                }
                else
                {
                    instancingData.InstanceCount = 0;
                } 
                
                // Update instance count on mesh
                renderMesh.InstanceCount = instancingData.InstanceCount;
            }
        }

        private static void SetBufferData<TData>(CommandList commandList, Buffer buffer, TData[] fromData, int elementCount) where TData : unmanaged
        {
            buffer.SetData(commandList, (ReadOnlySpan<TData>)fromData.AsSpan(0, Math.Min(elementCount, fromData.Length)));
        }

        public override void PrepareEffectPermutations(RenderDrawContext context)
        {
            using var _ = Profiler.Begin(PrepareEffectPermutationsKey);
            var renderObjectInstancingData = RootRenderFeature.RenderData.GetData(renderObjectInstancingDataInfoKey);

            var renderEffects = RootRenderFeature.RenderData.GetData(renderEffectKey);
            int effectSlotCount = ((RootEffectRenderFeature)RootRenderFeature).EffectPermutationSlotCount;

            Dispatcher.ForBatched(RootRenderFeature.RenderObjects.Count, new PrepareEffectPermutationJob
            {
                RenderSystem = RenderSystem,
                RenderObjects = RootRenderFeature.RenderObjects,
                InstancingData = renderObjectInstancingData,
                RenderEffects = renderEffects,
                EffectSlotCount = effectSlotCount,
            });
        }

        private readonly struct PrepareEffectPermutationJob : Dispatcher.IBatchJob
        {
            public required RenderSystem RenderSystem { get; init; }
            public required List<RenderObject> RenderObjects { get; init; }
            public required StaticObjectPropertyData<InstancingData> InstancingData { get; init; }
            public required StaticObjectPropertyData<RenderEffect> RenderEffects { get; init; }
            public required int EffectSlotCount { get; init; }

            public void Process(int start, int endExclusive)
            {
                foreach (var renderObject in CollectionsMarshal.AsSpan(RenderObjects)[start..endExclusive])
                {
                    var renderMesh = (RenderMesh)renderObject;
                    var staticObjectNode = renderMesh.StaticObjectNode;
                    var instancingData = InstancingData[staticObjectNode];

                    for (int i = 0; i < EffectSlotCount; i++)
                    {
                        var staticEffectObjectNode = staticObjectNode * EffectSlotCount + i;
                        var renderEffect = RenderEffects[staticEffectObjectNode];

                        // Skip effects not used during this frame
                        if (renderEffect == null || !renderEffect.IsUsedDuringThisFrame(RenderSystem))
                            continue;

                        if (instancingData.InstanceCount > 0)
                        {
                            renderEffect.EffectValidator.ValidateParameter(StrideEffectBaseKeys.ModelTransformUsage, instancingData.ModelTransformUsage);
                            renderEffect.EffectValidator.ValidateParameter(StrideEffectBaseKeys.HasInstancing, instancingData.InstanceCount > 0); 
                        }
                    }
                }
            }
        }

        /// <inheritdoc/>
        public unsafe override void Prepare(RenderDrawContext context)
        {
            var renderObjectInstancingData = RootRenderFeature.RenderData.GetData(renderObjectInstancingDataInfoKey);

            int frame = RenderSystem.FrameCounter;

            // Upload buffers data per render object
            foreach (var renderObject in RootRenderFeature.RenderObjects)
            {
                if (instancingResourceGroupKey.Index < 0)
                    continue;

                var renderMesh = renderObject as RenderMesh;
                if (renderMesh == null)
                    continue;

                renderMesh.RenderModel?.Instancing?.DisposeStaleViews(frame);

                ref var instancingData = ref renderObjectInstancingData[renderMesh.StaticObjectNode];

                if (instancingData.InstanceCount <= 0 || instancingData.BuffersManagedByUser || !bufferUploaded.TryGetValue(instancingData.InstanceWorldBuffer, out var uploaded) || uploaded)
                    continue;

                SetBufferData(context.CommandList, instancingData.InstanceWorldBuffer, instancingData.WorldMatrices, instancingData.InstanceCount);
                SetBufferData(context.CommandList, instancingData.InstanceWorldInverseBuffer, instancingData.WorldInverseMatrices, instancingData.InstanceCount);

                bufferUploaded[instancingData.InstanceWorldBuffer] = true;
            }

            // Assign buffers to render node
            foreach (var renderNode in ((RootEffectRenderFeature)RootRenderFeature).RenderNodes)
            {
                var perDrawLayout = renderNode.RenderEffect.Reflection?.PerDrawLayout;
                if (perDrawLayout == null)
                    continue;

                if (instancingResourceGroupKey.Index < 0)
                    continue;

                var group = perDrawLayout.GetLogicalGroup(instancingResourceGroupKey);
                if (group.DescriptorEntryStart == -1)
                    continue;
                
                var renderMesh = renderNode.RenderObject as RenderMesh;
                if (renderMesh == null)
                    continue;

                ref var instancingData = ref renderObjectInstancingData[renderMesh.StaticObjectNode];

                if (instancingData.InstanceCount > 0)
                {
                    var worldBuffer = instancingData.InstanceWorldBuffer;
                    var worldInverseBuffer = instancingData.InstanceWorldInverseBuffer;

                    var renderModel = renderMesh.RenderModel;
                    if (renderModel.UsesInstanceLod)
                    {
                        var instancing = renderModel.Instancing;
                        var lodView = renderNode.RenderView.LodView ?? renderNode.RenderView;
                        var entry = instancing.GetViewInstances(lodView);
                        int level = renderMesh.Mesh.LodLevel;
                        // A view draws nothing for a level without instances
                        if (entry == null || level >= entry.Counts.Length || entry.Counts[level] == 0)
                            continue;

                        if (entry.UploadedFrame != frame)
                        {
                            Upload(context, instancing, entry);
                            entry.UploadedFrame = frame;
                        }
                        worldBuffer = entry.WorldBuffers[level];
                        worldInverseBuffer = entry.WorldInverseBuffers[level];
                    }

                    renderNode.Resources.DescriptorSet.SetShaderResourceView(group.DescriptorEntryStart, worldBuffer);
                    renderNode.Resources.DescriptorSet.SetShaderResourceView(group.DescriptorEntryStart + 1, worldInverseBuffer);
                }
            }
        }

        // Packs the matrices of the instances of each level into the buffers of that level
        private void Upload(RenderDrawContext context, RenderInstancing instancing, RenderInstancing.ViewInstances entry)
        {
            var counts = entry.Counts;
            if (levelEnds.Length < counts.Length)
                levelEnds = new int[counts.Length];

            // First the start of each level, which moves to its end as the instances are written
            int drawnCount = 0;
            for (int level = 0; level < counts.Length; level++)
            {
                levelEnds[level] = drawnCount;
                drawnCount += counts[level];
            }

            if (levelWorldMatrices.Length < drawnCount)
            {
                levelWorldMatrices = new Matrix[BitOperations.RoundUpToPowerOf2((uint)drawnCount)];
                levelWorldInverseMatrices = new Matrix[levelWorldMatrices.Length];
            }

            for (int i = 0; i < entry.InstanceCount; i++)
            {
                int level = entry.Levels[i];
                if (level == RenderModel.CulledLevel)
                    continue;

                int index = levelEnds[level]++;
                levelWorldMatrices[index] = instancing.WorldMatrices[i];
                levelWorldInverseMatrices[index] = instancing.WorldInverseMatrices[i];
            }

            if (entry.WorldBuffers.Length < counts.Length)
            {
                Array.Resize(ref entry.WorldBuffers, counts.Length);
                Array.Resize(ref entry.WorldInverseBuffers, counts.Length);
            }

            for (int level = 0; level < counts.Length; level++)
            {
                int count = counts[level];
                if (count == 0)
                    continue;

                var worldBuffer = entry.WorldBuffers[level];
                if (worldBuffer == null || worldBuffer.ElementCount < count)
                {
                    worldBuffer?.Dispose();
                    entry.WorldInverseBuffers[level]?.Dispose();

                    int capacity = (int)BitOperations.RoundUpToPowerOf2((uint)count);
                    entry.WorldBuffers[level] = CreateMatrixBuffer(context.GraphicsDevice, capacity);
                    entry.WorldInverseBuffers[level] = CreateMatrixBuffer(context.GraphicsDevice, capacity);
                }

                int start = levelEnds[level] - count;
                ReadOnlySpan<Matrix> worldMatrices = levelWorldMatrices.AsSpan(start, count);
                ReadOnlySpan<Matrix> worldInverseMatrices = levelWorldInverseMatrices.AsSpan(start, count);
                entry.WorldBuffers[level].SetData(context.CommandList, worldMatrices);
                entry.WorldInverseBuffers[level].SetData(context.CommandList, worldInverseMatrices);
            }
        }

        private static Buffer<Matrix> CreateMatrixBuffer(GraphicsDevice graphicsDevice, int elementCount)
        {
            return Buffer.New<Matrix>(graphicsDevice, elementCount, BufferFlags.ShaderResource | BufferFlags.StructuredBuffer, GraphicsResourceUsage.Dynamic);
        }
    }
}
