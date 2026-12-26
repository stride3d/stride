// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Images;
using Buffer = Stride.Graphics.Buffer;
using System.Numerics;

namespace Stride.Rendering.ComputeEffect.LambertianPrefiltering
{
    /// <summary>
    /// Performs Lambertian pre-filtering in the form of Spherical Harmonics.
    /// </summary>
    public class LambertianPrefilteringSHNoCompute : ImageEffect
    {
        private int harmonicalOrder;

        private readonly ImageEffectShader firstPassEffect;
        private readonly ImageEffectShader secondPassEffect;

        /// <summary>
        /// Gets or sets the level of precision desired when calculating the spherical harmonics.
        /// </summary>
        public int HarmonicOrder
        {
            get { return harmonicalOrder; }
            set
            {
                harmonicalOrder = Math.Max(1, Math.Min(5, value));

                firstPassEffect.Parameters.Set(SphericalHarmonicsParameters.HarmonicsOrder, harmonicalOrder);
            }
        }

        /// <summary>
        /// Gets the computed spherical harmonics corresponding to the pre-filtered lambertian.
        /// </summary>
        public SphericalHarmonics PrefilteredLambertianSH { get; private set; }

        /// <summary>
        /// Gets or sets the input radiance map to pre-filter.
        /// </summary>
        public Texture RadianceMap { get; set; }

        public LambertianPrefilteringSHNoCompute(RenderContext context)
            : base(context, "LambertianPrefilteringSHNoCompute")
        {
            firstPassEffect = new ImageEffectShader("LambertianPrefilteringSHNoComputeEffectPass1");
            secondPassEffect = new ImageEffectShader("LambertianPrefilteringSHNoComputePass2");

            HarmonicOrder = 3;
        }

        protected override void DrawCore(RenderDrawContext context)
        {
            var inputTexture = RadianceMap;
            if (inputTexture == null)
                return;

            var coefficientsCount = harmonicalOrder * harmonicalOrder;
            var faceCount = inputTexture.ViewDimension == TextureDimension.TextureCube ? 6 : 1;
            if (faceCount == 1)
            {
                throw new NotSupportedException("Only texture cube are currently supported as input of 'LambertianPrefilteringNoCompute' effect.");
            }
            firstPassEffect.Parameters.Set(SphericalHarmonicsParameters.HarmonicsOrder, harmonicalOrder);
            firstPassEffect.Parameters.Set(LambertianPrefilteringSHNoComputePass1Keys.RadianceMap, inputTexture);

            // Create a tree of power-of-two textures for summing up coefficients
            var intermediateSize = new Int2(MathUtil.NextPowerOfTwo(inputTexture.Width), MathUtil.NextPowerOfTwo(inputTexture.Height));
            var intermediateTextures = new List<Texture>();

            intermediateTextures.Add(NewScopedRenderTarget2D(intermediateSize.X, intermediateSize.Y, PixelFormat.R32G32B32A32_Float));
            while (intermediateSize.X > 1 || intermediateSize.Y > 1)
            {
                if (intermediateSize.X > 1)
                    intermediateSize.X >>= 1;
                if (intermediateSize.Y > 1)
                    intermediateSize.Y >>= 1;

                intermediateTextures.Add(NewScopedRenderTarget2D(intermediateSize.X, intermediateSize.Y, PixelFormat.R32G32B32A32_Float));
            }

            // A place in one read-back Buffer for each coefficient
            var lastTexture = intermediateTextures[intermediateTextures.Count - 1];
            var footprints = new TextureFootprint[coefficientsCount];
            long readbackSize = 0;
            for (var c = 0; c < coefficientsCount; c++)
            {
                footprints[c] = lastTexture.GetCopyableFootprint(subresource: 0, readbackSize);
                readbackSize = footprints[c].Offset + footprints[c].Size;
            }
            using var readback = Buffer.Readback.New(GraphicsDevice, checked((int) readbackSize));

            // Calculate one coefficient at a time
            for (var c = 0; c < coefficientsCount; c++)
            {
                // Project the radiance on the SH basis and sum up the results for all faces
                firstPassEffect.Parameters.Set(LambertianPrefilteringSHNoComputePass1Keys.CoefficientIndex, c);
                firstPassEffect.Parameters.Set(LambertianPrefilteringSHNoComputePass1Keys.RadianceMap, RadianceMap);
                firstPassEffect.SetOutput(intermediateTextures[0]);
                ((RendererBase)firstPassEffect).Draw(context);

                // Recursive summation
                for (var i = 1; i < intermediateTextures.Count; i++)
                {
                    secondPassEffect.SetInput(intermediateTextures[i - 1]);
                    secondPassEffect.SetOutput(intermediateTextures[i]);
                    ((RendererBase)secondPassEffect).Draw(context);
                }

                context.CommandList.CopyTextureToBuffer(lastTexture, subresource: 0, readback, footprints[c].Offset);
            }

            // Create and initialize result SH
            PrefilteredLambertianSH = new SphericalHarmonics(HarmonicOrder);

            // Read back coefficients and store it in the SH
            var coefficients = readback.ReadBack<byte>(context.CommandList).Wait();
            for (var c = 0; c < coefficientsCount; c++)
            {
                var value = MemoryMarshal.Read<Vector4>(coefficients.AsSpan(checked((int) footprints[c].Offset)));
                PrefilteredLambertianSH.Coefficients[c] = 4 * MathUtil.Pi / value.W * new Color3(value.X, value.Y, value.Z);
            }
        }
    }
}
