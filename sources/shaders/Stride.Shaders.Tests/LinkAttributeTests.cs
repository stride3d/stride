// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// The string of a [Link] is the parameter key of the member, unless it names a generic parameter of the shader.
/// </summary>
public class LinkAttributeTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-link-attribute");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    // VL.Fuse links each input to its own name
    [InlineData("""[Link("Value")] stage float Value;""", "Value")]
    [InlineData("""cbuffer PerDraw { [Link("Value")] stage float Value; }""", "Value")]
    [InlineData("""[Link("Other")] stage float Value; stage float Other;""", "Other")]
    [InlineData("""[Link("Other")] stage float Value; float Other() { return 1.0; }""", "Other")]
    [InlineData("""[Link("My.Key")] stage float Value;""", "My.Key")]
    public void LinkStringIsTheKey(string members, string expectedKey)
    {
        var (ok, log, keys) = Mix("LinkString", members);
        Assert.True(ok, log);
        Assert.Equal(expectedKey, keys["Value"]);
    }

    [Theory]
    [InlineData("""[Link(TKey)] stage float Value;""")]
    // The old notation, a generic parameter in quotes
    [InlineData("""[Link("TKey")] stage float Value;""")]
    public void LinkToGenericParameterIsItsValue(string members)
    {
        var (ok, log, keys) = Mix("LinkGeneric<LinkType TKey>", members, "My.Key");
        Assert.True(ok, log);
        Assert.Equal("My.Key", keys["Value"]);
    }

    [Theory]
    [InlineData("""[Link(Other)] stage float Value; stage float Other;""", "Other")]
    [InlineData("""[Link(Unknown)] stage float Value;""", "Unknown")]
    public void LinkWithoutQuotesToAnythingElseIsAnError(string members, string name)
    {
        var (ok, log, _) = Mix("LinkIdentifier", members);
        Assert.False(ok);
        Assert.Contains($"SDSL0317: [Link({name})]: {name} is not a generic parameter of this shader. To use the key {name}, write it in quotes: [Link(\"{name}\")].", log);
    }

    // Compiles the members in a pixel shader that reads Value, and gives the parameter key of each constant buffer member
    private (bool Ok, string Log, Dictionary<string, string> Keys) Mix(string declaration, string members, string? genericValue = null)
    {
        var name = declaration.Split('<')[0];
        File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), $$"""
            shader {{declaration}}
            {
                stream float4 ColorTarget : SV_Target0;

                {{members}}

                void PSMain()
                {
                    streams.ColorTarget = float4(Value, 0.0, 0.0, 1.0);
                }
            };
            """);

        var log = new LoggerResult();
        var loader = new ShaderLoader(sourceDir.FullName) { Log = log };
        var source = genericValue is null ? new ShaderClassSource(name) : new ShaderClassSource(name, genericValue);
        bool ok;
        Dictionary<string, string> keys = [];
        try
        {
            ok = new ShaderMixer(loader).MergeSDSL(source, new ShaderMixer.Options(true), log, out _, out var reflection, out _, out _);
            if (ok)
                keys = reflection!.ConstantBuffers.SelectMany(b => b.Members).ToDictionary(m => m.RawName, m => m.KeyInfo.KeyName);
        }
        catch (InvalidOperationException)
        {
            ok = false;
        }
        return (ok && !log.HasErrors, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)), keys);
    }
}
