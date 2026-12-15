using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.SDSL;


public record struct ShaderElementParsers : IParser<ShaderElement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderElement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (TypeDef(ref scanner, result, out var typeDef))
        {
            parsed = typeDef;
            return true;
        }
        else if (BufferParsers.Buffer(ref scanner, result, out var buffer))
        {
            Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true);
            parsed = buffer;
            return true;
        }
        else if (Struct(ref scanner, result, out var structElement))
        {
            Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true);
            parsed = structElement;
            return true;
        }
        else
        {


            if (AnySamplers(ref scanner, result, out var sampler))
            {
                parsed = sampler;
                return true;
            }
            else if (Method(ref scanner, result, out var method))
            {
                Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true);
                parsed = method;
                return true;
            }
            else if (ShaderMemberParser.Member(ref scanner, result, out var member))
            {
                parsed = member;
                return true;
            }


            else return Parsers.Exit(ref scanner, result, out parsed, position);
        }

    }
    public static bool Compose<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderCompose parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new CompositionParser().Match(ref scanner, result, out parsed, in orError);
    public static bool Struct<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderStruct parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ShaderStructParser().Match(ref scanner, result, out parsed, in orError);


    public static bool AnySamplers<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderElement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        var isStaged = Tokens.Literal("stage", ref scanner, advance: true) && Parsers.Spaces0(ref scanner, result, out _);

        if (SamplerState(ref scanner, result, out var samplerState))
        {
            samplerState.IsStaged = isStaged;
            parsed = samplerState;
            return true;
        }
        else if (SamplerComparisonState(ref scanner, result, out var samplerCompState))
        {
            samplerCompState.IsStaged = isStaged;
            parsed = samplerCompState;
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position);
    }
    public static bool SamplerState<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderSamplerState parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ShaderSamplerStateParser().Match(ref scanner, result, out parsed, in orError);
    public static bool SamplerComparisonState<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderSamplerComparisonState parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ShaderSamplerComparisonStateParser().Match(ref scanner, result, out parsed, in orError);
    public static bool ShaderElement<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderElement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ShaderElementParsers().Match(ref scanner, result, out parsed, in orError);

    public static bool Method<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderMethod parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ShaderMethodParsers().Match(ref scanner, result, out parsed, in orError);

    /// <summary>
    /// A typedef in a shader: <c>typedef &lt;type&gt; &lt;name&gt;[&lt;size&gt;]...[, &lt;name&gt;...];</c>.
    /// </summary>
    public static bool TypeDef<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderElement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (!IsTypeDef(ref scanner, result))
            return Parsers.Exit(ref scanner, result, out parsed, position, orError);

        Tokens.Literal("typedef", ref scanner, advance: true);
        Parsers.Spaces1(ref scanner, result, out _);

        var keywordPosition = scanner.Position;
        if (Tokens.AnyOf(["const", "row_major", "column_major", "struct"], ref scanner, out var keyword, advance: true)
            && (Parsers.Spaces1(ref scanner, result, out _) || Tokens.Char('{', ref scanner)))
        {
            var fix = keyword == "struct"
                ? "Declare the struct on its own (struct Name { ... };), then use its name, or write typedef Name OtherName;."
                : $"Write {keyword} where the type is used.";
            return Parsers.Exit(ref scanner, result, out parsed, position, TypeDefNotSupported(ref scanner, keywordPosition, $"{keyword} in a typedef", fix));
        }
        scanner.Position = keywordPosition;

        if (!LiteralsParser.TypeName(ref scanner, result, out var type) || !Parsers.Spaces1(ref scanner, result, out _))
            return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0001, scanner[scanner.Position], scanner.Memory));

        var typeDef = new TypeDef(scanner[position..]);
        do
        {
            Parsers.Spaces0(ref scanner, result, out _);
            if (!LiteralsParser.Identifier(ref scanner, result, out var name))
            {
                var error = Parsers.ReservedWordAsName(ref scanner, result, out var reservedWord)
                    ? new ParseError(string.Format(SDSLErrorMessages.SDSL0048, reservedWord), scanner[scanner.Position], scanner.Memory) { IsAboutToken = true }
                    : new ParseError(SDSLErrorMessages.SDSL0017, scanner[scanner.Position], scanner.Memory);
                return Parsers.Exit(ref scanner, result, out parsed, position, error);
            }

            // The sizes written after the name: `typedef float Weights[4];`
            var beforeArraySize = scanner.Position;
            if (!Parsers.FollowedByDelList(ref scanner, result, Parsers.ArraySizes, out List<Expression>? arraySize, withSpaces: true, advance: true))
            {
                scanner.Position = beforeArraySize;
                arraySize = null;
            }
            List<Expression>? sizes = type.ArraySize != null || arraySize != null ? [.. type.ArraySize ?? [], .. arraySize ?? []] : null;
            typeDef.Names.Add((name, new TypeName(type.Name, type.Info) { Generics = type.Generics, ArraySize = sizes }));
        }
        while (Parsers.FollowedBy(ref scanner, Tokens.Char(','), withSpaces: true, advance: true));

        if (!Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true))
            return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0013, scanner[scanner.Position], scanner.Memory));

        typeDef.Info = scanner[position..scanner.Position];
        parsed = typeDef;
        return true;
    }

    /// <summary>
    /// Whether the code at the scanner is a typedef. The scanner doesn't move.
    /// </summary>
    internal static bool IsTypeDef<TScanner>(ref TScanner scanner, ParseResult result)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        var isTypeDef = Tokens.Literal("typedef", ref scanner, advance: true) && Parsers.Spaces1(ref scanner, result, out _);
        scanner.Position = position;
        return isTypeDef;
    }

    /// <summary>
    /// SDSL0324 at <paramref name="position"/>: <paramref name="what"/> is not supported, and <paramref name="fix"/> says what to write instead.
    /// </summary>
    internal static ParseError TypeDefNotSupported<TScanner>(ref TScanner scanner, int position, string what, string fix)
        where TScanner : struct, IScanner
        => new(string.Format(SDSLErrorMessages.SDSL0324, what, fix), scanner[position], scanner.Memory) { IsAboutToken = true };

    /// <summary>
    /// SDSL0324 for a typedef at the scanner, outside a shader.
    /// </summary>
    internal static ParseError TypeDefOutsideShader<TScanner>(ref TScanner scanner)
        where TScanner : struct, IScanner
        => TypeDefNotSupported(ref scanner, scanner.Position, "A typedef outside a shader", "Declare it in the shader that uses it: its name works only in that shader.");

}
