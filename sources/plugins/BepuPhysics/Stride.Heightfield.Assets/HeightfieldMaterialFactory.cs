// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets;
using Stride.Assets.Materials;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Core.Mathematics;
using Stride.Graphics;

namespace Stride.Heightfield.Assets;

public class HeightfieldMaterialFactory : AssetFactory<MaterialAsset>
{
    public override MaterialAsset New()
    {
        return new MaterialAsset()
        {
            Attributes =
            {
                Tessellation = new MaterialTessellationFlatFeature(),
                Displacement = new HeightfieldDisplacementFeature()
                {
                    Stage = DisplacementMapStage.Domain,
                    HeightfieldSource = null,
                },
                Surface = new MaterialNormalMapFeature()
                {
                    NormalMap = new ComputeTextureColor()
                    {
                        FallbackValue = new ComputeColor(Color4.White),
                        AddressModeU = TextureAddressMode.Clamp,
                        AddressModeV = TextureAddressMode.Clamp,
                    }
                },

                Diffuse = new MaterialDiffuseMapFeature()
                {
                    DiffuseMap = new ComputeColor(new Color4(0.5f, 0.5f, 0.5f)),
                },
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            }
        };
    }
}
