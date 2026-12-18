// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.Parlot;

/// <summary>
/// Source-generated Parlot 2.5 SDSL/SDFX parser with zero runtime Parlot dependency.
/// The parsing methods are generated at build time from <c>ParlotGeneratedSDSLParser.parlot.cs</c>.
/// </summary>
public static partial class ParlotGeneratedSDSLParser
{
    [ModuleInitializer]
    internal static void Register()
    {
        SDSLParser.ParlotParser ??= Parse;
    }

    public static partial bool TryParseShaderFile(string text, [MaybeNullWhen(false)] out ShaderFile value, out (int Offset, int Line, int Column) failure);

    public static partial bool TryParseEffectFile(string text, [MaybeNullWhen(false)] out ShaderFile value, out (int Offset, int Line, int Column) failure);

    public static partial bool TryParseExpression(string text, [MaybeNullWhen(false)] out Expression value);

    public static partial bool TryParseNumber(string text, [MaybeNullWhen(false)] out Literal value);

    /// <summary>
    /// Parses an SDSL or SDFX shader file using the source-generated Parlot parser.
    /// </summary>
    public static ParseResult Parse(string code, bool isEffectFile = false)
    {
        if (isEffectFile)
        {
            if (TryParseEffectFile(code, out var ast, out var failure))
                return new ParseResult { AST = ast };
            return ParlotSDSLHelpers.CreateParseResult(code, null, failure.Offset, null);
        }
        else
        {
            if (TryParseShaderFile(code, out var ast, out var failure))
                return new ParseResult { AST = ast };
            return ParlotSDSLHelpers.CreateParseResult(code, null, failure.Offset, null);
        }
    }
}
