// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;

using Vortice.Vulkan;

namespace Stride.Graphics;

/// <summary>
///   A Vulkan queue and the timeline semaphore its submissions signal.
/// </summary>
/// <remarks>
///   The submissions signal the values of <see cref="Fence"/> in order, so a completed value means that the queue has
///   run everything submitted before its signal.
/// </remarks>
internal sealed unsafe class CommandQueue : IDisposable
{
    private readonly GraphicsDevice device;

    /// <summary>
    ///   The native queue.
    /// </summary>
    public readonly VkQueue NativeQueue;

    /// <summary>
    ///   The index of the queue family of <see cref="NativeQueue"/>, which its command pools are created for.
    /// </summary>
    public readonly uint FamilyIndex;

    /// <summary>
    ///   Serializes the submissions, so that they signal <see cref="Fence"/> in the order the queue runs them.
    /// </summary>
    public readonly object Lock = new();

    /// <summary>
    ///   Gets the timeline semaphore the submissions signal.
    /// </summary>
    public GraphicsDevice.FenceHelper Fence { get; }

    /// <summary>
    ///   Gets a queue the device was created with, and creates its timeline semaphore.
    /// </summary>
    public CommandQueue(GraphicsDevice device, uint familyIndex, uint queueIndex)
    {
        this.device = device;
        FamilyIndex = familyIndex;
        device.NativeDeviceApi.vkGetDeviceQueue(familyIndex, queueIndex, out NativeQueue);
        Fence = new GraphicsDevice.FenceHelper(device);
    }

    /// <summary>
    ///   Submits command buffers in one batch that signals the next value of <see cref="Fence"/>.
    /// </summary>
    /// <param name="commandBuffers">The command buffers, run in this order. With none, the batch only signals.</param>
    /// <param name="count">The number of command buffers.</param>
    /// <param name="waits">
    ///   Sync points of other queues that the batch waits for on the GPU before it runs. A sync point of this queue is
    ///   skipped: the queue runs its batches in order.
    /// </param>
    /// <returns>The sync point of the batch.</returns>
    public GpuSyncPoint Submit(VkCommandBufferSubmitInfo* commandBuffers, uint count, ReadOnlySpan<GpuSyncPoint> waits = default)
    {
        var waitInfos = stackalloc VkSemaphoreSubmitInfo[waits.Length];
        uint waitCount = 0;
        foreach (var wait in waits)
        {
            if (wait.Fence is { } waitFence && waitFence != Fence)
                waitInfos[waitCount++] = GraphicsDevice.SemaphoreSubmit(waitFence.Semaphore, wait.Value);
        }

        lock (Lock)
        {
            var fenceValue = Fence.NextFenceValue;
            var signalInfo = GraphicsDevice.SemaphoreSubmit(Fence.Semaphore, fenceValue);
            var submitInfo = new VkSubmitInfo2
            {
                sType = VkStructureType.SubmitInfo2,
                waitSemaphoreInfoCount = waitCount,
                pWaitSemaphoreInfos = waitInfos,
                commandBufferInfoCount = count,
                pCommandBufferInfos = commandBuffers,
                signalSemaphoreInfoCount = 1,
                pSignalSemaphoreInfos = &signalInfo,
            };

            device.CheckResult(device.NativeDeviceApi.vkQueueSubmit2(NativeQueue, 1, &submitInfo, VkFence.Null));
            return Fence.MarkSignaled(fenceValue);
        }
    }

    /// <summary>
    ///   Signals the next value of <see cref="Fence"/> after everything submitted so far.
    /// </summary>
    /// <returns>The sync point of the signal.</returns>
    public GpuSyncPoint Signal() => Submit(commandBuffers: null, count: 0);

    /// <summary>
    ///   Submits a batch that doesn't signal <see cref="Fence"/>, such as one that only waits on or signals a binary semaphore.
    /// </summary>
    /// <param name="submitInfo">The batch.</param>
    /// <param name="fence">A fence the batch signals, or <see cref="VkFence.Null"/>.</param>
    public void Submit(in VkSubmitInfo2 submitInfo, VkFence fence)
    {
        lock (Lock)
        {
            fixed (VkSubmitInfo2* pSubmitInfo = &submitInfo)
                device.CheckResult(device.NativeDeviceApi.vkQueueSubmit2(NativeQueue, 1, pSubmitInfo, fence));
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Fence.Dispose();
    }
}

#endif
