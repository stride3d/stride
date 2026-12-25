// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Images;
using System.Numerics;

namespace Stride.Rendering.Compositing
{
    /// <summary>
    /// A renderer to resolve MSAA textures.
    /// </summary>
    [DataContract]
    [Display("MSAA Resolver")]
    public class MSAAResolver : ImageEffect
    {
        private readonly ImageEffectShader msaaResolver;
        private readonly ImageEffectShader msaaDepthResolver;

        /// <summary>
        /// MSAA resolve shader modes.
        /// </summary>
        public enum FilterTypes
        {
            /// <summary>
            /// Default filter
            /// </summary>
            Default = 0,

            /// <summary>
            /// Box filter.
            /// </summary>
            Box = 1,

            /// <summary>
            /// Triangle filter.
            /// </summary>
            Triangle = 2,

            /// <summary>
            /// Gaussian filter.
            /// </summary>
            Gaussian = 3,

            /// <summary>
            /// Blackman Harris filter.
            /// </summary>
            BlackmanHarris = 4,

            /// <summary>
            /// Smoothstep function filter.
            /// </summary>
            SmoothStep = 5,

            /// <summary>
            /// B-Spline filter.
            /// </summary>
            BSpline = 6,

            /// <summary>
            /// Catmull Rom filter.
            /// </summary>
            CatmullRom = 7,

            /// <summary>
            /// Mitchell filter.
            /// </summary>
            Mitchell = 8,

            /// <summary>
            /// Sinus function filter.
            /// </summary>
            Sinc = 9,
        }

        /// <summary>
        /// How the samples of a multisampled depth buffer are combined.
        /// </summary>
        public enum DepthResolveFunction
        {
            /// <summary>
            /// Keeps the smallest sample: the nearest one when depth is standard (near is 0).
            /// </summary>
            Min = 0,

            /// <summary>
            /// Keeps the largest sample: the nearest one when depth is reversed (near is 1).
            /// </summary>
            Max = 1,
        }

        [DataMemberIgnore]
        [DefaultValue(true)]
        public override bool Enabled { get; set; } = true;   // We don't want the checkbox for enabling/disabling the resolver to be visible, because the resolver is always used when MSAA is on.

        /// <summary>
        /// MSAA resolve filter type.
        /// </summary>
        [DataMember(10)]
        [DefaultValue(FilterTypes.BSpline)]
        public FilterTypes FilterType { get; set; } = FilterTypes.BSpline;

        /// <summary>
        /// MSAA resolve filter radius value.
        /// </summary>
        [DataMember(20)]
        [DefaultValue(1.0f)]
        [DataMemberRange(0.5, 3.0, 0.01, 0.1, 3)]
        public float FilterRadius { get; set; } = 1.0f;

        /// <summary>
        /// The function that resolves a multisampled depth buffer: Min keeps the nearest sample with standard depth, Max the nearest one with reversed depth (near is 1).
        /// </summary>
        [DataMember(30)]
        [DefaultValue(DepthResolveFunction.Min)]
        public DepthResolveFunction DepthResolve { get; set; } = DepthResolveFunction.Min;

        /// <summary>
        /// Initializes a new instance of the <see cref="MSAAResolver"/> class.
        /// </summary>
        public MSAAResolver()
            : this("MSAAResolverEffect", "MSAADepthResolverEffect")
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="MSAAResolver"/> class.
        /// </summary>
        /// <param name="msaaResolverShaderName">Name of the MSAA resolve pass shader.</param>
        /// <param name="msaaDepthResolverShaderName">Name of the MSAA depth resolve pass shader.</param>
        public MSAAResolver(string msaaResolverShaderName, string msaaDepthResolverShaderName)
            : base(msaaResolverShaderName)
        {
            if (msaaResolverShaderName == null) throw new ArgumentNullException(nameof(msaaResolverShaderName));
            if (msaaDepthResolverShaderName == null) throw new ArgumentNullException(nameof(msaaDepthResolverShaderName));

            msaaResolver = new ImageEffectShader(msaaResolverShaderName);
            msaaDepthResolver = new ImageEffectShader(msaaDepthResolverShaderName);

            EnableSetRenderTargets = false;
        }

        /// <summary>
        /// Resolves the specified input multisampled texture.
        /// </summary>
        /// <param name="drawContext">The draw context.</param>
        /// <param name="input">The input.</param>
        /// <param name="output">The output.</param>
        public void Resolve(RenderDrawContext drawContext, Texture input, Texture output)
        {
            SetInput(0, input);
            SetOutput(output);
            Draw(drawContext);
        }

        protected override void InitializeCore()
        {
            base.InitializeCore();
            ToLoadAndUnload(msaaResolver);
            ToLoadAndUnload(msaaDepthResolver);
        }

        protected override void DrawCore(RenderDrawContext drawContext)
        {
            var input = GetInput(0);
            var output = GetOutput(0);
            if (input == null)
                throw new ArgumentNullException(nameof(input));
            if (output == null)
                throw new ArgumentNullException(nameof(output));
            if (!input.IsMultiSampled)
                throw new ArgumentOutOfRangeException(nameof(input), "Source texture is not a MSAA texture.");
            if (output.IsMultiSampled)
                throw new ArgumentOutOfRangeException(nameof(input), "Destination texture is a MSAA texture.");

            // Prepare
            int samplesCount = (int)input.MultisampleCount;
            var inputSize = input.Size;
            // SvPosUnpack = float4(float2(0.5, -0.5) * TextureSize, float2(0.5, 0.5) * TextureSize))
            // TextureSizeLess1 = TextureSize - 1
            var svPosUnpack = new Vector4(0.5f * inputSize.Width, -0.5f * inputSize.Height, 0.5f * inputSize.Width, 0.5f * inputSize.Height);
            var textureSizeLess1 = new Vector2(inputSize.Width - 1.0f, inputSize.Height - 1.0f);

            // The input is a shader parameter, not an image effect input: transition it here
            drawContext.CommandList.ResourceBarrierTransition(input, BarrierLayout.ShaderResource);

            if (input.IsDepthStencil)
            {
                System.Diagnostics.Debug.Assert(output.IsDepthStencil, "input and output IsDepthStencil don't match");

                // Resolve using custom pixel shader (output depth only)
                msaaDepthResolver.DepthStencilState = new DepthStencilStateDescription(true, true) { DepthBufferFunction = CompareFunction.Always };
                msaaDepthResolver.Parameters.Set(MSAAResolverParams.MSAASamples, samplesCount);
                msaaDepthResolver.Parameters.Set(MSAAResolverParams.MSAADepthResolveMax, DepthResolve == DepthResolveFunction.Max ? 1 : 0);
                msaaDepthResolver.Parameters.Set(MSAADepthResolverShaderKeys.SvPosUnpack, svPosUnpack);
                msaaDepthResolver.Parameters.Set(MSAADepthResolverShaderKeys.TextureSizeLess1, textureSizeLess1);
                msaaDepthResolver.Parameters.Set(MSAADepthResolverShaderKeys.InputTexture, input);
                msaaDepthResolver.SetDepthOutput(output, (Texture)null);
                msaaDepthResolver.Draw(drawContext);
            }
            else
            {
                // Resolve using custom pixel shader
                msaaResolver.Parameters.Set(MSAAResolverParams.MSAASamples, samplesCount);
                msaaResolver.Parameters.Set(MSAAResolverParams.ResolveFilterDiameter, FilterRadius * 2.0f);
                msaaResolver.Parameters.Set(MSAAResolverShaderKeys.SvPosUnpack, svPosUnpack);
                msaaResolver.Parameters.Set(MSAAResolverShaderKeys.TextureSizeLess1, textureSizeLess1);
                msaaResolver.Parameters.Set(MSAAResolverShaderKeys.InputTexture, input);
                if (samplesCount > 1)
                    msaaResolver.Parameters.Set(MSAAResolverParams.ResolveFilterType, (int)FilterType);
                msaaResolver.SetOutput(output);
                msaaResolver.Draw(drawContext);
            }
        }
    }
}
