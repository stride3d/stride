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
///   The uploads that <see cref="ResourceUploader"/> records for one queue, in pieces: each piece is a command buffer.
/// </summary>
/// <remarks>
///   <para>
///     A lane of uploads needed now submits its piece before each submission of the graphics queue. The background lane
///     closes a piece once it copies <see cref="ResourceUploader.PieceSize"/> bytes and keeps the closed pieces until the
///     end of the frame, which submits them within the upload budget (see <see cref="SubmitBudgetLocked"/>).
///   </para>
///   <para>
///     On the graphics queue, a piece ends with the barriers that make its writes visible to the later commands, and the
///     resources need nothing more. On a queue of another family, the piece releases each resource to the graphics queue
///     family, and the first submission of the graphics queue that uses the resource acquires it.
///   </para>
/// </remarks>
internal sealed unsafe class UploadLane : IDisposable
{
    // A command buffer and what it uploads: the uploads that end in it and the upload buffers it reads last
    private sealed class Piece
    {
        public VkCommandBuffer CommandBuffer;
        public readonly List<PendingUpload> Uploads = [];
        public readonly List<UploadBuffer> Buffers = [];
        public long Size;
    }

    private readonly ResourceUploader uploader;
    private readonly GraphicsDevice device;
    private readonly CommandBufferPool commandBuffers;

    // The piece being recorded (null when there is none), the closed ones waiting for the budget, oldest first, and the
    // objects of the submitted ones, to reuse
    private Piece current;
    private readonly Queue<Piece> closed = new();
    private readonly Stack<Piece> freePieces = new();
    private readonly OpenUploadBuffer openBuffer;

    // The pieces submitted and not seen completed yet, oldest first, and the bytes they copy: what the budget limits
    private readonly Queue<(GpuSyncPoint SyncPoint, long Size)> inFlight = new();
    private long inFlightSize;

    /// <summary>
    ///   Gets the queue the pieces are submitted on.
    /// </summary>
    public CommandQueue Queue { get; }

    /// <summary>
    ///   Gets a value indicating whether the pieces run on the graphics queue.
    /// </summary>
    public bool IsOnGraphicsQueue => Queue == device.GraphicsQueue;

    /// <summary>
    ///   Gets a value indicating whether the lane uploads in the background: its pieces wait for the upload budget.
    /// </summary>
    public bool IsBackground { get; }

    /// <summary>
    ///   Gets a value indicating whether the lane has uploads not submitted yet.
    /// </summary>
    public bool HasPending => current is not null || closed.Count > 0;

    public UploadLane(ResourceUploader uploader, GraphicsDevice device, CommandQueue queue, bool isBackground)
    {
        this.uploader = uploader;
        this.device = device;
        Queue = queue;
        IsBackground = isBackground;
        openBuffer = new OpenUploadBuffer(device);
        commandBuffers = new CommandBufferPool(device, threadsafe: false, queue.FamilyIndex);
    }

    /// <summary>
    ///   Gets the command buffer to record a copy in. Call under <see cref="ResourceUploader.Lock"/>, then
    ///   <see cref="AddImage"/> or <see cref="AddBuffer"/>.
    /// </summary>
    /// <param name="copySize">
    ///   The bytes the next copy reads. On the background lane, a copy that would take the piece past
    ///   <see cref="ResourceUploader.PieceSize"/> starts a new piece; the command buffer can change between copies.
    /// </param>
    public VkCommandBuffer Record(long copySize = 0)
    {
        if (IsBackground && current is { Size: > 0 } full && full.Size + copySize > ResourceUploader.PieceSize)
        {
            Close(full);
            current = null;
        }

        current ??= Open();
        if (IsBackground)
            current.Size += copySize;
        return current.CommandBuffer;
    }

    private Piece Open()
    {
        var piece = freePieces.Count > 0 ? freePieces.Pop() : new Piece();
        piece.CommandBuffer = commandBuffers.GetObject(Queue.Fence.GetCompletedValue());
        var beginInfo = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        device.CheckResult(device.NativeDeviceApi.vkBeginCommandBuffer(piece.CommandBuffer, &beginInfo));
        return piece;
    }

    private void Close(Piece piece)
    {
        device.CheckResult(device.NativeDeviceApi.vkEndCommandBuffer(piece.CommandBuffer));
        closed.Enqueue(piece);
    }

    /// <summary>
    ///   Allocates memory in an upload buffer that only the caller has, until <see cref="AddImage"/> or
    ///   <see cref="AddBuffer"/> adds the upload that reads it. Call outside <see cref="ResourceUploader.Lock"/>, and
    ///   write the data before taking it: creating a buffer and copying a large resource take a while, and each
    ///   submission of the graphics queue needs the lock.
    /// </summary>
    /// <param name="size">The size of the memory, in bytes.</param>
    /// <param name="alignment">The alignment of the offset, or <c>0</c> for none.</param>
    /// <param name="buffer">When the method returns, the upload buffer of the memory.</param>
    /// <param name="offset">When the method returns, the offset of the memory in <paramref name="buffer"/>.</param>
    /// <returns>The address of the memory, to write the data at.</returns>
    public nint AllocateUploadMemory(int size, int alignment, out UploadBuffer buffer, out int offset)
    {
        // A buffer of the current piece or of the submitted ones with room left. Taken out, it is retired with the piece of
        // the new upload instead, which doesn't complete before
        lock (uploader.Lock)
        {
            var buffers = current?.Buffers;
            for (var i = (buffers?.Count ?? 0) - 1; i >= 0; i--)
            {
                buffer = buffers[i];
                if (buffer.TryAllocate(size, alignment, out offset))
                {
                    buffers.RemoveAt(i);
                    return buffer.MappedAddress + offset;
                }
            }
            if (openBuffer.TryAllocate(size, alignment, out buffer, out offset))
                return buffer.MappedAddress + offset;
        }

        buffer = device.UploadBuffers.Acquire(size);
        var allocated = buffer.TryAllocate(size, alignment, out offset);
        Debug.Assert(allocated, "A new upload buffer is large enough for the allocation.");
        return buffer.MappedAddress + offset;
    }

    /// <summary>
    ///   Adds the upload of an image recorded in the lane, which left the image in <see cref="VkImageLayout.TransferDstOptimal"/>.
    ///   Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <param name="texture">The Texture the upload writes, whose image moves to its layout <see cref="Texture.NativeLayout"/>.</param>
    /// <param name="size">The bytes the upload copies.</param>
    /// <param name="uploadBuffer">The buffer of <see cref="AllocateUploadMemory"/> the upload reads.</param>
    public void AddImage(Texture texture, long size, UploadBuffer uploadBuffer)
    {
        var range = new VkImageSubresourceRange(texture.NativeImageAspect, baseMipLevel: 0, levelCount: uint.MaxValue, baseArrayLayer: 0, layerCount: uint.MaxValue);
        var dstStages = CommandList.FixStagesForAccess(texture.NativePipelineStageMask, texture.NativeAccessMask);
        var barrier = PipelineBarriers.ImageBarrier(texture.NativeImage, range,
                                                    VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, VkImageLayout.TransferDstOptimal,
                                                    dstStages, texture.NativeAccessMask, texture.NativeLayout);
        var upload = new PendingUpload { Owner = texture };
        var commandBuffer = Record();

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

        Add(upload, size, uploadBuffer);
    }

    /// <summary>
    ///   Adds the upload of a buffer recorded in the lane. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <param name="resource">The Buffer, or the staging Texture, the upload writes.</param>
    /// <param name="buffer">The native buffer of <paramref name="resource"/>.</param>
    /// <param name="access">The accesses of the Command Lists to the buffer.</param>
    /// <param name="size">The bytes the upload copies.</param>
    /// <param name="uploadBuffer">The buffer of <see cref="AllocateUploadMemory"/> the upload reads, or <see langword="null"/> for a clear.</param>
    public void AddBuffer(GraphicsResource resource, VkBuffer buffer, VkAccessFlags access, long size, UploadBuffer uploadBuffer)
    {
        var dstStages = CommandList.FixStagesForAccess(resource.NativePipelineStageMask, access);
        var barrier = PipelineBarriers.BufferBarrier(buffer, VkPipelineStageFlags.Transfer, VkAccessFlags.TransferWrite, dstStages, access);
        var upload = new PendingUpload { Owner = resource };
        var commandBuffer = Record();

        if (IsOnGraphicsQueue)
        {
            PipelineBarriers.Record(device.NativeDeviceApi, commandBuffer, bufferBarriers: [barrier]);
        }
        else
        {
            barrier.srcQueueFamilyIndex = Queue.FamilyIndex;
            barrier.dstQueueFamilyIndex = device.GraphicsQueue.FamilyIndex;

            // A staging resource is read by the host once the piece completes: its writes must reach the host there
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

        Add(upload, size, uploadBuffer);
    }

    private void Add(PendingUpload upload, long size, UploadBuffer uploadBuffer)
    {
        upload.Owner.PendingUpload = upload;
        current.Uploads.Add(upload);

        // The upload buffer goes with the last piece that reads it, which completes after the ones before it
        if (uploadBuffer is not null)
            current.Buffers.Add(uploadBuffer);
        if (IsBackground)
            return;

        current.Size += size;
        if (current.Size >= ResourceUploader.SubmitSize)
            SubmitLocked();
    }

    /// <summary>
    ///   Submits what the lane recorded, unless it uploads in the background. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    public void SubmitLocked()
    {
        if (!IsBackground)
            SubmitAllLocked();
    }

    /// <summary>
    ///   Submits everything the lane recorded, also in the background. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    public void SubmitAllLocked()
    {
        CloseCurrent();
        while (closed.Count > 0)
            Submit(closed.Dequeue());
    }

    /// <summary>
    ///   Submits the pieces, oldest first, up to the one an upload ends in. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <remarks>
    ///   In order: the earlier pieces hold the earlier copies of a large resource and the first barrier of its image, and
    ///   the upload buffers of a resource are retired with its last piece, which is safe only while the pieces of the
    ///   lane complete in order.
    /// </remarks>
    public void SubmitUpToLocked(PendingUpload upload)
    {
        while (!upload.IsSubmitted && HasPending)
        {
            if (closed.Count == 0)
                CloseCurrent();
            Submit(closed.Dequeue());
        }
    }

    /// <summary>
    ///   Submits the closed pieces, oldest first, while the pieces in flight (submitted, not completed) copy at most
    ///   <paramref name="budget"/> bytes; one when none is in flight, so that a piece larger than the budget goes too.
    ///   Call under <see cref="ResourceUploader.Lock"/> at the end of a frame.
    /// </summary>
    /// <returns>The bytes the pieces submitted now copy.</returns>
    public long SubmitBudgetLocked(long budget)
    {
        CloseCurrent();

        while (inFlight.TryPeek(out var oldest) && oldest.SyncPoint.IsCompleted)
        {
            inFlight.Dequeue();
            inFlightSize -= oldest.Size;
        }

        long submittedSize = 0;
        while (closed.TryPeek(out var piece) && (inFlightSize == 0 || inFlightSize + piece.Size <= budget))
        {
            submittedSize += piece.Size;
            Submit(closed.Dequeue());
        }
        return submittedSize;
    }

    private void CloseCurrent()
    {
        if (current is null)
            return;

        Close(current);
        current = null;
    }

    private void Submit(Piece piece)
    {
        var commandBufferInfo = GraphicsDevice.CommandBufferSubmit(piece.CommandBuffer);
        lock (Queue.Lock)
        {
            var syncPoint = Queue.Submit(&commandBufferInfo, 1);
            commandBuffers.RecycleObject(syncPoint.Value, piece.CommandBuffer);
            openBuffer.KeepOneAndRetire(piece.Buffers, syncPoint);
            if (IsBackground)
            {
                inFlight.Enqueue((syncPoint, piece.Size));
                inFlightSize += piece.Size;
            }

            foreach (var upload in piece.Uploads)
            {
                upload.SyncPoint = syncPoint;
                if (upload.Owner.PendingUpload == upload)
                    upload.Owner.WriteSyncPoint = syncPoint;
            }
        }

        uploader.AddSubmitted(piece.Uploads);

        piece.Uploads.Clear();
        piece.CommandBuffer = VkCommandBuffer.Null;
        piece.Size = 0;
        freePieces.Push(piece);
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
///     command buffers that use it, with no wait between queues. A larger one goes on the transfer queue, so that it
///     doesn't hold the rendering back: in a batch submitted before the next submission of the graphics queue, or, in
///     the background, in pieces submitted within the upload budget. The batches of the frame run on a
///     second queue of the transfer family when it has one, so that they don't wait behind the background pieces.
///     Without a transfer queue, all of them are on the graphics queue.
///   </para>
///   <para>
///     A batch is submitted before each submission of the graphics queue, at the end of a frame, when a CPU access needs
///     its data, or once it copies <see cref="SubmitSize"/> bytes. Background pieces go earlier when a command list or a
///     CPU access needs their data.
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

    /// <summary>
    ///   The bytes a background piece copies at most, unless one subresource is larger. Settable by the tests.
    /// </summary>
    internal static long PieceSize = 16 << 20;

    private readonly GraphicsDevice device;

    // The submitted uploads that the graphics queue has not taken over, under the lock of the graphics queue
    private readonly List<PendingUpload> submitted = [];
    private readonly List<VkImageMemoryBarrier2> handoverImageBarriers = [];
    private readonly List<VkBufferMemoryBarrier2> handoverBufferBarriers = [];
    private readonly CommandBufferPool handoverCommandBuffers;

    // The latest sync point of each other queue that the next submission of the graphics queue waits for
    private readonly List<GpuSyncPoint> waits = [];

    /// <summary>
    ///   Serializes the recording of the lanes and their submission. Never taken under the lock of a queue.
    /// </summary>
    public readonly object Lock = new();

    /// <summary>
    ///   Gets the lane of the uploads below <see cref="SmallUploadSize"/>, on the graphics queue.
    /// </summary>
    public UploadLane GraphicsLane { get; }

    /// <summary>
    ///   Gets the lane of the larger uploads needed now: on a second transfer queue when the device has one, so that they don't wait
    ///   behind the background uploads, else on the transfer queue, or <see cref="GraphicsLane"/> without one.
    /// </summary>
    public UploadLane CopyLane { get; }

    /// <summary>
    ///   Gets the lane of the larger uploads in the background, on the transfer queue, or the graphics queue without one.
    /// </summary>
    public UploadLane BackgroundLane { get; }

    /// <summary>
    ///   Gets the bytes the background pieces submitted at the end of the last frame copy.
    /// </summary>
    public long LastFrameBackgroundSize { get; private set; }

    /// <param name="device">The device.</param>
    /// <param name="copyQueue">The queue of the background uploads: a copy queue, or the graphics queue without one.</param>
    /// <param name="urgentCopyQueue">
    ///   The queue of the larger uploads needed now: a second copy queue, else <paramref name="copyQueue"/>.
    /// </param>
    public ResourceUploader(GraphicsDevice device, CommandQueue copyQueue, CommandQueue urgentCopyQueue)
    {
        this.device = device;
        GraphicsLane = new UploadLane(this, device, device.GraphicsQueue, isBackground: false);
        CopyLane = urgentCopyQueue != device.GraphicsQueue ? new UploadLane(this, device, urgentCopyQueue, isBackground: false) : GraphicsLane;
        BackgroundLane = new UploadLane(this, device, copyQueue, isBackground: true);
        handoverCommandBuffers = new CommandBufferPool(device, threadsafe: false, device.GraphicsQueue.FamilyIndex);
    }

    /// <summary>
    ///   Gets the lane an upload is recorded in.
    /// </summary>
    /// <param name="size">The bytes the upload copies.</param>
    /// <param name="urgency">How soon the GPU needs the upload.</param>
    public UploadLane LaneFor(long size, UploadUrgency urgency = UploadUrgency.Frame)
        => size < SmallUploadSize ? GraphicsLane
         : urgency == UploadUrgency.Background ? BackgroundLane
         : CopyLane;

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
    ///   Submits the uploads needed now, if any. The background pieces wait for the end of the frame.
    /// </summary>
    public void Submit()
    {
        lock (Lock)
            SubmitLocked();
    }

    /// <summary>
    ///   Submits the background pieces up to the last one a command list needs, if it uses a resource whose upload was
    ///   not submitted: call after <see cref="Submit()"/>, so that only a background upload is left.
    /// </summary>
    /// <param name="uses">The pending uploads of the resources the command list uses, or <see langword="null"/>.</param>
    public void SubmitUsed(List<PendingUpload> uses)
    {
        if (uses is null)
            return;

        foreach (var upload in uses)
        {
            if (!Volatile.Read(ref upload.IsSubmitted))
            {
                lock (Lock)
                    BackgroundLane.SubmitUpToLocked(upload);
            }
        }
    }

    /// <summary>
    ///   Submits the upload of a Graphics Resource if it was not: a CPU access to the resource waits for its
    ///   <see cref="GraphicsResource.WriteSyncPoint"/>, which the submission sets. A background upload goes with the pieces
    ///   before it, not the ones after.
    /// </summary>
    public void SubmitUploadOf(GraphicsResource resource)
    {
        if (resource.PendingUpload is not { IsSubmitted: false } upload)
            return;

        lock (Lock)
        {
            SubmitLocked();
            BackgroundLane.SubmitUpToLocked(upload);
        }
    }

    /// <summary>
    ///   Submits everything recorded, the background pieces too.
    /// </summary>
    public void SubmitAll()
    {
        lock (Lock)
        {
            SubmitLocked();
            BackgroundLane.SubmitAllLocked();
        }
    }

    /// <summary>
    ///   Submits the uploads needed now. Call under <see cref="Lock"/>.
    /// </summary>
    public void SubmitLocked()
    {
        CopyLane.SubmitLocked();
        GraphicsLane.SubmitLocked();
    }

    /// <summary>
    ///   Submits the uploads needed now, then background pieces within the upload budget
    ///   (<see cref="GraphicsDevice.UploadBudget"/>). Call under <see cref="Lock"/> at the end of a frame.
    /// </summary>
    public void SubmitFrameLocked()
    {
        SubmitLocked();
        LastFrameBackgroundSize = BackgroundLane.SubmitBudgetLocked(device.UploadBudget);
    }

    /// <summary>
    ///   Adds the uploads a lane submitted to the ones the graphics queue takes over, then marks them submitted (see
    ///   <see cref="PendingUpload.IsSubmitted"/>): a thread that sees one submitted without a lock finds it here. An upload
    ///   on the graphics queue has the barriers it needs in its piece: it needs nothing more.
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
        BackgroundLane.Dispose();
        if (CopyLane != GraphicsLane)
            CopyLane.Dispose();
        GraphicsLane.Dispose();
        handoverCommandBuffers.Dispose();
    }
}

#endif
