using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDSL.AST;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Stride.Shaders.Spirv.Building;

partial class SpirvBuilder
{
    public enum AlignmentRules
    {
        /// <summary>
        /// HLSL's cbuffer packing (a member goes into the free space at the end of the member before it, as FXC and DXC place it), except
        /// that a member after an array of structs starts after the array's whole last element (<see cref="CBufferMemberEnd"/>), and a
        /// struct that holds a matrix, or an array of scalars or vectors, at any depth, ends on a 16-byte boundary. SPIRV-Cross can't
        /// translate HLSL's packing of these cases to Metal (MoltenVK). For Direct3D 11, the members of <see cref="CBufferPadding"/>
        /// make FXC place the members of a struct so.
        /// </summary>
        CBuffer,
        /// <summary>std430: 3- and 4-element vectors aligned to 16 bytes.</summary>
        StructuredBuffer,
        /// <summary>
        /// Direct3D's structured buffer layout: everything aligned to its scalar size, nothing padded to 16 bytes
        /// (a <c>float3</c> is 12 bytes). Vulkan reads it with <c>scalarBlockLayout</c>. Only used where it differs from std430
        /// (<see cref="StructuredBufferLayout"/>).
        /// </summary>
        StructuredBufferTight,
    }

    /// <summary>
    /// The layout of a matrix declared without <c>row_major</c> or <c>column_major</c>: <c>row_major</c>, the memory order of
    /// <see cref="System.Numerics.Matrix4x4"/> and Stride's <c>Matrix</c>, so C# data is copied to buffers as it is.
    /// </summary>
    public const TypeModifier DefaultMatrixLayout = TypeModifier.RowMajor;

    /// <summary>The layout of a matrix declared with <paramref name="typeModifier"/>: <see cref="DefaultMatrixLayout"/> when it names none.</summary>
    public static TypeModifier MatrixLayout(TypeModifier typeModifier)
        => typeModifier is TypeModifier.RowMajor or TypeModifier.ColumnMajor ? typeModifier : DefaultMatrixLayout;

    /// <summary>
    /// The SPIR-V decoration of a matrix declared with <paramref name="typeModifier"/>. SPIR-V and HLSL name it the opposite
    /// way (a HLSL row is a SPIR-V column): HLSL <c>row_major</c> is SPIR-V <c>ColMajor</c>.
    /// </summary>
    public static Specification.Decoration MatrixLayoutDecoration(TypeModifier typeModifier)
        => MatrixLayout(typeModifier) == TypeModifier.RowMajor ? Specification.Decoration.ColMajor : Specification.Decoration.RowMajor;

    public static (int Size, int Alignment) TypeSizeInBuffer(SymbolType symbol, TypeModifier typeModifier, AlignmentRules alignmentRules)
    {
        // Helper to multiply size without changing alignment
        static (int Size, int Alignment) MultiplySize((int Size, int Alignment) current, int count) => (current.Size * count, current.Alignment);

        static (int Size, int Alignment) Array(ArrayType a, TypeModifier typeModifier, AlignmentRules alignmentRules)
        {
            var element = TypeSizeInBuffer(a.BaseType, typeModifier, alignmentRules);
            return alignmentRules switch
            {
                // HLSL array size: last element is not padded to stride
                AlignmentRules.CBuffer => ((element.Size + 15) / 16 * 16 * (a.Size - 1) + element.Size, 16),
                // The elements are at the ArrayStride of the decorations
                AlignmentRules.StructuredBuffer or AlignmentRules.StructuredBufferTight => (StorageBufferArrayStride(a.BaseType, typeModifier, alignmentRules) * a.Size, element.Alignment),
                _ => throw new NotSupportedException($"Unsupported AlignmentRules value: {alignmentRules}"),
            };
        }
        return (symbol) switch
        {
            ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Float or Scalar.Boolean } => (4, 4),
            ScalarType { Type: Scalar.Int64 or Scalar.UInt64 or Scalar.Double } => (8, 8),
            StructuredType s => StructSizeInBuffer(s, alignmentRules),
            // StructuredBuffer uses std430 vector alignment (2×scalar for vec2, 4×scalar for vec3/vec4)
            // to satisfy Vulkan's relaxed block layout rule that a vector must not straddle a
            // 16-byte boundary. CBuffer keeps scalar alignment — ComputeBufferOffset handles the
            // "vector crossing 16-byte boundary" bump separately for that path.
            VectorType v when alignmentRules == AlignmentRules.StructuredBuffer
                => (TypeSizeInBuffer(v.BaseType, typeModifier, alignmentRules).Size * v.Size,
                    TypeSizeInBuffer(v.BaseType, typeModifier, alignmentRules).Alignment * (v.Size == 2 ? 2 : 4)),
            VectorType v => MultiplySize(TypeSizeInBuffer(v.BaseType, typeModifier, alignmentRules), v.Size),
            // Note: this is HLSL-style so Rows/Columns meaning is swapped
            // StructuredBuffer uses std430 strict matrix layout: each column (ColumnMajor) or row
            // (RowMajor) is padded to its std430 base alignment, matching how the Vulkan validator
            // expects matrix layout under relaxed block layout.
            MatrixType m when alignmentRules == AlignmentRules.StructuredBuffer
                => StructuredBufferMatrixSize(m, typeModifier),
            // Tight: the matrix vectors follow each other with no padding
            MatrixType m when alignmentRules == AlignmentRules.StructuredBufferTight
                => (MatrixStride(m, typeModifier, alignmentRules) * MatrixLayoutVectors(m, typeModifier).Count, TypeSizeInBuffer(m.BaseType, typeModifier, alignmentRules).Alignment),
            MatrixType m when MatrixLayout(typeModifier) == TypeModifier.ColumnMajor
                => MultiplySize(TypeSizeInBuffer(m.BaseType, typeModifier, alignmentRules), (4 * (m.Rows - 1)) + m.Columns),
            MatrixType m
                => MultiplySize(TypeSizeInBuffer(m.BaseType, typeModifier, alignmentRules), (4 * (m.Columns - 1)) + m.Rows),
            ArrayType a => Array(a, typeModifier, alignmentRules),
            _ => throw new NotSupportedException($"Unsupported type for buffer layout: {symbol}"),
        };
    }

    /// <summary>
    /// The vectors a matrix is stored as in a buffer, as its layout decoration says (<see cref="MatrixLayoutDecoration"/>):
    /// HLSL <c>row_major</c> (the default) is SPIR-V <c>ColMajor</c>, <c>Columns</c> vectors of <c>Rows</c> elements;
    /// HLSL <c>column_major</c> is SPIR-V <c>RowMajor</c>, <c>Rows</c> vectors of <c>Columns</c> elements.
    /// (A HLSL row is a SPIR-V column, so <c>Columns</c> counts the HLSL rows.)
    /// </summary>
    public static (int VectorSize, int Count) MatrixLayoutVectors(MatrixType m, TypeModifier typeModifier)
        => MatrixLayout(typeModifier) == TypeModifier.RowMajor ? (m.Rows, m.Columns) : (m.Columns, m.Rows);

    /// <summary>
    /// The <c>MatrixStride</c> decoration of a matrix in a buffer: a float4 register in a cbuffer, the std430 stride of
    /// its vectors in a structured buffer.
    /// </summary>
    public static int MatrixStride(MatrixType m, TypeModifier typeModifier, AlignmentRules alignmentRules) => alignmentRules switch
    {
        AlignmentRules.CBuffer => 16,
        AlignmentRules.StructuredBufferTight => TypeSizeInBuffer(m.BaseType, typeModifier, alignmentRules).Size * MatrixLayoutVectors(m, typeModifier).VectorSize,
        _ => StorageBufferArrayStride(new VectorType(m.BaseType, MatrixLayoutVectors(m, typeModifier).VectorSize)),
    };

    /// <summary>
    /// Computes std430 size and alignment for a matrix in a StorageBuffer: its vectors (<see cref="MatrixLayoutVectors"/>),
    /// each at its std430 base-alignment stride, so non-square matrices get trailing padding on the short axis.
    /// </summary>
    private static (int Size, int Alignment) StructuredBufferMatrixSize(MatrixType m, TypeModifier typeModifier)
    {
        var (vecDim, vecCount) = MatrixLayoutVectors(m, typeModifier);
        var vecAlignment = StorageBufferBaseAlignment(new VectorType(m.BaseType, vecDim));
        return (MatrixStride(m, typeModifier, AlignmentRules.StructuredBuffer) * vecCount, vecAlignment);
    }

    private static (int, int) StructSizeInBuffer(StructuredType s, AlignmentRules alignmentRules)
    {
        // A struct starts a new float4 register in a cbuffer
        var alignment = alignmentRules == AlignmentRules.CBuffer
            ? 16
            : s.Members.Aggregate(0, (max, member) => Math.Max(max, TypeSizeInBuffer(member.Type, member.TypeModifier, alignmentRules).Alignment));
        var size = StructLayout(s, alignmentRules).Size;
        // std430 rounds a struct up to its alignment; Direct3D's tight layout puts the next member right after it
        if (alignmentRules == AlignmentRules.StructuredBuffer && alignment > 0)
            size = (size + alignment - 1) / alignment * alignment;
        return (size, alignment);
    }

    /// <summary>
    /// The size of a struct laid out with <paramref name="alignmentRules"/>, and the offsets of its members.
    /// </summary>
    public static (int Size, int[] Offsets) StructLayout(StructuredType s, AlignmentRules alignmentRules)
    {
        var offset = 0;
        var offsets = new int[s.Members.Count];
        for (var i = 0; i < s.Members.Count; i++)
        {
            var member = s.Members[i];
            var size = ComputeBufferOffset(member.Type, member.TypeModifier, ref offset, alignmentRules).Size;
            offsets[i] = offset;
            offset = alignmentRules == AlignmentRules.CBuffer ? CBufferMemberEnd(member.Type, offset, size) : offset + size;
        }
        if (alignmentRules == AlignmentRules.CBuffer && IsAlignedTo16InMetal(s))
            offset = (offset + 15) / 16 * 16;
        return (offset, offsets);
    }

    // Metal aligns a matrix, and an array of scalars or vectors (whose elements are padded to 16 bytes), to 16 bytes, and so a struct
    // that holds one: its size is a multiple of 16
    static bool IsAlignedTo16InMetal(SymbolType type) => type switch
    {
        MatrixType => true,
        ArrayType a => a.BaseType is ScalarType or VectorType || IsAlignedTo16InMetal(a.BaseType),
        StructuredType s => s.Members.Any(member => IsAlignedTo16InMetal(member.Type)),
        _ => false,
    };

    /// <summary>
    /// The members a struct of a cbuffer gets for Direct3D 11, so that FXC places its members at the offsets of <see cref="StructLayout"/>:
    /// before a member, a float, float2 or float3 that fills the free space where HLSL would pack it.
    /// </summary>
    /// <remarks>
    /// The padding is in the struct that holds the member which needs it: HLSL ends a struct after its last member, so the struct
    /// that holds it pads after it. A padding never crosses a 16-byte boundary: it ends where the next member can start.
    /// </remarks>
    /// <returns>The index of the member each padding goes before, its offset and its size in bytes.</returns>
    public static List<(int Before, int Offset, int Size)> CBufferPadding(StructuredType s)
    {
        var offsets = StructLayout(s, AlignmentRules.CBuffer).Offsets;
        var padding = new List<(int Before, int Offset, int Size)>();
        for (var i = 1; i < s.Members.Count; i++)
        {
            var member = s.Members[i - 1];
            var hlslEnd = offsets[i - 1] + HlslSize(member.Type, member.TypeModifier);
            var end = CBufferMemberEnd(member.Type, offsets[i - 1], TypeSizeInBuffer(member.Type, member.TypeModifier, AlignmentRules.CBuffer).Size);
            if (end > hlslEnd)
                padding.Add((i, hlslEnd, end - hlslEnd));
        }
        return padding;
    }

    // The size HLSL gives a type in a cbuffer, with the padding of its structs: a struct ends after its last member
    static int HlslSize(SymbolType type, TypeModifier typeModifier) => type switch
    {
        StructuredType { Members.Count: 0 } => 0,
        StructuredType s => StructLayout(s, AlignmentRules.CBuffer).Offsets[^1] + HlslSize(s.Members[^1].Type, s.Members[^1].TypeModifier),
        ArrayType a => (TypeSizeInBuffer(a.BaseType, typeModifier, AlignmentRules.CBuffer).Size + 15) / 16 * 16 * (a.Size - 1) + HlslSize(a.BaseType, typeModifier),
        _ => TypeSizeInBuffer(type, typeModifier, AlignmentRules.CBuffer).Size,
    };

    /// <summary>
    /// The offset after a cbuffer member, where the next member can start: after the whole last element of an array of structs,
    /// else right after the member, where HLSL packs the next one. See <see cref="AlignmentRules.CBuffer"/>.
    /// </summary>
    public static int CBufferMemberEnd(SymbolType type, int offset, int size)
    {
        var elementType = type;
        while (elementType is ArrayType a)
            elementType = a.BaseType;
        // An array in a cbuffer starts a float4 register, and so does each of its elements
        return type is ArrayType && elementType is StructuredType ? offset + (size + 15) / 16 * 16 : offset + size;
    }

    //
    // Computes the size of a member type, including its alignment and array size.
    // It does so recursively for structs, and handles different parameter classes.
    //
    public static (int Size, int Alignment) ComputeBufferOffset(SymbolType type, TypeModifier typeModifier, ref int constantBufferOffset, AlignmentRules alignmentRules)
    {
        (var size, var alignment) = TypeSizeInBuffer(type, typeModifier, alignmentRules);

        // Align to float4 if it is bigger than leftover space in current float4
        if (alignmentRules == AlignmentRules.CBuffer)
        {
            if (constantBufferOffset / 16 != (constantBufferOffset + size - 1) / 16)
                alignment = 16;
        }

        // Align offset and store it as member offset
        constantBufferOffset = (constantBufferOffset + alignment - 1) / alignment * alignment;

        return (size, alignment);
    }

    /// <summary>
    /// Computes the std430 base alignment of a type as required by Vulkan's storage buffer layout
    /// (vec2 → 2×scalar, vec3/vec4 → 4×scalar, struct → max member alignment). Used to round the
    /// ArrayStride of a [RW]StructuredBuffer element type so the SPIR-V validates under relaxed
    /// block layout. Relaxed rules allow scalar-aligned offsets for vector members, but an array
    /// of structs still needs its stride aligned to the struct's base alignment.
    /// </summary>
    public static int StorageBufferBaseAlignment(SymbolType type, TypeModifier typeModifier = TypeModifier.None) => type switch
    {
        ScalarType { Type: Scalar.Int or Scalar.UInt or Scalar.Float or Scalar.Boolean or Scalar.Half } => 4,
        ScalarType { Type: Scalar.Int64 or Scalar.UInt64 or Scalar.Double } => 8,
        VectorType { Size: 2, BaseType: var bt } => 2 * StorageBufferBaseAlignment(bt),
        VectorType { Size: 3 or 4, BaseType: var bt } => 4 * StorageBufferBaseAlignment(bt),
        MatrixType m => StorageBufferBaseAlignment(new VectorType(m.BaseType, MatrixLayoutVectors(m, typeModifier).VectorSize)),
        ArrayType a => StorageBufferBaseAlignment(a.BaseType, typeModifier),
        StructuredType s => MaxMemberAlignment(s),
        _ => throw new NotSupportedException($"Unsupported type for storage buffer alignment: {type}"),
    };

    static int MaxMemberAlignment(StructuredType s)
    {
        var max = 4;
        foreach (var member in s.Members)
            max = Math.Max(max, StorageBufferBaseAlignment(member.Type, member.TypeModifier));
        return max;
    }

    /// <summary>
    /// Returns the ArrayStride required for <paramref name="elementType"/> when used as the element
    /// of a [RW]StructuredBuffer's runtime array. The value is the packed size (via
    /// <see cref="TypeSizeInBuffer"/>) rounded up to the type's std430 base alignment, so that the
    /// emitted SPIR-V validates under relaxed block layout.
    /// </summary>
    public static int StorageBufferArrayStride(SymbolType elementType, TypeModifier typeModifier = TypeModifier.None, AlignmentRules alignmentRules = AlignmentRules.StructuredBuffer)
    {
        var (size, tightAlignment) = TypeSizeInBuffer(elementType, typeModifier, alignmentRules);
        var alignment = alignmentRules == AlignmentRules.StructuredBufferTight ? tightAlignment : StorageBufferBaseAlignment(elementType, typeModifier);
        return (size + alignment - 1) / alignment * alignment;
    }

    /// <summary>
    /// The layout of a structured buffer's elements: std430, unless it places a component elsewhere than Direct3D does
    /// (3-element vectors, sizes that are not a multiple of 16...): then Direct3D's tight layout, so the same CPU data reads the same.
    /// </summary>
    public static AlignmentRules StructuredBufferLayout(SymbolType elementType)
    {
        var std430 = new List<int>();
        var tight = new List<int>();
        ComponentOffsets(elementType, TypeModifier.None, AlignmentRules.StructuredBuffer, 0, std430);
        ComponentOffsets(elementType, TypeModifier.None, AlignmentRules.StructuredBufferTight, 0, tight);
        return std430.SequenceEqual(tight) && StorageBufferArrayStride(elementType) == StorageBufferArrayStride(elementType, TypeModifier.None, AlignmentRules.StructuredBufferTight)
            ? AlignmentRules.StructuredBuffer
            : AlignmentRules.StructuredBufferTight;
    }

    // The byte offset of every scalar of a value laid out with these rules, as the decorations place it
    // (struct members as ShaderMixer.StructLayout, arrays at StorageBufferArrayStride)
    static void ComponentOffsets(SymbolType type, TypeModifier typeModifier, AlignmentRules alignmentRules, int offset, List<int> offsets)
    {
        switch (type)
        {
            case ScalarType:
                offsets.Add(offset);
                break;
            case VectorType v:
                var scalarSize = TypeSizeInBuffer(v.BaseType, typeModifier, alignmentRules).Size;
                for (var i = 0; i < v.Size; i++)
                    offsets.Add(offset + i * scalarSize);
                break;
            case MatrixType m:
                var (vectorSize, count) = MatrixLayoutVectors(m, typeModifier);
                var matrixStride = MatrixStride(m, typeModifier, alignmentRules);
                for (var i = 0; i < count; i++)
                    ComponentOffsets(new VectorType(m.BaseType, vectorSize), typeModifier, alignmentRules, offset + i * matrixStride, offsets);
                break;
            case ArrayType a:
                var arrayStride = StorageBufferArrayStride(a.BaseType, typeModifier, alignmentRules);
                for (var i = 0; i < a.Size; i++)
                    ComponentOffsets(a.BaseType, typeModifier, alignmentRules, offset + i * arrayStride, offsets);
                break;
            case StructuredType s:
                var memberOffsets = StructLayout(s, alignmentRules).Offsets;
                for (var i = 0; i < s.Members.Count; i++)
                    ComponentOffsets(s.Members[i].Type, s.Members[i].TypeModifier, alignmentRules, offset + memberOffsets[i], offsets);
                break;
            default:
                throw new NotSupportedException($"Unsupported type for structured buffer layout: {type}");
        }
    }
}
