// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Stride.Core.BuildEngine;
using Stride.Core;
using Stride.Core.Extensions;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Stride.Core.Serialization;
using Stride.Animations;
using Stride.Shaders;
using System.Linq;
using Stride.Core.Assets;
using Stride.Core.Serialization.Contents;
using Stride.Assets.Models.Humanoid;
using System.Numerics;

namespace Stride.Assets.Models
{
    public abstract partial class ImportModelCommand : SingleFileImportCommand
    {
        private static int spawnedCommands;

        public ExportMode Mode { get; set; }

        public bool FailOnEmptyAnimation { get; set; } = true;

        public static ImportModelCommand Create(string extension)
        {
           if (ImportThreeDCommand.IsSupportingExtensions(extension))
                return new ImportThreeDCommand();

            return null;
        }

        protected ImportModelCommand()
        {
            // Set default values
            Mode = ExportMode.Model;
            AnimationRepeatMode = AnimationRepeatMode.LoopInfinite;
            ScaleImport = 1.0f;

            // Increase it every time the import result changes, to rebuild every model and animation
            Version = 6;
        }

        private string ContextAsString => $"model [{Location}] from import [{SourcePath}]";

        public Package Package { get; set; }

        /// <summary>
        /// The method to override containing the actual command code. It is called by the <see cref="DoCommand" /> function
        /// </summary>
        /// <param name="commandContext">The command context.</param>
        /// <returns>Task{ResultStatus}.</returns>
        protected override async Task<ResultStatus> DoCommandOverride(ICommandContext commandContext)
        {
            var assetManager = new ContentManager(MicrothreadLocalDatabases.ProviderService);

            while (Interlocked.Increment(ref spawnedCommands) >= 2)
            {
                Interlocked.Decrement(ref spawnedCommands);
                await Task.Delay(1, CancellationToken);
            }

            try
            {
                object exportedObject;

                switch (Mode)
                {
                    case ExportMode.Animation:
                        exportedObject = ExportAnimation(commandContext, assetManager, FailOnEmptyAnimation);
                        break;
                    case ExportMode.Skeleton:
                        exportedObject = ExportSkeleton(commandContext, assetManager);
                        break;
                    case ExportMode.Model:
                        exportedObject = ExportModel(commandContext, assetManager);
                        break;
                    default:
                        commandContext.Logger.Error($"Unknown export type [{Mode}] {ContextAsString}");
                        return ResultStatus.Failed;
                }

                if (exportedObject == null)
                {
                    commandContext.Logger.Error($"Failed to import file {ContextAsString}.");
                    return ResultStatus.Failed;
                }

                assetManager.Save(Location, exportedObject);

                commandContext.Logger.Verbose($"The {ContextAsString} has been successfully imported.");

                return ResultStatus.Successful;
            }
            catch (Exception ex)
            {
                commandContext.Logger.Error($"Unexpected error while importing {ContextAsString}", ex);
                return ResultStatus.Failed;
            }
            finally
            {
                Interlocked.Decrement(ref spawnedCommands);
            }
        }

        /// <summary>
        /// Get the transformation matrix to go from rootIndex to index.
        /// </summary>
        /// <param name="nodes">The nodes containing the local matrices.</param>
        /// <param name="rootIndex">The root index.</param>
        /// <param name="index">The current index.</param>
        /// <returns>The matrix at this index.</returns>
        private Matrix4x4 CombineMatricesFromNodeIndices(ModelNodeTransformation[] nodes, int rootIndex, int index)
        {
            if (index == -1 || index == rootIndex)
                return Matrix4x4.Identity;

            var result = nodes[index].LocalMatrix;

            if (index != rootIndex)
            {
                var topMatrix = CombineMatricesFromNodeIndices(nodes, rootIndex, nodes[index].ParentIndex);
                result *= topMatrix;
            }

            return result;
        }
        
        protected abstract Model LoadModel(ICommandContext commandContext, ContentManager contentManager);

        protected abstract Dictionary<string, AnimationClip> LoadAnimation(ICommandContext commandContext, ContentManager contentManager, out TimeSpan duration);

        protected abstract Skeleton LoadSkeleton(ICommandContext commandContext, ContentManager contentManager);

        protected override void ComputeParameterHash(BinarySerializationWriter writer)
        {
            base.ComputeParameterHash(writer);

            //this serialized the parameters of the command
            writer.SerializeExtended(this, ArchiveMode.Serialize);

            // A model holds ParameterCollections, written in their binary format
            if (Mode == ExportMode.Model)
                writer.Write(ParameterCollection.BinaryFormatVersion);

            // Serialize model modifiers
            if (ModelModifiers != null)
            {
                foreach (var modifier in ModelModifiers)
                {
                    writer.Write(modifier.Version);
                }
            }

            // Hashed only when on, so build caches of models that leave it off stay valid
            if (ShaderReadableBuffers)
                writer.Write(nameof(ShaderReadableBuffers));
            if (LodScreenSizes.Count > 0)
            {
                writer.Write(nameof(LodScreenSizes));
                writer.Write(LodScreenSizes.Count);
                foreach (var screenSize in LodScreenSizes)
                    writer.Write(screenSize);
            }
            if (CullScreenSize != 0)
            {
                writer.Write(nameof(CullScreenSize));
                writer.Write(CullScreenSize);
            }

            // Hashed only when set, so that a new version of the retargeting rebuilds only the animations it retargets
            if (Retarget != null)
            {
                writer.Write(nameof(Retarget));
                writer.Write(HumanoidRetargeter.Version);
                writer.SerializeExtended(Retarget, ArchiveMode.Serialize);
            }
        }

        public override IEnumerable<ObjectUrl> GetInputFiles()
        {
            foreach (var inputFile in base.GetInputFiles())
                yield return inputFile;

            // Models and animations read the node indices of their compiled skeleton, and a retargeting also the rest pose of the source
            // skeleton, so a change of either one rebuilds them
            if (!string.IsNullOrWhiteSpace(SkeletonUrl))
                yield return new ObjectUrl(UrlType.Content, SkeletonUrl);
            if (Retarget != null)
                yield return new ObjectUrl(UrlType.Content, Retarget.SourceSkeletonUrl);
        }

        /// <summary>
        /// Compares the parameters of the two meshes.
        /// </summary>
        /// <param name="baseMesh">The base mesh.</param>
        /// <param name="newMesh">The mesh to compare.</param>
        /// <param name="extra">Unused parameter.</param>
        /// <returns>True if all the parameters are the same, false otherwise.</returns>
        private static bool CompareParameters(Model model, Mesh baseMesh, Mesh newMesh)
        {
            var localParams = baseMesh.Parameters;
            if (localParams == null && newMesh.Parameters == null)
                return true;
            if (localParams == null || newMesh.Parameters == null)
                return false;
            return IsSubsetOf(localParams, newMesh.Parameters) && IsSubsetOf(newMesh.Parameters, localParams);
        }
        
        /// <summary>
        /// Compares the shadow options between the two meshes.
        /// </summary>
        /// <param name="baseMesh">The base mesh.</param>
        /// <param name="newMesh">The mesh to compare.</param>
        /// <param name="extra">Unused parameter.</param>
        /// <returns>True if the options are the same, false otherwise.</returns>
        private static bool CompareShadowOptions(Model model, Mesh baseMesh, Mesh newMesh)
        {
            // TODO: Check is Model the same for the two mesh?
            var material1 = model.Materials.GetItemOrNull(baseMesh.MaterialIndex);
            var material2 = model.Materials.GetItemOrNull(newMesh.MaterialIndex);

            return material1 == material2 || (material1 != null && material2 != null && material1.IsShadowCaster == material2.IsShadowCaster);
        }

        /// <summary>
        /// Tests whether every parameter of a collection is in another collection, with the same value.
        /// </summary>
        /// <param name="parameters0">The collection whose parameters are looked for.</param>
        /// <param name="parameters1">The collection to look in.</param>
        /// <returns>True if each parameter of <paramref name="parameters0"/> has the same value in <paramref name="parameters1"/>, false otherwise.</returns>
        internal static bool IsSubsetOf(ParameterCollection parameters0, ParameterCollection parameters1)
        {
            foreach (var parameterKeyInfo in parameters0.ParameterKeyInfos)
            {
                var otherParameterKeyInfo = parameters1.ParameterKeyInfos.FirstOrDefault(x => x.Key == parameterKeyInfo.Key);

                // Nothing found?
                if (otherParameterKeyInfo.Key == null || parameterKeyInfo.Count != otherParameterKeyInfo.Count)
                    return false;

                if (parameterKeyInfo.Offset != -1)
                {
                    // Data
                    if (!parameters0.GetValueBytes(parameterKeyInfo).SequenceEqual(parameters1.GetValueBytes(otherParameterKeyInfo)))
                        return false;
                }
                else if (parameterKeyInfo.BindingSlot != -1)
                {
                    // Resource
                    for (int i = 0; i < parameterKeyInfo.Count; ++i)
                    {
                        var object1 = parameters0.ObjectValues[parameterKeyInfo.BindingSlot + i];
                        var object2 = parameters1.ObjectValues[otherParameterKeyInfo.BindingSlot + i];
                        if (!Equals(object1, object2))
                            return false;
                    }
                }
            }
            return true;
        }

        public override string ToString()
        {
            return (SourcePath ?? "[File]") + " (" + Mode + ") > " + (Location ?? "[Location]");
        }

        public enum ExportMode
        {
            Skeleton,
            Model,
            Animation,
        }
    }
}
