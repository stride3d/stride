using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Spirv;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using static Stride.Shaders.Spirv.Specification;
using StorageClass = Stride.Shaders.Spirv.Specification.StorageClass;

namespace Stride.Shaders.Compilers.SDSL;

public partial class ShaderMixer
{
    private LayoutTypes layoutTypes = new();

    /// <summary>
    /// The struct and array types laid out for buffers, by <see cref="LayoutType"/>.
    /// </summary>
    private sealed class LayoutTypes
    {
        /// <summary>The layouts of each type: its size (the stride of an array), its offsets and its members (the element of an array), and the type laid out so.</summary>
        public readonly Dictionary<int, List<(int Size, int[] Offsets, int[] Members, int TypeId)>> Variants = new();

        /// <summary>The type laid out for a type in a storage class: a storage class of buffers has one layout rule for a given type.</summary>
        public readonly Dictionary<(StorageClass StorageClass, int TypeId), int> ByStorageClass = new();

        /// <summary>The types added for a layout, with the type they lay out.</summary>
        public readonly Dictionary<int, int> Added = new();

        /// <summary>The uint types that store bool types in buffers (<see cref="BoolStorageType"/>), with their constants 0 and 1.</summary>
        public readonly Dictionary<int, (int Zero, int One)> BoolStorage = new();

        /// <summary>The struct types with padding members (<see cref="AddCBufferPadding"/>).</summary>
        public readonly Dictionary<int, StructPadding> Padding = new();

        /// <summary>The zero constant of each type of padding member.</summary>
        public readonly Dictionary<int, int> PaddingZero = new();

        /// <summary>
        /// The structured buffer layouts of the struct types with padding members, which leave them out, with the constant of each member index.
        /// </summary>
        public readonly Dictionary<int, (StructPadding Padding, int[] IndexConstants)> Unpadded = new();

        /// <summary>The types and constants that <see cref="UseLayoutTypes"/> declares before the others, as types declared before them use them.</summary>
        public readonly HashSet<int> DeclaredFirst = new();

        public HashSet<int>? WithoutLayout;
    }

    /// <summary>
    /// Returns the id of the type laid out with <paramref name="alignmentRules"/>, and writes its layout decorations once.
    /// </summary>
    private int LayoutType(SpirvContext context, SymbolType symbolType, TypeModifier typeModifier, SpirvBuilder.AlignmentRules alignmentRules)
    {
        var typeId = context.Types[symbolType];
        int size;
        int[] offsets, members, declaredMembers, memberIndices = [];
        StructPadding? padding = null;
        switch (symbolType)
        {
            case ArrayType a:
                members = [LayoutType(context, a.BaseType, typeModifier, alignmentRules)];
                declaredMembers = [context.Types[a.BaseType]];
                size = ArrayStride(a, typeModifier, alignmentRules);
                offsets = [];
                break;
            case StructType s:
                members = s.Members.Select(member => LayoutType(context, member.Type, member.TypeModifier, alignmentRules)).ToArray();
                declaredMembers = s.Members.Select(member => context.Types[member.Type]).ToArray();
                (size, offsets) = SpirvBuilder.StructLayout(s, alignmentRules);
                memberIndices = Enumerable.Range(0, s.Members.Count).ToArray();
                if (layoutTypes.Padding.TryGetValue(typeId, out padding))
                {
                    declaredMembers = padding.WithPadding(declaredMembers);
                    // A structured buffer leaves the padding out: its layout would move the members after it
                    if (alignmentRules == SpirvBuilder.AlignmentRules.CBuffer)
                    {
                        members = padding.WithPadding(members);
                        offsets = padding.WithPadding(offsets, offsets: true);
                        memberIndices = padding.MemberIndices;
                    }
                }
                break;
            case ScalarType { Type: Scalar.Boolean }:
            case VectorType { BaseType.Type: Scalar.Boolean }:
                return BoolStorageType(context, symbolType, alignmentRules);
            case VectorType:
            case MatrixType:
            case ScalarType:
                return typeId;
            default:
                throw new NotImplementedException($"Type {symbolType} not implemented");
        }

        var variants = layoutTypes.Variants.TryGetValue(typeId, out var list) ? list : layoutTypes.Variants[typeId] = [];
        var laidOutId = -1;
        foreach (var variant in variants)
        {
            // Two rules can lay a type out the same (std430 and the tight layout often do)
            if (variant.Size == size && variant.Offsets.AsSpan().SequenceEqual(offsets) && variant.Members.AsSpan().SequenceEqual(members))
                laidOutId = variant.TypeId;
        }
        if (laidOutId == -1)
        {
            // The first layout of a struct or array keeps its id, unless a variable without layout holds it; each other layout is a new type
            layoutTypes.WithoutLayout ??= TypesWithoutLayout(context.GetBuffer());
            var ownLayout = !layoutTypes.WithoutLayout.Contains(typeId) && members.AsSpan().SequenceEqual(declaredMembers) && variants.All(x => x.TypeId != typeId);
            laidOutId = ownLayout ? typeId : context.Bound++;
            if (symbolType is StructType s)
            {
                if (!ownLayout)
                {
                    context.Add(new OpTypeStruct(laidOutId, [.. members]));
                    context.Add(new OpName(laidOutId, s.ToId()));
                    for (int i = 0; i < s.Members.Count; ++i)
                        context.Add(new OpMemberName(laidOutId, memberIndices[i], s.Members[i].Name));
                }
                for (int i = 0; i < s.Members.Count; ++i)
                    DecorateMember(context, laidOutId, memberIndices[i], offsets[memberIndices[i]], s.Members[i].Type, s.Members[i].TypeModifier, alignmentRules, declaredMatrixLayout: ownLayout);
                if (padding != null && members.Length > s.Members.Count)
                {
                    foreach (var x in padding.Padding)
                    {
                        if (!ownLayout)
                            context.Add(new OpMemberName(laidOutId, x.Index, x.Name));
                        context.Add(new OpMemberDecorate(laidOutId, x.Index, Decoration.Offset, [x.Offset]));
                    }
                }
                else if (padding != null)
                    layoutTypes.Unpadded[laidOutId] = (padding, Enumerable.Range(0, s.Members.Count).Select(i => context.CompileConstant(i).Id).ToArray());
            }
            else
            {
                if (!ownLayout)
                    context.Add(new OpTypeArray(laidOutId, members[0], ArrayLength(context, typeId)));
                context.Add(new OpDecorate(laidOutId, Decoration.ArrayStride, [size]));
            }
            if (!ownLayout)
            {
                layoutTypes.Added[laidOutId] = typeId;
                context.ReverseTypes[laidOutId] = symbolType;
            }
            variants.Add((size, offsets, members, laidOutId));
        }

        var storageClass = StorageClassOf(alignmentRules);
        if (layoutTypes.ByStorageClass.TryGetValue((storageClass, typeId), out var other) && other != laidOutId)
            throw new InvalidOperationException($"Using type {symbolType.ToId()} with two layouts in storage class {storageClass}");
        layoutTypes.ByStorageClass[(storageClass, typeId)] = laidOutId;

        return laidOutId;
    }

    /// <summary>
    /// Returns the id of the uint type that stores a bool or bool vector type in buffers: SPIR-V gives a bool no size in memory,
    /// so each component takes 32 bits there, 1 for true and 0 for false, as in HLSL. <see cref="UseLayoutTypes"/> converts the values.
    /// </summary>
    private int BoolStorageType(SpirvContext context, SymbolType boolType, SpirvBuilder.AlignmentRules alignmentRules)
    {
        // An access chain to a component of a vector gives a pointer to the component type
        if (boolType is VectorType { BaseType: var component })
            BoolStorageType(context, component, alignmentRules);

        SymbolType uintType = boolType is VectorType v ? new VectorType(ScalarType.UInt, v.Size) : ScalarType.UInt;
        var uintTypeId = context.GetOrRegister(uintType);
        if (!layoutTypes.BoolStorage.ContainsKey(uintTypeId))
        {
            // Declared now: the module's types and constants are complete when UseLayoutTypes converts the values
            var (zero, one) = (context.CompileConstant(0u), context.CompileConstant(1u));
            if (uintType is VectorType vector)
                (zero, one) = (context.CreateConstantCompositeRepeat(vector, zero, vector.Size), context.CreateConstantCompositeRepeat(vector, one, vector.Size));
            layoutTypes.BoolStorage.Add(uintTypeId, (zero.Id, one.Id));
        }
        layoutTypes.ByStorageClass[(StorageClassOf(alignmentRules), context.GetOrRegister(boolType))] = uintTypeId;
        return uintTypeId;
    }

    private static StorageClass StorageClassOf(SpirvBuilder.AlignmentRules alignmentRules)
        => alignmentRules == SpirvBuilder.AlignmentRules.CBuffer ? StorageClass.Uniform : StorageClass.StorageBuffer;

    private static int ArrayLength(SpirvContext context, int arrayTypeId)
    {
        foreach (var i in context)
        {
            if (i.Op == Op.OpTypeArray && i.Words[1] == arrayTypeId)
                return i.Words[3];
        }
        throw new InvalidOperationException($"Array type {arrayTypeId} is not declared");
    }

    private static int ArrayStride(ArrayType a, TypeModifier typeModifier, SpirvBuilder.AlignmentRules alignmentRules) => alignmentRules switch
    {
        SpirvBuilder.AlignmentRules.CBuffer => (SpirvBuilder.TypeSizeInBuffer(a.BaseType, typeModifier, alignmentRules).Size + 15) / 16 * 16,
        SpirvBuilder.AlignmentRules.StructuredBuffer or SpirvBuilder.AlignmentRules.StructuredBufferTight => SpirvBuilder.StorageBufferArrayStride(a.BaseType, typeModifier, alignmentRules),
        _ => throw new NotSupportedException($"Unsupported alignment rules: {alignmentRules}"),
    };

    /// <summary>
    /// The struct and array types that variables without a layout hold, directly or as members and elements.
    /// </summary>
    private static HashSet<int> TypesWithoutLayout(SpirvBuffer buffer)
    {
        var contents = new Dictionary<int, int[]>();
        var pointees = new List<int>();
        foreach (var i in buffer)
        {
            var words = i.Words;
            switch (i.Op)
            {
                case Op.OpTypeStruct:
                    contents[words[1]] = words[2..].ToArray();
                    break;
                case Op.OpTypeArray:
                    contents[words[1]] = [words[2]];
                    break;
                case Op.OpTypePointer when !HasExplicitLayout((StorageClass)words[2]):
                    pointees.Add(words[3]);
                    break;
            }
        }

        var withoutLayout = new HashSet<int>();
        void Mark(int typeId)
        {
            if (contents.TryGetValue(typeId, out var members) && withoutLayout.Add(typeId))
            {
                foreach (var member in members)
                    Mark(member);
            }
        }
        foreach (var pointee in pointees)
            Mark(pointee);
        return withoutLayout;
    }

    /// <summary>
    /// The element stride of a structured buffer, and a matrix element's stride, were written with std430 when the class compiled
    /// (<c>SpirvContext.RegisterStructuredBufferType</c>): rewrites them for the tight layout.
    /// </summary>
    private static void UseTightLayout(SpirvContext context, StructuredBufferType structuredBufferType)
    {
        const SpirvBuilder.AlignmentRules tight = SpirvBuilder.AlignmentRules.StructuredBufferTight;
        var blockId = context.Types[structuredBufferType];
        var runtimeArrayId = -1;
        foreach (var i in context)
        {
            if (i.Op == Op.OpTypeStruct && (OpTypeStruct)i is { } typeStruct && typeStruct.ResultId == blockId)
                runtimeArrayId = typeStruct.MemberTypes.Words[0];
        }

        foreach (var i in context)
        {
            if (i.Op == Op.OpDecorate && (OpDecorate)i is { Decoration: Decoration.ArrayStride } decorate && decorate.Target == runtimeArrayId)
                i.Buffer.Replace(i.Index, new OpDecorate(runtimeArrayId, Decoration.ArrayStride, [SpirvBuilder.StorageBufferArrayStride(structuredBufferType.BaseType, TypeModifier.None, tight)]));
            else if (i.Op == Op.OpMemberDecorate && (OpMemberDecorate)i is { Decoration: Decoration.MatrixStride } memberDecorate && memberDecorate.StructureType == blockId
                && structuredBufferType.BaseType is MatrixType m)
                i.Buffer.Replace(i.Index, new OpMemberDecorate(blockId, 0, Decoration.MatrixStride, [SpirvBuilder.MatrixStride(m, TypeModifier.None, tight)]));
        }
    }
}
