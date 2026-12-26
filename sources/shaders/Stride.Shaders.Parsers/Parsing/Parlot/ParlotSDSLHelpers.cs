// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDFX.AST;
using Stride.Shaders.Parsing.SDSL;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Spirv;

namespace Stride.Shaders.Parsing.Parlot;

internal enum ElementModifierKind : byte
{
    None = 0,
    Stage,
    Static,
    Override,
    Clone,
    Abstract,
    Inline,
    Compose,
    Stream,
    PatchStream,
    Linear,
    Centroid,
    NoInterpolation,
    NoPerspective,
    Sample,
    Extern,
    Precise,
    Shared,
    GroupShared,
    Uniform,
    Volatile,
    Const,
    RowMajor,
    ColumnMajor,
}

internal struct ShaderElementModifiers
{
    public bool HasMethodOnly;
    public bool HasMemberOnly;
    public bool IsStaged;
    public bool IsStatic;
    public bool IsOverride;
    public bool IsClone;
    public bool IsAbstract;
    public bool IsCompose;
    public StreamKind StreamKind;
    public InterpolationModifier Interpolation;
    public TypeModifier TypeModifier;
    public StorageClass StorageClass;
}

internal readonly record struct MemberQualifier(Identifier? Semantic, TextLocation? Register);

internal readonly record struct MemberTail(
    List<Expression>? ArraySize,
    Expression? InitialValue,
    Identifier? Semantic,
    TextLocation? Register);

internal readonly record struct IdentPrimaryTail(
    byte Kind,
    ShaderExpressionList? Args);

internal readonly record struct MethodBodyOrAbstract(
    bool IsAbstract,
    Identifier? ReturnSemantic,
    BlockStatement? Body);

internal readonly record struct SamplerBodyOrEmpty(
    List<SamplerStateParameter>? Parameters);

internal readonly record struct ElementAfterTypeResult(
    byte Kind, // 1 = Method, 2 = Sampler, 3 = Member
    IdentifierBase? Qualifier,
    Identifier Name,
    List<MethodParameter>? MethodParams,
    MethodBodyOrAbstract MethodBody,
    MemberQualifier MemberQual,
    SamplerBodyOrEmpty SamplerBody,
    MemberTail MemberTail);

internal readonly record struct AfterIdentTail(
    byte Kind, // 1 = GenericMethod, 2 = DotMethod, 3 = DirectMethod, 4 = Sampler, 5 = Member
    ShaderExpressionList? GenArgs = null,
    Identifier? SubName = null,
    List<MethodParameter>? Params = null,
    MethodBodyOrAbstract Body = default,
    MemberQualifier Qual = default,
    SamplerBodyOrEmpty Sampler = default,
    MemberTail Member = default);

internal readonly record struct ColonTailResult(
    bool IsSampler,
    SamplerBodyOrEmpty Sampler = default,
    Expression? InitialValue = null);

/// <summary>
/// AST construction helpers used by the Parlot source-generated SDSL/SDFX parser.
/// All lexing and token recognition is handled by Parlot's built-in combinators.
/// </summary>
internal static class ParlotSDSLHelpers
{
    public const string AsciiIdentifierPart = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_";

    public static readonly string IdentifierPartChars = AsciiIdentifierPart
        + new string(Enumerable.Range(0x80, 0xFFFE - 0x80 + 1).Select(static i => (char)i).ToArray());

    private static readonly FrozenSet<string> KeywordsSet = Reserved.Keywords.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KeywordsLookup = KeywordsSet.GetAlternateLookup<ReadOnlySpan<char>>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsKeyword(ReadOnlySpan<char> span) => KeywordsLookup.Contains(span);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsKeyword(string name) => KeywordsSet.Contains(name);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Literal CreateHexOrIntLiteral(ulong value, string suffix, TextLocation loc)
    {
        if (suffix.Length == 0)
            return new HexLiteral(value, loc);

        var parsedSuffix = ParseIntegerSuffix(suffix);
        if ((suffix is "l" or "L") && value > int.MaxValue)
            parsedSuffix = parsedSuffix with { Signed = false };
        return new IntegerLiteral(parsedSuffix, unchecked((long)value), loc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Literal CreateIntLiteral(ulong value, string suffix, bool isOctal, TextLocation loc)
    {
        if (suffix.Length == 0)
            return IntegerLiteral.FromUnsuffixed(value, loc);

        var parsedSuffix = ParseIntegerSuffix(suffix);
        if (isOctal && (suffix is "l" or "L") && value > int.MaxValue)
            parsedSuffix = parsedSuffix with { Signed = false };
        return new IntegerLiteral(parsedSuffix, unchecked((long)value), loc);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Suffix ParseIntegerSuffix(string suffix) => suffix switch
    {
        "u" or "U" or "ul" or "uL" or "Ul" or "UL" or "lu" or "lU" or "Lu" or "LU" or "u32" => new Suffix(32, false, false),
        "l" or "L" or "i32" => new Suffix(32, false, true),
        "ll" or "LL" or "i64" => new Suffix(64, false, true),
        _ => new Suffix(64, false, false),
    };

    public static ShaderElementModifiers CombineElementModifiers(IReadOnlyList<ElementModifierKind> modifiers)
    {
        var m = default(ShaderElementModifiers);
        for (var i = 0; i < modifiers.Count; i++)
        {
            switch (modifiers[i])
            {
                case ElementModifierKind.Stage: m.IsStaged = true; break;
                case ElementModifierKind.Static: m.IsStatic = true; m.StorageClass = StorageClass.Static; break;
                case ElementModifierKind.Override: m.IsOverride = true; m.HasMethodOnly = true; break;
                case ElementModifierKind.Clone: m.IsClone = true; m.HasMethodOnly = true; break;
                case ElementModifierKind.Abstract: m.IsAbstract = true; m.HasMethodOnly = true; break;
                case ElementModifierKind.Inline: m.HasMethodOnly = true; break;
                case ElementModifierKind.Compose: m.IsCompose = true; m.HasMemberOnly = true; break;
                case ElementModifierKind.Stream: m.StreamKind = StreamKind.Stream; m.HasMemberOnly = true; break;
                case ElementModifierKind.PatchStream: m.StreamKind = StreamKind.PatchStream; m.HasMemberOnly = true; break;
                case ElementModifierKind.Linear: m.Interpolation = InterpolationModifier.Linear; m.HasMemberOnly = true; break;
                case ElementModifierKind.Centroid: m.Interpolation = InterpolationModifier.Centroid; m.HasMemberOnly = true; break;
                case ElementModifierKind.NoInterpolation: m.Interpolation = InterpolationModifier.NoInterpolation; m.HasMemberOnly = true; break;
                case ElementModifierKind.NoPerspective: m.Interpolation = InterpolationModifier.NoPerspective; m.HasMemberOnly = true; break;
                case ElementModifierKind.Sample: m.Interpolation = InterpolationModifier.Sample; m.HasMemberOnly = true; break;
                case ElementModifierKind.Extern: m.StorageClass = StorageClass.Extern; m.HasMemberOnly = true; break;
                case ElementModifierKind.Precise: m.StorageClass = StorageClass.Precise; m.HasMemberOnly = true; break;
                case ElementModifierKind.Shared: m.StorageClass = StorageClass.Shared; m.HasMemberOnly = true; break;
                case ElementModifierKind.GroupShared: m.StorageClass = StorageClass.GroupShared; m.HasMemberOnly = true; break;
                case ElementModifierKind.Uniform: m.StorageClass = StorageClass.Uniform; m.HasMemberOnly = true; break;
                case ElementModifierKind.Volatile: m.StorageClass = StorageClass.Volatile; m.HasMemberOnly = true; break;
                case ElementModifierKind.Const: m.TypeModifier = TypeModifier.Const; m.HasMemberOnly = true; break;
                case ElementModifierKind.RowMajor: m.TypeModifier = TypeModifier.RowMajor; m.HasMemberOnly = true; break;
                case ElementModifierKind.ColumnMajor: m.TypeModifier = TypeModifier.ColumnMajor; m.HasMemberOnly = true; break;
            }
        }
        return m;
    }

    public static string MinPrecisionTo32Bit(string name)
    {
        if (!name.StartsWith("min1", StringComparison.Ordinal))
            return name;
        foreach (var (minPrecision, scalar) in (ReadOnlySpan<(string, string)>)[("min16float", "float"), ("min10float", "float"), ("min16int", "int"), ("min12int", "int"), ("min16uint", "uint")])
        {
            if (name.StartsWith(minPrecision, StringComparison.Ordinal))
            {
                var fullPrecision = scalar + name[minPrecision.Length..];
                if (SymbolType.TryGetNumeric(fullPrecision, out _) || SymbolType.IsOneRowOrColumnMatrix(fullPrecision, out _))
                    return fullPrecision;
            }
        }
        return name;
    }

    public static void NormalizeNumericTemplate(TypeName name)
    {
        if (name.Generics.Count == 2 && name.Name == "vector"
            && name.Generics[0] is TypeName { Generics.Count: 0, ArraySize: null } vScalar
            && name.Generics[1] is IntegerLiteral size
            && ScalarType.Types.ContainsKey(vScalar.Name))
        {
            name.Name = $"{vScalar.Name}{size.Value}";
            name.Generics = [];
        }
        else if (name.Generics.Count == 3 && name.Name == "matrix"
            && name.Generics[0] is TypeName { Generics.Count: 0, ArraySize: null } mScalar
            && name.Generics[1] is IntegerLiteral rows
            && name.Generics[2] is IntegerLiteral cols
            && ScalarType.Types.ContainsKey(mScalar.Name))
        {
            name.Name = $"{mScalar.Name}{rows.Value}x{cols.Value}";
            name.Generics = [];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TextLocation CreateLocation(string buffer, int start, int end)
    {
        if ((uint)start < (uint)end)
        {
            var c = buffer[start];
            if (c <= ' ' || c == '/')
                start = SkipLeadingTrivia(buffer, start, end);
        }
        return new(buffer.AsMemory(), start..end);
    }

    internal static int SkipLeadingTrivia(string buffer, int start, int end)
    {
        var i = start;
        while (i < end)
        {
            var c = buffer[i];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                i++;
                continue;
            }
            if (c == '/' && i + 1 < end)
            {
                var next = buffer[i + 1];
                if (next == '/')
                {
                    i += 2;
                    while (i < end && buffer[i] != '\n')
                        i++;
                    continue;
                }
                if (next == '*')
                {
                    i += 2;
                    while (i + 1 < end && !(buffer[i] == '*' && buffer[i + 1] == '/'))
                        i++;
                    i = i + 1 < end ? i + 2 : end;
                    continue;
                }
            }
            break;
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TextLocation SpanLocation(TextLocation first, TextLocation last)
        => new(first.Original, first.Range.Start..last.Range.End);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Expression CreateUnary(Operator op, Expression operand, TextLocation loc)
    {
        if (op == Operator.Minus)
        {
            if (operand is IntegerLiteral intLit)
                return intLit.Negate(loc);
            if (operand is FloatLiteral floatLit)
                return new FloatLiteral(floatLit.Suffix, -floatLit.DoubleValue, loc) { Unsuffixed = floatLit.Unsuffixed };
        }
        return new PrefixExpression(op, operand, loc);
    }

    public static Expression CreatePostfixChain(Expression source, IReadOnlyList<Expression> accessors, Expression? trailingIncDec, TextLocation fullLoc)
    {
        if (accessors.Count == 0 && trailingIncDec is null)
            return source;
        var chain = new AccessorChainExpression(source, fullLoc);
        for (var i = 0; i < accessors.Count; i++)
            chain.Accessors.Add(accessors[i]);
        if (trailingIncDec is not null)
            chain.Accessors.Add(trailingIncDec);
        return chain;
    }

    public static bool TryBuildPrimaryCallOrIdent(
        string name,
        TextLocation headLoc,
        IdentPrimaryTail tail,
        TextLocation fullLoc,
        [MaybeNullWhen(false)] out Expression result)
    {
        result = null!;

        if (tail.Kind == 0)
        {
            if (name == "true")
            {
                result = new BoolLiteral(true, fullLoc);
                return true;
            }
            if (name == "false")
            {
                result = new BoolLiteral(false, fullLoc);
                return true;
            }
            if (KeywordsSet.Contains(name))
                return false;

            result = new Identifier(name, fullLoc);
            return true;
        }

        if (tail.Kind == 1)
        {
            var args = tail.Args!;
            if (SymbolType.TryGetNumeric(name, out var numericType))
            {
                for (var i = 0; i < args.Values.Count; i++)
                {
                    if (args.Values[i] is StringLiteral)
                        return false;
                }

                if (numericType is ScalarType)
                {
                    if (args.Values.Count != 1)
                        return false;
                    result = new ExpressionLiteral(args.Values[0], new TypeName(name, headLoc), fullLoc);
                    return true;
                }
                if (numericType is VectorType vec)
                {
                    if (args.Values.Count == 0 || args.Values.Count > vec.Size)
                        return false;
                    result = new VectorLiteral(new TypeName(name, headLoc), fullLoc)
                    {
                        Values = args.Values
                    };
                    return true;
                }
                if (numericType is MatrixType mat)
                {
                    if (args.Values.Count == 0 || args.Values.Count > mat.Rows * mat.Columns)
                        return false;
                    result = new MatrixLiteral(new TypeName(name, headLoc), mat.Columns, mat.Rows, fullLoc)
                    {
                        Values = args.Values
                    };
                    return true;
                }
            }

            if (SymbolType.IsOneRowOrColumnMatrix(name, out _))
                return false;

            if (KeywordsSet.Contains(name))
                return false;

            result = new MethodCall(new Identifier(name, headLoc), args, fullLoc);
            return true;
        }

        if (KeywordsSet.Contains(name))
            return false;

        result = new GenericIdentifier(new Identifier(name, headLoc), tail.Args!, fullLoc);
        return true;
    }

    public static void SetLoopAttribute(Flow flow, ShaderAttribute? attr)
    {
        if (attr is null)
            return;
        if (flow is While w) w.Attribute = attr;
        else if (flow is DoWhile dw) dw.Attribute = attr;
        else if (flow is For f) f.Attribute = attr;
    }

    public static void SetDeclaredVarTypeName(DeclaredVariableAssign assign, bool isConst, TypeName typeName)
    {
        assign.IsConst = isConst;
        assign.ReplaceTypeName(typeName);
    }

    public static Mixin CreateMixinStatement(Specification.MixinKindSDFX kind, Expression expression, TextLocation loc)
    {
        if (kind is Specification.MixinKindSDFX.ComposeSet or Specification.MixinKindSDFX.Child or Specification.MixinKindSDFX.Macro
            && expression is AssignExpression { Target: Identifier variable, Value: { } value } assign)
        {
            if (assign.Operator == AssignOperator.Plus && kind == Specification.MixinKindSDFX.ComposeSet)
                kind = Specification.MixinKindSDFX.ComposeAdd;
            return new Mixin(kind, variable, value, loc);
        }
        return new Mixin(kind, null, expression, loc);
    }

    public static bool TryBuildShaderElement(
        ShaderAttributeList? attrs,
        IReadOnlyList<ElementModifierKind>? modList,
        TypeName tn,
        ElementAfterTypeResult tail,
        TextLocation loc,
        [MaybeNullWhen(false)] out ShaderElement result)
    {
        result = null!;
        var mods = modList is { Count: > 0 } ? CombineElementModifiers(modList) : default;

        if (tail.Kind == 1) // Method
        {
            if (mods.HasMemberOnly)
                return false;
            var bodyInfo = tail.MethodBody;
            if (bodyInfo.IsAbstract)
            {
                if (!mods.IsAbstract || tail.Qualifier is not null)
                    return false;
                result = new ShaderMethod(tn, tail.Name, loc, isAbstract: true)
                {
                    Parameters = tail.MethodParams ?? []
                };
                return true;
            }
            if (mods.IsAbstract)
                return false;
            result = new ShaderMethod(tn, tail.Name, loc)
            {
                Qualifier = tail.Qualifier,
                Parameters = tail.MethodParams ?? [],
                ReturnSemantic = bodyInfo.ReturnSemantic,
                Body = bodyInfo.Body,
                Attributes = attrs?.Attributes,
                IsStaged = mods.IsStaged,
                IsClone = mods.IsClone,
                IsOverride = mods.IsOverride,
                IsStatic = mods.IsStatic,
            };
            return true;
        }

        if (tail.Kind == 2) // Sampler with { ... };
        {
            if (attrs is not null || mods.HasMethodOnly || mods.HasMemberOnly || mods.IsStatic)
                return false;
            if (tn.Generics.Count != 0 || tn.ArraySize is not null)
                return false;
            if (tn.Name == "SamplerState")
            {
                result = new ShaderSamplerState(tail.Name, loc)
                {
                    IsStaged = mods.IsStaged,
                    Parameters = tail.SamplerBody.Parameters ?? [],
                    IgnoredRegister = tail.MemberQual.Register,
                };
                return true;
            }
            if (tn.Name == "SamplerComparisonState")
            {
                result = new ShaderSamplerComparisonState(tail.Name, loc)
                {
                    IsStaged = mods.IsStaged,
                    Parameters = tail.SamplerBody.Parameters ?? [],
                    IgnoredRegister = tail.MemberQual.Register,
                };
                return true;
            }
            return false;
        }

        // Kind == 3: Member (or parameterless SamplerState/SamplerComparisonState)
        if (mods.HasMethodOnly)
            return false;

        var mTail = tail.MemberTail;
        if (attrs is null && !mods.HasMemberOnly && !mods.IsStatic
            && mTail.ArraySize is null && mTail.InitialValue is null
            && tn.Generics.Count == 0 && tn.ArraySize is null)
        {
            if (tn.Name == "SamplerState")
            {
                result = new ShaderSamplerState(tail.Name, loc)
                {
                    IsStaged = mods.IsStaged,
                    IgnoredRegister = mTail.Register,
                };
                return true;
            }
            if (tn.Name == "SamplerComparisonState")
            {
                result = new ShaderSamplerComparisonState(tail.Name, loc)
                {
                    IsStaged = mods.IsStaged,
                    IgnoredRegister = mTail.Register,
                };
                return true;
            }
        }

        if (mTail.ArraySize is not null)
            tn.ArraySize = mTail.ArraySize;

        result = new ShaderMember(tn, tail.Name, mTail.InitialValue, loc)
        {
            Semantic = mTail.Semantic,
            IgnoredRegister = mTail.Register,
            Attributes = attrs?.Attributes,
            IsStaged = mods.IsStaged,
            IsCompose = mods.IsCompose,
            Interpolation = mods.Interpolation,
            StreamKind = mods.StreamKind,
            StorageClass = mods.StorageClass,
            TypeModifier = mods.TypeModifier,
        };
        return true;
    }

    public static ShaderClass BuildShaderClass(
        ShaderAttributeList? attributes,
        bool isInternal,
        Identifier name,
        ShaderParameterDeclarations? generics,
        IReadOnlyList<IdentifierBase>? mixins,
        IReadOnlyList<ShaderElement> elements,
        TextLocation loc)
    {
        var shaderClass = new ShaderClass(name, loc)
        {
            Internal = isInternal,
            Attributes = attributes,
            Generics = generics,
        };
        if (mixins is List<IdentifierBase> ml)
            shaderClass.Mixins = ml;
        else if (mixins is not null)
        {
            for (var i = 0; i < mixins.Count; i++)
                shaderClass.Mixins.Add(mixins[i]);
        }
        for (var i = 0; i < elements.Count; i++)
        {
            var e = elements[i];
            if (e is ShaderMethod method)
                LocalStructs.Hoist(shaderClass, method);
            shaderClass.Elements.Add(e);
        }
        return shaderClass;
    }

    public static TypeDef BuildTypeDef(TypeName baseType, IReadOnlyList<(Identifier Name, List<Expression> ArraySize)> entries, TextLocation loc)
    {
        var typeDef = new TypeDef(loc);
        for (var i = 0; i < entries.Count; i++)
        {
            var (name, arraySize) = entries[i];
            List<Expression>? sizes = baseType.ArraySize != null || arraySize != null
                ? [.. baseType.ArraySize ?? [], .. arraySize ?? []]
                : null;
            typeDef.Names.Add((name, new TypeName(baseType.Name, baseType.Info) { Generics = baseType.Generics, ArraySize = sizes }));
        }
        return typeDef;
    }

    public static ShaderFile BuildShaderFile(IReadOnlyList<Node> items, TextLocation loc)
    {
        var file = new ShaderFile(loc);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is ShaderNamespace ns)
                file.Namespaces.Add(ns);
            else if (items[i] is ShaderDeclaration decl)
                file.RootDeclarations.Add(decl);
        }
        return file;
    }
}
