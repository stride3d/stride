// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Tebjan Halm
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Stride.Core.Annotations;
using Stride.Core.Extensions;
using Stride.Core.Mathematics;
using Stride.Core.Threading;
using Stride.Graphics;
using Stride.Rendering;
using Buffer = Stride.Graphics.Buffer;
using System.Numerics;

namespace Stride.Engine.Processors
{
    public class InstancingProcessor : EntityProcessor<InstancingComponent, InstancingProcessor.InstancingData>, IEntityComponentRenderProcessor
    {
        private readonly Dictionary<RenderModel, RenderInstancing> modelInstancingMap = new Dictionary<RenderModel, RenderInstancing>();
        // The model render processor of this processor's visibility group
        private ModelRenderProcessor modelRenderProcessor;
        // ComponentDatas in a list, so that Draw can split it into batches
        private readonly List<(InstancingComponent Component, InstancingData Data)> instancingList = new();
        // Whether a component waits for its render model, which its group's model render processor has not made yet
        private bool hasUnmappedComponents;

        public class InstancingData
        {
            public TransformComponent TransformComponent;
            public ModelComponent ModelComponent;
            public RenderModel RenderModel;
            public RenderInstancing RenderInstancing = new RenderInstancing();
            // The instancing whose version RenderInstancing holds
            internal IInstancing Instancing;
            // The sphere of the meshes of each node, to compute the instance spheres with PostMultiply
            internal readonly List<(int NodeIndex, Matrix4x4 World, BoundingSphere Sphere)> NodeSpheres = new();
        }

        public InstancingProcessor()
            : base(typeof(TransformComponent), typeof(ModelComponent)) // Requires TransformComponent and ModelComponent
        {
            // After the ModelRenderProcessor of every group (order 0), whose render meshes this processor widens by the instances
            Order = 100;
        }

        public VisibilityGroup VisibilityGroup { get; set; }

        public override void Draw(RenderContext context)
        {
            if (hasUnmappedComponents)
                MapUnmappedComponents();

            // Process the components
            Dispatcher.ForBatched(instancingList.Count, new UpdateInstancingJob { Processor = this, Context = context });
        }

        private void MapUnmappedComponents()
        {
            hasUnmappedComponents = false;
            foreach (var (_, data) in instancingList)
            {
                if (data.RenderModel == null && !TryMapRenderModel(data))
                    hasUnmappedComponents = true;
            }
        }

        /// <summary>
        /// Maps the render model of <paramref name="data"/>'s model component, as the model render processor of this
        /// processor's visibility group made it, to the component's instancing.
        /// </summary>
        /// <returns><c>false</c> when that render model does not exist yet.</returns>
        private bool TryMapRenderModel(InstancingData data)
        {
            if (data.ModelComponent == null)
                return true;

            var processor = GetModelRenderProcessor();
            if (processor == null || !processor.RenderModels.TryGetValue(data.ModelComponent, out var renderModel))
                return false;

            modelInstancingMap[renderModel] = data.RenderInstancing;
            renderModel.Instancing = data.RenderInstancing;
            data.RenderModel = renderModel;
            return true;
        }

        private ModelRenderProcessor GetModelRenderProcessor()
        {
            if (modelRenderProcessor == null)
            {
                foreach (var processor in EntityManager.Processors)
                {
                    if (processor is ModelRenderProcessor candidate && candidate.VisibilityGroup == VisibilityGroup)
                    {
                        modelRenderProcessor = candidate;
                        break;
                    }
                }
            }
            return modelRenderProcessor;
        }

        private readonly struct UpdateInstancingJob : Dispatcher.IBatchJob
        {
            public required InstancingProcessor Processor { get; init; }
            public required RenderContext Context { get; init; }

            public void Process(int start, int endExclusive)
            {
                foreach (var (instancingComponent, instancingData) in CollectionsMarshal.AsSpan(Processor.instancingList)[start..endExclusive])
                {
                    Processor.UpdateInstancing(instancingComponent, instancingData);
                    TransferData(Context, instancingComponent, instancingData);
                    UpdateInstanceSpheres(instancingData);
                }
            }
        }

        private static void TransferData(RenderContext context, InstancingComponent instancingComponent, InstancingData instancingData)
        {
            var renderInstancing = instancingData.RenderInstancing;
            var instancing = instancingComponent.Type;

            // The versions of two instancings do not compare, so one that replaced another is uploaded
            if (instancingData.Instancing != instancing)
            {
                instancingData.Instancing = instancing;
                renderInstancing.UploadedVersion = -1;
            }

            // Get final instance count
            var instanceCount = instancingComponent.Enabled ? instancing.InstanceCount : 0;
            renderInstancing.InstanceCount = instanceCount;
            renderInstancing.ModelTransformUsage = (int)instancing.ModelTransformUsage;

            if (renderInstancing.InstanceCount > 0)
            {
                if (instancing is InstancingUserArray instancingUserArray)
                {
                    renderInstancing.BuffersManagedByUser = false;
                    renderInstancing.WorldMatrices = instancingUserArray.WorldMatrices;
                    renderInstancing.WorldInverseMatrices = instancingUserArray.WorldInverseMatrices;
                    renderInstancing.Version = instancingUserArray.Version;

                    if (renderInstancing.InstanceWorldBuffer == null || renderInstancing.InstanceWorldBuffer.ElementCount < instanceCount)
                    {
                        renderInstancing.InstanceWorldBuffer?.Dispose();
                        renderInstancing.InstanceWorldInverseBuffer?.Dispose();

                        renderInstancing.InstanceWorldBuffer = CreateMatrixBuffer(context.GraphicsDevice, instanceCount);
                        renderInstancing.InstanceWorldInverseBuffer = CreateMatrixBuffer(context.GraphicsDevice, instanceCount);
                        renderInstancing.UploadedVersion = -1;
                    }

                }
                else if (instancing is InstancingUserBuffer instancingUserBuffer)
                {
                    renderInstancing.BuffersManagedByUser = true;
                    renderInstancing.InstanceWorldBuffer = instancingUserBuffer.InstanceWorldBuffer;
                    renderInstancing.InstanceWorldInverseBuffer = instancingUserBuffer.InstanceWorldInverseBuffer;
                }
            }
        }

        private static Buffer<Matrix4x4> CreateMatrixBuffer(GraphicsDevice graphicsDevice, int elementCount)
        {
            return Buffer.New<Matrix4x4>(graphicsDevice, elementCount, BufferFlags.ShaderResource | BufferFlags.StructuredBuffer, CpuAccess.Write);
        }

        private void UpdateInstancing(InstancingComponent instancingComponent, InstancingData instancingData)
        {
            if (instancingComponent.Enabled && instancingComponent.Type != null)
            {
                var instancing = instancingComponent.Type;

                // Calculate inverse world and bounding box
                instancing.Update();

                var modelComponent = instancingData.ModelComponent;
                var renderModel = instancingData.RenderModel;
                // A model set to null leaves the render model's meshes in place until a model is set again
                if (modelComponent != null && modelComponent.Enabled && renderModel?.Model != null && renderModel.Meshes != null && instancing.InstanceCount > 0)
                {
                    // Bounding box: the render meshes of this group's render model take the mesh box widened by the instances. The
                    // model component's own box (MeshInfo.BoundingBox) stays as its transform computed it, so a scene instance with
                    // several visibility groups, an instancing processor each, widens a mesh once per group and not once per processor.
                    for (int sourceMeshIndex = 0; sourceMeshIndex < renderModel.Materials.Length; sourceMeshIndex++)
                    {
                        var mesh = renderModel.Model.Meshes[sourceMeshIndex];
                        var meshInfo = modelComponent.MeshInfos[sourceMeshIndex];

                        // This must reflect the transformations in the shaders
                        // This is currently not entirely correct, it ignores cases with extreme scalings
                        var boundingBox = instancing.ModelTransformUsage switch
                        {
                            ModelTransformUsage.Ignore => BoundingBoxIgnoreWorld(instancingData, instancing, meshInfo, mesh),
                            ModelTransformUsage.PreMultiply => BoundingBoxPreMultiplyWorld(instancing, meshInfo),
                            ModelTransformUsage.PostMultiply => BoundingBoxPostMultiplyWorld(instancingData, instancing, meshInfo),
                            _ => meshInfo.BoundingBox,
                        };

                        // Note: indices in RenderModel.Meshes and Model.Meshes are different (due to multipass materials)
                        var renderBoundingBox = new BoundingBoxExt(boundingBox);
                        var meshIndex = renderModel.Materials[sourceMeshIndex].MeshStartIndex;
                        for (int pass = 0; pass < renderModel.Materials[sourceMeshIndex].MeshCount; ++pass, ++meshIndex)
                            renderModel.Meshes[meshIndex].BoundingBox = renderBoundingBox;
                    }
                }
            }
        }

        // The views pick the LOD level of each instance from its sphere
        private static void UpdateInstanceSpheres(InstancingData instancingData)
        {
            var renderModel = instancingData.RenderModel;
            // A model set to null has no LOD levels to pick from
            if (renderModel?.Model == null || renderModel.Meshes == null || renderModel.Meshes.Length == 0 || !renderModel.UsesInstanceLod)
                return;

            var renderInstancing = instancingData.RenderInstancing;
            int instanceCount = renderInstancing.InstanceCount;
            if (renderInstancing.InstanceSpheres == null || renderInstancing.InstanceSpheres.Length < instanceCount)
                renderInstancing.InstanceSpheres = new BoundingSphere[instanceCount];

            var modelComponent = instancingData.ModelComponent;
            var usage = (ModelTransformUsage)renderInstancing.ModelTransformUsage;

            // This must reflect the transformations in the shaders
            var worldMatrices = renderInstancing.WorldMatrices;
            var instanceSpheres = renderInstancing.InstanceSpheres;
            if (usage == ModelTransformUsage.PostMultiply)
            {
                // Each mesh is drawn with the world matrix of its own node, after the instance matrix
                var nodeSpheres = instancingData.NodeSpheres;
                UpdateNodeSpheres(modelComponent, renderModel, nodeSpheres);
                for (int i = 0; i < instanceCount; i++)
                {
                    var result = BoundingSphere.Empty;
                    foreach (ref var nodeSphere in CollectionsMarshal.AsSpan(nodeSpheres))
                    {
                        var instanceSphere = BoundingSphere.Transform(nodeSphere.Sphere, worldMatrices[i]);
                        var worldSphere = BoundingSphere.Transform(instanceSphere, nodeSphere.World);
                        result = BoundingSphere.Merge(result, worldSphere);
                    }
                    // The radius of the render model has the scale of the entity
                    var modelSphere = new BoundingSphere(default, renderModel.BoundingSphere.Radius);
                    result.Radius = BoundingSphere.Transform(modelSphere, worldMatrices[i]).Radius;
                    instanceSpheres[i] = result;
                }
            }
            else
            {
                var localSphere = usage == ModelTransformUsage.PreMultiply ? renderModel.BoundingSphere : GetModelSpaceSphere(modelComponent, renderModel);
                for (int i = 0; i < instanceCount; i++)
                    instanceSpheres[i] = BoundingSphere.Transform(localSphere, worldMatrices[i]);
            }
        }

        // The sphere of all meshes without the world transform of their nodes, which the instance matrices replace
        private static BoundingSphere GetModelSpaceSphere(ModelComponent modelComponent, RenderModel renderModel)
        {
            var result = BoundingSphere.Empty;
            var defaultPose = BoundingSphere.Empty;
            var meshes = renderModel.Model.Meshes;
            for (int meshIndex = 0; meshIndex < meshes.Count; meshIndex++)
            {
                var sphere = GetNodeSpaceSphere(modelComponent, meshes[meshIndex], meshIndex);
                result = BoundingSphere.Merge(result, sphere);
                defaultPose = BoundingSphere.Merge(defaultPose, Model.GetBoundingSphere(meshes[meshIndex]));
            }
            result.Radius = defaultPose.Radius;
            return result;
        }

        // Merges the spheres of the meshes which share a node, so that each instance transforms one sphere per node
        private static void UpdateNodeSpheres(ModelComponent modelComponent, RenderModel renderModel, List<(int NodeIndex, Matrix4x4 World, BoundingSphere Sphere)> nodeSpheres)
        {
            nodeSpheres.Clear();
            var meshes = renderModel.Model.Meshes;
            for (int meshIndex = 0; meshIndex < renderModel.Materials.Length; meshIndex++)
            {
                var mesh = meshes[meshIndex];
                var sphere = GetNodeSpaceSphere(modelComponent, mesh, meshIndex);

                int index = 0;
                while (index < nodeSpheres.Count && nodeSpheres[index].NodeIndex != mesh.NodeIndex)
                    index++;

                if (index == nodeSpheres.Count)
                {
                    // Not the world of a render mesh: a mesh whose material has no passes has none
                    nodeSpheres.Add((mesh.NodeIndex, modelComponent.Skeleton.NodeTransformations[mesh.NodeIndex].WorldMatrix, sphere));
                }
                else
                {
                    ref var nodeSphere = ref CollectionsMarshal.AsSpan(nodeSpheres)[index];
                    nodeSphere.Sphere = BoundingSphere.Merge(nodeSphere.Sphere, sphere);
                }
            }
        }

        private static BoundingSphere GetNodeSpaceSphere(ModelComponent modelComponent, Mesh mesh, int meshIndex)
        {
            var sphere = Model.GetBoundingSphere(mesh);
            if (mesh.Skinning != null)
            {
                // The bones place a skinned mesh in world space, and the shader takes it back to the space of its node
                Matrix4x4.InvertSafe(modelComponent.Skeleton.NodeTransformations[mesh.NodeIndex].WorldMatrix, out var nodeWorldInverse);
                sphere = BoundingSphere.Transform(modelComponent.MeshInfos[meshIndex].BoundingSphere, nodeWorldInverse);
            }
            return sphere;
        }

        private static BoundingBox BoundingBoxIgnoreWorld(InstancingData instancingData, IInstancing instancing, ModelComponent.MeshInfo meshInfo, Mesh mesh)
        {
            // We need to remove the world transformation component
            if (instancingData.ModelComponent.Skeleton != null)
            {
                var ibb = instancing.BoundingBox;
                var mbb = new BoundingBoxExt(meshInfo.BoundingBox);

                Matrix4x4.InvertSafe(instancingData.ModelComponent.Skeleton.NodeTransformations[0].LocalMatrix, out var invWorld);
                mbb.Transform(invWorld);

                var center = ibb.Center;
                var extend = ibb.Extent + mbb.Extent;
                return new BoundingBox(center - extend, center + extend);
            }
            else // Just take the original mesh one
            {
                var ibb = instancing.BoundingBox;

                var center = ibb.Center;
                var extend = ibb.Extent + mesh.BoundingBox.Extent;
                return new BoundingBox(center - extend, center + extend);
            }
        }

        private static BoundingBox BoundingBoxPreMultiplyWorld(IInstancing instancing, ModelComponent.MeshInfo meshInfo)
        {
            var ibb = instancing.BoundingBox;

            var center = meshInfo.BoundingBox.Center;
            var extend = ibb.Extent + meshInfo.BoundingBox.Extent;
            return new BoundingBox(center - extend, center + extend);
        }

        private static BoundingBox BoundingBoxPostMultiplyWorld(InstancingData instancingData, IInstancing instancing, ModelComponent.MeshInfo meshInfo)
        {
            var ibb = new BoundingBoxExt(instancing.BoundingBox);
            ibb.Transform(instancingData.TransformComponent.WorldMatrix);
            var center = meshInfo.BoundingBox.Center + ibb.Center - instancingData.TransformComponent.WorldMatrix.Translation; // World translation was applied twice now
            var extend = meshInfo.BoundingBox.Extent + ibb.Extent;
            return new BoundingBox(center - extend, center + extend);
        }

        protected override void OnEntityComponentAdding(Entity entity, [NotNull] InstancingComponent component, [NotNull] InstancingData data)
        {
            instancingList.Add((component, data));

            data.TransformComponent = component.Entity.Transform;
            data.ModelComponent = component.Entity.Get<ModelComponent>();

            if (!TryMapRenderModel(data))
                hasUnmappedComponents = true;
        }

        protected override void OnEntityComponentRemoved(Entity entity, [NotNull] InstancingComponent component, [NotNull] InstancingData data)
        {
            instancingList.SwapRemove((component, data));

            if (data.RenderModel != null)
            {
                modelInstancingMap.Remove(data.RenderModel);
                data.RenderModel.Instancing = null;
            }

            // Whatever the type is now, it can have had per-instance LOD before
            data.RenderInstancing.DisposeLodBuffers();

            if (component.Type is InstancingUserArray)
            {
                data.RenderInstancing?.InstanceWorldBuffer?.Dispose();
                data.RenderInstancing?.InstanceWorldInverseBuffer?.Dispose();
            }
        }

        // Instancing data per InstancingComponent
        protected override InstancingData GenerateComponentData([NotNull] Entity entity, [NotNull] InstancingComponent component)
        {
            return new InstancingData();
        }

        protected override bool IsAssociatedDataValid([NotNull] Entity entity, [NotNull] InstancingComponent component, [NotNull] InstancingData associatedData)
        {
            // A model or transform component replaced in place (the entity's collection set at its index) makes the data stale:
            // the render model it maps belongs to the component that is gone
            return associatedData.TransformComponent == entity.Transform
                && associatedData.ModelComponent == entity.Get<ModelComponent>();
        }

        protected internal override void OnSystemAdd()
        {
            base.OnSystemAdd();
            VisibilityGroup.Tags.Set(InstancingRenderFeature.ModelToInstancingMap, modelInstancingMap);

            // A scene instance makes the model render processor of each visibility group itself, possibly after this one
            if (GetModelRenderProcessor() == null && EntityManager is not SceneInstance)
            {
                modelRenderProcessor = new ModelRenderProcessor { VisibilityGroup = VisibilityGroup };
                EntityManager.Processors.Add(modelRenderProcessor);
            }
        }

        protected internal override void OnSystemRemove()
        {
            VisibilityGroup.Tags.Remove(InstancingRenderFeature.ModelToInstancingMap);
            modelRenderProcessor = null;
            base.OnSystemRemove();
        }
    }
}
