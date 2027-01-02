// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Parlot;
using Parlot.Fluent;
using Parlot.SourceGenerator;
using Stride.Shaders.Core;
using Stride.Shaders.Parsing.SDFX.AST;
using Stride.Shaders.Parsing.SDSL;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Spirv;
using Identifier = Stride.Shaders.Parsing.SDSL.AST.Identifier;
using StringLiteral = Stride.Shaders.Parsing.SDSL.AST.StringLiteral;
using static Parlot.Fluent.Parsers;

namespace Stride.Shaders.Parsing.Parlot;

internal static partial class ParlotGeneratedSDSLParser
{
    private static Parser<T> Opt<T>(Parser<T> parser) where T : class => parser.Else(default(T)!);

    [GenerateParser(nameof(TryParseShaderFile))]
    private static Parser<ShaderFile> BuildShaderFile()
    {
        var grammar = BuildCoreGrammar(isEffectFile: false);
        return grammar.ShaderFile
            .AndSkip(SkipWhiteSpace(Always()))
            .Eof()
            .WithComments(static c => c
                .WithWhiteSpaceOrNewLine()
                .WithSingleLine("//")
                .WithMultiLine("/*", "*/"))
            .WithWhiteSpaceSet(WhiteSpaceSet.Ascii);
    }

    [GenerateParser(nameof(TryParseEffectFile))]
    private static Parser<ShaderFile> BuildEffectFile()
    {
        var grammar = BuildCoreGrammar(isEffectFile: true);
        return grammar.ShaderFile
            .AndSkip(SkipWhiteSpace(Always()))
            .Eof()
            .WithComments(static c => c
                .WithWhiteSpaceOrNewLine()
                .WithSingleLine("//")
                .WithMultiLine("/*", "*/"))
            .WithWhiteSpaceSet(WhiteSpaceSet.Ascii);
    }

    [GenerateParser(nameof(TryParseExpression))]
    private static Parser<Expression> BuildExpression()
    {
        var grammar = BuildCoreGrammar(isEffectFile: false);
        return grammar.Expression
            .AndSkip(SkipWhiteSpace(Always()))
            .Eof()
            .WithComments(static c => c
                .WithWhiteSpaceOrNewLine()
                .WithSingleLine("//")
                .WithMultiLine("/*", "*/"))
            .WithWhiteSpaceSet(WhiteSpaceSet.Ascii);
    }

    [GenerateParser(nameof(TryParseNumber))]
    private static Parser<Literal> BuildNumber()
    {
        var grammar = BuildCoreGrammar(isEffectFile: false);
        return grammar.NumberLiteral
            .Eof()
            .WithComments(static c => c
                .WithWhiteSpaceOrNewLine()
                .WithSingleLine("//")
                .WithMultiLine("/*", "*/"))
            .WithWhiteSpaceSet(WhiteSpaceSet.Ascii);
    }

    private readonly record struct GrammarParts(
        Parser<ShaderFile> ShaderFile,
        Parser<Expression> Expression,
        Parser<Literal> NumberLiteral);

    private static GrammarParts BuildCoreGrammar(bool isEffectFile)
    {
        // --- Terminals (100% built-in Parlot combinators, zero custom Scan) ---
        // Native Terms.Keyword with SDSL identifier boundary (unlocks span code & packed keyword/prefix lookups)
        Parser<string> Kw(string word) => Terms.Keyword(word, ParlotSDSLHelpers.IdentifierPartChars);
        Parser<string> LitKw(string word) => Literals.Keyword(word, ParlotSDSLHelpers.IdentifierPartChars);

        // Built-in Terms.Identifier (inline span code + automatic ASCII/non-ASCII seek hints)
        var rawIdentToken = Terms.Identifier(
            static c => c == '_' || (c < 0x10000 && char.IsLetter((char)c)),
            static c => c == '_' || (c < 0x10000 && char.IsLetterOrDigit((char)c)),
            IdentifierOptions.None);
        var nonKwIdentToken = rawIdentToken.When(static (_, span) => !ParlotSDSLHelpers.IsKeyword(span.Span));

        // Built-in Terms.String (single-line double-quoted raw string without escape decoding)
        var stringToken = Terms.String(StringLiteralQuotes.Double, StringEscapes.SingleLine, returnDecoded: false);

        var openParen = Terms.Char('(');
        var closeParen = Terms.Char(')');
        var openBrace = Terms.Char('{');
        var closeBrace = Terms.Char('}');
        var openBracket = Terms.Char('[');
        var closeBracket = Terms.Char(']');
        var openAngle = Terms.Char('<');
        var closeAngle = Terms.Char('>');
        var comma = Terms.Char(',');
        var dot = Terms.Char('.');
        var colon = Terms.Char(':');
        var semicolon = Terms.Char(';');
        var optSemicolon = semicolon.Else('\0');
        var question = Terms.Char('?');
        var eqSign = Terms.Char('=').WhenNotFollowedBy(Literals.Char('='));

        // --- Forward Declarations (Deferred) ---
        var expression = Deferred<Expression>();
        var prefix = Deferred<Expression>();
        var postfix = Deferred<Expression>();
        var castExpr = Deferred<Expression>();
        var typeName = Deferred<TypeName>();
        var statement = Deferred<Statement>();
        var blockStatement = Deferred<BlockStatement>();
        var effectStatement = Deferred<Statement>();
        var effectBlock = Deferred<BlockStatement>();
        var shaderStruct = Deferred<ShaderStruct>();

        // --- Basic Identifiers & Literals (using Parlot's lock-free ToPooledString() & built-in numeric parsers) ---
        var identifier = nonKwIdentToken.ToPooledString()
            .Then(static (context, start, end, name) =>
                new Identifier(name, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var floatSuffix = OneOf(
            Literals.Text("f16").Then(16),
            Literals.Text("f32").Then(32),
            Literals.Text("f64").Then(64),
            Literals.Text("h").Then(16),
            Literals.Text("f").Then(32),
            Literals.Text("d").Then(64));

        var intSuffix = OneOf(
            LitKw("ull"), LitKw("uLL"), LitKw("Ull"), LitKw("ULL"),
            LitKw("llu"), LitKw("llU"), LitKw("LLu"), LitKw("LLU"), LitKw("u64"),
            LitKw("ll"), LitKw("LL"), LitKw("i64"),
            LitKw("ul"), LitKw("uL"), LitKw("Ul"), LitKw("UL"),
            LitKw("lu"), LitKw("lU"), LitKw("Lu"), LitKw("LU"), LitKw("u32"),
            LitKw("u"), LitKw("U"), LitKw("l"), LitKw("L"), LitKw("i32"));

        var identPartChar = Literals.AnyOf(ParlotSDSLHelpers.AsciiIdentifierPart);
        var intContinuationChar = Literals.AnyOf("." + ParlotSDSLHelpers.AsciiIdentifierPart);

        var hexLiteral = Literals.Text("0x", caseInsensitive: true)
            .SkipAnd(Literals.Hexadecimal<ulong>())
            .And(intSuffix.Else(""))
            .WhenNotFollowedBy(identPartChar)
            .Then(static (context, start, end, tuple) =>
                ParlotSDSLHelpers.CreateHexOrIntLiteral(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var octalLiteral = Literals.Char('0')
            .SkipAnd(Literals.Octal<ulong>())
            .And(intSuffix.Else(""))
            .WhenNotFollowedBy(intContinuationChar)
            .Then(static (context, start, end, tuple) =>
                ParlotSDSLHelpers.CreateIntLiteral(tuple.Item1, tuple.Item2, isOctal: true, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var decimalIntLiteral = Literals.Number<ulong>(NumberOptions.None)
            .And(intSuffix.Else(""))
            .WhenNotFollowedBy(intContinuationChar)
            .ThenTry(static (ParseContext context, int start, int end, (ulong, string) tuple, out Literal result) =>
            {
                var (val, suffix) = tuple;
                var span = context.Scanner.Buffer.AsSpan(start, end - start);
                if (span.Length > 1 && span[0] == '0' && span[1] is >= '0' and <= '9')
                {
                    result = null!;
                    return false;
                }
                result = ParlotSDSLHelpers.CreateIntLiteral(val, suffix, isOctal: false, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end));
                return true;
            });

        var floatLiteral = Literals.Number<double>(NumberOptions.AllowDecimalSeparator | NumberOptions.AllowExponent)
            .And(floatSuffix.Else(0))
            .ThenTry(static (ParseContext context, int start, int end, (double, int) tuple, out Literal result) =>
            {
                var (dval, bits) = tuple;
                var span = context.Scanner.Buffer.AsSpan(start, end - start);
                if (bits == 0 && span.IndexOfAny('.', 'e', 'E') < 0)
                {
                    result = null!;
                    return false;
                }
                var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                result = bits != 0
                    ? new FloatLiteral(new Suffix(bits, true, true), dval, loc)
                    : new FloatLiteral(new Suffix(32, true, true), dval, loc) { Unsuffixed = true };
                return true;
            });

        var numberLiteral = SkipWhiteSpace(OneOf(hexLiteral, octalLiteral, decimalIntLiteral, floatLiteral));

        var stringLiteral = stringToken.ToPooledString()
            .Then(static (context, start, end, text) =>
                new StringLiteral(text, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var boolLiteral = OneOf(Kw("true").Then(true), Kw("false").Then(false))
            .Then(static (context, start, end, value) =>
                new BoolLiteral(value, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        // --- Array Sizes: [ expr? ]+ ---
        var arraySizeEntry = Between(openBracket, Opt(expression), closeBracket)
            .Then(static (context, start, end, expr) =>
                expr ?? new EmptyExpression(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, end - 1, end - 1)));
        var arraySizes = OneOrMany(arraySizeEntry).Then(static list => list is List<Expression> l ? l : [.. list]);

        // --- TypeName ---
        var typeNameOrNumber = OneOf(
            typeName.Then(static Literal (tn) => tn),
            numberLiteral);

        var typeGenerics = Between(openAngle, Separated(comma, typeNameOrNumber), closeAngle);

        var unsignedIntTarget = OneOf(
            Kw("int"),
            Kw("int1"), Kw("int2"), Kw("int3"), Kw("int4"),
            Kw("int1x1"), Kw("int1x2"), Kw("int1x3"), Kw("int1x4"),
            Kw("int2x1"), Kw("int2x2"), Kw("int2x3"), Kw("int2x4"),
            Kw("int3x1"), Kw("int3x2"), Kw("int3x3"), Kw("int3x4"),
            Kw("int4x1"), Kw("int4x2"), Kw("int4x3"), Kw("int4x4"));

        var unsignedTypeHead = Kw("unsigned")
            .SkipAnd(unsignedIntTarget)
            .Then(static (context, start, end, name) =>
                new TypeName($"u{name}", ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var regularTypeHead = rawIdentToken
            .When(static (_, span) => !span.Span.SequenceEqual("unsigned"))
            .ToPooledString()
            .Then(static (context, start, end, name) =>
                new TypeName(ParlotSDSLHelpers.MinPrecisionTo32Bit(name), ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        typeName.Parser = OneOf(unsignedTypeHead, regularTypeHead)
            .And(Opt(typeGenerics))
            .And(Opt(arraySizes))
            .Then(static (context, start, end, tuple) =>
            {
                var (tn, generics, sizes) = tuple;
                if (generics is not null)
                {
                    tn.Generics = generics is List<Literal> gl ? gl : [.. generics];
                    ParlotSDSLHelpers.NormalizeNumericTemplate(tn);
                }
                if (sizes is not null)
                {
                    tn.ArraySize = sizes;
                }
                tn.Info = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                return tn;
            });

        // --- Parameter Values & Generics List ---
        var argItem = OneOf(expression, stringLiteral.Then(static Expression (s) => s));
        var parameterValues = Separated(comma, argItem, min: 0, max: 0, removeEmptyEntries: false, allowLeadingSeparator: false, allowTrailingSeparator: true)
            .Then(static (context, start, end, items) =>
            {
                var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                if (items.Count == 0)
                    return new ShaderExpressionList(loc);
                return new ShaderExpressionList(loc)
                {
                    Values = items is List<Expression> l ? l : [.. items]
                };
            });

        var genericsValue = OneOf(
            numberLiteral.Then(static Expression (n) => n),
            boolLiteral.Then(static Expression (b) => b),
            stringLiteral.Then(static Expression (s) => s),
            postfix.When(static (_, expr) => expr is VectorLiteral or ExpressionLiteral or Identifier or AccessorChainExpression { Source: Identifier }));

        var genericsList = Separated(comma, genericsValue)
            .Then(static (context, start, end, items) =>
                new ShaderExpressionList(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Values = items is List<Expression> l ? l : [.. items]
                });

        var identifierBase = identifier
            .And(Opt(Between(openAngle, genericsList, closeAngle)))
            .Then(static (context, start, end, tuple) =>
                tuple.Item2 is not null
                    ? (IdentifierBase)new GenericIdentifier(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                    : tuple.Item1);

        // --- Primary Expressions ---
        var parenExpr = Between(openParen, Separated(comma, expression), closeParen)
            .Then(static (context, start, end, exprs) =>
            {
                var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                if (exprs.Count == 1)
                    return (Expression)new ParenthesisExpression(exprs[0], loc);
                var innerLoc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start + 1, end - 1);
                var commaExpr = new CommaExpression(exprs is List<Expression> l ? l : [.. exprs], innerLoc);
                return new ParenthesisExpression(commaExpr, loc);
            });

        var arrayLiteralExpr = Between(openBrace, parameterValues, closeBrace)
            .Then(static (context, start, end, values) =>
                (Expression)new ArrayLiteral(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Values = values.Values
                });

        var parenTail = Between(openParen, parameterValues, closeParen)
            .Then(static args => new IdentPrimaryTail(1, args));

        var genericTail = Between(openAngle, genericsList, closeAngle)
            .Then(static args => new IdentPrimaryTail(2, args));

        var identOrCtorPrimary = rawIdentToken.ToPooledString()
            .Then(static (context, start, end, name) => (name, start, end))
            .And(OneOf(parenTail, genericTail).Else(static _ => default(IdentPrimaryTail)))
            .ThenTry(static (ParseContext context, int start, int end, ((string, int, int), IdentPrimaryTail) item, out Expression result) =>
            {
                var ((name, headStart, headEnd), tail) = item;
                var buffer = context.Scanner.Buffer;
                return ParlotSDSLHelpers.TryBuildPrimaryCallOrIdent(
                    name,
                    ParlotSDSLHelpers.CreateLocation(buffer, headStart, headEnd),
                    tail,
                    ParlotSDSLHelpers.CreateLocation(buffer, start, end),
                    out result!);
            });

        var primary = OneOf(
            parenExpr,
            arrayLiteralExpr,
            identOrCtorPrimary,
            numberLiteral.Then(static Expression (n) => n));

        // --- Postfix Expressions ---
        var indexerAccessor = Between(openBracket, expression, closeBracket)
            .Then(static Expression (idx) => new IndexerExpression(idx, idx.Info));

        var memberAccessor = dot.SkipAnd(
            identifier
                .And(OneOf(parenTail, genericTail).Else(static _ => default(IdentPrimaryTail)))
                .Then(static (context, start, end, tuple) =>
                {
                    var (id, tail) = tuple;
                    var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                    return tail.Kind switch
                    {
                        1 => (Expression)new MethodCall(id, tail.Args!, loc),
                        2 => new GenericIdentifier(id, tail.Args!, loc),
                        _ => id
                    };
                }));

        var postfixStep = OneOf(indexerAccessor, memberAccessor);
        var postfixIncDec = OneOf(Terms.Text("++"), Terms.Text("--"))
            .Then(static (context, start, end, op) =>
                (Expression)new PostfixIncrement(op.ToOperator(), ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        postfix.Parser = primary
            .And(ZeroOrMany(postfixStep))
            .And(Opt(postfixIncDec))
            .Then(static (context, start, end, tuple) =>
                ParlotSDSLHelpers.CreatePostfixChain(
                    tuple.Item1,
                    tuple.Item2,
                    tuple.Item3,
                    ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        // --- Prefix & Cast Expressions ---
        var castOrPostfix = OneOf(castExpr, postfix);

        var castReserved = Between(openParen, typeName.When(static (_, tn) => ParlotSDSLHelpers.IsKeyword(tn.Name)), closeParen)
            .And(prefix)
            .Then(static (context, start, end, tuple) =>
                (Expression)new CastExpression(tuple.Item1, Operator.Cast, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var castUser = Between(openParen, typeName.When(static (_, tn) => !ParlotSDSLHelpers.IsKeyword(tn.Name)), closeParen)
            .And(castOrPostfix)
            .Then(static (context, start, end, tuple) =>
                (Expression)new CastExpression(tuple.Item1, Operator.Cast, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        castExpr.Parser = OneOf(castReserved, castUser);

        var prefixIncDec = OneOf(Terms.Text("++"), Terms.Text("--"))
            .And(postfix)
            .Then(static (context, start, end, tuple) =>
                (Expression)new PrefixExpression(tuple.Item1.ToOperator(), tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var prefixSigned = OneOf(Terms.Char('+'), Terms.Char('-'))
            .And(prefix)
            .Then(static (context, start, end, tuple) =>
                ParlotSDSLHelpers.CreateUnary(tuple.Item1.ToOperator(), tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var prefixNot = OneOf(Terms.Char('!'), Terms.Char('~'))
            .And(prefix)
            .Then(static (context, start, end, tuple) =>
                (Expression)new PrefixExpression(tuple.Item1.ToOperator(), tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        prefix.Parser = OneOf(
            prefixIncDec,
            prefixSigned,
            prefixNot,
            castExpr,
            postfix);

        // --- Binary, Ternary & Assignment Expressions via single Operators() precedence climbing table ---
        // No WhenNotFollowedBy lookaheads needed: Operators() rolls back any tighter operator not followed by a valid operand
        // (e.g. `a += b` rejects `+` on `=` via the seek guard and falls through to `+=`), unlocking inline span code.
        var opMul = Terms.Char('*');
        var opDiv = Terms.Char('/');
        var opMod = Terms.Char('%');
        var opAdd = Terms.Char('+');
        var opSub = Terms.Char('-');
        var opShl = Terms.Text("<<");
        var opShr = Terms.Text(">>");
        var opLe = Terms.Text("<=");
        var opGe = Terms.Text(">=");
        var opLt = Terms.Text("<");
        var opGt = Terms.Text(">");
        var opEq = Terms.Text("==");
        var opNe = Terms.Text("!=");
        var opBAnd = Terms.Char('&').WhenNotFollowedBy(Literals.Char('&'));
        var opBXor = Terms.Char('^');
        var opBOr = Terms.Char('|').WhenNotFollowedBy(Literals.Char('|'));
        var opLAnd = Terms.Text("&&");
        var opLOr = Terms.Text("||");

        var assignOp = OneOf(
            Terms.Text("<<=").Then(AssignOperator.LeftShift),
            Terms.Text(">>=").Then(AssignOperator.RightShift),
            Terms.Text("+=").Then(AssignOperator.Plus),
            Terms.Text("-=").Then(AssignOperator.Minus),
            Terms.Text("*=").Then(AssignOperator.Mul),
            Terms.Text("/=").Then(AssignOperator.Div),
            Terms.Text("%=").Then(AssignOperator.Mod),
            Terms.Text("&=").Then(AssignOperator.AND),
            Terms.Text("|=").Then(AssignOperator.OR),
            Terms.Text("^=").Then(AssignOperator.XOR),
            eqSign.Then(AssignOperator.Simple));

        expression.Parser = prefix.Operators()
            .LeftAssociative(
                (opMul, static (a, b) => new BinaryExpression(a, Operator.Mul, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opDiv, static (a, b) => new BinaryExpression(a, Operator.Div, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opMod, static (a, b) => new BinaryExpression(a, Operator.Mod, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opAdd, static (a, b) => new BinaryExpression(a, Operator.Plus, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opSub, static (a, b) => new BinaryExpression(a, Operator.Minus, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opShl, static (a, b) => new BinaryExpression(a, Operator.LeftShift, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opShr, static (a, b) => new BinaryExpression(a, Operator.RightShift, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opLe, static (a, b) => new BinaryExpression(a, Operator.LowerOrEqual, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opGe, static (a, b) => new BinaryExpression(a, Operator.GreaterOrEqual, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opLt, static (a, b) => new BinaryExpression(a, Operator.Lower, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opGt, static (a, b) => new BinaryExpression(a, Operator.Greater, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opEq, static (a, b) => new BinaryExpression(a, Operator.Equals, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))),
                (opNe, static (a, b) => new BinaryExpression(a, Operator.NotEquals, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opBAnd, static (a, b) => new BinaryExpression(a, Operator.AND, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opBXor, static (a, b) => new BinaryExpression(a, Operator.XOR, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opBOr, static (a, b) => new BinaryExpression(a, Operator.OR, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opLAnd, static (a, b) => new BinaryExpression(a, Operator.LogicalAND, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .LeftAssociative(
                (opLOr, static (a, b) => new BinaryExpression(a, Operator.LogicalOR, b, ParlotSDSLHelpers.SpanLocation(a.Info, b.Info))))
            .Ternary(question, expression, colon, expression,
                static (cond, whenTrue, whenFalse) => new TernaryExpression(cond, whenTrue, whenFalse, ParlotSDSLHelpers.SpanLocation(cond.Info, whenFalse.Info)))
            .RightAssociative(
                [assignOp],
                static (lhs, rhs, op) => new AssignExpression(lhs, op, rhs, ParlotSDSLHelpers.SpanLocation(lhs.Info, rhs.Info)));

        // --- Attributes ---
        var attribute = Between(
                openBracket,
                identifier.And(Opt(Between(openParen, parameterValues, closeParen))),
                closeBracket)
            .Then(static (context, start, end, tuple) =>
            {
                var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                return tuple.Item2 is not null
                    ? (ShaderAttribute)new AnyShaderAttribute(tuple.Item1, loc, tuple.Item2.Values)
                    : new AnyShaderAttribute(tuple.Item1, loc);
            });

        var attributeList = OneOrMany(attribute)
            .Then(static (context, start, end, list) =>
                new ShaderAttributeList(list is List<ShaderAttribute> l ? l : [.. list], ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        // --- Statements ---
        var emptyStatement = semicolon.Then(static (context, start, end, _) =>
            (Statement)new EmptyStatement(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var breakStatement = Kw("break").AndSkip(semicolon)
            .Then(static (context, start, end, _) =>
                (Statement)new Break(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var continueStatement = Kw("continue").AndSkip(semicolon)
            .Then(static (context, start, end, _) =>
                (Statement)new Continue(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var discardStatement = Kw("discard").AndSkip(semicolon)
            .Then(static (context, start, end, _) =>
                (Statement)new Discard(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var returnStatement = Kw("return").SkipAnd(Opt(expression)).AndSkip(semicolon)
            .Then(static (context, start, end, expr) =>
                (Statement)new Return(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), expr));

        var expressionStatement = expression.AndSkip(semicolon)
            .Then(static (context, start, end, expr) =>
                (Statement)new ExpressionStatement(expr, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        // Declared variable assignment inside `Declare`
        var simpleInit = eqSign.SkipAnd(expression);
        var compoundInit = assignOp.And(expression);
        var declaredVarAssign = identifier.WhenNotFollowedBy(Terms.Char('.'))
            .And(Opt(arraySizes))
            .And(Opt(simpleInit))
            .And(compoundInit.Else(static _ => default((AssignOperator, Expression))))
            .Then(static (context, start, end, tuple) =>
            {
                var (id, sizes, simpleVal, compoundVal) = tuple;
                var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                if (simpleVal is null && compoundVal.Item2 is not null)
                {
                    return new DeclaredVariableAssign(id, false, loc, compoundVal.Item1, compoundVal.Item2)
                    {
                        ArraySizes = sizes,
                        Value = compoundVal.Item2
                    };
                }
                return new DeclaredVariableAssign(id, false, loc)
                {
                    ArraySizes = sizes,
                    Value = simpleVal
                };
            });

        var declTypeName = typeName.When(static (_, tn) => tn.Name is not (
            "case" or "default" or "else" or "return" or "break" or "continue" or "discard" or
            "switch" or "while" or "do" or "for" or "foreach" or "if" or "struct" or "typedef"));

        var declBody = declTypeName
            .And(Separated(comma, declaredVarAssign))
            .AndSkip(semicolon);

        // Split const vs non-const declare so every alternative in OneOf skips whitespace & has O(1) first-char lookup!
        var constDeclareStatement = OneOf(Kw("static").SkipAnd(Kw("const")), Kw("const"))
            .SkipAnd(declBody)
            .Then(static (context, start, end, tuple) =>
            {
                var (tn, vars) = tuple;
                var list = vars is List<DeclaredVariableAssign> l ? l : [.. vars];
                for (var i = 0; i < list.Count; i++)
                    ParlotSDSLHelpers.SetDeclaredVarTypeName(list[i], true, tn);
                return (Statement)new Declare(tn, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Variables = list
                };
            });

        var plainDeclareStatement = declBody
            .Then(static (context, start, end, tuple) =>
            {
                var (tn, vars) = tuple;
                var list = vars is List<DeclaredVariableAssign> l ? l : [.. vars];
                for (var i = 0; i < list.Count; i++)
                    ParlotSDSLHelpers.SetDeclaredVarTypeName(list[i], false, tn);
                return (Statement)new Declare(tn, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Variables = list
                };
            });

        var forInit = OneOf(emptyStatement, constDeclareStatement, plainDeclareStatement, expressionStatement);
        var forUpdateItem = expression.Then(static (context, start, end, expr) =>
            (Statement)new ExpressionStatement(expr, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));
        var forUpdates = Opt(Separated(comma, forUpdateItem));

        // Build unattributed & attributed control/loop statements so OneOf keeps a full O(1) lookup table!
        (Parser<Statement> PlainIf, Parser<Statement> PlainLoop, Parser<Statement> AttributedControlOrLoop) BuildControlAndLoop(Parser<Statement> bodyStmt)
        {
            var ifPart = Kw("if").SkipAnd(Between(openParen, expression, closeParen)).And(bodyStmt)
                .Then(static (context, start, end, tuple) =>
                    new If(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

            var elseIfPart = Kw("else").SkipAnd(Kw("if")).SkipAnd(Between(openParen, expression, closeParen)).And(bodyStmt)
                .Then(static (context, start, end, tuple) =>
                    new ElseIf(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

            var elsePart = Kw("else").SkipAnd(bodyStmt)
                .Then(static (context, start, end, body) =>
                    new Else(body, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

            var plainIfCore = ifPart
                .And(ZeroOrMany(elseIfPart))
                .And(Opt(elsePart))
                .Then(static (context, start, end, tuple) =>
                {
                    var (ifStmt, elseIfs, elseStmt) = tuple;
                    return new ConditionalFlow(ifStmt, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                    {
                        ElseIfs = elseIfs is List<ElseIf> l ? l : [.. elseIfs],
                        Else = elseStmt
                    };
                });

            var whileStmt = Kw("while").SkipAnd(Between(openParen, expression, closeParen)).And(bodyStmt)
                .Then(static (context, start, end, tuple) =>
                    (Flow)new While(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

            var doWhileStmt = Kw("do").SkipAnd(bodyStmt).AndSkip(Kw("while")).And(Between(openParen, expression, closeParen)).AndSkip(semicolon)
                .Then(static (context, start, end, tuple) =>
                    (Flow)new DoWhile(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

            var foreachStmt = Kw("foreach")
                .SkipAnd(Between(
                    openParen,
                    typeName.And(identifier).AndSkip(Kw("in")).And(expression),
                    closeParen))
                .And(bodyStmt)
                .Then(static (context, start, end, tuple) =>
                {
                    var ((tn, id, coll), body) = tuple;
                    return (Flow)new ForEach(tn, id, coll, body, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end));
                });

            var forStmt = Kw("for")
                .SkipAnd(Between(
                    openParen,
                    forInit.And(Opt(expression)).AndSkip(semicolon).And(forUpdates),
                    closeParen))
                .And(bodyStmt)
                .Then(static (context, start, end, tuple) =>
                {
                    var ((init, cond, updates), body) = tuple;
                    List<Statement> updateList = updates is null ? [] : (updates is List<Statement> l ? l : [.. updates]);
                    return (Flow)new For(init, cond, updateList, body, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end));
                });

            var loopCore = OneOf(whileStmt, doWhileStmt, foreachStmt, forStmt);

            // Starts with '[' — parse attributeList ONCE, then dispatch between if and loop!
            var attributedControlOrLoop = attributeList
                .And(OneOf(
                    plainIfCore.Then(static Flow (cf) => cf),
                    loopCore))
                .ThenTry(static (ParseContext context, int start, int end, (ShaderAttributeList, Flow) tuple, out Statement result) =>
                {
                    var (attrs, flow) = tuple;
                    var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                    if (flow is ConditionalFlow cf)
                    {
                        cf.Attributes = attrs;
                        cf.Info = loc;
                        result = cf;
                        return true;
                    }
                    if (attrs.Attributes.Count == 1)
                    {
                        ParlotSDSLHelpers.SetLoopAttribute(flow, attrs.Attributes[0]);
                        result = flow;
                        return true;
                    }
                    result = null!;
                    return false;
                });

            return (
                plainIfCore.Then(static Statement (cf) => cf),
                loopCore.Then(static Statement (f) => f),
                attributedControlOrLoop);
        }

        // Switch Statement
        var caseLabel = Kw("case").SkipAnd(expression).AndSkip(colon)
            .Then(static (context, start, end, expr) =>
                (SwitchLabel)new CaseLabel(expr, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var defaultLabel = Kw("default").AndSkip(colon)
            .Then(static (context, start, end, _) =>
                (SwitchLabel)new DefaultLabel(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var switchLabel = OneOf(caseLabel, defaultLabel);

        var switchSection = OneOrMany(switchLabel)
            .And(ZeroOrMany(statement))
            .Then(static (context, start, end, tuple) =>
                new SwitchSection(
                    tuple.Item1 is List<SwitchLabel> ll ? ll : [.. tuple.Item1],
                    tuple.Item2 is List<Statement> sl ? sl : [.. tuple.Item2],
                    ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var switchStatement = Kw("switch")
            .SkipAnd(Between(openParen, expression, closeParen))
            .And(Between(openBrace, ZeroOrMany(switchSection), closeBrace))
            .Then(static (context, start, end, tuple) =>
                (Statement)new SwitchStatement(tuple.Item1, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Sections = tuple.Item2 is List<SwitchSection> l ? l : [.. tuple.Item2]
                });

        var localStructStatement = shaderStruct.Then(static (context, start, end, s) =>
            (Statement)new LocalStructDeclaration(s, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        blockStatement.Parser = Between(openBrace, ZeroOrMany(statement), closeBrace)
            .Then(static (context, start, end, stmts) =>
                new BlockStatement(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Statements = stmts is List<Statement> l ? l : [.. stmts]
                });

        var (sdslIf, sdslLoop, sdslAttrControlOrLoop) = BuildControlAndLoop(statement);

        // Every alternative here skips whitespace and has exact first-char hints -> full O(1) lookup table!
        // blockStatement ('{') is before expressionStatement, so no Not(openBrace) needed.
        statement.Parser = OneOf(
            emptyStatement,
            blockStatement.Then(static Statement (b) => b),
            sdslAttrControlOrLoop,
            sdslIf,
            switchStatement,
            sdslLoop,
            breakStatement,
            discardStatement,
            returnStatement,
            continueStatement,
            localStructStatement,
            constDeclareStatement,
            plainDeclareStatement,
            expressionStatement);

        // --- Qualifiers (: register(...) | : packoffset(...) | : SEMANTIC) ---
        var registerBody = Literals.NoneOf(")").Optional().AndSkip(Literals.Char(')'));
        var registerQualifier = OneOf(Kw("register"), Kw("packoffset"))
            .And(openParen)
            .And(registerBody)
            .Then(static (context, start, end, _) =>
                new MemberQualifier(null, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var semanticQualifier = identifier.Then(static id => new MemberQualifier(id, null));

        var qualifiers = ZeroOrMany(colon.SkipAnd(OneOf(registerQualifier, semanticQualifier)))
            .Then(static list =>
            {
                Identifier? semantic = null;
                TextLocation? register = null;
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i].Register is { } r)
                        register ??= r;
                    else if (list[i].Semantic is { } s)
                        semantic = s;
                }
                return new MemberQualifier(semantic, register);
            });

        // --- Struct ---
        var structMemberModifier = OneOf(
            Kw("const").Then(TypeModifier.Const),
            Kw("row_major").Then(TypeModifier.RowMajor),
            Kw("column_major").Then(TypeModifier.ColumnMajor));

        var structMember = Opt(attributeList)
            .And(structMemberModifier.Else(TypeModifier.None))
            .And(typeName)
            .And(identifier)
            .And(Opt(arraySizes))
            .AndSkip(semicolon)
            .Then(static (context, start, end, tuple) =>
            {
                var (attrs, mod, tn, id, sizes) = tuple;
                if (sizes is not null)
                    tn.ArraySize = sizes;
                return new ShaderStructMember(tn, id, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end - 1))
                {
                    Attributes = attrs?.Attributes ?? [],
                    TypeModifier = mod
                };
            });

        shaderStruct.Parser = Kw("struct")
            .SkipAnd(identifier)
            .And(Between(openBrace, ZeroOrMany(structMember), closeBrace))
            .AndSkip(optSemicolon)
            .Then(static (context, start, end, tuple) =>
                new ShaderStruct(tuple.Item1, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Members = tuple.Item2 is List<ShaderStructMember> l ? l : [.. tuple.Item2]
                });

        // --- TypeDef ---
        var typeDefEntry = identifier.And(Opt(arraySizes));
        var typeDefElement = Kw("typedef")
            .SkipAnd(typeName.When(static (_, tn) => tn.Name is not ("const" or "row_major" or "column_major" or "struct")))
            .And(Separated(comma, typeDefEntry))
            .AndSkip(semicolon)
            .Then(static (context, start, end, tuple) =>
                (ShaderElement)ParlotSDSLHelpers.BuildTypeDef(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        // --- Buffers (cbuffer, tbuffer, rgroup) ---
        var bufferName = Separated(dot, identifier)
            .Then(static (context, start, end, ids) =>
                ids.Count == 1
                    ? ids[0]
                    : new Identifier(string.Join(".", ids.Select(static i => i.Name)), ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var bufferMatrixLayout = OneOf(
            Kw("row_major").Then(TypeModifier.RowMajor),
            Kw("column_major").Then(TypeModifier.ColumnMajor));

        var bufferMemberHeader = Opt(attributeList)
            .And(Kw("stage").ThenElse(true, false))
            .And(bufferMatrixLayout.Else(TypeModifier.None))
            .Then(static t => t);

        var bufferMember = bufferMemberHeader
            .And(typeName)
            .And(identifier)
            .And(Opt(arraySizes))
            .And(Opt(eqSign.SkipAnd(expression)))
            .And(qualifiers)
            .AndSkip(semicolon)
            .Then(static (context, start, end, tuple) =>
            {
                var ((attrs, isStage, layout), tn, id, sizes, val, qual) = tuple;
                if (sizes is not null)
                    tn.ArraySize = sizes;
                return new ShaderMember(tn, id, val, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), isStage, StreamKind.None)
                {
                    TypeModifier = layout,
                    IgnoredRegister = qual.Register,
                    Attributes = attrs?.Attributes
                };
            });

        var bufferElement = OneOf(Kw("cbuffer"), Kw("tbuffer"), Kw("rgroup"))
            .And(bufferName)
            .And(Between(openBrace, ZeroOrMany(bufferMember), closeBrace))
            .AndSkip(optSemicolon)
            .Then(static (context, start, end, tuple) =>
            {
                var (kind, name, members) = tuple;
                var loc = ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end);
                var memberList = members is List<ShaderMember> l ? l : [.. members];
                return kind switch
                {
                    "cbuffer" => (ShaderElement)new CBuffer(name, loc) { Members = memberList },
                    "tbuffer" => new TBuffer(name, loc) { Members = memberList },
                    _ => new RGroup(name, loc) { Members = memberList },
                };
            });

        // --- Method Parameters ---
        // Homogeneous Keyword-only OneOf of 9 ASCII keywords -> triggers Parlot.SourceGenerator's packed keyword lookup!
        var paramModifier = OneOf(
                Kw("inout"), Kw("in"), Kw("out"), Kw("const"),
                Kw("point"), Kw("lineadj"), Kw("line"), Kw("triangleadj"), Kw("triangle"))
            .Then(static kw => kw switch
            {
                "inout" => ParameterModifiers.InOut,
                "in" => ParameterModifiers.In,
                "out" => ParameterModifiers.Out,
                "const" => ParameterModifiers.Const,
                "point" => ParameterModifiers.Point,
                "lineadj" => ParameterModifiers.LineAdjacency,
                "line" => ParameterModifiers.Line,
                "triangleadj" => ParameterModifiers.TriangleAdjacency,
                _ => ParameterModifiers.Triangle,
            });

        var methodParamTypeAndMod = OneOf(
            paramModifier.And(typeName),
            typeName.Then(static tn => (ParameterModifiers.None, tn)));

        var methodParameter = methodParamTypeAndMod
            .And(identifier)
            .And(Opt(arraySizes))
            .And(Opt(eqSign.SkipAnd(expression)))
            .And(Opt(colon.SkipAnd(identifier)))
            .Then(static (context, start, end, tuple) =>
            {
                var ((mod, tn), id, sizes, defaultVal, sem) = tuple;
                if (sizes is not null)
                    tn.ArraySize = sizes;
                return new MethodParameter(tn, id, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), mod, defaultVal, semantic: sem);
            });

        // Avoid PARLOT101 by wrapping the choice inside Opt(...) instead of mixing Kw("void") with Else(...)!
        var methodParameters = Opt(OneOf(
                Kw("void").WhenFollowedBy(closeParen).Then(static _ => (IReadOnlyList<MethodParameter>)[]),
                Separated(comma, methodParameter)))
            .Then(static list => list is null ? new List<MethodParameter>() : (list is List<MethodParameter> l ? l : [.. list]));

        // --- Sampler State Value Assignment ---
        var samplerParam = identifier
            .AndSkip(eqSign)
            .And(expression)
            .AndSkip(semicolon)
            .Then(static (context, start, end, tuple) =>
                new SamplerStateParameter(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var samplerBody = Between(openBrace, ZeroOrMany(samplerParam), closeBrace)
            .AndSkip(semicolon)
            .Then(static list => new SamplerBodyOrEmpty(list is List<SamplerStateParameter> l ? l : [.. list]));

        // --- Factored Element: Attributes + Modifiers + TypeName + Identifier + Tail ---
        // Homogeneous Keyword-only OneOf of 21 pure-letter ASCII modifiers -> triggers Parlot.SourceGenerator's packed keyword lookup!
        var asciiElementModifier = OneOf(
                Kw("stage"), Kw("static"), Kw("override"), Kw("clone"), Kw("abstract"), Kw("inline"),
                Kw("compose"), Kw("stream"), Kw("patchstream"),
                Kw("linear"), Kw("centroid"), Kw("nointerpolation"), Kw("noperspective"), Kw("sample"),
                Kw("extern"), Kw("precise"), Kw("shared"), Kw("groupshared"), Kw("uniform"), Kw("volatile"),
                Kw("const"))
            .Then(static kw => kw switch
            {
                "stage" => ElementModifierKind.Stage,
                "static" => ElementModifierKind.Static,
                "override" => ElementModifierKind.Override,
                "clone" => ElementModifierKind.Clone,
                "abstract" => ElementModifierKind.Abstract,
                "inline" => ElementModifierKind.Inline,
                "compose" => ElementModifierKind.Compose,
                "stream" => ElementModifierKind.Stream,
                "patchstream" => ElementModifierKind.PatchStream,
                "linear" => ElementModifierKind.Linear,
                "centroid" => ElementModifierKind.Centroid,
                "nointerpolation" => ElementModifierKind.NoInterpolation,
                "noperspective" => ElementModifierKind.NoPerspective,
                "sample" => ElementModifierKind.Sample,
                "extern" => ElementModifierKind.Extern,
                "precise" => ElementModifierKind.Precise,
                "shared" => ElementModifierKind.Shared,
                "groupshared" => ElementModifierKind.GroupShared,
                "uniform" => ElementModifierKind.Uniform,
                "volatile" => ElementModifierKind.Volatile,
                _ => ElementModifierKind.Const,
            });

        var elementModifierToken = OneOf(
            asciiElementModifier,
            Kw("row_major").Then(ElementModifierKind.RowMajor),
            Kw("column_major").Then(ElementModifierKind.ColumnMajor));

        // Avoid PARLOT101: ';' vs ':' vs '{' — all 3 skip whitespace with exact first-char lookup!
        var methodBodyTail = OneOf(
            semicolon.Then(static _ => new MethodBodyOrAbstract(true, null, null)),
            colon.SkipAnd(identifier).And(blockStatement).AndSkip(optSemicolon)
                .Then(static tuple => new MethodBodyOrAbstract(false, tuple.Item1, tuple.Item2)),
            blockStatement.AndSkip(optSemicolon)
                .Then(static body => new MethodBodyOrAbstract(false, null, body)));

        var methodParamsAndBody = Between(openParen, methodParameters, closeParen).And(methodBodyTail);

        // Factored on leading `identifier` ONCE -> eliminates BOTH PARLOT103 findings!
        var afterIdentMethodGeneric = Between(openAngle, genericsList, closeAngle)
            .AndSkip(dot)
            .And(identifier)
            .And(methodParamsAndBody)
            .Then(static tuple => new AfterIdentTail(1, GenArgs: tuple.Item1, SubName: tuple.Item2, Params: tuple.Item3.Item1, Body: tuple.Item3.Item2));

        var afterIdentMethodDot = dot
            .SkipAnd(identifier)
            .And(methodParamsAndBody)
            .Then(static tuple => new AfterIdentTail(2, SubName: tuple.Item1, Params: tuple.Item2.Item1, Body: tuple.Item2.Item2));

        var afterIdentMethodDirect = methodParamsAndBody
            .Then(static tuple => new AfterIdentTail(3, Params: tuple.Item1, Body: tuple.Item2));

        // Sampler body: `{ ... };`
        var afterIdentSamplerDirect = samplerBody
            .Then(static sb => new AfterIdentTail(4, Sampler: sb));

        // `[sizes]` or `= expr` or `;` member tail
        var afterIdentSemicolon = semicolon
            .Then(static _ => new AfterIdentTail(5));

        var afterIdentAssign = eqSign.SkipAnd(expression).And(qualifiers).AndSkip(semicolon)
            .Then(static tuple => new AfterIdentTail(5, Member: new MemberTail(null, tuple.Item1, tuple.Item2.Semantic, tuple.Item2.Register)));

        var afterIdentArray = arraySizes
            .And(Opt(eqSign.SkipAnd(expression)))
            .And(qualifiers)
            .And(Opt(eqSign.SkipAnd(expression)))
            .AndSkip(semicolon)
            .ThenTry(static (ParseContext _, int _, int _, (List<Expression>, Expression, MemberQualifier, Expression) tuple, out AfterIdentTail result) =>
            {
                var (sizes, val1, qual, val2) = tuple;
                if (val2 is not null && (val1 is not null || (qual.Semantic is null && qual.Register is null)))
                {
                    result = default;
                    return false;
                }
                var val = val1 ?? val2;
                result = new AfterIdentTail(5, Member: new MemberTail(sizes, val, qual.Semantic, qual.Register));
                return true;
            });

        // Every single alternative starts with a distinct punctuation token: '<', '.', '(', '{', ';', '=', '[', ':' -> PURE O(1) LOOKUP TABLE!
        var afterIdentColonOnly = colon.SkipAnd(OneOf(registerQualifier, semanticQualifier))
            .And(qualifiers)
            .And(OneOf(
                samplerBody.Then(static sb => new ColonTailResult(true, Sampler: sb)),
                eqSign.SkipAnd(expression).AndSkip(semicolon).Then(static val => new ColonTailResult(false, InitialValue: val)),
                semicolon.Then(static _ => new ColonTailResult(false))))
            .Then(static tuple =>
            {
                var first = tuple.Item1;
                var rest = tuple.Item2;
                var sem = rest.Semantic ?? first.Semantic;
                var reg = first.Register ?? rest.Register;
                return tuple.Item3.IsSampler
                    ? new AfterIdentTail(4, Qual: new MemberQualifier(sem, reg), Sampler: tuple.Item3.Sampler)
                    : new AfterIdentTail(5, Member: new MemberTail(null, tuple.Item3.InitialValue, sem, reg));
            });

        var elementAfterType = identifier
            .And(OneOf(
                afterIdentMethodDirect,
                afterIdentSemicolon,
                afterIdentAssign,
                afterIdentArray,
                afterIdentColonOnly,
                afterIdentSamplerDirect,
                afterIdentMethodDot,
                afterIdentMethodGeneric))
            .Then(static tuple =>
            {
                var (id, rest) = tuple;
                return rest.Kind switch
                {
                    1 => new ElementAfterTypeResult(1, new GenericIdentifier(id, rest.GenArgs!, ParlotSDSLHelpers.SpanLocation(id.Info, rest.GenArgs!.Info)), rest.SubName!, rest.Params, rest.Body, default, default, default),
                    2 => new ElementAfterTypeResult(1, id, rest.SubName!, rest.Params, rest.Body, default, default, default),
                    3 => new ElementAfterTypeResult(1, null, id, rest.Params, rest.Body, default, default, default),
                    4 => new ElementAfterTypeResult(2, null, id, null, default, rest.Qual, rest.Sampler, default),
                    _ => new ElementAfterTypeResult(3, null, id, null, default, default, default, rest.Member),
                };
            });

        // Split attributed ('[') vs modified (OneOrMany(modifier)) vs plain (typeName) so shaderElement has O(1) lookup!
        var attributedMemberOrMethod = attributeList
            .And(ZeroOrMany(elementModifierToken))
            .And(typeName)
            .And(elementAfterType)
            .ThenTry(static (ParseContext context, int start, int end, (ShaderAttributeList, IReadOnlyList<ElementModifierKind>, TypeName, ElementAfterTypeResult) item, out ShaderElement result) =>
                ParlotSDSLHelpers.TryBuildShaderElement(item.Item1, item.Item2, item.Item3, item.Item4, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), out result!));

        var modifiedMemberOrMethod = OneOrMany(elementModifierToken)
            .And(typeName)
            .And(elementAfterType)
            .ThenTry(static (ParseContext context, int start, int end, (IReadOnlyList<ElementModifierKind>, TypeName, ElementAfterTypeResult) item, out ShaderElement result) =>
                ParlotSDSLHelpers.TryBuildShaderElement(null, item.Item1, item.Item2, item.Item3, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), out result!));

        var plainMemberOrMethod = typeName
            .And(elementAfterType)
            .ThenTry(static (ParseContext context, int start, int end, (TypeName, ElementAfterTypeResult) item, out ShaderElement result) =>
                ParlotSDSLHelpers.TryBuildShaderElement(null, null, item.Item1, item.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), out result!));

        var shaderElement = OneOf(
            typeDefElement,
            bufferElement,
            shaderStruct.Then(static ShaderElement (s) => s),
            attributedMemberOrMethod,
            modifiedMemberOrMethod,
            plainMemberOrMethod);

        // --- Shader Class (split by leading token for O(1) lookup!) ---
        var genericParamDecl = typeName.And(identifier)
            .Then(static tuple => new ShaderParameter(tuple.Item1, tuple.Item2));

        var shaderGenerics = Between(openAngle, Separated(comma, genericParamDecl), closeAngle)
            .Then(static (context, start, end, list) =>
                new ShaderParameterDeclarations(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start + 1, end - 1))
                {
                    Parameters = list is List<ShaderParameter> l ? l : [.. list]
                });

        var shaderMixins = colon.SkipAnd(Separated(comma, identifierBase));

        var shaderClassBody = OneOf(Kw("shader"), Kw("class"))
            .SkipAnd(identifier)
            .And(Opt(shaderGenerics))
            .And(Opt(shaderMixins))
            .And(Between(openBrace, ZeroOrMany(shaderElement), closeBrace))
            .AndSkip(optSemicolon);

        var plainShaderClass = shaderClassBody
            .Then(static (context, start, end, tuple) =>
                (ShaderDeclaration)ParlotSDSLHelpers.BuildShaderClass(
                    null, false, tuple.Item1, tuple.Item2, tuple.Item3, tuple.Item4,
                    ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var internalShaderClass = Kw("internal").SkipAnd(Opt(Kw("partial"))).SkipAnd(shaderClassBody)
            .Then(static (context, start, end, tuple) =>
                (ShaderDeclaration)ParlotSDSLHelpers.BuildShaderClass(
                    null, true, tuple.Item1, tuple.Item2, tuple.Item3, tuple.Item4,
                    ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var attributedShaderClass = attributeList
            .And(Kw("internal").ThenElse(true, false))
            .AndSkip(Opt(Kw("partial")))
            .And(shaderClassBody)
            .Then(static (context, start, end, tuple) =>
            {
                var (attrs, isInternal, (name, generics, mixins, elements)) = tuple;
                return (ShaderDeclaration)ParlotSDSLHelpers.BuildShaderClass(
                    attrs, isInternal, name, generics, mixins, elements,
                    ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end));
            });

        // --- SDFX Effect & Params ---
        var usingParamsStmt = Kw("using").SkipAnd(Kw("params")).SkipAnd(expression).AndSkip(semicolon)
            .Then(static (context, start, end, expr) =>
                (Statement)new UsingParams(expr, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end - 1)));

        var mixinKind = OneOf(
            Kw("compose").Then(Specification.MixinKindSDFX.ComposeSet),
            Kw("child").Then(Specification.MixinKindSDFX.Child),
            Kw("clone").Then(Specification.MixinKindSDFX.Clone),
            Kw("macro").Then(Specification.MixinKindSDFX.Macro));

        var mixinStmt = Kw("mixin")
            .SkipAnd(mixinKind.Else(Specification.MixinKindSDFX.Default))
            .And(expression)
            .AndSkip(semicolon)
            .Then(static (context, start, end, tuple) =>
                (Statement)ParlotSDSLHelpers.CreateMixinStatement(
                    tuple.Item1,
                    tuple.Item2,
                    ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var effectDiscardStmt = Kw("discard").AndSkip(semicolon)
            .Then(static (context, start, end, _) =>
                (Statement)new EffectDiscardStatement(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end)));

        var (effectIf, effectLoop, effectAttrControlOrLoop) = BuildControlAndLoop(effectStatement);

        effectBlock.Parser = Between(openBrace, ZeroOrMany(effectStatement), closeBrace)
            .Then(static (context, start, end, stmts) =>
                new BlockStatement(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Statements = stmts is List<Statement> l ? l : [.. stmts]
                });

        effectStatement.Parser = OneOf(
            effectBlock.Then(static Statement (b) => b),
            usingParamsStmt,
            mixinStmt,
            effectAttrControlOrLoop,
            effectIf,
            effectLoop,
            constDeclareStatement,
            plainDeclareStatement,
            expressionStatement,
            effectDiscardStmt);

        var effectTail = typeName.And(effectBlock).AndSkip(optSemicolon);

        var plainShaderEffect = Kw("effect").SkipAnd(effectTail)
            .Then(static tuple => (ShaderDeclaration)new ShaderEffect(tuple.Item1, false, default) { Block = tuple.Item2 });

        var plainShaderKeywordEffect = Kw("shader")
            .Then(static (context, start, end, _) => ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
            .And(effectTail)
            .Then(static tuple => (ShaderDeclaration)new ShaderEffect(tuple.Item2.Item1, false, default)
            {
                ShaderKeyword = tuple.Item1,
                Block = tuple.Item2.Item2
            });

        // Factor `partial` once to avoid PARLOT103 between partialShaderClass and partialShaderEffect!
        var partialDecl = isEffectFile
            ? Kw("partial").SkipAnd(OneOf(
                plainShaderKeywordEffect.Then(static d => { ((ShaderEffect)d).IsPartial = true; return d; }),
                plainShaderClass,
                plainShaderEffect.Then(static d => { ((ShaderEffect)d).IsPartial = true; return d; })))
            : Kw("partial").SkipAnd(OneOf(
                plainShaderClass,
                plainShaderEffect.Then(static d => { ((ShaderEffect)d).IsPartial = true; return d; })));

        var effectParam = typeName
            .And(identifier)
            .And(Opt(eqSign.SkipAnd(expression)))
            .AndSkip(semicolon)
            .Then(static (context, start, end, tuple) =>
                new EffectParameter(tuple.Item1, tuple.Item2, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end), tuple.Item3));

        var paramsDecl = Kw("params")
            .SkipAnd(typeName)
            .And(Between(openBrace, ZeroOrMany(effectParam), closeBrace))
            .AndSkip(optSemicolon)
            .Then(static (context, start, end, tuple) =>
                (ShaderDeclaration)new EffectParameters(tuple.Item1, ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    Parameters = tuple.Item2 is List<EffectParameter> l ? l : [.. tuple.Item2]
                });

        var usingNamespace = Kw("using")
            .SkipAnd(Separated(dot, identifier))
            .AndSkip(semicolon)
            .Then(static (context, start, end, ids) =>
                (ShaderDeclaration)new UsingShaderNamespace(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    NamespacePath = ids is List<Identifier> l ? l : [.. ids]
                });

        Parser<ShaderDeclaration> nsDeclaration = isEffectFile
            ? OneOf(
                attributedShaderClass,
                internalShaderClass,
                partialDecl,
                plainShaderKeywordEffect,
                plainShaderClass,
                plainShaderEffect,
                paramsDecl)
            : OneOf(
                attributedShaderClass,
                internalShaderClass,
                partialDecl,
                plainShaderClass,
                plainShaderEffect,
                paramsDecl);

        var namespacePath = Separated(dot, identifier)
            .Then(static (context, start, end, ids) =>
                (ids is List<Identifier> l ? l : [.. ids],
                 new Identifier(string.Join(".", ids.Select(static i => i.Name)), ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))));

        var namespaceDecl = Kw("namespace")
            .SkipAnd(namespacePath)
            .And(OneOf(
                semicolon.SkipAnd(ZeroOrMany(nsDeclaration)),
                Between(openBrace, ZeroOrMany(nsDeclaration), closeBrace)))
            .Then(static (context, start, end, tuple) =>
                (Node)new ShaderNamespace(ParlotSDSLHelpers.CreateLocation(context.Scanner.Buffer, start, end))
                {
                    NamespacePath = tuple.Item1.Item1,
                    Namespace = tuple.Item1.Item2,
                    Declarations = tuple.Item2 is List<ShaderDeclaration> l ? l : [.. tuple.Item2]
                });

        Parser<Node> topLevelItem = isEffectFile
            ? OneOf(
                namespaceDecl,
                attributedShaderClass.Then(static Node (d) => d),
                internalShaderClass.Then(static Node (d) => d),
                partialDecl.Then(static Node (d) => d),
                plainShaderKeywordEffect.Then(static Node (d) => d),
                plainShaderClass.Then(static Node (d) => d),
                plainShaderEffect.Then(static Node (d) => d),
                paramsDecl.Then(static Node (d) => d),
                usingNamespace.Then(static Node (d) => d))
            : OneOf(
                namespaceDecl,
                attributedShaderClass.Then(static Node (d) => d),
                internalShaderClass.Then(static Node (d) => d),
                partialDecl.Then(static Node (d) => d),
                plainShaderClass.Then(static Node (d) => d),
                plainShaderEffect.Then(static Node (d) => d),
                paramsDecl.Then(static Node (d) => d),
                usingNamespace.Then(static Node (d) => d));

        var shaderFile = ZeroOrMany(topLevelItem)
            .Then(static (context, start, end, items) =>
                ParlotSDSLHelpers.BuildShaderFile(items, new TextLocation(context.Scanner.Buffer.AsMemory(), ..)));

        return new GrammarParts(shaderFile, expression, numberLiteral);
    }
}
