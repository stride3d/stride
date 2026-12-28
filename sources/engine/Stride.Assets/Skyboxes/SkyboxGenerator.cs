// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Mathematics;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Rendering;
using Stride.Rendering.ComputeEffect.GGXPrefiltering;
using Stride.Rendering.ComputeEffect.LambertianPrefiltering;
using Stride.Rendering.Images;
using Stride.Rendering.Skyboxes;
using Stride.Games;
using Stride.Graphics;
using Stride.Graphics.Data;
using Stride.Rendering.Materials;
using Stride.Shaders;
using Stride.Shaders.Compiler;

namespace Stride.Assets.Skyboxes
{
    public class SkyboxGeneratorContext : ShaderGeneratorContext
    {
        public SkyboxGeneratorContext(SkyboxAsset skybox, IDatabaseFileProviderService fileProviderService)
            : this(skybox, fileProviderService, null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SkyboxGeneratorContext"/> class.
        /// </summary>
        /// <param name="skybox">The skybox to generate.</param>
        /// <param name="fileProviderService">The provider of the database the textures load from, and the effects compile into.</param>
        /// <param name="shaderSourceProvider">The provider the effects read their shaders from; <c>null</c> to read them from the database.</param>
        public SkyboxGeneratorContext(SkyboxAsset skybox, IDatabaseFileProviderService fileProviderService, IVirtualFileProvider shaderSourceProvider)
        {
            Skybox = skybox ?? throw new ArgumentNullException(nameof(skybox));
            Services = new ServiceRegistry();
            Services.AddService(fileProviderService);
            Content = new ContentManager(Services);
            Services.AddService<IContentManager>(Content);
            Services.AddService(Content);

            GraphicsDevice = GraphicsDevice.New(StrideConfig.GraphicsDebugMode ? DeviceCreationFlags.Debug : DeviceCreationFlags.None);
            GraphicsDeviceService = new GraphicsDeviceServiceLocal(Services, GraphicsDevice);
            Services.AddService(GraphicsDeviceService);

            var graphicsContext = new GraphicsContext(GraphicsDevice);
            Services.AddService(graphicsContext);

            EffectSystem = new EffectSystem(Services);
            EffectSystem.Compiler = EffectCompilerFactory.CreateEffectCompiler(shaderSourceProvider ?? Content.FileProvider, EffectSystem, database: Content.FileProvider);

            Services.AddService(EffectSystem);
            EffectSystem.Initialize();
            ((IContentable)EffectSystem).LoadContent();
            ((EffectCompilerCache)EffectSystem.Compiler).CompileEffectAsynchronously = false;

            RenderContext = RenderContext.GetShared(Services);
            RenderDrawContext = new RenderDrawContext(Services, RenderContext, graphicsContext);
        }

        public IServiceRegistry Services { get; private set; }

        public EffectSystem EffectSystem { get; private set; }

        public GraphicsDevice GraphicsDevice { get; private set; }

        public IGraphicsDeviceService GraphicsDeviceService { get; private set; }

        public RenderContext RenderContext { get; private set; }

        public RenderDrawContext RenderDrawContext { get; private set; }

        public SkyboxAsset Skybox { get; }

        protected override void Destroy()
        {
            EffectSystem.Dispose();
            GraphicsDevice.Dispose();

            base.Destroy();
        }
    }

    public class SkyboxResult : LoggerResult
    {
        public Skybox Skybox { get; set; }
    }

    public class SkyboxGenerator
    {
        public static SkyboxResult Compile(SkyboxAsset asset, SkyboxGeneratorContext context)
        {
            if (asset == null) throw new ArgumentNullException("asset");
            if (context == null) throw new ArgumentNullException("context");
            var result = new SkyboxResult { Skybox = new Skybox() };

            var parameters = context.Parameters;
            var skybox = result.Skybox;
            skybox.Parameters = parameters;

            var cubemap = asset.CubeMap;
            if (cubemap == null)
            {
                return result;
            }

            // load the skybox texture from the asset.
            var reference = AttachedReferenceManager.GetAttachedReference(cubemap);
            var loadedTexture = context.Content.Load<Texture>(BuildTextureForSkyboxGenerationLocation(reference.Url), ContentManagerLoaderSettings.StreamingDisabled);
            var skyboxTexture = loadedTexture;
            if (skyboxTexture.ViewDimension == TextureDimension.Texture2D)
            {
                var cubemapSize = (int)Math.Pow(2, Math.Ceiling(Math.Log(skyboxTexture.Width / 4) / Math.Log(2))); // maximum resolution is around horizontal middle line which composes 4 images.
                skyboxTexture = CubemapFromTextureRenderer.GenerateCubemap(context.Services, context.RenderDrawContext, skyboxTexture, cubemapSize);
            }
            else if (skyboxTexture.ViewDimension != TextureDimension.TextureCube)
            {
                result.Error($"SkyboxGenerator: The texture type ({skyboxTexture.ViewDimension}) used as skybox is not supported. Should be a Cubemap or a 2D texture.");
                return result;
            }

            // The prefilters read the radiance through its mipmaps, both to fill the highest level and to
            // pick a sampling level per roughness, so build the chain when the source comes without one
            // (e.g. a cubemap generated from a 2D texture above).
            if (skyboxTexture.MipLevelCount == 1)
            {
                var mipless = skyboxTexture;
                skyboxTexture = GenerateMipmaps(context, mipless);
                if (mipless != loadedTexture)
                    mipless.Dispose();
            }

            // If we are using the skybox asset for lighting, we can compute it
            // Specular lighting only?
            if (!asset.IsSpecularOnly)
            {
                // -------------------------------------------------------------------
                // Calculate Diffuse prefiltering
                // -------------------------------------------------------------------
                var lamberFiltering = new LambertianPrefilteringSHNoCompute(context.RenderContext)
                {
                    HarmonicOrder = (int)asset.DiffuseSHOrder,
                    RadianceMap = skyboxTexture
                };
                lamberFiltering.Draw(context.RenderDrawContext);

                var coefficients = lamberFiltering.PrefilteredLambertianSH.Coefficients;
                for (int i = 0; i < coefficients.Length; i++)
                {
                    coefficients[i] = coefficients[i]*SphericalHarmonics.BaseCoefficients[i];
                }

                skybox.DiffuseLightingParameters.Set(SkyboxKeys.Shader, new ShaderClassSource("SphericalHarmonicsEnvironmentColor", lamberFiltering.HarmonicOrder));
                skybox.DiffuseLightingParameters.Set(SphericalHarmonicsEnvironmentColorKeys.SphericalColors, coefficients);
            }

            // -------------------------------------------------------------------
            // Calculate Specular prefiltering
            // -------------------------------------------------------------------
            var specularRadiancePrefilterGGX = new RadiancePrefilteringGGXNoCompute(context.RenderContext);

            var textureSize = asset.SpecularCubeMapSize <= 0 ? 64 : asset.SpecularCubeMapSize;
            textureSize = (int)Math.Pow(2, Math.Round(Math.Log(textureSize, 2)));
            if (textureSize < 64) textureSize = 64;

            // TODO: Add support for HDR 32bits
            var filteringTextureFormat = skyboxTexture.Format.IsHDR ? skyboxTexture.Format : PixelFormat.R8G8B8A8_UNorm;

            //var outputTexture = Texture.New2D(graphicsDevice, 256, 256, skyboxTexture.Format, TextureFlags.ShaderResource | TextureFlags.UnorderedAccess, 6);
            using (var outputTexture = Texture.New2D(context.GraphicsDevice, textureSize, textureSize, true, filteringTextureFormat, TextureFlags.ShaderResource | TextureFlags.RenderTarget, 6))
            {
                specularRadiancePrefilterGGX.RadianceMap = skyboxTexture;
                specularRadiancePrefilterGGX.PrefilteredRadiance = outputTexture;
                specularRadiancePrefilterGGX.Draw(context.RenderDrawContext);

                var cubeTexture = Texture.NewCube(context.GraphicsDevice, textureSize, true, filteringTextureFormat);
                context.RenderDrawContext.CommandList.Copy(outputTexture, cubeTexture);

                cubeTexture.SetSerializationData(cubeTexture.ReadBackImage(context.RenderDrawContext.CommandList).Wait());

                skybox.SpecularLightingParameters.Set(SkyboxKeys.Shader, new ShaderClassSource("RoughnessCubeMapEnvironmentColor"));
                skybox.SpecularLightingParameters.Set(SkyboxKeys.CubeMap, cubeTexture);
            }
            // TODO: cubeTexture is not deallocated

            // Release the intermediate radiance when one was created above; the loaded texture belongs to the content manager.
            if (skyboxTexture != loadedTexture)
                skyboxTexture.Dispose();

            return result;
        }

        private static Texture GenerateMipmaps(SkyboxGeneratorContext context, Texture texture)
        {
            var format = texture.Format.IsCompressed
                ? texture.Format.IsHDR ? PixelFormat.R16G16B16A16_Float : texture.Format.IsSRgb ? PixelFormat.R8G8B8A8_UNorm_SRgb : PixelFormat.R8G8B8A8_UNorm
                : texture.Format;
            var mipped = Texture.NewCube(context.GraphicsDevice, texture.Width, true, format, TextureFlags.ShaderResource | TextureFlags.RenderTarget);

            using var scaler = new ImageScaler(SamplingPattern.Linear);
            for (var face = 0; face < 6; face++)
            {
                for (var mip = 0; mip < mipped.MipLevelCount; mip++)
                {
                    // A single bilinear tap at an exact 2x downscale averages the 2x2 source texels
                    using var source = mip == 0
                        ? texture.ToTextureView(ViewType.Single, face, 0)
                        : mipped.ToTextureView(ViewType.Single, face, mip - 1);
                    using var target = mipped.ToTextureView(ViewType.Single, face, mip);
                    scaler.SetInput(0, source);
                    scaler.SetOutput(target);
                    scaler.Draw(context.RenderDrawContext);
                }
            }

            // Each mip-level was read as the next one's input, except the last one, still a render target:
            // the prefiltering passes sample the whole texture
            context.RenderDrawContext.CommandList.ResourceBarrierTransition(mipped, BarrierLayout.ShaderResource);

            return mipped;
        }

        public static string BuildTextureForSkyboxGenerationLocation(string textureLocation)
        {
            return textureLocation + "__ForSkyboxCompilation__";
        }
    }
}
