// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Rendering;

namespace Stride.Graphics.Tests;

/// <summary>
///   A normal device writes GPU markers only when <see cref="DeviceCreationFlags.GpuMarkers"/> or <c>STRIDE_GRAPHICS_MARKERS=1</c> asks for them.
/// </summary>
public class TestGpuMarkers : GraphicTestGameBase
{
    private const string MarkersVariable = "STRIDE_GRAPHICS_MARKERS";

    private static readonly ProfilingKey ScopeKey = new("TestGpuMarkers.Scope");

    public TestGpuMarkers()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.GpuMarkers;
    }

    [Fact]
    public void NormalDeviceWritesNoMarkers()
    {
        using var device = GraphicsDevice.New();

        Assert.False(device.IsDebugMode);
        Assert.False(device.IsProfilingSupported);
    }

    [SkippableFact]
    public void FlagTurnsMarkersOnWithoutDebugMode()
    {
        using var device = GraphicsDevice.New(DeviceCreationFlags.GpuMarkers);

        Assert.False(device.IsDebugMode);
        SkipWithoutDebugUtils(device);
        Assert.True(device.IsProfilingSupported);
    }

    [SkippableFact]
    public void VariableTurnsMarkersOnWithoutDebugMode()
    {
        var previous = Environment.GetEnvironmentVariable(MarkersVariable);
        Environment.SetEnvironmentVariable(MarkersVariable, "1");
        try
        {
            using var device = GraphicsDevice.New();

            Assert.False(device.IsDebugMode);
            SkipWithoutDebugUtils(device);
            Assert.True(device.IsProfilingSupported);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MarkersVariable, previous);
        }
    }

    [SkippableFact]
    public void ScopesOpenAndCloseWithoutDebugMode()
    {
        PerformTest(game =>
        {
            Assert.False(game.GraphicsDevice.IsDebugMode);
            SkipWithoutDebugUtils(game.GraphicsDevice);

            var commandList = game.GraphicsContext.CommandList;
            commandList.BeginProfile(Color.Red, "Outer");
            using (new QueryManager(commandList, game.GraphicsContext.Allocator).BeginProfile(Color.Green, ScopeKey))
            {
                commandList.Clear(game.GraphicsDevice.Presenter.BackBuffer, Color4.Black);
            }
            commandList.EndProfile();
        });
    }

    private static void SkipWithoutDebugUtils(GraphicsDevice device)
    {
        Skip.If(GraphicsDevice.Platform == GraphicsPlatform.Vulkan && !device.IsProfilingSupported, "VK_EXT_debug_utils is not available.");
    }
}
