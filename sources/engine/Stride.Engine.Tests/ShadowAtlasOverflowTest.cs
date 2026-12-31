// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.Shadows;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that a scene renders when its shadowed lights need more room than the shadow map atlas has:
/// the lights left out of the atlas are rendered without shadows.
/// </summary>
public class ShadowAtlasOverflowTest : EngineTestBase
{
    public enum ShadowedLight
    {
        Spot,
        PointCubeMap,
        PointParaboloid,
        Directional,
    }

    private ShadowedLight lightType;
    private RecordingShadowMapRenderer shadowMapRenderer;
    private int framesChecked;

    public ShadowAtlasOverflowTest()
    {
        // The default compositor lights point and spot lights by clusters, which need Direct3D 11 class hardware
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var compositor = GraphicsCompositorHelper.CreateDefault(false, camera: CameraComponent, graphicsProfile: GraphicsProfile.Level_11_0);
        var lighting = compositor.RenderFeatures.OfType<MeshRenderFeature>().Single().RenderFeatures.OfType<ForwardLightingRenderFeature>().Single();
        shadowMapRenderer = new RecordingShadowMapRenderer(lighting.ShadowMapRenderer);
        lighting.ShadowMapRenderer = shadowMapRenderer;
        SceneSystem.GraphicsCompositor = compositor;

        // A floor that receives the shadows of a cube, in front of the camera
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(Color.White)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            },
        });
        var floorModel = new ProceduralModelDescriptor(new PlaneProceduralModel { Size = new Vector2(40), MaterialInstance = { Material = material } }).GenerateModel(Services);
        var floor = new Entity { new ModelComponent(floorModel) };
        floor.Transform.Position = new Vector3(0, -2, -5);
        Scene.Entities.Add(floor);
        var cubeModel = new ProceduralModelDescriptor(new CubeProceduralModel { MaterialInstance = { Material = material } }).GenerateModel(Services);
        var cube = new Entity { new ModelComponent(cubeModel) };
        cube.Transform.Position = new Vector3(0, -1.5f, -5);
        Scene.Entities.Add(cube);

        // The camera is inside the range of each light, so each shadow map gets its largest size.
        // The atlas is 4096 x 4096, the room of four 2048 maps: the lights below need more than that.
        var (count, createLight) = lightType switch
        {
            // One 2048 map each
            ShadowedLight.Spot => (8, (System.Func<ILight>)(() => new LightSpot
            {
                Range = 20,
                AngleOuter = 90,
                Shadow = { Enabled = true, Size = LightShadowMapSize.XLarge },
            })),
            // Six 1024 faces each
            ShadowedLight.PointCubeMap => (4, () => new LightPoint
            {
                Radius = 20,
                Shadow = { Enabled = true, Size = LightShadowMapSize.Large, Type = LightPointShadowMapType.CubeMap },
            }),
            // Two 2048 faces each
            ShadowedLight.PointParaboloid => (4, () => new LightPoint
            {
                Radius = 20,
                Shadow = { Enabled = true, Size = LightShadowMapSize.XLarge, Type = LightPointShadowMapType.DualParaboloid },
            }),
            // Four 2048 cascades each
            ShadowedLight.Directional => (2, () => new LightDirectional
            {
                Shadow = { Enabled = true, Size = LightShadowMapSize.XLarge, CascadeCount = LightShadowMapCascadeCount.FourCascades },
            }),
            _ => throw new System.ArgumentOutOfRangeException(nameof(lightType)),
        };

        for (var i = 0; i < count; i++)
        {
            var light = new Entity { new LightComponent { Type = createLight(), Intensity = 1.0f / count } };
            light.Transform.Position = new Vector3(-7 + 14.0f * i / (count - 1), 4, -5);
            // Pointing down, a little to the side
            light.Transform.Rotation = Quaternion.Concatenate(Quaternion.CreateRotationZ(0.1f * i), Quaternion.CreateRotationX(-MathUtil.PiOverTwo));
            Scene.Entities.Add(light);
        }
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        // Several frames, so that the pooled shadow maps are reused
        for (var frame = 2; frame <= 4; frame++)
        {
            FrameGameSystem.Draw(frame, () =>
            {
                Assert.True(shadowMapRenderer.WithoutRoom > 0, $"Every shadow map found room in the atlas ({shadowMapRenderer.InAtlas}): the test needs more lights");
                Assert.True(shadowMapRenderer.InAtlas > 0, "No shadow map found room in the atlas");
                Assert.Equal(0, shadowMapRenderer.WithoutRoomWithShaderData);
                framesChecked++;
            });
        }
    }

    [Theory]
    [InlineData(ShadowedLight.Spot)]
    [InlineData(ShadowedLight.PointCubeMap)]
    [InlineData(ShadowedLight.PointParaboloid)]
    [InlineData(ShadowedLight.Directional)]
    public void LightsWithoutRoomInTheAtlasRenderWithoutShadows(ShadowedLight light)
    {
        lightType = light;

        RunGameTest(this);

        Assert.Equal(3, framesChecked);
    }

    /// <summary>
    /// Counts, after each collect, the shadow maps that found room in the atlas and those that did not.
    /// </summary>
    private sealed class RecordingShadowMapRenderer(IShadowMapRenderer inner) : IShadowMapRenderer
    {
        public int InAtlas { get; private set; }

        public int WithoutRoom { get; private set; }

        public int WithoutRoomWithShaderData { get; private set; }

        public RenderSystem RenderSystem { get => inner.RenderSystem; set => inner.RenderSystem = value; }

        public HashSet<RenderView> RenderViewsWithShadows => inner.RenderViewsWithShadows;

        public List<ILightShadowMapRenderer> Renderers => inner.Renderers;

        public LightShadowMapTexture FindShadowMap(RenderView renderView, RenderLight light) => inner.FindShadowMap(renderView, light);

        public void Collect(RenderContext context, Dictionary<RenderView, ForwardLightingRenderFeature.RenderViewLightData> renderViewLightDatas)
        {
            inner.Collect(context, renderViewLightDatas);

            InAtlas = WithoutRoom = WithoutRoomWithShaderData = 0;
            foreach (var shadowMap in renderViewLightDatas.Values.SelectMany(data => data.RenderLightsWithShadows.Values))
            {
                if (shadowMap.Atlas != null)
                {
                    InAtlas++;
                }
                else
                {
                    WithoutRoom++;
                    if (shadowMap.ShaderData != null)
                        WithoutRoomWithShaderData++;
                }
            }
        }

        public void Draw(RenderDrawContext drawContext) => inner.Draw(drawContext);

        public void PrepareAtlasAsRenderTargets(CommandList commandList) => inner.PrepareAtlasAsRenderTargets(commandList);

        public void PrepareAtlasAsShaderResourceViews(CommandList commandList) => inner.PrepareAtlasAsShaderResourceViews(commandList);

        public void Flush(RenderDrawContext context) => inner.Flush(context);
    }
}
