// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing.Parlot;

/// <summary>
/// Source-generated Parlot 2.5 SDSL/SDFX parser with zero runtime Parlot dependency.
/// The parsing methods in <c>Generated/</c> are generated from <c>ParlotGeneratedSDSLParser.parlot.cs</c>.
/// </summary>
internal static partial class ParlotGeneratedSDSLParser
{
    internal static partial bool TryParseShaderFile(string text, [MaybeNullWhen(false)] out ShaderFile value, out (int Offset, int Line, int Column) failure);

    internal static partial bool TryParseEffectFile(string text, [MaybeNullWhen(false)] out ShaderFile value, out (int Offset, int Line, int Column) failure);

    internal static partial bool TryParseExpression(string text, [MaybeNullWhen(false)] out Expression value);

    internal static partial bool TryParseNumber(string text, [MaybeNullWhen(false)] out Literal value);

    /// <summary>
    /// Parses an SDSL or SDFX shader file using the source-generated Parlot parser.
    /// </summary>
    internal static ParseResult Parse(string code, bool isEffectFile = false)
    {
        if (isEffectFile)
        {
            if (TryParseEffectFile(code, out var ast, out var failure))
                return new ParseResult { AST = ast };
            return ParlotSDSLErrorReporter.CreateErrorResult(code, isEffectFile: true, failure.Offset);
        }
        else
        {
            if (TryParseShaderFile(code, out var ast, out var failure))
                return new ParseResult { AST = ast };
            return ParlotSDSLErrorReporter.CreateErrorResult(code, isEffectFile: false, failure.Offset);
        }
    }
}
