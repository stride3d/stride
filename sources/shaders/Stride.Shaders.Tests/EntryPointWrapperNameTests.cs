// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using System.Text;
using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;
using SpirvOp = Stride.Shaders.Spirv.Specification.Op;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// The debug name of the entry point wrapper comes from the root mixin, also when compositions come before it in the module.
/// </summary>
public class EntryPointWrapperNameTests
{
    [Fact]
    public void WrapperIsNamedAfterTheRootInAMixWithNestedCompositions()
    {
        var mixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/RenderTests"));
        mixer.ShaderLoader.LoadExternalBuffer("CompositionArrayNested", [], out _, out _, out _);
        var log = new LoggerResult();
        Assert.True(mixer.MergeSDSL(new ShaderMixinGeneratorSource("CompositionArrayNested"), new ShaderMixer.Options(true), log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        var (names, entryPoints) = ReadNames(bytecode.ToArray());

        var (function, entryPointName) = Assert.Single(entryPoints);
        Assert.Equal("PSMain_Wrapper", entryPointName);
        Assert.Equal("CompositionTest.PSMain_Wrapper", names[function]);
        // The functions of the compositions keep their composition path
        Assert.Contains("Comps[0].CompositionShader1.Compute", names.Values);
        Assert.Contains("Comps2[0].Comps[0].CompositionShader2.Compute", names.Values);
    }

    private static (Dictionary<uint, string> Names, List<(uint Function, string Name)> EntryPoints) ReadNames(byte[] bytecode)
    {
        var words = MemoryMarshal.Cast<byte, uint>(bytecode);
        var names = new Dictionary<uint, string>();
        var entryPoints = new List<(uint, string)>();
        for (var w = 5; w < words.Length; w += (int)(words[w] >> 16))
        {
            var count = (int)(words[w] >> 16);
            switch ((SpirvOp)(words[w] & 0xFFFF))
            {
                case SpirvOp.OpName:
                    names[words[w + 1]] = ReadString(words.Slice(w + 2, count - 2));
                    break;
                case SpirvOp.OpEntryPoint:
                    entryPoints.Add((words[w + 2], ReadString(words.Slice(w + 3, count - 3))));
                    break;
            }
        }
        return (names, entryPoints);
    }

    private static string ReadString(ReadOnlySpan<uint> words)
    {
        var bytes = MemoryMarshal.AsBytes(words);
        return Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
    }
}
