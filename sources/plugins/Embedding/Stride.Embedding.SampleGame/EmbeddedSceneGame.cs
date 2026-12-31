// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Numerics;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Games;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using Stride.Rendering.Skyboxes;
using Stride.Shaders;

namespace Stride.Embedding.SampleGame;

/// <summary>
/// Hosts a scene with a camera, ground, skybox and directional light that an application extends in its own code.
/// </summary>
public abstract class EmbeddedSceneGame : Game
{
    private Texture? skyTexture;

    /// <summary>
    /// Initializes a new instance of the <see cref="EmbeddedSceneGame"/> class.
    /// </summary>
    protected EmbeddedSceneGame()
    {
        AutoLoadDefaultSettings = false;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_10_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_10_0;
        GraphicsDeviceManager.PreferredDepthStencilFormat = PixelFormat.D24_UNorm_S8_UInt;
        GraphicsDeviceManager.PreferredColorSpace = ColorSpace.Linear;
    }

    /// <summary>
    /// Gets the direction towards the sun used by the sky and directional light.
    /// </summary>
    protected static readonly Vector3 SunDirection = Vector3.Normalize(new Vector3(0.55f, 0.5f, -0.6f));

    /// <summary>
    /// Gets the scene the application can add its own entities and loaded models to.
    /// </summary>
    public Scene Scene { get; private set; } = null!;

    /// <summary>
    /// Gets the camera of the scene.
    /// </summary>
    public CameraComponent Camera { get; private set; } = null!;

    /// <inheritdoc/>
    protected override async Task LoadContent()
    {
        await base.LoadContent();

        Camera = new CameraComponent();
        var compositor = GraphicsCompositorHelper.CreateDefault(
            enablePostEffects: true,
            camera: Camera,
            clearColor: new Color4(0.45f, 0.62f, 0.85f, 1f));
        SceneSystem.GraphicsCompositor = compositor;

        var scene = new Scene();

        var cameraEntity = new Entity("Camera") { Camera };
        cameraEntity.Transform.Position = new Vector3(2.6f, 0.6f, -1.0f);
        cameraEntity.Transform.Rotation = new Quaternion(0f, 0.82903755f, 0f, 0.5591929f);
        scene.Entities.Add(cameraEntity);

        var groundMaterial = Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(new Color4(0.14f, 0.14f, 0.14f, 1f))),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
                MicroSurface = new MaterialGlossinessMapFeature(new ComputeFloat(0.1f)),
                Specular = new MaterialMetalnessMapFeature(new ComputeFloat(0f)),
                SpecularModel = CreateSpecularModel(),
            },
        });
        var groundModel = new ProceduralModelDescriptor(new PlaneProceduralModel
        {
            Size = new Vector2(10f),
            MaterialInstance = { Material = groundMaterial },
        }).GenerateModel(Services);
        scene.Entities.Add(new Entity("Ground") { new ModelComponent { Model = groundModel } });

        skyTexture = CreateSkyTexture();

        var skybox = new Skybox();
        skybox.DiffuseLightingParameters.Set(SkyboxKeys.Shader, new ShaderClassSource("SphericalHarmonicsEnvironmentColor", 2));
        skybox.DiffuseLightingParameters.Set(SphericalHarmonicsEnvironmentColorKeys.SphericalColors,
            [new Color3(0.45f, 0.55f, 0.72f), default, default, default]);
        skybox.SpecularLightingParameters.Set(SkyboxKeys.Shader, new ShaderClassSource("RoughnessCubeMapEnvironmentColor"));
        skybox.SpecularLightingParameters.Set(SkyboxKeys.CubeMap, skyTexture);

        var skyEntity = new Entity("Skybox")
        {
            new BackgroundComponent { Texture = skyTexture },
            new LightComponent { Type = new LightSkybox { Skybox = skybox }, Intensity = 1f },
        };
        scene.Entities.Add(skyEntity);

        var lightDirection = -SunDirection;
        var directionalLight = new Entity("Directional light")
        {
            new LightComponent
            {
                Intensity = 3f,
                Type = new LightDirectional
                {
                    Color = new ColorRgbProvider(Color.White),
                    Shadow = { Enabled = true },
                },
            },
        };
        directionalLight.Transform.Rotation = Quaternion.CreateFromDirections(new Vector3(0f, 0f, -1f), lightDirection);
        scene.Entities.Add(directionalLight);

        Scene = scene;
        BuildSceneContent(scene);
        SceneSystem.SceneInstance = new SceneInstance(Services, scene);
    }

    /// <summary>
    /// Adds application-specific entities, procedural models or loaded content to the scene.
    /// </summary>
    /// <param name="scene">The scene to extend.</param>
    protected virtual void BuildSceneContent(Scene scene)
    {
    }

    /// <summary>
    /// Updates application-specific scene content each frame.
    /// </summary>
    /// <param name="gameTime">The current game time.</param>
    protected virtual void UpdateSceneContent(GameTime gameTime)
    {
    }

    /// <inheritdoc/>
    protected override void Update(GameTime gameTime)
    {
        base.Update(gameTime);

        UpdateSceneContent(gameTime);
    }

    /// <inheritdoc/>
    protected override void Destroy()
    {
        skyTexture?.Dispose();
        skyTexture = null;
        base.Destroy();
    }

    /// <summary>
    /// Creates the microfacet specular model used by the scene materials.
    /// </summary>
    protected static MaterialSpecularMicrofacetModelFeature CreateSpecularModel()
    {
        return new MaterialSpecularMicrofacetModelFeature
        {
            Fresnel = new MaterialSpecularMicrofacetFresnelSchlick(),
            Visibility = new MaterialSpecularMicrofacetVisibilitySmithSchlickGGX(),
            NormalDistribution = new MaterialSpecularMicrofacetNormalDistributionGGX(),
            Environment = new MaterialSpecularMicrofacetEnvironmentGGXPolynomial(),
        };
    }

    private Texture CreateSkyTexture()
    {
        const int size = 64;
        var faces = new Color[6][];
        for (var face = 0; face < 6; face++)
        {
            var pixels = new Color[size * size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var u = (x + 0.5f) / size * 2f - 1f;
                    var v = (y + 0.5f) / size * 2f - 1f;
                    var direction = CubeMapDirection(u, v, face);
                    pixels[y * size + x] = (Color)EvaluateSky(direction);
                }
            }

            faces[face] = pixels;
        }

        return Texture.NewCube(GraphicsDevice, size, PixelFormat.R8G8B8A8_UNorm, faces);
    }

    private static Vector3 CubeMapDirection(float u, float v, int face)
    {
        var direction = face switch
        {
            0 => new Vector3(1f, -v, -u),
            1 => new Vector3(-1f, -v, u),
            2 => new Vector3(u, 1f, v),
            3 => new Vector3(u, -1f, -v),
            4 => new Vector3(u, -v, 1f),
            _ => new Vector3(-u, -v, -1f),
        };
        return Vector3.Normalize(direction);
    }

    private static Color4 EvaluateSky(Vector3 direction)
    {
        var horizon = new Color4(0.72f, 0.82f, 0.95f, 1f);
        var zenith = new Color4(0.09f, 0.22f, 0.52f, 1f);
        var ground = new Color4(0.10f, 0.11f, 0.14f, 1f);

        Color4 color;
        if (direction.Y >= 0f)
            color = Color4.Lerp(horizon, zenith, MathF.Pow(Math.Clamp(direction.Y, 0f, 1f), 0.5f));
        else
            color = Color4.Lerp(horizon, ground, MathF.Pow(Math.Clamp(-direction.Y, 0f, 1f), 0.45f));

        var sunDot = MathF.Max(0f, Vector3.Dot(direction, SunDirection));
        var glow = MathF.Pow(sunDot, 96f) * 0.9f + MathF.Pow(sunDot, 12f) * 0.18f;
        color.R = MathF.Min(1f, color.R + glow);
        color.G = MathF.Min(1f, color.G + glow * 0.92f);
        color.B = MathF.Min(1f, color.B + glow * 0.78f);
        color.A = 1f;
        return color;
    }
}
