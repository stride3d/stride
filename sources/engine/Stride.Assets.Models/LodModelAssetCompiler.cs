// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Assets;
using Stride.Core.Assets.Analysis;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Assets.Entities;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.Data;
using Stride.Rendering;
using Buffer = Stride.Graphics.Buffer;

namespace Stride.Assets.Models
{
    [AssetCompiler(typeof(LodModelAsset), typeof(AssetCompilationContext))]
    internal class LodModelAssetCompiler : AssetCompilerBase
    {
        public override IEnumerable<BuildDependencyInfo> GetInputTypes(AssetItem assetItem)
        {
            // A circle of references has no build order, so such an asset has no dependencies and Prepare reports it
            if (IsCircular(assetItem, new HashSet<AssetId>()))
                yield break;

            foreach (var type in AssetRegistry.GetAssetTypes(typeof(Model)))
            {
                yield return new BuildDependencyInfo(type, typeof(AssetCompilationContext), BuildDependencyType.CompileContent);
            }
        }

        public override IEnumerable<ObjectUrl> GetInputFiles(AssetItem assetItem)
        {
            var asset = (LodModelAsset)assetItem.Asset;
            var urls = new HashSet<ObjectUrl>();
            if (IsCircular(assetItem, new HashSet<AssetId>()))
                return urls;

            foreach (var level in asset.Levels)
            {
                var model = assetItem.Package.FindAssetFromProxyObject(level.Model);
                if (model != null)
                    AddSourceUrls(model, urls);
            }
            return urls;
        }

        // The source model and its materials must be compiled before this model can load them. A LOD model or a prefab model
        // lists no materials: its own input files already give its materials.
        private static void AddSourceUrls(AssetItem model, HashSet<ObjectUrl> urls)
        {
            urls.Add(new ObjectUrl(UrlType.Content, model.Location));

            foreach (var modelMaterial in ((IModelAsset)model.Asset).Materials)
            {
                var material = model.Package.FindAssetFromProxyObject(modelMaterial.MaterialInstance?.Material);
                if (material != null)
                    urls.Add(new ObjectUrl(UrlType.Content, material.Location));
            }
        }

        private static bool IsCircular(AssetItem assetItem, HashSet<AssetId> path)
        {
            if (!path.Add(assetItem.Id))
                return true;

            var circular = GetReferencedModels(assetItem).Any(x => IsCircular(x, path));
            path.Remove(assetItem.Id);
            return circular;
        }

        private static IEnumerable<AssetItem> GetReferencedModels(AssetItem assetItem)
        {
            var references = new List<Model>();
            if (assetItem.Asset is LodModelAsset lodModel)
            {
                references.AddRange(lodModel.Levels.Select(x => x.Model));
            }
            else if (assetItem.Asset is PrefabModelAsset prefabModel && assetItem.Package.FindAssetFromProxyObject(prefabModel.Prefab)?.Asset is PrefabAsset prefab)
            {
                references.AddRange(prefab.Hierarchy.Parts.Values.Select(x => x.Entity.Get<ModelComponent>()?.Model));
            }

            return references.Select(x => assetItem.Package.FindAssetFromProxyObject(x)).NotNull();
        }

        protected override void Prepare(AssetCompilerContext context, AssetItem assetItem, string targetUrlInStorage, AssetCompilerResult result)
        {
            var asset = (LodModelAsset)assetItem.Asset;
            for (var level = 0; level < asset.Levels.Count; level++)
            {
                var entry = $"LOD level {level} of '{assetItem.Location}'";
                var reference = AttachedReferenceManager.GetAttachedReference(asset.Levels[level].Model);
                if (reference == null)
                {
                    result.Error($"{entry} has no model.");
                    continue;
                }

                var model = assetItem.Package.FindAssetFromProxyObject(asset.Levels[level].Model);
                if (model == null)
                    result.Error($"{entry}: the model '{reference.Url}' was not found.");
                else if (IsCircular(model, new HashSet<AssetId> { assetItem.Id }))
                    result.Error($"{entry}: the model '{model.Location}' refers back to a model which contains it.");
            }

            if (result.HasErrors)
            {
                result.BuildSteps = new AssetBuildStep(assetItem);
                return;
            }

            var command = new LodModelAssetCompileCommand(targetUrlInStorage, asset, assetItem.Package);
            command.InputFilesGetter = () => GetInputFiles(assetItem);
            result.BuildSteps = new AssetBuildStep(assetItem);
            result.BuildSteps.Add(command);
        }

        private class LodModelAssetCompileCommand : AssetCommand<LodModelAsset>
        {
            public LodModelAssetCompileCommand(string url, LodModelAsset parameters, IAssetFinder assetFinder)
                : base(url, parameters, assetFinder)
            {
            }

            protected override void ComputeParameterHash(BinarySerializationWriter writer)
            {
                base.ComputeParameterHash(writer);
                // The output holds ParameterCollections, written in their binary format
                writer.Write(ParameterCollection.BinaryFormatVersion);
            }

            protected override Task<ResultStatus> DoCommandOverride(ICommandContext commandContext)
            {
                var contentManager = new ContentManager(MicrothreadLocalDatabases.ProviderService);
                var loadSettings = new ContentManagerLoaderSettings
                {
                    ContentFilter = ContentManagerLoaderSettings.NewContentFilterByType(typeof(Material))
                };

                // The vertex buffers, index buffers and skeletons of the source models are not in their model content
                var dependencies = new HashSet<string>();

                var model = new Model();
                for (var level = 0; level < Parameters.Levels.Count; level++)
                {
                    var entry = Parameters.Levels[level];
                    var sourceAsset = AssetFinder.FindAssetFromProxyObject(entry.Model);
                    var source = contentManager.Load<Model>(sourceAsset.Location, loadSettings);

                    if (source.Meshes.Any(x => x.Skinning != null) || CountNodes(contentManager, source.Skeleton, dependencies) > 1)
                    {
                        commandContext.Logger.Error($"LOD level {level} of '{Url}': the model '{sourceAsset.Location}' has a skeleton of more than one node or skinned meshes. " +
                                                    "Clear the Skeleton of that model asset (and keep Merge Meshes checked), or use a file with _LOD<n> names instead.");
                        return Task.FromResult(ResultStatus.Failed);
                    }

                    if (!source.Meshes.Any(x => x.LodLevel == 0))
                        commandContext.Logger.Warning($"LOD level {level} of '{Url}': the model '{sourceAsset.Location}' has no level 0 meshes, so the level draws nothing.");

                    // Source material index to material index of this model
                    var materialIndices = new Dictionary<int, int>();

                    foreach (var sourceMesh in source.Meshes.Where(x => x.LodLevel == 0))
                    {
                        var mesh = new Mesh(sourceMesh) { LodLevel = level };
                        // The model has no skeleton: the one node of a source skeleton is replaced by the entity, as the root
                        mesh.NodeIndex = 0;
                        mesh.Draw = CopyDraw(contentManager, sourceMesh.Draw, dependencies);

                        if (!materialIndices.TryGetValue(sourceMesh.MaterialIndex, out var materialIndex))
                        {
                            materialIndex = model.Materials.Count;
                            materialIndices.Add(sourceMesh.MaterialIndex, materialIndex);
                            // A procedural model without a material has a mesh but no material slot
                            var material = sourceMesh.MaterialIndex < source.Materials.Count ? source.Materials[sourceMesh.MaterialIndex] : null;
                            model.Materials.Add(material ?? new MaterialInstance());
                        }
                        mesh.MaterialIndex = materialIndex;
                        model.Meshes.Add(mesh);
                    }
                    model.Lods.Add(new ModelLod { ScreenSize = entry.ScreenSize });
                }

                // An asset without entries gives an empty model with zero bounds
                if (model.Meshes.Count > 0)
                {
                    var boundingBox = BoundingBox.Empty;
                    var boundingSphere = BoundingSphere.Empty;
                    foreach (var mesh in model.Meshes)
                    {
                        boundingBox = BoundingBox.Merge(boundingBox, mesh.BoundingBox);
                        boundingSphere = BoundingSphere.Merge(boundingSphere, mesh.BoundingSphere);
                    }
                    model.BoundingBox = boundingBox;
                    model.BoundingSphere = boundingSphere;
                }

                foreach (var dependency in dependencies)
                    commandContext.RegisterInputDependency(new ObjectUrl(UrlType.Content, dependency));

                contentManager.Save(Url, model);
                return Task.FromResult(ResultStatus.Successful);
            }

            private static int CountNodes(ContentManager contentManager, Skeleton skeleton, HashSet<string> dependencies)
            {
                if (skeleton == null)
                    return 0;

                var url = AttachedReferenceManager.GetUrl(skeleton);
                dependencies.Add(url);
                return contentManager.Load<Skeleton>(url).Nodes.Length;
            }

            private static MeshDraw CopyDraw(ContentManager contentManager, MeshDraw source, HashSet<string> dependencies)
            {
                var vertexBuffers = new VertexBufferBinding[source.VertexBuffers.Length];
                for (var i = 0; i < vertexBuffers.Length; i++)
                {
                    var binding = source.VertexBuffers[i];
                    var buffer = CopyBuffer(contentManager, binding.Buffer, binding.Offset, binding.Count * binding.Stride, dependencies);
                    vertexBuffers[i] = new VertexBufferBinding(buffer, binding.Declaration, binding.Count, binding.Stride);
                }

                var draw = new MeshDraw
                {
                    PrimitiveType = source.PrimitiveType,
                    DrawCount = source.DrawCount,
                    StartLocation = source.StartLocation,
                    VertexBuffers = vertexBuffers,
                };

                if (source.IndexBuffer != null)
                {
                    var binding = source.IndexBuffer;
                    var indexSize = binding.Is32Bit ? sizeof(uint) : sizeof(ushort);
                    var buffer = CopyBuffer(contentManager, binding.Buffer, binding.Offset, binding.Count * indexSize, dependencies);
                    draw.IndexBuffer = new IndexBufferBinding(buffer, binding.Is32Bit, binding.Count);
                }

                return draw;
            }

            private static Buffer CopyBuffer(ContentManager contentManager, Buffer source, int offset, int length, HashSet<string> dependencies)
            {
                var reference = AttachedReferenceManager.GetAttachedReference(source);
                var data = reference.Data as BufferData;
                if (data == null)
                {
                    var buffer = contentManager.Load<Buffer>(reference.Url);
                    data = buffer.GetSerializationData();
                    dependencies.Add(reference.Url);
                }

                // Raw views address 32-bit words, so a shader-readable buffer is padded to a multiple of 4 bytes
                var size = (data.BufferFlags & BufferFlags.RawBuffer) != 0 ? (length + 3) & ~3 : length;
                var content = new byte[size];
                Array.Copy(data.Content, offset, content, 0, length);
                var copy = new BufferData(data.BufferFlags, content) { StructureByteStride = data.StructureByteStride };
                return copy.ToSerializableVersion();
            }
        }
    }
}
