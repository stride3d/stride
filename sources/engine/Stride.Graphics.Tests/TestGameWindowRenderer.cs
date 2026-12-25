// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Games;
using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

public class TestGameWindowRenderer : GameTestBase
{
    /// <summary>
    /// A new color space needs a new presenter, and a window refuses it while anything keeps the old one alive.
    /// </summary>
    [SkippableFact]
    public void ColorSpaceChangesBetweenFrames()
    {
        Skip.If(Platform.Type != PlatformType.Windows, reason: "Only the Direct3D presenters read the output color space");

        PerformTest(game =>
        {
            var context = GameContextFactory.NewGameContext(AppContextType.DesktopSDL, isUserManagingRun: true);
            using var windowRenderer = new GameWindowRenderer(game.Services, context)
            {
                PreferredBackBufferWidth = 640,
                PreferredBackBufferHeight = 480,
            };
            windowRenderer.Initialize();
            ((IContentable)windowRenderer).LoadContent();

            DrawFrame();
            var firstPresenter = windowRenderer.Presenter;

            windowRenderer.PreferredBackBufferFormat = PixelFormat.R16G16B16A16_Float;
            windowRenderer.PreferredOutputColorSpace = ColorSpaceType.Rgb_Full_G10_None_P709;
            DrawFrame();

            Assert.NotSame(firstPresenter, windowRenderer.Presenter);
            Assert.True(firstPresenter.IsDisposed);

            void DrawFrame()
            {
                Assert.True(windowRenderer.BeginDraw());
                game.GraphicsContext.CommandList.Clear(windowRenderer.Presenter.BackBuffer, Color.Blue);
                windowRenderer.EndDraw();
            }
        }, GraphicsProfile.Level_11_0);
    }
}
