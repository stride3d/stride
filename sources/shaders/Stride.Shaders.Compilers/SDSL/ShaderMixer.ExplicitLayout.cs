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
        DeclareBoolStorageTypesFirst(buffer);

        var structs = new Dictionary<int, int[]>();
        var arrays = new Dictionary<int, (int Element, int Length)>();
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
                case Op.OpTypePointer when LaidOut((StorageClass)words[2], words[3]) is var laidOutId && laidOutId != words[3]:
                    pointerTypes[words[1]] = (words[3], laidOutId);
                    words[3] = laidOutId;
                    break;
                case Op.OpTypeRuntimeArray:
                    words[2] = LaidOut(StorageClass.StorageBuffer, words[2]);
                    break;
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
            if (structs.TryGetValue(fromType, out var from))
            {
                fromMembers = from;
                toMembers = structs[toType];
            }
            else
            {
                if (!constants.TryGetValue(arrays[fromType].Length, out var length))
                    throw new InvalidOperationException($"The length of array type {fromType} is not a constant");
                fromMembers = Enumerable.Repeat(arrays[fromType].Element, length).ToArray();
                toMembers = Enumerable.Repeat(arrays[toType].Element, length).ToArray();
            }

            var copied = new int[fromMembers.Length];
            for (var i = 0; i < fromMembers.Length; i++)
            {
                var member = context.Bound++;
                buffer.Insert(insertAt++, new OpCompositeExtract(fromMembers[i], member, value, [i]));
                copied[i] = Copy(member, fromMembers[i], toMembers[i], null, ref insertAt);
            }
            var result = resultId ?? context.Bound++;
            buffer.Insert(insertAt++, new OpCompositeConstruct(toType, result, [.. copied]));
            return result;
        }
    }

    /// <summary>
    /// Moves the uint types that store bools to the start of the module's types: they can be declared after a struct or array
    /// that is laid out with them. The order of the types is kept when the buffer is sorted.
    /// </summary>
    private void DeclareBoolStorageTypesFirst(SpirvBuffer buffer)
    {
        if (layoutTypes.BoolStorage.Count == 0)
            return;

        // uint first, then the uint vectors, which are declared with it
        bool IsStorageType(Span<int> words) => (Op)(words[0] & 0xFFFF) switch
        {
            Op.OpTypeInt => words[2] == 32 && words[3] == 0,
            Op.OpTypeVector => layoutTypes.BoolStorage.ContainsKey(words[1]),
            _ => false,
        };
        var declarations = new List<int[]>();
        for (var index = 0; index < buffer.Count; index++)
        {
            var words = buffer.GetWords(index);
            if (IsStorageType(words))
                declarations.Add(words.ToArray());
        }
        buffer.RemoveAll(i => IsStorageType(i.Words));
        declarations = [.. declarations.OrderBy(x => (Op)(x[0] & 0xFFFF) == Op.OpTypeInt ? 0 : 1)];
        for (var i = 0; i < declarations.Count; i++)
            buffer.Insert(i, new OpData(declarations[i].AsMemory()));
    }

    private static bool IsMatrixLayout(Decoration decoration)
        => decoration is Decoration.RowMajor or Decoration.ColMajor or Decoration.MatrixStride;

    private static bool HasExplicitLayout(StorageClass storageClass)
        => storageClass is StorageClass.Uniform or StorageClass.StorageBuffer or StorageClass.PushConstant or StorageClass.PhysicalStorageBuffer;
}
