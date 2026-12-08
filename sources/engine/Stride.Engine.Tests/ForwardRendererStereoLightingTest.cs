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
using Stride.VirtualReality;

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
        // The dummy device draws its two eyes side by side, in a frame of the size of the back buffer
        forwardRenderer.VRSettings.Enabled = true;
        forwardRenderer.VRSettings.RequiredApis.Add(new VRDeviceDescription { Api = VRApi.Dummy, ResolutionScale = 1 });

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

        // The dummy device gives each eye an off-center projection, the mirror image of the other eye's: the scene is symmetric,
        // so each side of a view is as bright as the opposite side of the other view
        var quarter = width / 8;
        var left0 = MeanBrightness(0, quarter);
        var right0 = MeanBrightness(width / 2 - quarter, width / 2);
        var left1 = MeanBrightness(width / 2, width / 2 + quarter);
        var right1 = MeanBrightness(width - quarter, width);
        AssertMirrored("left side of view 0", left0, "right side of view 1", right1);
        AssertMirrored("right side of view 0", right0, "left side of view 1", left1);
    }

    private static void AssertMirrored(string name, float brightness, string mirrorName, float mirrorBrightness)
    {
        Assert.True(brightness > 20, $"the {name} is not lit ({brightness:F1})");
        Assert.True(mirrorBrightness > 20, $"the {mirrorName} is not lit ({mirrorBrightness:F1})");
        Assert.True(Math.Abs(brightness - mirrorBrightness) < 0.2f * Math.Max(brightness, mirrorBrightness),
            $"the {name} ({brightness:F1}) and the {mirrorName} ({mirrorBrightness:F1}) differ");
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
}
