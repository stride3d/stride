using System.Reflection;
using System.Runtime.CompilerServices;
using Stride.Shaders.Parsing.SDSL;
using Stride.Shaders.Parsing.SDSL.AST;
using Stride.Shaders.Parsing.SDSL.PreProcessing;

namespace Stride.Shaders.Parsing;

/// <summary>
/// Wrapper class for both grammar and code preprocessor
/// </summary>
public static class SDSLParser
{
    private const string ParlotAssemblyName = "Stride.Shaders.Parsers.Parlot";

    /// <summary>
    /// Selects between the legacy recursive-descent parser (<see langword="false"/>, default)
    /// and the Parlot source-generated parser (<see langword="true"/>).
    /// Can also be enabled via the <c>Stride.Shaders.UseParlot</c> AppContext switch
    /// or the <c>STRIDE_SDSL_PARSER=parlot</c> environment variable.
    /// </summary>
    public static bool UseParlot { get; set; } = ResolveDefaultUseParlot();

    /// <summary>
    /// Registered Parlot parser implementation. Automatically populated by
    /// <c>Stride.Shaders.Parsers.Parlot</c>'s module initializer when loaded.
    /// </summary>
    public static Func<string, bool, ParseResult>? ParlotParser { get; set; }

    private static bool ResolveDefaultUseParlot()
    {
        if (AppContext.TryGetSwitch("Stride.Shaders.UseParlot", out var enabled))
            return enabled;
        return string.Equals(Environment.GetEnvironmentVariable("STRIDE_SDSL_PARSER"), "parlot", StringComparison.OrdinalIgnoreCase);
    }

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
    {
        var parser = ParlotParser ?? EnsureParlotParserLoaded();
        return parser(code, isEffectFile);
    }

    private static Func<string, bool, ParseResult> EnsureParlotParserLoaded()
    {
        try
        {
            var assembly = Assembly.Load(ParlotAssemblyName);
            RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        }
        catch (Exception ex) when (ParlotParser is null)
        {
            throw new InvalidOperationException(
                $"Parlot SDSL parser requested (SDSLParser.UseParlot = true), but '{ParlotAssemblyName}' could not be loaded. Reference Stride.Shaders.Parsers.Parlot or assign SDSLParser.ParlotParser.",
                ex);
        }

        return ParlotParser ?? throw new InvalidOperationException(
            $"Assembly '{ParlotAssemblyName}' was loaded, but did not register SDSLParser.ParlotParser.");
    }
}
