using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.SDSL;


public interface ILiteralParser<TResult>
{
    public bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out TResult literal, in ParseError? error = null)
        where TScanner : struct, IScanner;
}

public record struct LiteralsParser : IParser<Literal>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal literal, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Vector(ref scanner, result, out var v, orError))
        {
            literal = v;
            return true;
        }
        else if (Matrix(ref scanner, result, out var m, orError))
        {
            literal = m;
            return true;
        }
        else if (GenericIdentifier(ref scanner, result, out var g, orError))
        {
            literal = g;
            return true;
        }
        else if (Identifier(ref scanner, result, out var i, orError))
        {
            literal = i;
            return true;
        }
        else if (Number(ref scanner, result, out var n, orError))
        {
            literal = n;
            return true;
        }
        else if (Boolean(ref scanner, result, out var b, orError))
        {
            literal = b;
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out literal, position, orError);
    }
    public static bool Literal<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal literal, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new LiteralsParser().Match(ref scanner, result, out literal, in orError);
    public static bool Identifier<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Identifier identifier, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new IdentifierParser().Match(ref scanner, result, out identifier, orError);
    public static bool GenericIdentifier<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out GenericIdentifier parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new GenericIdentifierParser().Match(ref scanner, result, out parsed, orError);
    public static bool IdentifierBase<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out IdentifierBase parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (GenericIdentifier(ref scanner, result, out var g, orError))
        {
            parsed = g;
            return true;
        }
        if (Identifier(ref scanner, result, out var i, orError))
        {
            parsed = i;
            return true;
        }

        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }

    public static bool TypeNameLiteral<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        parsed = null!;
        if (TypeNameLiteral(ref scanner, result, out var tn, orError))
        {
            parsed = tn;
            return true;
        }
        else return false;
    }
    public static bool TypeName<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out TypeName name, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        name = null!;
        var position = scanner.Position;
        if (Tokens.Char('_', ref scanner) || Tokens.Letter(ref scanner))
        {
            scanner.Advance(1);
            while (Tokens.LetterOrDigit(ref scanner) || Tokens.Char('_', ref scanner))
                scanner.Advance(1);
            var identifier = new Identifier(scanner.Memory[position..scanner.Position].ToString(), scanner[position..scanner.Position]);
            // HLSL's `unsigned int` (also `unsigned int2`, `unsigned int2x2`) is `uint`
            if (identifier.Name == "unsigned")
            {
                if (!Parsers.Spaces1(ref scanner, result, out _))
                    return Parsers.Exit(ref scanner, result, out name, position, orError);
                var intPosition = scanner.Position;
                while (Tokens.LetterOrDigit(ref scanner) || Tokens.Char('_', ref scanner))
                    scanner.Advance(1);
                var intName = scanner.Memory[intPosition..scanner.Position].ToString();
                if (intName != "int" && !(intName.StartsWith("int") && Reserved.TypeNames.Contains(intName)))
                    return Parsers.Exit(ref scanner, result, out name, position, orError);
                identifier = new Identifier($"u{intName}", scanner[position..scanner.Position]);
            }
            name = new TypeName(MinPrecisionTo32Bit(identifier.Name), scanner[position..scanner.Position]);

            var intermediate = scanner.Position;

            if (Parsers.FollowedBy(ref scanner, Tokens.Char('<'), withSpaces: true, advance: true))
            {
                Parsers.Spaces0(ref scanner, result, out _);
                Parsers.Repeat(ref scanner, result, TypeNameOrNumber, out List<Literal>? generics, 1, withSpaces: true, separator: ",");
                if (!Parsers.FollowedBy(ref scanner, Tokens.Char('>'), withSpaces: true, advance: true))
                    return Parsers.Exit(ref scanner, result, out name, position);
                name.Info = scanner[position..scanner.Position];
                if (generics != null)
                    name.Generics = generics;
                // HLSL's vector<float, 3> is float3, and matrix<float, 3, 4> is float3x4
                if (NumericTemplateName(name) is { } numericName)
                {
                    name.Name = numericName;
                    name.Generics = [];
                }
                intermediate = scanner.Position;
            }
            else
            {
                scanner.Position = intermediate;
            }

            if (Parsers.FollowedByDelList(ref scanner, result, Parsers.ArraySizes, out List<Expression>? arraySize, withSpaces: true, advance: true))
            {
                name.Info = scanner[position..scanner.Position];
                name.ArraySize = arraySize;
            }
            else
            {
                scanner.Position = intermediate;
            }

            return true;
        }
        else return Parsers.Exit(ref scanner, result, out name, position, orError);
    }

    // HLSL's minimum-precision types are their 32-bit type, as DXC compiles them without -enable-16bit-types: min16float4 is float4
    private static string MinPrecisionTo32Bit(string name)
    {
        foreach (var (minPrecision, scalar) in (ReadOnlySpan<(string, string)>)[("min16float", "float"), ("min10float", "float"), ("min16int", "int"), ("min12int", "int"), ("min16uint", "uint")])
        {
            if (name.StartsWith(minPrecision, StringComparison.Ordinal)
                && scalar + name[minPrecision.Length..] is var fullPrecision
                && (SymbolType.TryGetNumeric(fullPrecision, out _) || SymbolType.IsOneRowOrColumnMatrix(fullPrecision, out _)))
                return fullPrecision;
        }
        return name;
    }

    // The name of vector<T, N> (TN) or matrix<T, R, C> (TRxC), or null when the type is not one of them
    private static string? NumericTemplateName(TypeName name) => (name.Name, name.Generics) switch
    {
        ("vector", [TypeName { Generics: [], ArraySize: null } scalar, IntegerLiteral size]) when ScalarType.Types.ContainsKey(scalar.Name)
            => $"{scalar.Name}{size.Value}",
        ("matrix", [TypeName { Generics: [], ArraySize: null } scalar, IntegerLiteral rows, IntegerLiteral columns]) when ScalarType.Types.ContainsKey(scalar.Name)
            => $"{scalar.Name}{rows.Value}x{columns.Value}",
        _ => null,
    };

    public static bool TypeNameOrNumber<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        if (TypeName(ref scanner, result, out var typename))
        {
            parsed = typename;
            return true;
        }
        else if (Number(ref scanner, result, out var number))
        {
            parsed = number;
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, scanner.Position, orError);
    }

    public static bool Boolean<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out BoolLiteral number, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Tokens.AnyOf(["true", "false"], ref scanner, out var matched, advance: true))
        {
            number = new(matched == "true", scanner[position..scanner.Position]);
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out number, scanner.Position, orError);
    }
    public static bool Number<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal number, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new NumberParser().Match(ref scanner, result, out number, in orError);

    public static bool Vector<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            Tokens.AnyOf(["bool", "half", "float", "double", "short", "ushort", "int", "uint", "long", "ulong"], ref scanner, out var baseType, advance: true)
        )
        {
            var tnPos = scanner.Position;

            // float1(x) and float1x1(x) are float(x); float1x3(...) is not supported yet
            var wordEnd = scanner.Position;
            while (wordEnd < scanner.Span.Length && (char.IsAsciiLetterOrDigit(scanner.Span[wordEnd]) || scanner.Span[wordEnd] == '_'))
                wordEnd++;
            var word = scanner.Span[position..wordEnd].ToString();
            var parenthesis = wordEnd;
            while (parenthesis < scanner.Span.Length && char.IsWhiteSpace(scanner.Span[parenthesis]))
                parenthesis++;
            // A declaration (float1x3 m;) is reported when its type is resolved
            if (parenthesis < scanner.Span.Length && scanner.Span[parenthesis] == '(' && SymbolType.IsOneRowOrColumnMatrix(word, out var vectorName))
                return Parsers.Exit(ref scanner, result, out parsed, position, new(string.Format(SDSLErrorMessages.SDSL0155, word, vectorName), scanner[position], scanner.Memory) { IsAboutToken = true });
            if (word != baseType && SymbolType.TryGetNumeric(word, out var oneComponentType) && oneComponentType is ScalarType)
            {
                // Then parsed as float(x) below
                scanner.Position = tnPos = wordEnd;
                baseType = word;
            }

            if (Tokens.Digit(ref scanner, 2..4, advance: true))
            {
                tnPos = scanner.Position;
                int size = scanner.Span[scanner.Position - 1] - '0';
                if (size < 2 || size > 4)
                    return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0002, scanner[scanner.Position - 1], scanner.Memory));
                Parsers.Spaces0(ref scanner, result, out _);
                if (Tokens.Char('(', ref scanner, advance: true))
                {
                    var p = new VectorLiteral(new TypeName(scanner.Memory[position..tnPos].ToString(), scanner[position..tnPos]), scanner[..]);
                    while (!scanner.IsEof)
                    {
                        Parsers.Spaces0(ref scanner, result, out _);
                        if (ExpressionParser.Expression(ref scanner, result, out var exp))
                            p.Values.Add(exp);
                        else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0001, scanner[scanner.Position], scanner.Memory));
                        Parsers.Spaces0(ref scanner, result, out _);
                        if (Tokens.Char(',', ref scanner, advance: true))
                            Parsers.Spaces0(ref scanner, result, out _);
                        else if (Tokens.Char(')', ref scanner, advance: true))
                            break;
                    }
                    if (scanner.IsEof && scanner.Span[scanner.Position - 1] != ')')
                        return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0004, scanner[scanner.Position], scanner.Memory));
                    if (p.Values.Count != size && p.Values.Count > size)
                        return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0005, scanner[scanner.Position], scanner.Memory));
                    parsed = p;
                    return true;
                }
            }
            else if (
                Parsers.FollowedBy(ref scanner, Tokens.Char('('), withSpaces: true, advance: true)
                && Parsers.FollowedByDel(ref scanner, result, ExpressionParser.Expression, out Expression? value, withSpaces: true, advance: true)
                && Parsers.FollowedBy(ref scanner, Tokens.Char(')'), withSpaces: true, advance: true)
            )
            {
                parsed = new ExpressionLiteral(value!, new TypeName(baseType, scanner[position..tnPos]), scanner[position..scanner.Position]);
                return true;
            }
            else return Parsers.Exit(ref scanner, result, out parsed, position);

        }
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
    public static bool Matrix<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out MatrixLiteral parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new MatrixParser().Match(ref scanner, result, out parsed, in orError);
    public static bool Integer<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Literal number, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => NumberParser.Integer(ref scanner, result, out number, in orError);

    public static bool StringLiteral<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out StringLiteral parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Tokens.Char('\"', ref scanner, advance: true))
        {
            var strStart = scanner.Position;
            Parsers.Until(ref scanner, '\"', advance: false);
            var strEnd = scanner.Position;
            if (Tokens.Char('\"', ref scanner, advance: true))
            {
                if (scanner.Span[position..scanner.Position].Contains('\n'))
                    return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0001, scanner[position], scanner.Memory));
                parsed = new(scanner.Span[strStart..strEnd].ToString(), scanner[position..scanner.Position]);
                return true;
            }
        }
        return Parsers.Exit(ref scanner, result, out parsed, position);
    }

    public static bool AssignOperators<TScanner>(ref TScanner scanner, ParseResult result, out AssignOperator op, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        op = AssignOperator.NOp;
        var position = scanner.Position;
        if (
            Tokens.AnyOf(
                ["<<=", ">>=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "="],
                ref scanner,
                out var matched,
                advance: true
            )
        )
        {
            // Guard: "=" must not be followed by "=" (that would be "==")
            if (matched == "=" && Tokens.Char('=', ref scanner))
            {
                scanner.Position = position;
                return false;
            }
            op = matched.ToAssignOperator();
            return true;
        }
        else return false;
    }

}


public record struct Suffix(int Size, bool IsFloatingPoint, bool Signed)
{
    public readonly override string ToString()
    {
        return (IsFloatingPoint, Signed, Size) switch
        {
            // More specific suffixes
            (true, _, 16) => "h",
            (true, _, 32) => "f",
            (true, _, 64) => "d",
            (false, false, 32) => "u",
            (false, true, 32) => "",
            (false, false, 64) => "ull",
            (false, true, 64) => "ll",

            (true, _, _) => $"f{Size}",
            (false, false, _) => $"u{Size}",
            (false, true, _) => $"i{Size}",
        };
    }
}

public readonly record struct FloatSuffixParser() : ILiteralParser<Suffix>
{
    public static bool TryMatchAndAdvance<TScanner>(ref TScanner scanner, string match)
        where TScanner : struct, IScanner
    {
        if (Tokens.Literal(match, ref scanner))
        {
            scanner.Advance(match.Length);
            return true;
        }
        return false;
    }

    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, out Suffix suffix, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        suffix = new(32, false, false);
        if (Tokens.AnyOf(["f", "f16", "f32", "f64", "d", "h"], ref scanner, out var matched, advance: true))
        {
            suffix = matched switch
            {
                "f16" or "h" => new(16, true, true),
                "f32" or "f" => new(32, true, true),
                "f64" or "d" => new(64, true, true),

                _ => throw new NotImplementedException()
            };
            return true;
        }
        else return false;
    }
}

public readonly record struct IntegerSuffixParser() : ILiteralParser<Suffix>
{
    public static bool TryMatchAndAdvance<TScanner>(ref TScanner scanner, string match)
        where TScanner : struct, IScanner
    {
        if (Tokens.Literal(match, ref scanner))
        {
            scanner.Advance(match.Length);
            return true;
        }
        return false;
    }

    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, out Suffix suffix, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        // The whole run of letters and digits must be a suffix, so that 1u16 is not read as 1u followed by 16
        var position = scanner.Position;
        while (Tokens.LetterOrDigit(ref scanner, advance: true) || Tokens.Char('_', ref scanner, advance: true)) ;
        Suffix? matched = scanner.Span[position..scanner.Position] switch
        {
            // HLSL's long is 32 bits: l and ul are int and uint, ll and ull are 64 bits
            "u" or "U" or "ul" or "uL" or "Ul" or "UL" or "lu" or "lU" or "Lu" or "LU" or "u32" => new Suffix(32, false, false),
            "l" or "L" or "i32" => new Suffix(32, false, true),
            "ll" or "LL" or "i64" => new Suffix(64, false, true),
            "ull" or "uLL" or "Ull" or "ULL" or "llu" or "llU" or "LLu" or "LLU" or "u64" => new Suffix(64, false, false),
            _ => null,
        };
        suffix = matched ?? default;
        if (matched is null)
            scanner.Position = position;
        return matched is not null;
    }
}


public record struct IdentifierParser() : ILiteralParser<Identifier>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Identifier literal, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        literal = null;
        var position = scanner.Position;
        if (Tokens.Char('_', ref scanner) || Tokens.Letter(ref scanner))
        {
            scanner.Advance(1);
            while (Tokens.LetterOrDigit(ref scanner) || Tokens.Char('_', ref scanner))
                scanner.Advance(1);
            var id = scanner.Memory[position..scanner.Position].ToString();
            if (Reserved.Keywords.Contains(id))
                return Parsers.Exit(ref scanner, result, out literal, position, orError);
            literal = new(id, scanner[position..scanner.Position]);
            return true;
        }
        else return false;
    }
}


public record struct MatrixParser : IParser<MatrixLiteral>
{

    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out MatrixLiteral parsed, in ParseError? orError = null) where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            Tokens.AnyOf(["bool", "half", "float", "double", "short", "ushort", "int", "uint", "long", "ulong"], ref scanner, out var baseType, advance: true)
            && Tokens.Digit(ref scanner, 2..4, advance: true)
            && Tokens.Char('x', ref scanner, advance: true)
            && Tokens.Digit(ref scanner, 2..4, advance: true)
        )
        {
            var tnPos = scanner.Position;
            int rows = scanner.Span[scanner.Position - 3] - '0';
            int cols = scanner.Span[scanner.Position - 1] - '0';
            if (cols < 2 || cols > 4 || rows < 2 || rows > 4)
                return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0006, scanner[scanner.Position - 1], scanner.Memory));
            Parsers.Spaces0(ref scanner, result, out _);
            if (Tokens.Char('(', ref scanner, advance: true))
            {
                var p = new MatrixLiteral(new TypeName(scanner.Memory[position..tnPos].ToString(), scanner[position..tnPos]), rows, cols, scanner[..]);
                while (!scanner.IsEof)
                {
                    Parsers.Spaces0(ref scanner, result, out _);

                    if (ExpressionParser.Expression(ref scanner, result, out var expression))
                        p.Values.Add(expression);
                    else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
                    Parsers.Spaces0(ref scanner, result, out _);
                    if (Tokens.Char(',', ref scanner, advance: true))
                        Parsers.Spaces0(ref scanner, result, out _);
                    else if (Tokens.Char(')', ref scanner, advance: true))
                        break;
                }
                if (scanner.IsEof && scanner.Span[scanner.Position - 1] != ')')
                    return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0008, scanner[scanner.Position], scanner.Memory));
                if (p.Values.Count != rows * cols && p.Values.Count > rows * cols)
                    return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0002, scanner[scanner.Position], scanner.Memory));
                parsed = p;
                return true;
            }

        }
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}
