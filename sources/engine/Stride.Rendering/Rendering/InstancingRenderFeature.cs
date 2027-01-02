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
        public Matrix4x4[] WorldMatrices;
        public Matrix4x4[] WorldInverseMatrices;

        // GPU buffers
        public bool BuffersManagedByUser;
        public Buffer InstanceWorldBuffer;
        public Buffer InstanceWorldInverseBuffer;
        public RenderInstancing Source;
    }

    public class InstancingRenderFeature : SubRenderFeature
    {
        [DataMemberIgnore]
        public static readonly PropertyKey<Dictionary<RenderModel, RenderInstancing>> ModelToInstancingMap = new PropertyKey<Dictionary<RenderModel, RenderInstancing>>("InstancingRenderFeature.ModelToInstancingMap", typeof(InstancingRenderFeature));

        private static readonly ProfilingKey PrepareEffectPermutationsKey = new ProfilingKey("InstancingRenderFeature.PrepareEffectPermutations");

        private StaticObjectPropertyKey<InstancingData> renderObjectInstancingDataInfoKey;

        private StaticObjectPropertyKey<RenderEffect> renderEffectKey;
        private LogicalGroupReference instancingResourceGroupKey;
        private LogicalGroupReference instanceIndicesResourceGroupKey;

        // The list 0, 1, 2... of the draws without per-instance LOD
        private Buffer<uint> sequentialIndexBuffer;

        // The indices of one level, before their upload
        private uint[] levelIndices = [];

        private Dictionary<Buffer, bool> bufferUploaded = new Dictionary<Buffer, bool>();

        /// <inheritdoc/>
        protected override void InitializeCore()
        {
            renderObjectInstancingDataInfoKey = RootRenderFeature.RenderData.CreateStaticObjectKey<InstancingData>();
            renderEffectKey = ((RootEffectRenderFeature)RootRenderFeature).RenderEffectKey;
            instancingResourceGroupKey = ((RootEffectRenderFeature)RootRenderFeature).CreateDrawLogicalGroup("Instancing");
            instanceIndicesResourceGroupKey = ((RootEffectRenderFeature)RootRenderFeature).CreateDrawLogicalGroup("InstanceIndices");
        }

        /// <inheritdoc/>
        protected override void Destroy()
        {
            sequentialIndexBuffer?.Dispose();
            sequentialIndexBuffer = null;
            base.Destroy();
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
                    instancingData.Source = renderInstancing;

                    bufferUploaded[renderInstancing.InstanceWorldBuffer] = renderInstancing.BuffersManagedByUser;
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
            int maxInstanceCount = 0;

            // Also for the objects that no view sees, whose views are the stale ones
            foreach (var renderObject in RootRenderFeature.RenderObjects)
            {
                if (renderObject is RenderMesh mesh)
                    mesh.RenderModel?.Instancing?.DisposeStaleViews(frame);
            }

            // Upload buffers data per visible render object: Extract does not update the data of the others
            foreach (var objectNodeReference in RootRenderFeature.ObjectNodeReferences)
            {
                if (instancingResourceGroupKey.Index < 0)
                    continue;

                var renderMesh = RootRenderFeature.GetObjectNode(objectNodeReference).RenderObject as RenderMesh;
                if (renderMesh == null)
                    continue;

                ref var instancingData = ref renderObjectInstancingData[renderMesh.StaticObjectNode];
                maxInstanceCount = Math.Max(maxInstanceCount, instancingData.InstanceCount);

                if (instancingData.InstanceCount <= 0 || instancingData.BuffersManagedByUser || !bufferUploaded.TryGetValue(instancingData.InstanceWorldBuffer, out var uploaded) || uploaded)
                    continue;

                // A buffer keeps what was written into it last, so matrices that did not change since are not uploaded again. Version 0 means that nobody counts the changes.
                bufferUploaded[instancingData.InstanceWorldBuffer] = true;
                var source = instancingData.Source;
                if (source.Version != 0 && source.UploadedVersion == source.Version)
                    continue;

                SetBufferData(context.CommandList, instancingData.InstanceWorldBuffer, instancingData.WorldMatrices, instancingData.InstanceCount);
                SetBufferData(context.CommandList, instancingData.InstanceWorldInverseBuffer, instancingData.WorldInverseMatrices, instancingData.InstanceCount);
                source.UploadedVersion = source.Version;
            }

            GrowSequentialIndexBuffer(context.GraphicsDevice, maxInstanceCount);

            // Assign buffers to render node
            foreach (var renderNode in ((RootEffectRenderFeature)RootRenderFeature).RenderNodes)
            {
                var perDrawLayout = renderNode.RenderEffect.Reflection?.PerDrawLayout;
                if (perDrawLayout == null)
                    continue;

                if (instancingResourceGroupKey.Index < 0)
                    continue;

                var group = perDrawLayout.GetLogicalGroup(instancingResourceGroupKey);
                var indicesGroup = perDrawLayout.GetLogicalGroup(instanceIndicesResourceGroupKey);
                if (group.DescriptorEntryStart == -1 || indicesGroup.DescriptorEntryStart == -1)
                    continue;
                
                var renderMesh = renderNode.RenderObject as RenderMesh;
                if (renderMesh == null)
                    continue;

                ref var instancingData = ref renderObjectInstancingData[renderMesh.StaticObjectNode];

                if (instancingData.InstanceCount > 0)
                {
                    var indexBuffer = sequentialIndexBuffer;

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
                            Upload(context, entry);
                            entry.UploadedFrame = frame;
                        }
                        indexBuffer = entry.IndexBuffers[level];
                    }

                    renderNode.Resources.DescriptorSet.SetShaderResourceView(group.DescriptorEntryStart, instancingData.InstanceWorldBuffer);
                    renderNode.Resources.DescriptorSet.SetShaderResourceView(group.DescriptorEntryStart + 1, instancingData.InstanceWorldInverseBuffer);
                    renderNode.Resources.DescriptorSet.SetShaderResourceView(indicesGroup.DescriptorEntryStart, indexBuffer);
                }
            }
        }

        // The capacity doubles, so that a growing instance count does not create a buffer every frame
        private void GrowSequentialIndexBuffer(GraphicsDevice graphicsDevice, int count)
        {
            if (count == 0 || (sequentialIndexBuffer != null && sequentialIndexBuffer.ElementCount >= count))
                return;

            var indices = new uint[BitOperations.RoundUpToPowerOf2((uint)count)];
            for (int i = 0; i < indices.Length; i++)
                indices[i] = (uint)i;

            sequentialIndexBuffer?.Dispose();
            sequentialIndexBuffer = Buffer.New(graphicsDevice, indices, BufferFlags.ShaderResource | BufferFlags.StructuredBuffer, CpuAccess.None);
        }

        // Writes the indices of the instances of each level into the buffer of that level
        private void Upload(RenderDrawContext context, RenderInstancing.ViewInstances entry)
        {
            var counts = entry.Counts;
            if (entry.IndexBuffers.Length < counts.Length)
                Array.Resize(ref entry.IndexBuffers, counts.Length);

            for (int level = 0; level < counts.Length; level++)
            {
                int count = counts[level];
                if (count == 0)
                    continue;

                var indexBuffer = entry.IndexBuffers[level];
                if (indexBuffer == null || indexBuffer.ElementCount < count)
                {
                    indexBuffer?.Dispose();

                    int capacity = (int)BitOperations.RoundUpToPowerOf2((uint)count);
                    // Not CpuAccess.Write, although written each frame: Direct3D 12 creates a new native buffer for each write of such a buffer
                    indexBuffer = Buffer.New<uint>(context.GraphicsDevice, capacity, BufferFlags.ShaderResource | BufferFlags.StructuredBuffer, CpuAccess.None);
                    entry.IndexBuffers[level] = indexBuffer;
                }

                if (levelIndices.Length < count)
                    levelIndices = new uint[BitOperations.RoundUpToPowerOf2((uint)count)];

                int index = 0;
                for (int i = 0; i < entry.InstanceCount; i++)
                {
                    if (entry.Levels[i] == level)
                        levelIndices[index++] = (uint)i;
                }

                SetBufferData(context.CommandList, indexBuffer, levelIndices, count);
                context.CommandList.ResourceBarrierTransition(indexBuffer, BarrierLayout.ShaderResource);
            }
        }
    }
}
