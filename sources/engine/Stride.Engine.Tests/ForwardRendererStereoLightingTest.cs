// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using Stride.Rendering;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that a <see cref="ForwardRenderer"/> drawing two views side by side lights each of them across its whole width
/// with clustered point lights.
/// </summary>
public class ForwardRendererStereoLightingTest : EngineTestBase
{
    private Color[] pixels;
    private int width;
    private int height;

    public ForwardRendererStereoLightingTest()
    {
        // The clustered lights need Direct3D 11 class hardware
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var compositor = SceneSystem.GraphicsCompositor;
        var forwardRenderer = (ForwardRenderer)compositor.SingleView;
        forwardRenderer.VirtualReality = new SideBySideViews();

        // Games light point lights by clusters of the screen: the lighting of this compositor does it per view
        var lighting = compositor.RenderFeatures.OfType<MeshRenderFeature>().Single().RenderFeatures.OfType<ForwardLightingRenderFeature>().Single();
        lighting.LightRenderers.Insert(0, new LightClusteredPointSpotGroupRenderer());

        // A white wall in front of the camera, lit only by a point light between them
        AmbientLight.Intensity = 0;
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(Color.White)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            },
        });
        var wallModel = new ProceduralModelDescriptor(new PlaneProceduralModel { Size = new Vector2(40), Normal = NormalDirection.UpZ, MaterialInstance = { Material = material } }).GenerateModel(Services);
        var wall = new Entity { new ModelComponent(wallModel) };
        wall.Transform.Position = new Vector3(0, 0, -4);
        Scene.Entities.Add(wall);
        var light = new Entity { new LightComponent { Type = new LightPoint { Color = new ColorRgbProvider(Color.White), Radius = 20 }, Intensity = 8 } };
        light.Transform.Position = new Vector3(0, 0, -2);
        Scene.Entities.Add(light);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(3, () =>
        {
            using var image = GraphicsDevice.Presenter.BackBuffer.GetDataAsImage(GraphicsContext.CommandList);
            width = image.Description.Width;
            height = image.Description.Height;
            pixels = image.PixelBuffer[0].GetPixels<Color>();
        });
    }

    [Fact]
    public void EachViewIsLitAcrossItsWidth()
    {
        RunGameTest(this);

        Assert.NotNull(pixels);

        // The scene is symmetric: in each view, its right quarter is as bright as its left one
        for (var view = 0; view < 2; view++)
        {
            var viewStart = view * width / 2;
            var left = MeanBrightness(viewStart, viewStart + width / 8);
            var right = MeanBrightness(viewStart + width / 2 - width / 8, viewStart + width / 2);
            Assert.True(left > 20, $"view {view}: its left side is not lit ({left:F1})");
            Assert.True(right > left * 0.8f, $"view {view}: its right side ({right:F1}) is darker than its left side ({left:F1})");
        }
    }

    // The mean of the color channels in columns [start, end), over the middle half of the rows
    private float MeanBrightness(int start, int end)
    {
        var sum = 0L;
        var count = 0;
        for (var y = height / 4; y < height * 3 / 4; y++)
        {
            for (var x = start; x < end; x++)
            {
                var pixel = pixels[y * width + x];
                sum += pixel.R + pixel.G + pixel.B;
                count += 3;
            }
        }
        return (float)sum / count;
    }

    /// <summary>
    /// Two views of the camera, a few centimeters apart, side by side in a frame of the size of the back buffer.
    /// </summary>
    private sealed class SideBySideViews : VirtualRealityProvider
    {
        private const float HalfEyeDistance = 0.03f;

        private Size2 frameSize;

        public override int ViewCount => 2;

        public override Size2 FrameSize => frameSize;

        protected internal override void Initialize(RenderContext context, CameraComponent camera)
        {
            var backBuffer = context.GraphicsDevice.Presenter.BackBuffer;
            frameSize = new Size2(backBuffer.Width, backBuffer.Height);
        }

        protected internal override void ComputeViews(RenderContext context, CameraComponent camera, Span<Matrix> viewMatrices, Span<Matrix> projectionMatrices)
        {
            var projection = Matrix.PerspectiveFovRH(MathUtil.PiOverTwo, frameSize.Width / 2.0f / frameSize.Height, camera.NearClipPlane, camera.FarClipPlane);
            for (var i = 0; i < 2; i++)
            {
                // The camera is at the origin, looking down -Z
                viewMatrices[i] = Matrix.Translation(i == 0 ? HalfEyeDistance : -HalfEyeDistance, 0, 0);
                projectionMatrices[i] = projection;
            }
        }

        protected internal override void Submit(RenderDrawContext drawContext, Texture frame)
        {
        }
    }
}
