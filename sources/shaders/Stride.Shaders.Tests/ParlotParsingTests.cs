// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using Stride.Shaders.Parsing;
using Stride.Shaders.Parsing.Parlot;
using Stride.Shaders.Parsing.SDFX.AST;
using Stride.Shaders.Parsing.SDSL.AST;

namespace Stride.Shaders.Parsers.Tests;

public class ParlotParsingTests
{
    public const string BlogPostShader = """
        namespace MyNameSpace
        {
            shader Parent
            {
                struct MyStruct
                {
                    int a;
                };

                stream int a;

                stage abstract void DoSomething();

                void Method()
                {
                    int a = 0;
                    float4 buffer = float4(1,3, float2(1,2));
                    float4x4 a = float4x4(
                        float4(1,2,3,4),
                        float4(1,2,3,4),
                        float4(1,2,3,4),
                        float4(1,2,3,4)
                    );
                    for(;;)
                    {
                        if(i == 5)
                        {
                            Print(i);
                        }
                    }
                    int b = (a - 10 / 3 ) * 32 +( streams.color.Normalize() + 2);
                    if(a == 2)
                    {

                    }
                }
            };
        }
        """;

    [Fact]
    public void BlogPostShaderMatchesCustomParser()
    {
        var custom = SDSLParser.ParseLegacy(BlogPostShader);
        var generated = SDSLParser.ParseParlot(BlogPostShader);

        Assert.Empty(custom.Errors);
        Assert.Empty(generated.Errors);
        Assert.NotNull(custom.AST);
        Assert.NotNull(generated.AST);

        AssertAstEquivalent(custom.AST!, generated.AST!, "BlogPostShader");
    }

    [Theory]
    [MemberData(nameof(ParsingTests1.GetShaderFilePaths), MemberType = typeof(ParsingTests1))]
    public void ParseFileMatchesCustomParser(string path)
    {
        var text = MonoGamePreProcessor.OpenAndRun(path, []);
        var isEffectFile = path.EndsWith(".sdfx", StringComparison.OrdinalIgnoreCase);

        var custom = SDSLParser.ParseLegacy(text, isEffectFile);
        var generated = SDSLParser.ParseParlot(text, isEffectFile);

        Assert.True(custom.Errors.Count == 0, $"Custom parser failed on {path}:\n" + string.Join("\n", custom.Errors));
        Assert.True(generated.Errors.Count == 0, $"Parlot source-generated parser failed on {path}:\n" + string.Join("\n", generated.Errors));
        Assert.NotNull(custom.AST);
        Assert.NotNull(generated.AST);

        AssertAstEquivalent(custom.AST!, generated.AST!, path);
    }

    [Theory]
    [InlineData("(float)(uint)x", "(float)(uint)x", typeof(CastExpression))]
    [InlineData("(float)(uint)-x", "(float)(uint)-x", typeof(CastExpression))]
    [InlineData("(float)(uint)(x)", "(float)(uint)(x)", typeof(CastExpression))]
    [InlineData("(float2)(uint2)v", "(float2)(uint2)v", typeof(CastExpression))]
    [InlineData("(float)(int)(uint)x", "(float)(int)(uint)x", typeof(CastExpression))]
    [InlineData("(float)-x * y", "( (float)-x * y )", typeof(BinaryExpression))]
    [InlineData("(float)(a) - b", "( (float)(a) - b )", typeof(BinaryExpression))]
    [InlineData("(a)(uint)x", "(a)(uint)x", typeof(CastExpression))]
    [InlineData("(a)(b)", "(a)(b)", typeof(CastExpression))]
    [InlineData("(a) - b", "( (a) - b )", typeof(BinaryExpression))]
    [InlineData("(a) + -b", "( (a) + -b )", typeof(BinaryExpression))]
    [InlineData("-(float)(uint)x", "-(float)(uint)x", typeof(PrefixExpression))]
    [InlineData("~(uint)x", "~(uint)x", typeof(PrefixExpression))]
    [InlineData("!(bool)(uint)x", "!(bool)(uint)x", typeof(PrefixExpression))]
    public void CastOperandParses(string text, string expected, Type expectedType)
    {
        Assert.True(ParlotGeneratedSDSLParser.TryParseExpression(text, out var genParsed), text);
        Assert.Equal(expected, genParsed!.ToString());
        Assert.IsType(expectedType, genParsed);
    }

    [Theory]
    [MemberData(nameof(NumberLiteralParsingTests.ValidFloatLiterals), MemberType = typeof(NumberLiteralParsingTests))]
    public void ValidFloatLiteralParses(string text, double expected)
    {
        Assert.True(ParlotGeneratedSDSLParser.TryParseNumber(text, out var genLit), text);
        var genFloatLit = Assert.IsType<FloatLiteral>(genLit);
        Assert.Equal(expected, genFloatLit.Value, precision: 10);
    }

    [Theory]
    [MemberData(nameof(NumberLiteralParsingTests.IncompleteOrInvalidFloatLiterals), MemberType = typeof(NumberLiteralParsingTests))]
    public void InvalidOrIncompleteFloatLiteralNotFullyConsumed(string text)
    {
        Assert.False(ParlotGeneratedSDSLParser.TryParseNumber(text, out _), text);
    }

    [Theory]
    [InlineData("float i = a.;")]
    [InlineData("float i = a . ;")]
    [InlineData("float i = 1..;")]
    [InlineData("float i = 1.0.;")]
    [InlineData("float i = a.b.;")]
    [InlineData("float i = a[;")]
    [InlineData("float i = a[];")]
    [InlineData("float i = a[1;")]
    [InlineData("float i = a[1].;")]
    public void DanglingPostfixAccessorIsAnError(string statement)
    {
        var text = "shader Foo { void Bar() { float a = 0; " + statement + " } };";
        var genResult = SDSLParser.ParseParlot(text);
        Assert.True(genResult.Errors.Count > 0, "Expected a generated parse error for '" + statement + "'");
    }

    [Theory]
    [InlineData("float i = a.x;")]
    [InlineData("float i = a . x;")]
    [InlineData("float i = a.b.c;")]
    [InlineData("float i = a[1];")]
    [InlineData("float i = a[1].x;")]
    [InlineData("float i = a[1][2];")]
    [InlineData("float i = a.Foo(1).x;")]
    [InlineData("float i = a++;")]
    [InlineData("float i = a[1]++;")]
    [InlineData("float i = 1.;")]
    public void PostfixAccessorChainParses(string statement)
    {
        var text = "shader Foo { void Bar() { float a = 0; " + statement + " } };";
        var custom = SDSLParser.ParseLegacy(text);
        var generated = SDSLParser.ParseParlot(text);
        Assert.Empty(generated.Errors);
        AssertAstEquivalent(custom.AST!, generated.AST!, statement);
    }

    [Theory]
    [InlineData("shader S { SamplerState Linear;", "shader S")]
    [InlineData("shader S { float4 F() { return 0; }", "shader S")]
    [InlineData("shader S { cbuffer PerDraw { float a; }", "shader S")]
    [InlineData("shader S { cbuffer PerDraw { float a;", "cbuffer PerDraw")]
    [InlineData("shader S { rgroup PerDraw { Texture2D T;", "rgroup PerDraw")]
    [InlineData("namespace N.M { shader S { };", "namespace N.M")]
    [InlineData("shader S\n{\n    float4 F()\n    {\n        return 0;", "the block that starts on line 4")]
    [InlineData("shader S { void F() { switch (1) { case 0: break;", "the switch that starts on line 1")]
    public void ParlotCodeThatEndsBeforeAClosingBraceSaysSo(string code, string opened)
    {
        var error = SDSLParser.ParseParlot(code).Errors[0];
        Assert.Equal($"SDSL0051: The code ends inside {opened}, before its closing brace. Add the missing '}}'", error.Message);
        Assert.Equal(code.Length, error.Location.Position);
    }

    [Theory]
    [InlineData("shader S { void F() { int triangle=1<2?3:4; } };", "triangle")]
    [InlineData("shader S { void F() { float4 texture = 0; } };", "texture")]
    [InlineData("shader S { void F() { int a, line[2]; } };", "line")]
    [InlineData("shader S { float point; };", "point")]
    public void ParlotReservedWordAsANameSaysSo(string code, string word)
    {
        var errors = SDSLParser.ParseParlot(code).Errors;
        Assert.StartsWith($"SDSL0048: '{word}' is a reserved word and can't be a name.", errors[0].Message);
        Assert.DoesNotContain(errors, x => x.Message.StartsWith("SDSL0049"));
        Assert.EndsWith($": {word}", errors[0].ToString());
    }

    [Fact]
    public void ParlotReservedMethodNameKeepsGeneralError()
    {
        var errors = SDSLParser.ParseParlot("shader S { float4 point(float4 a) { return a; } };").Errors;
        Assert.StartsWith("SDSL0001", errors[0].Message);
    }

    [Theory]
    [InlineData("shader S { };\nfloat PW <float uimin=1.0;> = 15.0;")]
    [InlineData("namespace N;\nshader S { };\nfloat PW;")]
    [InlineData("namespace N { shader S { }; float PW; }")]
    public void ParlotCodeAfterShaderSaysSo(string code)
    {
        var error = SDSLParser.ParseParlot(code).Errors[0];
        Assert.StartsWith("SDSL0049: Code after the end of shader S.", error.Message);
        Assert.EndsWith(": float", error.ToString());
    }

    [Fact]
    public void ParlotCodeAfterParamsKeepsGeneralError()
    {
        var errors = SDSLParser.ParseParlot("params P { bool A; }\nfloat PW;").Errors;
        Assert.StartsWith("SDSL0001", errors[0].Message);
    }

    [Theory]
    [InlineData("return a + ;", ";")]
    [InlineData("return a +\n}", "}")]
    [InlineData("return a * (b - );", ")")]
    [InlineData("float4 c = a + ;", ";")]
    [InlineData("c = a + ;", ";")]
    [InlineData("if (a && ) { }", ")")]
    [InlineData("F(a + );", ")")]
    [InlineData("return a b;", "b")]
    [InlineData("int b = 1 }", "}")]
    public void ParlotErrorIsAtTheBadToken(string statement, string token)
    {
        var code = $"shader S\n{{\n    float4 F()\n    {{\n        {statement}\n    }}\n}};";
        var error = SDSLParser.ParseParlot(code).Errors[0];
        Assert.EndsWith($": {token}", error.ToString());
        Assert.Equal(code[..error.Location.Position].Count(c => c == '\n') + 1, error.Location.Line);
    }

    [Theory]
    [InlineData("shader S { void F() { return a +", "")]
    [InlineData("shader S { void F() { return a", "")]
    [InlineData("shader S { float a", "")]
    public void ParlotErrorAtEndOfCodeCanBeWritten(string code, string token)
    {
        var error = SDSLParser.ParseParlot(code).Errors[0];
        Assert.EndsWith($": {token}", error.ToString());
    }

    [Fact]
    public void ParlotCommentAndTabLocationsMatchFile()
    {
        const string code = """
            // A line comment
            /* A block comment
               over three lines */
            shader S
            {
                // Another line comment
                void F() { /* before */ int x = 1 }
            };
            """;

        var error = SDSLParser.ParseParlot(code).Errors[0];
        Assert.Equal((7, 39), (error.Location.Line, error.Location.Column));

        var tabError = SDSLParser.ParseParlot("shader S\n{\n\tvoid F() {\t/*\tx\t*/\tint y = 1 }\n};").Errors[0];
        Assert.Equal((3, 31), (tabError.Location.Line, tabError.Location.Column));

        var ok = SDSLParser.ParseParlot(code.Replace("int x = 1 }", "int x = 1; }"));
        Assert.Empty(ok.Errors);
        var shader = Assert.IsType<ShaderClass>(Assert.Single(((ShaderFile)ok.AST!).RootDeclarations));
        Assert.Equal((4, 1), (shader.Info.Line, shader.Info.Column));
        var declare = shader.Elements.OfType<ShaderMethod>().Single().Body!.Statements.Single();
        Assert.Equal((7, 29), (declare.Info.Line, declare.Info.Column));
    }

    [Theory]
    [InlineData("shader S { rgroup PerMaterial { stage Texture2D ShrinkTexture; stage compose ComputeFloat ShrinkStrength; } };", "Composition ShrinkStrength", "rgroup PerMaterial")]
    [InlineData("shader S { cbuffer PerDraw { float Scale; compose ComputeColor Color; } };", "Composition Color", "cbuffer PerDraw")]
    [InlineData("shader S { cbuffer PerDraw { float Scale; [Link(\"X\")] compose ComputeColor Color; } };", "Composition Color", "cbuffer PerDraw")]
    [InlineData("shader S { cbuffer PerDraw { stage float2 GridSize; stage stream float2 ObjectUV; } };", "Stream ObjectUV", "cbuffer PerDraw")]
    public void ParlotComposeOrStreamInBufferSaysSo(string code, string member, string block)
    {
        var error = SDSLParser.ParseParlot(code).Errors[0];
        var blockKind = block.Split(' ')[0];
        Assert.True(error.Message.StartsWith($"SDSL0050: {member} is declared inside {block}, but it is not a member of a {blockKind}. Move it out of the block"), error.ToString());
    }

    [Fact]
    public void ParlotOtherWrongBufferMemberKeepsGeneralError()
    {
        var error = SDSLParser.ParseParlot("shader S { cbuffer PerDraw { float Scale; 42; } };").Errors[0];
        Assert.StartsWith("SDSL0001", error.Message);
    }

    [Theory]
    [InlineData("float3x1", "float3")]
    [InlineData("int1x2", "int2")]
    public void ParlotOneRowOrColumnMatrixConstructorSaysSo(string type, string vectorType)
    {
        var errors = SDSLParser.ParseParlot($"shader S {{ float4 F() {{ return {type}(1, 2); }} }};").Errors;
        Assert.StartsWith($"SDSL0155: {type} (a matrix with one row or one column) is not supported yet. Use {vectorType}.", errors[0].Message);
    }

    [Theory]
    [InlineData("typedef float Real;\nshader S { };", 1, 1, "SDSL0324: A typedef outside a shader is not supported. Declare it in the shader that uses it: its name works only in that shader.")]
    [InlineData("namespace N\n{\n    typedef float Real;\n}\nshader S { };", 3, 5, "SDSL0324: A typedef outside a shader is not supported.")]
    [InlineData("shader S { float F() { typedef float Real; return 1; } };", 1, 24, "SDSL0324: A typedef in a method is not supported. Declare it in the shader, outside the methods.")]
    [InlineData("shader S { typedef const float Real; };", 1, 20, "SDSL0324: const in a typedef is not supported. Write const where the type is used.")]
    [InlineData("shader S { typedef row_major float4x4 T; };", 1, 20, "SDSL0324: row_major in a typedef is not supported. Write row_major where the type is used.")]
    [InlineData("shader S { typedef column_major float4x4 T; };", 1, 20, "SDSL0324: column_major in a typedef is not supported.")]
    [InlineData("shader S { typedef struct { float A; } Data; };", 1, 20, "SDSL0324: struct in a typedef is not supported. Declare the struct on its own (struct Name { ... };), then use its name, or write typedef Name OtherName;.")]
    [InlineData("shader S { struct Data { float A; }; typedef struct Data Other; };", 1, 46, "SDSL0324: struct in a typedef is not supported.")]
    [InlineData("shader S { typedef int float; };", 1, 24, "SDSL0048: 'float' is a reserved word and can't be a name.")]
    public void ParlotUnsupportedTypeDefSaysSo(string code, int line, int col, string expectedMessage)
    {
        var error = SDSLParser.ParseParlot(code).Errors[0];
        Assert.Equal((line, col), (error.Location.Line, error.Location.Column));
        Assert.StartsWith(expectedMessage, error.Message);
    }

    [Fact]
    public void ParlotReturnStatementErrorAndEffectParity()
    {
        const string badReturn = """
            shader BadStatement
            {
                float4 F()
                {
                    return float4(1, 0, 0, 1) + ;
                }
            };
            """;
        var err = SDSLParser.ParseParlot(badReturn).Errors[0];
        Assert.Equal((5, 37), (err.Location.Line, err.Location.Column));
        Assert.Equal("SDSL0041: Expected expression or semi colon", err.Message);

        var brokenEffect = SDSLParser.ParseParlot("shader S { float4 F() { return 0 } };", isEffectFile: true);
        var brokenShader = SDSLParser.ParseParlot("shader S { float4 F() { return 0 } };", isEffectFile: false);
        Assert.Equal(brokenShader.Errors.Select(x => x.ToString()), brokenEffect.Errors.Select(x => x.ToString()));
    }

    [Theory]
    [InlineData("0u8", "8-bit and 16-bit")]
    [InlineData("0u16", "8-bit and 16-bit")]
    [InlineData("0xFFi16", "8-bit and 16-bit")]
    [InlineData("1i8", "8-bit and 16-bit")]
    [InlineData("1ux", "Invalid suffix 'ux'")]
    [InlineData("1uu", "Invalid suffix 'uu'")]
    [InlineData("1lL", "Invalid suffix 'lL'")]
    [InlineData("0x10q", "Invalid suffix 'q'")]
    [InlineData("18446744073709551616", "too large")]
    [InlineData("0x10000000000000000", "bigger than ulong")]
    [InlineData("09", null)]
    [InlineData("0x", null)]
    public void ParlotInvalidIntegerLiteralReportsExactError(string literal, string? expected)
    {
        Assert.False(ParlotGeneratedSDSLParser.TryParseNumber(literal, out _));
        var error = SDSLParser.ParseParlot($"shader S {{ void F() {{ int x = {literal}; }} }};").Errors[0];
        if (expected is not null)
            Assert.Contains(expected, error.Message);
    }

    internal static void AssertAstEquivalent(Node expected, Node actual, string context)
    {
        var sbExpected = new StringBuilder();
        var sbActual = new StringBuilder();
        DumpAst(expected, sbExpected, 0);
        DumpAst(actual, sbActual, 0);
        Assert.True(
            sbExpected.ToString() == sbActual.ToString(),
            $"AST mismatch in {context}:\n--- EXPECTED (Custom) ---\n{sbExpected}\n--- ACTUAL (Parlot) ---\n{sbActual}");
    }

    private static void DumpAst(Node? node, StringBuilder sb, int indent)
    {
        void Line(string s) => sb.Append(' ', indent * 2).AppendLine(s);

        if (node is null)
        {
            Line("<null>");
            return;
        }

        switch (node)
        {
            case ShaderFile f:
                Line($"ShaderFile(roots={f.RootDeclarations.Count}, ns={f.Namespaces.Count})");
                foreach (var r in f.RootDeclarations) DumpAst(r, sb, indent + 1);
                foreach (var n in f.Namespaces) DumpAst(n, sb, indent + 1);
                break;
            case UsingShaderNamespace u:
                Line($"Using({string.Join(".", u.NamespacePath.Select(x => x.Name))})");
                break;
            case ShaderNamespace ns:
                Line($"Namespace({ns.Namespace?.Name}, decls={ns.Declarations.Count})");
                foreach (var d in ns.Declarations) DumpAst(d, sb, indent + 1);
                break;
            case ShaderClass sc:
                Line($"ShaderClass({sc.Name.Name}, internal={sc.Internal}, attrs={sc.Attributes?.Attributes.Count ?? 0}, generics={sc.Generics?.Parameters.Count ?? 0}, mixins={sc.Mixins.Count}, elems={sc.Elements.Count})");
                if (sc.Attributes is not null) DumpAst(sc.Attributes, sb, indent + 1);
                if (sc.Generics is not null)
                    foreach (var g in sc.Generics.Parameters)
                        Line($"  GenericParam({g.TypeName} {g.Name.Name})");
                foreach (var m in sc.Mixins) DumpAst(m, sb, indent + 1);
                foreach (var e in sc.Elements) DumpAst(e, sb, indent + 1);
                break;
            case ShaderAttributeList al:
                Line($"AttrList({al.Attributes.Count})");
                foreach (var a in al.Attributes) DumpAst(a, sb, indent + 1);
                break;
            case AnyShaderAttribute a:
                Line($"Attr({a.Name.Name}, params={a.Parameters.Count})");
                foreach (var p in a.Parameters) DumpAst(p, sb, indent + 1);
                break;
            case TypeDef td:
                Line($"TypeDef({string.Join(", ", td.Names.Select(x => $"{x.Type}:{x.Name.Name}"))})");
                break;
            case ShaderBuffer buf:
                Line($"{buf.GetType().Name}({buf.Name}, group={buf.LogicalGroup}, members={buf.Members.Count})");
                foreach (var m in buf.Members) DumpAst(m, sb, indent + 1);
                break;
            case ShaderStruct st:
                Line($"Struct({st.TypeName.Name}, members={st.Members.Count})");
                foreach (var m in st.Members) DumpAst(m, sb, indent + 1);
                break;
            case ShaderStructMember sm:
                Line($"StructMember({sm.TypeModifier}, {sm.TypeName}, {sm.Name.Name}, arr={sm.TypeName.ArraySize?.Count ?? 0}, attrs={sm.Attributes?.Count ?? 0})");
                break;
            case ShaderSamplerComparisonState scs:
                Line($"SamplerComparisonState({scs.Name.Name}, stage={scs.IsStaged}, reg={scs.IgnoredRegister?.TextSpan.ToString()}, params={scs.Parameters.Count})");
                foreach (var p in scs.Parameters) DumpAst(p, sb, indent + 1);
                break;
            case ShaderSamplerState ss:
                Line($"SamplerState({ss.Name.Name}, stage={ss.IsStaged}, reg={ss.IgnoredRegister?.TextSpan.ToString()}, params={ss.Parameters.Count})");
                foreach (var p in ss.Parameters) DumpAst(p, sb, indent + 1);
                break;
            case SamplerStateParameter sp:
                Line($"SamplerParam({sp.Name.Name})");
                DumpAst(sp.Value, sb, indent + 1);
                break;
            case ShaderMethod m:
                Line($"Method({m.ReturnTypeName}, qual={m.Qualifier}, {m.Name.Name}, stage={m.IsStaged}, abs={m.IsAbstract}, ovr={m.IsOverride}, static={m.IsStatic}, clone={m.IsClone}, retSem={m.ReturnSemantic?.Name}, attrs={m.Attributes?.Count ?? 0}, params={m.Parameters.Count})");
                foreach (var p in m.Parameters)
                {
                    Line($"  Param({p.Modifiers}, {p.TypeName}, {p.Name.Name}, sem={p.Semantic?.Name}, hasDef={p.DefaultValue is not null})");
                    if (p.DefaultValue is not null) DumpAst(p.DefaultValue, sb, indent + 2);
                }
                if (m.Body is not null) DumpAst(m.Body, sb, indent + 1);
                break;
            case ShaderMember mem:
                Line($"Member({mem.TypeName}, {mem.Name.Name}, stage={mem.IsStaged}, compose={mem.IsCompose}, stream={mem.StreamKind}, interp={mem.Interpolation}, stor={mem.StorageClass}, tmod={mem.TypeModifier}, sem={mem.Semantic?.Name}, reg={mem.IgnoredRegister?.TextSpan.ToString()}, attrs={mem.Attributes?.Count ?? 0})");
                if (mem.Value is not null) DumpAst(mem.Value, sb, indent + 1);
                break;
            case ShaderEffect ef:
                Line($"Effect({ef.Name}, partial={ef.IsPartial}, shaderKw={ef.ShaderKeyword is not null})");
                if (ef.Block is not null) DumpAst(ef.Block, sb, indent + 1);
                break;
            case EffectParameters ep:
                Line($"Params({ep.Name}, count={ep.Parameters.Count})");
                foreach (var p in ep.Parameters)
                {
                    Line($"  EffectParam({p.Type}, {p.Identifier.Name})");
                    if (p.DefaultValue is not null) DumpAst(p.DefaultValue, sb, indent + 2);
                }
                break;
            case UsingParams up:
                Line("UsingParams");
                DumpAst(up.ParamsName, sb, indent + 1);
                break;
            case Mixin mx:
                Line($"Mixin({mx.Kind}, var={mx.Target?.Name})");
                DumpAst(mx.Value, sb, indent + 1);
                break;
            case EffectDiscardStatement:
                Line("EffectDiscard");
                break;
            case BlockStatement blk:
                Line($"Block({blk.Statements.Count})");
                foreach (var s in blk.Statements) DumpAst(s, sb, indent + 1);
                break;
            case EmptyStatement:
                Line("Empty;");
                break;
            case Break:
                Line("Break");
                break;
            case Continue:
                Line("Continue");
                break;
            case Discard:
                Line("Discard");
                break;
            case Return ret:
                Line($"Return(hasVal={ret.Value is not null})");
                if (ret.Value is not null) DumpAst(ret.Value, sb, indent + 1);
                break;
            case LocalStructDeclaration lsd:
                Line($"LocalStruct(hoisted={lsd.IsHoisted}, {lsd.Struct.TypeName.Name})");
                break;
            case ExpressionStatement es:
                Line("ExprStmt");
                DumpAst(es.Expression, sb, indent + 1);
                break;
            case Declare dec:
                Line($"Declare({dec.TypeName}, vars={dec.Variables.Count})");
                foreach (var v in dec.Variables)
                {
                    Line($"  Var({v.Variable.Name}, const={v.IsConst}, op={v.Operator}, arr={v.ArraySizes?.Count ?? 0})");
                    if (v.Value is not null) DumpAst(v.Value, sb, indent + 2);
                }
                break;
            case ConditionalFlow cf:
                Line($"ConditionalFlow(attrs={cf.Attributes?.Attributes.Count ?? 0}, elseifs={cf.ElseIfs.Count}, hasElse={cf.Else is not null})");
                DumpAst(cf.If.Condition, sb, indent + 1);
                DumpAst(cf.If.Body, sb, indent + 1);
                foreach (var ei in cf.ElseIfs)
                {
                    Line("  ElseIf");
                    DumpAst(ei.Condition, sb, indent + 2);
                    DumpAst(ei.Body, sb, indent + 2);
                }
                if (cf.Else is not null)
                {
                    Line("  Else");
                    DumpAst(cf.Else.Body, sb, indent + 2);
                }
                break;
            case SwitchStatement sw:
                Line($"Switch(sections={sw.Sections.Count})");
                DumpAst(sw.Selector, sb, indent + 1);
                foreach (var sec in sw.Sections)
                {
                    Line($"  Section(labels={sec.Labels.Count}, stmts={sec.Statements.Count})");
                    foreach (var l in sec.Labels)
                    {
                        if (l is CaseLabel cl)
                        {
                            Line("    Case");
                            DumpAst(cl.Value, sb, indent + 3);
                        }
                        else Line("    Default");
                    }
                    foreach (var s in sec.Statements) DumpAst(s, sb, indent + 2);
                }
                break;
            case While w:
                Line($"While(attr={w.Attribute is not null})");
                DumpAst(w.Condition, sb, indent + 1);
                DumpAst(w.Body, sb, indent + 1);
                break;
            case DoWhile dw:
                Line($"DoWhile(attr={dw.Attribute is not null})");
                DumpAst(dw.Body, sb, indent + 1);
                DumpAst(dw.Condition, sb, indent + 1);
                break;
            case ForEach fe:
                Line($"ForEach({fe.TypeName} {fe.Variable.Name})");
                DumpAst(fe.Collection, sb, indent + 1);
                DumpAst(fe.Body, sb, indent + 1);
                break;
            case For fl:
                Line($"For(attr={fl.Attribute is not null}, hasCond={fl.Condition is not null}, updates={fl.Update.Count})");
                DumpAst(fl.Initializer, sb, indent + 1);
                if (fl.Condition is not null) DumpAst(fl.Condition, sb, indent + 1);
                foreach (var u in fl.Update) DumpAst(u, sb, indent + 1);
                DumpAst(fl.Body, sb, indent + 1);
                break;
            case AssignExpression ae:
                Line($"Assign({ae.Operator})");
                DumpAst(ae.Target, sb, indent + 1);
                DumpAst(ae.Value, sb, indent + 1);
                break;
            case TernaryExpression te:
                Line("Ternary");
                DumpAst(te.Condition, sb, indent + 1);
                DumpAst(te.Left, sb, indent + 1);
                DumpAst(te.Right, sb, indent + 1);
                break;
            case BinaryExpression be:
                Line($"Binary({be.Op})");
                DumpAst(be.Left, sb, indent + 1);
                DumpAst(be.Right, sb, indent + 1);
                break;
            case CastExpression ce:
                Line($"Cast({ce.TypeName})");
                DumpAst(ce.Expression, sb, indent + 1);
                break;
            case PrefixExpression pe:
                Line($"Prefix({pe.Operator})");
                DumpAst(pe.Expression, sb, indent + 1);
                break;
            case AccessorChainExpression ace:
                Line($"Chain({ace.Accessors.Count})");
                DumpAst(ace.Source, sb, indent + 1);
                foreach (var a in ace.Accessors) DumpAst(a, sb, indent + 1);
                break;
            case IndexerExpression ie:
                Line("Index");
                DumpAst(ie.Index, sb, indent + 1);
                break;
            case PostfixIncrement pi:
                Line($"PostInc({pi.Operator})");
                break;
            case MethodCall mc:
                Line($"Call({mc.Name.Name}, args={mc.Arguments.Values.Count})");
                foreach (var a in mc.Arguments.Values) DumpAst(a, sb, indent + 1);
                break;
            case ParenthesisExpression paren:
                Line("Paren");
                DumpAst(paren.Expression, sb, indent + 1);
                break;
            case CommaExpression ce:
                Line($"Comma({ce.Expressions.Count})");
                foreach (var e in ce.Expressions) DumpAst(e, sb, indent + 1);
                break;
            case ArrayLiteral al:
                Line($"ArrayLit({al.Values.Count})");
                foreach (var v in al.Values) DumpAst(v, sb, indent + 1);
                break;
            case MatrixLiteral ml:
                Line($"MatrixLit({ml.TypeName.Name}, {ml.Rows}x{ml.Cols}, vals={ml.Values.Count})");
                foreach (var v in ml.Values) DumpAst(v, sb, indent + 1);
                break;
            case VectorLiteral vl:
                Line($"VectorLit({vl.TypeName.Name}, vals={vl.Values.Count})");
                foreach (var v in vl.Values) DumpAst(v, sb, indent + 1);
                break;
            case ExpressionLiteral el:
                Line($"ExprLit({el.TypeName.Name})");
                DumpAst(el.Value, sb, indent + 1);
                break;
            case GenericIdentifier gi:
                Line($"GenericIdent({gi.Name}, args={gi.Generics?.Values.Count ?? 0})");
                if (gi.Generics is not null)
                    foreach (var g in gi.Generics.Values) DumpAst(g, sb, indent + 1);
                break;
            case TypeName tn:
                Line($"TypeName({tn.Name}, gen={tn.Generics.Count}, arr={tn.ArraySize?.Count ?? 0})");
                break;
            case Identifier id:
                Line($"Ident({id.Name})");
                break;
            case HexLiteral hl:
                Line($"Hex({hl.ULongValue}, {hl.Suffix})");
                break;
            case IntegerLiteral il:
                Line($"Int({il.Value}, {il.Suffix}, unsuffixed={il.Unsuffixed})");
                break;
            case FloatLiteral fl:
                Line($"Float({fl.Value:R}, {fl.Suffix}, unsuffixed={fl.Unsuffixed})");
                break;
            case BoolLiteral bl:
                Line($"Bool({bl.Value})");
                break;
            case StringLiteral sl:
                Line($"String({sl.Value})");
                break;
            case EmptyExpression:
                Line("EmptyExpr");
                break;
            default:
                Line($"{node.GetType().Name}({node})");
                break;
        }
    }
}
