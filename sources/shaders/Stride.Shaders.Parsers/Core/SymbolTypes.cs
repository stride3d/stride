using Stride.Shaders.Parsing.Analysis;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Spirv;
using Stride.Shaders.Spirv.Building;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Core;

public interface ISymbolTypeItem
{
    public void Accept(TypeVisitor visitor);

    public bool Accept<TResult>(TypeVisitor<TResult> visitor);
}

public abstract record SymbolType()
{
    /// <summary>
    /// Converts to an identifier compatible with <see cref="Specification.Op.OpName"/>.
    /// </summary>
    /// <returns></returns>
    public virtual string ToId() => ToString();

    public static bool TryGetNumeric(string name, [MaybeNullWhen(false)] out SymbolType result)
    {
        if (ScalarType.Types.TryGetValue(name, out var s))
        {
            result = s;
            return true;
        }
        else if (VectorType.Types.TryGetValue(name, out var v))
        {
            result = v;
            return true;
        }
        else if (MatrixType.Types.TryGetValue(name, out var m))
        {
            result = m;
            return true;
        }
        // float1 and float1x1 are the scalar, as in DXC's SPIR-V
        else if ((name.EndsWith("1x1") && ScalarType.Types.TryGetValue(name[..^3], out s))
                 || (name.EndsWith('1') && ScalarType.Types.TryGetValue(name[..^1], out s)))
        {
            result = s;
            return true;
        }
        else
        {
            result = null;
            return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a matrix with one row or one column (<c>float1x3</c>, <c>float3x1</c>), which is not supported yet.
    /// </summary>
    /// <param name="name">The matrix type name to check.</param>
    /// <param name="vectorName">The vector type to use instead (<c>float3</c>).</param>
    public static bool IsOneRowOrColumnMatrix(string name, [MaybeNullWhen(false)] out string vectorName)
    {
        vectorName = null;
        if (name.Length < 4 || name[^2] != 'x' || !ScalarType.Types.ContainsKey(name[..^3]))
            return false;

        var (rows, columns) = (name[^3], name[^1]);
        if (rows == '1' && columns is >= '2' and <= '4')
            vectorName = $"{name[..^3]}{columns}";
        else if (columns == '1' && rows is >= '2' and <= '4')
            vectorName = $"{name[..^3]}{rows}";
        return vectorName != null;
    }
    public static bool TryGetBufferType(string name, TypeName? templateTypeName, [MaybeNullWhen(false)] out SymbolType result)
    {
        // Special case: StructuredBuffer allows non vector/scalar types so treat it earlier
        switch (name)
        {
            case "StructuredBuffer":
            case "RWStructuredBuffer":
                result = new StructuredBufferType(templateTypeName!.Type!, name.StartsWith("RW"));
                return true;
            case "AppendStructuredBuffer":
                result = new AppendStructuredBufferType(templateTypeName!.Type!);
                return true;
            case "ConsumeStructuredBuffer":
                result = new ConsumeStructuredBufferType(templateTypeName!.Type!);
                return true;
        }

        // Note: templateTypeName is resolved lazily (because it might not be a buffer type and we don't need to resolve it)

        // Preserves the full vector/scalar type (e.g. float2 stays float2). Defaults to float4 when no template given (HLSL default).
        static SymbolType ResolveReturnType(TypeName? templateTypeName)
            => WidenImageElementType(templateTypeName == null ? new VectorType(ScalarType.Float, 4) : templateTypeName.Type!);

        // Typed buffers only allow scalar/vector element types.
        static SymbolType ResolveBufferReturnType(TypeName? templateTypeName)
        {
            var templateType = WidenImageElementType(templateTypeName?.Type ?? new VectorType(ScalarType.Float, 4));
            return templateType switch
            {
                VectorType or ScalarType => templateType,
                _ => throw new NotSupportedException($"Unsupported template type {templateType} for Buffer"),
            };
        }

        // Vulkan requires an image's sampled type to be 32-bit int, 64-bit int or 32-bit float
        // (VUID-StandaloneSpirv-OpTypeImage-04656). The 16 bits live in the pixel format, so
        // widening the element type loses nothing.
        static SymbolType WidenImageElementType(SymbolType elementType) => elementType switch
        {
            ScalarType { Type: Scalar.Half } => ScalarType.Float,
            VectorType { BaseType: ScalarType { Type: Scalar.Half }, Size: var size } => new VectorType(ScalarType.Float, size),
            _ => elementType,
        };

        SymbolType? foundType = name switch
        {
            "Buffer" => new BufferType(ResolveBufferReturnType(templateTypeName)),
            "RWBuffer" => new BufferType(ResolveBufferReturnType(templateTypeName), true),

            "ByteAddressBuffer" => new ByteAddressBufferType(false),
            "RWByteAddressBuffer" => new ByteAddressBufferType(true),

            "Texture1D" => new Texture1DType(ResolveReturnType(templateTypeName)),
            "Texture2D" => new Texture2DType(ResolveReturnType(templateTypeName)),
            "Texture2DMS" => new Texture2DType(ResolveReturnType(templateTypeName)) { Multisampled = true },
            "Texture3D" => new Texture3DType(ResolveReturnType(templateTypeName)),
            "TextureCube" => new TextureCubeType(ResolveReturnType(templateTypeName)),

            "Texture1DArray" => new Texture1DType(ResolveReturnType(templateTypeName)) { Arrayed = true },
            "Texture2DArray" => new Texture2DType(ResolveReturnType(templateTypeName)) { Arrayed = true },
            "Texture2DMSArray" => new Texture2DType(ResolveReturnType(templateTypeName)) { Multisampled = true, Arrayed = true },
            "Texture3DArray" => new Texture3DType(ResolveReturnType(templateTypeName)) { Arrayed = true },
            "TextureCubeArray" => new TextureCubeType(ResolveReturnType(templateTypeName)) { Arrayed = true },

            "RWTexture1D" => new Texture1DType(ResolveReturnType(templateTypeName)) { Sampled = 2 },
            "RWTexture2D" => new Texture2DType(ResolveReturnType(templateTypeName)) { Sampled = 2 },
            "RWTexture3D" => new Texture3DType(ResolveReturnType(templateTypeName)) { Sampled = 2 },

            "RWTexture1DArray" => new Texture1DType(ResolveReturnType(templateTypeName)) { Sampled = 2, Arrayed = true },
            "RWTexture2DArray" => new Texture2DType(ResolveReturnType(templateTypeName)) { Sampled = 2, Arrayed = true },

            _ => null,
        };

        if (foundType != null)
        {
            result = foundType;
            return true;
        }

        result = null;
        return false;
    }

    public abstract void Accept(TypeVisitor visitor);

    public abstract TResult Accept<TResult>(TypeVisitor<TResult> visitor);

    internal static SymbolType Of<T>()
    {
        return typeof(T) switch
        {
            var t when t == typeof(void) => ScalarType.From("void"),
            var t when t == typeof(bool) => ScalarType.From("bool"),
            var t when t == typeof(byte) => ScalarType.From("byte"),
            var t when t == typeof(sbyte) => ScalarType.From("sbyte"),
            var t when t == typeof(short) => ScalarType.From("short"),
            var t when t == typeof(ushort) => ScalarType.From("ushort"),
            var t when t == typeof(Half) => ScalarType.From("half"),
            var t when t == typeof(int) => ScalarType.From("int"),
            var t when t == typeof(uint) => ScalarType.From("uint"),
            var t when t == typeof(float) => ScalarType.From("float"),
            var t when t == typeof(double) => ScalarType.From("double"),

            var t when t == typeof(System.Numerics.Vector2) => VectorType.From("float2"),
            var t when t == typeof(System.Numerics.Vector3) => VectorType.From("float3"),
            var t when t == typeof(System.Numerics.Vector4) => VectorType.From("float4"),

            var t when t == typeof(System.Numerics.Matrix3x2) => MatrixType.From("float3x2"),
            var t when t == typeof(System.Numerics.Matrix4x4) => MatrixType.From("float4x4"),

            _ => throw new NotSupportedException($"Type '{typeof(T)}' is not supported as a SymbolType."),
        };
    }
}

public sealed partial record UndefinedType(string TypeName) : SymbolType()
{
    public override string ToString()
    {
        return TypeName;
    }
}

public sealed partial record PointerType(SymbolType BaseType, Specification.StorageClass StorageClass) : SymbolType()
{
    public override string ToId() => $"ptr_{StorageClass}_{BaseType.ToId()}";
    public override string ToString() => $"*{BaseType}";
}

public enum Scalar
{
    Void,
    Boolean,
    Int,
    UInt,
    Int64,
    UInt64,
    Half,
    Float,
    Double
}

public sealed partial record ScalarType(Scalar Type) : SymbolType()
{
    public static ScalarType Void { get; } = new(Scalar.Void);
    public static ScalarType Boolean { get; } = new(Scalar.Boolean);
    public static ScalarType Int { get; } = new(Scalar.Int);
    public static ScalarType UInt { get; } = new(Scalar.UInt);
    public static ScalarType Int64 { get; } = new(Scalar.Int64);
    public static ScalarType UInt64 { get; } = new(Scalar.UInt64);
    public static ScalarType Half { get; } = new(Scalar.Half);
    public static ScalarType Float { get; } = new(Scalar.Float);
    public static ScalarType Double { get; } = new(Scalar.Double);

    public override string ToString() => Type switch
    {
        Scalar.Void => "void",
        Scalar.Boolean => "bool",
        Scalar.Int => "int",
        Scalar.UInt => "uint",
        Scalar.Int64 => "long",
        Scalar.UInt64 => "ulong",
        Scalar.Half => "half",
        Scalar.Float => "float",
        Scalar.Double => "double",
        _ => throw new ArgumentOutOfRangeException()
    };
}
public sealed partial record VectorType(ScalarType BaseType, int Size) : SymbolType()
{
    public int Size { get; } = Size >= 2 ? Size : throw new ArgumentException("Argument must be at least 2.", nameof(Size));

    public override string ToString() => $"{BaseType}{Size}";
}
public sealed partial record MatrixType(ScalarType BaseType, int Rows, int Columns) : SymbolType()
{
    public int Rows { get; } = Rows >= 2 ? Rows : throw new ArgumentException("Argument must be at least 2.", nameof(Rows));
    public int Columns { get; } = Columns >= 2 ? Columns : throw new ArgumentException("Argument must be at least 2.", nameof(Columns));

    // Note: this is HLSL-style so Rows/Columns meaning is swapped
    // float2x3 = OpTypeMatrix vec3 2 = MatrixType(Rows: 3, Columns: 2)
    public override string ToString() => $"{BaseType}{Columns}x{Rows}";
}
/// <summary>
/// Array type.
/// </summary>
/// <param name="BaseType">The base type for the array.</param>
/// <param name="Size">The size of the array. If -1, it means size is not defined, such as using [].</param>
/// <param name="SizeExpression">The expression specifying the array size, if any.</param>
public sealed partial record ArrayType(SymbolType BaseType, int Size, ConstantExpression? SizeExpression = null) : SymbolType()
{
    public override string ToId() => $"{BaseType.ToId()}[{(Size != -1 ? Size : string.Empty)}]";
    public override string ToString() => $"{BaseType}[{(Size != -1 ? Size : string.Empty)}]";
}

public partial record struct StructuredTypeMember(string Name, SymbolType Type, TypeModifier TypeModifier) : ISymbolTypeItem;

public partial record StructuredType(string Name, List<StructuredTypeMember> Members) : SymbolType()
{
    public override string ToId() => Name;
    public override string ToString() => Name;


    public bool TryGetFieldType(string name, [MaybeNullWhen(false)] out SymbolType type)
    {
        foreach (var field in Members)
        {
            if (field.Name == name)
            {
                type = field.Type;
                return true;
            }
        }

        type = null;
        return false;
    }
    public int TryGetFieldIndex(string name)
    {
        for (var index = 0; index < Members.Count; index++)
        {
            var field = Members[index];
            if (field.Name == name)
                return index;
        }

        return -1;
    }
}

public sealed partial record StructType(string Name, List<StructuredTypeMember> Members) : StructuredType(Name, Members)
{
    // Value equality by Name + Members (matching the FunctionType pattern).
    // Multiple StructType instances for the same struct can exist when:
    //   - generic shader instantiation copies the SpirvContext (Builder.Class.cs)
    //   - shader cache deserialization creates fresh objects (FileShaderCache)
    // Without this, SpirvContext.Types dictionary lookups fail because
    // the default record equality uses List<> reference equality.
    public bool Equals(StructType? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Name == other.Name && Members.SequenceEqual(other.Members);
    }

    public override int GetHashCode()
    {
        int hash = 17;
        hash = hash * 31 + (Name?.GetHashCode() ?? 0);
        foreach (var member in Members)
            hash = hash * 31 + member.GetHashCode();
        return hash;
    }

    public override string ToString() => base.ToString();
}

public sealed partial record StructuredBufferType(SymbolType BaseType, bool WriteAllowed = false) : StructuredType($"{(WriteAllowed ? "RW" : "")}StructuredBuffer<{BaseType.ToId()}>", [new(string.Empty, new ArrayType(BaseType, -1), TypeModifier.None)])
{
    public override string ToId() => $"{(WriteAllowed ? "RW" : "")}StructuredBuffer<{BaseType.ToId()}>";
    public override string ToString() => $"{(WriteAllowed ? "RW" : "")}StructuredBuffer<{BaseType}>";
}

public sealed partial record AppendStructuredBufferType(SymbolType BaseType) : StructuredType($"AppendStructuredBuffer<{BaseType.ToId()}>", [new(string.Empty, new ArrayType(BaseType, -1), TypeModifier.None)])
{
    public override string ToId() => $"AppendStructuredBuffer<{BaseType.ToId()}>";
    public override string ToString() => $"AppendStructuredBuffer<{BaseType}>";
}

public sealed partial record ConsumeStructuredBufferType(SymbolType BaseType) : StructuredType($"ConsumeStructuredBuffer<{BaseType.ToId()}>", [new(string.Empty, new ArrayType(BaseType, -1), TypeModifier.None)])
{
    public override string ToId() => $"ConsumeStructuredBuffer<{BaseType.ToId()}>";
    public override string ToString() => $"ConsumeStructuredBuffer<{BaseType}>";
}

public sealed partial record BufferType(SymbolType BaseType, bool WriteAllowed = false) : SymbolType()
{
    public override string ToString() => $"{(WriteAllowed ? "RW" : "")}Buffer<{BaseType}>";
}

public sealed partial record ByteAddressBufferType(bool WriteAllowed = false) : StructuredType($"{(WriteAllowed ? "RW" : "")}ByteAddressBuffer", [new(string.Empty, new ArrayType(ScalarType.UInt, -1), TypeModifier.None)])
{
    public override string ToId() => $"{(WriteAllowed ? "RW" : "")}ByteAddressBuffer";
    public override string ToString() => $"{(WriteAllowed ? "RW" : "")}ByteAddressBuffer";
}

// TODO: Add sampler parameters
public sealed partial record SamplerType() : SymbolType()
{
    public override string ToId() => $"type_sampler";
    public override string ToString() => $"SamplerState";
}
public sealed partial record SampledImage(TextureType ImageType) : SymbolType()
{
    public override string ToString() => $"SampledImage<{ImageType}>";
}

public abstract partial record TextureType(SymbolType ReturnType, Dim Dimension, int Depth, bool Arrayed, bool Multisampled, int Sampled, ImageFormat Format) : SymbolType()
{
    /// <summary>Base spatial dimensions: 1D→1, 2D→2, 3D/Cube→3.</summary>
    public int BaseDimension => Dimension switch { Dim.Dim1D => 1, Dim.Dim2D => 2, _ => 3 };

    /// <summary>Coordinate size including array layer (BaseDimension + 1 if Arrayed).</summary>
    public int CoordinateDimension => BaseDimension + (Arrayed ? 1 : 0);

    /// <summary>Number of components returned by OpImageQuerySize (Cube maps return 2, not 3).</summary>
    public int SizeQueryDimension => (Dimension == Dim.Cube ? 2 : BaseDimension) + (Arrayed ? 1 : 0);

    public override string ToId() => $"Texture_{ReturnType}";
    public override string ToString() => $"Texture<{ReturnType}>({Dimension}, {Depth}, {Arrayed}, {Multisampled}, {Sampled}, {Format})";
}

public sealed partial record Texture1DType(SymbolType ReturnType) : TextureType(ReturnType, Dim.Dim1D, 2, false, false, 1, ImageFormat.Unknown)
{
    public override string ToString() => $"{(Sampled == 2 ? "RW" : "")}Texture1D{(Arrayed ? "Array" : "")}<{ReturnType}>";
}
public sealed partial record Texture2DType(SymbolType ReturnType) : TextureType(ReturnType, Dim.Dim2D, 2, false, false, 1, ImageFormat.Unknown)
{
    public override string ToString() => $"{(Sampled == 2 ? "RW" : "")}Texture2D{(Multisampled ? "MS" : "")}{(Arrayed ? "Array" : "")}<{ReturnType}>";
}
public sealed partial record Texture3DType(SymbolType ReturnType) : TextureType(ReturnType, Dim.Dim3D, 2, false, false, 1, ImageFormat.Unknown)
{
    public override string ToString() => $"{(Sampled == 2 ? "RW" : "")}Texture3D{(Arrayed ? "Array" : "")}<{ReturnType}>";
}

public sealed partial record TextureCubeType(SymbolType ReturnType) : TextureType(ReturnType, Dim.Cube, 2, false, false, 1, ImageFormat.Unknown)
{
    public override string ToString() => $"TextureCube{(Arrayed ? "Array" : "")}<{ReturnType}>";
}

public sealed partial record FunctionGroupType() : SymbolType();

public partial record struct FunctionParameter(SymbolType Type, ParameterModifiers Modifiers) : ISymbolTypeItem;

public sealed partial record FunctionType(SymbolType ReturnType, List<FunctionParameter> ParameterTypes) : SymbolType()
{
    public bool Equals(FunctionType? other)
    {
        if (other is null)
            return false;
        if (ReturnType == null || other.ReturnType == null)
            return false;
        if (ParameterTypes == null || other.ParameterTypes == null)
            return false;
        return ReturnType == other.ReturnType && ParameterTypes.SequenceEqual(other.ParameterTypes);
    }

    public override int GetHashCode()
    {
        int hash = 17;
        hash = hash * 31 + ReturnType.GetHashCode();
        foreach (var item in ParameterTypes)
        {
            hash = hash * 31 + item.GetHashCode();
        }
        return hash;
    }

    public override string ToId()
    {
        var builder = new StringBuilder();
        builder.Append($"fn_");
        for (int i = 0; i < ParameterTypes.Count; i++)
        {
            if (ParameterTypes[i].Modifiers.HasFlag(ParameterModifiers.Const))
                builder.Append("const ");
            switch (ParameterTypes[i].Modifiers)
            {
                case var flag when flag.HasFlag(ParameterModifiers.InOut):
                    builder.Append("inout ");
                    break;
                case var flag when flag.HasFlag(ParameterModifiers.Out):
                    builder.Append("out ");
                    break;
                case var flag when flag.HasFlag(ParameterModifiers.In):
                    builder.Append("in ");
                    break;
            }
            builder.Append(ParameterTypes[i].Type.ToId());
            builder.Append('_');
        }
        return builder.Append(ReturnType.ToId()).ToString();
    }

    public override string ToString()
    {
        var builder = new StringBuilder();
        builder.Append($"fn(");
        for (int i = 0; i < ParameterTypes.Count; i++)
        {
            builder.Append(ParameterTypes[i]);
            if (i < ParameterTypes.Count - 1)
                builder.Append('*');
        }
        return builder.Append($")->{ReturnType}").ToString();
    }
}

public sealed partial record StreamsSymbol : SymbolType;

public sealed partial record ConstantBufferSymbol(string Name, List<StructuredTypeMember> Members) : StructuredType(Name, Members)
{
    public override string ToId() => $"type.{Name}";
    public override string ToString() => $"cbuffer {base.ToString()}";
}
public sealed partial record ParamsSymbol(string Name, List<(string Name, SymbolType Type)> Symbols) : SymbolType;
public sealed partial record EffectSymbol(string Name, List<(string Name, SymbolType Type)> Symbols) : SymbolType;

public partial record ShaderSymbol(string Name, ConstantExpression[] GenericArguments) : SymbolType
{
    public virtual bool Equals(ShaderSymbol? other)
        => other is not null
        && Name == other.Name
        && GenericArguments.AsSpan().SequenceEqual(other.GenericArguments);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        foreach (var arg in GenericArguments)
            hash.Add(arg);
        return hash.ToHashCode();
    }

    public string ToClassName()
    {
        if (GenericArguments.Length == 0)
            return Name;

        var className = new ShaderClassInstantiation(Name, GenericArguments);
        return className.ToClassNameWithGenerics();
    }

    public override string ToString()
    {
        var builder = new StringBuilder();
        builder.Append(Name);
        if (GenericArguments.Length > 0)
        {
            builder.Append('<');
            for (int i = 0; i < GenericArguments.Length; i++)
            {
                if (i > 0)
                    builder.Append(',');
                builder.Append(GenericArguments[i]);
            }
            builder.Append('>');
        }
        return builder.ToString();
    }
}

public sealed partial record ShaderDefinition(string Name, ConstantExpression[] GenericArguments)
{
    public string ToClassName()
    {
        if (GenericArguments.Length == 0)
            return Name;

        var className = new ShaderClassInstantiation(Name, GenericArguments);
        return className.ToClassNameWithGenerics();
    }

    public override string ToString()
    {
        var builder = new StringBuilder();
        builder.Append(Name);
        if (GenericArguments.Length > 0)
        {
            builder.Append('<');
            for (int i = 0; i < GenericArguments.Length; i++)
            {
                if (i > 0)
                    builder.Append(',');
                builder.Append(GenericArguments[i]);
            }
            builder.Append('>');
        }
        return builder.ToString();
    }

    public List<(Symbol Symbol, VariableFlagsMask Flags)> Variables { get; init; } = [];

    public List<(Symbol Symbol, FunctionFlagsMask Flags)> Methods { get; init; } = [];

    public List<(StructuredType Type, int ImportedId)> StructTypes { get; init; } = [];
    public List<ShaderDefinition> InheritedShaders { get; init; } = [];

    /// <summary>
    /// The names of the generic parameters, set for the shader being compiled only.
    /// </summary>
    public string[] GenericParameterNames { get; init; } = [];

    /// <summary>
    /// The name of this shader as the code of <paramref name="shader"/> writes it: <c>Base&lt;T1,2&gt;</c>, where <c>T1</c> is a generic parameter of <paramref name="shader"/>.
    /// </summary>
    public string ToSourceName(ShaderDefinition? shader)
    {
        if (GenericArguments.Length == 0)
            return Name;

        return $"{Name}<{string.Join(",", GenericArguments.Select(FormatArgument))}>";

        string FormatArgument(ConstantExpression argument) => argument switch
        {
            GenericParamExpr parameter when shader != null && parameter.DeclaringClass == shader.Name && parameter.Index < shader.GenericParameterNames.Length
                => shader.GenericParameterNames[parameter.Index],
            StringConstExpr text => text.Value,
            _ => argument.ToString(),
        };
    }

    public static Symbol ImportSymbol(SymbolTable table, SpirvContext context, Symbol symbol)
    {
        bool isCurrentShader = symbol.OwnerType == table.CurrentShader;

        // Check if symbol is already imported
        if (symbol.IdRef != 0)
        {
            if (!isCurrentShader)
                symbol = symbol with { MemberAccessWithImplicitThis = symbol.Type };
            return symbol;
        }

        // Find same symbol in owner type
        if (symbol.OwnerType == null)
            throw new InvalidOperationException();

        if (isCurrentShader && symbol.IdRef == 0)
            throw new InvalidOperationException("Symbols in current shader should be resolved");

        if (symbol.Type is FunctionGroupType)
            throw new InvalidOperationException($"Can't import symbol for {nameof(FunctionGroupType)}");

        if (symbol.Type is FunctionType)
        {
            var methods = CollectionsMarshal.AsSpan(symbol.OwnerType.Methods);
            foreach (ref var c in methods)
            {
                if (c.Symbol.Id == symbol.Id && c.Symbol.Type == symbol.Type)
                {
                    if (c.Symbol.IdRef == 0)
                    {
                        // Emit symbol
                        // TODO: emit it only when this specific method is *selected* as proper overload (signature) & override (base vs this)
                        var shaderId = context.GetOrImportShader(symbol.OwnerType);
                        context.ImportShaderMethod(shaderId, ref c.Symbol, c.Flags);
                    }

                    symbol.IdRef = c.Symbol.IdRef;
                    if (!isCurrentShader)
                        symbol = symbol with { MemberAccessWithImplicitThis = c.Symbol.Type };

                    return symbol;
                }
            }
        }
        else
        {
            var variables = CollectionsMarshal.AsSpan(symbol.OwnerType.Variables);
            foreach (ref var c in variables)
            {
                if (c.Symbol.Id == symbol.Id && c.Symbol.Type == symbol.Type)
                {
                    if (c.Symbol.IdRef == 0)
                    {
                        // Emit symbol
                        var shaderId = context.GetOrImportShader(symbol.OwnerType);
                        context.ImportShaderVariable(shaderId, ref c.Symbol, c.Flags);
                    }

                    symbol.IdRef = c.Symbol.IdRef;
                    if (!isCurrentShader)
                        symbol = symbol with { MemberAccessWithImplicitThis = c.Symbol.Type };
                    return symbol;
                }

                if (c.Symbol.Type is PointerType { StorageClass: Specification.StorageClass.Uniform } p && p.BaseType is ConstantBufferSymbol cb)
                {
                    for (int index = 0; index < cb.Members.Count; index++)
                    {
                        var member = cb.Members[index];
                        var sid = new SymbolID(member.Name, SymbolKind.CBuffer, Storage.Uniform);
                        var cbufferSymbol = new Symbol(sid, new PointerType(member.Type, Specification.StorageClass.Uniform), c.Symbol.IdRef, AccessChain: index, OwnerType: symbol.OwnerType);

                        if (cbufferSymbol.Id == symbol.Id && cbufferSymbol.Type == symbol.Type)
                        {
                            if (c.Symbol.IdRef == 0 && context != null)
                            {
                                // Emit symbol
                                var shaderId = context.GetOrImportShader(symbol.OwnerType);
                                context.ImportShaderVariable(shaderId, ref c.Symbol, c.Flags);
                            }

                            symbol.IdRef = c.Symbol.IdRef;
                            if (!isCurrentShader)
                                symbol = symbol with { MemberAccessWithImplicitThis = c.Symbol.Type };

                            return symbol;
                        }
                    }
                }
            }
        }

        throw new InvalidOperationException($"Symbol {symbol} could not be imported because it was not found in its owner type {symbol.OwnerType}");
    }

    /// <summary>
    /// Try to resolve a symbol in the shader or an inherited shader by identifier.
    /// </summary>
    /// <param name="id"></param>
    /// <param name="symbol"></param>
    /// <returns></returns>
    internal bool TryResolveSymbol(int id, [MaybeNullWhen(false)] out Symbol symbol)
    {
        if (TryResolveSymbolNoRecursion(id, out symbol))
            return true;

        // Process inherited classes
        // note: since it contains all indirectly inherited method too, which is why it is splitted with TryResolveSymbolNoRecursion
        foreach (var inheritedShader in InheritedShaders)
            if (inheritedShader.TryResolveSymbolNoRecursion(id, out symbol))
                return true;

        return false;
    }

    /// <summary>
    /// Try to resolve a symbol in the shader or an inherited shader by name.
    /// </summary>
    /// <param name="name"></param>
    /// <param name="symbol"></param>
    /// <returns></returns>
    internal bool TryResolveSymbol(string name, [MaybeNullWhen(false)] out Symbol symbol)
    {
        if (TryResolveSymbolNoRecursion(name, out symbol))
            return true;

        // Process inherited classes
        // note: since it contains all indirectly inherited method too, which is why it is splitted with TryResolveSymbolNoRecursion
        foreach (var inheritedShader in InheritedShaders)
        {
            if (inheritedShader.TryResolveSymbolNoRecursion(name, out symbol))
            {
                // A method: its group holds the methods of that name of every inherited shader, not only those that this one sees
                if (symbol.Type is FunctionType or FunctionGroupType)
                {
                    symbol = null;
                    foreach (var shader in InheritedShaders)
                        shader.TryBuildMethodGroup(name, ref symbol);
                }
                return symbol != null;
            }
        }

        return false;
    }

    private bool TryResolveSymbolNoRecursion(int id, [MaybeNullWhen(false)] out Symbol symbol)
    {
        var methods = CollectionsMarshal.AsSpan(Methods);
        foreach (ref var c in methods)
        {
            if (c.Symbol.IdRef == id)
            {
                symbol = c.Symbol;
                return true;
            }
        }

        var variables = CollectionsMarshal.AsSpan(Variables);
        foreach (ref var c in variables)
        {
            if (c.Symbol.IdRef == id)
            {
                symbol = c.Symbol;
                return true;
            }
        }

        symbol = default;
        return false;
    }

    private bool TryResolveSymbolNoRecursion(string name, [MaybeNullWhen(false)] out Symbol symbol)
    {
        symbol = default;

        TryBuildMethodGroup(name, ref symbol);
        if (symbol != null)
        {
            // If any method is found, let's process inherited classes too: we need all method groups to find proper override
            foreach (var inheritedClass in InheritedShaders)
            {
                inheritedClass.TryBuildMethodGroup(name, ref symbol!);
            }

            return true;
        }

        var variables = CollectionsMarshal.AsSpan(Variables);

        // Pass 1: non-cbuffer variables (stream outputs, plain shader members, etc.)
        foreach (ref var c in variables)
        {
            if (c.Symbol.Id.Name == name
                && !(c.Symbol.Type is PointerType { StorageClass: Specification.StorageClass.Uniform } pp && pp.BaseType is ConstantBufferSymbol))
            {
                symbol = c.Symbol;
                return true;
            }
        }

        // Pass 2: promoted cbuffer members across all cbuffers.
        // Must be a separate pass so that no cbuffer variable name (from any cbuffer) can shadow
        // a promoted member from another cbuffer (cbuffer names are transparent in HLSL).
        foreach (ref var c in variables)
        {
            if (c.Symbol.Type is PointerType { StorageClass: Specification.StorageClass.Uniform } p && p.BaseType is ConstantBufferSymbol cb)
            {
                for (int index = 0; index < cb.Members.Count; index++)
                {
                    var member = cb.Members[index];
                    if (member.Name == name)
                    {
                        var sid = new SymbolID(member.Name, SymbolKind.CBuffer, Storage.Uniform);
                        symbol = new Symbol(sid, new PointerType(member.Type, Specification.StorageClass.Uniform), c.Symbol.IdRef, AccessChain: index, OwnerType: c.Symbol.OwnerType);
                        return true;
                    }
                }
            }
        }

        // Pass 3: cbuffer variable itself (last resort — cbuffer names are not user-accessible in HLSL,
        // but may be needed internally, e.g. when the compiler resolves a cbuffer by name).
        foreach (ref var c in variables)
        {
            if (c.Symbol.Id.Name == name)
            {
                symbol = c.Symbol;
                return true;
            }
        }

        symbol = default;
        return false;
    }

    private bool TryBuildMethodGroup(string name, ref Symbol? symbol)
    {
        var found = false;
        var methods = CollectionsMarshal.AsSpan(Methods);
        foreach (ref var c in methods)
        {
            if (c.Symbol.Id.Name == name)
            {
                // Combine method symbols if multiple matches
                var methodSymbol = c.Symbol;

                // If symbol is set, complete it as a method group
                symbol = symbol?.Type switch
                {
                    // First time: just assign to symbol
                    null => methodSymbol,
                    // Second time: create a method group
                    FunctionType => new Symbol(new(name, SymbolKind.MethodGroup, IsStage: symbol.Id.IsStage), new FunctionGroupType(), 0, GroupMembers: [symbol, methodSymbol]),
                    // Third time and later: complete method group
                    FunctionGroupType => symbol with { GroupMembers = symbol.GroupMembers.Add(methodSymbol) },
                    _ => throw new NotSupportedException($"Unexpected symbol type {symbol?.Type} when building method group for '{name}'"),
                };

                found = true;
            }
        }
        return found;
    }
}

public sealed partial record GenericParameterType(GenericParameterKindSDSL Kind) : SymbolType;


public sealed partial record StreamsType(StreamsKindSDSL Kind) : SymbolType
{
    public override string ToString() => Kind.ToString();
}

public sealed partial record GeometryStreamType(SymbolType BaseType, GeometryStreamOutputKindSDSL Kind) : SymbolType
{
    public override string ToId() => $"{Kind.ToString()}Stream<{BaseType.ToId()}>";
    public override string ToString() => $"{Kind.ToString()}Stream<{BaseType}>";
}

public sealed partial record PatchType(SymbolType BaseType, PatchTypeKindSDSL Kind, int Size) : SymbolType
{
    public override string ToId() => $"{Kind.ToString()}Patch<{BaseType.ToId()}, {Size}>";
    public override string ToString() => $"{Kind.ToString()}Patch<{BaseType}, {Size}>";
}

public sealed partial record ShaderMixinType : SymbolType
{
    public override string ToString() => "mixin";
}

public sealed partial record ExternalType(string Name, ShaderExpressionList? Generics) : SymbolType
{
    public override string ToString() => Generics != null && Generics.Values.Count > 0 ? $"{Name}<{string.Join(",", Generics.Values)}>" : Name;
}

public static class SymbolTypeExtensions
{
    /// <summary>
    /// Whether the type is an opaque resource (texture, typed buffer or sampler).
    /// </summary>
    /// <remarks>
    /// SPIR-V forbids OpStore to these (VUID-StandaloneSpirv-OpTypeImage-06924): they live in
    /// UniformConstant storage and are passed to methods as the caller's pointer.
    /// </remarks>
    /// <returns>True for textures, typed buffers and samplers.</returns>
    public static bool IsOpaqueResource(this SymbolType type)
        => type is TextureType or SamplerType or BufferType;
}
