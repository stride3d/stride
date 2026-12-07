// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Sean Boettger <sean@whypenguins.com>
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Text;

using Stride.Core;
using Stride.Core.Collections;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Shaders;
using Stride.Graphics;
using Stride.Rendering.Lights;
using Stride.Rendering.Voxels;
using Stride.Core.Extensions;
using System.Linq;
using System.Numerics;

namespace Stride.Rendering.Voxels
{
    [DataContract(DefaultMemberMode = DataMemberMode.Default)]
    public class VoxelRenderer : IVoxelRenderer
    {
        private static readonly Logger Log = GlobalLogger.GetLogger(nameof(VoxelRenderer));

        /// <summary>
        /// Whether voxelization can run here. Collect sets this, and Draw reads it, so the two agree.
        /// </summary>
        [DataMemberIgnore]
        private bool canVoxelize;

        /// <summary>
        /// Whether the reason voxelization is off has already been reported. Collect runs every frame.
        /// </summary>
        [DataMemberIgnore]
        private bool reportedUnsupported;

        /// <summary>
        /// The volumes already reported as skipped because their voxelization method needs geometry shaders.
        /// </summary>
        [DataMemberIgnore]
        private readonly HashSet<VoxelVolumeComponent> reportedNeedGeometryShaders = new();

        [DataMemberIgnore]
        public static readonly PropertyKey<Dictionary<VoxelVolumeComponent, DataVoxelVolume>> CurrentRenderVoxelVolumes = new PropertyKey<Dictionary<VoxelVolumeComponent, DataVoxelVolume>>("VoxelRenderer.CurrentRenderVoxelVolumes", typeof(VoxelRenderer));
        [DataMemberIgnore]
        public static readonly PropertyKey<Dictionary<VoxelVolumeComponent, ProcessedVoxelVolume>> CurrentProcessedVoxelVolumes = new PropertyKey<Dictionary<VoxelVolumeComponent, ProcessedVoxelVolume>>("VoxelRenderer.CurrentProcessedVoxelVolumes", typeof(VoxelRenderer));
        private Dictionary<VoxelVolumeComponent, DataVoxelVolume> renderVoxelVolumes;
        private Dictionary<VoxelVolumeComponent, ProcessedVoxelVolume> renderVoxelVolumeData;


        readonly ProfilingKey PassesVoxelizationProfilingKey = new ProfilingKey("Voxelization: Passes");
        readonly ProfilingKey FragmentVoxelizationProfilingKey = new ProfilingKey("Voxelization: Passes - Fragments");
        readonly ProfilingKey BufferProcessingVoxelizationProfilingKey = new ProfilingKey("Voxelization: Arrangement");
        readonly ProfilingKey MipmappingVoxelizationProfilingKey = new ProfilingKey("Voxelization: Mipmapping");

        public List<RenderStage> VoxelStages { get; set; } = new List<RenderStage>();

        public Dictionary<VoxelVolumeComponent, ProcessedVoxelVolume> GetProcessedVolumes()
        {
            return renderVoxelVolumeData;
        }
        public virtual void Collect(RenderContext Context, Shadows.IShadowMapRenderer ShadowMapRenderer)
        {
            renderVoxelVolumes = Context.VisibilityGroup.Tags.Get(CurrentRenderVoxelVolumes);
            renderVoxelVolumeData = Context.VisibilityGroup.Tags.Get(CurrentProcessedVoxelVolumes);

            if (renderVoxelVolumes == null || renderVoxelVolumes.Count == 0)
                return;

            var features = Context.RenderSystem.GraphicsDevice.Features;
            canVoxelize = features.HasComputeShaders && features.HasPixelShaderUnorderedAccess;

            if (!canVoxelize)
            {
                // Collect runs every frame, so say it once. The user asked for voxelization by adding this
                // renderer and a volume, and silence would leave them with no lighting and no reason.
                if (!reportedUnsupported)
                {
                    reportedUnsupported = true;

                    Log.Warning(!features.HasComputeShaders
                        ? "Voxelization is disabled: compute shaders are not available on this device with the game's graphics profile."
                        : "Voxelization is disabled: unordered access from pixel shaders is not available on this device with the game's graphics profile.");
                }

                return;
            }

            //Setup per volume passes and texture allocations
            foreach ( var pair in renderVoxelVolumes )
            {
                var dataVolume = pair.Value;
                var bounds = dataVolume.VolumeSize;

                ProcessedVoxelVolume processedVolume;
                if (!renderVoxelVolumeData.TryGetValue(pair.Key, out processedVolume))
                {
                    processedVolume = new ProcessedVoxelVolume();
                    renderVoxelVolumeData.Add(pair.Key, processedVolume);
                }


                //Setup matrix
                Vector3 matScale = dataVolume.VolumeSize;
                Vector3 matTrans = dataVolume.VolumeTranslation;
                
                Matrix4x4 corMatrix = Matrix4x4.CreateScale(matScale) * Matrix4x4.CreateTranslation(matTrans);
                VoxelStorageContext storageContext = new VoxelStorageContext
                {
                    device = Context.GraphicsDevice,
                    Extents = bounds,
                    VoxelSize = dataVolume.AproxVoxelSize,
                    Matrix = corMatrix
                };

                if (dataVolume.VoxelGridSnapping)
                {
                    matTrans /= storageContext.RealVoxelSize();
                    matTrans.X = MathF.Floor(matTrans.X);
                    matTrans.Y = MathF.Floor(matTrans.Y);
                    matTrans.Z = MathF.Floor(matTrans.Z);
                    matTrans *= storageContext.RealVoxelSize();

                    corMatrix = Matrix4x4.CreateScale(matScale) * Matrix4x4.CreateTranslation(matTrans);
                    storageContext.Matrix = corMatrix;
                }
                storageContext.Translation = matTrans;
                storageContext.VoxelSpaceTranslation = matTrans / storageContext.RealVoxelSize();

                //Update storage
                dataVolume.Storage.UpdateFromContext(storageContext);

                //Transfer voxelization info
                processedVolume.VisualizeVoxels = dataVolume.VisualizeVoxels;
                processedVolume.Storage = dataVolume.Storage;
                processedVolume.StorageContext = storageContext;
                processedVolume.VoxelizationMethod = dataVolume.VoxelizationMethod;
                processedVolume.VoxelVisualization = dataVolume.VoxelVisualization;
                processedVolume.VisualizationAttribute = dataVolume.VisualizationAttribute;
                processedVolume.Voxelize = dataVolume.Voxelize;
                processedVolume.OutputAttributes = dataVolume.Attributes;

                processedVolume.Attributes.Clear();
                processedVolume.passList.Clear();
                processedVolume.groupedPasses.Clear();

                processedVolume.passList.defaultVoxelizationMethod = dataVolume.VoxelizationMethod;


                //Create final list of attributes (including temporary ones)
                foreach (var attr in dataVolume.Attributes)
                {
                    attr.CollectAttributes(processedVolume.Attributes, VoxelizationStage.Initial, true);
                }

                //Allocate textures and space in the temporary buffer
                foreach (var attr in processedVolume.Attributes)
                {
                    attr.Attribute.PrepareLocalStorage(storageContext, dataVolume.Storage);
                    if (attr.Output)
                    {
                        attr.Attribute.PrepareOutputStorage(storageContext, dataVolume.Storage);
                    }
                    else
                    {
                        attr.Attribute.ClearOutputStorage();
                    }
                }
                dataVolume.Storage.UpdateTempStorage(storageContext);

                //Create list of voxelization passes that need to be done
                dataVolume.Storage.CollectVoxelizationPasses(processedVolume, storageContext);

                if (!features.HasGeometryShaders)
                {
                    // Same condition as the RequireGeometryShader permutation in VoxelRenderFeature.
                    var geometryShaderPass = processedVolume.passList.passes.FirstOrDefault(pass => pass.method.RequireGeometryShader() || pass.storer.RequireGeometryShader());
                    if (geometryShaderPass != null)
                    {
                        if (reportedNeedGeometryShaders.Add(pair.Key))
                        {
                            var reason = geometryShaderPass.method.RequireGeometryShader()
                                ? $"{geometryShaderPass.method.GetType().Name} needs geometry shaders, which this device does not support. TriAxis and SingleAxis do not need them."
                                : "the \"All Clipmaps (Geometry Shader)\" update method needs geometry shaders, which this device does not support. \"Single Clipmap\" and \"All Clipmaps (Multiple Renders)\" do not need them.";
                            Log.Warning($"Voxel volume on entity '{pair.Key.Entity?.Name}' is skipped: {reason}");
                        }

                        processedVolume.Voxelize = false;
                        processedVolume.passList.Clear();
                        continue;
                    }
                }

                //Group voxelization passes where the RenderStage can be shared
                //TODO: Group identical attributes
                for (int i = 0; i < processedVolume.passList.passes.Count; i++)
                {
                    bool added = false;
                    var passA = processedVolume.passList.passes[i];
                    for (int group = 0; group < processedVolume.groupedPasses.Count; group++)
                    {
                        var passB = processedVolume.groupedPasses[group][0];
                        if (
                           passB.storer.CanShareRenderStage(passA.storer)
                        && passB.method.CanShareRenderStage(passA.method)
                        && passB.AttributesDirect.SequenceEqual(passA.AttributesDirect)
                        && passB.AttributesIndirect.SequenceEqual(passA.AttributesIndirect)
                        && passB.AttributesTemp.SequenceEqual(passA.AttributesTemp)
                        )
                        {
                            processedVolume.groupedPasses[group].Add(passA);
                            added = true;
                            break;
                        }
                    }
                    if (!added)
                    {
                        List<VoxelizationPass> newGroup = new List<VoxelizationPass>
                        {
                            passA
                        };
                        processedVolume.groupedPasses.Add(newGroup);
                    }
                }

                if (VoxelStages.Count < processedVolume.groupedPasses.Count)
                {
                    throw new ArgumentOutOfRangeException(processedVolume.groupedPasses.Count.ToString() + " Render Stages required for voxelization, only " + VoxelStages.Count.ToString() + " provided.");
                }

                //Finish preparing the passes, collecting views and setting up shader sources and shadows
                for (int group = 0; group < processedVolume.groupedPasses.Count; group++)
                {
                    foreach(var pass in processedVolume.groupedPasses[group])
                    {
                        pass.renderStage = VoxelStages[group];
                        // The passes of a group share their method's render target (CanShareRenderStage)
                        pass.renderStage.Output = pass.method.GetRenderOutput(Context.GraphicsDevice);
                        pass.source = pass.storer.GetVoxelizationShader(pass, processedVolume);
                        pass.view.RenderStages.Add(pass.renderStage);

                        // The voxelization view takes the same lights as the camera renderer it runs under.
                        // A volume drawn by camera renderers with different light masks is lit with the mask of only one of them.
                        pass.view.LightMask = Context.RenderView.LightMask;

                        Context.RenderSystem.Views.Add(pass.view);
                        Context.VisibilityGroup.TryCollect(pass.view);

                        if (pass.requireShadows)
                        {
                            ShadowMapRenderer?.RenderViewsWithShadows.Add(pass.view);
                        }
                    }
                }
            }
        }

        public virtual void Draw(RenderDrawContext drawContext, Shadows.IShadowMapRenderer ShadowMapRenderer)
        {
            if (renderVoxelVolumes == null || renderVoxelVolumes.Count == 0)
                return;

            if (!canVoxelize)
                return;

            var context = drawContext;

            using (drawContext.PushRenderTargetsAndRestore())
            {
                // Draw all shadow views generated for the current view
                foreach (var processedVolumeKeyValue in renderVoxelVolumeData)
                {
                    var processedVolume = processedVolumeKeyValue.Value;
                    if (!processedVolume.Voxelize) continue;

                    VoxelStorageContext storageContext = processedVolume.StorageContext;

                    (processedVolume.Storage as VoxelStorageClipmaps)?.ClearNewResources(drawContext.CommandList);

                    using (drawContext.QueryManager.BeginProfile(Color.Black, PassesVoxelizationProfilingKey))
                    {
                        foreach (VoxelizationPass pass in processedVolume.passList.passes)
                        {
                            RenderView voxelizeRenderView = pass.view;

                            // Like Collect, a compositor without shadow map renderer renders no shadows
                            if (pass.requireShadows && ShadowMapRenderer != null)
                            {
                                //Render Shadow Maps
                                RenderView oldView = drawContext.RenderContext.RenderView;

                                drawContext.RenderContext.RenderView = voxelizeRenderView;
                                    ShadowMapRenderer.Draw(drawContext);
                                drawContext.RenderContext.RenderView = oldView;
                            }

                            //Render/Collect voxel fragments
                            using (drawContext.QueryManager.BeginProfile(Color.Black, FragmentVoxelizationProfilingKey))
                            {
                                using (drawContext.PushRenderTargetsAndRestore())
                                {
                                    pass.method.Render(storageContext, context, pass.view);
                                }
                            }
                        }
                        foreach (VoxelizationPass pass in processedVolume.passList.passes)
                        {
                            pass.method.Reset();
                        }
                    }

                    //Fill and write to voxel volume
                    using (drawContext.QueryManager.BeginProfile(Color.Black, BufferProcessingVoxelizationProfilingKey))
                    {
                        processedVolume.Storage.PostProcess(storageContext, context, processedVolume);
                    }

                    //Mipmap
                    using (drawContext.QueryManager.BeginProfile(Color.Black, MipmappingVoxelizationProfilingKey))
                    {
                        foreach (var attr in processedVolume.Attributes)
                        {
                            if (attr.Output)
                            {
                                attr.Attribute.PostProcess(context);
                            }
                        }
                    }
                }
            }
        }
    }
}
