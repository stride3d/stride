using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Parsing.SDFX;
using Stride.Shaders.Parsing.SDFX.AST;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.SDSL;




public record struct ShaderFileParser : IParser<ShaderFile>
{
    /// <summary>Whether the file is an .sdfx, where <c>shader</c> can declare an effect (see <see cref="ShaderEffect.ShaderKeyword"/>).</summary>
    public bool IsEffectFile { get; init; }

    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderFile parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        Parsers.Spaces0(ref scanner, result, out _);
        var file = new ShaderFile(new(scanner.Memory, ..));
        while (!scanner.IsEof)
        {
            if (
                Tokens.Literal("namespace", ref scanner)
                && new NamespaceParsers { IsEffectFile = IsEffectFile }.Match(ref scanner, result, out var ns)
            )
            {
                file.Namespaces.Add(ns);
                Parsers.Spaces0(ref scanner, result, out _);
            }
            else if (IsEffectFile && ShaderKeywordEffect(ref scanner, out var oldEffect))
            {
                file.RootDeclarations.Add(oldEffect);
                Parsers.Spaces0(ref scanner, result, out _);
            }
            else if (
                (
                    Tokens.Char('[', ref scanner)
                    || Tokens.Literal("class", ref scanner)
                    || Tokens.Literal("shader", ref scanner)
                    || Parsers.SequenceOf(ref scanner, ["internal", "shader"])
                )
                && ShaderClassParsers.Class(ref scanner, result, out var shader)
            )
            {
                file.RootDeclarations.Add(shader);
                Parsers.Spaces0(ref scanner, result, out _);
            }
            else if ((Tokens.Literal("effect", ref scanner) || Parsers.SequenceOf(ref scanner, ["partial", "effect"]))
                && EffectParser.Effect(ref scanner, result, out var effect)
            )
            {
                file.RootDeclarations.Add(effect);
                Parsers.Spaces0(ref scanner, result, out _);
            }
            else if (Tokens.Literal("params ", ref scanner)
                && ParamsParsers.Params(ref scanner, result, out var p)
            )
            {
                file.RootDeclarations.Add(p);
                Parsers.Spaces0(ref scanner, result, out _);
            }
            else if (Tokens.Literal("using ", ref scanner)
                && UsingNamespace(ref scanner, result, out var uns)
            )
            {
                file.RootDeclarations.Add(uns);
                Parsers.Spaces0(ref scanner, result, out _);
            }
            else if (ShaderElementParsers.IsTypeDef(ref scanner, result))
                return Parsers.Exit(ref scanner, result, out parsed, position, ShaderElementParsers.TypeDefOutsideShader(ref scanner));
            else return Parsers.Exit(ref scanner, result, out parsed, position, AfterDeclarationError(ref scanner, file.RootDeclarations.LastOrDefault(), SDSLErrorMessages.SDSL0001));
        }
        parsed = file;
        return true;
    }

    // Code after a shader's `};` (old DX9 effect globals, for example): say where it is instead of "unexpected token".
    // A class that stopped at an element it couldn't parse is also returned, so it must have reached its closing brace.
    internal static ParseError AfterDeclarationError<TScanner>(ref TScanner scanner, Node? previous, string otherwise)
        where TScanner : struct, IScanner
        => new(previous is ShaderClass shaderClass && shaderClass.Info.TextSpan.TrimEnd().TrimEnd(';').TrimEnd().EndsWith("}")
            ? string.Format(SDSLErrorMessages.SDSL0049, shaderClass.Name)
            : otherwise, scanner[scanner.Position], scanner.Memory);

    // `shader X` declaring an effect, as in the .sdfx files of Stride 4.3 and older. Tried on its own result, so a shader class
    // declared in an .sdfx keeps the errors of a class
    internal static bool ShaderKeywordEffect<TScanner>(ref TScanner scanner, [MaybeNullWhen(false)] out ShaderEffect effect)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if ((Tokens.Literal("shader", ref scanner) || Parsers.SequenceOf(ref scanner, ["partial", "shader"]))
            && new EffectParser { AcceptsShaderKeyword = true }.Match(ref scanner, new ParseResult(), out effect))
            return true;
        scanner.Position = position;
        effect = null;
        return false;
    }

    public static bool UsingNamespace<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out UsingShaderNamespace parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new UsingNamespaceParser().Match(ref scanner, result, out parsed, orError);
}

public record struct UsingNamespaceParser : IParser<UsingShaderNamespace>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out UsingShaderNamespace parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Tokens.Literal("using", ref scanner, advance: true) && Parsers.Spaces0(ref scanner, result, out _))
        {
            parsed = new(scanner[..]);
            do
            {
                if (Parsers.FollowedByDel(ref scanner, result, LiteralsParser.Identifier, out Identifier? identifier, withSpaces: true, advance: true))
                {
                    parsed.NamespacePath.Add(identifier!);
                }
                else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0001, scanner[scanner.Position], scanner.Memory));
            }
            while (!scanner.IsEof && Tokens.Char('.', ref scanner, advance: true));



            if (Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true))
            {
                parsed.Info = scanner[position..scanner.Position];
                return true;
            }
            else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0013, scanner[scanner.Position], scanner.Memory));
        }
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }


}


public record struct NamespaceParsers : IParser<ShaderNamespace>
{
    /// <inheritdoc cref="ShaderFileParser.IsEffectFile"/>
    public bool IsEffectFile { get; init; }

    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderNamespace parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            Tokens.Literal("namespace", ref scanner, advance: true)
            && Parsers.Spaces1(ref scanner, result, out _)
        )
        {
            var ns = new ShaderNamespace(new());
            Parsers.Spaces0(ref scanner, result, out _);
            var nsStart = scanner.Position;
            do
            {
                Parsers.Spaces0(ref scanner, result, out _);
                if (LiteralsParser.Identifier(ref scanner, result, out var identifier))
                    ns.NamespacePath.Add(identifier);
                else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0017, scanner[scanner.Position], scanner.Memory));

                Parsers.Spaces0(ref scanner, result, out _);
            }
            while (!scanner.IsEof && Tokens.Char('.', ref scanner, advance: true));
            if (ns.NamespacePath.Count > 0)
                ns.Namespace = new(string.Join(".", ns.NamespacePath), scanner[nsStart..scanner.Position]);
            if (Tokens.Char(';', ref scanner, advance: true))
            {
                Parsers.Spaces0(ref scanner, result, out _);
                while (!scanner.IsEof)
                {
                    if (IsEffectFile && ShaderFileParser.ShaderKeywordEffect(ref scanner, out var oldEffect) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(oldEffect);
                    else if (ShaderClassParsers.Class(ref scanner, result, out var shader) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(shader);
                    else if (EffectParser.Effect(ref scanner, result, out var effect) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(effect);
                    else if (ParamsParsers.Params(ref scanner, result, out var p) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(p);
                    else if (ShaderElementParsers.IsTypeDef(ref scanner, result))
                        return Parsers.Exit(ref scanner, result, out parsed, position, ShaderElementParsers.TypeDefOutsideShader(ref scanner));
                    else
                        return Parsers.Exit(ref scanner, result, out parsed, position, ShaderFileParser.AfterDeclarationError(ref scanner, ns.Declarations.LastOrDefault(), SDSLErrorMessages.SDSL0001));
                    Parsers.Spaces0(ref scanner, result, out _);
                }
            }
            else if (Tokens.Char('{', ref scanner, advance: true))
            {
                Parsers.Spaces0(ref scanner, result, out _);
                while (!Tokens.Char('}', ref scanner, advance: true))
                {
                    if (scanner.IsEof)
                        return Parsers.Exit(ref scanner, result, out parsed, position, Parsers.UnclosedBrace(ref scanner, $"namespace {ns.Namespace?.Name}"));
                    if (IsEffectFile && ShaderFileParser.ShaderKeywordEffect(ref scanner, out var oldEffect) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(oldEffect);
                    else if (ShaderClassParsers.Class(ref scanner, result, out var shader) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(shader);
                    else if (EffectParser.Effect(ref scanner, result, out var effect) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(effect);
                    else if (ParamsParsers.Params(ref scanner, result, out var p) && Parsers.Spaces0(ref scanner, result, out _))
                        ns.Declarations.Add(p);
                    else if (ShaderElementParsers.IsTypeDef(ref scanner, result))
                        return Parsers.Exit(ref scanner, result, out parsed, position, ShaderElementParsers.TypeDefOutsideShader(ref scanner));
                    else
                        return Parsers.Exit(ref scanner, result, out parsed, position, ShaderFileParser.AfterDeclarationError(ref scanner, ns.Declarations.LastOrDefault(), SDSLErrorMessages.SDSL0039));
                }
            }
            else return Parsers.Exit(ref scanner, result, out parsed, position, orError);

            ns.Info = scanner[position..scanner.Position];
            parsed = ns;
            return true;
        }
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }

    public static bool Namespace<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ShaderNamespace parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new NamespaceParsers().Match(ref scanner, result, out parsed, orError);
}
