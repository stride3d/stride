// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.UI.Controls;
using Stride.UI.Panels;

namespace Stride.UI.Tests.Regression;

/// <summary>
/// Checks that a full-screen UI page renders on a multisampled <see cref="ForwardRenderer"/> without GPU validation errors.
/// </summary>
public class FullScreenMultisampleTest : UITestGameBase
{
    private MultisampleCount transparentSampleCount;

    public FullScreenMultisampleTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        // Below a Level_11_0 shader profile, Direct3D cannot read a multisampled depth buffer and the renderer falls back to 1 sample.
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
        forwardRenderer.MSAALevel = MultisampleCount.X4;

        var grid = new Grid();
        grid.Children.Add(new Border { BackgroundColor = Color.DarkRed, Width = 400, Height = 200 });
        UIComponent.Page = new UIPage { RootElement = grid };
    }

    protected override void RegisterTests()
    {
        base.RegisterTests();

        FrameGameSystem.Draw(5, () =>
        {
            var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
            transparentSampleCount = forwardRenderer.TransparentRenderStage.Output.MultisampleCount;
        });
    }

    [Fact]
    public void FullScreenUIDrawsOnMultisampledRenderer()
    {
        var game = new FullScreenMultisampleTest();
        RunGameTest(game);

        Assert.Equal(MultisampleCount.X4, game.transparentSampleCount);
    }
}
