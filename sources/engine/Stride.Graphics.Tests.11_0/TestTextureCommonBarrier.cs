// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics.Regression;
using System.Numerics;

namespace Stride.Graphics.Tests;

/// <summary>
/// Covers a render target written, moved to <see cref="BarrierLayout.Common"/>, then sampled by a draw that
/// makes no transition of its own, in the same command list or in a later one, or sampled by a command list
/// recorded before the move but submitted after it.
/// </summary>
/// <remarks>
/// Run with STRIDE_VULKAN_SYNC_VALIDATION=1 to have Vulkan report a missing dependency between the write and
/// the sampling, or a descriptor layout that is not the one the texture is in.
/// </remarks>
public class TestTextureCommonBarrier : GraphicTestGameBase
{
    private const int TextureSize = 4;

    private static readonly Color4 FillColor = new(0.25f, 0.5f, 0.75f, 1f);

    [SkippableFact]
    public void TextureInCommonLayoutCanBeSampled()
    {
        PerformTest(game =>
        {
            using var source = NewTexture(game, TextureFlags.RenderTarget | TextureFlags.ShaderResource);
            using var target = NewTexture(game, TextureFlags.RenderTarget);
            var commandList = game.GraphicsContext.CommandList;

            commandList.SetRenderTargetAndViewport(null, source);
            commandList.Clear(source, FillColor);

            commandList.ResourceBarrierTransition(source, BarrierLayout.Common);

            commandList.SetRenderTargetAndViewport(null, target);
            game.GraphicsContext.DrawTexture(source, game.GraphicsDevice.SamplerStates.PointClamp);

            AssertFilled(target, commandList);
        });
    }

    [SkippableFact]
    public void TextureLeftInCommonByASubmittedCommandListCanBeSampled()
    {
        PerformTest(game =>
        {
            using var source = NewTexture(game, TextureFlags.RenderTarget | TextureFlags.ShaderResource);
            using var target = NewTexture(game, TextureFlags.RenderTarget);
            var commandList = game.GraphicsContext.CommandList;

            commandList.SetRenderTargetAndViewport(null, source);
            commandList.Clear(source, FillColor);
            commandList.ResourceBarrierTransition(source, BarrierLayout.Common);

            commandList.Flush();
            commandList.Reset();

            commandList.SetRenderTargetAndViewport(null, target);
            game.GraphicsContext.DrawTexture(source, game.GraphicsDevice.SamplerStates.PointClamp);

            AssertFilled(target, commandList);
        });
    }

    [SkippableFact]
    public void TextureLeftInCommonCanBeSampledOnAnotherCommandList()
    {
        SkipTestForGraphicPlatform(GraphicsPlatform.Direct3D11, "Direct3D 11 has one command list.");

        PerformTest(game =>
        {
            using var source = NewTexture(game, TextureFlags.RenderTarget | TextureFlags.ShaderResource);
            using var target = NewTexture(game, TextureFlags.RenderTarget);
            var graphicsDevice = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            commandList.SetRenderTargetAndViewport(null, source);
            commandList.Clear(source, FillColor);
            commandList.ResourceBarrierTransition(source, BarrierLayout.Common);
            commandList.Flush();
            commandList.Reset();

            using (var secondCommandList = CommandList.New(graphicsDevice))
            {
                var secondContext = new GraphicsContext(graphicsDevice, game.GraphicsContext.Allocator, secondCommandList);
                secondCommandList.SetRenderTargetAndViewport(null, target);
                secondContext.DrawTexture(source, graphicsDevice.SamplerStates.PointClamp);
                graphicsDevice.ExecuteCommandList(secondCommandList.Close());
            }

            AssertFilled(target, commandList);
        });
    }

    [SkippableFact]
    public void CommandListRecordedBeforeTheMoveToCommonSamplesTheTexture()
    {
        SkipTestForGraphicPlatform(GraphicsPlatform.Direct3D11, "Direct3D 11 has one command list.");

        PerformTest(game =>
        {
            using var source = NewTexture(game, TextureFlags.RenderTarget | TextureFlags.ShaderResource);
            using var target = NewTexture(game, TextureFlags.RenderTarget);
            var graphicsDevice = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            commandList.SetRenderTargetAndViewport(null, source);
            commandList.Clear(source, FillColor);
            commandList.ResourceBarrierTransition(source, BarrierLayout.ShaderResource);
            commandList.Flush();
            commandList.Reset();

            // B is recorded before A but submitted after it
            using (var commandListB = CommandList.New(graphicsDevice))
            using (var commandListA = CommandList.New(graphicsDevice))
            {
                var contextB = new GraphicsContext(graphicsDevice, game.GraphicsContext.Allocator, commandListB);
                commandListB.SetRenderTargetAndViewport(null, target);
                contextB.DrawTexture(source, graphicsDevice.SamplerStates.PointClamp);
                var compiledB = commandListB.Close();

                commandListA.ResourceBarrierTransition(source, BarrierLayout.Common);
                var compiledA = commandListA.Close();

                graphicsDevice.ExecuteCommandList(compiledA);
                graphicsDevice.ExecuteCommandList(compiledB);
            }

            AssertFilled(target, commandList);
        });
    }

    private static Texture NewTexture(GameTestBase game, TextureFlags flags)
    {
        return Texture.New2D(game.GraphicsDevice, TextureSize, TextureSize, PixelFormat.R32G32B32A32_Float, flags);
    }

    private static void AssertFilled(Texture target, CommandList commandList)
    {
        foreach (var pixel in target.ReadBack<Vector4>(commandList).Wait())
        {
            Assert.Equal(new Vector4(FillColor.R, FillColor.G, FillColor.B, FillColor.A), pixel);
        }
    }
}
