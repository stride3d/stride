// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using Xunit;

namespace Stride.TextureConverter.Tests
{
    /// <summary>Loads and saves textures through the DirectXTex wrapper in a folder whose name isn't ASCII.</summary>
    public sealed class NonAsciiPathTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"stride-{Guid.NewGuid():N}");
        private readonly string folder;
        private readonly TextureTool tool = new();

        public NonAsciiPathTests()
        {
            folder = Path.Combine(root, "Документы Café à ü");
            Directory.CreateDirectory(folder);
        }

        public void Dispose()
        {
            tool.Dispose();
            Directory.Delete(root, recursive: true);
        }

        [Fact]
        public void LoadsAndSavesDds()
        {
            // A copy in the folder, so that the load goes through the DirectXTex wrapper with that path
            var input = Path.Combine(folder, "input.dds");
            File.Copy(Module.PathToInputImages + "TransparentRGBA.dds", input);
            using var source = tool.Load(input, false);

            var output = Path.Combine(folder, "output.dds");
            tool.Save(source, output);

            using var image = tool.Load(output, false);
            Assert.Equal(source.Width, image.Width);
            Assert.Equal(source.Height, image.Height);
        }
    }
}
