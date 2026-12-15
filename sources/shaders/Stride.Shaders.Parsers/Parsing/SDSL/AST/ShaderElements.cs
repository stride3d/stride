using Stride.Shaders.Core;
using Stride.Shaders.Core.Analysis;
using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Spirv;
using Stride.Shaders.Spirv.Building;
using Stride.Shaders.Spirv.Core;
using System;
using System.Collections.Generic;

namespace Stride.Shaders.Parsing.SDSL.AST;


public abstract class ShaderElement(TextLocation info) : Node(info)
{
    public SymbolType? Type { get; set; }

    public virtual void ProcessSymbol(SymbolTable table, SpirvContext context)
    {
    }
}


public enum StorageClass
{
    None,
    Extern,
    NoInterpolation,
    Precise,
    Shared,
    GroupShared,
    Static,
    Uniform,
    Volatile
}

/// <summary>
/// Note: row/column major is defined from HLSL point of view (SPIR-V will have opposite)
/// </summary>
public enum TypeModifier
{
    None,
    Const,
    RowMajor,
    ColumnMajor
}
public enum InterpolationModifier
{
    None,
    Linear,
    Centroid,
    NoInterpolation,
    NoPerspective,
    Sample
}

public enum StreamKind
{
    None,
    Stream,
    PatchStream
}

[Flags]
public enum ParameterModifiers : int
{
    None = 0x0,
    In = 0x1,
    Out = 0x2,
    InOut = In | Out,

    /// <summary>
    /// Pass the original pointer directly without copy-in/copy-out.
    /// Unlike InOut which copies to a Function-local variable, Ref requires the argument
    /// to be an l-value in non-Function storage (Workgroup, StorageBuffer, etc.).
    /// Used by atomic intrinsics (InterlockedAdd, etc.) that need the actual memory pointer.
    /// </summary>
    Ref = 0x4,

    Const = 0x10,

    Point = 0x20,
    Line = 0x40,
    LineAdjacency = 0x80,
    Triangle = 0x100,
    TriangleAdjacency = 0x200,
}

public static class ShaderVariableInformationExtensions
{
    public static StreamKind ToStreamKind(this string str)
    {
        return str switch
        {
            "stream" => StreamKind.Stream,
            "patchstream" => StreamKind.PatchStream,
            _ => StreamKind.None
        };
    }
    public static InterpolationModifier ToInterpolationModifier(this string str)
    {
        return str switch
        {
            "linear" => InterpolationModifier.Linear,
            "centroid" => InterpolationModifier.Centroid,
            "nointerpolation" => InterpolationModifier.NoInterpolation,
            "noperspective" => InterpolationModifier.NoPerspective,
            "sample" => InterpolationModifier.Sample,
            _ => InterpolationModifier.None
        };
    }
    public static StorageClass ToStorageClass(this string str)
    {
        return str switch
        {
            "extern" => StorageClass.Extern,
            "nointerpolation" => StorageClass.NoInterpolation,
            "precise" => StorageClass.Precise,
            "shared" => StorageClass.Shared,
            "groupshared" => StorageClass.GroupShared,
            "static" => StorageClass.Static,
            "uniform" => StorageClass.Uniform,
            "volatile" => StorageClass.Volatile,
            _ => StorageClass.None
        };
    }

    public static TypeModifier ToTypeModifier(this string str)
    {
        return str switch
        {
            "const" => TypeModifier.Const,
            "row_major" => TypeModifier.RowMajor,
            "column_major" => TypeModifier.ColumnMajor,
            _ => TypeModifier.None
        };
    }

    public static ParameterModifiers ToParameterModifiers(this string str)
    {
        return str switch
        {
            "in" => ParameterModifiers.In,
            "out" => ParameterModifiers.Out,
            "inout" => ParameterModifiers.InOut,
            "const" => ParameterModifiers.Const,
            "point" => ParameterModifiers.Point,
            "line" => ParameterModifiers.Line,
            "lineadj" => ParameterModifiers.LineAdjacency,
            "triangle" => ParameterModifiers.Triangle,
            "triangleadj" => ParameterModifiers.TriangleAdjacency,
            _ => throw new NotSupportedException($"Unsupported parameter modifier '{str}'"),
        };
    }
}

/// <summary>
/// A typedef in a shader: each name stands for its type, only in the shader that declares it. The compiled shader keeps nothing of it.
/// </summary>
public partial class TypeDef(TextLocation info) : ShaderElement(info)
{
    /// <summary>
    /// The names, each with its type: the type written after <c>typedef</c>, with the array sizes written after the name.
    /// </summary>
    public List<(Identifier Name, TypeName Type)> Names { get; set; } = [];

    /// <summary>
    /// Reports a name that is already a type (SDSL0325) and a type that is a shader (SDSL0324). Returns false when it reports one.
    /// </summary>
    public bool Check(SymbolTable table, ShaderClass shaderClass)
    {
        var valid = true;
        foreach (var (name, type) in Names)
        {
            // A struct of this shader declared after the typedef isn't in the table yet
            if (shaderClass.Elements.OfType<ShaderStruct>().Any(x => x.TypeName.Name == name.Name)
                || table.ShaderLoader.Exists(name.Name)
                || new TypeName(name.Name, name.Info).TryResolveType(table, table.Context, out _))
            {
                table.AddError(new(name.Info, string.Format(SDSLErrorMessages.SDSL0325, name.Name)));
                valid = false;
            }

            if (!table.DeclaredTypes.ContainsKey(type.Name) && table.ShaderLoader.Exists(type.Name))
            {
                table.AddError(new(type.Info, string.Format(SDSLErrorMessages.SDSL0324, $"A typedef of shader {type.Name}",
                    "A typedef names a value, struct, array or resource type: write the shader name where it is used.")));
                valid = false;
            }
        }
        return valid;
    }

    /// <summary>
    /// Resolves the type of each name, and adds the name to the types of the table.
    /// </summary>
    public override void ProcessSymbol(SymbolTable table, SpirvContext context)
    {
        foreach (var (name, type) in Names)
        {
            type.ProcessSymbol(table);
            table.DeclaredTypes[name.Name] = type.Type!;
        }
    }

    public override string ToString() => $"typedef {string.Join(", ", Names.Select(x => $"{x.Type} {x.Name}"))}";
}

public abstract class ShaderBuffer : ShaderElement
{
    public string Name { get; set; }
    public string? LogicalGroup { get; } = null;
    public List<ShaderMember> Members { get; set; } = [];

    public ShaderBuffer(string name, TextLocation info) : base(info)
    {
        var dotIndex = name.IndexOf('.');
        Name = dotIndex != -1 ? name.Substring(0, dotIndex) : name;
        LogicalGroup = dotIndex != -1 ? name.Substring(dotIndex + 1) : null;
    }

    public override void ProcessSymbol(SymbolTable table, SpirvContext context)
    {
        var fields = new List<StructuredTypeMember>();
        foreach (var smem in Members)
        {
            smem.WarnIgnoredRegister(table, smem.Name);
            smem.TypeName.ProcessSymbol(table);
            smem.Type = smem.TypeName.Type!;
            table.DeclaredTypes.TryAdd(smem.Type.ToString(), smem.Type);

            fields.Add(new(smem.Name, smem.Type, smem.TypeModifier));
        }

        Type = new ConstantBufferSymbol(Name, fields);
        table.DeclaredTypes.TryAdd(Name, Type);
        var kind = this switch
        {
            CBuffer => SymbolKind.CBuffer,
            TBuffer => SymbolKind.TBuffer,
            RGroup => SymbolKind.RGroup,
            _ => throw new NotSupportedException()
        };
    }

    public abstract void Compile(SymbolTable table, ShaderClass shaderClass, CompilerUnit compiler);
}

public partial class ShaderStructMember(TypeName typename, Identifier identifier, TextLocation info) : Node(info)
{
    public TypeName TypeName { get; set; } = typename;
    public SymbolType? Type { get; set; }

    public TypeModifier TypeModifier { get; set; }

    public Identifier Name { get; set; } = identifier;

    public List<ShaderAttribute> Attributes { get; set; } = [];

    public override string ToString()
    {
        if (Type is not null)
            return $"{Type} {Name}";
        else return $"{TypeName} {Name}";
    }
}

public partial class ShaderStruct(Identifier typename, TextLocation info) : ShaderElement(info)
{
    public Identifier TypeName { get; set; } = typename;
    public List<ShaderStructMember> Members { get; set; } = [];

    public override void ProcessSymbol(SymbolTable table, SpirvContext context)
    {
        base.ProcessSymbol(table, context);
        var fields = new List<StructuredTypeMember>();
        foreach (var smem in Members)
        {
            smem.TypeName.ProcessSymbol(table);
            smem.Type = smem.TypeName.Type;
            table.DeclaredTypes.TryAdd(smem.Type!.ToString(), smem.Type);

            fields.Add(new(smem.Name, smem.Type, smem.TypeModifier));
        }

        Type = new StructType(TypeName.ToString(), fields);
        table.DeclaredTypes.Add(TypeName.ToString(), Type);

        // Register in the SPIR-V context immediately so that CBuffer.ProcessSymbol can reference
        // this struct type as a member type before the Compile phase runs.
        context.DeclareStructuredType((StructType)Type, context.Bound++);
    }

    public void Compile(SymbolTable table, ShaderClass shaderClass, CompilerUnit compiler)
    {
        // Already registered in ProcessSymbol.
    }

    public override string ToString()
    {
        return $"struct {TypeName} ({string.Join(", ", Members)})";
    }
}

public sealed partial class CBuffer(string name, TextLocation info) : ShaderBuffer(name, info)
{
    public Symbol? Symbol { get; private set; }
    private bool? isStaged;

    public record struct AttributeAnalysisResult(string? LinkName = null, int? LinkId = null, bool Color = false);

    public static AttributeAnalysisResult ProcessAttributes(SymbolTable table, SpirvContext context, TextLocation info, List<ShaderAttribute>? attributes)
    {
        var result = new AttributeAnalysisResult();
        if (attributes != null)
        {
            foreach (var attribute in attributes)
            {
                if (attribute is AnyShaderAttribute anyAttribute)
                {
                    switch (anyAttribute.Name)
                    {
                        case "Link":
                            {
                                if (anyAttribute.Parameters[0] is StringLiteral linkLiteral)
                                {
                                    // A generic parameter in quotes (deprecated) is its value; any other string is the key itself,
                                    // even when a member of the shader has that name (often the member the attribute is on)
                                    if (table.TryResolveSymbol(linkLiteral.Value, out var linkLiteralSymbol) && linkLiteralSymbol.Id.Kind == SymbolKind.ConstantGeneric)
                                    {
                                        linkLiteralSymbol = ShaderDefinition.ImportSymbol(table, context, linkLiteralSymbol);
                                        // TODO: make it a warning only?
                                        //table.AddError(new(info, "LinkType generics should be passed without quotes"));
                                        result.LinkId = linkLiteralSymbol.IdRef;
                                    }
                                    else
                                    {
                                        result.LinkName = linkLiteral.Value;
                                    }
                                }
                                else if (anyAttribute.Parameters[0] is Identifier identifier)
                                {
                                    if (table.TryResolveSymbol(identifier.Name, out var linkSymbol) && linkSymbol.Id.Kind == SymbolKind.ConstantGeneric)
                                    {
                                        linkSymbol = ShaderDefinition.ImportSymbol(table, context, linkSymbol);
                                        result.LinkId = linkSymbol.IdRef;
                                    }
                                    else
                                    {
                                        table.AddError(new(identifier.Info, string.Format(SDSLErrorMessages.SDSL0317, identifier.Name)));
                                    }
                                }
                                else
                                {
                                    throw new NotImplementedException($"Attribute {attribute} is not supported");
                                }
                                break;
                            }
                        case "Color":
                            result.Color = true;
                            break;
                    }
                }
            }
        }

        return result;
    }

    // Textures, samplers and buffers, alone or in an array
    private static bool IsResource(SymbolType? type) => type switch
    {
        ArrayType array => IsResource(array.BaseType),
        TextureType or SamplerType or BufferType or StructuredBufferType or ByteAddressBufferType => true,
        _ => false,
    };

    public override void ProcessSymbol(SymbolTable table, SpirvContext context)
    {
        base.ProcessSymbol(table, context);
        foreach (var cbMember in Members)
        {
            cbMember.TypeName.ProcessSymbol(table);
            cbMember.Type = cbMember.TypeName.Type;
            if (ShaderMember.FindIntegerMatrix(cbMember.Type) is { } integerMatrix)
                table.AddError(new(cbMember.TypeName.Info, string.Format(SDSLErrorMessages.SDSL0195, cbMember.Name, integerMatrix, new VectorType(integerMatrix.BaseType, integerMatrix.Rows))));
            if (IsResource(cbMember.Type))
                table.AddError(new(cbMember.TypeName.Info, string.Format(SDSLErrorMessages.SDSL0316, cbMember.Name, cbMember.TypeName.Info.Text, LogicalGroup != null ? $"{Name}.{LogicalGroup}" : Name)));
        }

        var pointerType = new PointerType(Type!, Specification.StorageClass.Uniform);

        isStaged = null;
        for (var index = 0; index < Members.Count; index++)
        {
            var member = Members[index];

            // Use first member as reference
            if (isStaged == null)
                isStaged = member.IsStaged;
            // Make sure IsStaged for all members match the first member (they're all the same)
            if (isStaged != member.IsStaged)
            {
                var (stageMember, nonStageMember) = member.IsStaged ? (member, Members[0]) : (Members[0], member);
                var fullName = LogicalGroup != null ? $"{Name}.{LogicalGroup}" : Name;
                table.AddError(new(member.Info, string.Format(SDSLErrorMessages.SDSL0174, fullName, stageMember.Name, nonStageMember.Name)));
                break;
            }
        }

        var constantBufferType = (ConstantBufferSymbol)Type!;

        // We try to avoid clash in case multiple cbuffer TYPE with same name
        // The variable itself is handled by adding a .0 .1 etc. in Shader.RenameCBufferVariables()
        int tryCount = 0;
        var typeName = constantBufferType.Name;
        while (!table.DeclaredTypes.TryAdd(constantBufferType.ToId(), Type!))
        {
            typeName = $"{typeName}_{++tryCount}";
            Type = constantBufferType = constantBufferType with { Name = typeName };
        }

        context.DeclareCBuffer(constantBufferType, context.Bound++);

        var sid = new SymbolID(Name, SymbolKind.CBuffer, Storage.Uniform);
        Symbol = new Symbol(sid, pointerType, context.Bound++, OwnerType: table.CurrentShader);
        table.CurrentShader!.Variables.Add((Symbol, (isStaged ?? false) ? Specification.VariableFlagsMask.Stage : Specification.VariableFlagsMask.None));
    }

    public override void Compile(SymbolTable table, ShaderClass shaderClass, CompilerUnit compiler)
    {
        var (builder, context) = compiler;
        var variable = Symbol!.IdRef;

        context.AddName(variable, Name);
        if (LogicalGroup != null)
            context.Add(new OpDecorateString(variable, Specification.Decoration.LogicalGroupSDSL, LogicalGroup));

        for (var index = 0; index < Members.Count; index++)
        {
            var member = Members[index];

            if (member.Attributes != null && member.Attributes.Count > 0)
            {
                var attributesInfo = ProcessAttributes(table, context, Info, member.Attributes);
                if (attributesInfo.LinkId is int linkId)
                    context.Add(new OpMemberDecorate(context.GetOrRegister(Type), index, Specification.Decoration.LinkIdSDSL, [linkId]));
                else if (attributesInfo.LinkName != null)
                    context.Add(new OpMemberDecorateString(context.GetOrRegister(Type), index, Specification.Decoration.LinkSDSL, attributesInfo.LinkName));
                if (attributesInfo.Color)
                    context.Add(new OpMemberDecorate(context.GetOrRegister(Type), index, Specification.Decoration.ColorSDSL, new EnumerantParameters()));
            }
        }

        var pointerType = new PointerType(Type!, Specification.StorageClass.Uniform);
        builder.Insert(new OpVariableSDSL(context.GetOrRegister(pointerType), variable, Specification.StorageClass.Uniform, (isStaged ?? false) ? Specification.VariableFlagsMask.Stage : Specification.VariableFlagsMask.None, null));
    }
}

public sealed partial class RGroup(string name, TextLocation info) : ShaderBuffer(name, info)
{
    public List<Symbol> Symbols { get; } = new();
    public override void ProcessSymbol(SymbolTable table, SpirvContext context)
    {
        base.ProcessSymbol(table, context);

        Symbols.Clear();
        for (var index = 0; index < Members.Count; index++)
        {
            var member = Members[index];
            (var storageClass, var kind) = member.Type switch
            {
                TextureType => (Specification.StorageClass.UniformConstant, SymbolKind.Variable),
                SamplerType => (Specification.StorageClass.UniformConstant, SymbolKind.SamplerState),
                BufferType => (Specification.StorageClass.UniformConstant, SymbolKind.TBuffer),
                StructuredBufferType or ByteAddressBufferType or AppendStructuredBufferType or ConsumeStructuredBufferType => (Specification.StorageClass.StorageBuffer, SymbolKind.Variable),
                _ => throw new NotImplementedException(),
            };

            var type = new PointerType(member.Type, storageClass);
            var sid = new SymbolID(member.Name, kind, Storage.Uniform);
            var symbol = new Symbol(sid, type, 0, OwnerType: table.CurrentShader);
            table.CurrentShader!.Variables.Add((symbol, member.IsStaged ? Specification.VariableFlagsMask.Stage : Specification.VariableFlagsMask.None));
            Symbols.Add(symbol);
        }
    }

    public override void Compile(SymbolTable table, ShaderClass shaderClass, CompilerUnit compiler)
    {
        var (builder, context) = compiler;

        var resourceGroupId = context.ResourceGroupBound++;

        for (var index = 0; index < Members.Count; index++)
        {
            var member = Members[index];
            var symbol = Symbols[index];

            var type = (PointerType)symbol.Type;
            var typeId = context.GetOrRegister(type);
            var variable = builder.Insert(new OpVariableSDSL(typeId, context.Bound++, type.StorageClass, member.IsStaged ? Specification.VariableFlagsMask.Stage : Specification.VariableFlagsMask.None, null));
            symbol.IdRef = variable;
            context.AddName(variable.ResultId, member.Name);

            DecorateVariableLinkInfo(table, shaderClass, context, Info, member.Name, member.Attributes, variable.ResultId);

            // Match the stage-variable path in ShaderMember.Compile: emit UserTypeGOOGLE /
            // NonWritable so SPIRV-Cross emits StructuredBuffer<T> / ByteAddressBuffer on SRV
            // registers instead of defaulting to RWByteAddressBuffer on UAV registers.
            if (type.BaseType is StructuredBufferType sb)
                context.Add(new OpDecorateString(variable.ResultId, Specification.Decoration.UserTypeGOOGLE, $"{(sb.WriteAllowed ? "rw" : "")}structuredbuffer:<{sb.BaseType.ToId().ToLowerInvariant()}>"));
            else if (type.BaseType is ByteAddressBufferType bab)
                context.Add(new OpDecorateString(variable.ResultId, Specification.Decoration.UserTypeGOOGLE, bab.WriteAllowed ? "rwbyteaddressbuffer" : "byteaddressbuffer"));

            if (type.BaseType is ByteAddressBufferType { WriteAllowed: false } or StructuredBufferType { WriteAllowed: false })
                context.Add(new OpDecorate(variable.ResultId, Specification.Decoration.NonWritable, []));

            context.Add(new OpDecorateString(variable.ResultId, Specification.Decoration.ResourceGroupSDSL, Name));
            // We also store an ID because multiple rgroup might have the same name,
            // but we still want to know which one was in the same "block" when we try to optimize them (we can only optimize a resource if all the resource in the same rgroup block can be optimized)
            context.Add(new OpDecorate(variable.ResultId, Specification.Decoration.ResourceGroupIdSDSL, [resourceGroupId]));
            if (LogicalGroup != null)
                context.Add(new OpDecorateString(variable.ResultId, Specification.Decoration.LogicalGroupSDSL, LogicalGroup));
        }
    }

    internal static void DecorateVariableLinkInfo(SymbolTable table, ShaderClass shaderClass, SpirvContext context, TextLocation info, string memberName, List<ShaderAttribute>? attributes, int variableId)
    {
        var attributesInfo = CBuffer.ProcessAttributes(table, context, info, attributes);
        if (attributesInfo.LinkId is int linkId)
            context.Add(new OpDecorate(variableId, Specification.Decoration.LinkIdSDSL, [linkId]));
        else if (attributesInfo.LinkName != null)
            context.Add(new OpDecorateString(variableId, Specification.Decoration.LinkSDSL, attributesInfo.LinkName));
        else if (attributesInfo.Color)
            context.Add(new OpDecorate(variableId, Specification.Decoration.ColorSDSL, new EnumerantParameters()));
    }
}

public sealed partial class TBuffer(string name, TextLocation info) : ShaderBuffer(name, info)
{
    public override void Compile(SymbolTable table, ShaderClass shaderClass, CompilerUnit compiler)
    {
        throw new NotImplementedException();
    }
}
