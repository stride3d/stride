using Stride.Shaders.Parsing.Parlot;
using Stride.Shaders.Parsing.SDSL;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Parsing.SDSL.PreProcessing;

namespace Stride.Shaders.Parsing;

/// <summary>
/// Wrapper class for both grammar and code preprocessor
/// </summary>
public static class SDSLParser
{
    /// <summary>
    /// Selects between the legacy recursive-descent parser (<see langword="false"/>, default)
    /// and the Parlot source-generated parser (<see langword="true"/>).
    /// Can also be enabled via the <c>Stride.Shaders.UseParlot</c> AppContext switch.
    /// </summary>
    public static bool UseParlot { get; set; } = ResolveDefaultUseParlot();

    private static bool ResolveDefaultUseParlot()
        => AppContext.TryGetSwitch("Stride.Shaders.UseParlot", out var enabled) && enabled;

    /// <summary>Parses a shader file using the currently selected parser (<see cref="UseParlot"/>).</summary>
    /// <param name="isEffectFile">Whether the code is an .sdfx file, where <c>shader</c> can declare an effect (see <see cref="SDFX.AST.ShaderEffect.ShaderKeyword"/>).</param>
    public static ParseResult Parse(string code, bool isEffectFile = false)
        => UseParlot ? ParseParlot(code, isEffectFile) : ParseLegacy(code, isEffectFile);

    /// <summary>Parses a shader file using the legacy recursive-descent parser.</summary>
    public static ParseResult ParseLegacy(string code, bool isEffectFile = false)
    {
        var c = new CommentProcessedCode(code);
        return Grammar.Match<CommentProcessedCode, ShaderFileParser, ShaderFile>(c, new ShaderFileParser { IsEffectFile = isEffectFile });
    }

    /// <summary>Parses a shader file using the Parlot source-generated parser.</summary>
    public static ParseResult ParseParlot(string code, bool isEffectFile = false)
#if !PARLOT_REGEN
        => ParlotGeneratedSDSLParser.Parse(code, isEffectFile);
#else
        => throw new NotSupportedException("Parlot parser is excluded during ParlotRegen builds.");
#endif
}
