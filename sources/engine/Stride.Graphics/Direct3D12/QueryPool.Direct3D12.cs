// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Runtime.CompilerServices;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;

using Stride.Core;
using Stride.Core.UnsafeExtensions;

using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics
{
    public unsafe partial class QueryPool
    {
        private ID3D12Resource* readbackBuffer;

        private ID3D12QueryHeap* nativeQueryHeap;

        /// <summary>
        ///   Gets the internal Direct3D 12 Query Heap.
        /// </summary>
        /// <remarks>
        ///   If any of the references is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D12QueryHeap> NativeQueryHeap => ToComPtr(nativeQueryHeap);

        /// <summary>
        ///   Whether Queries were written since the last read-back was queued.
        /// </summary>
        internal bool WrittenSinceReadback;

        // The queued read-back of the Queries data into readbackBuffer, until TryGetData sees it completed
        private bool readbackQueued;
        private GpuSyncPoint readbackSyncPoint;

        /// <summary>
        ///   Attempts to retrieve data from the in-flight GPU queries.
        /// </summary>
        /// <param name="dataArray">
        ///   An array of <see langword="long"/> values to be populated with the retrieved data. The array must have a length
        ///   equal to the number of queries performed (<see cref="QueryCount"/>).
        /// </param>
        /// <returns><see langword="true"/> if all data queries succeed; otherwise, <see langword="false"/>.</returns>
        /// <remarks>
        ///   This method tries to perform reads for the multiple GPU queries in the pool and populates the provided array
        ///   with the results. If any query fails, the method returns <see langword="false"/> and the array may contain
        ///   partial or uninitialized data.
        /// </remarks>
        public unsafe bool TryGetData(long[] dataArray)
        {
            HResult result;

            if (readbackQueued)
            {
                if (!readbackSyncPoint.IsCompleted)
                    return false;

                // The Queries written after the read-back was queued count as read too: there is one read-back at a time
                readbackQueued = false;
                WrittenSinceReadback = false;
            }

            // Nothing written since the last read-back: return its data
            if (!WrittenSinceReadback)
            {
                Silk.NET.Direct3D12.Range range = default;
                void* mappedData = null;

                result = readbackBuffer->Map(Subresource: 0, in range, ref mappedData);

                if (result.IsFailure)
                    result.Throw();

                ref var destData = ref dataArray.AsSpan().Cast<long, byte>().GetReference();
                ref var srcData = ref Unsafe.AsRef<byte>(mappedData);

                MemoryUtilities.CopyWithAlignmentFallback(ref destData, ref srcData, (uint) QueryCount * sizeof(long));

                readbackBuffer->Unmap(Subresource: 0, pWrittenRange: in range);
                return true;
            }

            // Queue the readback once: more readbacks would still use the Query Heap after the first one completes,
            // when the pool is written again or released.
            // On the graphics queue: a copy queue only resolves the timestamps of its own query heaps (CopyQueueTimestamp)
            var queue = GraphicsDevice.GraphicsQueue;
            lock (queue.Lock)
            {
                var commandList = GraphicsDevice.BeginInternalCommandList(queue.Fence.NextFenceValue);

                commandList->ResolveQueryData(nativeQueryHeap, Silk.NET.Direct3D12.QueryType.Timestamp,
                                              StartIndex: 0, (uint) QueryCount, readbackBuffer, AlignedDestinationBufferOffset: 0);

                result = commandList->Close();

                if (result.IsFailure)
                    result.Throw();

                readbackSyncPoint = queue.Execute((ID3D12CommandList*) commandList);
                readbackQueued = true;
            }

            return false;
        }

        /// <summary>
        ///   Implementation in Direct3D 12 that recreates the queries in the pool.
        /// </summary>
        /// <exception cref="NotImplementedException">
        ///   Only GPU queries of type <see cref="QueryType.Timestamp"/> are supported.
        /// </exception>
        private unsafe partial void Recreate()
        {
            var description = new QueryHeapDesc
            {
                Count = (uint) QueryCount,
                Type = QueryType switch
                {
                    QueryType.Timestamp => QueryHeapType.Timestamp,

                    _ => throw new NotImplementedException($"Query type {QueryType} not supported")
                }
            };

            HResult result = NativeDevice.CreateQueryHeap(in description, out ComPtr<ID3D12QueryHeap> queryHeap);

            if (result.IsFailure)
                result.Throw();

            nativeQueryHeap = queryHeap;

            var readbackBufferDesc = new ResourceDesc
            {
                Dimension = ResourceDimension.Buffer,
                Width = (uint) QueryCount * sizeof(long),
                Height = 1,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Alignment = 0,

                SampleDesc = { Count = 1, Quality = 0 },

                Format = Format.FormatUnknown,
                Layout = TextureLayout.LayoutRowMajor,
                Flags = ResourceFlags.None
            };

            var heap = new HeapProperties { Type = HeapType.Readback };
            result = NativeDevice.CreateCommittedResource(in heap, HeapFlags.None, in readbackBufferDesc, ResourceStates.CopyDest,
                                                          pOptimizedClearValue: null, out ComPtr<ID3D12Resource> resource);
            if (result.IsFailure)
                result.Throw();

            readbackBuffer = resource;

            WrittenSinceReadback = false;
            readbackQueued = false;
            readbackSyncPoint = default;
        }

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            // The frames in flight may still write the queries and read them back
            if (immediately)
            {
                if (nativeQueryHeap is not null)
                    GraphicsDevice.GraphicsQueue.Fence.LastSignaled.WaitUntracked();

                SafeRelease(ref nativeQueryHeap);
                SafeRelease(ref readbackBuffer);
            }
            else
            {
                var frame = GraphicsDevice.Frames.CurrentFrame;
                if (nativeQueryHeap is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(frame, ToComPtr(nativeQueryHeap));
                if (readbackBuffer is not null)
                    GraphicsDevice.FrameTemporaryResources.Enqueue(frame, ToComPtr(readbackBuffer));
                nativeQueryHeap = null;
                readbackBuffer = null;
            }

            base.OnDestroyed(immediately);
        }
    }
}

#endif
