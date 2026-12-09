// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using Xunit;

namespace Stride.Assets.Tests
{
    /// <summary>
    /// The 4.5.11 project upgrade: the textures, samplers and buffers of a <c>cbuffer</c> block, an error since 4.5.11 (SDSL0316),
    /// are declared in an <c>rgroup</c> of the same name, which gives them the resource group they had in Stride 4.3.
    /// </summary>
    public class TestResourcesInCBuffersUpgrade
    {
        // A block of resources only becomes the rgroup, comments and attributes kept
        [Fact]
        public void BlockOfResourcesBecomesAnRGroup()
        {
            var text = "shader Blur\r\n{\r\n    cbuffer PerDraw\r\n    {\r\n        // The kernel\r\n        stage Buffer<float4> KernelBuffer;\r\n    }\r\n};\r\n";

            var upgraded = StridePackageUpgrader.UpgradeResourcesInCBuffers(text, out var count);

            Assert.Equal("shader Blur\r\n{\r\n    rgroup PerDraw\r\n    {\r\n        // The kernel\r\n        stage Buffer<float4> KernelBuffer;\r\n    }\r\n};\r\n", upgraded);
            Assert.Equal(1, count);
        }

        // The resources leave the block with their line, in their order, for an rgroup of the same name and logical group after it
        [Fact]
        public void ResourcesOfAMixedBlockMoveToAnRGroupAfterIt()
        {
            var text = """
                shader Curve
                {
                    cbuffer PerDraw.Curve
                    {
                        stage float Scale;
                        [Link("Curve.Points")] stage StructuredBuffer<float4> Points;
                        stage Texture2D Ramp;
                        stage float Bias;
                    };

                    float Read() { return Scale + Bias; }
                };
                """;

            var upgraded = StridePackageUpgrader.UpgradeResourcesInCBuffers(text, out var count);

            Assert.Equal("""
                shader Curve
                {
                    cbuffer PerDraw.Curve
                    {
                        stage float Scale;
                        stage float Bias;
                    };
                    rgroup PerDraw.Curve
                    {
                        [Link("Curve.Points")] stage StructuredBuffer<float4> Points;
                        stage Texture2D Ramp;
                    }

                    float Read() { return Scale + Bias; }
                };
                """, upgraded);
            Assert.Equal(2, count);
        }

        [Theory]
        [InlineData("shader Values { cbuffer PerDraw { float Scale; float4 Color; } };")]
        [InlineData("shader Grouped { rgroup PerDraw { Texture2D Ramp; } };")]
        [InlineData("shader Broken { cbuffer PerDraw { Texture2D Ramp; }")]
        public void FileWithoutResourcesInACBufferIsLeftAlone(string text)
        {
            Assert.Null(StridePackageUpgrader.UpgradeResourcesInCBuffers(text, out var count));
            Assert.Equal(0, count);
        }
    }
}
