// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The 4.5.12 project upgrade: the types <c>sampler</c> and <c>Sampler</c>, an error since 4.5.12 (SDSL0319), become
    /// <c>SamplerState</c>, which Stride 4.3 read them as.
    /// </summary>
    public class TestSamplerTypesUpgrade
    {
        // The declarations of VL.VIOSOWarpBlend and VL.Fuse, and the other places of a type; names and comments are kept
        [Fact]
        public void SamplerTypesBecomeSamplerState()
        {
            var text = """
                shader WarpAndBlend
                {
                    Texture2D Texture;
                    // A Sampler member
                    Sampler samWarp;
                    stage sampler Linear;
                    stage SamplerState Sampler;

                    struct Pair { sampler First; float Weight; };

                    float4 Fetch(Texture2D t, Sampler s, float2 uv) { return t.Sample(s, uv); }

                    float4 Read(float2 uv)
                    {
                        sampler local = Linear;
                        return Fetch(Texture, local, uv) + Texture.Sample(Sampler, uv);
                    }
                };
                """;

            var upgraded = StridePackageUpgrader.UpgradeSamplerTypes(text, out var count);

            Assert.Equal("""
                shader WarpAndBlend
                {
                    Texture2D Texture;
                    // A Sampler member
                    SamplerState samWarp;
                    stage SamplerState Linear;
                    stage SamplerState Sampler;

                    struct Pair { SamplerState First; float Weight; };

                    float4 Fetch(Texture2D t, SamplerState s, float2 uv) { return t.Sample(s, uv); }

                    float4 Read(float2 uv)
                    {
                        SamplerState local = Linear;
                        return Fetch(Texture, local, uv) + Texture.Sample(Sampler, uv);
                    }
                };
                """, upgraded);
            Assert.Equal(5, count);
        }

        [Theory]
        [InlineData("shader Values { Texture2D Texture; SamplerState Sampler; };")]
        [InlineData("shader OwnStruct { struct Sampler { float Weight; }; Sampler Value; };")]
        [InlineData("shader Broken { Sampler Linear = ; };")]
        public void FileWithoutSamplerTypesIsLeftAlone(string text)
        {
            Assert.Null(StridePackageUpgrader.UpgradeSamplerTypes(text, out var count));
            Assert.Equal(0, count);
        }
    }
}
