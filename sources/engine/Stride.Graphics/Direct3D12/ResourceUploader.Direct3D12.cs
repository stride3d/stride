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
///   Records the initial data of the Graphics Resources in batches, many resources per submission, and hands the
///   resources over to the graphics queue.
/// </summary>
/// <remarks>
///   <para>
///     A batch is submitted before each submission of the graphics queue, at the end of a frame, when a CPU access needs
///     its data, or once it copies <see cref="SubmitSize"/> bytes.
///   </para>
///   <para>
///     A Texture is uploaded in <see cref="BarrierLayout.Common"/>, the layout a copy queue hands over (on the graphics
///     queue, between barriers to <see cref="BarrierLayout.CopyDest"/> and back). The first submission of the graphics
///     queue that uses the resource takes the upload over (see <see cref="TakeOver"/>).
///   </para>
/// </remarks>
internal sealed unsafe class ResourceUploader : IDisposable
{
    // Submitted at once, so that the queue starts on a long load before the next submission of the graphics queue
    private const long SubmitSize = 32 << 20;

    private readonly GraphicsDevice device;
    private readonly GraphicsDevice.CommandAllocatorPool allocators;
    private ID3D12GraphicsCommandList7* commandList;

    // The batch being recorded: its allocator (null when the batch is empty), its uploads and the bytes it copies
    private ComPtr<ID3D12CommandAllocator> batchAllocator;
    private readonly List<PendingUpload> batch = [];
    private long batchSize;

    // The upload buffers the batch filled, the last one still filled, retired when the batch is submitted
    private readonly List<UploadBuffer> batchBuffers = [];
    private UploadBuffer uploadBuffer;

    // The submitted uploads that the graphics queue has not taken over, under the lock of the graphics queue
    private readonly List<PendingUpload> submitted = [];
    private readonly List<D3D12TextureBarrier> handoverBarriers = [];

    /// <summary>
    ///   Serializes the recording of the batch and its submission. Never taken under the lock of a queue.
    /// </summary>
    public readonly object Lock = new();

    /// <summary>
    ///   Gets the queue the batches are submitted on: a copy queue, or the graphics queue when the device has none.
    /// </summary>
    public CommandQueue Queue { get; }

    /// <summary>
    ///   Gets a value indicating whether the batches run on the graphics queue.
    /// </summary>
    public bool IsOnGraphicsQueue => Queue == device.GraphicsQueue;

    public ResourceUploader(GraphicsDevice device, CommandQueue queue)
    {
        this.device = device;
        Queue = queue;
        allocators = new GraphicsDevice.CommandAllocatorPool(device, threadSafe: false, queue.Type);
    }

    /// <summary>
    ///   Gets the Command List of the batch, to record an upload in. Call under <see cref="Lock"/>, then <see cref="Add"/>.
    /// </summary>
    public ID3D12GraphicsCommandList7* Record()
    {
        if (batchAllocator.Handle is not null)
            return commandList;

        batchAllocator = allocators.GetObject(Queue.Fence.GetCompletedValue());

        HResult result;
        if (commandList is null)
        {
            result = device.NativeDevice.CreateCommandList(nodeMask: 0, Queue.Type, batchAllocator, pInitialState: ref NullRef<ID3D12PipelineState>(),
                                                           out ComPtr<ID3D12GraphicsCommandList7> newCommandList);
            commandList = newCommandList;
        }
        else
        {
            result = commandList->Reset(batchAllocator, pInitialState: ref NullRef<ID3D12PipelineState>());
        }
        if (result.IsFailure)
            result.Throw();

        return commandList;
    }

    /// <summary>
    ///   Allocates memory in an upload buffer of the batch, for an upload recorded in it. Call under <see cref="Lock"/>.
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
    ///   Adds the upload of a Graphics Resource recorded in the batch. Call under <see cref="Lock"/>.
    /// </summary>
    /// <param name="resource">The resource the upload writes.</param>
    /// <param name="layout">The layout of a Texture after its upload, or <see langword="null"/> for a Buffer.</param>
    /// <param name="size">The bytes the upload copies.</param>
    public void Add(GraphicsResource resource, BarrierLayout? layout, long size)
    {
        var upload = new PendingUpload
        {
            Owner = resource,
            Resource = resource.NativeResource.Handle,
            Layout = layout is BarrierLayout.Common ? null : layout,
        };
        resource.PendingUpload = upload;
        batch.Add(upload);

        batchSize += size;
        if (batchSize >= SubmitSize)
            SubmitLocked();
    }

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
    ///   Submits the batch, if it has uploads.
    /// </summary>
    public void Submit()
    {
        lock (Lock)
            SubmitLocked();
    }

    /// <summary>
    ///   Submits the batch, if it has the upload of a Graphics Resource: a CPU access to the resource waits for its
    ///   <see cref="GraphicsResource.WriteSyncPoint"/>, which the submission sets.
    /// </summary>
    public void SubmitUploadOf(GraphicsResource resource)
    {
        if (resource.PendingUpload is { IsSubmitted: false })
            Submit();
    }

    /// <summary>
    ///   Submits the batch, if it has uploads. Call under <see cref="Lock"/>.
    /// </summary>
    public void SubmitLocked()
    {
        if (batchAllocator.Handle is null)
            return;

        HResult result = commandList->Close();
        if (result.IsFailure)
            result.Throw();

        lock (Queue.Lock)
        {
            var list = (ID3D12CommandList*) commandList;
            Queue.Submit(&list, 1);
            var syncPoint = Queue.Signal();
            allocators.RecycleObject(syncPoint.Value, batchAllocator);
            device.UploadBuffers.Retire(batchBuffers, syncPoint);
            uploadBuffer = null;

            foreach (var upload in batch)
            {
                upload.SyncPoint = syncPoint;
                if (upload.Owner.PendingUpload == upload)
                    upload.Owner.WriteSyncPoint = syncPoint;
            }
        }
        batchAllocator = default;
        batchSize = 0;

        lock (device.GraphicsQueue.Lock)
        {
            foreach (var upload in batch)
            {
                // On the graphics queue, a Buffer needs nothing more: the queue runs its submissions in order
                if (IsOnGraphicsQueue && upload.Layout is null)
                    MarkTakenOver(upload);
                else
                    submitted.Add(upload);
                Volatile.Write(ref upload.IsSubmitted, true);
            }
        }
        batch.Clear();
    }

    /// <summary>
    ///   Hands uploads over to the graphics queue, before a submission of Command Lists or the end of a frame: the ones
    ///   the Command Lists use, the orphaned and the completed ones, and all of them when the uploads run on the graphics
    ///   queue. The graphics queue waits for them on the GPU. Call under the lock of the graphics queue.
    /// </summary>
    /// <param name="uses">The pending uploads of the resources the Command Lists use (see <see cref="GraphicsResource.TrackUpload"/>).</param>
    /// <param name="fenceValue">The value of the fence of the graphics queue that its next signal will use.</param>
    public void TakeOver(ReadOnlySpan<List<PendingUpload>> uses, ulong fenceValue)
    {
        if (submitted.Count == 0)
            return;

        var sameQueue = IsOnGraphicsQueue;
        GpuSyncPoint wait = default;
        foreach (var commandListUses in uses)
        {
            foreach (var upload in commandListUses)
            {
                Debug.Assert(upload.IsSubmitted, "A Command List uses a resource whose upload was not submitted before it.");
                TakeOver(upload, ref wait);
            }
        }
        foreach (var upload in submitted)
        {
            if (sameQueue || Volatile.Read(ref upload.IsOrphaned) || upload.SyncPoint.IsCompleted)
                TakeOver(upload, ref wait);
        }
        submitted.RemoveAll(upload => upload.IsTakenOver);

        // A wait for the graphics queue itself does nothing: the queue runs its submissions in order
        device.GraphicsQueue.Wait(wait);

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

    private void TakeOver(PendingUpload upload, ref GpuSyncPoint wait)
    {
        if (upload.IsTakenOver || !upload.IsSubmitted)
            return;

        // The uploads of a queue complete in order: the submission waits for the latest one it takes over
        if (upload.SyncPoint.Value > wait.Value)
            wait = upload.SyncPoint;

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
        SafeRelease(ref commandList);
        if (batchAllocator.Handle is not null)
            batchAllocator.Release();
        allocators.Dispose();
    }
}

#endif
