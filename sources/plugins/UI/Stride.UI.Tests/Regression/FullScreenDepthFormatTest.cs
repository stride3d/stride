// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering.Compositing;
using Stride.Rendering.UI;
using Stride.UI.Controls;
using Stride.UI.Panels;

namespace Stride.UI.Tests.Regression;

/// <summary>
/// Checks that the depth-stencil buffer of a full-screen UI page uses a format that supports the sample count of its render target.
/// </summary>
public class FullScreenDepthFormatTest : UITestGameBase
{
    private MultisampleCount transparentSampleCount;
    private PixelFormat chosenFormat;
    private Exception unsupportedFormatException;

    public FullScreenDepthFormatTest()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_11_0];
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
        // The forward renderer clamps its sample count to its depth format every frame: keep it off D24S8, whose limit the test lowers
        GraphicsDeviceManager.PreferredDepthStencilFormat = PixelFormat.D32_Float_S8X24_UInt;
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

        // Only the UI uses D24S8: lowering its limit makes the UI fall back to D32_S8X24 at X4.
        FrameGameSystem.Draw(3, () => SetMultisampleLimit(PixelFormat.D24_UNorm_S8_UInt, MultisampleCount.X2));

        FrameGameSystem.Draw(6, () =>
        {
            var forwardRenderer = (ForwardRenderer)SceneSystem.GraphicsCompositor.SingleView;
            transparentSampleCount = forwardRenderer.TransparentRenderStage.Output.MultisampleCount;
            chosenFormat = UIRenderFeature.GetDepthStencilFormat(GraphicsDevice, MultisampleCount.X4);

            var previousLimit = SetMultisampleLimit(PixelFormat.D32_Float_S8X24_UInt, MultisampleCount.X2);
            unsupportedFormatException = Record.Exception(() => UIRenderFeature.GetDepthStencilFormat(GraphicsDevice, MultisampleCount.X4));
            SetMultisampleLimit(PixelFormat.D32_Float_S8X24_UInt, previousLimit);
        });
    }

    private MultisampleCount SetMultisampleLimit(PixelFormat format, MultisampleCount limit)
    {
        var map = (GraphicsDeviceFeatures.FeaturesPerFormat[])typeof(GraphicsDeviceFeatures)
            .GetField("mapFeaturesPerFormat", BindingFlags.NonPublic | BindingFlags.Instance)
            .GetValue(GraphicsDevice.Features);

        var features = map[(int)format];
        map[(int)format] = (GraphicsDeviceFeatures.FeaturesPerFormat)Activator.CreateInstance(
            typeof(GraphicsDeviceFeatures.FeaturesPerFormat),
            BindingFlags.NonPublic | BindingFlags.Instance, null,
            [format, limit, features.ComputeShaderFormatSupport, features.FormatSupport], null);
        return features.MultisampleCountMax;
    }

    [Fact]
    public void FullScreenUIUsesADepthFormatThatSupportsTheSampleCount()
    {
        var game = new FullScreenDepthFormatTest();
        RunGameTest(game);

        Assert.Equal(MultisampleCount.X4, game.transparentSampleCount);
        Assert.Equal(PixelFormat.D32_Float_S8X24_UInt, game.chosenFormat);
        var exception = Assert.IsType<InvalidOperationException>(game.unsupportedFormatException);
        Assert.Contains("4 samples", exception.Message);
        Assert.Contains("D24_UNorm_S8_UInt", exception.Message);
        Assert.Contains("D32_Float_S8X24_UInt", exception.Message);
    }
}
