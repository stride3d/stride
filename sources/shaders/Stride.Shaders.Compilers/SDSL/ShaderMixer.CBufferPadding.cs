// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Core;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Compilers.SDSL;

public partial class ShaderMixer
{
    /// <summary>
    /// The members added to a struct type so that HLSL places its members at their cbuffer offsets (<see cref="SpirvBuilder.CBufferPadding"/>).
    /// </summary>
    /// <param name="MemberIndices">The index in the SPIR-V type of each member of the struct.</param>
    /// <param name="Padding">Each padding member: its index in the SPIR-V type, its type, its offset in a cbuffer and its name.</param>
    /// <param name="IndexConstants">The constant of the index in the SPIR-V type of each member of the struct, for access chains.</param>
    private sealed record StructPadding(int[] MemberIndices, List<(int Index, int TypeId, int Offset, string Name)> Padding, int[] IndexConstants)
    {
        /// <summary>The member types (or offsets) of the SPIR-V type, from those of the struct's members.</summary>
        public int[] WithPadding(int[] values, bool offsets = false)
        {
            var members = new int[MemberIndices.Length + Padding.Count];
            for (var i = 0; i < values.Length; i++)
                members[MemberIndices[i]] = values[i];
            foreach (var padding in Padding)
                members[padding.Index] = offsets ? padding.Offset : padding.TypeId;
            return members;
        }
    }

    /// <summary>
    /// Adds the padding members of <see cref="SpirvBuilder.CBufferPadding"/> to the struct types that cbuffers hold, at any depth,
    /// and moves the member indices of the code that uses them (<see cref="Options.CBufferStructPadding"/>). Outside cbuffers the struct
    /// type keeps them, so that a copy from a cbuffer needs no conversion; only the structured buffer layouts leave them out
    /// (<see cref="LayoutType"/>), as they would move the members after them.
    /// </summary>
    private void AddCBufferPadding(SpirvContext context, SpirvBuffer temp)
    {
        var cbufferStructs = new Dictionary<int, StructType>();
        void Collect(SymbolType type)
        {
            if (type is ArrayType a)
                Collect(a.BaseType);
            else if (type is StructType s && cbufferStructs.TryAdd(context.Types[s], s))
            {
                foreach (var member in s.Members)
                    Collect(member.Type);
            }
        }
        foreach (var i in temp)
        {
            if (i.Op == Op.OpVariableSDSL && (OpVariableSDSL)i is { StorageClass: StorageClass.Uniform } variable
                && context.ReverseTypes[variable.ResultType] is PointerType { BaseType: StructuredType cbuffer })
            {
                foreach (var member in cbuffer.Members)
                    Collect(member.Type);
            }
        }

        var padded = new Dictionary<int, StructPadding>();
        foreach (var (typeId, s) in cbufferStructs)
        {
            var padding = SpirvBuilder.CBufferPadding(s);
            if (padding.Count == 0)
                continue;

            var names = s.Members.Select(member => member.Name).ToHashSet();
            var memberIndices = new int[s.Members.Count];
            var added = new List<(int Index, int TypeId, int Offset, string Name)>();
            var index = 0;
            foreach (var (before, offset, size) in padding)
            {
                while (index - added.Count < before)
                {
                    memberIndices[index - added.Count] = index;
                    index++;
                }
                SymbolType paddingType = size == 4 ? ScalarType.Float : new VectorType(ScalarType.Float, size / 4);
                var name = Enumerable.Range(added.Count, names.Count + 1).Select(n => $"_padding{n}").First(names.Add);
                added.Add((index++, context.GetOrRegister(paddingType), offset, name));
                layoutTypes.PaddingZero.TryAdd(added[^1].TypeId, 0);
            }
            for (; index - added.Count < s.Members.Count; index++)
                memberIndices[index - added.Count] = index;

            padded[typeId] = new(memberIndices, added, memberIndices.Select(i => context.CompileConstant(i).Id).ToArray());
        }
        if (padded.Count == 0)
            return;

        // The zero value of each padding type, for the struct values the code builds. The struct types are declared before
        // these types and constants can be: UseLayoutTypes declares them first.
        var zero = context.CompileConstant(0.0f);
        layoutTypes.DeclaredFirst.UnionWith([context.GetOrRegister(ScalarType.Float), zero.Id]);
        foreach (var paddingType in layoutTypes.PaddingZero.Keys.ToList())
        {
            layoutTypes.PaddingZero[paddingType] = context.ReverseTypes[paddingType] is VectorType vector
                ? context.CreateConstantCompositeRepeat(vector, zero, vector.Size).Id
                : zero.Id;
            layoutTypes.DeclaredFirst.UnionWith([paddingType, layoutTypes.PaddingZero[paddingType]]);
        }

        var structMembers = new Dictionary<int, int[]>();
        var elements = new Dictionary<int, int>();
        var pointees = new Dictionary<int, int>();
        var valueTypes = new Dictionary<int, int>();
        var constants = new Dictionary<int, int>();
        foreach (var buffer in (SpirvBuffer[])[context.GetBuffer(), temp])
        {
            for (var index = 0; index < buffer.Count; index++)
            {
                var words = buffer.GetWords(index);
                switch ((Op)(words[0] & 0xFFFF))
                {
                    case Op.OpTypeStruct:
                        structMembers[words[1]] = words[2..].ToArray();
                        break;
                    case Op.OpTypeArray:
                    case Op.OpTypeRuntimeArray:
                        elements[words[1]] = words[2];
                        break;
                    case Op.OpTypePointer:
                        pointees[words[1]] = words[3];
                        break;
                    case Op.OpConstant when words.Length == 4:
                        constants[words[2]] = words[3];
                        break;
                }
                if (buffer[index].Data is { IdResultType: int resultType, IdResult: int resultId })
                    valueTypes[resultId] = resultType;
            }
        }

        // Moves the member indices of a chain of indices into a value of this type: constants (access chains) or literals
        void MoveIndices(int type, Span<int> indices, bool literals)
        {
            foreach (ref var index in indices)
            {
                var member = literals ? index : constants.GetValueOrDefault(index, -1);
                if (padded.TryGetValue(type, out var padding))
                {
                    type = structMembers[type][member];
                    index = literals ? padding.MemberIndices[member] : padding.IndexConstants[member];
                }
                else if (structMembers.TryGetValue(type, out var members))
                    type = members[member];
                else if (!elements.TryGetValue(type, out type))
                    return;
            }
        }

        foreach (var buffer in (SpirvBuffer[])[context.GetBuffer(), temp])
        {
            for (var index = 0; index < buffer.Count; index++)
            {
                var words = buffer.GetWords(index);
                var op = (Op)(words[0] & 0xFFFF);
                switch (op)
                {
                    case Op.OpAccessChain or Op.OpInBoundsAccessChain:
                        MoveIndices(pointees[valueTypes[words[3]]], words[4..], literals: false);
                        break;
                    case Op.OpPtrAccessChain or Op.OpInBoundsPtrAccessChain:
                        MoveIndices(pointees[valueTypes[words[3]]], words[5..], literals: false);
                        break;
                    case Op.OpCompositeExtract:
                        MoveIndices(valueTypes[words[3]], words[4..], literals: true);
                        break;
                    case Op.OpCompositeInsert:
                        MoveIndices(valueTypes[words[4]], words[5..], literals: true);
                        break;
                    case Op.OpMemberName or Op.OpMemberDecorate or Op.OpMemberDecorateString when padded.TryGetValue(words[1], out var padding):
                        words[2] = padding.MemberIndices[words[2]];
                        break;
                    case Op.OpTypeStruct when padded.TryGetValue(words[1], out var padding):
                        buffer.Replace(index, Instruction(op, [words[1], .. padding.WithPadding(words[2..].ToArray())]));
                        break;
                    case Op.OpCompositeConstruct or Op.OpConstantComposite or Op.OpSpecConstantComposite when padded.TryGetValue(words[1], out var padding):
                        var constituents = padding.WithPadding(words[3..].ToArray());
                        foreach (var x in padding.Padding)
                            constituents[x.Index] = layoutTypes.PaddingZero[x.TypeId];
                        buffer.Replace(index, Instruction(op, [words[1], words[2], .. constituents]));
                        break;
                }
            }
        }

        foreach (var (typeId, padding) in padded)
        {
            foreach (var x in padding.Padding)
                context.Add(new OpMemberName(typeId, x.Index, x.Name));
            layoutTypes.Padding[typeId] = padding;
        }
    }

    private static OpData Instruction(Op op, int[] operands)
        => new(((int[])[(int)op | ((operands.Length + 1) << 16), .. operands]).AsMemory());
}
