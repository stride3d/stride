// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A <see cref="ShaderClassString"/> gives a class as code in the tree of an effect. The class belongs to that effect: two
/// effects can give different code under one name, and the shader sources never get it.
/// </summary>
public class ShaderClassStringTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-class-string");

    public ShaderClassStringTests()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "ClassStringPainter.sdsl"), """
            shader ClassStringPainter
            {
                float4 Paint() { return float4(0, 0, 0, 1); }
            };
            """);
        File.WriteAllText(Path.Combine(sourceDir.FullName, "ClassStringHost.sdsl"), """
            shader ClassStringHost
            {
                stream float4 ColorTarget : SV_Target0;
                compose ClassStringPainter Painter;
                void PSMain() { streams.ColorTarget = Painter.Paint(); }
            };
            """);
        // A class of the shader sources with the name the tests also give as code
        File.WriteAllText(Path.Combine(sourceDir.FullName, "ClassStringFill.sdsl"), Fill("FromFile"));
    }

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private static string Fill(string member, string generics = "") => $$"""
        shader ClassStringFill{{generics}}
        {
            stream float4 ColorTarget : SV_Target0;
            float4 {{member}};
            void PSMain() { streams.ColorTarget = {{member}}; }
        };
        """;

    private static string Painter(string member) => $$"""
        shader ClassStringRed : ClassStringPainter
        {
            float4 {{member}};
            override float4 Paint() { return {{member}}; }
        };
        """;

    [Fact]
    public void AClassGivenOnlyAsCodeIsAMixin()
    {
        var loader = new ShaderLoader(sourceDir.FullName);

        var result = Compile(loader, new ShaderClassString("ClassStringOnlyCode", Fill("Alpha").Replace("ClassStringFill", "ClassStringOnlyCode")));

        Assert.Equal(["Alpha"], result.Members);
        Assert.False(loader.Exists("ClassStringOnlyCode"));
    }

    [Fact]
    public void AClassGivenOnlyAsCodeIsAComposition()
    {
        var loader = new ShaderLoader(sourceDir.FullName);
        var mixin = new ShaderMixinSource { Mixins = { new ShaderClassSource("ClassStringHost") } };
        mixin.Compositions["Painter"] = new ShaderClassString("ClassStringRed", Painter("Red"));

        var result = Compile(loader, mixin);

        Assert.Equal(["Red"], result.Members);
        // The code of the class is in the effect: only the classes of the shader sources are sources to watch
        Assert.Equal(["ClassStringHost", "ClassStringPainter"], result.HashSources);
    }

    [Fact]
    public void TwoEffectsKeepTheirOwnCodeUnderOneName()
    {
        var loader = new ShaderLoader(sourceDir.FullName);

        foreach (var member in new[] { "Alpha", "Beta", "Alpha" })
            Assert.Equal([member], Compile(loader, new ShaderClassString("ClassStringFill", Fill(member))).Members);

        // The class of the shader sources with that name is not changed
        Assert.Equal(["FromFile"], Compile(loader, new ShaderClassSource("ClassStringFill")).Members);
        Assert.Equal(["Beta"], Compile(loader, new ShaderClassString("ClassStringFill", Fill("Beta"))).Members);
    }

    [Fact]
    public void TwoEffectsKeepTheirOwnGenericCodeUnderOneName()
    {
        var loader = new ShaderLoader(sourceDir.FullName);

        foreach (var member in new[] { "Alpha", "Beta", "Alpha" })
            Assert.Equal([member], Compile(loader, new ShaderClassString("ClassStringFill", Fill(member, "<float Scale>"), "2.0")).Members);
    }

    [Fact]
    public void TwoEffectsCompiledAtTheSameTimeKeepTheirOwnCode()
    {
        var loader = new ShaderLoader(sourceDir.FullName);
        var members = Enumerable.Range(0, 16).Select(i => i % 2 == 0 ? "Alpha" : "Beta").ToArray();

        var results = new string[members.Length][];
        Parallel.For(0, members.Length, i =>
        {
            var mixin = new ShaderMixinSource { Mixins = { new ShaderClassSource("ClassStringHost") } };
            mixin.Compositions["Painter"] = new ShaderClassString("ClassStringRed", Painter(members[i]));
            results[i] = Compile(loader, mixin).Members;
        });

        for (int i = 0; i < members.Length; i++)
            Assert.Equal([members[i]], results[i]);
    }

    [Fact]
    public void TwoCodesUnderOneNameInOneEffectIsAnError()
    {
        var loader = new ShaderLoader(sourceDir.FullName);
        var mixin = new ShaderMixinSource { Mixins = { new ShaderClassSource("ClassStringHost") } };
        mixin.Mixins.Add(new ShaderClassString("ClassStringRed", Painter("Red")));
        mixin.Compositions["Painter"] = new ShaderClassString("ClassStringRed", Painter("Blue"));

        var log = new LoggerResult();
        Assert.False(new ShaderMixer(loader).MergeSDSL(mixin, new ShaderMixer.Options(true), log, out _, out _, out _, out _));
        Assert.Contains(log.Messages, m => m.Type == LogMessageType.Error && m.Text.StartsWith("SDSL0168: ", StringComparison.Ordinal) && m.Text.Contains("ClassStringRed"));
    }

    [Fact]
    public void TheCodeIsPartOfTheIdentity()
    {
        Assert.Equal(new ShaderClassString("A", "code"), new ShaderClassString("A", "code"));
        Assert.Equal(new ShaderClassString("A", "code").GetHashCode(), new ShaderClassString("A", "code").GetHashCode());
        Assert.NotEqual(new ShaderClassString("A", "code"), new ShaderClassString("A", "other code"));
    }

    private static (string[] Members, string[] HashSources) Compile(ShaderLoader loader, ShaderSource source)
    {
        var log = new LoggerResult();
        Assert.True(new ShaderMixer(loader).MergeSDSL(source, new ShaderMixer.Options(true), log, out _, out var reflection, out var hashSources, out _), log.ToText());
        Assert.False(log.HasErrors, log.ToText());
        var members = reflection!.ConstantBuffers.SelectMany(b => b.Members).Select(m => m.RawName).Order(StringComparer.Ordinal).ToArray();
        return (members, hashSources!.Keys.Order(StringComparer.Ordinal).ToArray());
    }
}
