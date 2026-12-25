using Stride.Core.Assets;
using Stride.Assets.Materials;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Core.Mathematics;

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
                    HeightfieldSource = null
                },
                Surface = new MaterialNormalMapFeature()
                {
                    NormalMap = new ComputeTextureColor()
                    {
                        FallbackValue = new ComputeColor(Color4.White)
                    }
                },

                Diffuse = new MaterialDiffuseMapFeature()
                {
                    DiffuseMap = new ComputeColor(new Color4(0.5f, 0.5f, 0.5f))
                },
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
            }
        };
    }
}
