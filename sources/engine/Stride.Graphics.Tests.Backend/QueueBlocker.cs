// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;

namespace Stride.Graphics.Tests;

/// <summary>
///   Makes a queue wait for a fence that only the test signals: what is submitted to it after runs only once
///   <see cref="Release"/> is called.
/// </summary>
internal sealed unsafe class QueueBlocker : IDisposable
{
    private readonly GraphicsDevice device;
    private readonly CommandQueue queue;
    private readonly GraphicsDevice.FenceHelper fence;

    public QueueBlocker(GraphicsDevice device, CommandQueue queue)
    {
        this.device = device;
        this.queue = queue;
        fence = new GraphicsDevice.FenceHelper(device);
#if STRIDE_GRAPHICS_API_DIRECT3D12
        lock (queue.Lock)
            queue.NativeQueue.Handle->Wait(fence.NativeFence, 1);
#else
        queue.Submit(commandBuffers: null, count: 0, [new GpuSyncPoint(fence, 1)]);
#endif
    }

    /// <summary>
    ///   Lets the queue run what was submitted to it.
    /// </summary>
    public void Release()
    {
        if (fence.GetCompletedValue() >= 1)
            return;
#if STRIDE_GRAPHICS_API_DIRECT3D12
        fence.NativeFence->Signal(1);
#else
        var signal = new Vortice.Vulkan.VkSemaphoreSignalInfo { sType = Vortice.Vulkan.VkStructureType.SemaphoreSignalInfo, semaphore = fence.Semaphore, value = 1 };
        device.CheckResult(device.NativeDeviceApi.vkSignalSemaphore(&signal));
#endif
    }

    public void Dispose()
    {
        Release();
        // The queue is done with the fence once it ran a signal submitted after the wait
        queue.Signal().Wait();
        fence.Dispose();
    }
}

#endif
