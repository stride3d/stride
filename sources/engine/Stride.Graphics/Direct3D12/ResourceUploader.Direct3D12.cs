// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;

using static System.Runtime.CompilerServices.Unsafe;
using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics;

internal sealed unsafe partial class PendingUpload
{
    /// <summary>
    ///   The native resource the upload writes.
    /// </summary>
    public ID3D12Resource* Resource;

    /// <summary>
    ///   The layout the graphics queue moves the Texture into from <see cref="BarrierLayout.Common"/>, where the upload
    ///   leaves it; <see langword="null"/> for a Buffer, or a Texture that stays in <see cref="BarrierLayout.Common"/>.
    /// </summary>
    public BarrierLayout? Layout;
}

/// <summary>
///   The uploads that <see cref="ResourceUploader"/> records for one queue, in pieces: each piece is a Command List.
/// </summary>
/// <remarks>
///   A lane of uploads needed now submits its piece before each submission of the graphics queue. The background lane
///   closes a piece once it copies <see cref="ResourceUploader.PieceSize"/> bytes and keeps the closed pieces until the
///   end of the frame, which submits them within the upload budget (see <see cref="SubmitBudgetLocked"/>).
/// </remarks>
internal sealed unsafe class UploadLane : IDisposable
{
    // A Command List and what it uploads: the uploads that end in it and the upload buffers it reads last
    private sealed class Piece
    {
        public ComPtr<ID3D12CommandAllocator> Allocator;
        public ID3D12GraphicsCommandList7* CommandList;
        public readonly List<PendingUpload> Uploads = [];
        public readonly List<UploadBuffer> Buffers = [];
        public long Size;
    }

    private readonly ResourceUploader uploader;
    private readonly GraphicsDevice device;
    private readonly GraphicsDevice.CommandAllocatorPool allocators;

    // The piece being recorded (null when there is none), the closed ones waiting for the budget, oldest first, and
    // the ones submitted, to reuse with their Command List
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

    /// <summary>
    ///   Gets the number of Command Allocators the lane created.
    /// </summary>
    internal int AllocatorCount => allocators.CreatedCount;

    public UploadLane(ResourceUploader uploader, GraphicsDevice device, CommandQueue queue, bool isBackground)
    {
        this.uploader = uploader;
        this.device = device;
        Queue = queue;
        IsBackground = isBackground;
        openBuffer = new OpenUploadBuffer(device);
        allocators = new GraphicsDevice.CommandAllocatorPool(device, threadSafe: false, queue.Type);
    }

    /// <summary>
    ///   Gets the Command List to record a copy in. Call under <see cref="ResourceUploader.Lock"/>, then <see cref="Add"/>.
    /// </summary>
    /// <param name="copySize">
    ///   The bytes the next copy reads. On the background lane, a copy that would take the piece past
    ///   <see cref="ResourceUploader.PieceSize"/> starts a new piece; the Command List can change between copies.
    /// </param>
    public ID3D12GraphicsCommandList7* Record(long copySize = 0)
    {
        if (IsBackground && current is { Size: > 0 } full && full.Size + copySize > ResourceUploader.PieceSize)
        {
            Close(full);
            current = null;
        }

        current ??= Open();
        if (IsBackground)
            current.Size += copySize;
        return current.CommandList;
    }

    private Piece Open()
    {
        var piece = freePieces.Count > 0 ? freePieces.Pop() : new Piece();
        piece.Allocator = allocators.GetObject(Queue.Fence.GetCompletedValue());

        HResult result;
        if (piece.CommandList is null)
        {
            result = device.NativeDevice.CreateCommandList(nodeMask: 0, Queue.Type, piece.Allocator, pInitialState: ref NullRef<ID3D12PipelineState>(),
                                                           out ComPtr<ID3D12GraphicsCommandList7> newCommandList);
            piece.CommandList = newCommandList;
        }
        else
        {
            result = piece.CommandList->Reset(piece.Allocator, pInitialState: ref NullRef<ID3D12PipelineState>());
        }
        if (result.IsFailure)
            result.Throw();

        return piece;
    }

    private void Close(Piece piece)
    {
        HResult result = piece.CommandList->Close();
        if (result.IsFailure)
            result.Throw();
        closed.Enqueue(piece);
    }

    /// <summary>
    ///   Allocates memory in an upload buffer that only the caller has, until <see cref="Add"/> adds the upload that
    ///   reads it. Call outside <see cref="ResourceUploader.Lock"/>, and write the data before taking it: creating a
    ///   buffer and copying a large resource take a while, and each submission of the graphics queue needs the lock.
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
    ///   Adds the upload of a Graphics Resource recorded in the lane. Call under <see cref="ResourceUploader.Lock"/>.
    /// </summary>
    /// <param name="resource">The resource the upload writes.</param>
    /// <param name="layout">The layout of a Texture after its upload, or <see langword="null"/> for a Buffer.</param>
    /// <param name="size">The bytes the upload copies.</param>
    /// <param name="uploadBuffer">The buffer of <see cref="AllocateUploadMemory"/> the upload reads.</param>
    public void Add(GraphicsResource resource, BarrierLayout? layout, long size, UploadBuffer uploadBuffer)
    {
        var upload = new PendingUpload
        {
            Owner = resource,
            Resource = resource.NativeResource.Handle,
            Layout = layout is BarrierLayout.Common ? null : layout,
        };
        resource.PendingUpload = upload;

        current ??= Open();
        current.Uploads.Add(upload);

        // The upload buffer goes with the last piece that reads it, which completes after the ones before it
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
    ///   In order: the earlier pieces hold the earlier copies of a large resource, and the upload buffers of a resource
    ///   are retired with its last piece, which is safe only while the pieces of the lane complete in order.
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
        lock (Queue.Lock)
        {
            var list = (ID3D12CommandList*) piece.CommandList;
            Queue.Submit(&list, 1);
            var syncPoint = Queue.Signal();
            allocators.RecycleObject(syncPoint.Value, piece.Allocator);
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

        // On the graphics queue, a Buffer needs nothing more: the queue runs its submissions in order
        uploader.AddSubmitted(piece.Uploads, takenOver: IsOnGraphicsQueue ? upload => upload.Layout is null : null);

        piece.Uploads.Clear();
        piece.Allocator = default;
        piece.Size = 0;
        freePieces.Push(piece);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (current is not null)
        {
            closed.Enqueue(current);
            current = null;
        }
        foreach (var piece in closed)
        {
            if (piece.Allocator.Handle is not null)
                piece.Allocator.Release();
            freePieces.Push(piece);
        }
        closed.Clear();
        foreach (var piece in freePieces)
            SafeRelease(ref piece.CommandList);
        freePieces.Clear();
        allocators.Dispose();
    }
}

/// <summary>
///   Records the initial data of the Graphics Resources in batches, many resources per submission, and hands the
///   resources over to the graphics queue.
/// </summary>
/// <remarks>
///   <para>
///     An upload below <see cref="SmallUploadSize"/> goes into a batch on the graphics queue, which runs it before the
///     Command Lists that use it, with no wait between queues. A larger one goes on the copy queue, so that it doesn't
///     hold the rendering back: in a batch submitted before the next submission of the graphics queue, or, in the
///     background, in pieces submitted within the upload budget. The batches of the frame run on a second
///     copy queue, so that they don't wait behind the background pieces. Without a copy queue, all of them are on the
///     graphics queue.
///   </para>
///   <para>
///     A batch is submitted before each submission of the graphics queue, at the end of a frame, when a CPU access needs
///     its data, or once it copies <see cref="SubmitSize"/> bytes. Background pieces go earlier when a Command List or a
///     CPU access needs their data.
///   </para>
///   <para>
///     A Texture is uploaded in <see cref="BarrierLayout.Common"/>, the layout a copy queue hands over (on the graphics
///     queue, between barriers to <see cref="BarrierLayout.CopyDest"/> and back). The first submission of the graphics
///     queue that uses the resource takes the upload over (see <see cref="TakeOver"/>).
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
    private readonly List<D3D12TextureBarrier> handoverBarriers = [];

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
    ///   Gets the lane of the larger uploads needed now: on a second copy queue when the device has one, so that they don't wait
    ///   behind the background uploads, else on the copy queue, or <see cref="GraphicsLane"/> without one.
    /// </summary>
    public UploadLane CopyLane { get; }

    /// <summary>
    ///   Gets the lane of the larger uploads in the background, on the copy queue, or the graphics queue without one.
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
    ///   Moves a Texture without data from <see cref="BarrierLayout.Common"/> into its layout, before the next
    ///   submission of the graphics queue.
    /// </summary>
    public void AddHandover(Texture texture, BarrierLayout layout)
    {
        var upload = new PendingUpload { Owner = texture, Resource = texture.NativeResource.Handle, Layout = layout, IsSubmitted = true };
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
    ///   Submits the background pieces up to the last one a Command List needs, if it uses a resource whose upload was
    ///   not submitted: call after <see cref="Submit()"/>, so that only a background upload is left.
    /// </summary>
    /// <param name="uses">The pending uploads of the resources the Command List uses, or <see langword="null"/>.</param>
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
    ///   <see cref="PendingUpload.IsSubmitted"/>): a thread that sees one submitted without a lock finds it here.
    /// </summary>
    /// <param name="uploads">The uploads.</param>
    /// <param name="takenOver">The uploads that need nothing more from the graphics queue, or <see langword="null"/> for none.</param>
    internal void AddSubmitted(List<PendingUpload> uploads, Predicate<PendingUpload> takenOver)
    {
        lock (device.GraphicsQueue.Lock)
        {
            foreach (var upload in uploads)
            {
                if (takenOver?.Invoke(upload) == true)
                    MarkTakenOver(upload);
                else
                    submitted.Add(upload);
                Volatile.Write(ref upload.IsSubmitted, true);
            }
        }
    }

    /// <summary>
    ///   Hands uploads over to the graphics queue, before a submission of Command Lists or the end of a frame: the ones
    ///   the Command Lists use, the orphaned and the completed ones, and the ones of the graphics queue itself. The
    ///   graphics queue waits for them on the GPU. Call under the lock of the graphics queue.
    /// </summary>
    /// <param name="uses">The pending uploads of the resources the Command Lists use (see <see cref="GraphicsResource.TrackUpload"/>).</param>
    /// <param name="fenceValue">The value of the fence of the graphics queue that its next signal will use.</param>
    public void TakeOver(ReadOnlySpan<List<PendingUpload>> uses, ulong fenceValue)
    {
        if (submitted.Count == 0)
            return;

        foreach (var commandListUses in uses)
        {
            foreach (var upload in commandListUses)
            {
                Debug.Assert(upload.IsSubmitted, "A Command List uses a resource whose upload was not submitted before it.");
                TakeOver(upload);
            }
        }
        foreach (var upload in submitted)
        {
            if (upload.SyncPoint.Fence == device.GraphicsQueue.Fence || Volatile.Read(ref upload.IsOrphaned) || upload.SyncPoint.IsCompleted)
                TakeOver(upload);
        }
        submitted.RemoveAll(upload => upload.IsTakenOver);

        foreach (var wait in waits)
            device.GraphicsQueue.Wait(wait);
        waits.Clear();

        if (handoverBarriers.Count > 0)
        {
            var handover = device.RecordInternalBarriers(handoverBarriers, fenceValue);
            device.GraphicsQueue.Submit(&handover, 1);
            handoverBarriers.Clear();
        }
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
            TakeOver(default, queue.Fence.NextFenceValue);
            return queue.Signal();
        }
    }

    private void TakeOver(PendingUpload upload)
    {
        if (upload.IsTakenOver || !upload.IsSubmitted)
            return;

        // The uploads of a queue complete in order: the submission waits for the latest one of each other queue. The
        // graphics queue runs its own submissions in order
        if (upload.SyncPoint.Fence is { } fence && fence != device.GraphicsQueue.Fence)
        {
            var index = waits.FindIndex(wait => wait.Fence == fence);
            if (index < 0)
                waits.Add(upload.SyncPoint);
            else if (upload.SyncPoint.Value > waits[index].Value)
                waits[index] = upload.SyncPoint;
        }

        // The upload leaves the texture in Common: no access before, the queues are synchronized by the fences
        if (upload.Layout is { } layout)
        {
            handoverBarriers.Add(new D3D12TextureBarrier
            {
                SyncBefore = D3D12BarrierSync.None,
                SyncAfter = BarrierMapping.ToEnhancedSync(layout),
                AccessBefore = D3D12BarrierAccess.NoAccess,
                AccessAfter = BarrierMapping.ToEnhancedAccess(layout),
                LayoutBefore = Silk.NET.Direct3D12.BarrierLayout.Common,
                LayoutAfter = BarrierMapping.ToEnhancedLayout(layout),
                PResource = upload.Resource,
                Subresources = D3D12SubresourceRange.All,
                Flags = 0,
            });
        }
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
    }
}

#endif
