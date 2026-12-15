// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using Stride.Shaders.Spirv.Core.Buffers;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Compilers.SDSL;

public partial class ShaderMixer
{
    /// <summary>
    /// Makes buffer pointers and runtime arrays use the types laid out for their storage class (<see cref="LayoutType"/>), and copies the values loaded from and stored to them member by member.
    /// </summary>
    private void UseLayoutTypes(SpirvContext context, SpirvBuffer buffer)
    {
        DeclareTypesFirst(buffer);

        var structs = new Dictionary<int, int[]>();
        var arrays = new Dictionary<int, (int Element, int Length)>();
        var runtimeArrays = new Dictionary<int, int>();
        var pointees = new Dictionary<int, int>();
        var constants = new Dictionary<int, int>();
        var pointerTypes = new Dictionary<int, (int Pointee, int LaidOutPointee)>();
        int LaidOut(StorageClass storageClass, int typeId) => layoutTypes.ByStorageClass.TryGetValue((storageClass, typeId), out var laidOutId) ? laidOutId : typeId;
        for (var index = 0; index < buffer.Count; index++)
        {
            var words = buffer.GetWords(index);
            switch ((Op)(words[0] & 0xFFFF))
            {
                case Op.OpTypeStruct:
                    structs[words[1]] = words[2..].ToArray();
                    break;
                case Op.OpTypeArray:
                    arrays[words[1]] = (words[2], words[3]);
                    break;
                case Op.OpConstant when words.Length == 4:
                    constants[words[2]] = words[3];
                    break;
                case Op.OpTypePointer:
                    if (LaidOut((StorageClass)words[2], words[3]) is var laidOutId && laidOutId != words[3])
                    {
                        pointerTypes[words[1]] = (words[3], laidOutId);
                        words[3] = laidOutId;
                    }
                    pointees[words[1]] = words[3];
                    break;
                case Op.OpTypeRuntimeArray:
                    words[2] = LaidOut(StorageClass.StorageBuffer, words[2]);
                    runtimeArrays[words[1]] = words[2];
                    break;
            }
        }

        // The member indices of the access chains into a structured buffer's struct type without padding members
        if (layoutTypes.Unpadded.Count > 0)
        {
            var valueTypes = new Dictionary<int, int>();
            foreach (var i in buffer)
            {
                if (i.Data is { IdResultType: int resultType, IdResult: int resultId })
                    valueTypes[resultId] = resultType;
            }
            for (var index = 0; index < buffer.Count; index++)
            {
                var words = buffer.GetWords(index);
                var op = (Op)(words[0] & 0xFFFF);
                if (op is Op.OpAccessChain or Op.OpInBoundsAccessChain or Op.OpPtrAccessChain or Op.OpInBoundsPtrAccessChain
                    && valueTypes.TryGetValue(words[3], out var basePointer) && pointees.TryGetValue(basePointer, out var type))
                {
                    foreach (ref var member in words[(op is Op.OpAccessChain or Op.OpInBoundsAccessChain ? 4 : 5)..])
                    {
                        if (layoutTypes.Unpadded.TryGetValue(type, out var unpadded))
                        {
                            var memberIndex = Array.IndexOf(unpadded.Padding.MemberIndices, constants[member]);
                            type = structs[type][memberIndex];
                            member = unpadded.IndexConstants[memberIndex];
                        }
                        else if (structs.TryGetValue(type, out var members))
                            type = members[constants[member]];
                        else if (arrays.TryGetValue(type, out var array))
                            type = array.Element;
                        else if (!runtimeArrays.TryGetValue(type, out type))
                            break;
                    }
                }
            }
        }

        // Each type added for a layout is declared right after the type it lays out: after its members' types, before its pointers
        if (layoutTypes.Added.Count > 0)
        {
            buffer.RemoveAll(i => i.Op is Op.OpTypeStruct or Op.OpTypeArray && layoutTypes.Added.ContainsKey(i.Words[1]));
            var typeIndices = new Dictionary<int, int>();
            for (var index = 0; index < buffer.Count; index++)
            {
                if (buffer[index].Op is Op.OpTypeStruct or Op.OpTypeArray)
                    typeIndices[buffer.GetWords(index)[1]] = index;
            }
            foreach (var (laidOutId, typeId) in layoutTypes.Added.Reverse().OrderByDescending(x => typeIndices[x.Value]))
            {
                if (structs.TryGetValue(laidOutId, out var members))
                    buffer.Insert(typeIndices[typeId] + 1, new OpTypeStruct(laidOutId, [.. members]));
                else
                    buffer.Insert(typeIndices[typeId] + 1, new OpTypeArray(laidOutId, arrays[laidOutId].Element, arrays[laidOutId].Length));
            }
        }

        // The results of loads from buffers and the values stored to buffers are copied between the two types.
        // From the end, so that inserting does not move the instructions still to visit.
        if (pointerTypes.Count > 0)
        {
            var resultTypes = new Dictionary<int, int>();
            foreach (var i in buffer)
            {
                if (i.Data.IdResultType is int resultType && i.Data.IdResult is int resultId && pointerTypes.ContainsKey(resultType))
                    resultTypes[resultId] = resultType;
            }
            for (var index = buffer.Count - 1; index >= 0; index--)
            {
                var words = buffer.GetWords(index);
                var op = (Op)(words[0] & 0xFFFF);
                if (op == Op.OpLoad && resultTypes.TryGetValue(words[3], out var pointerType))
                {
                    var (pointee, laidOutPointee) = pointerTypes[pointerType];
                    var loaded = context.Bound++;
                    var resultId = words[2];
                    words[1] = laidOutPointee;
                    words[2] = loaded;
                    var insertAt = index + 1;
                    Copy(loaded, laidOutPointee, pointee, resultId, ref insertAt);
                }
                else if (op == Op.OpStore && resultTypes.TryGetValue(words[1], out pointerType))
                {
                    var (pointee, laidOutPointee) = pointerTypes[pointerType];
                    var stored = context.Bound++;
                    var value = words[2];
                    words[2] = stored;
                    var insertAt = index;
                    Copy(value, pointee, laidOutPointee, stored, ref insertAt);
                }
            }
        }

        // A struct declared with a row_major or column_major member keeps that layout, which SPIR-V allows only in buffers
        var withoutLayout = TypesWithoutLayout(buffer);
        if (layoutTypes.Variants.Any(x => withoutLayout.Contains(x.Key) && x.Value.Any(v => v.TypeId == x.Key)))
            throw new InvalidOperationException("A type laid out for a buffer was then used without layout");
        buffer.RemoveAll(i => i.Op == Op.OpMemberDecorate && IsMatrixLayout((Decoration)i.Words[3]) && withoutLayout.Contains(i.Words[1]));

        // Copies a value of a struct or array type to the other type of the pair, member by member, and converts a bool from and to the uint that stores it
        int Copy(int value, int fromType, int toType, int? resultId, ref int insertAt)
        {
            if (fromType == toType)
                return value;

            if (layoutTypes.BoolStorage.TryGetValue(fromType, out var stored))
            {
                var converted = resultId ?? context.Bound++;
                buffer.Insert(insertAt++, new OpINotEqual(toType, converted, value, stored.Zero));
                return converted;
            }
            if (layoutTypes.BoolStorage.TryGetValue(toType, out stored))
            {
                var converted = resultId ?? context.Bound++;
                buffer.Insert(insertAt++, new OpSelect(toType, converted, value, stored.One, stored.Zero));
                return converted;
            }

            int[] fromMembers, toMembers;
            // The index in the value of each member of the copy, -1 for a padding member (AddCBufferPadding), which a structured buffer leaves out
            Func<int, int> source = i => i;
            if (structs.TryGetValue(fromType, out var from))
            {
                fromMembers = from;
                toMembers = structs[toType];
                if (layoutTypes.Unpadded.TryGetValue(toType, out var unpadded))
                    source = i => unpadded.Padding.MemberIndices[i];
                else if (layoutTypes.Unpadded.TryGetValue(fromType, out unpadded))
                    source = i => Array.IndexOf(unpadded.Padding.MemberIndices, i);
            }
            else
            {
                if (!constants.TryGetValue(arrays[fromType].Length, out var length))
                    throw new InvalidOperationException($"The length of array type {fromType} is not a constant");
                fromMembers = Enumerable.Repeat(arrays[fromType].Element, length).ToArray();
                toMembers = Enumerable.Repeat(arrays[toType].Element, length).ToArray();
            }

            var copied = new int[toMembers.Length];
            for (var i = 0; i < toMembers.Length; i++)
            {
                var index = source(i);
                if (index < 0)
                {
                    copied[i] = layoutTypes.PaddingZero[toMembers[i]];
                    continue;
                }
                var member = context.Bound++;
                buffer.Insert(insertAt++, new OpCompositeExtract(fromMembers[index], member, value, [index]));
                copied[i] = Copy(member, fromMembers[index], toMembers[i], null, ref insertAt);
            }
            var result = resultId ?? context.Bound++;
            buffer.Insert(insertAt++, new OpCompositeConstruct(toType, result, [.. copied]));
            return result;
        }
    }

    /// <summary>
    /// Moves the uint types that store bools, and the types and zero constants of padding members, to the start of the module's types:
    /// they can be declared after a struct or array that is laid out with them. The order of the types is kept when the buffer is sorted.
    /// </summary>
    private void DeclareTypesFirst(SpirvBuffer buffer)
    {
        if (layoutTypes.BoolStorage.Count == 0 && layoutTypes.DeclaredFirst.Count == 0)
            return;

        // The scalar types first, then the vectors, which are declared with them, then the constants of these types
        bool IsDeclaredFirst(Span<int> words) => (Op)(words[0] & 0xFFFF) switch
        {
            Op.OpTypeInt => layoutTypes.BoolStorage.Count > 0 && words[2] == 32 && words[3] == 0,
            Op.OpTypeVector => layoutTypes.BoolStorage.ContainsKey(words[1]) || layoutTypes.DeclaredFirst.Contains(words[1]),
            Op.OpTypeFloat => layoutTypes.DeclaredFirst.Contains(words[1]),
            Op.OpConstant or Op.OpConstantComposite => layoutTypes.DeclaredFirst.Contains(words[2]),
            _ => false,
        };
        static int Order(int[] words) => (Op)(words[0] & 0xFFFF) switch
        {
            Op.OpTypeInt or Op.OpTypeFloat => 0,
            Op.OpTypeVector => 1,
            Op.OpConstant => 2,
            _ => 3,
        };
        var declarations = new List<int[]>();
        for (var index = 0; index < buffer.Count; index++)
        {
            var words = buffer.GetWords(index);
            if (IsDeclaredFirst(words))
                declarations.Add(words.ToArray());
        }
        buffer.RemoveAll(i => IsDeclaredFirst(i.Words));
        declarations = [.. declarations.OrderBy(Order)];
        for (var i = 0; i < declarations.Count; i++)
            buffer.Insert(i, new OpData(declarations[i].AsMemory()));
    }

    private static bool IsMatrixLayout(Decoration decoration)
        => decoration is Decoration.RowMajor or Decoration.ColMajor or Decoration.MatrixStride;

    private static bool HasExplicitLayout(StorageClass storageClass)
        => storageClass is StorageClass.Uniform or StorageClass.StorageBuffer or StorageClass.PushConstant or StorageClass.PhysicalStorageBuffer;
}
