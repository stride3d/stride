// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;

namespace Stride.Shaders.Parsers.Tests;

public class SpirvLiteralTests
{
    // SPIR-V writes a 64-bit number with its low-order word first
    [Fact]
    public void ConstantOf64BitsHasItsLowWordFirst()
    {
        var data = new OpData(new OpConstant<double>(1, 2, 1.5).InstructionMemory);
        Assert.Equal([0, 0x3FF80000], data.Memory.Span[3..].ToArray());
        Assert.Equal(1.5, data.Get("value").ToLiteral<double>());

        data = new OpData(new OpConstant<long>(1, 2, -0x1_0000_0002L).InstructionMemory);
        Assert.Equal([-2, -2], data.Memory.Span[3..].ToArray());
        Assert.Equal(-0x1_0000_0002L, data.Get("value").ToLiteral<long>());

        data = new OpData(new OpConstant<ulong>(1, 2, 0x1_0000_0003UL).InstructionMemory);
        Assert.Equal([3, 1], data.Memory.Span[3..].ToArray());
        Assert.Equal(0x1_0000_0003UL, data.Get("value").ToLiteral<ulong>());
    }

    [Fact]
    public void ConstantOf32BitsHasOneWord()
    {
        var data = new OpData(new OpConstant<float>(1, 2, 1.5f).InstructionMemory);
        Assert.Equal([0x3FC00000], data.Memory.Span[3..].ToArray());
        Assert.Equal(1.5f, data.Get("value").ToLiteral<float>());
    }
}
