// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
/// Checks that a <see cref="ForwardRenderer"/> drawing two views side by side gives each of them the right shadow of
/// a directional light, in every cascade and across the splits between them.
/// </summary>
/// <remarks>
/// The shadow maps are rendered once, for a view that covers both eyes, but each eye picks its cascade by its own depth.
/// </remarks>
public class ForwardRendererStereoShadowTest : EngineTestBase
{
    private const int CascadeCount = 4;
    private const float RoofHeight = 10;
    private const float LitHalfWidth = 2;
    // Floor points this close to an edge of the lit strip are not checked: the shadow edge is filtered
    private const float EdgeMargin = 0.75f;
    // Beyond this depth, a pixel covers too much of the floor to be checked
    private const float MaxCheckedDepth = 60;

    private readonly SideBySideViews views = new()
    {
        // 3 m above the floor, looking 35 degrees down: the views show the floor up to past the last split
        HeadView = Matrix4x4.CreateLookAt(new Vector3(0, 3, 0), new Vector3(0, 3 - MathF.Sin(MathUtil.DegreesToRadians(35)), -MathF.Cos(MathUtil.DegreesToRadians(35))), Vector3.UnitY),
        // Far more than a person's, as in a world scaled down: an eye drawn with the other eye's matrices moves the lit
        // strip past EdgeMargin, and each eye's depth differs from the depth of the shared view by about 0.6 m.
        EyeDistance = 1,
    };

    private RecordingShadowMapRenderer shadowMapRenderer;
    private Color[] pixels;
    private int width;
    private int height;

    public ForwardRendererStereoShadowTest()
    {
        // The default compositor lights point and spot lights by clusters, which need Direct3D 11 class hardware
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var compositor = GraphicsCompositorHelper.CreateDefault(false, camera: CameraComponent, graphicsProfile: GraphicsProfile.Level_11_0);
        ((ForwardRenderer)compositor.SingleView).VirtualReality = views;
        var lighting = compositor.RenderFeatures.OfType<MeshRenderFeature>().Single().RenderFeatures.OfType<ForwardLightingRenderFeature>().Single();
        shadowMapRenderer = new RecordingShadowMapRenderer(lighting.ShadowMapRenderer);
        lighting.ShadowMapRenderer = shadowMapRenderer;
        SceneSystem.GraphicsCompositor = compositor;

        // A floor under a roof with a gap along Z above x = 0: the light reaches the floor only in a strip under the gap,
        // and the shadow of the roof covers the floor everywhere else, at every depth.
        AmbientLight.Intensity = 0;
        var material = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(Color.White)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            },
        });
        var floorModel = new ProceduralModelDescriptor(new PlaneProceduralModel { Size = new Vector2(100, 80), MaterialInstance = { Material = material } }).GenerateModel(Services);
        var floor = new Entity { new ModelComponent(floorModel) };
        floor.Transform.Position = new Vector3(0, 0, -30);
        Scene.Entities.Add(floor);
        var roofModel = new ProceduralModelDescriptor(new CubeProceduralModel { Size = new Vector3(50, 0.5f, 80), MaterialInstance = { Material = material } }).GenerateModel(Services);
        foreach (var side in new[] { -1, 1 })
        {
            var roof = new Entity { new ModelComponent(roofModel) };
            roof.Transform.Position = new Vector3(side * (LitHalfWidth + 25), RoofHeight + 0.25f, -30);
            Scene.Entities.Add(roof);
        }

        // Pointing down, tilted along Z only, so that the lit strip stays under the gap
        var light = new Entity
        {
            new LightComponent
            {
                Type = new LightDirectional
                {
                    Shadow = { Enabled = true, Size = LightShadowMapSize.Large, CascadeCount = LightShadowMapCascadeCount.FourCascades },
                },
            },
        };
        light.Transform.Rotation = Quaternion.CreateRotationX(-MathUtil.PiOverTwo + 0.2f);
        Scene.Entities.Add(light);
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(3, () =>
        {
            using var image = GraphicsDevice.Presenter.BackBuffer.ReadBackImage(GraphicsContext.CommandList).Wait();
            width = image.Description.Width;
            height = image.Description.Height;
            pixels = image.PixelBuffer[0].GetPixels<Color>();
        });
    }

    [Fact]
    public void EachViewHasTheShadowInEveryCascade()
    {
        RunGameTest(this);

        Assert.NotNull(pixels);
        var splits = shadowMapRenderer.CascadeSplits;
        Assert.NotNull(splits);
        Assert.Equal(CascadeCount, splits.Length);

        var errors = new StringBuilder();
        for (var eye = 0; eye < 2; eye++)
        {
            var lit = new List<float>();
            var shadowed = new List<(Int2 Pixel, float Brightness, int Cascade)>();
            var shadowedPerCascade = new int[CascadeCount];
            var view = views.ViewMatrices[eye];
            var inverseViewProjection = Matrix4x4.Invert(view * views.ProjectionMatrix, out var inverse) ? inverse : default;
            var viewWidth = width / 2;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < viewWidth; x++)
                {
                    // The point of the floor this pixel shows
                    var ndc = new Vector2((x + 0.5f) / viewWidth * 2 - 1, 1 - (y + 0.5f) / height * 2);
                    var near = Vector4.Transform(new Vector3(ndc, 0), inverseViewProjection).PerspectiveDivide();
                    var far = Vector4.Transform(new Vector3(ndc, 1), inverseViewProjection).PerspectiveDivide();
                    if (far.Y >= near.Y)
                        continue;
                    var floorPoint = Vector3.Lerp(near, far, near.Y / (near.Y - far.Y));
                    if (-Vector3.Transform(floorPoint, view).Z > MaxCheckedDepth)
                        continue;

                    var brightness = Brightness(pixels[y * width + eye * viewWidth + x]);
                    var distanceToGap = Math.Abs(floorPoint.X);
                    if (distanceToGap < LitHalfWidth - EdgeMargin)
                    {
                        lit.Add(brightness);
                    }
                    else if (distanceToGap > LitHalfWidth + EdgeMargin)
                    {
                        // The cascade the shared view gives this point, as the shadow maps were fit to it
                        var depth = -Vector3.Transform(floorPoint, shadowMapRenderer.LightingView).Z;
                        var cascade = splits.Take(CascadeCount - 1).Count(split => depth > split);
                        shadowedPerCascade[cascade]++;
                        shadowed.Add((new Int2(x, y), brightness, cascade));
                    }
                }
            }

            Assert.True(lit.Count > 1000, $"eye {eye}: only {lit.Count} pixels show the lit strip");
            var litMean = lit.Average();
            Assert.True(litMean > 40, $"eye {eye}: the lit strip is dark ({litMean:F1})");
            for (var cascade = 0; cascade < CascadeCount; cascade++)
                Assert.True(shadowedPerCascade[cascade] > 100, $"eye {eye}: only {shadowedPerCascade[cascade]} shadowed pixels in cascade {cascade} (splits {string.Join(", ", splits)})");

            var darkLit = lit.Count(brightness => brightness < litMean * 0.5f);
            if (darkLit > 0)
                errors.AppendLine($"eye {eye}: {darkLit} of {lit.Count} pixels of the lit strip are dark");
            var litShadows = shadowed.Where(pixel => pixel.Brightness > litMean * 0.1f).ToList();
            if (litShadows.Count > 0)
            {
                var perCascade = string.Join(", ", Enumerable.Range(0, CascadeCount).Select(cascade => $"{litShadows.Count(pixel => pixel.Cascade == cascade)}/{shadowedPerCascade[cascade]}"));
                var first = litShadows[0];
                errors.AppendLine($"eye {eye}: {litShadows.Count} pixels of the shadow are lit, per cascade {perCascade}, the first at {first.Pixel} ({first.Brightness:F1}, lit {litMean:F1})");
            }
        }

        Assert.True(errors.Length == 0, errors.ToString());
    }

    private static float Brightness(Color pixel) => (pixel.R + pixel.G + pixel.B) / 3.0f;

    /// <summary>
    /// Keeps, after each collect, the cascade splits of the shadow map and the view the shadow maps were fit to.
    /// </summary>
    private sealed class RecordingShadowMapRenderer(IShadowMapRenderer inner) : IShadowMapRenderer
    {
        public float[] CascadeSplits { get; private set; }

        public Matrix4x4 LightingView { get; private set; }

        public RenderSystem RenderSystem { get => inner.RenderSystem; set => inner.RenderSystem = value; }

        public HashSet<RenderView> RenderViewsWithShadows => inner.RenderViewsWithShadows;

        public List<ILightShadowMapRenderer> Renderers => inner.Renderers;

        public LightShadowMapTexture FindShadowMap(RenderView renderView, RenderLight light) => inner.FindShadowMap(renderView, light);

        public void Collect(RenderContext context, Dictionary<RenderView, ForwardLightingRenderFeature.RenderViewLightData> renderViewLightDatas)
        {
            inner.Collect(context, renderViewLightDatas);

            foreach (var (renderView, data) in renderViewLightDatas)
            {
                foreach (var shadowMap in data.RenderLightsWithShadows.Values)
                {
                    if (shadowMap.ShaderData is LightDirectionalShadowMapRenderer.ShaderData shaderData)
                    {
                        CascadeSplits = shaderData.CascadeSplits.ToArray();
                        LightingView = renderView.View;
                    }
                }
            }
        }

        public void Draw(RenderDrawContext drawContext) => inner.Draw(drawContext);

        public void PrepareAtlasAsRenderTargets(CommandList commandList) => inner.PrepareAtlasAsRenderTargets(commandList);

        public void PrepareAtlasAsShaderResourceViews(CommandList commandList) => inner.PrepareAtlasAsShaderResourceViews(commandList);

        public void Flush(RenderDrawContext context) => inner.Flush(context);
    }
}
