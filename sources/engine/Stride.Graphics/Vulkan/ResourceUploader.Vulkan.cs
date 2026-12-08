// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

using Vortice.Vulkan;

namespace Stride.Graphics;

internal sealed partial class PendingUpload
{
    /// <summary>
    ///   The barrier the graphics queue records when it takes the upload over: the acquire of the image or the buffer
    ///   from the queue family of the uploads, or the layout transition of an image without data.
    /// </summary>
    public VkImageMemoryBarrier2 ImageBarrier;

    /// <inheritdoc cref="ImageBarrier"/>
    public VkBufferMemoryBarrier2 BufferBarrier;

    /// <summary>
    ///   Whether <see cref="ImageBarrier"/> or <see cref="BufferBarrier"/> is set.
    /// </summary>
    public bool HasImageBarrier, HasBufferBarrier;
}

/// <summary>
///   The batch of uploads that <see cref="ResourceUploader"/> records for one queue.
/// </summary>
/// <remarks>
///   On the graphics queue, a batch ends with the barriers that make its writes visible to the later commands, and the
///   resources need nothing more. On a queue of another family, the batch releases each resource to the graphics queue
///   family, and the first submission of the graphics queue that uses the resource acquires it.
/// </remarks>
internal sealed unsafe class UploadLane : IDisposable
{
    private readonly ResourceUploader uploader;
    private readonly GraphicsDevice device;
    private readonly CommandBufferPool commandBuffers;

    // The batch being recorded (null when the batch is empty), its uploads and the bytes it copies
    private VkCommandBuffer commandBuffer;
    private readonly List<PendingUpload> batch = [];
    private long batchSize;

    // The upload buffers the batch filled, the last one still filled, retired when the batch is submitted
    private readonly List<UploadBuffer> batchBuffers = [];
    private UploadBuffer uploadBuffer;

    /// <summary>
    ///   Gets the queue the batches are submitted on.
    /// </summary>
    public CommandQueue Queue { get; }

    /// <summary>
    ///   Gets a value indicating whether the batches run on the graphics queue.
    /// </summary>
    public bool IsOnGraphicsQueue => Queue == device.GraphicsQueue;

    public UploadLane(ResourceUploader uploader, GraphicsDevice device, CommandQueue queue)
    {
        this.uploader = uploader;
        this.device = device;
        Queue = queue;
        commandBuffers = new CommandBufferPool(device, threadsafe: false, queue.FamilyIndex);
    }

    /// <summary>
    ///   Gets the command buffer of the batch, to record an upload in. Call under <see cref="ResourceUploader.Lock"/>, then
    ///   <see cref="AddImage"/> or <see cref="AddBuffer"/>.
    /// </summary>
    public VkCommandBuffer Record()
    {
        if (commandBuffer != VkCommandBuffer.Null)
            return commandBuffer;

        commandBuffer = commandBuffers.GetObject(Queue.Fence.GetCompletedValue());
        var beginInfo = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        device.CheckResult(device.NativeDeviceApi.vkBeginCommandBuffer(commandBuffer, &beginInfo));
        return commandBuffer;
    }

    /// <summary>
    ///   Allocates memory in an upload buffer of the batch, for an upload recorded in it. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <param name="size">The size of the memory, in bytes.</param>
    /// <param name="alignment">The alignment of the offset, or <c>0</c> for none.</param>
    /// <param name="buffer">When the method returns, the upload buffer of the memory.</param>
    /// <param name="offset">When the method returns, the offset of the memory in <paramref name="buffer"/>.</param>
    /// <returns>The address of the memory, to write the data at.</returns>
    public nint AllocateUploadMemory(int size, int alignment, out UploadBuffer buffer, out int offset)
    {
        var address = device.UploadBuffers.Allocate(ref uploadBuffer, batchBuffers, size, alignment, out offset);
        buffer = uploadBuffer;
        return address;
    }

    /// <summary>
    ///   Adds the upload of an image recorded in the batch, which left the image in <see cref="VkImageLayout.TransferDstOptimal"/>.
    ///   Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <param name="texture">The Texture the upload writes, whose image moves to its layout <see cref="Texture.NativeLayout"/>.</param>
    /// <param name="size">The bytes the upload copies.</param>
    public void AddImage(Texture texture, long size)
    {
        var range = new VkImageSubresourceRange(texture.NativeImageAspect, baseMipLevel: 0, levelCount: uint.MaxValue, baseArrayLayer: 0, layerCount: uint.MaxValue);
        var dstStages = CommandList.FixStagesForAccess(texture.NativePipelineStageMask, texture.NativeAccessMask);
        var barrier = PipelineBarriers.ImageBarrier(texture.NativeImage, range,
                                                    VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkImageLayout.TransferDstOptimal,
                                                    dstStages, texture.NativeAccessMask, texture.NativeLayout);
        var upload = new PendingUpload { Owner = texture };

        if (IsOnGraphicsQueue)
        {
            PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, imageBarriers: [barrier]);
        }
        else
        {
            // The release on the queue of the uploads, then the acquire on the graphics queue, with the same layouts
            barrier.srcQueueFamilyIndex = Queue.FamilyIndex;
            barrier.dstQueueFamilyIndex = device.GraphicsQueue.FamilyIndex;

            var release = barrier;
            release.dstStageMask = VkPipelineStageFlags2.None;
            release.dstAccessMask = VkAccessFlags2.None;
            PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, imageBarriers: [release]);

            upload.ImageBarrier = barrier;
            upload.ImageBarrier.srcStageMask = VkPipelineStageFlags2.None;
            upload.ImageBarrier.srcAccessMask = VkAccessFlags2.None;
            upload.HasImageBarrier = true;
        }

        Add(upload, size);
    }

    /// <summary>
    ///   Adds the upload of a buffer recorded in the batch. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <param name="resource">The Buffer, or the staging Texture, the upload writes.</param>
    /// <param name="buffer">The native buffer of <paramref name="resource"/>.</param>
    /// <param name="access">The accesses of the Command Lists to the buffer.</param>
    /// <param name="size">The bytes the upload copies.</param>
    public void AddBuffer(GraphicsResource resource, VkBuffer buffer, VkAccessFlags access, long size)
    {
        var dstStages = CommandList.FixStagesForAccess(resource.NativePipelineStageMask, access);
        var barrier = PipelineBarriers.BufferBarrier(buffer, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, dstStages, access);
        var upload = new PendingUpload { Owner = resource };

        if (IsOnGraphicsQueue)
        {
            PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [barrier]);
        }
        else
        {
            barrier.srcQueueFamilyIndex = Queue.FamilyIndex;
            barrier.dstQueueFamilyIndex = device.GraphicsQueue.FamilyIndex;

            // A staging resource is read by the host once the batch completes: its writes must reach the host there
            var release = barrier;
            release.dstStageMask = VkPipelineStageFlags2.None;
            release.dstAccessMask = VkAccessFlags2.None;
            if ((access & (VkAccessFlags.HostRead | VkAccessFlags.HostWrite)) != 0)
            {
                PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [
                    PipelineBarriers.BufferBarrier(buffer, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkPipelineStageFlags.Host, VkAccessFlags.HostRead | VkAccessFlags.HostWrite),
                    release]);
            }
            else
            {
                PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [release]);
            }

            // An ownership transfer can't name the host stage: the host access was made visible above, the acquire only
            // makes the buffer usable on the graphics queue
            upload.BufferBarrier = barrier;
            upload.BufferBarrier.srcStageMask = VkPipelineStageFlags2.None;
            upload.BufferBarrier.srcAccessMask = VkAccessFlags2.None;
            upload.BufferBarrier.dstStageMask &= ~VkPipelineStageFlags2.Host;
            upload.BufferBarrier.dstAccessMask &= ~(VkAccessFlags2.HostRead | VkAccessFlags2.HostWrite);
            upload.HasBufferBarrier = true;
        }

        Add(upload, size);
    }

    private void Add(PendingUpload upload, long size)
    {
        upload.Owner.PendingUpload = upload;
        batch.Add(upload);

        batchSize += size;
        if (batchSize >= ResourceUploader.SubmitSize)
            SubmitLocked();
    }

    /// <summary>
    ///   Submits the batch, if it has uploads. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    public void SubmitLocked()
    {
        if (commandBuffer == VkCommandBuffer.Null)
            return;

        device.CheckResult(device.NativeDeviceApi.vkEndCommandBuffer(commandBuffer));

        var commandBufferInfo = GraphicsDevice.CommandBufferSubmit(commandBuffer);
        lock (Queue.Lock)
        {
            var syncPoint = Queue.Submit(&commandBufferInfo, 1);
            commandBuffers.RecycleObject(syncPoint.Value, commandBuffer);
            device.UploadBuffers.Retire(batchBuffers, syncPoint);
            uploadBuffer = null;

            foreach (var upload in batch)
            {
                upload.SyncPoint = syncPoint;
                if (upload.Owner.PendingUpload == upload)
                    upload.Owner.WriteSyncPoint = syncPoint;
            }
        }
        commandBuffer = VkCommandBuffer.Null;
        batchSize = 0;

        uploader.AddSubmitted(batch);
        batch.Clear();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        commandBuffers.Dispose();
    }
}

/// <summary>
///   Records the initial data of the Graphics Resources in batches, many resources per submission, and hands the
///   resources over to the graphics queue.
/// </summary>
/// <remarks>
///   <para>
///     An upload below <see cref="SmallUploadSize"/> goes into a batch on the graphics queue, which runs it before the
///     command buffers that use it, with no wait between queues. A larger one goes into a batch on the transfer queue, so
///     that it doesn't hold the rendering back. Without a transfer queue, both are on the graphics queue.
///   </para>
///   <para>
///     A batch is submitted before each submission of the graphics queue, at the end of a frame, when a CPU access needs
///     its data, or once it copies <see cref="SubmitSize"/> bytes.
///   </para>
/// </remarks>
internal sealed unsafe class ResourceUploader : IDisposable
{
    /// <summary>
    ///   The size below which an upload runs on the graphics queue.
    /// </summary>
    internal const long SmallUploadSize = 64 << 10;

    /// <summary>
    ///   The bytes a batch copies before it is submitted at once, so that the queue starts on a long load before the next
    ///   submission of the graphics queue.
    /// </summary>
    internal const long SubmitSize = 32 << 20;

    private readonly GraphicsDevice device;

    // The submitted uploads that the graphics queue has not taken over, under the lock of the graphics queue
    private readonly List<PendingUpload> submitted = [];
    private readonly List<VkImageMemoryBarrier2> handoverImageBarriers = [];
    private readonly List<VkBufferMemoryBarrier2> handoverBufferBarriers = [];
    private readonly CommandBufferPool handoverCommandBuffers;

    // The latest sync point of each other queue that the next submission of the graphics queue waits for
    private readonly List<GpuSyncPoint> waits = [];

    /// <summary>
    ///   Serializes the recording of the batches and their submission. Never taken under the lock of a queue.
    /// </summary>
    public readonly object Lock = new();

    /// <summary>
    ///   Gets the lane of the uploads below <see cref="SmallUploadSize"/>, on the graphics queue.
    /// </summary>
    public UploadLane GraphicsLane { get; }

    /// <summary>
    ///   Gets the lane of the larger uploads: on the transfer queue, or <see cref="GraphicsLane"/> when the device has none.
    /// </summary>
    public UploadLane CopyLane { get; }

    public ResourceUploader(GraphicsDevice device, CommandQueue copyQueue)
    {
        this.device = device;
        GraphicsLane = new UploadLane(this, device, device.GraphicsQueue);
        CopyLane = copyQueue != device.GraphicsQueue ? new UploadLane(this, device, copyQueue) : GraphicsLane;
        handoverCommandBuffers = new CommandBufferPool(device, threadsafe: false, device.GraphicsQueue.FamilyIndex);
    }

    /// <summary>
    ///   Gets the lane an upload of the given size is recorded in.
    /// </summary>
    /// <param name="size">The bytes the upload copies.</param>
    public UploadLane LaneFor(long size) => size < SmallUploadSize ? GraphicsLane : CopyLane;

    /// <summary>
    ///   Moves the image of a Texture without data from <see cref="VkImageLayout.Undefined"/> into its layout
    ///   <see cref="Texture.NativeLayout"/>, before the next submission of the graphics queue.
    /// </summary>
    public void AddHandover(Texture texture)
    {
        var range = new VkImageSubresourceRange(texture.NativeImageAspect, baseMipLevel: 0, levelCount: uint.MaxValue, baseArrayLayer: 0, layerCount: uint.MaxValue);
        var dstStages = CommandList.FixStagesForAccess(texture.NativePipelineStageMask, texture.NativeAccessMask);
        var upload = new PendingUpload
        {
            Owner = texture,
            IsSubmitted = true,
            HasImageBarrier = true,
            ImageBarrier = PipelineBarriers.ImageBarrier(texture.NativeImage, range,
                                                         VkPipelineStageFlags.None, VkAccessFlags.None, VkImageLayout.Undefined,
                                                         dstStages, texture.NativeAccessMask, texture.NativeLayout),
        };

        lock (device.GraphicsQueue.Lock)
        {
            texture.PendingUpload = upload;
            submitted.Add(upload);
        }
    }

    /// <summary>
    ///   Submits the batches, if they have uploads.
    /// </summary>
    public void Submit()
    {
        lock (Lock)
            SubmitLocked();
    }

    /// <summary>
    ///   Submits the batches, if they have the upload of a Graphics Resource: a CPU access to the resource waits for its
    ///   <see cref="GraphicsResource.WriteSyncPoint"/>, which the submission sets.
    /// </summary>
    public void SubmitUploadOf(GraphicsResource resource)
    {
        if (resource.PendingUpload is { IsSubmitted: false })
            Submit();
    }

    /// <summary>
    ///   Submits the batches, if they have uploads. Call under <see cref="Lock"/>.
    /// </summary>
    public void SubmitLocked()
    {
        CopyLane.SubmitLocked();
        GraphicsLane.SubmitLocked();
    }

    /// <summary>
    ///   Adds the uploads a lane submitted to the ones the graphics queue takes over, then marks them submitted (see
    ///   <see cref="PendingUpload.IsSubmitted"/>): a thread that sees one submitted without a lock finds it here. An upload
    ///   on the graphics queue has the barriers it needs in its batch: it needs nothing more.
    /// </summary>
    internal void AddSubmitted(List<PendingUpload> uploads)
    {
        lock (device.GraphicsQueue.Lock)
        {
            foreach (var upload in uploads)
            {
                if (upload.HasImageBarrier || upload.HasBufferBarrier)
                    submitted.Add(upload);
                else
                    MarkTakenOver(upload);
                Volatile.Write(ref upload.IsSubmitted, true);
            }
        }
    }

    /// <summary>
    ///   Hands uploads over to the graphics queue, before a submission of command buffers or the end of a frame: the ones
    ///   the command buffers use, the orphaned and the completed ones. Call under the lock of the graphics queue.
    /// </summary>
    /// <param name="uses">The pending uploads of the resources the command buffers use (see <see cref="GraphicsResource.TrackUpload"/>).</param>
    /// <param name="fenceValue">The value of the semaphore of the graphics queue that its next signal will use.</param>
    /// <param name="uploadWaits">
    ///   The latest sync point of each other queue that the submission must wait for, valid until the next call.
    /// </param>
    /// <returns>A command buffer to submit first, or <see langword="null"/> if none is needed.</returns>
    public VkCommandBuffer? TakeOver(ReadOnlySpan<List<PendingUpload>> uses, ulong fenceValue, out ReadOnlySpan<GpuSyncPoint> uploadWaits)
    {
        waits.Clear();
        uploadWaits = default;
        if (submitted.Count == 0)
            return null;

        foreach (var commandBufferUses in uses)
        {
            foreach (var upload in commandBufferUses)
            {
                Debug.Assert(upload.IsSubmitted, "A command buffer uses a resource whose upload was not submitted before it.");
                TakeOver(upload);
            }
        }
        foreach (var upload in submitted)
        {
            if (Volatile.Read(ref upload.IsOrphaned) || upload.SyncPoint.IsCompleted)
                TakeOver(upload);
        }
        submitted.RemoveAll(upload => upload.IsTakenOver);
        uploadWaits = CollectionsMarshal.AsSpan(waits);

        if (handoverImageBarriers.Count == 0 && handoverBufferBarriers.Count == 0)
            return null;

        var handover = handoverCommandBuffers.GetObject(device.GraphicsQueue.Fence.GetCompletedValue());
        var beginInfo = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        device.CheckResult(device.NativeDeviceApi.vkBeginCommandBuffer(handover, &beginInfo));
        PipelineBarriers.Record(device.NativeDeviceApi, handover,
                                bufferBarriers: CollectionsMarshal.AsSpan(handoverBufferBarriers),
                                imageBarriers: CollectionsMarshal.AsSpan(handoverImageBarriers));
        device.CheckResult(device.NativeDeviceApi.vkEndCommandBuffer(handover));
        handoverCommandBuffers.RecycleObject(fenceValue, handover);

        handoverImageBarriers.Clear();
        handoverBufferBarriers.Clear();
        return handover;
    }

    /// <summary>
    ///   Hands the orphaned and the completed uploads over to the graphics queue (see <see cref="TakeOver"/>), and
    ///   signals it after them.
    /// </summary>
    /// <returns>The sync point of the signal.</returns>
    public GpuSyncPoint TakeOverAndSignal()
    {
        var queue = device.GraphicsQueue;
        lock (queue.Lock)
        {
            var handover = TakeOver(default, queue.Fence.NextFenceValue, out var uploadWaits);
            if (handover is not { } commandBuffer)
                return queue.Submit(null, 0, uploadWaits);

            var commandBufferInfo = GraphicsDevice.CommandBufferSubmit(commandBuffer);
            return queue.Submit(&commandBufferInfo, 1, uploadWaits);
        }
    }

    private void TakeOver(PendingUpload upload)
    {
        if (upload.IsTakenOver || !upload.IsSubmitted)
            return;

        // The uploads of a queue complete in order: the submission waits for the latest one of each other queue
        if (upload.SyncPoint.Fence is { } fence && fence != device.GraphicsQueue.Fence)
        {
            var index = waits.FindIndex(wait => wait.Fence == fence);
            if (index < 0)
                waits.Add(upload.SyncPoint);
            else if (upload.SyncPoint.Value > waits[index].Value)
                waits[index] = upload.SyncPoint;
        }

        if (upload.HasImageBarrier)
            handoverImageBarriers.Add(upload.ImageBarrier);
        if (upload.HasBufferBarrier)
            handoverBufferBarriers.Add(upload.BufferBarrier);
        MarkTakenOver(upload);
    }

    private static void MarkTakenOver(PendingUpload upload)
    {
        upload.IsTakenOver = true;
        if (upload.Owner.PendingUpload == upload)
            upload.Owner.PendingUpload = null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (CopyLane != GraphicsLane)
            CopyLane.Dispose();
        GraphicsLane.Dispose();
        handoverCommandBuffers.Dispose();
    }
}

#endif
