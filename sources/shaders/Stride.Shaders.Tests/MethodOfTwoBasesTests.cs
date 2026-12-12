// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A method is identified by the shader that declares it: two unrelated bases that declare <c>void Compute()</c> give a
/// shader two methods. Where a shader sees both, an override or a call names one with its base (<c>FirstBase.Compute</c>);
/// an unqualified one is an error.
/// </summary>
/// <remarks>
/// Each method body writes a buffer of its own, and the compiler removes the buffers no code writes: the buffers left in
/// the reflection tell which bodies the calls reach.
/// </remarks>
public class MethodOfTwoBasesTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-shader-method-of-two-bases");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string FirstBase = """
        shader FirstBase
        {
            RWBuffer<float> OutFirst;
            void Compute() { OutFirst[0] = 1.0; }
            void Run() { Compute(); }
        }
        """;

    private const string SecondBase = """
        shader SecondBase
        {
            RWBuffer<float> OutSecond;
            void Compute() { OutSecond[0] = 2.0; }
        }
        """;

    // Calls each base's Compute() through a composition typed as that base; both compositions are TwoBases
    private const string CallBothSlots = "ViaFirst.Compute(); ViaSecond.Compute();";

    [Fact]
    public void TwoBasesWithoutOverrideKeepTheirOwnMethods()
    {
        var result = MixThroughCompositions("shader TwoBases : FirstBase, SecondBase { }", CallBothSlots);

        result.AssertLive("ViaFirst", "OutFirst");
        result.AssertLive("ViaSecond", "OutSecond");
    }

    [Theory]
    [InlineData("FirstBase, SecondBase")]
    [InlineData("SecondBase, FirstBase")]
    public void UnqualifiedOverrideOfAMethodTwoBasesDeclareIsAnError(string bases)
    {
        var result = MixThroughCompositions($$"""
            shader TwoBases : {{bases}}
            {
                RWBuffer<float> OutTwo;
                override void Compute() { OutTwo[0] = 3.0; }
            }
            """, CallBothSlots);

        result.AssertErrorNames("FirstBase.Compute", "SecondBase.Compute");
    }

    [Fact]
    public void QualifiedOverrideReplacesTheMethodOfThatBaseOnly()
    {
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwo;
                override void FirstBase.Compute() { OutTwo[0] = 3.0; }
            }
            """, CallBothSlots);

        result.AssertLive("ViaFirst", "OutTwo");
        result.AssertNotLive("ViaFirst", "OutFirst");
        result.AssertLive("ViaSecond", "OutSecond");
        result.AssertNotLive("ViaSecond", "OutTwo");
    }

    [Fact]
    public void TwoQualifiedOverridesReplaceOneMethodEach()
    {
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwoFirst;
                RWBuffer<float> OutTwoSecond;
                override void FirstBase.Compute() { OutTwoFirst[0] = 3.0; }
                override void SecondBase.Compute() { OutTwoSecond[0] = 4.0; }
            }
            """, CallBothSlots);

        result.AssertLive("ViaFirst", "OutTwoFirst");
        result.AssertNotLive("ViaFirst", "OutTwoSecond");
        result.AssertNotLive("ViaFirst", "OutFirst");
        result.AssertLive("ViaSecond", "OutTwoSecond");
        result.AssertNotLive("ViaSecond", "OutTwoFirst");
        result.AssertNotLive("ViaSecond", "OutSecond");
    }

    [Fact]
    public void SecondOverrideThatCallsTheFirstRunsOneBodyThroughBothBases()
    {
        // What one unqualified override did in Stride 4.3
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwo;
                override void FirstBase.Compute() { OutTwo[0] = 3.0; }
                override void SecondBase.Compute() { FirstBase.Compute(); }
            }
            """, CallBothSlots);

        result.AssertLive("ViaFirst", "OutTwo");
        result.AssertLive("ViaSecond", "OutTwo");
        result.AssertNotLive("ViaFirst", "OutFirst");
        result.AssertNotLive("ViaSecond", "OutSecond");
    }

    [Fact]
    public void BaseCallInAQualifiedOverrideRunsTheMethodOfThatBase()
    {
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwo;
                override void FirstBase.Compute() { base.Compute(); OutTwo[0] = 3.0; }
            }
            """, "ViaFirst.Compute();");

        result.AssertLive("ViaFirst", "OutTwo");
        result.AssertLive("ViaFirst", "OutFirst");
        result.AssertNotLive("ViaFirst", "OutSecond");
    }

    [Fact]
    public void UnqualifiedCallInTheBaseThatDeclaresItReachesItsOwnMethod()
    {
        // FirstBase.Run() calls Compute(): FirstBase sees one Compute() only, so it is FirstBase's (here overridden)
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwo;
                override void FirstBase.Compute() { OutTwo[0] = 3.0; }
            }
            """, "ViaFirst.Run();");

        result.AssertLive("ViaFirst", "OutTwo");
        result.AssertNotLive("ViaFirst", "OutSecond");
    }

    [Theory]
    [InlineData("Compute();")]
    [InlineData("this.Compute();")]
    public void UnqualifiedCallOfAMethodTwoBasesDeclareIsAnError(string call)
    {
        var result = MixThroughCompositions($$"""
            shader TwoBases : FirstBase, SecondBase
            {
                void Both() { {{call}} }
            }
            """, CallBothSlots);

        result.AssertErrorNames("FirstBase.Compute", "SecondBase.Compute");
    }

    [Fact]
    public void QualifiedCallGoesThroughTheMethodOfThatBase()
    {
        // The call is virtual: a shader mixed later that overrides FirstBase.Compute() replaces what FirstBase.Compute() runs
        Write("LaterOverride", """
            shader LaterOverride : FirstBase
            {
                RWBuffer<float> OutLater;
                override void Compute() { OutLater[0] = 5.0; }
            }
            """);
        Write("TwoBases", """
            shader TwoBases : FirstBase, SecondBase
            {
                [numthreads(1, 1, 1)]
                void CSMain() { FirstBase.Compute(); SecondBase.Compute(); }
            }
            """);

        var result = Mix(new ShaderMixinSource { Mixins = { new ShaderClassSource("TwoBases"), new ShaderClassSource("LaterOverride") } });

        result.AssertLive(null, "OutLater");
        result.AssertNotLive(null, "OutFirst");
        // LaterOverride overrides FirstBase.Compute() only, though the effect also mixes SecondBase.Compute()
        result.AssertLive(null, "OutSecond");
    }

    [Fact]
    public void OverrideInAShaderMixedNextToAnUnrelatedBaseReplacesOnlyItsOwnBase()
    {
        // No shader inherits both FirstBase and SecondBase: the effect mixes them into one composition
        Write("FirstOverride", """
            shader FirstOverride : FirstBase
            {
                RWBuffer<float> OutFirstOverride;
                override void Compute() { OutFirstOverride[0] = 5.0; }
            }
            """);
        WriteBases();
        Write("Host", Host("compose SecondBase ViaSecond;", "ViaSecond.Compute();"));

        var result = Mix(new ShaderMixinSource
        {
            Mixins = { new ShaderClassSource("Host") },
            Compositions = { ["ViaSecond"] = new ShaderMixinSource { Mixins = { new ShaderClassSource("FirstOverride"), new ShaderClassSource("SecondBase") } } },
        }, writeBases: false);

        result.AssertLive("ViaSecond", "OutSecond");
        result.AssertNotLive("ViaSecond", "OutFirstOverride");
    }

    [Fact]
    public void ShaderBelowTwoBasesInheritsTheAmbiguity()
    {
        Write("TwoBases", "shader TwoBases : FirstBase, SecondBase { }");
        var result = MixThroughCompositions("""
            shader BelowTwoBases : TwoBases
            {
                RWBuffer<float> OutBelow;
                override void Compute() { OutBelow[0] = 6.0; }
            }
            """, CallBothSlots, composed: "BelowTwoBases");

        result.AssertErrorNames("FirstBase.Compute", "SecondBase.Compute");
    }

    [Fact]
    public void ShaderBelowTwoBasesOverridesWithAQualifiedName()
    {
        Write("TwoBases", "shader TwoBases : FirstBase, SecondBase { }");
        var result = MixThroughCompositions("""
            shader BelowTwoBases : TwoBases
            {
                RWBuffer<float> OutBelow;
                override void SecondBase.Compute() { OutBelow[0] = 6.0; }
            }
            """, CallBothSlots, composed: "BelowTwoBases");

        result.AssertLive("ViaFirst", "OutFirst");
        result.AssertLive("ViaSecond", "OutBelow");
        result.AssertNotLive("ViaSecond", "OutSecond");
    }

    [Fact]
    public void BaseThatOverridesTheOtherGivesOneMethod()
    {
        // FirstOverride's Compute() overrides FirstBase's: there is one method, and an unqualified override replaces it
        Write("FirstOverride", """
            shader FirstOverride : FirstBase
            {
                RWBuffer<float> OutFirstOverride;
                override void Compute() { OutFirstOverride[0] = 5.0; }
            }
            """);
        WriteBases();
        Write("TwoBases", """
            shader TwoBases : FirstBase, FirstOverride
            {
                RWBuffer<float> OutTwo;
                override void Compute() { OutTwo[0] = 3.0; }
            }
            """);
        Write("Host", Host("compose FirstBase ViaFirst;", "ViaFirst.Compute();"));

        var result = Mix(new ShaderMixinSource
        {
            Mixins = { new ShaderClassSource("Host") },
            Compositions = { ["ViaFirst"] = new ShaderClassSource("TwoBases") },
        }, writeBases: false);

        result.AssertLive("ViaFirst", "OutTwo");
        result.AssertNotLive("ViaFirst", "OutFirst");
        result.AssertNotLive("ViaFirst", "OutFirstOverride");
    }

    [Fact]
    public void QualifierThatIsAlsoAMemberNameIsAnError()
    {
        // FirstBase.Compute() could be the base's method or a call through the composition named FirstBase
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                compose SecondBase FirstBase;
                void Both() { FirstBase.Compute(); }
            }
            """, CallBothSlots);

        result.AssertErrorNames("FirstBase");
    }

    [Theory]
    [InlineData("override void Compute() { }",
        "SDSL0196: TwoBases.Compute() overrides a method that several shaders declare: FirstBase.Compute, SecondBase.Compute. Name the one it overrides: 'override void FirstBase.Compute()'.")]
    [InlineData("void Both() { Compute(); }",
        "SDSL0197: Compute() is declared by several shaders that TwoBases inherits: FirstBase.Compute, SecondBase.Compute. Name the one to call: FirstBase.Compute().")]
    [InlineData("void Both() { base.Compute(); }",
        "SDSL0197: Compute() is declared by several shaders that TwoBases inherits: FirstBase.Compute, SecondBase.Compute. base.Compute() calls the method of a base only in its override: write it in 'override void FirstBase.Compute()'.")]
    [InlineData("compose SecondBase FirstBase; void Both() { FirstBase.Compute(); }",
        "SDSL0198: FirstBase.Compute: FirstBase is both a member of TwoBases and a shader that TwoBases inherits, which has a method Compute too. Rename the member.")]
    public void ErrorGivesItsCodeAndWhatToWrite(string members, string expected)
    {
        var result = MixThroughCompositions($$"""
            shader TwoBases : FirstBase, SecondBase
            {
                {{members}}
            }
            """, CallBothSlots);

        result.AssertErrorNames(expected);
    }

    [Theory]
    [InlineData("FirstBase", "ViaFirst", "OutTwoFirst", "ViaSecond", "OutTwoSecond")]
    [InlineData("SecondBase", "ViaSecond", "OutTwoSecond", "ViaFirst", "OutTwoFirst")]
    public void BaseCallBelowTwoQualifiedOverridesReachesTheOverrideOfItsBase(string baseName, string via, string reached, string otherVia, string other)
    {
        // TwoBases has two methods named Compute() with one signature: the base call must reach the one of the base it names
        Write("TwoBases", """
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwoFirst;
                RWBuffer<float> OutTwoSecond;
                override void FirstBase.Compute() { OutTwoFirst[0] = 3.0; }
                override void SecondBase.Compute() { OutTwoSecond[0] = 4.0; }
            }
            """);
        var result = MixThroughCompositions($$"""
            shader BelowTwoBases : TwoBases
            {
                RWBuffer<float> OutBelow;
                override void {{baseName}}.Compute() { base.Compute(); OutBelow[0] = 6.0; }
            }
            """, CallBothSlots, composed: "BelowTwoBases");

        result.AssertLive(via, "OutBelow");
        result.AssertLive(via, reached);
        result.AssertNotLive(via, other);
        result.AssertLive(otherVia, other);
        result.AssertNotLive(otherVia, "OutBelow");
    }

    [Fact]
    public void CompositionThatDoesNotMixTheShaderOfItsVariableIsAnError()
    {
        // SecondBase has a Compute() too, but it is not the method of FirstBase
        WriteBases();
        Write("Host", Host("compose FirstBase ViaFirst;", "ViaFirst.Compute();"));

        var result = Mix(new ShaderMixinSource
        {
            Mixins = { new ShaderClassSource("Host") },
            Compositions = { ["ViaFirst"] = new ShaderClassSource("SecondBase") },
        }, writeBases: false);

        result.AssertErrorNames("ViaFirst", "doesn't mix FirstBase", "SecondBase");
    }

    [Fact]
    public void QualifiedOverrideOfAMethodOneBaseDeclares()
    {
        // The base name is allowed where only one base declares the method
        var result = MixThroughCompositions("""
            shader TwoBases : FirstBase, SecondBase
            {
                RWBuffer<float> OutTwo;
                override void FirstBase.Run() { OutTwo[0] = 3.0; }
            }
            """, "ViaFirst.Run();");

        result.AssertLive("ViaFirst", "OutTwo");
        result.AssertNotLive("ViaFirst", "OutFirst");
    }

    [Theory]
    [InlineData("void FirstBase.Other() { }", "is declared as FirstBase.Other, but it is not marked 'override'")]
    [InlineData("override void Missing.Compute() { }", "is declared as Missing.Compute, but TwoBases doesn't inherit a shader named Missing")]
    [InlineData("override void SecondBase.Run() { }", "is declared as SecondBase.Run, but SecondBase has no method void Run()")]
    public void BaseNameThatNamesNoMethodToOverrideIsAnError(string method, string expected)
    {
        var result = MixThroughCompositions($$"""
            shader TwoBases : FirstBase, SecondBase
            {
                {{method}}
            }
            """, CallBothSlots);

        result.AssertErrorNames("SDSL0199", expected);
    }

    // Each instance writes a buffer of its own: GenericBase_1_OutGeneric, GenericBase_2_OutGeneric
    private const string GenericBase = """
        shader GenericBase<int TIndex>
        {
            RWBuffer<float> OutGeneric;
            void Compute() { OutGeneric[0] = 1.0; }
        }
        """;

    // Two instances of one generic shader are two bases: their methods are two methods
    private const string TwoInstances = """
        shader TwoInstances : GenericBase<1>, GenericBase<2>
        {
            RWBuffer<float> OutTwo;
            {{members}}
            [numthreads(1, 1, 1)]
            void CSMain() { GenericBase<1>.Compute(); GenericBase<2>.Compute(); }
        }
        """;

    // The same with generic parameters
    private const string TwoParameters = """
        shader TwoParameters<int TFirst, int TSecond> : GenericBase<TFirst>, GenericBase<TSecond>
        {
            RWBuffer<float> OutTwo;
            {{members}}
            [numthreads(1, 1, 1)]
            void CSMain() { GenericBase<TFirst>.Compute(); GenericBase<TSecond>.Compute(); }
        }
        """;

    [Theory]
    [InlineData(TwoInstances, "override void GenericBase<1>.Compute() { OutTwo[0] = 3.0; }")]
    [InlineData(TwoParameters, "override void GenericBase<TFirst>.Compute() { OutTwo[0] = 3.0; }")]
    public void QualifiedOverrideReplacesTheMethodOfThatInstanceOnly(string shader, string member)
    {
        var result = MixGeneric(shader, member);

        result.AssertLive(null, "OutTwo");
        result.AssertNotLive(null, "GenericBase_1_OutGeneric");
        result.AssertLive(null, "GenericBase_2_OutGeneric");
    }

    [Theory]
    [InlineData(TwoInstances, "override void GenericBase<2>.Compute() { base.Compute(); OutTwo[0] = 3.0; }")]
    [InlineData(TwoParameters, "override void GenericBase<TSecond>.Compute() { base.Compute(); OutTwo[0] = 3.0; }")]
    public void BaseCallInAQualifiedOverrideRunsTheMethodOfThatInstance(string shader, string member)
    {
        var result = MixGeneric(shader, member);

        result.AssertLive(null, "OutTwo");
        result.AssertLive(null, "GenericBase_1_OutGeneric");
        result.AssertLive(null, "GenericBase_2_OutGeneric");
    }

    [Theory]
    [InlineData(TwoInstances, "override void Compute() { }",
        "SDSL0196: TwoInstances.Compute() overrides a method that several shaders declare: GenericBase<1>.Compute, GenericBase<2>.Compute. Name the one it overrides: 'override void GenericBase<1>.Compute()'.")]
    [InlineData(TwoInstances, "override void GenericBase.Compute() { }",
        "SDSL0196: TwoInstances.Compute() overrides a method that several shaders declare: GenericBase<1>.Compute, GenericBase<2>.Compute. Name the one it overrides: 'override void GenericBase<1>.Compute()'.")]
    [InlineData(TwoParameters, "override void Compute() { }",
        "SDSL0196: TwoParameters.Compute() overrides a method that several shaders declare: GenericBase<TFirst>.Compute, GenericBase<TSecond>.Compute. Name the one it overrides: 'override void GenericBase<TFirst>.Compute()'.")]
    [InlineData(TwoInstances, "void Both() { Compute(); }",
        "SDSL0197: Compute() is declared by several shaders that TwoInstances inherits: GenericBase<1>.Compute, GenericBase<2>.Compute. Name the one to call: GenericBase<1>.Compute().")]
    [InlineData(TwoParameters, "void Both() { Compute(); }",
        "SDSL0197: Compute() is declared by several shaders that TwoParameters inherits: GenericBase<TFirst>.Compute, GenericBase<TSecond>.Compute. Name the one to call: GenericBase<TFirst>.Compute().")]
    [InlineData(TwoInstances, "override void GenericBase<3>.Compute() { }",
        "SDSL0199: TwoInstances.Compute() is declared as GenericBase<3>.Compute, but TwoInstances inherits GenericBase<1>, GenericBase<2>, not GenericBase<3>.")]
    public void ErrorNamesTheInstancesOfAGenericShader(string shader, string member, string expected)
    {
        var result = MixGeneric(shader, member);

        result.AssertErrorNames(expected);
    }

    [Fact]
    public void TwoOverridesOfOneInstanceAreAnError()
    {
        // TFirst and TSecond are both 1: GenericBase<TFirst> and GenericBase<TSecond> are the same shader, with one Compute()
        var result = MixGeneric(TwoParameters, """
            override void GenericBase<TFirst>.Compute() { OutTwo[0] = 3.0; }
            override void GenericBase<TSecond>.Compute() { OutTwo[0] = 4.0; }
            """, first: 1, second: 1);

        result.AssertErrorNames("TwoParameters<1,1> overrides GenericBase<1>.Compute() twice");
    }

    private MixResult MixGeneric(string shader, string members, int first = 1, int second = 2)
    {
        Write("GenericBase", GenericBase);
        var name = shader == TwoInstances ? "TwoInstances" : "TwoParameters";
        Write(name, shader.Replace("{{members}}", members));
        return Mix(name == "TwoInstances" ? new ShaderClassSource(name) : new ShaderClassSource(name, first, second));
    }

    private static string Host(string compositions, string body) => $$"""
        shader Host
        {
            {{compositions}}

            [numthreads(1, 1, 1)]
            void CSMain() { {{body}} }
        }
        """;

    /// <summary>
    /// Mixes a host whose <c>ViaFirst</c> (a <c>FirstBase</c>) and <c>ViaSecond</c> (a <c>SecondBase</c>) compositions are both <paramref name="composed"/>.
    /// </summary>
    private MixResult MixThroughCompositions(string shader, string hostBody, string composed = "TwoBases")
    {
        Write(composed, shader);
        Write("Host", Host("compose FirstBase ViaFirst; compose SecondBase ViaSecond;", hostBody));

        return Mix(new ShaderMixinSource
        {
            Mixins = { new ShaderClassSource("Host") },
            Compositions =
            {
                ["ViaFirst"] = new ShaderClassSource(composed),
                ["ViaSecond"] = new ShaderClassSource(composed),
            },
        });
    }

    private MixResult Mix(ShaderSource source, bool writeBases = true)
    {
        if (writeBases)
            WriteBases();

        var log = new LoggerResult();
        var ok = new ShaderMixer(new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL"))
            .MergeSDSL(source, new ShaderMixer.Options(true), log, out _, out var reflection, out _, out _);

        var resources = ok ? reflection!.ResourceBindings.Select(binding => binding.RawName).ToList() : [];
        return new MixResult(ok, log.Messages.Where(m => m.Type >= LogMessageType.Error).Select(m => m.Text).ToList(), resources);
    }

    private void WriteBases()
    {
        Write("FirstBase", FirstBase);
        Write("SecondBase", SecondBase);
    }

    private void Write(string name, string code)
        => File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);

    private record MixResult(bool Ok, List<string> Errors, List<string> Resources)
    {
        private string Report => $"errors:{Environment.NewLine}{string.Join(Environment.NewLine, Errors)}{Environment.NewLine}resources: {string.Join(", ", Resources)}";

        /// <summary>
        /// Checks that the buffer <paramref name="variable"/> of <paramref name="composition"/> (or of the root mixin when null) is written.
        /// </summary>
        public void AssertLive(string? composition, string variable)
        {
            Assert.True(Ok, Report);
            Assert.True(IsLive(composition, variable), $"{composition}.{variable} should be written{Environment.NewLine}{Report}");
        }

        public void AssertNotLive(string? composition, string variable)
        {
            Assert.True(Ok, Report);
            Assert.False(IsLive(composition, variable), $"{composition}.{variable} should not be written{Environment.NewLine}{Report}");
        }

        /// <summary>
        /// Checks that the mix failed with an error that names each of <paramref name="names"/>.
        /// </summary>
        public void AssertErrorNames(params string[] names)
        {
            Assert.False(Ok, Report);
            Assert.Contains(Errors, error => names.All(error.Contains));
        }

        // Resources of a composition are named <composition>_<shader>_<variable>
        private bool IsLive(string? composition, string variable)
            => Resources.Any(name => (name == variable || name.EndsWith("_" + variable, StringComparison.Ordinal))
                && (composition is null ? !name.Contains("Via", StringComparison.Ordinal) : name.StartsWith(composition + "_", StringComparison.Ordinal)));
    }
}
