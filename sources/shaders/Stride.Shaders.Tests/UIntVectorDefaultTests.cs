// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// The default value of a uint vector in the reflection has the type of its key, an IntN of the same bits (Effect.UpdateValueBindingKey).
/// </summary>
public class UIntVectorDefaultTests
{
    [Fact]
    public void UIntVectorDefaultValueIsAnIntVector()
    {
        var members = Compile("""
            shader UIntVectorDefault
            {
                stream float4 ColorTarget : SV_Target0;
                uint2 Cell = uint2(1, 4294967295);
                uint3 Size = uint3(2, 3, 4);
                uint4 Mask = uint4(5, 6, 7, 8);
                void PSMain() { streams.ColorTarget = Cell.x + Size.x + Mask.x; }
            };
            """);

        Assert.Equal(new Int2(1, -1), members.Single(x => x.RawName == "Cell").DefaultValue);
        Assert.Equal(new Int3(2, 3, 4), members.Single(x => x.RawName == "Size").DefaultValue);
        Assert.Equal(new Int4(5, 6, 7, 8), members.Single(x => x.RawName == "Mask").DefaultValue);
    }

    private static EffectValueDescription[] Compile(string code)
    {
        var log = new LoggerResult();
        Assert.True(new ShaderMixer(new ShaderLoader()).MergeSDSL(new ShaderClassString("UIntVectorDefault", code), new ShaderMixer.Options(true), log, out _, out var reflection, out _, out _), log.ToText());
        Assert.False(log.HasErrors, log.ToText());
        return [.. reflection!.ConstantBuffers.SelectMany(x => x.Members)];
    }
}
