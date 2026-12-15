using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.SDSL;


public record struct StatementParsers : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (ShaderElementParsers.IsTypeDef(ref scanner, result))
            return Parsers.Exit(ref scanner, result, out parsed, position, ShaderElementParsers.TypeDefNotSupported(ref scanner, position, "A typedef in a method", "Declare it in the shader, outside the methods."));
        if (Empty(ref scanner, result, out parsed))
            return true;
        else if (Controls(ref scanner, result, out var cond))
        {
            parsed = cond;
            return true;
        }
        else if (Switch(ref scanner, result, out var switchStmt))
        {
            parsed = switchStmt;
            return true;
        }
        else if (Flow(ref scanner, result, out var flow))
        {
            parsed = flow;
            return true;
        }
        else if (Break(ref scanner, result, out parsed))
            return true;
        else if (Discard(ref scanner, result, out parsed))
            return true;
        else if (Return(ref scanner, result, out parsed))
            return true;
        else if (Continue(ref scanner, result, out parsed))
            return true;
        else if (LocalStruct(ref scanner, result, out parsed))
            return true;
        else if (Declare(ref scanner, result, out parsed))
            return true;
        else if (!Tokens.Char('{', ref scanner) && Expression(ref scanner, result, out parsed))
            return true;
        else if (Block(ref scanner, result, out parsed))
            return true;
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
    internal static bool Statement<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new StatementParsers().Match(ref scanner, result, out parsed, orError);
    internal static bool Empty<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => new EmptyStatementParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Block<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParserDelegate<TScanner, Statement> statementParser, ParseError? orError = null)
        where TScanner : struct, IScanner
        => BlockStatementParser.Block(ref scanner, result, out parsed, statementParser, orError);
    internal static bool Block<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => new BlockStatementParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Break<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => new BreakParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Discard<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            Parsers.FollowedBy(ref scanner, Tokens.Literal("discard"), withSpaces: true, advance: true)
            && Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true)
        )
        {
            parsed = new Discard(scanner[position..scanner.Position]);
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
    internal static bool Return<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ReturnStatementParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Continue<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
    => new ContinueParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Expression<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => new ExpressionStatementParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Declare<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => new DeclareStatementParser().Match(ref scanner, result, out parsed, orError);
    internal static bool LocalStruct<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (new ShaderStructParser().Match(ref scanner, result, out var @struct))
        {
            parsed = new LocalStructDeclaration(@struct, scanner[position..scanner.Position]);
            return true;
        }
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
    internal static bool DeclareOrAssign<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Expression(ref scanner, result, out parsed, orError))
            return true;
        else if (Declare(ref scanner, result, out parsed, orError))
            return true;
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
    internal static bool AssignOrExpression<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParseError? orError = null)
        where TScanner : struct, IScanner
        => Expression(ref scanner, result, out parsed, orError);
    internal static bool DeclaredVarAssign<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out DeclaredVariableAssign parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => new DeclaredVariableAssignParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Controls<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out ConditionalFlow parsed, ParseError? orError = null)
       where TScanner : struct, IScanner
       => new ControlsParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Switch<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out SwitchStatement parsed, ParseError? orError = null)
       where TScanner : struct, IScanner
       => new SwitchStatementParser().Match(ref scanner, result, out parsed, orError);
    internal static bool Flow<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Flow parsed, ParseError? orError = null)
      where TScanner : struct, IScanner
      => new FlowParsers().Match(ref scanner, result, out parsed, orError);
}



public record struct EmptyStatementParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        parsed = null!;
        var position = scanner.Position;
        if (Tokens.Char(';', ref scanner, advance: true))
        {
            parsed = new EmptyStatement(scanner[position..scanner.Position]);
            return true;
        }
        return false;
    }
}


public record struct ReturnStatementParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Tokens.Literal("return;", ref scanner, advance: true))
        {
            parsed = new Return(scanner[position..scanner.Position]);
            return true;
        }
        // `return` must be a whole word (not the start of `returnValue`)
        else if (
            Tokens.Literal("return", ref scanner, advance: true)
            && !(Tokens.LetterOrDigit(ref scanner) || Tokens.Char('_', ref scanner))
        )
        {

            if (Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true))
            {
                parsed = new Return(scanner[position..scanner.Position]);
                return true;
            }
            else if (
                Parsers.FollowedByDel(ref scanner, result, PrimaryParsers.Parenthesis, out Expression? p, advance: true)
                && Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true)
            )
            {
                parsed = new Return(scanner[position..scanner.Position], p);
                return true;
            }
            else if (
                Parsers.Spaces1(ref scanner, result, out _)
                && ExpressionParser.Expression(ref scanner, result, out var val)
                && Parsers.Spaces0(ref scanner, result, out _)
                && Tokens.Char(';', ref scanner, advance: true)
            )
            {
                parsed = new Return(scanner[position..scanner.Position], val);
                return true;
            }
            else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0041, scanner[scanner.Position], scanner.Memory));
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}

public record struct BreakParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            Tokens.Literal("break", ref scanner, advance: true)
            && Parsers.Spaces0(ref scanner, result, out _)
            && Tokens.Char(';', ref scanner, advance: true)
        )
        {
            parsed = new Break(scanner[position..scanner.Position]);
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}
public record struct ContinueParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            Tokens.Literal("continue", ref scanner, advance: true)
            && Parsers.Spaces0(ref scanner, result, out _)
            && Tokens.Char(';', ref scanner, advance: true)
        )
        {
            parsed = new Continue(scanner[position..scanner.Position]);
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}

public record struct ExpressionStatementParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (
            ExpressionParser.Expression(ref scanner, result, out var expression)
            && Parsers.FollowedBy(ref scanner, Tokens.Char(';'), withSpaces: true, advance: true)
        )
        {
            parsed = new ExpressionStatement(expression, scanner[position..scanner.Position]);
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}




public record struct BlockStatementParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
        => Block(ref scanner, result, out parsed, StatementParsers.Statement, orError);

    public static bool Block<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, ParserDelegate<TScanner, Statement> statementParser, ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        if (Tokens.Char('{', ref scanner, advance: true) && Parsers.Spaces0(ref scanner, result, out _))
        {
            var block = new BlockStatement(new());

            while (!Tokens.Char('}', ref scanner, advance: true))
            {
                if (scanner.IsEof)
                    return Parsers.Exit(ref scanner, result, out parsed, position, Parsers.UnclosedBrace(ref scanner, $"the block that starts on line {scanner[position].Line}"));
                if (statementParser(ref scanner, result, out var statement))
                {
                    block.Statements.Add(statement);
                    Parsers.Spaces0(ref scanner, result, out _);
                }
                else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0010, scanner[scanner.Position], scanner.Memory));
            }
            block.Info = scanner[position..scanner.Position];
            parsed = block;
            return true;
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}



public record struct DeclaredVariableAssignParser : IParser<DeclaredVariableAssign>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out DeclaredVariableAssign parsed, in ParseError? orError = null) where TScanner : struct, IScanner
    {
        var position = scanner.Position;

        if (Parsers.IdentifierArraySizeOptionalValue(ref scanner, result, out var identifier, out var arraySizes, out var value, advance: true))
        {
            if (
                Parsers.FollowedBy(
                    ref scanner,
                    result,
                    (ref TScanner s, ParseResult result, out AssignOperator op, in ParseError? orError = null) => LiteralsParser.AssignOperators(ref s, null!, out op) && Parsers.Spaces0(ref s, result, out _),
                    out var op,
                    withSpaces: true,
                    advance: true)
            )
            {
                Parsers.Spaces0(ref scanner, result, out _);
                if (ExpressionParser.Expression(ref scanner, result, out var expression))
                {
                    parsed = new(identifier, false, scanner[position..scanner.Position], op, expression)
                    {
                        ArraySizes = arraySizes,
                        Value = value
                    };
                    return true;
                }
                else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0015, scanner[position], scanner.Memory));
            }
            else
            {
                parsed = new(identifier, false, scanner[position..scanner.Position])
                {
                    ArraySizes = arraySizes,
                    Value = value
                };
                return true;
            }
        }
        else return Parsers.Exit(ref scanner, result, out parsed, position);
    }
}



public record struct DeclareStatementParser : IParser<Statement>
{
    public readonly bool Match<TScanner>(ref TScanner scanner, ParseResult result, [MaybeNullWhen(false)] out Statement parsed, in ParseError? orError = null)
        where TScanner : struct, IScanner
    {
        var position = scanner.Position;
        var isConst =
            Tokens.Literal("const", ref scanner, advance: true) && Parsers.Spaces1(ref scanner, result, out _)
            || Parsers.SequenceOf(ref scanner, ["static", "const"], advance: true) && Parsers.Spaces0(ref scanner, result, out _);
        if (!isConst)
            scanner.Position = position;
        if (
            LiteralsParser.TypeName(ref scanner, result, out var typeName)
            && Parsers.Spaces1(ref scanner, result, out _)

        )
        {
            if (Parsers.ReservedWordAsName(ref scanner, result, out var reservedWord))
                return Parsers.Exit(ref scanner, result, out parsed, position, new(string.Format(SDSLErrorMessages.SDSL0048, reservedWord), scanner[scanner.Position], scanner.Memory) { IsAboutToken = true });
            if (Parsers.Repeat(ref scanner, result, StatementParsers.DeclaredVarAssign, out List<DeclaredVariableAssign>? assigns, 1, true, ","))
            {
                foreach (var a in assigns)
                {
                    a.IsConst = isConst;
                    a.ReplaceTypeName(typeName);
                }
                Parsers.Spaces0(ref scanner, result, out _);
                if (Tokens.Char(';', ref scanner, advance: true))
                {
                    parsed = new Declare(typeName, scanner[position..scanner.Position])
                    {
                        Variables = assigns
                    };
                    return true;
                }
                // `int a, line;`: the list stopped at a reserved word
                else if (Parsers.ReservedWordAsName(ref scanner, result, out reservedWord))
                    return Parsers.Exit(ref scanner, result, out parsed, position, new(string.Format(SDSLErrorMessages.SDSL0048, reservedWord), scanner[scanner.Position], scanner.Memory) { IsAboutToken = true });
                else return Parsers.Exit(ref scanner, result, out parsed, position, new(SDSLErrorMessages.SDSL0033, scanner[scanner.Position], scanner.Memory));
            }
        }
        return Parsers.Exit(ref scanner, result, out parsed, position, orError);
    }
}

