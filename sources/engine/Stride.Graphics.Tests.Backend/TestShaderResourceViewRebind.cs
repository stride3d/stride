// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Shaders;

#if STRIDE_GRAPHICS_API_DIRECT3D11
using Silk.NET.Direct3D11;
#endif

namespace Stride.Graphics.Tests;

/// <summary>
/// On Direct3D 11, the Command List skips setting the Shader Resource View already set in a slot. Direct3D 11 unbinds
/// by itself the views of a texture bound as output, so once the output is unbound, setting the same view binds it again.
/// </summary>
public unsafe class TestShaderResourceViewRebind : BackendTestGameBase
{
    public TestShaderResourceViewRebind()
    {
        // The test binds as output a texture that is bound for reading, which the debug layer reports as a warning
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    public enum Output { RenderTarget, ComputeUnorderedAccess, PixelUnorderedAccess }

    [SkippableTheory]
    [InlineData(Output.RenderTarget)]
    [InlineData(Output.ComputeUnorderedAccess)]
    [InlineData(Output.PixelUnorderedAccess)]
    public void ViewUnboundByAnOutputIsSetAgain(Output output)
    {
        PerformTest(game =>
        {
            Skip.IfNot(GraphicsDevice.Platform == GraphicsPlatform.Direct3D11, "Skipping a Shader Resource View already set is Direct3D 11 only.");

#if STRIDE_GRAPHICS_API_DIRECT3D11
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            using var texture = Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm,
                TextureFlags.ShaderResource | TextureFlags.RenderTarget | TextureFlags.UnorderedAccess);
            using var otherRenderTarget = Texture.New2D(device, 4, 4, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);
            var view = (nint) texture.NativeShaderResourceView.Handle;
            var stage = output == Output.ComputeUnorderedAccess ? ShaderStage.Compute : ShaderStage.Pixel;

            commandList.SetShaderResourceView(stage, 0, texture);
            Assert.Equal(view, GetBoundShaderResourceView(commandList, stage));

            // Bind the texture as output: Direct3D 11 unbinds its view
            switch (output)
            {
                case Output.RenderTarget:
                    commandList.SetRenderTarget(null, texture);
                    break;
                case Output.ComputeUnorderedAccess:
                    commandList.SetUnorderedAccessView(ShaderStage.Compute, 0, texture, -1);
                    break;
                case Output.PixelUnorderedAccess:
                    commandList.SetUnorderedAccessView(ShaderStage.Pixel, commandList.RenderTargetCount, texture, -1);
                    break;
            }
            Assert.Equal(0, GetBoundShaderResourceView(commandList, stage));

            // Unbind the output, then set the same view again
            if (output == Output.RenderTarget)
                commandList.SetRenderTarget(null, otherRenderTarget);
            else
                commandList.ResourceBarrierTransition(texture, BarrierLayout.ShaderResource);

            commandList.SetShaderResourceView(stage, 0, texture);
            Assert.Equal(view, GetBoundShaderResourceView(commandList, stage));
#endif
        });
    }

#if STRIDE_GRAPHICS_API_DIRECT3D11
    private static nint GetBoundShaderResourceView(CommandList commandList, ShaderStage stage)
    {
        ID3D11ShaderResourceView* view = null;
        var context = commandList.NativeDeviceContext;
        if (stage == ShaderStage.Compute)
            context.CSGetShaderResources(StartSlot: 0, NumViews: 1, &view);
        else
            context.PSGetShaderResources(StartSlot: 0, NumViews: 1, &view);

        // The Get methods add a reference
        if (view is not null)
            view->Release();
        return (nint) view;
    }
#endif
}
