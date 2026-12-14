using Stride.Shaders.Core;
using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Parsing.SDSL.AST;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Spirv.Building;


public partial class SpirvBuilder
{
    public SpirvValue AsValue(SpirvContext context, SpirvValue result)
    {
        var type = context.ReverseTypes[result.TypeId];
        if (type is PointerType pointerType)
        {
            type = pointerType.BaseType;
            var inst = Insert(new OpLoad(context.Types[type], context.Bound++, result.Id, null, []));
            result = new(inst.ResultId, inst.ResultType);
        }

        return result;
    }

    public (SpirvValue, SymbolType) ApplySwizzles(SpirvContext context, SpirvValue value, Span<int> swizzleIndices)
    {
        var valueType = context.ReverseTypes[value.TypeId];
        return valueType switch
        {
            ScalarType s => ApplyScalarSwizzles(context, value, s, swizzleIndices),
            VectorType v => ApplyVectorSwizzles(context, value, v, swizzleIndices),
            _ => throw new NotSupportedException($"Unsupported type for swizzle: {valueType}"),
        };
    }

    public (SpirvValue, SymbolType) ApplyScalarSwizzles(SpirvContext context, SpirvValue value, ScalarType s, Span<int> swizzleIndices)
    {
        var resultType = new VectorType(s, swizzleIndices.Length);

        Span<int> constructIndices = stackalloc int[swizzleIndices.Length];
        for (int j = 0; j < constructIndices.Length; ++j)
        {
            if (swizzleIndices[j] != 0)
                throw new InvalidOperationException("Invalid swizzle for scalar type");

            constructIndices[j] = value.Id;
        }

        SpirvValue result;
        var construct = InsertData(new OpCompositeConstruct(context.GetOrRegister(resultType), context.Bound++, new(constructIndices)));
        result = new(construct);
        return (result, resultType);
    }

    public (SpirvValue, SymbolType) ApplyVectorSwizzles(SpirvContext context, SpirvValue value, VectorType v, Span<int> swizzleIndices)
    {
        for (int j = 0; j < swizzleIndices.Length; ++j)
        {
            if (swizzleIndices[j] >= v.Size)
                throw new InvalidOperationException("Invalid swizzle for vector type");
        }

        if (swizzleIndices.Length > 1)
        {
            // Apply swizzle
            var resultType = new VectorType(v.BaseType, swizzleIndices.Length);
            var shuffle = InsertData(new OpVectorShuffle(context.GetOrRegister(resultType), context.Bound++, value.Id, value.Id, new(swizzleIndices)));
            value = new(shuffle);

            return (value, resultType);
        }
        else if (swizzleIndices.Length == 1)
        {
            // Apply swizzle
            var resultType = v.BaseType;
            var extract = InsertData(new OpCompositeExtract(context.GetOrRegister(resultType), context.Bound++, value.Id, [swizzleIndices[0]]));
            value = new(extract);

            return (value, resultType);
        }
        else
            throw new InvalidOperationException();
    }

    public (SpirvValue, SymbolType) ApplyMatrixSwizzles(SpirvContext context, SpirvValue value, MatrixType m, Span<(int Column, int Row)> swizzles)
    {
        Span<int> elements = stackalloc int[swizzles.Length];
        for (var swizzleIndex = 0; swizzleIndex < swizzles.Length; swizzleIndex++)
        {
            var swizzle = swizzles[swizzleIndex];
            elements[swizzleIndex] = Insert(new OpCompositeExtract(context.GetOrRegister(m.BaseType), context.Bound++, value.Id, [swizzle.Column, swizzle.Row])).ResultId;
        }

        var resultType = m.BaseType.GetVectorOrScalar(swizzles.Length);
        value = swizzles.Length > 1
            ? new(InsertData(new OpCompositeConstruct(context.GetOrRegister(resultType), context.Bound++, [.. elements])))
            : new(elements[0], context.GetOrRegister(resultType));

        return (value, resultType);
    }

    public static ScalarType FindCommonBaseTypeForBinaryOperation(SymbolType leftElementType, SymbolType rightElementType)
    {
        return (leftElementType, rightElementType) switch
        {
            (ScalarType { Type: Scalar.Int64 }, _) or (_, ScalarType { Type: Scalar.Int64 }) => throw new NotImplementedException("64bit integers"),
            // Matching types
            (ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Half or Scalar.Float or Scalar.Double or Scalar.Boolean } l, ScalarType r) when l == r => l,
            // If one side is float/double and other is integer, promote to floating
            (ScalarType { Type: Scalar.Int or Scalar.UInt } l, ScalarType { Type: Scalar.Float or Scalar.Double } r) => r,
            (ScalarType { Type: Scalar.Float or Scalar.Double } l, ScalarType { Type: Scalar.Int or Scalar.UInt } r) => l,
            // Half mixed with float/double: HLSL narrows to half
            (ScalarType { Type: Scalar.Half } l, ScalarType { Type: Scalar.Float or Scalar.Double }) => l,
            (ScalarType { Type: Scalar.Float or Scalar.Double }, ScalarType { Type: Scalar.Half } r) => r,
            // Half mixed with integer promotes to half
            (ScalarType { Type: Scalar.Int or Scalar.UInt } l, ScalarType { Type: Scalar.Half } r) => r,
            (ScalarType { Type: Scalar.Half } l, ScalarType { Type: Scalar.Int or Scalar.UInt } r) => l,
            // If one side is unsigned, promote to unsigned (bitcast)
            (ScalarType { Type: Scalar.Int } l, ScalarType { Type: Scalar.UInt } r) => r,
            (ScalarType { Type: Scalar.UInt } l, ScalarType { Type: Scalar.Int } r) => l,
            // Bool promotes to int/uint/float in arithmetic contexts (HLSL implicit conversion)
            (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Half or Scalar.Float or Scalar.Double } r) => r,
            (ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Half or Scalar.Float or Scalar.Double } l, ScalarType { Type: Scalar.Boolean }) => l,
            _ => throw new NotImplementedException($"Couldn't figure out element type for binary operation between {leftElementType} and {rightElementType}"),
        };
    }

    public static (SymbolType OperandType, SymbolType ResultType)? AnalyzeBinaryOperation(SymbolTable table, SymbolType leftType, Operator op, SymbolType rightType, TextLocation info)
    {
        static bool IsComplexType(SymbolType type) => type is StreamsType or StructType;

        // struct or streams types
        var complexType = IsComplexType(leftType) ? leftType : (IsComplexType(rightType) ? rightType : null);
        if (complexType != null)
        {
            // Only simple operations are allowed (they will be applied on each member)
            var otherType = IsComplexType(leftType) ? rightType : leftType;
            if (otherType is not ScalarType { Type: Scalar.Float } and not StreamsType
                || (op != Operator.Plus && op != Operator.Minus && op != Operator.Mul && op != Operator.Div))
            {
                table.AddError(new(info, string.Format(SDSLErrorMessages.SDSL0108, leftType, rightType)));
                return null;
            }

            return (complexType, complexType);
        }

        var leftElementType = leftType.GetElementType();
        var rightElementType = rightType.GetElementType();

        // Check base types
        // TODO: special case for operators expecting different types (i.e. bit shifts)
        var desiredElementType = op switch
        {
            Operator.LogicalAND or Operator.LogicalOR => ScalarType.Boolean,
            _ => FindCommonBaseTypeForBinaryOperation(leftElementType, rightElementType),
        };

        // As in HLSL (and C), bools are promoted to int for arithmetic, bitwise and comparison operators: true & false is 0 (an int)
        if (desiredElementType is { Type: Scalar.Boolean } && op is not (Operator.LogicalAND or Operator.LogicalOR or Operator.Equals or Operator.NotEquals))
            desiredElementType = ScalarType.Int;

        // Check size
        SymbolType resultType;
        switch (leftType, rightType)
        {
            case (ScalarType l, ScalarType r):
                resultType = desiredElementType;
                break;

            case (ScalarType l, VectorType r):
                resultType = r.WithElementType(desiredElementType);
                break;
            case (VectorType l, ScalarType r):
                resultType = l.WithElementType(desiredElementType);
                break;
            case (VectorType l, VectorType r):
                resultType = new VectorType(desiredElementType, Math.Min(l.Size, r.Size));
                break;

            case (ScalarType l, MatrixType r):
                resultType = r.WithElementType(desiredElementType);
                break;
            case (MatrixType l, ScalarType r):
                resultType = l.WithElementType(desiredElementType);
                break;
            case (MatrixType, VectorType):
            case (VectorType, MatrixType):
                table.AddError(new(info, SDSLErrorMessages.SDSL0107));
                return null;
            case (MatrixType l, MatrixType r):
                resultType = new MatrixType(desiredElementType, Math.Min(l.Rows, r.Rows), Math.Min(l.Columns, r.Columns));
                break;
            default:
                table.AddError(new(info, string.Format(SDSLErrorMessages.SDSL0108, leftType, rightType)));
                return null;
        }

        var operandType = resultType;

        // Comparisons and logical operators
        if (op is Operator.Greater or Operator.Lower or Operator.GreaterOrEqual or Operator.LowerOrEqual
            or Operator.NotEquals or Operator.Equals or Operator.LogicalAND or Operator.LogicalOR)
            resultType = resultType.WithElementType(ScalarType.Boolean);

        return (operandType, resultType);
    }

    public SpirvValue BinaryOperation(SymbolTable table, SpirvContext context, SpirvValue left, Operator op, SpirvValue right, TextLocation info, string? name = null, int? desiredResultId = null)
    {
        var leftType = context.ReverseTypes[left.TypeId];
        var rightType = context.ReverseTypes[right.TypeId];

        var resultId = desiredResultId ?? context.Bound++;

        var streamsType = leftType as StreamsType ?? rightType as StreamsType;
        if (streamsType != null)
        {
            // We can't expand yet as we don't know all the members, encode it with a custom SPIR-V opcode
            // It will be processed later by StreamAccessPatcher
            return Buffer.Insert(Position++, new OpBinaryOperationSDSL(context.GetOrRegister(streamsType), resultId, (int)op, left.Id, right.Id)).ToValue();
        }

        var structType = leftType as StructType ?? rightType as StructType;
        if (structType != null)
        {
            // If there is a struct, we simply apply the operation for each member
            // (this is SDSL-specific)
            var structValue = leftType is StructType ? left : right;
            var otherType = leftType is StructType ? rightType : leftType;
            var otherValue = leftType is StructType ? right : left;

            Span<int> structValues = stackalloc int[structType.Members.Count];
            for (var i = 0; i < structType.Members.Count; i++)
            {
                var member = structType.Members[i];
                var memberValue = Buffer.Insert(Position++, new OpCompositeExtract(context.GetOrRegister(member.Type), context.Bound++, structValue.Id, [i])).ToValue();

                var otherMemberValue = otherType switch
                {
                    // If the other value is also a struct of same type, extract its value
                    StructType otherStructType when otherStructType == structType
                        => Buffer.Insert(Position++, new OpCompositeExtract(context.GetOrRegister(member.Type), context.Bound++, otherValue.Id, [i])).ToValue(),
                    ScalarType => otherValue,
                    _ => throw new NotSupportedException($"Unsupported type in struct binary operation: {otherType}"),
                };
                memberValue = leftType is StructType
                    ? BinaryOperation(table, context, memberValue, op, otherMemberValue, info, name)
                    : BinaryOperation(table, context, otherMemberValue, op, memberValue, info, name);
                structValues[i] = memberValue.Id;
            }

            return Buffer.Insert(Position++, new OpCompositeConstruct(context.GetOrRegister(structType), resultId, [.. structValues])).ToValue();
        }

        // Can indirectly happen inside struct (SDSL specific)
        var arrayType = leftType as ArrayType ?? rightType as ArrayType;
        if (arrayType != null)
        {
            var arrayValue = leftType is ArrayType ? left : right;
            var otherType = leftType is ArrayType ? rightType : leftType;
            var otherValue = leftType is ArrayType ? right : left;

            Span<int> arrayValues = stackalloc int[arrayType.Size];
            for (int i = 0; i < arrayType.Size; ++i)
            {
                var memberValue = Buffer.Insert(Position++, new OpCompositeExtract(context.GetOrRegister(arrayType.BaseType), context.Bound++, arrayValue.Id, [i])).ToValue();
                var otherMemberValue = otherType switch
                {
                    // If the other value is also a struct of same type, extract its value
                    ArrayType otherArrayType when otherArrayType == arrayType
                        => Buffer.Insert(Position++, new OpCompositeExtract(context.GetOrRegister(arrayType.BaseType), context.Bound++, otherValue.Id, [i])).ToValue(),
                    ScalarType => otherValue,
                    _ => throw new NotSupportedException($"Unsupported type in array binary operation: {otherType}"),
                };
                arrayValues[i] = leftType is StructType
                    ? BinaryOperation(table, context, memberValue, op, otherMemberValue, info, name).Id
                    : BinaryOperation(table, context, otherMemberValue, op, memberValue, info, name).Id;
            }

            return Buffer.Insert(Position++, new OpCompositeConstruct(context.GetOrRegister(arrayType), resultId, [.. arrayValues])).ToValue();
        }

        (var operandType, var resultType) = AnalyzeBinaryOperation(table, leftType, op, rightType, info) ?? throw new InvalidOperationException("Type of binary operation could not be determined");

        // TODO: Some specific cases where one of the operands doesn't need to have exact same type as resultType (such as shift in OpShiftRightLogical, or signedness for some other operations)
        //       We'll need to review those cases
        left = Convert(context, left, operandType);
        right = Convert(context, right, operandType);

        var resultTypeId = context.GetOrRegister(resultType);

        // Refresh types (after convert)
        leftType = context.ReverseTypes[left.TypeId];
        rightType = context.ReverseTypes[right.TypeId];

        // SPIR-V arithmetic ops (OpFAdd, OpFSub, OpFMul, etc.) only accept scalar/vector types.
        // For matrices, decompose into column vectors, apply the op per-column, then reconstruct
        // (HLSL's matrix operators, comparisons included, are component-wise).
        if (leftType is MatrixType matType)
        {
            var columnTypeId = context.GetOrRegister(new VectorType(matType.BaseType, matType.Rows));
            Span<int> columnResults = stackalloc int[matType.Columns];
            for (int i = 0; i < matType.Columns; i++)
            {
                var colLeft = Buffer.Insert(Position++, new OpCompositeExtract(columnTypeId, context.Bound++, left.Id, [i])).ToValue();
                var colRight = Buffer.Insert(Position++, new OpCompositeExtract(columnTypeId, context.Bound++, right.Id, [i])).ToValue();
                columnResults[i] = BinaryOperation(table, context, colLeft, op, colRight, info).Id;
            }
            return Buffer.Insert(Position++, new OpCompositeConstruct(resultTypeId, resultId, [.. columnResults])).ToValue();
        }

        var leftElementType = leftType.GetElementType();
        var rightElementType = rightType.GetElementType();

        var spirvOp = SelectBinaryOp(op, leftElementType);
        // All SPIR-V binary ops share the same 5-word layout (wordcount|opcode, resultType, resultId, operand1, operand2),
        // so we create one and patch the opcode.
        var instruction = Buffer.Insert(Position++, new OpIAdd(resultTypeId, resultId, left.Id, right.Id));
        instruction.InstructionMemory.Span[0] = (int)(instruction.InstructionMemory.Span[0] & 0xFFFF0000) | (int)spirvOp;

        if (name is not null)
            context.AddName(resultId, name);
        return new(resultId, resultTypeId, name);
    }

    static Specification.Op SelectBinaryOp(Operator op, SymbolType elementType) => (op, elementType) switch
    {
        // Arithmetic
        (Operator.Plus, _) when elementType.IsInteger() => Specification.Op.OpIAdd,
        (Operator.Plus, _) when elementType.IsFloating() => Specification.Op.OpFAdd,
        (Operator.Minus, _) when elementType.IsInteger() => Specification.Op.OpISub,
        (Operator.Minus, _) when elementType.IsFloating() => Specification.Op.OpFSub,
        (Operator.Mul, _) when elementType.IsInteger() => Specification.Op.OpIMul,
        (Operator.Mul, _) when elementType.IsFloating() => Specification.Op.OpFMul,
        (Operator.Div, _) when elementType.IsUnsignedInteger() => Specification.Op.OpUDiv,
        (Operator.Div, _) when elementType.IsInteger() => Specification.Op.OpSDiv,
        (Operator.Div, _) when elementType.IsFloating() => Specification.Op.OpFDiv,
        (Operator.Mod, _) when elementType.IsUnsignedInteger() => Specification.Op.OpUMod,
        (Operator.Mod, _) when elementType.IsInteger() => Specification.Op.OpSMod,
        (Operator.Mod, _) when elementType.IsFloating() => Specification.Op.OpFMod,

        // Shift / bitwise
        (Operator.RightShift, _) when elementType.IsInteger() => Specification.Op.OpShiftRightLogical,
        (Operator.LeftShift, _) when elementType.IsInteger() => Specification.Op.OpShiftLeftLogical,
        (Operator.AND, _) when elementType.IsInteger() => Specification.Op.OpBitwiseAnd,
        (Operator.OR, _) when elementType.IsInteger() => Specification.Op.OpBitwiseOr,
        (Operator.XOR, _) when elementType.IsInteger() => Specification.Op.OpBitwiseXor,

        // Logical
        (Operator.LogicalAND, ScalarType { Type: Scalar.Boolean }) => Specification.Op.OpLogicalAnd,
        (Operator.LogicalOR, ScalarType { Type: Scalar.Boolean }) => Specification.Op.OpLogicalOr,

        // Equality
        (Operator.Equals, ScalarType { Type: Scalar.Boolean }) => Specification.Op.OpLogicalEqual,
        (Operator.Equals, _) when elementType.IsInteger() => Specification.Op.OpIEqual,
        (Operator.Equals, _) when elementType.IsFloating() => Specification.Op.OpFOrdEqual,
        (Operator.NotEquals, ScalarType { Type: Scalar.Boolean }) => Specification.Op.OpLogicalNotEqual,
        (Operator.NotEquals, _) when elementType.IsInteger() => Specification.Op.OpINotEqual,
        (Operator.NotEquals, _) when elementType.IsFloating() => Specification.Op.OpFOrdNotEqual,

        // Comparison
        (Operator.Lower, _) when elementType.IsUnsignedInteger() => Specification.Op.OpULessThan,
        (Operator.Lower, _) when elementType.IsInteger() => Specification.Op.OpSLessThan,
        (Operator.Lower, _) when elementType.IsFloating() => Specification.Op.OpFOrdLessThan,
        (Operator.LowerOrEqual, _) when elementType.IsUnsignedInteger() => Specification.Op.OpULessThanEqual,
        (Operator.LowerOrEqual, _) when elementType.IsInteger() => Specification.Op.OpSLessThanEqual,
        (Operator.LowerOrEqual, _) when elementType.IsFloating() => Specification.Op.OpFOrdLessThanEqual,
        (Operator.Greater, _) when elementType.IsUnsignedInteger() => Specification.Op.OpUGreaterThan,
        (Operator.Greater, _) when elementType.IsInteger() => Specification.Op.OpSGreaterThan,
        (Operator.Greater, _) when elementType.IsFloating() => Specification.Op.OpFOrdGreaterThan,
        (Operator.GreaterOrEqual, _) when elementType.IsUnsignedInteger() => Specification.Op.OpUGreaterThanEqual,
        (Operator.GreaterOrEqual, _) when elementType.IsInteger() => Specification.Op.OpSGreaterThanEqual,
        (Operator.GreaterOrEqual, _) when elementType.IsFloating() => Specification.Op.OpFOrdGreaterThanEqual,

        _ => throw new NotImplementedException($"Binary operator {op} not supported for element type {elementType}")
    };

    /// <summary>
    /// Check if a type can be converted to another.
    /// </summary>
    /// <param name="valueType"></param>
    /// <param name="castType"></param>
    /// <returns>0 if perfect match, int.MaxValue if failure, a score higher than 0 otherwise.</returns>
    public static int CanConvertScore(SymbolType valueType, SymbolType castType)
    {
        if (castType == valueType)
            return 0;

        if (castType is StructType || valueType is StructType)
            throw new NotImplementedException($"Can't cast between structures (cast from {valueType} to {castType})");

        if (castType is ArrayType a1 && valueType is ArrayType a2)
        {
            if (a1.BaseType == a2.BaseType)
            {
                if (a1.Size != -1 && a1.Size != a2.Size)
                    return int.MaxValue;
                // Some sizes are undetermined; this can only happen during compilation due to incomplete generics type
                // TODO: do a "check pass" later to make sure this won't happen after generics instantiation?
                return 0;
            }
            else
            {
                return int.MaxValue;
            }
        }

        if (castType is StreamsType { Kind: var targetKind }
            && valueType is StreamsType { Kind: var sourceKind }
            // Note: order is Input, Streams, Output
            && targetKind > sourceKind)
            return 1;

        // We don't support cast with object yet, filter for numeral types
        if ((castType is not ScalarType && castType is not VectorType && castType is not MatrixType)
            || (valueType is not ScalarType && valueType is not VectorType && valueType is not MatrixType))
            throw new NotImplementedException($"Cast only work between numeral types (cast from {valueType} to {castType})");

        var conversionScore = (valueType, castType) switch
        {
            // Same size
            (ScalarType, ScalarType) => 0,
            (VectorType v1, VectorType v2) when v1.Size == v2.Size => 0,
            (MatrixType m1, MatrixType m2) when m1.Rows == m2.Rows && m1.Columns == m2.Columns => 0,

            // Promotion scalar to vector or matrix (replicate value) — more expensive than scalar-to-scalar conversion
            (ScalarType, VectorType or MatrixType) => 5,

            // Truncation
            // Shape-changing truncation (vector/matrix to scalar) costs more than dimension-reducing truncation
            // This ensures e.g. mul(float3, float4x4) picks mul_vm(float3, float3x4) over mul_sm(float, float4x4)
            (VectorType or MatrixType, ScalarType) => 20,
            (VectorType v1, VectorType v2) when v1.Size > v2.Size => 10 + (v1.Size - v2.Size),
            (MatrixType m1, MatrixType m2) when (m1.Rows > m2.Rows && m1.Columns >= m2.Columns) || (m1.Rows >= m2.Rows && m1.Columns > m2.Columns) => 10 + (m1.Rows - m2.Rows) + (m1.Columns - m2.Columns),

            // Note: conversions such as float2x2<=>float4 are allowed but not implemented in Convert()
            (MatrixType m1, VectorType v2) when v2.Size == m1.Rows * m1.Columns => 1,
            (VectorType v1, MatrixType m2) when v1.Size == m2.Rows * m2.Columns => 1,

            // vector<=>matrix but size doesn't match (impossible)
            (VectorType v1, MatrixType m2) when v1.Size != m2.Rows * m2.Columns => int.MaxValue,
            (MatrixType m1, VectorType v2) when v2.Size != m1.Rows * m1.Columns => int.MaxValue,

            // Expansion not from scalar (impossible)
            (VectorType v1, VectorType v2) when v1.Size < v2.Size => int.MaxValue,
            (MatrixType m1, MatrixType m2) when m1.Rows < m2.Rows || m1.Columns < m2.Columns => int.MaxValue,

            _ => int.MaxValue
        };

        if (conversionScore == int.MaxValue)
            return int.MaxValue;

        // Check element types now
        var scalarScore = (valueType.GetElementType(), castType.GetElementType()) switch
        {
            (ScalarType s1, ScalarType s2) when s1 == s2 => 0,

            // https://learn.microsoft.com/en-us/windows/win32/direct3d9/casting-and-conversion
            (ScalarType { Type: Scalar.Float or Scalar.Double }, ScalarType { Type: Scalar.Int or Scalar.UInt }) => 7,
            (ScalarType { Type: Scalar.Float or Scalar.Double or Scalar.Half or Scalar.Int or Scalar.UInt }, ScalarType { Type: Scalar.Boolean }) => 7,
            (ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Boolean }, ScalarType { Type: Scalar.Float }) => 2,
            (ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Boolean }, ScalarType { Type: Scalar.Double }) => 3,
            // Convert() does it; intrinsics still prefer their float overload for a bool, then int over uint
            (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.Int }) => 3,
            (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.UInt }) => 4,

            // Widening (half=>float=>double) is cheaper than narrowing (lossy)
            (ScalarType { Type: Scalar.Half }, ScalarType { Type: Scalar.Float or Scalar.Double }) => 1,
            (ScalarType { Type: Scalar.Float }, ScalarType { Type: Scalar.Double }) => 1,
            (ScalarType { Type: Scalar.Double }, ScalarType { Type: Scalar.Float }) => 2,
            (ScalarType { Type: Scalar.Float or Scalar.Double }, ScalarType { Type: Scalar.Half }) => 3,
            (ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Boolean }, ScalarType { Type: Scalar.Half }) => 2,
            (ScalarType { Type: Scalar.Half }, ScalarType { Type: Scalar.Int or Scalar.UInt }) => 7,

            // Bitcast (int=>uint or uint=>int) — cheaper than int=>float since no precision change
            (ScalarType { Type: Scalar.Int }, ScalarType { Type: Scalar.UInt }) => 1,
            (ScalarType { Type: Scalar.UInt }, ScalarType { Type: Scalar.Int }) => 1,

            _ => int.MaxValue,
        };
        if (scalarScore == int.MaxValue)
            return int.MaxValue;

        return conversionScore + scalarScore;
    }

    public SpirvValue Convert(SpirvContext context, in SpirvValue value, in SymbolType castType)
    {
        var valueId = value.Id;
        var valueType = context.ReverseTypes[value.TypeId];
        var originalType = valueType;

        // No conversion necessary?
        if (castType == valueType)
            return value;

        if (castType is StructType || valueType is StructType)
            throw new NotImplementedException($"Can't cast between structures (cast from {valueType} to {castType})");

        if (castType is ArrayType a1 && valueType is ArrayType a2)
        {
            if (a1.BaseType == a2.BaseType)
            {
                if (a1.Size != -1 && a1.Size != a2.Size)
                    throw new InvalidOperationException(($"Can't cast between array of different sizes (cast from {valueType} to {castType})"));
                // Some sizes are undetermined; this can only happen during compilation due to incomplete generics type
                // TODO: do a "check pass" later to make sure this won't happen after generics instantiation?
                return value;
            }
            else
            {
                throw new InvalidOperationException(($"Can't cast between array of different types (cast from {valueType} to {castType})"));
            }
        }

        if (castType is StreamsType { Kind: var targetKind }
            && valueType is StreamsType { Kind: var sourceKind }
            // Note: order is Input, Streams, Output
            && targetKind > sourceKind)
        {
            return new(InsertData(new OpCopyLogical(context.GetOrRegister(castType), context.Bound++, value.Id)));
        }

        // We don't support cast with object yet, filter for numeral types
        if ((castType is not ScalarType && castType is not VectorType && castType is not MatrixType)
            || (valueType is not ScalarType && valueType is not VectorType && valueType is not MatrixType))
            throw new NotImplementedException($"Cast only work between numeral types (cast from {valueType} to {castType})");

        // One entry per column of the SPIR-V matrix (i.e. per HLSL row), since MatrixType.Columns
        // is the OpTypeMatrix column count and MatrixType.Rows the size of each column vector.
        Span<int> values = stackalloc int[castType is MatrixType m ? m.Columns : 1];

        // How many entries of values the truncating step below actually fills; only a matrix
        // source produces one per column, everything else produces a single value that the
        // expanding step broadcasts.
        var valueCount = 1;

        // Truncating
        switch (valueType, castType)
        {
            case (ScalarType s1, ScalarType s2):
                values[0] = valueId;
                break;
            case (ScalarType s1, VectorType v2):
                values[0] = valueId;
                break;
            case (ScalarType s1, MatrixType m2):
                values[0] = valueId;
                break;
            case (VectorType v1, ScalarType s2):
                {
                    values[0] = Insert(new OpCompositeExtract(context.GetOrRegister(v1.BaseType), context.Bound++, valueId, [0])).ResultId;
                    valueType = v1.BaseType;
                    break;
                }
            case (VectorType v1, VectorType v2) when v1.Size == v2.Size:
                values[0] = valueId;
                break;
            case (VectorType v1, VectorType v2) when v1.Size < v2.Size:
                throw new InvalidOperationException(string.Format(SDSLErrorMessages.SDSL0193, v1, v2));
            case (VectorType v1, VectorType v2) when v1.Size > v2.Size:
                {
                    Span<int> valuesTemp = stackalloc int[v2.Size];
                    for (int i = 0; i < v2.Size; ++i)
                        Insert(new OpCompositeExtract(context.GetOrRegister(v1.BaseType), valuesTemp[i] = context.Bound++, valueId, [i]));
                    valueType = new VectorType(v1.BaseType, v2.Size);
                    values[0] = Insert(new OpCompositeConstruct(context.GetOrRegister(valueType), context.Bound++, new LiteralArray<int>(valuesTemp))).ResultId;
                    break;
                }
            case (VectorType v1, MatrixType m2) when v1.Size != m2.Rows * m2.Columns:
                throw new InvalidOperationException($"Can't cast from {v1} to {m2}");
            case (VectorType v1, MatrixType m2) when v1.Size == m2.Rows * m2.Columns:
                throw new NotImplementedException($"Cast from {v1} to {m2} is not implemented (even though it should be valid since number of components is same");
            case (MatrixType m1, ScalarType s2):
                values[0] = Insert(new OpCompositeExtract(context.GetOrRegister(m1.BaseType), context.Bound++, valueId, [0, 0])).ResultId;
                break;
            case (MatrixType m1, VectorType v2) when v2.Size != m1.Rows * m1.Columns:
                throw new InvalidOperationException($"Can't cast from {m1} to {v2}");
            case (MatrixType m1, VectorType v2) when v2.Size == m1.Rows * m1.Columns:
                throw new NotImplementedException($"Cast from {m1} to {v2} is not implemented (even though it should be valid since number of components is same");
            case (MatrixType m1, MatrixType m2) when m1.Rows < m2.Rows || m1.Columns < m2.Columns:
                throw new InvalidOperationException($"Can't cast from {m1} to {m2} (larger matrix)");
            case (MatrixType m1, MatrixType m2) when m1.Rows >= m2.Rows && m1.Columns >= m2.Columns:
                {
                    // Extract each of the m2.Columns leading matrix columns, and shorten it from
                    // m1.Rows down to m2.Rows components when the column vectors also shrink.
                    Span<int> shuffleIndices = stackalloc int[m2.Rows];
                    for (int j = 0; j < m2.Rows; ++j)
                        shuffleIndices[j] = j;
                    for (int i = 0; i < m2.Columns; ++i)
                    {
                        values[i] = Insert(new OpCompositeExtract(context.GetOrRegister(new VectorType(m1.BaseType, m1.Rows)), context.Bound++, valueId, [i])).ResultId;
                        if (m1.Rows != m2.Rows)
                        {
                            values[i] = Insert(new OpVectorShuffle(context.GetOrRegister(new VectorType(m1.BaseType, m2.Rows)), context.Bound++, values[i], values[i], new(shuffleIndices))).ResultId;
                        }
                    }
                    valueType = new VectorType(m1.BaseType, m2.Rows);
                    valueCount = m2.Columns;
                    break;
                }
        }

        if (valueType.GetElementType() != castType.GetElementType())
        {
            // Type casting
            // (process each vector one by one)
            (int elementSize, var castTypeSameSize) = valueType switch
            {
                ScalarType s => (1, (SymbolType)castType.GetElementType()),
                VectorType s => (s.Size, new VectorType(castType.GetElementType(), s.Size)),
                _ => throw new NotSupportedException($"Unsupported type for element-wise cast: {valueType}"),
            };
            for (int i = 0; i < valueCount; ++i)
            {
                var rowValue = values[i];
                if (rowValue == 0)
                    throw new InvalidOperationException($"Type conversion from {originalType} to {castType} failed during conversion (current type: {valueType})");

                var typeCasting = (valueType.GetElementType(), castType.GetElementType()) switch
                {
                    // https://learn.microsoft.com/en-us/windows/win32/direct3d9/casting-and-conversion
                    (ScalarType { Type: Scalar.Float or Scalar.Double }, ScalarType { Type: Scalar.Int }) => InsertData(new OpConvertFToS(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.Float or Scalar.Double }, ScalarType { Type: Scalar.UInt }) => InsertData(new OpConvertFToU(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),

                    (ScalarType { Type: Scalar.Float }, ScalarType { Type: Scalar.Boolean }) => InsertData(new OpFOrdNotEqual(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue, context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(32, true, true), 0.0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.Int }, ScalarType { Type: Scalar.Boolean }) => InsertData(new OpINotEqual(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue, context.CreateConstantCompositeVectorRepeat(new IntegerLiteral(new(32, false, true), 0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.UInt }, ScalarType { Type: Scalar.Boolean }) => InsertData(new OpINotEqual(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue, context.CreateConstantCompositeVectorRepeat(new IntegerLiteral(new(32, false, false), 0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.Double }, ScalarType { Type: Scalar.Boolean }) => InsertData(new OpFOrdNotEqual(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue, context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(64, true, true), 0.0, new()), elementSize).Id)),

                    (ScalarType { Type: Scalar.Int }, ScalarType { Type: Scalar.Float or Scalar.Double }) => InsertData(new OpConvertSToF(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.UInt }, ScalarType { Type: Scalar.Float or Scalar.Double }) => InsertData(new OpConvertUToF(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),

                    (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.Int }) => InsertData(new OpSelect(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new IntegerLiteral(new(32, false, true), 1, new()), elementSize).Id,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new IntegerLiteral(new(32, false, true), 0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.UInt }) => InsertData(new OpSelect(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new IntegerLiteral(new(32, false, false), 1, new()), elementSize).Id,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new IntegerLiteral(new(32, false, false), 0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.Float }) => InsertData(new OpSelect(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(32, true, true), 1.0, new()), elementSize).Id,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(32, true, true), 0.0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.Double }) => InsertData(new OpSelect(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(64, true, true), 1.0, new()), elementSize).Id,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(64, true, true), 0.0, new()), elementSize).Id)),

                    // Between half, float and double
                    (ScalarType { Type: Scalar.Half or Scalar.Float or Scalar.Double }, ScalarType { Type: Scalar.Half or Scalar.Float or Scalar.Double }) => InsertData(new OpFConvert(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),

                    // Half conversions
                    (ScalarType { Type: Scalar.Half }, ScalarType { Type: Scalar.Int }) => InsertData(new OpConvertFToS(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.Half }, ScalarType { Type: Scalar.UInt }) => InsertData(new OpConvertFToU(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.Int }, ScalarType { Type: Scalar.Half }) => InsertData(new OpConvertSToF(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.UInt }, ScalarType { Type: Scalar.Half }) => InsertData(new OpConvertUToF(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.Half }, ScalarType { Type: Scalar.Boolean }) => InsertData(new OpFOrdNotEqual(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue, context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(16, true, true), 0.0, new()), elementSize).Id)),
                    (ScalarType { Type: Scalar.Boolean }, ScalarType { Type: Scalar.Half }) => InsertData(new OpSelect(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(16, true, true), 1.0, new()), elementSize).Id,
                                                                                                    context.CreateConstantCompositeVectorRepeat(new FloatLiteral(new(16, true, true), 0.0, new()), elementSize).Id)),

                    // Bitcast (int=>uint or uint=>int)
                    (ScalarType { Type: Scalar.Int }, ScalarType { Type: Scalar.UInt }) => InsertData(new OpBitcast(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: Scalar.UInt }, ScalarType { Type: Scalar.Int }) => InsertData(new OpBitcast(context.GetOrRegister(castTypeSameSize), context.Bound++, rowValue)),
                    (ScalarType { Type: var from }, ScalarType { Type: var to }) => throw new NotSupportedException($"Unsupported type cast: {from} to {to}"),
                };
                values[i] = typeCasting.IdResult!.Value;

                // Update type
                if (i == valueCount - 1)
                    valueType = castTypeSameSize;
            }
        }

        // Expanding
        int result = values[0];
        switch (valueType, castType)
        {
            case (ScalarType, VectorType v2):
                result = Insert(new OpCompositeConstruct(context.GetOrRegister(v2), context.Bound++, new LiteralArray<int>(Enumerable.Repeat(result, v2.Size).ToArray())));
                valueType = v2;
                break;
            case (ScalarType, MatrixType m2):
                result = Insert(new OpCompositeConstruct(context.GetOrRegister(new VectorType(m2.BaseType, m2.Rows)), context.Bound++, new LiteralArray<int>(Enumerable.Repeat(result, m2.Rows).ToArray())));
                result = Insert(new OpCompositeConstruct(context.GetOrRegister(m2), context.Bound++, new LiteralArray<int>(Enumerable.Repeat(result, m2.Columns).ToArray())));
                valueType = m2;
                break;
            case (VectorType, MatrixType m2):
                // rebuild type
                result = Insert(new OpCompositeConstruct(context.GetOrRegister(m2), context.Bound++, new LiteralArray<int>(values)));
                valueType = m2;
                break;
        }

        if (valueType != castType)
            throw new NotImplementedException($"Type conversion from {originalType} to {castType} failed after expansion (current type: {valueType})");

        return new SpirvValue(result, context.GetOrRegister(castType));
    }

    public SpirvValue CallFunction(SymbolTable table, SpirvContext context, Symbol functionSymbol, Span<int> parameters)
    {
        // Note: Overload should have been chosen before
        if (functionSymbol.Type is FunctionGroupType)
            throw new InvalidOperationException();

        var functionType = (FunctionType)functionSymbol.Type;
        var fcall = Buffer.InsertData(Position++, new OpFunctionCall(context.GetOrRegister(functionType.ReturnType), context.Bound++, functionSymbol.IdRef, [.. parameters]));
        return new(fcall, functionSymbol.Id.Name);
    }
}




public static class SymbolExtensions
{
    public static SymbolType GetValueType(this SpirvValue value, SpirvContext context)
    {
        return context.ReverseTypes[value.TypeId].GetValueType();
    }

    public static SymbolType GetValueType(this SymbolType type)
    {
        return type switch
        {
            PointerType pointerType => pointerType.BaseType,
            _ => type
        };
    }

    public static SymbolType GetVectorOrScalar(this ScalarType scalar, int size)
        => size == 1 ? scalar : new VectorType(scalar, size);

    public static int GetElementCount(this SymbolType symbol) => symbol switch
    {
        ScalarType s => 1,
        VectorType v => v.Size,
        MatrixType m => m.Rows * m.Columns,
        _ => throw new NotSupportedException($"Unsupported type for GetElementCount: {symbol}"),
    };
    public static ScalarType GetElementType(this SymbolType symbol) => symbol switch
    {
        ScalarType s => s,
        VectorType v => v.BaseType,
        MatrixType m => m.BaseType,
        _ => throw new NotSupportedException($"Unsupported type for GetElementType: {symbol}"),
    };
    public static SymbolType WithElementType(this SymbolType symbol, ScalarType elementType) => symbol switch
    {
        ScalarType s => elementType,
        VectorType v => v.BaseType == elementType ? v : v with { BaseType = elementType },
        MatrixType m => m.BaseType == elementType ? m : m with { BaseType = elementType },
        _ => throw new NotSupportedException($"Unsupported type for WithElementType: {symbol}"),
    };
    public static bool IsSignedInteger(this SymbolType symbol) => symbol is ScalarType { Type: Scalar.Int or Scalar.Int64 };
    public static bool IsUnsignedInteger(this SymbolType symbol) => symbol is ScalarType { Type: Scalar.UInt or Scalar.UInt64 };
    public static bool IsFloating(this SymbolType symbol) => symbol is ScalarType { Type: Scalar.Half or Scalar.Float or Scalar.Double };
    public static bool IsInteger(this SymbolType symbol) => symbol.IsSignedInteger() || symbol.IsUnsignedInteger();
    public static bool IsNumber(this SymbolType symbol) => symbol.IsInteger() || symbol.IsFloating();
    public static bool IsSigned(this SymbolType symbol) => symbol.IsSignedInteger() || symbol.IsFloating();
    public static bool IsUnsigned(this SymbolType symbol) => symbol.IsUnsignedInteger();
    public static bool IsSignedIntegerVector(this SymbolType symbol)
        => symbol.IsSignedInteger() || symbol is VectorType v && v.BaseType.IsSignedInteger();
    public static bool IsUnsignedIntegerVector(this SymbolType symbol)
        => symbol.IsUnsignedInteger() || symbol is VectorType v && v.BaseType.IsUnsignedInteger();
    public static bool IsIntegerVector(this SymbolType symbol)
        => symbol.IsInteger() || symbol is VectorType v && v.BaseType.IsInteger();
    public static bool IsFloatingVector(this SymbolType symbol)
        => symbol.IsFloating() || symbol is VectorType v && v.BaseType.IsFloating();
    public static bool IsNumberVector(this SymbolType symbol)
        => symbol.IsNumber() || symbol is VectorType v && v.BaseType.IsNumber();
    public static bool IsSignedVector(this SymbolType symbol)
        => symbol.IsSignedIntegerVector() || symbol.IsFloatingVector();
    public static bool IsUnsignedVector(this SymbolType symbol)
        => symbol.IsUnsignedIntegerVector();

    public static bool SameComponentCount(SymbolType left, SymbolType right)
        => (right, left) switch
        {
            (ScalarType l, ScalarType r) => true,
            (VectorType l, ScalarType r) => l.Size == 1,
            (ScalarType l, VectorType r) => r.Size == 1,
            (VectorType l, VectorType r) => l.Size == r.Size,
            (MatrixType l, VectorType r) => l.Columns == 1 && l.Rows == r.Size,
            (VectorType l, MatrixType r) => r.Columns == 1 && r.Rows == l.Size,
            (MatrixType l, MatrixType r) => r.Columns == l.Columns && r.Rows == l.Rows,
            _ => false
        };
    public static bool SameBaseTypeWidth(SymbolType left, SymbolType right)
        => (right, left) switch
        {
            (ScalarType { Type: Scalar.UInt or Scalar.Int or Scalar.Float }, ScalarType { Type: Scalar.UInt or Scalar.Int or Scalar.Float }) => true,
            (ScalarType { Type: Scalar.UInt64 or Scalar.Int64 or Scalar.Double }, ScalarType { Type: Scalar.UInt64 or Scalar.Int64 or Scalar.Double }) => true,
            (VectorType l, ScalarType r) => SameBaseType(l.BaseType, r),
            (ScalarType l, VectorType r) => SameBaseType(l, r.BaseType),
            (VectorType l, VectorType r) => SameBaseType(l.BaseType, r.BaseType),
            (MatrixType l, VectorType r) => SameBaseType(l.BaseType, r.BaseType),
            (VectorType l, MatrixType r) => SameBaseType(l.BaseType, r.BaseType),
            (MatrixType l, MatrixType r) => SameBaseType(l.BaseType, r.BaseType),
            _ => false
        };

    public static bool SameComponentCountAndWidth(SymbolType left, SymbolType right)
        => SameComponentCount(left, right) && SameBaseTypeWidth(left, right);
    public static bool SameBaseType(SymbolType left, SymbolType right)
        => (right, left) switch
        {
            (ScalarType l, ScalarType r) => l == r,
            (VectorType l, ScalarType r) => l.BaseType == r,
            (ScalarType l, VectorType r) => r.BaseType == l,
            (VectorType l, VectorType r) => l.BaseType == r.BaseType,
            (MatrixType l, VectorType r) => l.BaseType == r.BaseType,
            (VectorType l, MatrixType r) => l.BaseType == r.BaseType,
            (MatrixType l, MatrixType r) => l.BaseType == r.BaseType,
            _ => false
        };
    public static bool SameSignage(SymbolType left, SymbolType right)
        => (right, left) switch
        {
            (ScalarType l, ScalarType r) => l.IsInteger() && l.IsInteger(),
            (VectorType l, ScalarType r) => l.BaseType == r,
            (ScalarType l, VectorType r) => r.BaseType == l,
            (VectorType l, VectorType r) => l.BaseType == r.BaseType,
            (MatrixType l, VectorType r) => l.BaseType == r.BaseType,
            (VectorType l, MatrixType r) => l.BaseType == r.BaseType,
            (MatrixType l, MatrixType r) => l.BaseType == r.BaseType,
            _ => false
        };
}
