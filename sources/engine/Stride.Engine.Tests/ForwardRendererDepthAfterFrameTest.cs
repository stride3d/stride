// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics;

namespace Stride.Engine.Tests;

/// <summary>
/// Checks that game code can draw after the compositor with the frame's depth buffer still bound: the
/// <see cref="Rendering.Compositing.ForwardRenderer"/> gives it back writable. The GPU validation of the test game reports it otherwise.
/// </summary>
public class ForwardRendererDepthAfterFrameTest : EngineTestBase
{
    private bool depthWasBound;

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(2, () =>
        {
            depthWasBound = GraphicsContext.CommandList.DepthStencilBuffer == GraphicsDevice.Presenter.DepthStencilBuffer;

            using var spriteBatch = new SpriteBatch(GraphicsDevice);
            spriteBatch.Begin(GraphicsContext, depthStencilState: DepthStencilStates.Default);
            spriteBatch.Draw(GraphicsDevice.GetSharedWhiteTexture(), new RectangleF(0, 0, 8, 8), Color.White);
            spriteBatch.End();
        });
    }

    [Fact]
    public void DrawAfterCompositorWithDepthBound()
    {
        RunGameTest(this);

        Assert.True(depthWasBound);
    }
}
