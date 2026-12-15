using System.Globalization;
using Stride.Shaders.Core;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Processing.Interfaces.Models;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Spirv.Processing.Interfaces.Generation;

/// <summary>
/// Handles processing of builtin variables and semantics (SV_*).
/// </summary>
internal static class BuiltinProcessor
{
    /// <summary>
    /// Adds a BuiltIn decoration to a variable.
    /// </summary>
    public static bool AddBuiltin(SpirvContext context, int variable, BuiltIn builtin)
    {
        context.Add(new OpDecorate(variable, Decoration.BuiltIn, [(int)builtin]));
        return true;
    }

    /// <summary>
    /// Adds a Location decoration to a variable.
    /// </summary>
    public static bool AddLocation(SpirvContext context, int variable, string location)
    {
        // If it fails, default is 0
        int.TryParse(location, NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetIndex);
        context.Add(new OpDecorate(variable, Decoration.Location, [targetIndex]));
        return true;
    }

    /// <summary>
    /// The type of the Input or Output variable with a Location that carries a stream of this type to or from another stage.
    /// </summary>
    /// <remarks>
    /// SPIR-V has no bool in Input and Output variables (VUID-StandaloneSpirv-Input-07290), so a bool goes as a uint, as FXC passes it.
    /// </remarks>
    public static SymbolType LocationInterfaceType(SymbolType type) => type switch
    {
        ScalarType { Type: Scalar.Boolean } => ScalarType.UInt,
        VectorType { BaseType.Type: Scalar.Boolean } vector => new VectorType(ScalarType.UInt, vector.Size),
        ArrayType array => array with { BaseType = LocationInterfaceType(array.BaseType) },
        _ => type,
    };

    /// <summary>
    /// Converts interface variables between types: a builtin of another vector or array size, or a bool stream carried as a uint.
    /// </summary>
    public static int ConvertInterfaceVariable(
        SpirvBuffer buffer,
        SpirvContext context,
        SymbolType sourceType,
        SymbolType castType,
        int value)
    {
        var index = buffer.Count;
        return ConvertInterfaceVariable(buffer, ref index, context, sourceType, castType, value);
    }

    /// <summary>
    /// Converts interface variables between types, with the instructions inserted at <paramref name="index"/>, which moves past them.
    /// </summary>
    public static int ConvertInterfaceVariable(
        SpirvBuffer buffer,
        ref int index,
        SpirvContext context,
        SymbolType sourceType,
        SymbolType castType,
        int value)
    {
        if (sourceType == castType)
            return value;

        if (sourceType is ScalarType && castType is ScalarType)
        {
            return (sourceType, castType) switch
            {
                (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.UInt }) => buffer.Insert(index++, new OpSelect(context.GetOrRegister(ScalarType.UInt), context.Bound++, value, context.CompileConstant(1u).Id, context.CompileConstant(0u).Id)).ResultId,
                (ScalarType { Type: Scalar.UInt }, ScalarType { Type: Scalar.Boolean }) => buffer.Insert(index++, new OpINotEqual(context.GetOrRegister(ScalarType.Boolean), context.Bound++, value, context.CompileConstant(0u).Id)).ResultId,
                _ => throw new InvalidOperationException($"Can't convert interface variable from {sourceType} to {castType}"),
            };
        }

        var (castSize, castBaseType) = ExtractSizeAndBaseType(castType);
        var (sourceSize, sourceBaseType) = ExtractSizeAndBaseType(sourceType);

        Span<int> components = stackalloc int[castSize];

        for (int i = 0; i < castSize; ++i)
        {
            if (i >= sourceSize)
            {
                components[i] = context.CreateDefaultConstantComposite(castBaseType).Id;
                continue;
            }

            var component = sourceType is ScalarType ? value : buffer.Insert(index++, new OpCompositeExtract(context.GetOrRegister(sourceBaseType), context.Bound++, value, [i])).ResultId;
            components[i] = ConvertInterfaceVariable(buffer, ref index, context, sourceBaseType, castBaseType, component);
        }

        return castType is ScalarType
            ? components[0]
            : buffer.Insert(index++, new OpCompositeConstruct(context.GetOrRegister(castType), context.Bound++, new(components))).ResultId;

        (int Size, SymbolType baseType) ExtractSizeAndBaseType(SymbolType castType)
        {
            return castType switch
            {
                ScalarType s => (1, s),
                VectorType v => (v.Size, v.BaseType),
                ArrayType a => (a.Size, a.BaseType),
                _ => throw new InvalidOperationException($"Can't convert interface variable from {sourceType} to {castType}"),
            };
        }
    }

    /// <summary>
    /// Processes builtin decorations for system-value semantics (SV_*).
    /// Adjusts types as needed for Vulkan compatibility and adds appropriate decorations.
    /// </summary>
    /// <returns>True if the variable is a builtin and doesn't need forwarding, false if it needs forwarding.</returns>
    public static bool ProcessBuiltinsDecoration(
        SpirvContext context,
        ExecutionModel executionModel,
        int variable,
        StreamVariableType type,
        string? semantic,
        ref SymbolType symbolType)
    {
        semantic = semantic?.ToUpperInvariant();
        symbolType = (executionModel, type, semantic) switch
        {
            // DX might use float[2] or float[3] or float[4] but Vulkan expects float[4] in all cases
            (ExecutionModel.TessellationControl, StreamVariableType.Output, "SV_TESSFACTOR") => new ArrayType(ScalarType.Float, 4),
            // DX might use float or float[2] but Vulkan expects float[2] in all cases
            (ExecutionModel.TessellationControl, StreamVariableType.Output, "SV_INSIDETESSFACTOR") => new ArrayType(ScalarType.Float, 2),
            // DX uses float2 for quad and isoline domains, float3 for tri, but Vulkan expects float3 in all cases
            (ExecutionModel.TessellationEvaluation, StreamVariableType.Input, "SV_DOMAINLOCATION") => new VectorType(ScalarType.Float, 3),
            // DX uses a uint but Vulkan expects an array, one element per 32 samples
            (ExecutionModel.Fragment, _, "SV_COVERAGE") => new ArrayType(symbolType, 1),
            _ => symbolType,
        };

        // Note: false means it needs to be forwarded
        // TODO: review the case where we don't use automatic forwarding for HS/DS/GS stages, i.e. SV_POSITION and SV_PrimitiveID
        return (executionModel, type, semantic) switch
        {
            // SV_Depth/SV_Target
            (ExecutionModel.Fragment, StreamVariableType.Output, "SV_DEPTH") => AddBuiltin(context, variable, BuiltIn.FragDepth),
            (ExecutionModel.Fragment, StreamVariableType.Output, { } semantic2) when semantic2.StartsWith("SV_TARGET") => AddLocation(context, variable, semantic2.Substring("SV_TARGET".Length)),
            // SV_Position
            (not ExecutionModel.Fragment, StreamVariableType.Output, "SV_POSITION") => AddBuiltin(context, variable, BuiltIn.Position),
            (not ExecutionModel.Fragment and not ExecutionModel.Vertex, StreamVariableType.Input, "SV_POSITION") => AddBuiltin(context, variable, BuiltIn.Position),
            (ExecutionModel.Fragment, StreamVariableType.Input, "SV_POSITION") => AddBuiltin(context, variable, BuiltIn.FragCoord),
            // In vertex shaders, SV_POSITION as input is just a regular vertex attribute (object-space position)
            (ExecutionModel.Vertex, StreamVariableType.Input, "SV_POSITION") => false,
            // Vertex shaders inputs (SV_InstanceID, SV_VertexID, etc.)
            (ExecutionModel.Vertex, StreamVariableType.Input, "SV_INSTANCEID") => AddBuiltin(context, variable, BuiltIn.InstanceIndex),
            (ExecutionModel.Vertex, StreamVariableType.Input, "SV_VERTEXID") => AddBuiltin(context, variable, BuiltIn.VertexIndex),
            ( >= ExecutionModel.Vertex, _, "SV_INSTANCEID" or "SV_VERTEXID") => false, // forward from VS to the next stages
            // Pixel shader inputs (SV_IsFrontFace)
            (ExecutionModel.Fragment, StreamVariableType.Input, "SV_ISFRONTFACE") => AddBuiltin(context, variable, BuiltIn.FrontFacing),
            (ExecutionModel.Fragment, _, "SV_COVERAGE") => AddBuiltin(context, variable, BuiltIn.SampleMask),
            // SV_PrimitiveID
            (ExecutionModel.Geometry, StreamVariableType.Output, "SV_PRIMITIVEID") => AddBuiltin(context, variable, BuiltIn.PrimitiveId),
            (not ExecutionModel.Vertex, StreamVariableType.Input, "SV_PRIMITIVEID") => AddBuiltin(context, variable, BuiltIn.PrimitiveId),
            // Tessellation
            (ExecutionModel.TessellationControl or ExecutionModel.TessellationEvaluation, _, "SV_TESSFACTOR") => AddBuiltin(context, variable, BuiltIn.TessLevelOuter),
            (ExecutionModel.TessellationControl or ExecutionModel.TessellationEvaluation, _, "SV_INSIDETESSFACTOR") => AddBuiltin(context, variable, BuiltIn.TessLevelInner),
            (ExecutionModel.TessellationEvaluation, StreamVariableType.Input, "SV_DOMAINLOCATION") => AddBuiltin(context, variable, BuiltIn.TessCoord),
            (ExecutionModel.TessellationControl, StreamVariableType.Input, "SV_OUTPUTCONTROLPOINTID") => AddBuiltin(context, variable, BuiltIn.InvocationId),
            // Compute shaders
            (ExecutionModel.GLCompute, StreamVariableType.Input, "SV_GROUPID") => AddBuiltin(context, variable, BuiltIn.WorkgroupId),
            (ExecutionModel.GLCompute, StreamVariableType.Input, "SV_GROUPINDEX") => AddBuiltin(context, variable, BuiltIn.LocalInvocationIndex),
            (ExecutionModel.GLCompute, StreamVariableType.Input, "SV_GROUPTHREADID") => AddBuiltin(context, variable, BuiltIn.LocalInvocationId),
            (ExecutionModel.GLCompute, StreamVariableType.Input, "SV_DISPATCHTHREADID") => AddBuiltin(context, variable, BuiltIn.GlobalInvocationId),
            (_, _, { } semantic2) when semantic2.StartsWith("SV_") => throw new NotImplementedException($"System-value Semantic not implemented: {semantic2} for stage {executionModel} as {type}"),
            _ => false,
        };
    }
}
