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
        var custom = SDSLParser.Parse(BlogPostShader);
        var parlot = ParlotSDSLParser.Parse(BlogPostShader);
        var generated = ParlotGeneratedSDSLParser.Parse(BlogPostShader);

        Assert.Empty(custom.Errors);
        Assert.Empty(parlot.Errors);
        Assert.Empty(generated.Errors);
        Assert.NotNull(custom.AST);
        Assert.NotNull(parlot.AST);
        Assert.NotNull(generated.AST);

        AssertAstEquivalent(custom.AST!, parlot.AST!, "BlogPostShader (Fluent)");
        AssertAstEquivalent(custom.AST!, generated.AST!, "BlogPostShader (SourceGenerated)");
    }

    [Fact]
    public void GrammarAnalyzerHasZeroFindings()
    {
        var sdslFindings = ParlotSDSLParser.AnalyzeGrammar(isEffectFile: false);
        var sdfxFindings = ParlotSDSLParser.AnalyzeGrammar(isEffectFile: true);

        Assert.True(sdslFindings.Count == 0, "SDSL grammar findings:\n" + string.Join("\n", sdslFindings));
        Assert.True(sdfxFindings.Count == 0, "SDFX grammar findings:\n" + string.Join("\n", sdfxFindings));
    }

    [Theory]
    [MemberData(nameof(ParsingTests1.GetShaderFilePaths), MemberType = typeof(ParsingTests1))]
    public void ParseFileMatchesCustomParser(string path)
    {
        var text = MonoGamePreProcessor.OpenAndRun(path, []);
        var isEffectFile = path.EndsWith(".sdfx", StringComparison.OrdinalIgnoreCase);

        var custom = SDSLParser.Parse(text, isEffectFile);
        var parlot = ParlotSDSLParser.Parse(text, isEffectFile);
        var generated = ParlotGeneratedSDSLParser.Parse(text, isEffectFile);

        Assert.True(custom.Errors.Count == 0, $"Custom parser failed on {path}:\n" + string.Join("\n", custom.Errors));
        Assert.True(parlot.Errors.Count == 0, $"Parlot fluent parser failed on {path}:\n" + string.Join("\n", parlot.Errors));
        Assert.True(generated.Errors.Count == 0, $"Parlot source-generated parser failed on {path}:\n" + string.Join("\n", generated.Errors));
        Assert.NotNull(custom.AST);
        Assert.NotNull(parlot.AST);
        Assert.NotNull(generated.AST);

        AssertAstEquivalent(custom.AST!, parlot.AST!, path + " (Fluent)");
        AssertAstEquivalent(custom.AST!, generated.AST!, path + " (SourceGenerated)");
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
        Assert.True(ParlotSDSLParser.TryParseExpression(text, out var parsed), text);
        Assert.Equal(expected, parsed!.ToString());
        Assert.IsType(expectedType, parsed);

        Assert.True(ParlotGeneratedSDSLParser.TryParseExpression(text, out var genParsed), text);
        Assert.Equal(expected, genParsed!.ToString());
        Assert.IsType(expectedType, genParsed);
    }

    [Theory]
    [MemberData(nameof(NumberLiteralParsingTests.ValidFloatLiterals), MemberType = typeof(NumberLiteralParsingTests))]
    public void ValidFloatLiteralParses(string text, double expected)
    {
        Assert.True(ParlotSDSLParser.TryParseNumber(text, out var lit, out var consumedAll), text);
        Assert.True(consumedAll, text);
        var floatLit = Assert.IsType<FloatLiteral>(lit);
        Assert.Equal(expected, floatLit.Value, precision: 10);

        Assert.True(ParlotGeneratedSDSLParser.TryParseNumber(text, out var genLit), text);
        var genFloatLit = Assert.IsType<FloatLiteral>(genLit);
        Assert.Equal(expected, genFloatLit.Value, precision: 10);
    }

    [Theory]
    [MemberData(nameof(NumberLiteralParsingTests.IncompleteOrInvalidFloatLiterals), MemberType = typeof(NumberLiteralParsingTests))]
    public void InvalidOrIncompleteFloatLiteralNotFullyConsumed(string text)
    {
        var matched = ParlotSDSLParser.TryParseNumber(text, out _, out var consumedAll);
        Assert.False(matched && consumedAll, text);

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
        var result = ParlotSDSLParser.Parse(text);
        Assert.True(result.Errors.Count > 0, "Expected a parse error for '" + statement + "'");

        var genResult = ParlotGeneratedSDSLParser.Parse(text);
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
        var custom = SDSLParser.Parse(text);
        var parlot = ParlotSDSLParser.Parse(text);
        var generated = ParlotGeneratedSDSLParser.Parse(text);
        Assert.Empty(parlot.Errors);
        Assert.Empty(generated.Errors);
        AssertAstEquivalent(custom.AST!, parlot.AST!, statement + " (Fluent)");
        AssertAstEquivalent(custom.AST!, generated.AST!, statement + " (SourceGenerated)");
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
