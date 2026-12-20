
using CommunityToolkit.HighPerformance;
using CommunityToolkit.HighPerformance.Buffers;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using System.Buffers.Binary;
using Stride.Shaders.Compiler;
using Stride.Shaders.Compilers;
using Stride.Shaders.Compilers.Direct3D;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Parsing.SDSL;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Tools;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Core.Storage;
using Stride.Graphics;
using Stride.Rendering;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

public enum RendererBackend
{
    Direct3D11,
    Direct3D12,
    Vulkan,
}

[Collection("D3D11")]
public partial class RenderingTests
{
    static int width = 1;
    static int height = 1;

    /// <summary>
    /// Backends the tests run on, on the current platform. D3D11 goes through SPIRV-Cross HLSL + FXC;
    /// D3D12 through spirv_to_dxil (DxilCompiler); Vulkan consumes the mixer's SPIR-V directly
    /// (skipped at run time if no Vulkan 1.2+ device).
    /// </summary>
    public static RendererBackend[] SupportedBackends { get; } = OperatingSystem.IsWindows()
        ? [RendererBackend.Direct3D11, RendererBackend.Direct3D12, RendererBackend.Vulkan]
        : [RendererBackend.Vulkan];

    private static ShaderMixer.Options GetMixerOptions(RendererBackend backend) => EffectCompiler.GetMixerOptions(backend switch
    {
        RendererBackend.Direct3D11 => GraphicsPlatform.Direct3D11,
        RendererBackend.Direct3D12 => GraphicsPlatform.Direct3D12,
        RendererBackend.Vulkan => GraphicsPlatform.Vulkan,
        _ => throw new NotSupportedException(),
    });

    private static void SkipUnlessBackendAvailable(RendererBackend backend)
    {
        if (backend == RendererBackend.Vulkan && !VulkanFrameRenderer.CheckAvailable())
            Assert.Skip("No Vulkan 1.2+ device available");
    }

    // Passthrough vertex shader for pixel-shader-only tests on Vulkan
    private static readonly Lazy<byte[]> quadVsSpirv = new(() =>
    {
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/Common"));
        shaderMixer.ShaderLoader.LoadExternalBuffer("QuadVS", [], out _, out _, out _);
        var log = new Stride.Core.Diagnostics.LoggerResult();
        if (!shaderMixer.MergeSDSL(new ShaderClassSource("QuadVS"), GetMixerOptions(RendererBackend.Vulkan), log, out var bytecode, out _, out _, out _))
            throw new InvalidOperationException(string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));
        return bytecode.ToArray();
    });

    [Theory]
    [MemberData(nameof(GetComputeTestFiles))]
    public void ComputeTest1(string shaderName, RendererBackend backend)
    {
        SkipUnlessBackendAvailable(backend);

        // Compiler shader
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/ComputeTests"));
        var shaderSource = ShaderMixinManager.Contains(shaderName)
            ? new ShaderMixinGeneratorSource(shaderName)
            : (ShaderSource)new ShaderClassSource(shaderName);

        // Force file to be parsed and all its shaders registered
        // (since there are multiple shader/effects in a simple file, simply using the effect would not go through normal load and it wouldn't know about the shaders in the file)
        shaderMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);

        var log = new Stride.Core.Diagnostics.LoggerResult();
        shaderMixer.MergeSDSL(shaderSource, GetMixerOptions(backend), log, out var bytecode, out var effectReflection, out _, out var mixerEntryPoints);

        var outputName = backend == RendererBackend.Direct3D11 ? shaderName : $"{shaderName}.{backend}";
        File.WriteAllBytes($"{outputName}.spv", bytecode);
        File.WriteAllText($"{outputName}.spvdis", Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name | DisassemblerFlags.Id | DisassemblerFlags.InstructionIndex, true));

        // Validate SPIR-V
        // Validated the way the effect compiler validates it: against Vulkan's rules only when Vulkan is the target.
        var validationResult = Spv.ValidateFile($"{outputName}.spv", targetVulkan: backend == RendererBackend.Vulkan);
        Assert.True(validationResult.IsValid, validationResult.Output);

        // Execute test
        FrameRenderer renderer;
        if (backend == RendererBackend.Direct3D11)
        {
            // Convert to HLSL, legalizing first like the runtime path in EffectCompiler
            var legalized = SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode));
            var translator = new SpirvTranslator(legalized.AsMemory());
            var entryPoints = translator.GetEntryPoints();
            var codeCS = translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.GLCompute));

            Console.WriteLine(codeCS);

            renderer = new D3D11FrameRenderer((uint)width, (uint)height) { ComputeShaderSource = codeCS };
        }
        else if (backend == RendererBackend.Direct3D12)
        {
            var stages = mixerEntryPoints.Select(e => (e.Name, e.Stage)).ToList();
            var compiled = DxilCompiler.TryCompile(bytecode, stages, out var dxil, out var error);
            Assert.True(compiled, error);
            renderer = new D3D12FrameRenderer((uint)width, (uint)height, dxil);
        }
        else
        {
            renderer = new VulkanFrameRenderer((uint)width, (uint)height, bytecode.ToArray());
        }

        renderer.EffectReflection = effectReflection;

        var code = File.ReadAllLines($"./assets/SDSL/ComputeTests/{shaderName}.sdsl");
        foreach (var test in TestHeaderParser.ParseHeaders(code))
        {
            var parameters = TestHeaderParser.ParseParameters(test.Parameters);
            SetupTestParameters(renderer, parameters);

            renderer.SetupTest();
            renderer.Compute();
            CheckExpectedBuffers(renderer, parameters);

            // Present is useful for RenderDoc and other graphics capture programs
            renderer.PresentAndFinish();
        }
    }

    [Fact]
    public void DuplicateCBufferNameSurvivesMixerRename()
    {
        SpirvCrossSupport.SkipUnlessAvailable();

        // Regression: when two shader classes declare a cbuffer with the same
        // source-level name (e.g. PerDraw / Settings), MergeCBuffers groups
        // them by GetCBufferRealName but for count==1 (after one is optimized
        // out) it must rewrite the surviving variable's OpName back to the
        // unsuffixed original. Otherwise SPIRV-Cross emits e.g. `Settings_1`
        // which mismatches EffectReflection's `Settings` lookup at
        // ShaderCompiler.UpdateReflection.
        const string shaderName2 = "CSCBufferRename";
        var shaderMixer2 = new ShaderMixer(new ShaderLoader("./assets/SDSL/ComputeTests"));
        shaderMixer2.ShaderLoader.LoadExternalBuffer(shaderName2, [], out _, out _, out _);

        var log2 = new Stride.Core.Diagnostics.LoggerResult();
        Assert.True(shaderMixer2.MergeSDSL(new ShaderClassSource(shaderName2), new ShaderMixer.Options(true), log2, out var bytecode2, out _, out _, out _),
            string.Join(Environment.NewLine, log2.Messages.Select(m => m.Text)));

        File.WriteAllBytes($"{shaderName2}.spv", bytecode2);
        File.WriteAllText($"{shaderName2}.spvdis", Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode2), DisassemblerFlags.Name | DisassemblerFlags.Id | DisassemblerFlags.InstructionIndex, true));
        var translator2 = new SpirvTranslator(bytecode2.ToArray().AsMemory().Cast<byte, uint>());
        var entryPoint2 = translator2.GetEntryPoints().First(x => x.ExecutionModel == ExecutionModel.GLCompute);
        var hlsl2 = translator2.Translate(Backend.Hlsl, entryPoint2);
        File.WriteAllText($"{shaderName2}.hlsl", hlsl2);

        Assert.Contains("cbuffer Settings ", hlsl2);
        Assert.DoesNotContain("cbuffer Settings_", hlsl2);
    }

    [Fact]
    public void UnsizedConstArrayInfersSizeForIndexing()
    {
        // Regression: `static const uint info[] = {...};` was kept as ArrayType
        // with Size=-1 even after the initializer fixed the count, so indexing
        // `info[i]` allocated a Function temp typed as OpTypeRuntimeArray and
        // then OpStored the OpSpecConstantComposite of OpTypeArray<7> into it —
        // SPIR-V validation rejects the type mismatch.
        const string shaderName3 = "CSConstArrayInfer";
        var shaderMixer3 = new ShaderMixer(new ShaderLoader("./assets/SDSL/ComputeTests"));
        shaderMixer3.ShaderLoader.LoadExternalBuffer(shaderName3, [], out _, out _, out _);

        var log3 = new Stride.Core.Diagnostics.LoggerResult();
        Assert.True(shaderMixer3.MergeSDSL(new ShaderClassSource(shaderName3), new ShaderMixer.Options(true), log3, out var bytecode3, out _, out _, out _),
            string.Join(Environment.NewLine, log3.Messages.Select(m => m.Text)));

        File.WriteAllBytes($"{shaderName3}.spv", bytecode3);
        var validation = Spv.ValidateFile($"{shaderName3}.spv");
        Assert.True(validation.IsValid, validation.Output);
    }

    [Fact]
    public void ConditionalWriteInGeometryShaderKeepsItsInput()
    {
        // StreamOutTest1 only counts primitives, so this reads the interface
        const string shaderName = "StreamGSConditionalWrite";
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/StreamOutTests"));
        shaderMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);

        var log = new Stride.Core.Diagnostics.LoggerResult();
        Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource(shaderName), new ShaderMixer.Options(true), log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        var code = Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name, true);
        Assert.Contains("in_GS_X", code);
        Assert.Contains("out_VS_X", code);
    }

    [Fact]
    public void HelperParameterSemanticIsNotInOutput()
    {
        // Regression: a semantic on a parameter of a function that is not an entry point was left in the output as a member
        // decoration of the function. That is invalid SPIR-V that the SPIRV-Tools validator doesn't report (it checks the target
        // of OpMemberDecorate, not of OpMemberDecorateString), and spirv-opt crashed the process on it once the function was
        // inlined and removed (LegalizeForHlsl, the Direct3D 11 path).
        const string shaderName = "HelperParameterSemantic";
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/RenderTests"));
        shaderMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);

        var log = new Stride.Core.Diagnostics.LoggerResult();
        Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource(shaderName), new ShaderMixer.Options(true), log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        // Every member decoration targets a struct type
        var words = MemoryMarshal.Cast<byte, uint>(bytecode).ToArray();
        var structTypes = new HashSet<uint>();
        var memberDecorationTargets = new List<uint>();
        for (var w = 5; w < words.Length; w += (int)(words[w] >> 16))
        {
            var op = (Stride.Shaders.Spirv.Specification.Op)(words[w] & 0xFFFF);
            if (op == Stride.Shaders.Spirv.Specification.Op.OpTypeStruct)
                structTypes.Add(words[w + 1]);
            else if (op is Stride.Shaders.Spirv.Specification.Op.OpMemberDecorate or Stride.Shaders.Spirv.Specification.Op.OpMemberDecorateString)
                memberDecorationTargets.Add(words[w + 1]);
        }
        Assert.All(memberDecorationTargets, target => Assert.Contains(target, structTypes));

        // Legalization inlines the helper and removes it
        SpirvTools.LegalizeForHlsl(words);
    }

    [Fact]
    public void StructuredBufferEmitsStructuredBufferHlsl()
    {
        SpirvCrossSupport.SkipUnlessAvailable();

        // Regression: StructuredBuffer<T>/RWStructuredBuffer<T> must reach HLSL as the
        // matching types, not RWByteAddressBuffer. Requires NonWritable + UserTypeGOOGLE
        // decorations to survive ShaderMixer / type-duplicate elimination.
        const string shaderName = "CSStructuredBuffer";
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/ComputeTests"));
        shaderMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);

        var log = new Stride.Core.Diagnostics.LoggerResult();
        Assert.True(shaderMixer.MergeSDSL(new ShaderClassSource(shaderName), new ShaderMixer.Options(true), log, out var bytecode, out _, out _, out _),
            string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)));

        File.WriteAllBytes($"{shaderName}.spv", bytecode);
        File.WriteAllText($"{shaderName}.spvdis", Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name | DisassemblerFlags.Id | DisassemblerFlags.InstructionIndex, true));

        var translator = new SpirvTranslator(bytecode.ToArray().AsMemory().Cast<byte, uint>());
        var entryPoint = translator.GetEntryPoints().First(x => x.ExecutionModel == ExecutionModel.GLCompute);
        var hlsl = translator.Translate(Backend.Hlsl, entryPoint);
        File.WriteAllText($"{shaderName}.hlsl", hlsl);

        Assert.Contains("StructuredBuffer<Entry>", hlsl);
        Assert.Contains("RWStructuredBuffer<Entry>", hlsl);
        Assert.DoesNotContain("ByteAddressBuffer", hlsl);
    }

    [Theory]
    [MemberData(nameof(GetRenderTestFiles))]
    public void RenderTest1(string shaderName, RendererBackend backend)
    {
        SkipUnlessBackendAvailable(backend);

        var renderer = CreateRenderer(shaderName, backend);

        var code = File.ReadAllLines($"./assets/SDSL/RenderTests/{shaderName}.sdsl");
        foreach (var test in TestHeaderParser.ParseHeaders(code))
        {
            var parameters = TestHeaderParser.ParseParameters(test.Parameters);
            SetupTestParameters(renderer, parameters);

            using var frameBuffer = MemoryOwner<byte>.Allocate(width * height * 4);
            renderer.SetupTest();
            renderer.RenderFrame(frameBuffer.Span);
            CheckExpectedBuffers(renderer, parameters);
            // Present is useful for RenderDoc and other graphics capture programs
            renderer.PresentAndFinish();
            // Check output color value against expected result
            var expectedColor = StringToRgba(parameters["ExpectedResult"]);
            var pixel = BinaryPrimitives.ReadUInt32BigEndian(frameBuffer.Span);

            Assert.Equal(expectedColor.ToString("X8"), pixel.ToString("X8"));
        }
    }

    // Compiles the shader of a file of RenderTests, validates its SPIR-V and creates the renderer of the backend for it
    private static FrameRenderer CreateRenderer(string shaderName, RendererBackend backend)
    {
        // Compiler shader
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/RenderTests", "./assets/Stride/SDSL"));
        var shaderSource = ShaderMixinManager.Contains(shaderName)
            ? new ShaderMixinGeneratorSource(shaderName)
            : (ShaderSource)new ShaderClassSource(shaderName);

        // Force file to be parsed and all its shaders registered
        // (since there are multiple shader/effects in a simple file, simply using the effect would not go through normal load and it wouldn't know about the shaders in the file)
        shaderMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);

        var log = new Stride.Core.Diagnostics.LoggerResult();
        shaderMixer.MergeSDSL(shaderSource, GetMixerOptions(backend), log, out var bytecode, out var effectReflection, out _, out var mixerEntryPoints);

        if (log.HasErrors)
            Assert.Fail(string.Join(Environment.NewLine, log.Messages.Where(m => m.Type == Stride.Core.Diagnostics.LogMessageType.Error).Select(m => m.Text)));

        var outputName = backend == RendererBackend.Direct3D11 ? shaderName : $"{shaderName}.{backend}";
        File.WriteAllBytes($"{outputName}.spv", bytecode);
        File.WriteAllText($"{outputName}.spvdis", Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name | DisassemblerFlags.Id | DisassemblerFlags.InstructionIndex, true));

        // Validate SPIR-V
        // Validated the way the effect compiler validates it: against Vulkan's rules only when Vulkan is the target.
        var validationResult = Spv.ValidateFile($"{outputName}.spv", targetVulkan: backend == RendererBackend.Vulkan);
        Assert.True(validationResult.IsValid, validationResult.Output);

        // Execute test
        FrameRenderer renderer;
        if (backend == RendererBackend.Direct3D11)
        {
            // Convert to HLSL
            var translator = new SpirvTranslator(bytecode.ToArray().AsMemory().Cast<byte, uint>());
            var entryPoints = translator.GetEntryPoints();
            var codePS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.Fragment)
                ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.Fragment))
                : null;
            var codeVS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.Vertex)
                ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.Vertex))
                : null;
            var codeGS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.Geometry)
                ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.Geometry))
                : null;

            if (codeVS != null)
                Console.WriteLine(codeVS);
            if (codeGS != null)
                Console.WriteLine(codeGS);
            if (codePS != null)
                Console.WriteLine(codePS);

            var d3d11Renderer = new D3D11FrameRenderer((uint)width, (uint)height);
            if (codeVS != null)
                d3d11Renderer.VertexShaderSource = codeVS;
            if (codeGS != null)
                d3d11Renderer.GeometryShaderSource = codeGS;
            if (codePS != null)
                d3d11Renderer.PixelShaderSource = codePS;
            renderer = d3d11Renderer;
        }
        else if (backend == RendererBackend.Direct3D12)
        {
            // spirv_to_dxil links the stages of an effect: a test without a vertex shader is merged with the passthrough one,
            // so the pixel shader reads varyings that the vertex shader writes
            if (!mixerEntryPoints.Any(e => e.Stage == ShaderStage.Vertex))
            {
                var quadMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/RenderTests", "./assets/SDSL/Common"));
                quadMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);
                var quadMixin = shaderSource is ShaderMixinGeneratorSource generatorSource
                    ? (ShaderMixinSource)ShaderMixinManager.Generate(generatorSource.Name, new())
                    : new ShaderMixinSource { Mixins = { new ShaderClassSource(shaderName) } };
                quadMixin.Mixins.Insert(0, new ShaderClassSource("QuadVS"));
                var quadLog = new Stride.Core.Diagnostics.LoggerResult();
                var merged = quadMixer.MergeSDSL(quadMixin, GetMixerOptions(backend), quadLog, out bytecode, out effectReflection, out _, out mixerEntryPoints);
                Assert.True(merged && !quadLog.HasErrors, string.Join(Environment.NewLine, quadLog.Messages.Select(m => m.Text)));
            }
            var stages = mixerEntryPoints.Select(e => (e.Name, e.Stage)).ToList();
            var compiled = DxilCompiler.TryCompile(bytecode, stages, out var dxil, out var error);
            Assert.True(compiled, error);
            renderer = new D3D12FrameRenderer((uint)width, (uint)height, dxil);
        }
        else
        {
            renderer = new VulkanFrameRenderer((uint)width, (uint)height, bytecode.ToArray(), quadVsSpirv.Value);
        }
        renderer.EffectReflection = effectReflection;
        return renderer;
    }

    // A bool key of a ParameterCollection fills its whole 4-byte slot of the cbuffer: the other bytes start as 0xFF here
    [Theory]
    [MemberData(nameof(GetBackends))]
    public void CBufferBoolKeysFromParameterCollection(RendererBackend backend)
    {
        SkipUnlessBackendAvailable(backend);
        var renderer = CreateRenderer("CBufferBools", backend);

        var cbuffer = renderer.EffectReflection.ConstantBuffers.Single(x => x.Name == "Test");
        var single = new ValueParameterKey<bool>("CBufferBools.Single");
        var pair = new ValueParameterKey<Int2>("CBufferBools.Pair");
        var flags = new ValueParameterKey<bool>("CBufferBools.Flags", 4);
        for (int i = 0; i < cbuffer.Members.Length; i++)
        {
            cbuffer.Members[i].KeyInfo.Key = cbuffer.Members[i].RawName switch
            {
                "Single" => single,
                "Pair" => pair,
                "Flags" => flags,
                var name => throw new InvalidOperationException($"Unexpected member {name}"),
            };
        }
        var layout = new ParameterCollectionLayout();
        layout.ProcessConstantBuffer(cbuffer);
        var parameters = new ParameterCollection();
        parameters.UpdateLayout(layout);
        parameters.DataValues.AsSpan().Fill(0xFF);

        parameters.Set(single, true);
        parameters.Set(pair, new Int2(0, 1));
        parameters.Set(flags, new[] { false, false, true, true });
        Assert.True(parameters.Get(single));
        Assert.Equal(new[] { false, false, true, true }, parameters.GetValues(flags));

        renderer.CBufferContents["Test"] = parameters.DataValues;
        using var frameBuffer = MemoryOwner<byte>.Allocate(width * height * 4);
        renderer.SetupTest();
        renderer.RenderFrame(frameBuffer.Span);
        renderer.PresentAndFinish();
        Assert.Equal("FF00FFFF", BinaryPrimitives.ReadUInt32BigEndian(frameBuffer.Span).ToString("X8"));
    }

    public static IEnumerable<object[]> GetBackends() => SupportedBackends.Select(backend => new object[] { backend });

    [Theory]
    [MemberData(nameof(GetStreamOutTestFiles))]
    public void StreamOutTest1(string shaderName)
    {
        // D3D11-only until the Vulkan renderer implements VK_EXT_transform_feedback
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Stream-output tests require the Direct3D11 backend");

        // Compile shader
        var shaderMixer = new ShaderMixer(new ShaderLoader("./assets/SDSL/StreamOutTests"));
        var shaderSource = ShaderMixinManager.Contains(shaderName)
            ? new ShaderMixinGeneratorSource(shaderName)
            : (ShaderSource)new ShaderClassSource(shaderName);

        shaderMixer.ShaderLoader.LoadExternalBuffer(shaderName, [], out _, out _, out _);

        var log = new Stride.Core.Diagnostics.LoggerResult();
        shaderMixer.MergeSDSL(shaderSource, new ShaderMixer.Options(true), log, out var bytecode, out var effectReflection, out _, out _);

        File.WriteAllBytes($"{shaderName}.spv", bytecode);
        File.WriteAllText($"{shaderName}.spvdis", Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name | DisassemblerFlags.Id | DisassemblerFlags.InstructionIndex, true));

        // Validate SPIR-V
        var validationResult = Spv.ValidateFile($"{shaderName}.spv");
        Assert.True(validationResult.IsValid, validationResult.Output);

        // Convert to HLSL, legalizing first like the runtime path in EffectCompiler
        var translator = new SpirvTranslator(SpirvTools.LegalizeForHlsl(MemoryMarshal.Cast<byte, uint>(bytecode)).AsMemory());
        var entryPoints = translator.GetEntryPoints();
        var codeVS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.Vertex)
            ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.Vertex))
            : null;
        var codeHS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.TessellationControl)
            ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.TessellationControl))
            : null;
        var codeDS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.TessellationEvaluation)
            ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.TessellationEvaluation))
            : null;
        var codeGS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.Geometry)
            ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.Geometry))
            : null;
        var codePS = entryPoints.Any(x => x.ExecutionModel == ExecutionModel.Fragment)
            ? translator.Translate(Backend.Hlsl, entryPoints.First(x => x.ExecutionModel == ExecutionModel.Fragment))
            : null;

        if (codeVS != null)
            Console.WriteLine(codeVS);
        if (codeHS != null)
            Console.WriteLine(codeHS);
        if (codeDS != null)
            Console.WriteLine(codeDS);
        if (codeGS != null)
            Console.WriteLine(codeGS);
        if (codePS != null)
            Console.WriteLine(codePS);

        // Execute test
        var renderer = new D3D11FrameRenderer((uint)width, (uint)height);

        if (codeVS != null)
            renderer.VertexShaderSource = codeVS;
        if (codeHS != null)
            renderer.HullShaderSource = codeHS;
        if (codeDS != null)
            renderer.DomainShaderSource = codeDS;
        if (codeGS != null)
            renderer.GeometryShaderSource = codeGS;
        if (codePS != null)
            renderer.PixelShaderSource = codePS;
        renderer.EffectReflection = effectReflection;

        var code = File.ReadAllLines($"./assets/SDSL/StreamOutTests/{shaderName}.sdsl");
        foreach (var test in TestHeaderParser.ParseHeaders(code))
        {
            var parameters = TestHeaderParser.ParseParameters(test.Parameters);
            SetupTestParameters(renderer, parameters);

            renderer.SetupTest();
            renderer.RenderFrameWithStreamOutput(out var soData, out var soVertexCount);
            renderer.PresentAndFinish();

            Console.WriteLine($"SO: {soVertexCount} primitives, {soData.Length} bytes");

            if (parameters.TryGetValue("ExpectedPrimitiveCount", out var expectedPrimCountStr))
            {
                var expectedPrimCount = int.Parse(expectedPrimCountStr);
                Assert.Equal(expectedPrimCount, soVertexCount);
            }
            else
            {
                Assert.True(soVertexCount > 0, "Stream output produced no primitives");
            }
        }
    }

    private static void SetupTestParameters(FrameRenderer renderer, Dictionary<string, string> parameters)
    {
        // Setup parameters
        renderer.Parameters.Clear();
        foreach (var param in parameters)
            renderer.Parameters.Add(param.Key, param.Value);
    }

    /// <summary>
    /// Checks the buffers of "structuredbuffer.X" parameters after the draw or dispatch: "expected.X" gives the first
    /// 32-bit words of buffer X as integers, "expectedfloat.X" as floats.
    /// </summary>
    private static void CheckExpectedBuffers(FrameRenderer renderer, Dictionary<string, string> parameters)
    {
        foreach (var (key, value) in parameters)
        {
            var dotIndex = key.IndexOf('.');
            var kind = dotIndex == -1 ? null : key[..dotIndex];
            if (kind is not ("expected" or "expectedfloat"))
                continue;

            var resourceName = key[(dotIndex + 1)..];
            var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var data = renderer.ReadBuffer(resourceName);
            if (kind == "expected")
            {
                var expected = words.Select(x => unchecked((int)long.Parse(x, CultureInfo.InvariantCulture))).ToArray();
                var actual = MemoryMarshal.Cast<byte, int>(data)[..expected.Length].ToArray();
                Assert.Equal($"{resourceName}: {string.Join(" ", expected)}", $"{resourceName}: {string.Join(" ", actual)}");
            }
            else
            {
                var expected = words.Select(x => float.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
                var actual = MemoryMarshal.Cast<byte, float>(data)[..expected.Length].ToArray();
                if (!expected.Zip(actual).All(x => MathF.Abs(x.First - x.Second) <= 1e-5f))
                    Assert.Fail($"{resourceName}: expected {string.Join(" ", expected.Select(x => x.ToString(CultureInfo.InvariantCulture)))}, got {string.Join(" ", actual.Select(x => x.ToString(CultureInfo.InvariantCulture)))}");
            }
        }
    }

    public static IEnumerable<object[]> GetRenderTestFiles()
    {
        foreach (var filename in Directory.EnumerateFiles("./assets/SDSL/RenderTests"))
        {
            // Parse header
            var shadername = Path.GetFileNameWithoutExtension(filename);
            foreach (var backend in SupportedBackends)
                yield return [shadername, backend];
        }
    }

    public static IEnumerable<object[]> GetStreamOutTestFiles()
    {
        foreach (var filename in Directory.EnumerateFiles("./assets/SDSL/StreamOutTests"))
        {
            var shadername = Path.GetFileNameWithoutExtension(filename);
            yield return [shadername];
        }
    }

    public static IEnumerable<object[]> GetComputeTestFiles()
    {
        foreach (var filename in Directory.EnumerateFiles("./assets/SDSL/ComputeTests"))
        {
            // Parse header
            var shadername = Path.GetFileNameWithoutExtension(filename);
            foreach (var backend in SupportedBackends)
                yield return [shadername, backend];
        }
    }

    public static uint StringToRgba(string? stringColor)
    {
        var intValue = 0xFF000000;
        if (stringColor?.StartsWith('#') == true)
        {
            if (stringColor.Length == "#00000000".Length)
                uint.TryParse(stringColor.AsSpan(1, 8), NumberStyles.HexNumber, null, out intValue);
        }
        return intValue;
    }
}
