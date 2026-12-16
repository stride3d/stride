// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using Stride.Core.Diagnostics;
using Stride.Core.Storage;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// The shaders that Game Studio's shader templates create compile, once the template's names are filled in.
/// </summary>
public class ShaderTemplateTests
{
    [Fact]
    public void EveryShaderTemplateCompiles()
    {
        var templates = Directory.GetFiles("assets/Templates", "*.sdsl");
        Assert.NotEmpty(templates);
        foreach (var template in templates)
        {
            var name = "My" + Path.GetFileNameWithoutExtension(template);
            var code = File.ReadAllText(template).Replace("##Namespace##", "MyGame.Effects").Replace("##Shadername##", name);

            var log = new LoggerResult();
            var loader = new ShaderLoader("./assets/Stride/SDSL") { Log = log };
            var compiled = loader.LoadExternalBuffer(name, $"{name}.sdsl", code, ObjectId.FromBytes(Encoding.UTF8.GetBytes(code)), [], out _, out _, out _);
            Assert.True(compiled && !log.HasErrors, $"{template}: {string.Join(Environment.NewLine, log.Messages.Select(m => m.Text))}");
        }
    }
}
