// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDFX.AST;
using Stride.Shaders.Parsing.SDSL;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Spirv;

namespace Stride.Shaders.Parsing.Parlot;

public enum NumericConstructorKind : byte
{
    None = 0,
    Scalar = 1,
    Vector = 2,
    Matrix = 3,
}

public readonly record struct NumericConstructorInfo(NumericConstructorKind Kind, byte Rows, byte Cols);

public enum ElementModifierKind : byte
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

public struct ShaderElementModifiers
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

public readonly record struct MemberQualifier(Identifier? Semantic, TextLocation? Register);

public readonly record struct MemberTail(
    List<Expression>? ArraySize,
    Expression? InitialValue,
    Identifier? Semantic,
    TextLocation? Register);

public readonly record struct IdentPrimaryTail(
    byte Kind,
    ShaderExpressionList? Args);

public readonly record struct MethodBodyOrAbstract(
    bool IsAbstract,
    Identifier? ReturnSemantic,
    BlockStatement? Body);

public readonly record struct SamplerBodyOrEmpty(
    List<SamplerStateParameter>? Parameters);

public readonly record struct ElementAfterTypeResult(
    byte Kind, // 1 = Method, 2 = Sampler, 3 = Member
    IdentifierBase? Qualifier,
    Identifier Name,
    List<MethodParameter>? MethodParams,
    MethodBodyOrAbstract MethodBody,
    MemberQualifier MemberQual,
    SamplerBodyOrEmpty SamplerBody,
    MemberTail MemberTail);

public readonly record struct AfterIdentTail(
    byte Kind, // 1 = GenericMethod, 2 = DotMethod, 3 = DirectMethod, 4 = Sampler, 5 = Member
    ShaderExpressionList? GenArgs = null,
    Identifier? SubName = null,
    List<MethodParameter>? Params = null,
    MethodBodyOrAbstract Body = default,
    MemberQualifier Qual = default,
    SamplerBodyOrEmpty Sampler = default,
    MemberTail Member = default);

public readonly record struct ColonTailResult(
    bool IsSampler,
    SamplerBodyOrEmpty Sampler = default,
    Expression? InitialValue = null);

/// <summary>
/// Shared scanning and AST construction helpers used by both the Parlot fluent compiled parser
/// and the Parlot source-generated parser.
/// </summary>
public static class ParlotSDSLHelpers
{
    public const string AsciiIdentifierPart = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_";

    public static readonly string IdentifierPartChars = AsciiIdentifierPart
        + new string(Enumerable.Range(0x80, 0xFFFE - 0x80 + 1).Select(static i => (char)i).ToArray());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIdentStartCodePoint(int c)
        => c == '_' || (c < 0x10000 && char.IsLetter((char)c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIdentPartCodePoint(int c)
        => c == '_' || (c < 0x10000 && char.IsLetterOrDigit((char)c));

    private static readonly FrozenSet<string> KeywordsSet = Reserved.Keywords.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KeywordsLookup = KeywordsSet.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeNamesSet = Reserved.TypeNames.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeNamesLookup = TypeNamesSet.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenDictionary<string, NumericConstructorInfo> NumericConstructors;
    private static readonly FrozenDictionary<string, NumericConstructorInfo>.AlternateLookup<ReadOnlySpan<char>> NumericConstructorsLookup;

    private static readonly FrozenDictionary<string, ElementModifierKind> ElementModifiersMap;
    private static readonly FrozenDictionary<string, ElementModifierKind>.AlternateLookup<ReadOnlySpan<char>> ElementModifiersLookup;

    static ParlotSDSLHelpers()
    {
        var ctors = new Dictionary<string, NumericConstructorInfo>(StringComparer.Ordinal);
        string[] baseTypes = ["bool", "half", "float", "double", "short", "ushort", "int", "uint", "long", "ulong"];
        foreach (var t in baseTypes)
        {
            ctors[t] = new(NumericConstructorKind.Scalar, 1, 1);
            if (SymbolType.TryGetNumeric($"{t}1", out var s1) && s1 is ScalarType)
                ctors[$"{t}1"] = new(NumericConstructorKind.Scalar, 1, 1);
            if (SymbolType.TryGetNumeric($"{t}1x1", out var s11) && s11 is ScalarType)
                ctors[$"{t}1x1"] = new(NumericConstructorKind.Scalar, 1, 1);

            for (byte r = 2; r <= 4; r++)
            {
                ctors[$"{t}{r}"] = new(NumericConstructorKind.Vector, r, 1);
                for (byte c = 2; c <= 4; c++)
                    ctors[$"{t}{r}x{c}"] = new(NumericConstructorKind.Matrix, r, c);
            }
        }
        NumericConstructors = ctors.ToFrozenDictionary(StringComparer.Ordinal);
        NumericConstructorsLookup = NumericConstructors.GetAlternateLookup<ReadOnlySpan<char>>();

        var mods = new Dictionary<string, ElementModifierKind>(StringComparer.Ordinal)
        {
            ["stage"] = ElementModifierKind.Stage,
            ["static"] = ElementModifierKind.Static,
            ["override"] = ElementModifierKind.Override,
            ["clone"] = ElementModifierKind.Clone,
            ["abstract"] = ElementModifierKind.Abstract,
            ["inline"] = ElementModifierKind.Inline,
            ["compose"] = ElementModifierKind.Compose,
            ["stream"] = ElementModifierKind.Stream,
            ["patchstream"] = ElementModifierKind.PatchStream,
            ["linear"] = ElementModifierKind.Linear,
            ["centroid"] = ElementModifierKind.Centroid,
            ["nointerpolation"] = ElementModifierKind.NoInterpolation,
            ["noperspective"] = ElementModifierKind.NoPerspective,
            ["sample"] = ElementModifierKind.Sample,
            ["extern"] = ElementModifierKind.Extern,
            ["precise"] = ElementModifierKind.Precise,
            ["shared"] = ElementModifierKind.Shared,
            ["groupshared"] = ElementModifierKind.GroupShared,
            ["uniform"] = ElementModifierKind.Uniform,
            ["volatile"] = ElementModifierKind.Volatile,
            ["const"] = ElementModifierKind.Const,
            ["row_major"] = ElementModifierKind.RowMajor,
            ["column_major"] = ElementModifierKind.ColumnMajor,
        };
        ElementModifiersMap = mods.ToFrozenDictionary(StringComparer.Ordinal);
        ElementModifiersLookup = ElementModifiersMap.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public const string NumberStartHints = "0123456789.";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentPart(char c)
        => (uint)(c - 'a') <= ('z' - 'a')
        || (uint)(c - 'A') <= ('Z' - 'A')
        || (uint)(c - '0') <= ('9' - '0')
        || c == '_'
        || (c >= 0x80 && char.IsLetterOrDigit(c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsKeyword(ReadOnlySpan<char> span) => KeywordsLookup.Contains(span);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsKeyword(string name) => KeywordsSet.Contains(name);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsUnsignedIntTarget(ReadOnlySpan<char> span)
        => span.SequenceEqual("int") || (span.StartsWith("int") && TypeNamesLookup.Contains(span));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetNumericConstructor(ReadOnlySpan<char> span, out NumericConstructorInfo info)
        => NumericConstructorsLookup.TryGetValue(span, out info);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetElementModifier(ReadOnlySpan<char> span, out ElementModifierKind kind)
        => ElementModifiersLookup.TryGetValue(span, out kind);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ScanRegisterBody(ReadOnlySpan<char> span)
    {
        var idx = span.IndexOf(')');
        return idx >= 0 ? idx + 1 : 0;
    }

    /// <summary>
    /// Scans an SDSL/HLSL number literal (hex, float, or integer with optional suffix) in a single pass.
    /// </summary>
    public static int ScanNumberLiteral(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return 0;

        var c0 = span[0];
        if (c0 == '.')
        {
            // .digits [exponent] [floatSuffix]
            if (span.Length < 2 || !IsAsciiDigit(span[1]))
                return 0;
            var i = 2;
            while (i < span.Length && IsAsciiDigit(span[i]))
                i++;
            return ScanFloatTail(span, i);
        }

        if (!IsAsciiDigit(c0))
            return 0;

        // Hex: 0x... or 0X...
        if (c0 == '0' && span.Length >= 2 && (span[1] == 'x' || span[1] == 'X'))
        {
            var i = 2;
            while (i < span.Length && IsHexDigit(span[i]))
                i++;
            if (i == 2)
                return 0;
            var suffixStart = i;
            while (i < span.Length && IsIdentPart(span[i]))
                i++;
            if (i > suffixStart && !TryParseIntegerSuffix(span[suffixStart..i], out _))
                return 0;
            return i;
        }

        // Decimal digits
        var pos = 1;
        while (pos < span.Length && IsAsciiDigit(span[pos]))
            pos++;

        if (pos < span.Length)
        {
            var next = span[pos];
            if (next == '.')
            {
                pos++;
                while (pos < span.Length && IsAsciiDigit(span[pos]))
                    pos++;
                return ScanFloatTail(span, pos);
            }
            if (next == 'e' || next == 'E')
            {
                return ScanFloatTail(span, pos);
            }
            var floatSuffixLen = MatchFloatSuffixLength(span[pos..]);
            if (floatSuffixLen > 0)
            {
                return pos + floatSuffixLen;
            }
        }

        // Integer literal (decimal or octal)
        if (pos > 1 && c0 == '0')
        {
            for (var j = 1; j < pos; j++)
            {
                if (span[j] > '7')
                    return 0;
            }
        }

        var intSuffixStart = pos;
        while (pos < span.Length && IsIdentPart(span[pos]))
            pos++;
        if (pos > intSuffixStart && !TryParseIntegerSuffix(span[intSuffixStart..pos], out _))
            return 0;
        return pos;
    }

    private static int ScanFloatTail(ReadOnlySpan<char> span, int pos)
    {
        if (pos < span.Length && (span[pos] == 'e' || span[pos] == 'E'))
        {
            pos++;
            if (pos < span.Length && (span[pos] == '+' || span[pos] == '-'))
                pos++;
            if (pos >= span.Length || !IsAsciiDigit(span[pos]))
                return 0;
            pos++;
            while (pos < span.Length && IsAsciiDigit(span[pos]))
                pos++;
        }

        if (pos < span.Length)
            pos += MatchFloatSuffixLength(span[pos..]);
        return pos;
    }

    public static bool TryCreateNumberLiteral(ReadOnlySpan<char> text, TextLocation loc, [MaybeNullWhen(false)] out Literal literal)
    {
        literal = null;
        if (text.IsEmpty)
            return false;

        // Hex
        if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
        {
            var i = 2;
            ulong sum = 0;
            while (i < text.Length && IsHexDigit(text[i]))
            {
                if ((sum >> 60) != 0)
                    return false;
                sum = (sum << 4) + (uint)HexVal(text[i]);
                i++;
            }
            var suffixSpan = text[i..];
            if (suffixSpan.IsEmpty)
            {
                literal = new HexLiteral(sum, loc);
                return true;
            }
            if (!TryParseIntegerSuffix(suffixSpan, out var hexSuffix))
                return false;
            if ((suffixSpan is "l" or "L") && sum > int.MaxValue)
                hexSuffix = hexSuffix with { Signed = false };
            literal = new IntegerLiteral(hexSuffix, unchecked((long)sum), loc);
            return true;
        }

        // Determine if float or integer
        var hasDotOrExp = false;
        var digitEnd = 0;
        if (text[0] == '.')
        {
            hasDotOrExp = true;
        }
        else
        {
            while (digitEnd < text.Length && IsAsciiDigit(text[digitEnd]))
                digitEnd++;
            if (digitEnd < text.Length && (text[digitEnd] == '.' || text[digitEnd] == 'e' || text[digitEnd] == 'E' || MatchFloatSuffixLength(text[digitEnd..]) > 0))
                hasDotOrExp = true;
        }

        if (hasDotOrExp)
        {
            var numberEnd = text.Length;
            Suffix? floatSuffix = null;
            // Check suffix at the end: f16, f32, f64, h, f, d
            if (text.Length >= 3 && text[^3] == 'f' && text[^2] == '1' && text[^1] == '6')
            {
                floatSuffix = new Suffix(16, true, true);
                numberEnd -= 3;
            }
            else if (text.Length >= 3 && text[^3] == 'f' && text[^2] == '3' && text[^1] == '2')
            {
                floatSuffix = new Suffix(32, true, true);
                numberEnd -= 3;
            }
            else if (text.Length >= 3 && text[^3] == 'f' && text[^2] == '6' && text[^1] == '4')
            {
                floatSuffix = new Suffix(64, true, true);
                numberEnd -= 3;
            }
            else
            {
                switch (text[^1])
                {
                    case 'h': floatSuffix = new Suffix(16, true, true); numberEnd--; break;
                    case 'f': floatSuffix = new Suffix(32, true, true); numberEnd--; break;
                    case 'd': floatSuffix = new Suffix(64, true, true); numberEnd--; break;
                }
            }

            if (!double.TryParse(text[..numberEnd], NumberStyles.Float, CultureInfo.InvariantCulture, out var dval))
                return false;

            literal = floatSuffix is { } fs
                ? new FloatLiteral(fs, dval, loc)
                : new FloatLiteral(new Suffix(32, true, true), dval, loc) { Unsuffixed = true };
            return true;
        }

        // Integer (decimal or octal)
        var digits = text[..digitEnd];
        var octal = digits.Length > 1 && digits[0] == '0';
        var radix = octal ? 8UL : 10UL;
        ulong value = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = (uint)(digits[i] - '0');
            if (octal && digit > 7)
                return false;
            if (value > (ulong.MaxValue - digit) / radix)
                return false;
            value = value * radix + digit;
        }

        var intSuffixSpan = text[digitEnd..];
        if (intSuffixSpan.IsEmpty)
        {
            literal = IntegerLiteral.FromUnsuffixed(value, loc);
            return true;
        }
        if (!TryParseIntegerSuffix(intSuffixSpan, out var intSuffix))
            return false;
        if ((intSuffixSpan is "l" or "L") && octal && value > int.MaxValue)
            intSuffix = intSuffix with { Signed = false };
        literal = new IntegerLiteral(intSuffix, unchecked((long)value), loc);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexDigit(char c)
        => (uint)(c - '0') <= 9
        || (uint)(c - 'a') <= 5
        || (uint)(c - 'A') <= 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HexVal(char c)
    {
        if (c <= '9') return c - '0';
        if (c <= 'F') return c - 'A' + 10;
        return c - 'a' + 10;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchFloatSuffixLength(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return 0;
        switch (span[0])
        {
            case 'f':
                if (span.Length >= 3 && ((span[1] == '1' && span[2] == '6') || (span[1] == '3' && span[2] == '2') || (span[1] == '6' && span[2] == '4')))
                    return 3;
                return 1;
            case 'h':
            case 'd':
                return 1;
            default:
                return 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseIntegerSuffix(ReadOnlySpan<char> span, out Suffix suffix)
    {
        switch (span)
        {
            case "u" or "U" or "ul" or "uL" or "Ul" or "UL" or "lu" or "lU" or "Lu" or "LU" or "u32":
                suffix = new Suffix(32, false, false);
                return true;
            case "l" or "L" or "i32":
                suffix = new Suffix(32, false, true);
                return true;
            case "ll" or "LL" or "i64":
                suffix = new Suffix(64, false, true);
                return true;
            case "ull" or "uLL" or "Ull" or "ULL" or "llu" or "llU" or "LLu" or "LLU" or "u64":
                suffix = new Suffix(64, false, false);
                return true;
            default:
                suffix = default;
                return false;
        }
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
        => new(buffer.AsMemory(), start..end);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Expression AppendPostfix(Expression source, Expression accessor, TextLocation fullLoc)
    {
        if (source is AccessorChainExpression chain)
        {
            chain.Accessors.Add(accessor);
            chain.Info = fullLoc;
            return chain;
        }
        var newChain = new AccessorChainExpression(source, fullLoc);
        newChain.Accessors.Add(accessor);
        return newChain;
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

    public static ParseResult CreateParseResult(string code, ShaderFile? ast, int errorOffset, string? errorMessage)
    {
        var result = new ParseResult { AST = ast };
        if (ast is null)
        {
            var scanner = new Scanner(code);
            var clampedOffset = Math.Clamp(errorOffset, 0, code.Length);
            result.Errors.Add(new ParseError(errorMessage ?? SDSLErrorMessages.SDSL0001, new ErrorLocation(scanner, clampedOffset), code.AsMemory()));
        }
        return result;
    }
}
