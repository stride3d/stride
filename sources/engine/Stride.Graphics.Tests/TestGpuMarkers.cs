// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Rendering;

namespace Stride.Graphics.Tests;

/// <summary>
///   A normal device writes GPU markers when <see cref="DeviceCreationFlags.GpuMarkers"/> asks for them.
/// </summary>
public class TestGpuMarkers : GraphicTestGameBase
{
    private static readonly ProfilingKey ScopeKey = new("TestGpuMarkers.Scope");

    public TestGpuMarkers()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.GpuMarkers;
    }

    [SkippableFact]
    public void ScopesOpenAndCloseWithoutDebugMode()
    {
        PerformTest(game =>
        {
            Assert.False(game.GraphicsDevice.IsDebugMode);
            Skip.If(GraphicsDevice.Platform == GraphicsPlatform.Vulkan && !game.GraphicsDevice.IsProfilingSupported, "VK_EXT_debug_utils is not available.");
            Assert.True(game.GraphicsDevice.IsProfilingSupported);

            var commandList = game.GraphicsContext.CommandList;
            commandList.BeginProfile(Color.Red, "Outer");
            using (new QueryManager(commandList, game.GraphicsContext.Allocator).BeginProfile(Color.Green, ScopeKey))
            {
                commandList.Clear(game.GraphicsDevice.Presenter.BackBuffer, Color4.Black);
            }
            commandList.EndProfile();
        });
    }
}
