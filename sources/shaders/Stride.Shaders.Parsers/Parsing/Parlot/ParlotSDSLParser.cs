// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using Parlot;
using Parlot.Fluent;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.Parlot;

/// <summary>
/// Parlot-based SDSL/SDFX parser equivalent to <see cref="SDSLParser"/>.
/// Uses Parlot 2.5's fluent parser with native comment-skipping and single-loop operator precedence climbing.
/// </summary>
public static class ParlotSDSLParser
{
    private static readonly Parser<ShaderFile> ShaderFileParser = ParlotSDSLGrammar.BuildShaderFileParser(isEffectFile: false);
    private static readonly Parser<ShaderFile> EffectFileParser = ParlotSDSLGrammar.BuildShaderFileParser(isEffectFile: true);
    private static readonly Parser<Expression> ExpressionParser = ParlotSDSLGrammar.BuildExpressionParser();
    private static readonly Parser<Literal> NumberParser = ParlotSDSLGrammar.BuildNumberParser();

    public static Parser<ShaderFile> GetShaderFileParser(bool isEffectFile = false)
        => isEffectFile ? EffectFileParser : ShaderFileParser;

    /// <summary>
    /// Runs Parlot's static grammar analyzer on the SDSL grammar and returns all findings.
    /// </summary>
    public static IReadOnlyList<(string RuleId, string Category, string Message)> AnalyzeGrammar(bool isEffectFile = false)
    {
        var findings = global::Parlot.Analysis.GrammarAnalyzer.Analyze(isEffectFile ? EffectFileParser : ShaderFileParser);
        var list = new List<(string, string, string)>(findings.Count);
        foreach (var f in findings)
            list.Add((f.Rule.Id, f.Rule.Category.ToString(), f.Message));
        return list;
    }

    /// <summary>
    /// Parses an SDSL or SDFX shader file using the Parlot fluent parser.
    /// </summary>
    public static ParseResult Parse(string code, bool isEffectFile = false)
    {
        var parser = isEffectFile ? EffectFileParser : ShaderFileParser;
        if (parser.TryParse(code, out var ast, out var error))
            return new ParseResult { AST = ast };

        return ParlotSDSLHelpers.CreateParseResult(code, null, error?.Position.Offset ?? 0, error?.Message);
    }

    /// <summary>
    /// Parses a standalone SDSL expression.
    /// </summary>
    public static bool TryParseExpression(string code, [MaybeNullWhen(false)] out Expression expression)
        => ExpressionParser.TryParse(code, out expression);

    /// <summary>
    /// Parses a standalone SDSL numeric literal and reports whether the entire input was consumed.
    /// </summary>
    public static bool TryParseNumber(string code, [MaybeNullWhen(false)] out Literal literal, out bool consumedAll)
    {
        var context = new ParseContext(new global::Parlot.Scanner(code));
        if (NumberParser.TryParse(context, out var parsed) && parsed is not null)
        {
            literal = parsed;
            consumedAll = context.Scanner.Cursor.Eof;
            return true;
        }
        literal = null;
        consumedAll = false;
        return false;
    }
}
