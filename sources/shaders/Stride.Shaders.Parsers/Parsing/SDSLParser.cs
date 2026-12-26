using System.Diagnostics.CodeAnalysis;
using Stride.Shaders.Parsing.Parlot;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsing;

/// <summary>
/// Entry point for parsing SDSL and SDFX shader files.
/// </summary>
public static class SDSLParser
{
    /// <summary>Parses a shader file.</summary>
    /// <param name="isEffectFile">Whether the code is an .sdfx file, where <c>shader</c> can declare an effect (see <see cref="SDFX.AST.ShaderEffect.ShaderKeyword"/>).</param>
    public static ParseResult Parse(string code, bool isEffectFile = false)
#if !PARLOT_REGEN
        => ParlotGeneratedSDSLParser.Parse(code, isEffectFile);
#else
        => throw new NotSupportedException("Parlot parser is excluded during ParlotRegen builds.");
#endif

    internal static bool TryParseExpression(string text, [MaybeNullWhen(false)] out Expression expression)
#if !PARLOT_REGEN
        => ParlotGeneratedSDSLParser.TryParseExpression(text, out expression);
#else
        => throw new NotSupportedException("Parlot parser is excluded during ParlotRegen builds.");
#endif
}
