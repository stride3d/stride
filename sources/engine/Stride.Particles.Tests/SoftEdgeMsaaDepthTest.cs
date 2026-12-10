// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Stride.Core;
using Stride.Core.Serialization.Contents;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Xunit;

namespace Stride.Particles.Tests
{
    /// <summary>
    /// Soft-edge particles sample the depth buffer as a single-sample texture: under MSAA the renderer must bind the resolved depth.
    /// </summary>
    public class SoftEdgeMsaaDepthTest : GameTestBase
    {
        private readonly List<Texture> boundDepthTextures = [];
        private MultisampleCount opaqueSamples;
        private MultisampleCount transparentSamples;

        public SoftEdgeMsaaDepthTest()
        {
            AutoLoadDefaultSettings = true;
            GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
            GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
        }

        protected override void PrepareContext()
        {
            base.PrepareContext();
            GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        }

        protected override async Task LoadContent()
        {
            await base.LoadContent();

            var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
            forwardRenderer.MSAALevel = MultisampleCount.X4;
            SceneSystem.GraphicsCompositor.RenderFeatures.Add(new DepthBindingRecorder { BoundDepthTextures = boundDepthTextures });

            var content = Services.GetSafeServiceAs<ContentManager>();
            SceneSystem.SceneInstance = new SceneInstance(Services, content.Load<Scene>("VisualTestSoftEdge"));
        }

        protected override void RegisterTests()
        {
            base.RegisterTests();

            FrameGameSystem.Draw(10, () =>
            {
                var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
                opaqueSamples = forwardRenderer.OpaqueRenderStage.Output.MultisampleCount;
                transparentSamples = forwardRenderer.TransparentRenderStage.Output.MultisampleCount;
            });
        }

        [Fact]
        public void SoftEdgeParticlesSampleTheResolvedDepth()
        {
            RunGameTest(this);

            Assert.Equal(MultisampleCount.X4, opaqueSamples);
            Assert.Equal(MultisampleCount.X4, transparentSamples);
            Assert.NotEmpty(boundDepthTextures);
            Assert.All(boundDepthTextures, texture => Assert.False(texture.IsMultiSampled));
        }

        /// <summary>
        /// Records the textures the renderer binds as the per-view "Depth" resource.
        /// </summary>
        private sealed class DepthBindingRecorder : RootRenderFeature
        {
            public List<Texture> BoundDepthTextures { get; init; }

            public override Type SupportedRenderObjectType => typeof(DepthBindingRecorder);

            public override void BindPerViewShaderResource(string logicalGroupName, RenderView renderView, GraphicsResource resource)
            {
                if (logicalGroupName == "Depth" && resource is Texture texture)
                    BoundDepthTextures.Add(texture);
            }
        }
    }
}
