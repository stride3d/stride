// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// A member whose type name starts with a modifier (<c>sampleData</c>, <c>constants</c>) has that type, not the modifier.
/// </summary>
public class ModifierPrefixTypeTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-modifier-prefix");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("compose")]
    [InlineData("stream")]
    [InlineData("patchstream")]
    [InlineData("linear")]
    [InlineData("centroid")]
    [InlineData("nointerpolation")]
    [InlineData("noperspective")]
    [InlineData("sample")]
    [InlineData("extern")]
    [InlineData("precise")]
    [InlineData("shared")]
    [InlineData("groupshared")]
    [InlineData("static")]
    [InlineData("uniform")]
    [InlineData("volatile")]
    [InlineData("const")]
    [InlineData("row_major")]
    [InlineData("column_major")]
    public void TypeStartingWithAModifierCompiles(string modifier)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "ModifierPrefixType.sdsl"), $$"""
            shader ModifierPrefixType
            {
                struct {{modifier}}Data
                {
                    float Weight;
                };

                {{modifier}}Data Data;
                stage {{modifier}}Data StagedData;

                float Total() { return Data.Weight + StagedData.Weight; }
            };
            """);
        new ShaderLoader(sourceDir.FullName, "./assets/Stride/SDSL").LoadExternalBuffer("ModifierPrefixType", [], out _, out _, out _);
    }
}
