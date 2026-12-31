// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_NULL

namespace Stride.Graphics
{
    public partial struct GraphicsDeviceFeatures
    {
        internal GraphicsDeviceFeatures(GraphicsDevice deviceRoot)
        {
            NullHelper.ToImplement();

            mapFeaturesPerFormat = new FeaturesPerFormat[FormatMapLength];
            for (int i = 0; i < mapFeaturesPerFormat.Length; i++)
                mapFeaturesPerFormat[i] = new FeaturesPerFormat((PixelFormat)i, MultisampleCount.None, ComputeShaderFormatSupport.None, FormatSupport.None);
            HasComputeShaders = true;
            HasDepthAsReadOnlyRT = false;
            HasDepthAsSRV = true;
            HasMultiSampleDepthAsSRV = false;
            HasIndex32Bits = true;
            HasGeometryShaders = true;
            HasPixelShaderUnorderedAccess = true;
            HasDoublePrecision = true;
            HasDriverCommandLists = true;
            HasMultiThreadingConcurrentResources = true;
            HasResourceRenaming = true;
            HasBufferMapping = false;
            ConstantBufferOffsetAlignment = deviceRoot.ConstantBufferDataPlacementAlignment;
            TextureCopyPlacementAlignment = 16;
            HasSRgb = true;
            RequestedProfile = GraphicsProfile.Level_11_2;
            CurrentProfile = GraphicsProfile.Level_11_2;
        }
    }
}

#endif
