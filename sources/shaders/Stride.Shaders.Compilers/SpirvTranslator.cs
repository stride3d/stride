using Silk.NET.Core.Native;
using Silk.NET.SPIRV;
using Silk.NET.SPIRV.Cross;
using Stride.Core;
using Stride.Core.Diagnostics;
using System.Linq.Expressions;
using System.Runtime.InteropServices;
using System.Text;

namespace Stride.Shaders.Compilers;

using Compiler = Silk.NET.SPIRV.Cross.Compiler;
using Result = Silk.NET.SPIRV.Cross.Result;

public unsafe partial record struct SpirvTranslator(ReadOnlyMemory<uint> Words)
{
    static readonly Cross cross;
    static readonly Logger Log = GlobalLogger.GetLogger("SpirvTranslator");
    static readonly PfnErrorCallback LogError = new((void* userData, byte* errorData) =>
    {
        var error = Marshal.PtrToStringAnsi((IntPtr)errorData);
        if (error != null)
            Log.Error(error);
    });

    static SpirvTranslator()
    {
        NativeLibraryHelper.PreloadLibrary("spirv-cross", typeof(SpirvTranslator));
        cross = Cross.GetApi();
    }

    public List<(string RealName, string TranslatedName, ExecutionModel ExecutionModel)> GetEntryPoints(Backend backend = Backend.Hlsl)
    {
        Context* context = null;
        ParsedIr* ir = null;
        Compiler* compiler = null;
        if (cross.ContextCreate(&context) != Result.Success)
            throw new Exception($"{cross.ContextCreate(&context)} : Could not create spirv context");
        fixed (uint* w = Words.Span)
            if (cross.ContextParseSpirv(context, w, (nuint)Words.Length, &ir) != Result.Success)
                throw new Exception($"{cross.ContextParseSpirv(context, w, (nuint)Words.Length, &ir)} : Could not parse spirv");

        cross.ContextSetErrorCallback(context, LogError, null);

        if (cross.ContextCreateCompiler(context, backend, ir, CaptureMode.Copy, &compiler) != Result.Success)
            throw new Exception($"{cross.ContextCreateCompiler(context, backend, ir, CaptureMode.Copy, &compiler)} : could not create compiler");

        var result = new List<(string RealName, string TranslatedName, ExecutionModel ExecutionModel)>();
        EntryPoint* entry_points = null;
        nuint num_entry_points = 0;
        cross.CompilerGetEntryPoints(compiler, &entry_points, &num_entry_points);
        for (int i = 0; i < (int)num_entry_points; ++i)
        {
            var entryPointModel = entry_points[i].ExecutionModel;
            var entryPointName = Marshal.PtrToStringAnsi((IntPtr)entry_points[i].Name)!;
            result.Add((entryPointName, "main", entryPointModel));
        }

        cross.ContextReleaseAllocations(context);
        cross.ContextDestroy(context);

        return result;
    }

    public readonly string Translate(Backend backend = Backend.Hlsl, (string RealName, string TranslatedName, ExecutionModel ExecutionModel)? entryPoint = null)
    {
        string? translatedCode = null;
        Context* context = null;
        ParsedIr* ir = null;
        Compiler* compiler = null;
        Resources* resources = null;
        byte* translated = null;
        var words = AddIterationCounters(Words);
        if (cross.ContextCreate(&context) != Result.Success)
            throw new Exception($"{cross.ContextCreate(&context)} : Could not create spirv context");
        fixed (uint* w = words.Span)
            if (cross.ContextParseSpirv(context, w, (nuint)words.Length, &ir) != Result.Success)
                throw new Exception($"{cross.ContextParseSpirv(context, w, (nuint)words.Length, &ir)} : Could not parse spirv");

        cross.ContextSetErrorCallback(context, LogError, null);

        if (cross.ContextCreateCompiler(context, backend, ir, CaptureMode.Copy, &compiler) != Result.Success)
            throw new Exception($"{cross.ContextCreateCompiler(context, backend, ir, CaptureMode.Copy, &compiler)} : could not create compiler");

        if (entryPoint != null)
        {
            if (cross.CompilerSetEntryPoint(compiler, entryPoint.Value.RealName, entryPoint.Value.ExecutionModel) != Result.Success)
                throw new Exception($"{cross.CompilerSetEntryPoint(compiler, entryPoint.Value.RealName, entryPoint.Value.ExecutionModel)} : could not set entry point");
        }

        if (cross.CompilerCreateShaderResources(compiler, &resources) != Result.Success)
            throw new Exception($"{cross.CompilerCreateShaderResources(compiler, &resources)} : could not create shader resources");

        {
            CompilerOptions* compilerOptions = null;
            cross.CompilerCreateCompilerOptions(compiler, ref compilerOptions);
            // Don't emit #line directives — they reference original .sdsl files which confuse
            // RenderDoc's shader viewer when displaying the cross-compiled HLSL/GLSL.
            // OpLine in the SPIR-V is preserved for Vulkan/RenderDoc callstacks.
            cross.CompilerOptionsSetBool(compilerOptions, CompilerOption.EmitLineDirectives, 0);
            if (backend == Backend.Hlsl)
            {
                cross.CompilerOptionsSetUint(compilerOptions, CompilerOption.HlslShaderModel, 50);
                cross.CompilerOptionsSetBool(compilerOptions, CompilerOption.HlslPreserveStructuredBuffers, 1);
                // HLSL fixes the control points per input patch in the hull shader (InputPatch<T, N>), and it has
                // to match the patch list of the draw. SPIR-V doesn't carry it, so SPIRV-Cross defaults to the
                // output control points (OutputVertices).
                if (cross.CompilerGetExecutionModel(compiler) == ExecutionModel.TessellationControl)
                {
                    var inputPatchSize = GetInputPatchSize(compiler, resources);
                    cross.ContextSetErrorCallback(context, default, null);
                    var result = cross.CompilerOptionsSetUint(compilerOptions, HlslTessInputControlPoints, inputPatchSize);
                    cross.ContextSetErrorCallback(context, LogError, null);
                    if (result != Result.Success)
                    {
                        var error = cross.ContextGetLastErrorStringS(context);
                        if (result != Result.ErrorInvalidArgument || error != "Unknown option.")
                            Log.Error(error);
                    }
                }
            }
            cross.CompilerInstallCompilerOptions(compiler, compilerOptions);
        }

        // HLSL: remove type_ prefix from cbuffer (they get names from struct instead of cbuffer variable itself)
        if (backend == Backend.Hlsl)
        {

            ReflectedResource* resourcesList;
            nuint resourcesCount;
            cross.ResourcesGetResourceListForType(resources, ResourceType.UniformBuffer, &resourcesList, &resourcesCount);
            for (uint i = 0; i < resourcesCount; ++i)
            {
                var resource = resourcesList[i];
                var cbufferName = Marshal.PtrToStringAnsi((IntPtr)resource.Name)!;
                if (cbufferName.StartsWith("type."))
                {
                    cbufferName = cbufferName.Substring("type.".Length);
                    cross.CompilerSetName(compiler, resource.BaseTypeId, cbufferName);
                }
            }

            // Inputs: Apply UserSemantic (instead of TEXCOORD)
            // This is a workaround until SPIRV-Cross supports UserSemantic
            cross.ResourcesGetResourceListForType(resources, ResourceType.StageInput, &resourcesList, &resourcesCount);
            var vertexInputRemap = stackalloc HlslVertexAttributeRemap[(int)resourcesCount];
            var vertexInputRemapCount = 0;
            for (uint i = 0; i < resourcesCount; ++i)
            {
                if (cross.CompilerHasDecoration(compiler, resourcesList[i].Id, Decoration.Location) != 0
                    && cross.CompilerHasDecoration(compiler, resourcesList[i].Id, Decoration.UserSemantic) != 0)
                {
                    vertexInputRemap[vertexInputRemapCount].Location = cross.CompilerGetDecoration(compiler, resourcesList[i].Id, Decoration.Location);
                    vertexInputRemap[vertexInputRemapCount].Semantic = cross.CompilerGetDecorationString(compiler, resourcesList[i].Id, Decoration.UserSemantic);
                    vertexInputRemapCount++;
                }
            }
            cross.CompilerHlslAddVertexAttributeRemap(compiler, vertexInputRemap, (nuint)vertexInputRemapCount);

            cross.CompilerHlslSetResourceBindingFlags(compiler, 0);
        }

        if (backend == Backend.Glsl)
        {
            if (cross.CompilerBuildCombinedImageSamplers(compiler) != Result.Success)
                throw new Exception($"{cross.CompilerBuildCombinedImageSamplers(compiler)} : Could not enable combined image samplers");

            nuint numSamplers = 0;
            CombinedImageSampler* combinedImageSamplers = null;
            if (cross.CompilerGetCombinedImageSamplers(compiler, &combinedImageSamplers, ref numSamplers) != Result.Success)
                throw new Exception($"{cross.CompilerGetCombinedImageSamplers(compiler, &combinedImageSamplers, ref numSamplers)}");

            for (uint i = 0; i < numSamplers; ++i)
            {
                var textureName = cross.CompilerGetNameS(compiler, combinedImageSamplers[i].ImageId);
                var samplerName = cross.CompilerGetNameS(compiler, combinedImageSamplers[i].SamplerId);
                cross.CompilerSetName(compiler, combinedImageSamplers[i].CombinedId, $"SPIRV_Cross_Combined{textureName}{samplerName}");
            }
        }

        var compileResult = cross.CompilerCompile(compiler, &translated);
        if (compileResult != Result.Success)
            throw new Exception($"{compileResult} : could not compile code: {cross.ContextGetLastErrorStringS(context)}");

        translatedCode = SilkMarshal.PtrToString((nint)translated);
        cross.ContextReleaseAllocations(context);
        cross.ContextDestroy(context);
        return translatedCode ?? throw new Exception("Could not translate code");
    }

    // SPVC_COMPILER_OPTION_HLSL_TESS_INPUT_CONTROL_POINTS, which Silk.NET's CompilerOption doesn't have yet.
    const CompilerOption HlslTessInputControlPoints = (CompilerOption)(97 | 0x4000000);

    // The shader compiler sizes each stage input of a hull shader to the N of its InputPatch<T, N>
    // (InterfaceProcessor), so that size is read back from the outermost array dimension. 0 (the SPIRV-Cross
    // default) when there is no such input.
    static uint GetInputPatchSize(Compiler* compiler, Resources* resources)
    {
        ReflectedResource* inputs;
        nuint inputCount;
        cross.ResourcesGetResourceListForType(resources, ResourceType.StageInput, &inputs, &inputCount);
        for (nuint i = 0; i < inputCount; ++i)
        {
            var type = cross.CompilerGetTypeHandle(compiler, inputs[i].TypeId);
            var dimensions = cross.TypeGetNumArrayDimensions(type);
            if (dimensions > 0 && cross.TypeArrayDimensionIsLiteral(type, dimensions - 1) != 0)
                return cross.TypeGetArrayDimension(type, dimensions - 1);
        }
        return 0;
    }
}

