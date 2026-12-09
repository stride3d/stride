// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.IO;
using System.Linq;
using Xunit;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Shaders.Compiler;

namespace Stride.Engine.Tests
{
    /// <summary>
    /// Tests of <see cref="EffectSystem"/>: the requests of one permutation give one <see cref="Effect"/>, so the draws that use it
    /// share one pipeline state, and the shader files of the effects are watched for hot reload.
    /// </summary>
    public class EffectSystemTests : GameTestBase
    {
        [Fact]
        public void OnePermutationGivesOneEffect()
        {
            PerformTest(game =>
            {
                // A shader class, as two DynamicEffectInstance("BackgroundShader") load it: the early cache of the effect
                // system keeps only .sdfx effects, so each request goes to the compiler cache, the second after the first compiled
                var first = game.EffectSystem.LoadEffect("BackgroundShader", new CompilerParameters()).WaitForResult();
                var second = game.EffectSystem.LoadEffect("BackgroundShader", new CompilerParameters()).WaitForResult();

                Assert.Same(first.Bytecode, second.Bytecode);
                Assert.Same(first, second);
            });
        }

#if STRIDE_PLATFORM_DESKTOP
        [Fact]
        public void TheShaderFilesOfAnEffectAreWatched()
        {
            PerformTest(game =>
            {
                game.EffectSystem.LoadEffect("BackgroundShader", new CompilerParameters()).WaitForResult();
                game.EffectSystem.WaitForShaderFilesTracking();

                // The source of a dev build is in the source tree, which the watcher may watch from a parent folder
                var watched = game.EffectSystem.GetWatchedDirectories();
                Assert.Contains(watched, directory => Directory.EnumerateFiles(directory, "BackgroundShader.sdsl", SearchOption.AllDirectories).Any());
            });
        }
#endif
    }
}
