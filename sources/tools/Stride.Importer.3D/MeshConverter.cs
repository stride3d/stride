// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Silk.NET.Assimp;
using Stride.Animations;
using Stride.Assets;
using Stride.Assets.Materials;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Extensions;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Serialization;
using Stride.Graphics;
using Stride.Graphics.Data;
using Stride.Importer.Common;
using Stride.Rendering;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Mesh = Stride.Rendering.Mesh;
using PrimitiveType = Stride.Graphics.PrimitiveType;
using Scene = Silk.NET.Assimp.Scene;
using System.Numerics;

namespace Stride.Importer.ThreeD
{
    public class MeshConverter
    {
        private static readonly Regex LodSuffix = new(@"_LOD(\d+)(-\d+)?(_\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static MeshConverter()
        {
            if (Platform.Type == PlatformType.Windows)
                NativeLibraryHelper.PreloadLibrary("Assimp64", typeof(MeshConverter));
            else if (Platform.Type == PlatformType.macOS || Platform.Type == PlatformType.Linux)
                NativeLibraryHelper.PreloadLibrary("libassimp", typeof(MeshConverter));
        }

        private const int NumberOfBonesPerVertex = 4;

        public Logger Logger { get; set; }

        /// <summary>
        /// Where morph target normal deltas come from.
        /// </summary>
        public MorphDeltaSource MorphNormals { get; set; }

        /// <summary>
        /// Where morph target tangent deltas come from.
        /// </summary>
        public MorphDeltaSource MorphTangents { get; set; }

        private readonly Assimp assimp = CreateAssimpApi();

        /// <summary>
        /// Finds the files a model reads besides itself, without writing any file: the files the importer opens (a glTF buffer,
        /// an OBJ material library) and the texture files its materials reference.
        /// </summary>
        /// <param name="inputFilename">The model file.</param>
        /// <returns>
        /// Each file that exists, with where the importer reads it relative to the model's folder: files it opens keep their path,
        /// and textures are read next to the model.
        /// </returns>
        public List<(string Source, string RelativePath)> FindSourceFiles(string inputFilename) => SourceFileFinder.Find(assimp, inputFilename);

        private static Assimp CreateAssimpApi()
        {
            // On Windows the default loader picks Stride.Dependencies.Assimp's Assimp64.dll.
            if (Platform.Type == PlatformType.Windows)
                return Assimp.GetApi();

            // Silk.NET's Assimp binding still requests the legacy Assimp 5 SONAME (libassimp.so.5 /
            // libassimp.5.dylib) even though its managed types match Assimp 6. Stride.Dependencies.Assimp
            // ships only the new one, so locate it ourselves and build the API from it.
            var libraryPath = NativeLibraryHelper.LocateLibrary("libassimp", typeof(MeshConverter));
            return new Assimp(Assimp.CreateDefaultContext([libraryPath]));
        }

        private string vfsInputFilename;
        private string vfsOutputFilename;
        private string vfsInputPath;

        private Quaternion rootOrientation;
        private Quaternion rootOrientationInverse;
        private Matrix4x4 rootTransform;
        private Matrix4x4 rootTransformInverse;
        private Model modelData;

        private readonly List<ModelNodeDefinition> nodes = new();
        private readonly Dictionary<string, int> textureNameCount = new();

        public MeshConverter(Logger logger)
        {
            Logger = logger ?? GlobalLogger.GetLogger("Import Assimp");
        }

        private void ResetConversionData()
        {
            textureNameCount.Clear();
        }

        public unsafe EntityInfo ExtractEntity(string inputFilename, string outputFilename, bool extractTextureDependencies, bool deduplicateMaterials)
        {
            try
            {
                uint importFlags = 0;
                var postProcessFlags = aiPostProcessSteps.aiProcess_SortByPType;

                if (deduplicateMaterials)
                {
                    postProcessFlags |= aiPostProcessSteps.aiProcess_RemoveRedundantMaterials;
                }

                var scene = Initialize(inputFilename, outputFilename, importFlags, postProcessFlags, out var error);
                if (scene == null)
                {
                    Logger.Error(error);
                    return null;
                }

                ExtractEmbededTexture(scene, inputFilename);

                var materialNames = new Dictionary<IntPtr, string>();
                var meshNames = new Dictionary<IntPtr, string>();
                var animationNames = new Dictionary<IntPtr, string>();
                var nodeNames = new Dictionary<IntPtr, string>();

                GenerateNodeNames(scene, nodeNames);

                var entityInfo = new EntityInfo
                {
                    Materials = ExtractMaterials(scene, materialNames),
                    Models = ExtractModels(scene, meshNames, materialNames, nodeNames),
                    Nodes = ExtractNodeHierarchy(scene, nodeNames),
                    AnimationNodes = ExtractAnimations(scene, animationNames)
                };

                entityInfo.MorphTargetNames = new List<string>();
                var morphNames = new HashSet<string>(StringComparer.Ordinal);
                for (uint meshIndex = 0; meshIndex < scene->MNumMeshes; meshIndex++)
                {
                    var mesh = scene->MMeshes[meshIndex];
                    if (mesh->MNumAnimMeshes > MeshMorphData.MaxTargetCount || (mesh->MNumAnimMeshes != 0 && mesh->MAnimMeshes == null))
                        throw new InvalidOperationException("Invalid morph target table.");
                    for (int shape = 0; shape < mesh->MNumAnimMeshes; shape++)
                    {
                        var target = mesh->MAnimMeshes[shape];
                        if (target == null) throw new InvalidOperationException("Missing morph target.");
                        var name = MorphTargetName(target, shape);
                        if (morphNames.Add(name)) entityInfo.MorphTargetNames.Add(name);
                    }
                }

                if (extractTextureDependencies)
                {
                    if (Material.GltfMaterialBuilder.IsGltfFile(inputFilename))
                    {
                        var gltfMaterials = new Material.GltfMaterialBuilder(assimp, scene, Logger);
                        entityInfo.TextureRoles = gltfMaterials.CollectTextureRoles(fileName => Path.Combine(vfsInputPath, fileName));
                        entityInfo.PremultipliedTextures = gltfMaterials.CollectPremultipliedTextures(fileName => Path.Combine(vfsInputPath, fileName));
                        entityInfo.TextureDependencies = new List<string>(entityInfo.TextureRoles.Keys);
                    }
                    else
                    {
                        entityInfo.TextureRoles = new Dictionary<string, TextureRole>();
                        entityInfo.TextureDependencies = ExtractTextureDependencies(scene, entityInfo.TextureRoles);
                    }
                }

                return entityInfo;
            }
            catch (Exception ex)
            {
                Logger.Error($"Exception has occured during Entity extraction : {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Imports the model of a file.
        /// </summary>
        /// <param name="inputFilename">The file to import.</param>
        /// <param name="outputFilename">The location of the output.</param>
        /// <param name="deduplicateMaterials">Whether materials with the same properties are merged.</param>
        /// <param name="materialSlots">
        /// The names of the material slots of the model asset, which <see cref="Mesh.MaterialIndex"/> then refers to.
        /// When <c>null</c>, it refers to the materials of the file.
        /// </param>
        /// <returns>The imported model.</returns>
        public unsafe Model Convert(string inputFilename, string outputFilename, bool deduplicateMaterials, IReadOnlyList<string> materialSlots = null)
        {
            uint importFlags = 0;

            var scene = Initialize(inputFilename, outputFilename, importFlags, 0);

            // Deduplication runs on its own, to read the material of each mesh before and after it
            var meshMaterials = materialSlots != null ? GetMeshMaterialSlotNames(scene) : null;
            if (deduplicateMaterials)
            {
                scene = assimp.ApplyPostProcessing(scene, (uint)aiPostProcessSteps.aiProcess_RemoveRedundantMaterials);
                if (scene == null)
                    throw new InvalidOperationException(PostProcessingError(inputFilename));
            }

            var meshSlots = materialSlots != null ? FindMeshSlots(scene, meshMaterials, materialSlots) : null;
            return ConvertAssimpScene(scene, meshSlots);
        }

        /// <summary>
        /// Finds the material slot of each mesh, by the name of its material or else of the material deduplication merged it into, and last by position.
        /// </summary>
        private unsafe int[] FindMeshSlots(Scene* scene, string[] meshMaterials, IReadOnlyList<string> materialSlots)
        {
            var slotIndices = new Dictionary<string, int>();
            for (var i = 0; i < materialSlots.Count; i++)
            {
                if (materialSlots[i] != null)
                    slotIndices.TryAdd(materialSlots[i], i);
            }

            var deduplicatedMaterials = GetMeshMaterialSlotNames(scene);
            var meshSlots = new int[scene->MNumMeshes];
            var notFound = new HashSet<string>();
            var anyFound = false;
            for (var i = 0; i < meshSlots.Length; i++)
            {
                if (slotIndices.TryGetValue(meshMaterials[i], out var slot) || slotIndices.TryGetValue(deduplicatedMaterials[i], out slot))
                {
                    meshSlots[i] = slot;
                    anyFound = true;
                }
                else
                {
                    meshSlots[i] = (int)scene->MMeshes[i]->MMaterialIndex;
                    notFound.Add(meshMaterials[i]);
                }
            }

            if (anyFound && notFound.Count > 0)
                Logger.Warning($"The model asset has no material slot named {string.Join(", ", notFound)}, so these meshes use the slot at the position of their material. Update the asset from its source if the file changed.");

            return meshSlots;
        }

        private unsafe string[] GetMeshMaterialSlotNames(Scene* scene)
        {
            var materialNames = new Dictionary<IntPtr, string>();
            GenerateMaterialNames(scene, materialNames);

            var names = new string[scene->MNumMeshes];
            for (uint i = 0; i < scene->MNumMeshes; i++)
                names[i] = ToMaterialSlotName(materialNames[(IntPtr)scene->MMaterials[scene->MMeshes[i]->MMaterialIndex]]);
            return names;
        }

        // Replace slashes with an underscore to indicate it is not absolute to Strides asset system.
        private static string ToMaterialSlotName(string materialName) => materialName.Replace('/', '_');

        public unsafe AnimationInfo ConvertAnimation(string inputFilename, string outputFilename, int animationIndex)
        {
            uint importFlags = 0;
            var scene = Initialize(inputFilename, outputFilename, importFlags, 0);

            return ProcessAnimations(scene, animationIndex);
        }

        public unsafe Rendering.Skeleton ConvertSkeleton(string inputFilename, string outputFilename)
        {
            uint importFlags = 0;
            aiPostProcessSteps postProcessFlags = 0;

            var scene = Initialize(inputFilename, outputFilename, importFlags, postProcessFlags);

            return ProcessSkeleton(scene);
        }

        /// <summary>
        /// Imports and post-processes a file, and throws when Assimp can't read it.
        /// </summary>
        private unsafe Scene* Initialize(string inputFilename, string outputFilename, uint importFlags, aiPostProcessSteps postProcessFlags)
        {
            var scene = Initialize(inputFilename, outputFilename, importFlags, postProcessFlags, out var error);
            if (scene == null)
                throw new InvalidOperationException(error);
            return scene;
        }

        /// <summary>
        /// Imports and post-processes a file, or returns <c>null</c> with the reason in <paramref name="error"/>.
        /// </summary>
        private unsafe Scene* Initialize(string inputFilename, string outputFilename, uint importFlags, aiPostProcessSteps postProcessFlags, out string error)
        {
            ResetConversionData();

            vfsInputFilename = inputFilename;
            vfsOutputFilename = outputFilename;
            vfsInputPath = VirtualFileSystem.GetParentFolder(inputFilename);

            var propStore = assimp.CreatePropertyStore();
            assimp.SetImportPropertyInteger(propStore, "IMPORT_FBX_PRESERVE_PIVOTS", 0); // Trade some issues for others, see: https://github.com/assimp/assimp/issues/894, https://github.com/assimp/assimp/issues/1974
            assimp.SetImportPropertyFloat(propStore, "APP_SCALE_FACTOR", .01f);
            var scene = assimp.ImportFileExWithProperties(inputFilename, importFlags, null, propStore);
            assimp.ReleasePropertyStore(propStore);

            if (scene == null)
            {
                var reason = assimp.GetErrorStringS();
                error = reason.Length > 0 ? $"Assimp can't read {inputFilename}: {reason}" : $"Assimp can't read {inputFilename}.";
                return null;
            }

            postProcessFlags |= aiPostProcessSteps.aiProcess_CalcTangentSpace
                                | aiPostProcessSteps.aiProcess_Triangulate
                                | aiPostProcessSteps.aiProcess_GenNormals
                                | aiPostProcessSteps.aiProcess_JoinIdenticalVertices
                                | aiPostProcessSteps.aiProcess_SortByPType
                                | aiPostProcessSteps.aiProcess_FlipWindingOrder
                                | aiPostProcessSteps.aiProcess_FlipUVs
                                | aiPostProcessSteps.aiProcess_GlobalScale
                                | aiPostProcessSteps.aiProcess_LimitBoneWeights;

            scene = assimp.ApplyPostProcessing(scene, (uint)postProcessFlags);
            error = scene == null ? PostProcessingError(inputFilename) : null;
            return scene;
        }

        // GetErrorString gives the reason of a failed import only, not of a failed post-processing step
        private static string PostProcessingError(string inputFilename) => $"Assimp can't post-process {inputFilename}.";

        private unsafe Model ConvertAssimpScene(Scene* scene, int[] meshSlots)
        {
            modelData = new Model();

            var meshNames = new Dictionary<IntPtr, string>();
            GenerateMeshNames(scene, meshNames);

            var nodeNames = new Dictionary<IntPtr, string>();
            var duplicateNodeNameToNodePointers = new Dictionary<string, List<IntPtr>>();
            GenerateNodeNames(scene, nodeNames, duplicateNodeNameToNodePointers);

            // register the nodes and fill hierarchy
            var meshIndexToNodeIndex = new Dictionary<int, List<int>>();
            var nodePointerToNodeIndex = new Dictionary<IntPtr, int>();
            RegisterNodes(scene->MRootNode, -1, nodeNames, meshIndexToNodeIndex, nodePointerToNodeIndex);

            // Map the Bone pointers to their corresponding Node pointer
            var bonePointerToNodePointerMap = GenerateBoneToNodeMap(scene, nodePointerToNodeIndex, duplicateNodeNameToNodePointers);

            // meshes
            for (var i = 0; i < scene->MNumMeshes; ++i)
            {
                if (!meshIndexToNodeIndex.TryGetValue(i, out var value))
                {
                    continue;
                }

                var meshInfo = ProcessMesh(scene, scene->MMeshes[i], meshNames, nodePointerToNodeIndex, bonePointerToNodePointerMap);

                if (meshInfo == null)
                {
                    continue;
                }

                foreach (var nodeIndex in value)
                {
                    var nodeMeshData = new Mesh
                    {
                        Draw = meshInfo.Draw,
                        Name = meshInfo.Name,
                        MaterialIndex = meshSlots?[i] ?? meshInfo.MaterialIndex,
                        NodeIndex = nodeIndex,
                        LodLevel = GetLodLevel(meshInfo.Name, nodes[nodeIndex].Name),
                        MorphTargets = meshInfo.MorphTargets,
                    };

                    if (meshInfo.Bones != null)
                    {
                        nodeMeshData.Skinning = new MeshSkinningDefinition
                        {
                            Bones = meshInfo.Bones.ToArray()
                        };
                    }

                    if (meshInfo.HasSkinningPosition && meshInfo.TotalClusterCount > 0)
                        nodeMeshData.Parameters.Set(MaterialKeys.HasSkinningPosition, true);

                    if (meshInfo.HasSkinningNormal && meshInfo.TotalClusterCount > 0)
                        nodeMeshData.Parameters.Set(MaterialKeys.HasSkinningNormal, true);


                    modelData.Meshes.Add(nodeMeshData);
                }
            }

            RenumberLodLevels(modelData);

            return modelData;
        }

        /// <summary>
        /// Renumbers the LOD levels present in the model as 0, 1, 2… in ascending order, so there are no more levels than meshes.
        /// </summary>
        private static void RenumberLodLevels(Model model)
        {
            var presentLevels = new SortedSet<int>();
            foreach (var mesh in model.Meshes)
                presentLevels.Add(mesh.LodLevel);

            var levels = new List<int>(presentLevels);
            foreach (var mesh in model.Meshes)
                mesh.LodLevel = levels.BinarySearch(mesh.LodLevel);
        }

        /// <summary>
        /// Gets the number <c>n</c> of the <c>_LOD&lt;n&gt;</c> suffix of the name of a mesh, or else of the name of its node.
        /// </summary>
        /// <remarks>
        /// The suffix ignores case. It can be followed by the <c>_1</c>, <c>_2</c>… that make duplicate names unique
        /// and by the <c>-0</c>, <c>-1</c>… that Assimp gives the primitives of a glTF mesh.
        /// </remarks>
        /// <returns>The number, or 0 when neither name has the suffix.</returns>
        private static int GetLodLevel(string meshName, string nodeName)
        {
            var match = LodSuffix.Match(meshName);
            if (!match.Success)
                match = LodSuffix.Match(nodeName);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var level))
                return 0;
            return level;
        }

        private unsafe Dictionary<IntPtr, IntPtr> GenerateBoneToNodeMap(Scene* scene, Dictionary<IntPtr, int> nodePointerToNodeIndex, Dictionary<string, List<IntPtr>> duplicateNodeNameToNodePointers)
        {
            // Get the all bones in the scene
            var allBones = new List<(IntPtr NodePointer, string BoneName)>();
            var uniqueBoneNames = new HashSet<string>();
            for (int meshIdx = 0; meshIdx < scene->MNumMeshes; meshIdx++)
            {
                var mesh = scene->MMeshes[meshIdx];
                if (mesh->MNumBones == 0)
                {
                    continue;
                }

                for (int boneIdx = 0; boneIdx < mesh->MNumBones; boneIdx++)
                {
                    var bone = mesh->MBones[boneIdx];
                    string boneName = bone->MName.AsString.CleanNodeName();
                    allBones.Add(((IntPtr)bone, boneName));

                    // Note that bones may appear in multiple meshes
                    uniqueBoneNames.Add(boneName);
                }
            }

            // Find the node each bone corresponds to
            // Unfortunately, Assimp has a fundamental flaw where it does not properly track object types
            // and the only link we're given is the name, but names are *not* unique
            var bonePointerToNodePointerMap = new Dictionary<IntPtr, IntPtr>();
            for (int i = allBones.Count - 1; i >= 0; i--)
            {
                var (bonePtr, boneName) = allBones[i];
                var bone = (Bone*)bonePtr;
                // While bone names are expected to be unique, *Node* names are NOT unique because
                // nodes represent any object, eg. armature, mesh, bone, empty, etc.
                // We iterate the bone pointer list in reverse because bones usually have a hierarchy
                // such that we can test the parent or child node names as a best guess
                IntPtr? boneNodePointer = null;
                if (duplicateNodeNameToNodePointers.TryGetValue(boneName, out var dupNodePointers))
                {
                    // Case 1: If a child bone/node is connected to one of the duplicate node,
                    // then it is most likely that node is the bone node
                    for (int j = dupNodePointers.Count - 1; j >= 0; j--)
                    {
                        var nodePtr = dupNodePointers[j];
                        bool isConnectedToBoneNode = false;
                        foreach (var kv in bonePointerToNodePointerMap)
                        {
                            var otherBoneNodePtr = kv.Value;
                            var otherBoneNode = (Node*)otherBoneNodePtr;
                            var otherNodeParent = otherBoneNode->MParent;
                            if (nodePtr == (IntPtr)otherNodeParent)
                            {
                                isConnectedToBoneNode = true;
                                break;
                            }
                        }
                        if (isConnectedToBoneNode)
                        {
                            boneNodePointer = nodePtr;
                            break;
                        }
                    }
                    if (boneNodePointer is null)
                    {
                        // Case 2: This bone is a leaf bone part of a parent bone node
                        for (int j = dupNodePointers.Count - 1; j >= 0; j--)
                        {
                            var nodePtr = dupNodePointers[j];
                            var node = (Node*)nodePtr;
                            if (node->MNumMeshes > 0)
                            {
                                continue;   // Mesh object node, so we can ignore it
                            }
                            var parentNode = node->MParent;
                            if (parentNode is not null)
                            {
                                var parentNodeName = parentNode->MName.AsString.CleanNodeName();
                                if (parentNodeName == boneName)
                                {
                                    continue;   // This might occur when this bone is connected to an armature node with the same name (ie. the parent is NOT a bone node)
                                }
                                if (uniqueBoneNames.Contains(parentNodeName))
                                {
                                    boneNodePointer = nodePtr;
                                    break;
                                }
                            }
                        }
                    }
                    if (boneNodePointer is null)
                    {
                        // Case 3: This bone is a bone with a (confirmed) sibling bone
                        for (int j = dupNodePointers.Count - 1; j >= 0; j--)
                        {
                            var nodePtr = dupNodePointers[j];
                            var node = (Node*)nodePtr;
                            if (node->MNumMeshes > 0)
                            {
                                continue;   // Mesh object node, so we can ignore it
                            }
                            var parentNode = node->MParent;
                            if (parentNode is not null)
                            {
                                bool hasBoneSibling = false;
                                foreach (var kv in bonePointerToNodePointerMap)
                                {
                                    var otherBoneNodePtr = kv.Value;
                                    var otherBoneNode = (Node*)otherBoneNodePtr;
                                    if (otherBoneNode->MParent == parentNode)
                                    {
                                        hasBoneSibling = true;
                                        break;
                                    }
                                }
                                if (hasBoneSibling)
                                {
                                    boneNodePointer = nodePtr;
                                    break;
                                }
                            }
                        }
                    }
                    if (boneNodePointer is null)
                    {
                        // Final case: We can only make a best guess
                        // This might occur if you just have a single bone, or we didn't detect any related bone because we are the first node being processed
                        Logger.Warning($"Unable to properly determine bone node due to duplicate name: {boneName}. The name must be unique to ensure the animation plays correctly.");
                        for (int j = dupNodePointers.Count - 1; j >= 0; j--)
                        {
                            var nodePtr = dupNodePointers[j];
                            var node = (Node*)nodePtr;
                            if (node->MNumMeshes > 0)
                            {
                                continue;   // Mesh object node, so we can ignore it
                            }
                            boneNodePointer = nodePtr;
                            break;
                        }
                    }
                }
                else
                {
                    // Only one node with the same name so this must be the bone's node
                    for (int nodeIdx = 0; nodeIdx < nodes.Count; nodeIdx++)
                    {
                        if (boneName == nodes[nodeIdx].Name)
                        {
                            if (TryGetNodePointerFromNodeIndex(nodePointerToNodeIndex, nodeIdx, out var ptr))
                            {
                                boneNodePointer = ptr;
                            }
                            else
                            {
                                System.Diagnostics.Debug.Fail($"Node index was not mapped to a node pointer.");
                            }
                            break;
                        }
                    }
                }
                if (boneNodePointer is IntPtr foundNodePointer)
                {
                    System.Diagnostics.Debug.Assert(!bonePointerToNodePointerMap.ContainsKey(bonePtr));
                    bonePointerToNodePointerMap[bonePtr] = foundNodePointer;
                }
            }

            return bonePointerToNodePointerMap;

            static bool TryGetNodePointerFromNodeIndex(Dictionary<IntPtr, int> nodePointerToNodeIndex, int nodeIndex, out IntPtr nodePointer)
            {
                foreach (var kv in nodePointerToNodeIndex)
                {
                    if (kv.Value == nodeIndex)
                    {
                        nodePointer = kv.Key;
                        return true;
                    }
                }

                nodePointer = default;
                return false;
            }
        }

        private unsafe Rendering.Skeleton ProcessSkeleton(Scene* scene)
        {
            var nodeNames = new Dictionary<IntPtr, string>();
            var duplicateNodeNameToNodePointers = new Dictionary<string, List<IntPtr>>();
            GenerateNodeNames(scene, nodeNames, duplicateNodeNameToNodePointers);

            // register the nodes and fill hierarchy
            var meshIndexToNodeIndex = new Dictionary<int, List<int>>();
            RegisterNodes(scene->MRootNode, -1, nodeNames, meshIndexToNodeIndex);

            return new Rendering.Skeleton
            {
                Nodes = nodes.ToArray()
            };
        }

        private unsafe AnimationInfo ProcessAnimations(Scene* scene, int animationIndex)
        {
            var animationData = new AnimationInfo();
            var visitedNodeNames = new HashSet<string>();

            var nodeNames = new Dictionary<IntPtr, string>();
            var duplicateNodeNameToNodePointers = new Dictionary<string, List<IntPtr>>();
            GenerateNodeNames(scene, nodeNames, duplicateNodeNameToNodePointers);

            // register the nodes and fill hierarchy
            var meshIndexToNodeIndex = new Dictionary<int, List<int>>();
            var nodePointerToNodeIndex = new Dictionary<IntPtr, int>();
            var duplicateNodeNameToNodeIndices = new Dictionary<string, List<int>>();
            RegisterNodes(scene->MRootNode, -1, nodeNames, meshIndexToNodeIndex, nodePointerToNodeIndex, duplicateNodeNameToNodeIndices);

            // Map the Bone pointers to their corresponding Node pointer
            var bonePointerToNodePointerMap = GenerateBoneToNodeMap(scene, nodePointerToNodeIndex, duplicateNodeNameToNodePointers);
            // Map the Bone name to the index of our internal 'nodes' list
            var boneNameToNodeIndex = new Dictionary<string, int>();
            foreach (var kv in bonePointerToNodePointerMap)
            {
                var bone = (Bone*)kv.Key;
                var boneName = bone->MName.AsString.CleanNodeName();
                if (boneNameToNodeIndex.ContainsKey(boneName))
                {
                    // A bone may appear on multple meshes, so only deal with the first encountered one.
                    // Also note we cannot handle the case of multiple armatures in the same 'scene' with the same bone names
                    // (this error is logged further down the code).
                    continue;
                }
                if (TryFindNodeIndexFromBone(bone, bonePointerToNodePointerMap, nodePointerToNodeIndex, out int nodeIndex))
                {
                    boneNameToNodeIndex[boneName] = nodeIndex;
                }
                else
                {
                    Logger.Error($"Failed to find node with the same bone name '{boneName}'");
                }
            }

            if (scene->MNumAnimations > 0)
            {
                if (animationIndex < 0)
                {
                    animationIndex = 0;
                    Logger.Warning("Specified animation index less than zero, using the first animation.");
                }

                if (animationIndex >= scene->MNumAnimations)
                {
                    animationIndex = (int)scene->MNumAnimations - 1;
                    Logger.Warning("There less animations in the file than the animation index, using the last animation.");
                }

                var aiAnim = scene->MAnimations[animationIndex];

                // animation speed
                var ticksPerSec = aiAnim->MTicksPerSecond;

                animationData.Duration = Utils.AiTimeToStrideTimeSpan(aiAnim->MDuration, ticksPerSec);

                // Assimp animations have two different channels of animations ((1) on Nodes, (2) on Meshes).
                // Nevertheless the second one do not seems to be usable in assimp 3.0 so it will be ignored here.

                // name of the animation (dropped)
                var animName = aiAnim->MName.AsString.CleanNodeName(); // used only be the logger

                // animation using meshes (not supported)
                for (uint meshAnimId = 0; meshAnimId < aiAnim->MNumMeshChannels; ++meshAnimId)
                {
                    var meshName = aiAnim->MMeshChannels[meshAnimId]->MName.AsString;
                    Logger.Warning($"Mesh animations are not currently supported. Animation '{animName}' on mesh {meshName} will be ignored");
                }

                // animation on nodes
                for (uint nodeAnimId = 0; nodeAnimId < aiAnim->MNumChannels; ++nodeAnimId)
                {
                    var nodeAnim = aiAnim->MChannels[nodeAnimId];
                    var nodeName = nodeAnim->MNodeName.AsString.CleanNodeName();

                    // TODO: Need to resample the animation created by the pivot chain into a single animation, have a look at the file hierarchy in Assimp's viewer to get a better clue
                    // See: 'IMPORT_FBX_PRESERVE_PIVOTS' above and https://github.com/assimp/assimp/discussions/4966
                    if (nodeAnim->MNodeName.AsString.Contains("$AssimpFbx$"))
                        Logger.Warning($"Animation '{animName}' contains a pivot bone ({nodeAnim->MNodeName.AsString}), we currently do not handle these. This animation may not resolve properly.");

                    if (visitedNodeNames.Add(nodeName))
                    {
                        ProcessNodeAnimation(animationData.AnimationClips, nodeAnim, ticksPerSec, duplicateNodeNameToNodeIndices, boneNameToNodeIndex);
                    }
                    else
                    {
                        Logger.Error($"Animation '{animName}' uses two nodes with the same name ({nodeAnim->MNodeName.AsString}). The animation cannot be resolved.");
                        return null;
                    }
                }

                // animation of morph target weights (after nodes, as they share the node's clip)
                for (uint morphAnimId = 0; morphAnimId < aiAnim->MNumMorphMeshChannels; ++morphAnimId)
                {
                    ProcessMorphAnimation(animationData.AnimationClips, scene, aiAnim->MMorphMeshChannels[morphAnimId], ticksPerSec, meshIndexToNodeIndex);
                }
            }

            return animationData;
        }

        private unsafe void ProcessMorphAnimation(Dictionary<string, AnimationClip> animationClips, Scene* scene, MeshMorphAnim* channel, double ticksPerSec, Dictionary<int, List<int>> meshIndexToNodeIndex)
        {
            // The channel names the node (glTF), the mesh, or "<mesh name>*<mesh index>" (FBX) owning the morph targets;
            // its keys index that mesh's anim meshes.
            var channelName = channel->MName.AsString;
            var nodeName = channelName.CleanNodeName();
            Silk.NET.Assimp.Mesh* mesh = null;
            int star = channelName.LastIndexOf('*');
            if (star >= 0 && int.TryParse(channelName.AsSpan(star + 1), out var meshIndex) && (uint)meshIndex < scene->MNumMeshes)
            {
                mesh = scene->MMeshes[meshIndex];
                nodeName = meshIndexToNodeIndex.TryGetValue(meshIndex, out var owners) && owners.Count > 0
                    ? nodes[owners[0]].Name
                    : channelName[..star].CleanNodeName();
            }
            else
            {
                foreach (var (index, nodeIndices) in meshIndexToNodeIndex)
                {
                    if (nodeIndices.Exists(nodeIndex => nodes[nodeIndex].Name == nodeName) || scene->MMeshes[index]->MName.AsString == channelName)
                    {
                        mesh = scene->MMeshes[index];
                        break;
                    }
                }
            }
            if (mesh == null)
            {
                Logger.Warning($"Morph animation channel '{channelName}' matches no mesh and will be ignored.");
                return;
            }

            // Like node animation: one clip per node, with one channel per target ("MorphWeights[<name>]").
            if (!animationClips.TryGetValue(nodeName, out var animationClip))
                animationClips.Add(nodeName, animationClip = new AnimationClip());

            var curves = new Dictionary<uint, AnimationCurve<float>>();
            for (uint keyId = 0; keyId < channel->MNumKeys; keyId++)
            {
                var key = channel->MKeys[keyId];
                for (uint i = 0; i < key.MNumValuesAndWeights; i++)
                {
                    uint target = key.MValues[i];
                    if (target >= mesh->MNumAnimMeshes || curves.ContainsKey(target))
                        continue;

                    // Same naming as ProcessMorphTargets, so curves match the imported target names.
                    var name = MorphTargetName(mesh->MAnimMeshes[target], (int)target);
                    if (name.Contains(']'))
                    {
                        Logger.Warning($"Morph target '{name}' cannot be animated: ']' is not allowed in animation paths.");
                        continue;
                    }
                    var curve = new AnimationCurve<float> { InterpolationType = AnimationCurveInterpolationType.Linear };
                    curves.Add(target, curve);
                    animationClip.AddCurve($"MorphWeights[{name}]", curve);
                }
            }

            // Targets missing from a key have weight 0 at that key.
            var lastKeyTime = new CompressedTimeSpan();
            for (uint keyId = 0; keyId < channel->MNumKeys; keyId++)
            {
                var key = channel->MKeys[keyId];
                lastKeyTime = Utils.AiTimeToStrideTimeSpan(key.MTime, ticksPerSec);
                foreach (var curve in curves.Values)
                {
                    curve.KeyFrames.Add(new KeyFrameData<float>(lastKeyTime, 0));
                }
                for (uint i = 0; i < key.MNumValuesAndWeights; i++)
                {
                    if (!curves.TryGetValue(key.MValues[i], out var curve))
                        continue;
                    var weight = (float)key.MWeights[i];
                    if (!float.IsFinite(weight))
                        throw new InvalidOperationException($"Morph animation channel '{channelName}' has a non-finite weight.");
                    curve.KeyFrames[^1] = new KeyFrameData<float>(lastKeyTime, weight);
                }
            }
            if (channel->MNumKeys > 0 && animationClip.Duration < lastKeyTime)
                animationClip.Duration = lastKeyTime;
        }

        private unsafe void ProcessNodeAnimation(Dictionary<string, AnimationClip> animationClips, NodeAnim* nodeAnim, double ticksPerSec, Dictionary<string, List<int>> duplicateNodeNameToNodeIndices, Dictionary<string, int> boneNameToNodeIndex)
        {
            // Find the nodes on which the animation is performed
            var nodeName = nodeAnim->MNodeName.AsString.CleanNodeName();

            var animationClip = new AnimationClip();

            // The translation
            ProcessAnimationCurveVector(animationClip, nodeAnim->MPositionKeys, nodeAnim->MNumPositionKeys, "Transform.Position", ticksPerSec, true);
            // The rotation
            ProcessAnimationCurveQuaternion(animationClip, nodeAnim->MRotationKeys, nodeAnim->MNumRotationKeys, "Transform.Rotation", ticksPerSec);
            // The scales
            ProcessAnimationCurveVector(animationClip, nodeAnim->MScalingKeys, nodeAnim->MNumScalingKeys, "Transform.Scale", ticksPerSec, false);

            string targetNodeName = null;
            if (duplicateNodeNameToNodeIndices.TryGetValue(nodeName, out var nodeIndices))
            {
                // Node name has remapped to be unique
                // For animation we assume the target is most likely a bone so we choose the bone node as a higher priority
                if (!boneNameToNodeIndex.TryGetValue(nodeName, out int nodeIndex))
                {
                    nodeIndex = nodeIndices[0];    // Just select the first duplicate node, and hope this is what animation was targeting
                    Logger.Warning($"Unable to properly determine target node for animation due to duplicate name: {nodeName}. The name must be unique to ensure the animation plays correctly.");
                }
                targetNodeName = nodes[nodeIndex].Name;
            }
            else
            {
                targetNodeName = nodeName;
            }

            if (animationClip.Curves.Count > 0)
                animationClips.Add(targetNodeName, animationClip);
        }

        /// <summary>
        /// Name of a morph target. Assimp names FBX blend shapes "Channel.Shape"; exporters such as Blender give both the
        /// same name, which is collapsed so the target matches its glTF name.
        /// </summary>
        private static unsafe string MorphTargetName(AnimMesh* target, int index)
        {
            var name = target->MName.AsString;
            if (string.IsNullOrWhiteSpace(name))
                return $"Morph{index}";
            int dot = name.IndexOf('.');
            return dot > 0 && name.AsSpan(0, dot).SequenceEqual(name.AsSpan(dot + 1)) ? name[..dot] : name;
        }

        private unsafe void ProcessAnimationCurveVector(AnimationClip animationClip, VectorKey* keys, uint nbKeys, string partialTargetName, double ticksPerSec, bool isTranslation)
        {
            var animationCurve = new AnimationCurve<Vector3>();

            // Switch to cubic implicit interpolation mode for Vector3
            animationCurve.InterpolationType = AnimationCurveInterpolationType.Cubic;

            var lastKeyTime = new CompressedTimeSpan();

            for (uint keyId = 0; keyId < nbKeys; ++keyId)
            {
                var aiKey = keys[keyId];

                var key = new KeyFrameData<Vector3>
                {
                    Time = lastKeyTime = Utils.AiTimeToStrideTimeSpan(aiKey.MTime, ticksPerSec),
                    Value = aiKey.MValue.ToStrideVector3()
                };

                if (isTranslation)
                {
                    // Change of basis: key.Value = (rootTransformInverse * Matrix4x4.CreateTranslation(key.Value) * rootTransform).Translation;
                    key.Value = Vector3.Transform(key.Value, rootTransform);
                }
                else
                {
                    // Change of basis: key.Value = the diagonal of rootTransformInverse * Matrix4x4.CreateScale(key.Value) * rootTransform
                    var scale = Vector3.One;
                    scale = Vector3.TransformNormal(scale, rootTransformInverse);
                    scale *= key.Value;
                    key.Value = Vector3.TransformNormal(scale, rootTransform);
                }

                animationCurve.KeyFrames.Add(key);
                if (keyId == 0 || keyId == nbKeys - 1) // discontinuity at animation first and last frame
                    animationCurve.KeyFrames.Add(key); // add 2 times the same frame at discontinuities to have null gradient
            }

            animationClip.AddCurve(partialTargetName, animationCurve, false);

            if (nbKeys > 0 && animationClip.Duration < lastKeyTime)
            {
                animationClip.Duration = lastKeyTime;
            }
        }

        private unsafe void ProcessAnimationCurveQuaternion(AnimationClip animationClip, QuatKey* keys, uint nbKeys, string partialTargetName, double ticksPerSec)
        {
            var animationCurve = new AnimationCurve<Quaternion>();

            var lastKeyTime = new CompressedTimeSpan();

            for (uint keyId = 0; keyId < nbKeys; ++keyId)
            {
                var aiKey = keys[keyId];
                var key = new KeyFrameData<Quaternion>
                {
                    Time = lastKeyTime = Utils.AiTimeToStrideTimeSpan(aiKey.MTime, ticksPerSec),
                    Value = aiKey.MValue.ToStrideQuaternion()
                };

                key.Value = Quaternion.Concatenate(Quaternion.Concatenate(rootOrientationInverse, key.Value), rootOrientation);

                animationCurve.KeyFrames.Add(key);
            }

            animationClip.AddCurve(partialTargetName, animationCurve, false);

            if (nbKeys > 0 && animationClip.Duration < lastKeyTime)
            {
                animationClip.Duration = lastKeyTime;
            }
        }

        private unsafe void GenerateUniqueNames(Dictionary<IntPtr, string> finalNames, List<string> baseNames, Func<int, IntPtr> objectToName, Dictionary<string, List<IntPtr>> duplicateNodeNameToNodePointers = null)
        {
            var itemNameTotalCount = new Dictionary<string, int>();
            var itemNameCurrentCount = new Dictionary<string, int>();
            var tempNames = new List<string>();

            for (var i = 0; i < baseNames.Count; ++i)
            {
                // Clean the name by removing unwanted characters
                var itemName = baseNames[i].CleanNodeName();

                tempNames.Add(itemName);

                // count the occurrences of this name
                if (!itemNameTotalCount.TryAdd(itemName, 1))
                    itemNameTotalCount[itemName]++;
            }

            for (var i = 0; i < baseNames.Count; ++i)
            {
                var lItem = objectToName(i);
                var itemName = tempNames[i];

                if (itemNameTotalCount[itemName] > 1)
                {
                    if (!itemNameCurrentCount.TryAdd(itemName, 1))
                    {
                        itemNameCurrentCount[itemName]++;
                    }
                    if (duplicateNodeNameToNodePointers is not null)
                    {
                        var nodePointers = duplicateNodeNameToNodePointers.GetOrCreateValue(itemName);
                        nodePointers.Add(lItem);
                    }

                    itemName = itemName + "_" + itemNameCurrentCount[itemName].ToString(CultureInfo.InvariantCulture);
                }

                finalNames.Add(lItem, itemName);
            }
        }

        private unsafe void GenerateMeshNames(Scene* scene, Dictionary<IntPtr, string> meshNames)
        {
            var baseNames = new List<string>();
            for (uint i = 0; i < scene->MNumMeshes; i++)
            {
                var lMesh = scene->MMeshes[i];
                baseNames.Add(lMesh->MName.AsString.CleanNodeName());
            }
            GenerateUniqueNames(meshNames, baseNames, i => (IntPtr)scene->MMeshes[i]);
        }

        private unsafe void GenerateAnimationNames(Scene* scene, Dictionary<IntPtr, string> animationNames)
        {
            var baseNames = new List<string>();
            for (uint i = 0; i < scene->MNumAnimations; i++)
            {
                var lAnimation = scene->MAnimations[i];
                var animationName = lAnimation->MName.AsString.CleanNodeName();
                baseNames.Add(animationName);
            }

            GenerateUniqueNames(animationNames, baseNames, i => (IntPtr)scene->MAnimations[i]);
        }

        private unsafe void GenerateNodeNames(Scene* scene, Dictionary<IntPtr, string> nodeNames, Dictionary<string, List<IntPtr>> duplicateNodeNameToNodePointers = null)
        {
            var baseNames = new List<string>();
            var orderedNodes = new List<IntPtr>();

            GetNodeNames(scene->MRootNode, baseNames, orderedNodes);
            GenerateUniqueNames(nodeNames, baseNames, i => orderedNodes[i], duplicateNodeNameToNodePointers);
        }

        private unsafe void GetNodeNames(Node* node, List<string> nodeNames, List<IntPtr> orderedNodes)
        {
            nodeNames.Add(node->MName.AsString.CleanNodeName());
            orderedNodes.Add((IntPtr)node);

            for (uint i = 0; i < node->MNumChildren; ++i)
            {
                GetNodeNames(node->MChildren[i], nodeNames, orderedNodes);
            }
        }

        private unsafe void RegisterNodes(
            Node* fromNode, int parentIndex,
            Dictionary<IntPtr, string> nodeNames, Dictionary<int, List<int>> meshIndexToNodeIndex,
            Dictionary<IntPtr, int> nodePointerToNodeIndex = null, Dictionary<string, List<int>> duplicateNodeNameToNodeIndices = null)
        {
            var nodeIndex = nodes.Count;

            // assign the index of the node to the index of the mesh
            for (uint m = 0; m < fromNode->MNumMeshes; ++m)
            {
                var meshIndex = fromNode->MMeshes[m];

                if (!meshIndexToNodeIndex.TryGetValue((int)meshIndex, out var nodeIndices))
                {
                    nodeIndices = new List<int>();
                    meshIndexToNodeIndex.Add((int)meshIndex, nodeIndices);
                }

                nodeIndices.Add(nodeIndex);
            }

            // Create node
            var modelNodeDefinition = new ModelNodeDefinition
            {
                ParentIndex = parentIndex,
                Name = nodeNames[(IntPtr)fromNode],
                Flags = ModelNodeFlags.Default
            };

            // Extract scene scaling and rotation from the root node.
            // Bake scaling into all node's positions and rotation into the 1st-level nodes.

            if (parentIndex == -1)
            {
                rootTransform = fromNode->MTransformation.ToStrideMatrix();

                rootTransform.Decompose(out var rootScaling, out rootOrientation, out var rootTranslation);

                Matrix4x4.InvertSafe(rootTransform, out rootTransformInverse);
                rootOrientationInverse = Quaternion.Inverse(rootOrientation);

                modelNodeDefinition.Transform.Rotation = Quaternion.Identity;
                modelNodeDefinition.Transform.Scale = Vector3.One;
            }
            else
            {
                var transform = fromNode->MTransformation.ToStrideMatrix();
                transform.Decompose(out modelNodeDefinition.Transform.Scale, out modelNodeDefinition.Transform.Rotation, out modelNodeDefinition.Transform.Position);
            }

            nodes.Add(modelNodeDefinition);

            if (nodePointerToNodeIndex is not null)
            {
                nodePointerToNodeIndex.Add((IntPtr)fromNode, nodeIndex);
            }
            if (duplicateNodeNameToNodeIndices is not null)
            {
                string originalNodeName = fromNode->MName.AsString.CleanNodeName();
                if (!string.IsNullOrWhiteSpace(originalNodeName) && !string.Equals(originalNodeName, modelNodeDefinition.Name))
                {
                    if (!duplicateNodeNameToNodeIndices.TryGetValue(originalNodeName, out var nodeIndices))
                    {
                        nodeIndices = new();
                        duplicateNodeNameToNodeIndices[originalNodeName] = nodeIndices;
                        Logger.Info($"Duplicate node name found in model: {originalNodeName}. Model might not appear correctly if this node is a bone, or animations may not play correctly if this is a target node.");
                    }
                    nodeIndices.Add(nodeIndex);
                }
            }

            // register the children
            for (uint child = 0; child < fromNode->MNumChildren; ++child)
            {
                RegisterNodes(fromNode->MChildren[child], nodeIndex, nodeNames, meshIndexToNodeIndex, nodePointerToNodeIndex, duplicateNodeNameToNodeIndices);
            }
        }

        private unsafe MeshInfo ProcessMesh(Scene* scene, Silk.NET.Assimp.Mesh* mesh, Dictionary<IntPtr, string> meshNames, Dictionary<IntPtr, int> nodePointerToNodeIndex, Dictionary<IntPtr, IntPtr> bonePointerToNodePointerMap)
        {
            // SortByPType gives lines and points meshes of their own (an FBX rig's control shapes, for example). They have no surface to draw, and their faces don't have 3 indices.
            if ((mesh->MPrimitiveTypes & (uint)Silk.NET.Assimp.PrimitiveType.Triangle) == 0)
            {
                Logger.Info($"Mesh {meshNames[(IntPtr)mesh]} has no triangles and is skipped.");
                return null;
            }

            List<MeshBoneDefinition> bones = null;
            var hasSkinningPosition = false;
            var hasSkinningNormal = false;
            var totalClusterCount = 0;
            var drawData = new MeshDraw();
            // Build the bone's indices/weights and attach bones to NodeData
            //(bones info are present in the mesh so that is why we have to perform that here)

            var vertexIndexToBoneIdWeight = new List<List<(short boneIndex, float weight)>>();
            if (mesh->MNumBones > 0)
            {
                bones = new List<MeshBoneDefinition>();

                // TODO: change this to support shared meshes across nodes

                // size of the array is already known
                vertexIndexToBoneIdWeight.Capacity = (int)mesh->MNumVertices;
                for (var i = 0; i < (int)mesh->MNumVertices; i++)
                {
                    vertexIndexToBoneIdWeight.Add(new List<(short, float)>());
                }

                // Build skinning clusters and fill controls points data structure
                for (uint boneId = 0; boneId < mesh->MNumBones; ++boneId)
                {
                    var bone = mesh->MBones[boneId];

                    // Fill controlPts with bone controls on the mesh
                    for (uint vtxWeightId = 0; vtxWeightId < bone->MNumWeights; ++vtxWeightId)
                    {
                        var vtxWeight = bone->MWeights[vtxWeightId];
                        vertexIndexToBoneIdWeight[(int)vtxWeight.MVertexId].Add(((short)boneId, vtxWeight.MWeight));
                    }

                    // Find the node where the bone is mapped
                    if (!TryFindNodeIndexFromBone(bone, bonePointerToNodePointerMap, nodePointerToNodeIndex, out int nodeIndex))
                    {
                        var boneName = bone->MName.AsString.CleanNodeName();
                        Logger.Error($"No node found for name {boneId}:{boneName}");
                        nodeIndex = 0;
                    }

                    bones.Add(new MeshBoneDefinition
                    {
                        NodeIndex = nodeIndex,
                        LinkToMeshMatrix = rootTransformInverse * bone->MOffsetMatrix.ToStrideMatrix() * rootTransform
                    });
                }

                NormalizeVertexWeights(vertexIndexToBoneIdWeight, NumberOfBonesPerVertex);

                totalClusterCount = (int)mesh->MNumBones;
                if (totalClusterCount > 0)
                {
                    hasSkinningPosition = true;
                    hasSkinningNormal = mesh->MNormals != null;
                }
            }

            // Build the vertex declaration
            var vertexElements = new List<VertexElement>();
            var vertexStride = 0;

            var positionOffset = vertexStride;
            vertexElements.Add(VertexElement.Position<Vector3>(0, vertexStride));
            vertexStride += sizeof(Vector3);

            var normalOffset = vertexStride;
            if (mesh->MNormals != null)
            {
                vertexElements.Add(VertexElement.Normal<Vector3>(0, vertexStride));
                vertexStride += sizeof(Vector3);
            }

            var uvOffset = vertexStride;
            var sizeUV = sizeof(Vector2); // 3D uv not supported
            for (uint uvChannel = 0; uvChannel < Utils.GetNumUVChannels(mesh); ++uvChannel)
            {
                vertexElements.Add(VertexElement.TextureCoordinate<Vector2>((int)uvChannel, vertexStride));
                vertexStride += sizeUV;
            }

            var colorOffset = vertexStride;
            var sizeColor = sizeof(Color);
            for (uint colorChannel = 0; colorChannel < Utils.GetNumColorChannels(mesh); ++colorChannel)
            {
                vertexElements.Add(VertexElement.Color<Color>((int)colorChannel, vertexStride));
                vertexStride += sizeColor;
            }

            // Tangents are stored as float4 with the bitangent sign in W, which is what the shaders read.
            var tangentOffset = vertexStride;
            Vector3[] uvBitangents = null;
            if (mesh->MTangents != null)
            {
                vertexElements.Add(VertexElement.Tangent<Vector4>(0, vertexStride));
                vertexStride += sizeof(Vector4);
                uvBitangents = ComputeUVBitangents(mesh);
            }
            var rootHandedness = rootTransform.GetDeterminant() < 0 ? -1.0f : 1.0f;

            var blendIndicesOffset = vertexStride;
            var controlPointIndices16 = totalClusterCount > 256;
            if (vertexIndexToBoneIdWeight.Count > 0)
            {
                if (controlPointIndices16)
                {
                    vertexElements.Add(new VertexElement("BLENDINDICES", 0, PixelFormat.R16G16B16A16_UInt, vertexStride));
                    vertexStride += sizeof(ushort) * 4;
                }
                else
                {
                    vertexElements.Add(new VertexElement("BLENDINDICES", 0, PixelFormat.R8G8B8A8_UInt, vertexStride));
                    vertexStride += sizeof(byte) * 4;
                }
            }

            var blendWeightOffset = vertexStride;
            if (vertexIndexToBoneIdWeight.Count > 0)
            {
                vertexElements.Add(new VertexElement("BLENDWEIGHT", 0, PixelFormat.R32G32B32A32_Float, vertexStride));
                vertexStride += sizeof(float) * 4;
            }

            // Build the vertices data buffer
            var vertexBuffer = new byte[vertexStride * mesh->MNumVertices];
            fixed (byte* vertexBufferPtr = &vertexBuffer[0])
            {
                var vbPointer = vertexBufferPtr;
                for (uint i = 0; i < mesh->MNumVertices; i++)
                {
                    var positionPointer = (Vector3*)(vbPointer + positionOffset);
                    *positionPointer = mesh->MVertices[i].ToStrideVector3();

                    *positionPointer = Vector3.Transform(*positionPointer, rootTransform);

                    if (mesh->MNormals != null)
                    {
                        var normalPointer = (Vector3*)(vbPointer + normalOffset);
                        *normalPointer = mesh->MNormals[i].ToStrideVector3();

                        *normalPointer = Vector3.TransformNormal(*normalPointer, rootTransform);

                        if (float.IsNaN(normalPointer->X) || float.IsNaN(normalPointer->Y) || float.IsNaN(normalPointer->Z))
                            *normalPointer = new Vector3(1, 0, 0);
                        else
                            *normalPointer = Vector3.NormalizeSafe(*normalPointer);
                    }

                    for (uint uvChannel = 0; uvChannel < Utils.GetNumUVChannels(mesh); ++uvChannel)
                    {
                        var textureCoord = mesh->MTextureCoords[(int)uvChannel][i];
                        *((Vector2*)(vbPointer + uvOffset + sizeUV * uvChannel)) = new Vector2(textureCoord.X, textureCoord.Y); // 3D uv not supported
                    }

                    for (uint colorChannel = 0; colorChannel < Utils.GetNumColorChannels(mesh); ++colorChannel)
                    {
                        var color = mesh->MColors[(int)colorChannel][i].ToStrideColor();
                        *((Color*)(vbPointer + colorOffset + sizeColor * colorChannel)) = color;
                    }

                    if (mesh->MTangents != null)
                    {
                        var tangent = mesh->MTangents[i].ToStrideVector3();
                        float handedness;
                        if (float.IsNaN(tangent.X) || float.IsNaN(tangent.Y) || float.IsNaN(tangent.Z) || mesh->MNormals == null)
                        {
                            var normal = mesh->MNormals != null ? *(Vector3*)(vbPointer + normalOffset) : Vector3.UnitZ;
                            Vector3 c1 = Vector3.Cross(normal, new Vector3(0.0f, 0.0f, 1.0f));
                            Vector3 c2 = Vector3.Cross(normal, new Vector3(0.0f, 1.0f, 0.0f));
                            tangent = c1.LengthSquared() > c2.LengthSquared() ? c1 : c2;
                            handedness = 1.0f;
                        }
                        else
                        {
                            var uvBitangent = uvBitangents?[i] ?? Vector3.Zero;
                            handedness = Vector3.Dot(Vector3.Cross(mesh->MNormals[i].ToStrideVector3(), tangent), uvBitangent) < 0 ? -rootHandedness : rootHandedness;
                            tangent = Vector3.TransformNormal(tangent, rootTransform);
                        }
                        tangent = Vector3.NormalizeSafe(tangent);
                        *(Vector4*)(vbPointer + tangentOffset) = new Vector4(tangent, handedness);
                    }

                    if (vertexIndexToBoneIdWeight.Count > 0)
                    {
                        for (var bone = 0; bone < NumberOfBonesPerVertex; ++bone)
                        {
                            if (controlPointIndices16)
                            {
                                ((ushort*)(vbPointer + blendIndicesOffset))[bone] = (ushort)vertexIndexToBoneIdWeight[(int)i][bone].Item1;
                            }
                            else
                            {
                                (vbPointer + blendIndicesOffset)[bone] = (byte)vertexIndexToBoneIdWeight[(int)i][bone].Item1;
                            }

                            ((float*)(vbPointer + blendWeightOffset))[bone] = vertexIndexToBoneIdWeight[(int)i][bone].Item2;
                        }
                    }

                    vbPointer += vertexStride;
                }
            }

            // Build the indices data buffer
            var nbIndices = (int)(3 * mesh->MNumFaces);
            var is32BitIndex = mesh->MNumVertices > 65535;
            int arraySize = is32BitIndex ? sizeof(uint) * nbIndices : sizeof(ushort) * nbIndices;

            //Mesh has no vertices
            if(arraySize < 1)
            {
                return null;
            }

            byte[] indexBuffer = new byte[arraySize];

            fixed (byte* indexBufferPtr = &indexBuffer[0])
            {
                var ibPointer = indexBufferPtr;

                for (uint i = 0; i < mesh->MNumFaces; i++)
                {
                    if (is32BitIndex)
                    {
                        for (int j = 0; j < 3; ++j)
                        {
                            *((uint*)ibPointer) = mesh->MFaces[(int)i].MIndices[j];
                            ibPointer += sizeof(uint);
                        }
                    }
                    else
                    {
                        for (int j = 0; j < 3; ++j)
                        {
                            *((ushort*)ibPointer) = (ushort)(mesh->MFaces[(int)i].MIndices[j]);
                            ibPointer += sizeof(ushort);
                        }
                    }
                }
            }

            // Build the mesh data
            var vertexDeclaration = new VertexDeclaration(vertexElements.ToArray());
            var vertexBufferBinding = new VertexBufferBinding(GraphicsSerializerExtensions.ToSerializableVersion(new BufferData(BufferFlags.VertexBuffer, vertexBuffer)), vertexDeclaration, (int)mesh->MNumVertices, vertexDeclaration.VertexStride, 0);
            var indexBufferBinding = new IndexBufferBinding(GraphicsSerializerExtensions.ToSerializableVersion(new BufferData(BufferFlags.IndexBuffer, indexBuffer)), is32BitIndex, (int)nbIndices, 0);


            drawData.VertexBuffers = new VertexBufferBinding[] { vertexBufferBinding };
            drawData.IndexBuffer = indexBufferBinding;
            drawData.PrimitiveType = PrimitiveType.TriangleList;
            drawData.DrawCount = (int)nbIndices;

            return new MeshInfo
            {
                Draw = drawData,
                Name = meshNames[(IntPtr)mesh],
                Bones = bones,
                MaterialIndex = (int)mesh->MMaterialIndex,
                HasSkinningPosition = hasSkinningPosition,
                HasSkinningNormal = hasSkinningNormal,
                TotalClusterCount = totalClusterCount,
                MorphTargets = ProcessMorphTargets(mesh),
            };
        }

        private unsafe MeshMorphData ProcessMorphTargets(Silk.NET.Assimp.Mesh* mesh)
        {
            if (mesh->MNumAnimMeshes == 0) return null;
            if (mesh->MAnimMeshes == null || mesh->MNumAnimMeshes > MeshMorphData.MaxTargetCount)
                throw new InvalidOperationException("Morph target table is missing or exceeds the 16-bit shape limit.");
            var names = new string[mesh->MNumAnimMeshes];
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            var vertexCount = (int)mesh->MNumVertices;
            var generator = CreateMorphFrameGenerator(mesh);
            var shapes = new MorphShapeImport[names.Length];
            for (int shape = 0; shape < names.Length; shape++)
            {
                var target = mesh->MAnimMeshes[shape];
                if (target == null || target->MNumVertices != mesh->MNumVertices)
                    throw new InvalidOperationException($"Morph target {shape} has incompatible vertex topology.");
                names[shape] = MorphTargetName(target, shape);
                if (!usedNames.Add(names[shape])) throw new InvalidOperationException($"Duplicate morph target name '{names[shape]}'.");

                bool fileNormals = target->MNormals != null && mesh->MNormals != null;
                bool fileTangents = target->MTangents != null && mesh->MTangents != null;
                bool generateNormals = MorphNormals == MorphDeltaSource.Generate || (MorphNormals == MorphDeltaSource.ImportOrGenerate && !fileNormals);
                bool generateTangents = mesh->MTangents != null && (MorphTangents == MorphDeltaSource.Generate || (MorphTangents == MorphDeltaSource.ImportOrGenerate && !fileTangents));
                if ((generateNormals && generator == null) || (generateTangents && generator?.CanGenerateTangents != true))
                    Logger.Warning($"Morph '{names[shape]}': normal or tangent deltas cannot be generated (missing triangles, normals or UVs); those deltas remain zero.");
                if ((MorphNormals == MorphDeltaSource.Import && !fileNormals) || (MorphTangents == MorphDeltaSource.Import && mesh->MTangents != null && !fileTangents))
                    Logger.Warning($"Morph '{names[shape]}' has missing normal or tangent attributes; those deltas remain zero.");
                shapes[shape] = new MorphShapeImport
                {
                    ImportNormals = fileNormals && MorphNormals is MorphDeltaSource.Import or MorphDeltaSource.ImportOrGenerate,
                    ImportTangents = fileTangents && MorphTangents is MorphDeltaSource.Import or MorphDeltaSource.ImportOrGenerate,
                    GenerateNormals = generateNormals && generator != null,
                    GenerateTangents = generateTangents && generator?.CanGenerateTangents == true,
                };
            }

            // Targets are independent: convert them in parallel, each thread with its own generator scratch memory.
            var meshPointer = (nint)mesh;
            System.Threading.Tasks.Parallel.For(0, names.Length, () => generator?.CreateScratch(), (shape, _, scratch) =>
            {
                ProcessMorphTarget((Silk.NET.Assimp.Mesh*)meshPointer, shape, shapes[shape], generator, scratch);
                return scratch;
            }, _ => { });

            var entries = new List<MeshMorphEntry>();
            bool hasNormals = false, hasTangents = false;
            for (int shape = 0; shape < names.Length; shape++)
            {
                entries.AddRange(shapes[shape].Entries);
                hasNormals |= shapes[shape].ImportNormals || shapes[shape].GenerateNormals;
                hasTangents |= shapes[shape].ImportTangents || shapes[shape].GenerateTangents;
                if (shapes[shape].FlippedTangents > 0)
                    Logger.Warning($"Morph '{names[shape]}' mirrors the tangent frame at {shapes[shape].FlippedTangents} vertices; their tangent deltas are ignored.");
            }
            return MeshMorphData.Create(vertexCount, names, entries, hasNormals, hasTangents);
        }

        private sealed class MorphShapeImport
        {
            public bool ImportNormals;
            public bool ImportTangents;
            public bool GenerateNormals;
            public bool GenerateTangents;
            public List<MeshMorphEntry> Entries;
            public int FlippedTangents;
        }

        private unsafe void ProcessMorphTarget(Silk.NET.Assimp.Mesh* mesh, int shape, MorphShapeImport import, MorphFrameGenerator generator, MorphFrameGenerator.Scratch scratch)
        {
            var target = mesh->MAnimMeshes[shape];
            var vertexCount = (int)mesh->MNumVertices;
            var movedVertices = new List<int>();
            if (target->MVertices != null)
            {
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    if (target->MVertices[vertex] != mesh->MVertices[vertex])
                        movedVertices.Add(vertex);
                }
            }

            bool generate = import.GenerateNormals || import.GenerateTangents;
            if (generate)
            {
                var positions = target->MVertices != null ? target->MVertices : mesh->MVertices;
                generator.Generate(new ReadOnlySpan<Vector3>(positions, vertexCount), movedVertices, import.GenerateTangents, scratch);
            }

            import.Entries = new List<MeshMorphEntry>();
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                var position = target->MVertices != null
                    ? Vector3.TransformNormal(target->MVertices[vertex].ToStrideVector3() - mesh->MVertices[vertex].ToStrideVector3(), rootTransform) : Vector3.Zero;
                bool generated = generate && scratch.Contains(vertex);
                var normal = import.ImportNormals ? MorphDirection(target->MNormals[vertex].ToStrideVector3(), mesh->MNormals[vertex].ToStrideVector3())
                    : import.GenerateNormals && generated ? GeneratedMorphDirection(scratch.Normals[vertex], generator.BaseNormals[vertex]) : Vector3.Zero;
                var tangent = import.ImportTangents ? MorphDirection(target->MTangents[vertex].ToStrideVector3(), mesh->MTangents[vertex].ToStrideVector3())
                    : import.GenerateTangents && generated ? GeneratedMorphDirection(scratch.Tangents[vertex], generator.BaseTangents[vertex]) : Vector3.Zero;
                if (import.ImportTangents && import.ImportNormals && target->MBitangents != null && mesh->MBitangents != null)
                {
                    float baseSign = Vector3.Dot(Vector3.Cross(mesh->MNormals[vertex].ToStrideVector3(), mesh->MTangents[vertex].ToStrideVector3()), mesh->MBitangents[vertex].ToStrideVector3());
                    float targetSign = Vector3.Dot(Vector3.Cross(target->MNormals[vertex].ToStrideVector3(), target->MTangents[vertex].ToStrideVector3()), target->MBitangents[vertex].ToStrideVector3());
                    // Handedness is not encoded; keep the base tangent where the target frame is mirrored.
                    // Importers often regenerate target tangents (e.g. FBX), which can flip at seams.
                    if ((baseSign < 0) != (targetSign < 0)) { tangent = Vector3.Zero; import.FlippedTangents++; }
                }
                var entry = MeshMorphEntry.Create((uint)vertex, (ushort)shape, position, normal, tangent);
                if (!entry.IsZero) import.Entries.Add(entry);
            }
        }

        private unsafe MorphFrameGenerator CreateMorphFrameGenerator(Silk.NET.Assimp.Mesh* mesh)
        {
            bool needed = MorphNormals is MorphDeltaSource.ImportOrGenerate or MorphDeltaSource.Generate
                || MorphTangents is MorphDeltaSource.ImportOrGenerate or MorphDeltaSource.Generate;
            if (!needed || mesh->MNormals == null || mesh->MFaces == null)
                return null;

            var vertexCount = (int)mesh->MNumVertices;
            var positions = new Vector3[vertexCount];
            var normals = new Vector3[vertexCount];
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                positions[vertex] = mesh->MVertices[vertex].ToStrideVector3();
                normals[vertex] = mesh->MNormals[vertex].ToStrideVector3();
            }

            Vector2[] uvs = null;
            if (mesh->MTextureCoords[0] != null && mesh->MTangents != null)
            {
                uvs = new Vector2[vertexCount];
                for (int vertex = 0; vertex < vertexCount; vertex++)
                    uvs[vertex] = new Vector2(mesh->MTextureCoords[0][vertex].X, mesh->MTextureCoords[0][vertex].Y);
            }

            var triangles = new List<int>((int)mesh->MNumFaces * 3);
            for (int face = 0; face < mesh->MNumFaces; face++)
            {
                if (mesh->MFaces[face].MNumIndices != 3)
                    continue;
                for (int corner = 0; corner < 3; corner++)
                    triangles.Add((int)mesh->MFaces[face].MIndices[corner]);
            }
            return triangles.Count == 0 ? null : new MorphFrameGenerator(positions, normals, uvs, triangles.ToArray());
        }

        private Vector3 GeneratedMorphDirection(Vector3 target, Vector3 basis)
        {
            // Degenerate geometry has no computed direction; that vertex keeps a zero delta.
            if (target.NearEquals(Vector3.Zero) || basis.NearEquals(Vector3.Zero))
                return Vector3.Zero;
            return MorphDirection(target, basis);
        }

        private Vector3 MorphDirection(Vector3 target, Vector3 basis)
        {
            // Match the base import's direction transform. Normalize attributes, never their delta.
            target = Vector3.TransformNormal(target, rootTransform);
            basis = Vector3.TransformNormal(basis, rootTransform);
            if (!float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z) || !float.IsFinite(target.LengthSquared()) || target.LengthSquared() <= 0 ||
                !float.IsFinite(basis.X) || !float.IsFinite(basis.Y) || !float.IsFinite(basis.Z) || !float.IsFinite(basis.LengthSquared()) || basis.LengthSquared() <= 0)
                throw new InvalidOperationException("Morph direction attributes must be finite and nonzero.");
            return Vector3.Normalize(target) - Vector3.Normalize(basis);
        }

        /// <summary>
        /// Returns true if <paramref name="nodeIndex"/> on <see cref="nodes"/> corresponding to this <paramref name="bone"/> was found.
        /// </summary>
        private unsafe bool TryFindNodeIndexFromBone(Bone* bone, Dictionary<IntPtr, IntPtr> bonePointerToNodePointerMap, Dictionary<IntPtr, int> nodePointerToNodeIndex, out int nodeIndex)
        {
            if (bonePointerToNodePointerMap.TryGetValue((IntPtr)bone, out var nodePointer))
            {
                return nodePointerToNodeIndex.TryGetValue(nodePointer, out nodeIndex);
            }
            nodeIndex = -1;
            return false;
        }

        private void NormalizeVertexWeights(List<List<(short, float)>> controlPts, int nbBoneByVertex)
        {
            for (var vertexId = 0; vertexId < controlPts.Count; ++vertexId)
            {
                var curVertexWeights = controlPts[vertexId];

                // check that one vertex has not more than 'nbBoneByVertex' associated bones
                if (curVertexWeights.Count > nbBoneByVertex)
                {
                    Logger.Warning(
                        $"The input file contains vertices that are associated to more than {curVertexWeights.Count} bones. In current version of the system, a single vertex can only be associated to {nbBoneByVertex} bones. Extra bones will be ignored",
                        new ArgumentOutOfRangeException("To much bones influencing a single vertex"));
                }

                // resize the weights so that they contains exactly the number of bone weights required
                while (curVertexWeights.Count < nbBoneByVertex)
                {
                    curVertexWeights.Add((0, 0));
                }

                var totalWeight = 0.0f;
                for (var boneId = 0; boneId < nbBoneByVertex; ++boneId)
                    totalWeight += curVertexWeights[boneId].Item2;

                if (totalWeight <= float.Epsilon) // Assimp weights are positive, so in this case all weights are nulls
                    continue;

                for (var boneId = 0; boneId < nbBoneByVertex; ++boneId)
                    curVertexWeights[boneId] = (curVertexWeights[boneId].Item1, curVertexWeights[boneId].Item2 / totalWeight);
            }
        }


        private unsafe void ExtractEmbededTexture(Scene* scene, string importFieName)
        {
            string dir = Path.GetDirectoryName(importFieName);
            for (uint i = 0; i < scene->MNumTextures; ++i)
            {
                var texture = scene->MTextures[i];
                if (string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(texture->MFilename.AsString)))
                    SetTextureName(texture, $"{Path.GetFileNameWithoutExtension(importFieName)}_texture{i}");

                if (!Material.Materials.TryGetTextureFileName(texture, out var texFileName, out var errorMessage))
                {
                    Logger.Error(errorMessage);
                    continue;
                }
                string fullName = Path.Combine(dir, texFileName);
                CreateTextureFile(texture, fullName);
            }
        }

        /// <summary>
        /// Accumulates, per vertex, the direction in which the first texture coordinate's V increases.
        /// Its side of the normal-tangent plane gives the tangent frame's handedness, as in <see cref="VertexHelper.GenerateTangentBinormal"/>,
        /// independently of how the source format or Assimp stores bitangents.
        /// </summary>
        private static unsafe Vector3[] ComputeUVBitangents(Silk.NET.Assimp.Mesh* mesh)
        {
            if (mesh->MTextureCoords[0] == null)
                return null;

            var uvs = mesh->MTextureCoords[0];
            var bitangents = new Vector3[mesh->MNumVertices];
            for (uint f = 0; f < mesh->MNumFaces; f++)
            {
                var face = mesh->MFaces[f];
                if (face.MNumIndices != 3)
                    continue;

                uint a = face.MIndices[0], b = face.MIndices[1], c = face.MIndices[2];
                var edge1 = mesh->MVertices[b].ToStrideVector3() - mesh->MVertices[a].ToStrideVector3();
                var edge2 = mesh->MVertices[c].ToStrideVector3() - mesh->MVertices[a].ToStrideVector3();
                var uvEdge1 = new Vector2(uvs[b].X - uvs[a].X, uvs[b].Y - uvs[a].Y);
                var uvEdge2 = new Vector2(uvs[c].X - uvs[a].X, uvs[c].Y - uvs[a].Y);

                var determinant = uvEdge1.X * uvEdge2.Y - uvEdge2.X * uvEdge1.Y;
                if (MathUtil.IsZero(determinant))
                    continue;

                var bitangent = (uvEdge1.X * edge2 - uvEdge2.X * edge1) / determinant;
                bitangents[a] += bitangent;
                bitangents[b] += bitangent;
                bitangents[c] += bitangent;
            }
            return bitangents;
        }

        /// <summary>
        /// Names an embedded texture that has no file name (common in GLB files), so its extracted file and asset don't collide with other textures.
        /// </summary>
        private static unsafe void SetTextureName(Silk.NET.Assimp.Texture* texture, string name)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(name);
            var length = Math.Min(bytes.Length, (int)Assimp.Maxlen - 1);
            for (var i = 0; i < length; i++)
                texture->MFilename.Data[i] = bytes[i];
            texture->MFilename.Data[length] = 0;
            texture->MFilename.Length = (uint)length;
        }

        private unsafe void CreateTextureFile(Silk.NET.Assimp.Texture* texture, string path)
        {
            var texel = texture->PcData;
            var arraySize = texture->MWidth;
            byte[] buffer = new byte[texture->MWidth];
            fixed (byte* bufferPointer = buffer)
            {
                var sourcePointer = (byte*)texture->PcData;
                MemoryUtilities.CopyWithAlignmentFallback(bufferPointer, sourcePointer, arraySize);
            }
            System.IO.File.WriteAllBytes(path, buffer);
        }

        private unsafe Dictionary<string, MaterialAsset> ExtractMaterials(Scene* scene, Dictionary<IntPtr, string> materialNames)
        {
            GenerateMaterialNames(scene, materialNames);

            var gltfBuilder = Material.GltfMaterialBuilder.IsGltfFile(vfsInputFilename) ? new Material.GltfMaterialBuilder(assimp, scene, Logger) : null;

            var materials = new Dictionary<string, MaterialAsset>();
            for (uint i = 0; i < scene->MNumMaterials; i++)
            {
                var lMaterial = scene->MMaterials[i];
                var materialName = ToMaterialSlotName(materialNames[(IntPtr)lMaterial]);

                materials.Add(materialName, gltfBuilder?.Build(lMaterial, materialName) ?? ProcessMeshMaterial(scene, lMaterial));
            }
            return materials;
        }

        private unsafe void GenerateMaterialNames(Scene* scene, Dictionary<IntPtr, string> materialNames)
        {
            var baseNames = new List<string>();
            for (uint i = 0; i < scene->MNumMaterials; i++)
            {
                var lMaterial = scene->MMaterials[i];

                var aiMaterial = new AssimpString();
                var materialName = assimp.GetMaterialString(lMaterial, Assimp.MaterialNameBase, 0, 0, ref aiMaterial) == Return.Success ? aiMaterial.AsString : "Material";
                baseNames.Add(materialName);
            }

            GenerateUniqueNames(materialNames, baseNames, i => (IntPtr)scene->MMaterials[i]);
        }

        private unsafe MaterialAsset ProcessMeshMaterial(Scene* scene, Silk.NET.Assimp.Material* pMaterial)
        {
            var finalMaterial = new MaterialAsset();

            float specPower = 0;
            float opacity = 0;

            bool hasDiffColor = false;
            bool hasSpecColor = false;
            bool hasAmbientColor = false;
            bool hasEmissiveColor = false;
            bool hasReflectiveColor = false;
            bool hasSpecPower = false;
            bool hasOpacity = false;

            var diffColor = System.Numerics.Vector4.Zero;
            var specColor = System.Numerics.Vector4.Zero;
            var ambientColor = System.Numerics.Vector4.Zero;
            var emissiveColor = System.Numerics.Vector4.Zero;
            var reflectiveColor = System.Numerics.Vector4.Zero;
            var dummyColor = System.Numerics.Vector4.Zero;

            SetMaterialColorFlag(pMaterial, Assimp.MaterialColorDiffuseBase, ref hasDiffColor, ref diffColor, true);// always keep black color for diffuse
            SetMaterialColorFlag(pMaterial, Assimp.MaterialColorSpecularBase, ref hasSpecColor, ref specColor, IsNotBlackColor(specColor));
            SetMaterialColorFlag(pMaterial, Assimp.MaterialColorAmbientBase, ref hasAmbientColor, ref ambientColor, IsNotBlackColor(specColor));
            SetMaterialColorFlag(pMaterial, Assimp.MaterialColorEmissiveBase, ref hasEmissiveColor, ref emissiveColor, IsNotBlackColor(emissiveColor));
            SetMaterialColorFlag(pMaterial, Assimp.MaterialColorReflectiveBase, ref hasReflectiveColor, ref reflectiveColor, IsNotBlackColor(reflectiveColor));
            SetMaterialFloatArrayFlag(pMaterial, Assimp.MaterialShininessBase, ref hasSpecPower, specPower, specPower > 0);
            SetMaterialFloatArrayFlag(pMaterial, Assimp.MaterialOpacityBase, ref hasOpacity, opacity, opacity < 1.0);
            if (hasDiffColor == false)
                SetMaterialColorFlag(pMaterial, Assimp.MatkeyBaseColor, ref hasDiffColor, ref diffColor, true);

            BuildLayeredSurface(scene, pMaterial, hasDiffColor, false, diffColor.ToStrideColor(), 0.0f, TextureType.Diffuse, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, hasSpecColor, false, specColor.ToStrideColor(), 0.0f, TextureType.Specular, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, false, false, dummyColor.ToStrideColor(), 0.0f, TextureType.Normals, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, false, false, dummyColor.ToStrideColor(), 0.0f, TextureType.Displacement, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, hasAmbientColor, false, ambientColor.ToStrideColor(), 0.0f, TextureType.Ambient, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, false, hasOpacity, dummyColor.ToStrideColor(), opacity, TextureType.Opacity, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, false, hasSpecPower, dummyColor.ToStrideColor(), specPower, TextureType.Shininess, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, hasEmissiveColor, false, emissiveColor.ToStrideColor(), 0.0f, TextureType.Emissive, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, false, false, dummyColor.ToStrideColor(), 0.0f, TextureType.Height, finalMaterial);
            BuildLayeredSurface(scene, pMaterial, hasReflectiveColor, false, reflectiveColor.ToStrideColor(), 0.0f, TextureType.Reflection, finalMaterial);

            return finalMaterial;
        }

        private unsafe void SetMaterialColorFlag(Silk.NET.Assimp.Material* pMaterial, string materialColorBase, ref bool hasMatColor, ref System.Numerics.Vector4 matColor, bool condition)
        {
            if (assimp.GetMaterialColor(pMaterial, materialColorBase, 0, 0, ref matColor) == Return.Success && condition)
            {
                hasMatColor = true;
            }
        }
        private unsafe void SetMaterialFloatArrayFlag(Silk.NET.Assimp.Material* pMaterial, string materialBase, ref bool hasMatProperty, float matColor, bool condition)
        {
            if (assimp.GetMaterialFloatArray(pMaterial, materialBase, 0, 0, &matColor, (uint*)0x0) == Return.Success && condition)
            {
                hasMatProperty = true;
            }
        }

        private bool IsNotBlackColor(System.Numerics.Vector4 diffColor)
        {
            return diffColor != System.Numerics.Vector4.Zero;
        }

        private unsafe void BuildLayeredSurface(Scene* scene, Silk.NET.Assimp.Material* pMat, bool hasBaseColor, bool hasBaseValue, Color4 baseColor, float baseValue, TextureType textureType, MaterialAsset finalMaterial)
        {
            var nbTextures = assimp.GetMaterialTextureCount(pMat, textureType);

            IComputeColor computeColorNode = null;
            int textureCount = 0;
            if (nbTextures == 0)
            {
                if (hasBaseColor)
                {
                    computeColorNode = new ComputeColor(baseColor);
                }
                //else if (hasBaseValue)
                //{
                //	computeColorNode = gcnew MaterialFloatComputeNode(baseValue);
                //}
            }
            else
            {
                computeColorNode = GenerateOneTextureTypeLayers(scene, pMat, textureType, textureCount, finalMaterial);
            }

            if (computeColorNode == null)
            {
                return;
            }

            if (textureType == TextureType.Diffuse)
            {
                if (assimp.GetMaterialTextureCount(pMat, TextureType.Lightmap) > 0)
                {
                    var lightMap = GenerateOneTextureTypeLayers(scene, pMat, TextureType.Lightmap, textureCount, finalMaterial);
                    if (lightMap != null)
                        computeColorNode = new ComputeBinaryColor(computeColorNode, lightMap, BinaryOperator.Add);
                }

                finalMaterial.Attributes.Diffuse = new MaterialDiffuseMapFeature(computeColorNode);

                // TODO TEMP: Set a default diffuse model
                finalMaterial.Attributes.DiffuseModel = new MaterialDiffuseLambertModelFeature();
            }
            else if (textureType == TextureType.Specular)
            {
                var specularFeature = new MaterialSpecularMapFeature
                {
                    SpecularMap = computeColorNode
                };
                finalMaterial.Attributes.Specular = specularFeature;

                // TODO TEMP: Set a default specular model
                var specularModel = new MaterialSpecularMicrofacetModelFeature
                {
                    Fresnel = new MaterialSpecularMicrofacetFresnelSchlick(),
                    Visibility = new MaterialSpecularMicrofacetVisibilityImplicit(),
                    NormalDistribution = new MaterialSpecularMicrofacetNormalDistributionBlinnPhong()
                };
                finalMaterial.Attributes.SpecularModel = specularModel;
            }
            else if (textureType == TextureType.Emissive)
            {
                // TODO: Add support
            }
            else if (textureType == TextureType.Ambient)
            {
                // TODO: Add support
            }
            else if (textureType == TextureType.Reflection)
            {
                // TODO: Add support
            }
            if (textureType == TextureType.Opacity)
            {
                // TODO: Add support
            }
            else if (textureType == TextureType.Shininess)
            {
                // TODO: Add support
            }
            if (textureType == TextureType.Specular)
            {
                // TODO: Add support
            }
            else if (textureType == TextureType.Normals)
            {
                finalMaterial.Attributes.Surface = new MaterialNormalMapFeature(computeColorNode);
            }
            else if (textureType == TextureType.Displacement)
            {
                // TODO: Add support
            }
            else if (textureType == TextureType.Height)
            {
                // TODO: Add support
            }
        }

        private unsafe IComputeColor GenerateOneTextureTypeLayers(Scene* scene, Silk.NET.Assimp.Material* pMat, TextureType textureType, int textureCount, MaterialAsset finalMaterial)
        {
            var stack = Material.Materials.ConvertAssimpStackCppToCs(assimp, scene, pMat, textureType, Logger);

            var compositionFathers = new Stack<IComputeColor>();

            var sets = new Stack<int>();
            sets.Push(0);

            var nbTextures = assimp.GetMaterialTextureCount(pMat, textureType);

            IComputeColor curComposition = null, newCompositionFather = null;

            var isRootElement = true;
            IComputeColor rootMaterial = null;

            while (!stack.IsEmpty)
            {
                var top = stack.Pop();

                IComputeColor curCompositionFather = null;
                if (!isRootElement)
                {
                    if (compositionFathers.Count == 0)
                        Logger.Error("Texture Stack Invalid : Operand without Operation.");

                    curCompositionFather = compositionFathers.Pop();
                }

                var type = top.Type;
                var strength = top.Blend;
                var alpha = top.Alpha;
                int set = sets.Peek();

                if (type == Material.StackElementType.Operation)
                {
                    set = sets.Pop();
                    var realTop = (Material.StackOperation)top;
                    var op = realTop.Operation;
                    var binNode = new ComputeBinaryColor(null, null, BinaryOperator.Add);

                    binNode.Operator = op switch
                    {
                        Material.Operation.Add3ds or Material.Operation.AddMaya => BinaryOperator.Add,
                        Material.Operation.Multiply3ds or Material.Operation.MultiplyMaya => BinaryOperator.Multiply,
                        _ => BinaryOperator.Add,
                    };
                    curComposition = binNode;
                }
                else if (type == Material.StackElementType.Color)
                {
                    var realTop = (Material.StackColor)top;
                    var ol = realTop.Color;
                    curComposition = new ComputeColor(new Color4(ol.R, ol.G, ol.B, alpha));
                }
                else if (type == Material.StackElementType.Texture)
                {
                    var realTop = (Material.StackTexture)top;
                    var texPath = realTop.TexturePath;
                    var indexUV = realTop.Channel;
                    curComposition = GetTextureReferenceNode(vfsOutputFilename, texPath, (uint)indexUV, Vector2.One, ConvertTextureMode(realTop.MappingModeU), ConvertTextureMode(realTop.MappingModeV), finalMaterial);
                }

                newCompositionFather = curComposition;

                if (strength != 1.0f)
                {
                    var strengthAlpha = strength;
                    if (type != Material.StackElementType.Color)
                        strengthAlpha *= alpha;

                    var factorComposition = new ComputeFloat4(new Vector4(strength, strength, strength, strengthAlpha));
                    curComposition = new ComputeBinaryColor(curComposition, factorComposition, BinaryOperator.Multiply);
                }
                else if (alpha != 1.0f && type != Material.StackElementType.Color)
                {
                    var factorComposition = new ComputeFloat4(new Vector4(1.0f, 1.0f, 1.0f, alpha));
                    curComposition = new ComputeBinaryColor(curComposition, factorComposition, BinaryOperator.Multiply);
                }

                if (isRootElement)
                {
                    rootMaterial = curComposition;
                    isRootElement = false;
                    compositionFathers.Push(curCompositionFather);
                }
                else
                {
                    if (set == 0)
                    {
                        ((ComputeBinaryColor)curCompositionFather).LeftChild = curComposition;
                        compositionFathers.Push(curCompositionFather);
                        sets.Push(1);
                    }
                    else if (set == 1)
                    {
                        ((ComputeBinaryColor)curCompositionFather).RightChild = curComposition;
                    }
                    else
                    {
                        Logger.Error($"Texture Stack Invalid : Invalid Operand Number {set}.");
                    }
                }

                if (type == Material.StackElementType.Operation)
                {
                    compositionFathers.Push(newCompositionFather);
                    sets.Push(0);
                }
            }

            return rootMaterial;
        }

        private static TextureAddressMode ConvertTextureMode(Material.MappingMode mappingMode)
        {
            return mappingMode switch
            {
                Material.MappingMode.Clamp => TextureAddressMode.Clamp,
                Material.MappingMode.Decal => TextureAddressMode.Border,
                Material.MappingMode.Mirror => TextureAddressMode.Mirror,
                _ => TextureAddressMode.Wrap,
            };
        }

        private ComputeTextureColor GetTextureReferenceNode(string vfsOutputPath, string sourceTextureFile, uint textureUVSetIndex, Vector2 textureUVscaling, TextureAddressMode addressModeU, TextureAddressMode addressModeV, MaterialAsset finalMaterial)
        {
            // TODO: compare with FBX importer - see if there could be some conflict between texture names
            var textureValue = TextureLayerGenerator.GenerateMaterialTextureNode(vfsOutputPath, sourceTextureFile, textureUVSetIndex, textureUVscaling, addressModeU, addressModeV, Logger);

            var attachedReference = AttachedReferenceManager.GetAttachedReference(textureValue.Texture);
            var referenceName = attachedReference.Url;

            // find a new and correctName
            if (!textureNameCount.TryAdd(referenceName, 1))
            {
                int count = textureNameCount[referenceName];
                textureNameCount[referenceName] = count + 1;
                referenceName = string.Concat(referenceName, "_", count);
            }

            return textureValue;
        }

        private unsafe List<MeshParameters> ExtractModels(Scene* scene, Dictionary<IntPtr, string> meshNames, Dictionary<IntPtr, string> materialNames, Dictionary<IntPtr, string> nodeNames)
        {
            GenerateMeshNames(scene, meshNames);
            var meshList = new List<MeshParameters>();
            for (uint i = 0; i < scene->MNumMeshes; ++i)
            {
                var mesh = scene->MMeshes[i];
                var lMaterial = scene->MMaterials[mesh->MMaterialIndex];

                var meshParams = new MeshParameters
                {
                    MeshName = meshNames[(IntPtr)mesh],
                    MaterialName = materialNames[(IntPtr)lMaterial],
                    NodeName = SearchMeshNode(scene->MRootNode, i, nodeNames)
                };

                meshList.Add(meshParams);
            }

            return meshList;
        }

        private unsafe string SearchMeshNode(Node* node, uint meshIndex, Dictionary<IntPtr, string> nodeNames)
        {
            for (uint i = 0; i < node->MNumMeshes; ++i)
            {
                if (node->MMeshes[i] == meshIndex)
                    return nodeNames[(IntPtr)node];
            }

            for (uint i = 0; i < node->MNumChildren; ++i)
            {
                var res = SearchMeshNode(node->MChildren[i], meshIndex, nodeNames);
                if (res != null)
                    return res;
            }

            return null;
        }

        private unsafe List<NodeInfo> ExtractNodeHierarchy(Scene* scene, Dictionary<IntPtr, string> nodeNames)
        {
            var allNodes = new List<NodeInfo>();
            GetNodes(scene->MRootNode, 0, nodeNames, allNodes);
            return allNodes;
        }

        private unsafe void GetNodes(Node* node, int depth, Dictionary<IntPtr, string> nodeNames, List<NodeInfo> allNodes)
        {
            var newNodeInfo = new NodeInfo
            {
                Name = nodeNames[(IntPtr)node],
                Depth = depth,
                Preserve = true
            };

            allNodes.Add(newNodeInfo);
            for (uint i = 0; i < node->MNumChildren; ++i)
                GetNodes(node->MChildren[i], depth + 1, nodeNames, allNodes);
        }

        private unsafe List<string> ExtractAnimations(Scene* scene, Dictionary<IntPtr, string> animationNames)
        {
            if (scene->MNumAnimations == 0)
                return new();

            GenerateAnimationNames(scene, animationNames);

            var animationList = new List<string>();
            foreach (var animationName in animationNames)
            {
                animationList.Add(animationName.Value);
            }

            return animationList;
        }

        /// <summary>
        /// Collects the textures referenced by the materials of a non-glTF file. Textures in the normals slot get the
        /// <see cref="TextureRole.Normal"/> role, the only slot the legacy material builder maps to a normal map; the others
        /// have no role and are imported as color textures.
        /// </summary>
        private unsafe List<string> ExtractTextureDependencies(Scene* scene, Dictionary<string, TextureRole> textureRoles)
        {
            var textureNames = new List<string>();
            var normalMaps = new HashSet<string>();
            var otherUses = new HashSet<string>();

            // texture search is done by type so we need to loop on them
            var allTextureTypes = new TextureType[]
            {
                TextureType.Diffuse,
                TextureType.Specular,
                TextureType.Ambient,
                TextureType.Emissive,
                TextureType.Height,
                TextureType.Normals,
                TextureType.Shininess,
                TextureType.Opacity,
                TextureType.Displacement,
                TextureType.Lightmap,
                TextureType.Reflection
            };

            for (uint i = 0; i < scene->MNumMaterials; i++)
            {
                foreach (var textureType in allTextureTypes)
                {
                    var lMaterial = scene->MMaterials[i];
                    var nbTextures = assimp.GetMaterialTextureCount(lMaterial, textureType);

                    for (uint j = 0; j < nbTextures; ++j)
                    {
                        var path = new AssimpString();
                        var mapping = TextureMapping.UV;
                        uint uvIndex = 0;
                        var blend = 0.0f;
                        var textureOp = TextureOp.Multiply;
                        var mapMode = TextureMapMode.Wrap;
                        uint flags = 0;

                        if (assimp.GetMaterialTexture(lMaterial, textureType, j, ref path, ref mapping, ref uvIndex, ref blend, ref textureOp, ref mapMode, ref flags) == Return.Success)
                        {
                            if (!Material.Materials.TryGetTextureFileName(path.AsString, scene, out var texFileName, out var errorMessage))
                            {
                                Logger.Error(errorMessage);
                                break;
                            }
                            var relFileName = texFileName;
                            var fileNameToUse = Path.Combine(vfsInputPath, relFileName);
                            textureNames.Add(fileNameToUse);
                            (textureType == TextureType.Normals ? normalMaps : otherUses).Add(fileNameToUse);
                            break;
                        }
                    }
                }
            }

            foreach (var normalMap in normalMaps)
            {
                textureRoles[normalMap] = TextureRole.Normal;
                if (otherUses.Contains(normalMap))
                    Logger?.Info($"Texture '{Path.GetFileName(normalMap)}' is used both as a normal map and in another slot; it is imported as a normal map.");
            }

            return textureNames;
        }
    }

    public class MeshInfo
    {
        public MeshDraw Draw;
        public List<MeshBoneDefinition> Bones;
        public string Name;
        public int MaterialIndex;
        public bool HasSkinningPosition = false;
        public bool HasSkinningNormal = false;
        public int TotalClusterCount = 0;
        public MeshMorphData MorphTargets;
    }

    public class MaterialInstantiation
    {
        public List<string> Parameters;
        public MaterialAsset Material;
        public string MaterialName;
    }

    public unsafe class MaterialInstances
    {
        public Silk.NET.Assimp.Material* SourceMaterial;
        public List<MaterialInstantiation> Instances = new();
        public string MaterialsName;
    }

}


