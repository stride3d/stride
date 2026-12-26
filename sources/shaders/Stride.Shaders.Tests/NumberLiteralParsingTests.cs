using Stride.Shaders.Parsing.Parlot;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsers.Tests;

// Direct, literal-level tests for float literal parsing.
//
// These tests intentionally bypass full shader parsing (unlike ParsingTests.ParseFile) so that
// float literal grammar behavior can be validated in isolation: the error message and location
// produced when parsing a shader depend on the surrounding expression/statement context (e.g.
// "1.q" errors differently depending on where it is placed in a shader), which makes it hard to
// assert precise pass/fail semantics for the literal grammar itself.
//
// Grammar reference (HLSL floating-point numbers):
// https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-appendix-grammar#floating-point-numbers
//
//   Float-Literal ::= Digits '.' Digits? Exponent? Float-Suffix?
//                    | Digits Exponent Float-Suffix?
//                    | '.' Digits Exponent? Float-Suffix?
//                    | Digits Float-Suffix
//   Exponent ::= ('e' | 'E') ('+' | '-')? Digits
//   Float-Suffix ::= 'f' | 'F' | 'h' | 'H' | 'l' | 'L'
public class NumberLiteralParsingTests
{
    static (FloatLiteral? Literal, bool Matched) ParseFloat(string text)
    {
        var matched = ParlotGeneratedSDSLParser.TryParseNumber(text, out var parsed) && parsed is FloatLiteral;
        return (parsed as FloatLiteral, matched);
    }

    public static IEnumerable<object[]> ValidFloatLiterals()
    {
        // digit-sequence '.' digit-sequence(opt)
        yield return ["0.", 0.0];
        yield return ["1.", 1.0];
        yield return ["1.0", 1.0];
        yield return ["123.456", 123.456];
        // '.' digit-sequence
        yield return [".5", 0.5];
        yield return [".0", 0.0];
        // digit-sequence exponent-part (no dot required)
        yield return ["1e2", 1e2];
        yield return ["1E2", 1e2];
        yield return ["1e+2", 1e2];
        yield return ["1e-2", 1e-2];
        // fractional-constant exponent-part
        yield return ["1.5e2", 1.5e2];
        yield return ["1.e2", 1.0e2];
        yield return [".5e2", 0.5e2];
        // floating-suffix
        // NOTE: the official HLSL grammar treats the floating-suffix as case-insensitive
        // ('f' | 'F' | 'h' | 'H' | 'l' | 'L'), but the SDSL parser currently only recognizes
        // the lowercase forms below (plus explicit sizes "f16"/"f32"/"f64"/"d").
        // Uppercase suffixes are covered as a negative case in UppercaseFloatSuffixIsNotRecognizedByFloatParser.
        yield return ["1.f", 1.0];
        yield return ["1.h", 1.0];
        yield return ["1.0f", 1.0];
        yield return ["1e2f", 1e2];
        // digit-sequence floating-suffix (no dot, no exponent)
        yield return ["1f", 1.0];
        yield return ["1h", 1.0];
        // leading zeros
        yield return ["0f", 0.0];
        yield return ["00.5", 0.5];
        yield return ["0123.5", 123.5];
        yield return ["0e1", 0.0];
    }

    [Theory]
    [MemberData(nameof(ValidFloatLiterals))]
    public void ValidFloatLiteralParsesAndConsumesWholeInput(string text, double expected)
    {
        var (literal, matched) = ParseFloat(text);
        Assert.True(matched, $"Expected '{text}' to be parsed as a valid float literal, but it was rejected.");
        Assert.NotNull(literal);
        Assert.Equal(expected, literal!.Value, precision: 10);
    }

    // Cases that must NOT be accepted as a complete, self-contained float literal.
    public static IEnumerable<object[]> IncompleteOrInvalidFloatLiterals()
    {
        yield return ["."];       // lone dot, no digits at all
        yield return ["1e"];      // exponent with no digits
        yield return ["1e+"];     // exponent sign with no digits
        yield return ["1e-"];     // exponent sign with no digits
        yield return ["1.q"];     // trailing dot followed by an invalid suffix character
        yield return ["1.0q"];    // valid mantissa followed by an invalid suffix character
        yield return ["1eq"];     // 'e' not followed by a valid exponent
        yield return ["1.0fx"];   // valid float literal followed by garbage after the suffix
    }

    [Theory]
    [MemberData(nameof(IncompleteOrInvalidFloatLiterals))]
    public void InvalidOrIncompleteFloatLiteralIsNotFullyConsumed(string text)
    {
        var (_, matched) = ParseFloat(text);
        Assert.False(matched,
            $"Expected '{text}' to fail to parse as a complete float literal, but the whole input was accepted.");
    }

    [Fact]
    public void LoneDotIsNotAValidFloatLiteral()
    {
        var (literal, matched) = ParseFloat(".");
        Assert.False(matched);
        Assert.Null(literal);
    }

    [Theory]
    [InlineData("1e")]
    [InlineData("1e+")]
    [InlineData("1e-")]
    public void ExponentWithoutDigitsFailsToParse(string text)
    {
        var (literal, matched) = ParseFloat(text);
        Assert.False(matched, $"Expected '{text}' to fail because the exponent has no digits.");
        Assert.Null(literal);
    }

    [Theory]
    [InlineData("1.q")]
    [InlineData("1.0q")]
    [InlineData("1.0fx")]
    public void TrailingGarbageAfterValidFloatPrefixIsRejected(string text)
    {
        var (_, matched) = ParseFloat(text);
        Assert.False(matched, $"Expected '{text}' with trailing garbage not to parse as a complete float literal.");
    }

    // Regression test: a trailing-dot float literal (e.g. "1.") is valid per the HLSL grammar,
    // but a garbage character directly following it (e.g. "1.q") should still be reported as a
    // parse error once the invalid shader as a whole is parsed. See ParsingTests for the
    // full-shader version of this check.
    [Fact]
    public void TrailingDotFloatLiteralParsesAsExpectedValue()
    {
        var (literal, matched) = ParseFloat("1.");
        Assert.True(matched);
        Assert.NotNull(literal);
        Assert.Equal(1.0, literal!.Value, precision: 10);
    }

    // Known gap vs. the official HLSL grammar: floating-suffix is defined case-insensitively
    // ('f' | 'F' | 'h' | 'H' | 'l' | 'L'), but the SDSL parser only recognizes lowercase 'f'
    // and 'h' (plus explicit-size suffixes "f16"/"f32"/"f64"/"d").
    [Theory]
    [InlineData("1.F")]
    [InlineData("1.H")]
    public void UppercaseFloatSuffixIsNotRecognizedByFloatParser(string text)
    {
        var (_, matched) = ParseFloat(text);
        Assert.False(matched, $"Expected uppercase suffix in '{text}' not to parse as a complete float literal.");
    }
}
