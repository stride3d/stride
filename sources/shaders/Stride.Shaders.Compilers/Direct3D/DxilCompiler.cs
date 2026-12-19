// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_PLATFORM_DESKTOP
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Stride.Core.Storage;
using Stride.Shaders.Compiler.Direct3D;
using MesaShaderStage = Stride.Shaders.Compilers.Direct3D.ShaderStage;
using StrideShaderStage = Stride.Shaders.ShaderStage;

namespace Stride.Shaders.Compilers.Direct3D;

/// <summary>Compiles SPIR-V to DXIL with spirv_to_dxil, as the effect compiler does for Direct3D 12.</summary>
public static class DxilCompiler
{
    /// <summary>Compiles the stages of SPIR-V to DXIL in one linked call, and signs the DXIL.</summary>
    /// <returns>True on success; otherwise false, and <paramref name="error"/> holds what spirv_to_dxil logged.</returns>
    /// <remarks>One call for all stages lets spirv_to_dxil match the inputs of a stage to the outputs of the one before it when some varyings are unused. Windows only, like the Direct3D 12 path of the effect compiler.</remarks>
    public static unsafe bool TryCompile(ReadOnlySpan<byte> spirv, IReadOnlyList<(string EntryPoint, StrideShaderStage Stage)> stages,
        out ShaderBytecode[] bytecodes, out string error)
    {
        var runtimeConf = new RuntimeConf
        {
            // Mesa-injected CBVs for sysvals/push-constants. Both go in a high register space
            // so they can't collide with Stride's resources (which all live in space 0).
            runtime_data_cbv = { base_shader_register = 0, register_space = 31 },
            push_constant_cbv = { base_shader_register = 1, register_space = 31 },
            yzflip_mode = FlipMode.YZFlipNone,
            // SM 6.2 minimum so mesa can lower native 16-bit types (Float16/Int16) when a
            // shader uses `half`. Mesa only ramps individual shaders up to 6.2 on demand.
            shader_model_max = dxil_shader_model.SHADER_MODEL_6_2,
        };
        _spvLogSink?.Clear();
        var logger = new DXILSpirvLogger { log = &SpvLogCallback };

        // Entry point names, UTF-8 null-terminated
        var entryPointNameBuffers = new byte[stages.Count][];
        for (int i = 0; i < stages.Count; i++)
        {
            var name = stages[i].EntryPoint;
            var bytes = new byte[Encoding.UTF8.GetByteCount(name) + 1];
            Encoding.UTF8.GetBytes(name, bytes);
            entryPointNameBuffers[i] = bytes;
        }

        var stageInputs = stackalloc SpirvStageInput[stages.Count];
        var outputs = stackalloc DXILSpirvObject[stages.Count];

        bytecodes = new ShaderBytecode[stages.Count];
        error = string.Empty;

        fixed (byte* shaderData = spirv)
        {
            var nameHandles = new GCHandle[stages.Count];
            try
            {
                for (int i = 0; i < stages.Count; i++)
                {
                    nameHandles[i] = GCHandle.Alloc(entryPointNameBuffers[i], GCHandleType.Pinned);
                    stageInputs[i] = new SpirvStageInput
                    {
                        words = (uint*)shaderData,
                        word_count = spirv.Length / 4,
                        stage = stages[i].Stage switch
                        {
                            StrideShaderStage.Vertex => MesaShaderStage.DXIL_SPIRV_SHADER_VERTEX,
                            StrideShaderStage.Hull => MesaShaderStage.DXIL_SPIRV_SHADER_TESS_CTRL,
                            StrideShaderStage.Domain => MesaShaderStage.DXIL_SPIRV_SHADER_TESS_EVAL,
                            StrideShaderStage.Geometry => MesaShaderStage.DXIL_SPIRV_SHADER_GEOMETRY,
                            StrideShaderStage.Pixel => MesaShaderStage.DXIL_SPIRV_SHADER_FRAGMENT,
                            StrideShaderStage.Compute => MesaShaderStage.DXIL_SPIRV_SHADER_COMPUTE,
                            _ => throw new NotSupportedException($"Unsupported shader stage: {stages[i].Stage}"),
                        },
                        entry_point_name = (byte*)nameHandles[i].AddrOfPinnedObject(),
                    };
                }

                if (!Spv2DXIL.spirv_to_dxil_pipeline(stageInputs, stages.Count, ValidatorVersion.DXIL_VALIDATOR_1_4, ref runtimeConf, ref logger, outputs))
                {
                    bytecodes = [];
                    error = _spvLogSink is { Length: > 0 } sb ? sb.ToString().TrimEnd() : "(no diagnostics from spirv_to_dxil)";
                    return false;
                }

                for (int i = 0; i < stages.Count; i++)
                {
                    var dxil = outputs[i];
                    Span<byte> dxilSpan = new(dxil.buffer, (int)dxil.size);
                    fixed (byte* dxilSpanPtr = dxilSpan)
                        DxilHash.ComputeHashRetail(&dxilSpanPtr[20], (uint)(dxilSpan.Length - 20), &dxilSpanPtr[4]);
                    bytecodes[i] = new ShaderBytecode(stages[i].Stage, ObjectId.FromBytes(dxilSpan), dxilSpan.ToArray());
                }
            }
            finally
            {
                for (int i = 0; i < stages.Count; i++)
                {
                    if (nameHandles[i].IsAllocated) nameHandles[i].Free();
                    // Allocated by mesa (also for the stages done before a failure): copied above, freed here
                    if (outputs[i].buffer != null) Spv2DXIL.spirv_to_dxil_free(ref outputs[i]);
                }
            }
        }
        return true;
    }

    // Messages mesa logs through DXILSpirvLogger.log during one TryCompile call, per thread.
    [ThreadStatic] private static StringBuilder? _spvLogSink;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void SpvLogCallback(void* priv, byte* message)
    {
        if (message is null)
            return;
        var sink = _spvLogSink ??= new StringBuilder();
        int len = 0;
        while (message[len] != 0) len++;
        sink.AppendLine(Encoding.UTF8.GetString(message, len));
    }
}
#endif
