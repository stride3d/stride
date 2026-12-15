// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Stride.Core.Diagnostics;
using Stride.Graphics;
using Stride.Shaders.Compilers;
using Backend = Silk.NET.SPIRV.Cross.Backend;

namespace Stride.Shaders.Parsers.Tests.Corpus;

/// <summary>
/// Translates every corpus permutation compiled for Vulkan to Metal (MSL) with SPIRV-Cross, stage by stage, as MoltenVK does on
/// macOS and iOS. A permutation that doesn't compile is left to <see cref="ShaderCorpusTests"/>.
/// </summary>
/// <remarks>
/// Explicit: it takes every core for minutes, which starves the test projects that run next to it. CI runs it in the
/// Shader corpus (Direct3D11) job of test-shader-corpus.yml.
/// </remarks>
public class ShaderCorpusMslTests
{
    [Fact(Explicit = true)]
    public void VulkanPermutationsTranslateToMsl()
    {
        SpirvCrossSupport.SkipUnlessAvailable();

        var items = ShaderCorpus.LoadItems();
        var loader = ShaderCorpus.CreateLoader();
        var failures = new ConcurrentBag<string>();
        var mixed = 0;
        var stopwatch = Stopwatch.StartNew();
        Parallel.ForEach(items, item =>
        {
            if (!ShaderCorpus.Mix(item, GraphicsPlatform.Vulkan, loader, new LoggerResult(), collectExplanation: false, out var bytecode, out _, out _))
                return;
            var translator = new SpirvTranslator(MemoryMarshal.Cast<byte, uint>(bytecode).ToArray().AsMemory());
            foreach (var entryPoint in translator.GetEntryPoints(Backend.Msl))
            {
                try
                {
                    translator.Translate(Backend.Msl, entryPoint);
                }
                catch (Exception e)
                {
                    failures.Add($"{item.Id} {entryPoint.ExecutionModel}: {e.Message}");
                }
            }
            Interlocked.Increment(ref mixed);
        });

        Console.WriteLine($"{mixed} of {items.Count} permutations compiled for Vulkan and translated to MSL in {stopwatch.Elapsed.TotalSeconds:F1} s");
        Assert.NotEqual(0, mixed);
        Assert.True(failures.IsEmpty, $"{failures.Count} stages don't translate to MSL:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Order(StringComparer.Ordinal))}");
    }
}
