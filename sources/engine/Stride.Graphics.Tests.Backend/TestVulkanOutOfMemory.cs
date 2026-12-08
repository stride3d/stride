// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using Vortice.Vulkan;
using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Vulkan, a call that runs out of device or host memory throws an <see cref="OutOfMemoryException"/>, as
///   <c>E_OUTOFMEMORY</c> does on Direct3D.
/// </summary>
public class TestVulkanOutOfMemory : BackendTestGameBase
{
    [Fact]
    public void OutOfMemoryResultsThrowOutOfMemoryException()
    {
        PerformTest(game =>
        {
            var device = game.GraphicsDevice;

            Assert.Throws<OutOfMemoryException>(() => device.CheckResult(VkResult.ErrorOutOfDeviceMemory));
            Assert.Throws<OutOfMemoryException>(() => device.CheckResult(VkResult.ErrorOutOfHostMemory));
            Assert.Throws<InvalidOperationException>(() => device.CheckResult(VkResult.ErrorInitializationFailed));
        });
    }
}

#endif
