// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Threading.Tasks;

using Xunit;

using Stride.Core;
using Stride.Core.Mathematics;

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

    private Texture source;
    private Texture target;

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(SampledTextureInCommonLayoutHoldsItsContent);
        FrameGameSystem.Draw(SampledTextureInCommonLayoutAfterSubmitHoldsItsContent);

        // Direct3D 11 has a single command list
        if (GraphicsDevice.Platform != GraphicsPlatform.Direct3D11)
        {
            FrameGameSystem.Draw(SampledTextureInCommonLayoutOnAnotherCommandListHoldsItsContent);
            FrameGameSystem.Draw(SampledTextureRecordedBeforeTheMoveToCommonHoldsItsContent);
        }
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        source = Texture.New2D(GraphicsDevice, TextureSize, TextureSize, PixelFormat.R32G32B32A32_Float, TextureFlags.RenderTarget | TextureFlags.ShaderResource).DisposeBy(this);
        target = Texture.New2D(GraphicsDevice, TextureSize, TextureSize, PixelFormat.R32G32B32A32_Float, TextureFlags.RenderTarget).DisposeBy(this);
    }

    private void SampledTextureInCommonLayoutHoldsItsContent()
    {
        var commandList = GraphicsContext.CommandList;
        var color = new Color4(0.25f, 0.5f, 0.75f, 1f);

        commandList.SetRenderTargetAndViewport(null, source);
        commandList.Clear(source, color);

        commandList.ResourceBarrierTransition(source, BarrierLayout.Common);

        commandList.SetRenderTargetAndViewport(null, target);
        GraphicsContext.DrawTexture(source, GraphicsDevice.SamplerStates.PointClamp);

        foreach (var pixel in target.GetData<Vector4>(commandList))
        {
            Assert.Equal(new Vector4(color.R, color.G, color.B, color.A), pixel);
        }
    }

    private void SampledTextureInCommonLayoutAfterSubmitHoldsItsContent()
    {
        var commandList = GraphicsContext.CommandList;
        var color = new Color4(0.25f, 0.5f, 0.75f, 1f);

        commandList.SetRenderTargetAndViewport(null, source);
        commandList.Clear(source, color);
        commandList.ResourceBarrierTransition(source, BarrierLayout.Common);

        commandList.Flush();
        commandList.Reset();

        commandList.SetRenderTargetAndViewport(null, target);
        GraphicsContext.DrawTexture(source, GraphicsDevice.SamplerStates.PointClamp);

        foreach (var pixel in target.GetData<Vector4>(commandList))
        {
            Assert.Equal(new Vector4(color.R, color.G, color.B, color.A), pixel);
        }
    }

    private void SampledTextureInCommonLayoutOnAnotherCommandListHoldsItsContent()
    {
        var commandList = GraphicsContext.CommandList;
        var color = new Color4(0.25f, 0.5f, 0.75f, 1f);

        commandList.SetRenderTargetAndViewport(null, source);
        commandList.Clear(source, color);
        commandList.ResourceBarrierTransition(source, BarrierLayout.Common);
        commandList.Flush();
        commandList.Reset();

        using (var secondCommandList = CommandList.New(GraphicsDevice))
        {
            var secondContext = new GraphicsContext(GraphicsDevice, GraphicsContext.Allocator, secondCommandList);
            secondCommandList.SetRenderTargetAndViewport(null, target);
            secondContext.DrawTexture(source, GraphicsDevice.SamplerStates.PointClamp);
            GraphicsDevice.ExecuteCommandList(secondCommandList.Close());
        }

        foreach (var pixel in target.GetData<Vector4>(commandList))
        {
            Assert.Equal(new Vector4(color.R, color.G, color.B, color.A), pixel);
        }
    }

    private void SampledTextureRecordedBeforeTheMoveToCommonHoldsItsContent()
    {
        var commandList = GraphicsContext.CommandList;
        var color = new Color4(0.25f, 0.5f, 0.75f, 1f);

        commandList.SetRenderTargetAndViewport(null, source);
        commandList.Clear(source, color);
        commandList.ResourceBarrierTransition(source, BarrierLayout.ShaderResource);
        commandList.Flush();
        commandList.Reset();

        // B is recorded before A but submitted after it
        using (var commandListB = CommandList.New(GraphicsDevice))
        using (var commandListA = CommandList.New(GraphicsDevice))
        {
            var contextB = new GraphicsContext(GraphicsDevice, GraphicsContext.Allocator, commandListB);
            commandListB.SetRenderTargetAndViewport(null, target);
            contextB.DrawTexture(source, GraphicsDevice.SamplerStates.PointClamp);
            var compiledB = commandListB.Close();

            commandListA.ResourceBarrierTransition(source, BarrierLayout.Common);
            var compiledA = commandListA.Close();

            GraphicsDevice.ExecuteCommandList(compiledA);
            GraphicsDevice.ExecuteCommandList(compiledB);
        }

        foreach (var pixel in target.GetData<Vector4>(commandList))
        {
            Assert.Equal(new Vector4(color.R, color.G, color.B, color.A), pixel);
        }
    }

    [SkippableFact]
    public void TextureInCommonLayoutCanBeSampled()
    {
        RunGameTest(new TestTextureCommonBarrier());
    }
}
