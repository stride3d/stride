// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.IO;
using System.Text;
using Xunit;
using Stride.Core.Diagnostics;
using Stride.Core.Yaml;
using Stride.Core.Yaml.Serialization;
using Stride.Rendering.Materials;
using Stride.Shaders.Compiler;

namespace Stride.Assets.Tests;

public class TestParameterKeyDictionaryYaml
{
    [Fact]
    public void UnknownKeyIsSkippedWithItsValue()
    {
        const string yaml = """
            !EffectCompileRequest
            EffectName: Effect
            UsedParameters:
                Material.HasNormalMap: true
                NotLoaded.BaseColor: !ShaderClassSource
                    ClassName: ComputeColorTextureScaledOffsetDynamicSampler
                Material.HasSkinningPosition: true

            """;
        // Registers the keys of Stride.Rendering
        _ = MaterialKeys.HasNormalMap;
        var logger = new LoggerResult();

        var request = (EffectCompileRequest)AssetYamlSerializer.Default.Deserialize(new MemoryStream(Encoding.UTF8.GetBytes(yaml)), null, new SerializerContextSettings(logger));

        Assert.Equal(2, request.UsedParameters.Count);
        Assert.Equal(true, request.UsedParameters[MaterialKeys.HasNormalMap]);
        Assert.Equal(true, request.UsedParameters[MaterialKeys.HasSkinningPosition]);
        Assert.Contains(logger.Messages, x => x.Text.Contains("NotLoaded.BaseColor"));
    }
}
