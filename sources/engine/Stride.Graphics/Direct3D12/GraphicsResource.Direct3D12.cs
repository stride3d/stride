// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System.Threading;

using Silk.NET.Direct3D12;

namespace Stride.Graphics
{
    public abstract partial class GraphicsResource
    {
        /// <summary>
        ///   The sync point of the last submitted GPU write to the resource (its initial data, or a <see cref="CommandList.Copy(GraphicsResource, GraphicsResource)"/>
        ///   to a staging resource). CPU access waits for it.
        /// </summary>
        /// <remarks>
        ///   The submission of the graphics queue that first writes or reads the resource waits for its upload, so the last
        ///   submitted write completes after the others. It is set under <see cref="CommandQueue.Lock"/> of the queue, in
        ///   submission order. A CPU access reads it without a lock, so only once no write can change it: the upload is
        ///   submitted (see <see cref="PendingUpload.IsSubmitted"/>, set after it), or the Command Lists that write the
        ///   resource were submitted by the thread that reads it.
        /// </remarks>
        internal GpuSyncPoint WriteSyncPoint;
        /// <summary>
        /// Command list which updated the resource (i.e. <see cref="CommandList.Copy(GraphicsResource, GraphicsResource)"/>) before it has been submitted. Its submission sets <see cref="WriteSyncPoint"/>.
        /// </summary>
        internal CommandList UpdatingCommandList;

        /// <summary>
        ///   Counts how many times the resource was recreated, so a Descriptor written from it can tell it is out of date.
        /// </summary>
        internal int RenameVersion { get; private set; }

        /// <summary>
        ///   Marks the resource as recreated, so the Descriptors written from it are rewritten before they are used again.
        /// </summary>
        internal void MarkRecreated()
        {
            RenameVersion++;
            Interlocked.Increment(ref GraphicsDevice.DescriptorRecreateCount);
        }

        /// <summary>
        ///   A handle to the CPU-accessible Shader Resource View (SRV) Descriptor.
        /// </summary>
        internal CpuDescriptorHandle NativeShaderResourceView;
        /// <summary>
        ///   A handle to the CPU-accessible Unordered Access View (UAV) Descriptor.
        /// </summary>
        internal CpuDescriptorHandle NativeUnorderedAccessView;

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            // Before the release, which can run on a streaming thread: a Descriptor Set written from now on gets a null view
            NativeShaderResourceView = default;
            NativeUnorderedAccessView = default;

            base.OnDestroyed(immediately);
        }

        /// <inheritdoc/>
        internal override void SwapInternal(GraphicsResourceBase other)
        {
            var otherResource = (GraphicsResource)other;

            base.SwapInternal(other);

            (WriteSyncPoint, otherResource.WriteSyncPoint)                       = (otherResource.WriteSyncPoint, WriteSyncPoint);
            SwapPendingUpload(otherResource);
            (UpdatingCommandList, otherResource.UpdatingCommandList)             = (otherResource.UpdatingCommandList, UpdatingCommandList);
            (NativeShaderResourceView, otherResource.NativeShaderResourceView)   = (otherResource.NativeShaderResourceView, NativeShaderResourceView);
            (NativeUnorderedAccessView, otherResource.NativeUnorderedAccessView) = (otherResource.NativeUnorderedAccessView, NativeUnorderedAccessView);
            (IsHostVisibleHeap, otherResource.IsHostVisibleHeap)                 = (otherResource.IsHostVisibleHeap, IsHostVisibleHeap);
            (LayoutTracker, otherResource.LayoutTracker)                         = (otherResource.LayoutTracker, LayoutTracker);
            (SubmittedLayouts, otherResource.SubmittedLayouts)                   = (otherResource.SubmittedLayouts, SubmittedLayouts);
        }
    }
}

#endif
