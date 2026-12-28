// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System.Collections.Generic;

using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;

namespace Stride.Graphics;

/// <summary>
///   A thread-safe queue of COM resources awaiting deferred release once a GPU fence value, or a frame, has been reached.
/// </summary>
/// <remarks>
///   One queue holds one kind of key: fence values or frames.
/// </remarks>
internal struct DeferredReleaseQueue
{
    private readonly Queue<(ulong Key, object Resource)> queue;

    public DeferredReleaseQueue()
    {
        queue = new();
    }

    /// <summary>
    ///   Enqueues a resource for deferred release after the specified fence value or frame is reached.
    /// </summary>
    public void Enqueue(ulong key, object resource)
    {
        lock (queue)
            queue.Enqueue((key, resource));
    }

    /// <summary>
    ///   Releases all resources whose fence value has been reached.
    /// </summary>
    public void ReleaseCompleted(GraphicsDevice.FenceHelper fence)
    {
        lock (queue)
        {
            while (queue.Count > 0 && fence.IsFenceCompleteInternal(queue.Peek().Key))
            {
                ReleaseResource(queue.Dequeue().Resource);
            }
        }
    }

    /// <summary>
    ///   Releases all resources whose frame the GPU has completed.
    /// </summary>
    public void ReleaseCompleted(FrameTimeline frames)
    {
        lock (queue)
        {
            while (queue.Count > 0 && frames.IsCompleted(queue.Peek().Key))
            {
                ReleaseResource(queue.Dequeue().Resource);
            }
        }
    }

    /// <summary>
    ///   Releases all remaining resources regardless of fence state. Used during device shutdown.
    /// </summary>
    public void ReleaseAll()
    {
        lock (queue)
        {
            while (queue.Count > 0)
            {
                ReleaseResource(queue.Dequeue().Resource);
            }
        }
    }

    private static void ReleaseResource(object resource)
    {
        if (resource is ComPtr<ID3D12Resource> comPtr)
        {
            comPtr.Release();
        }
        else if (resource is ComPtr<ID3D12PipelineState> pipelineState)
        {
            pipelineState.Release();
        }
        else if (resource is ComPtr<ID3D12RootSignature> rootSignature)
        {
            rootSignature.Release();
        }
        else if (resource is ComPtr<ID3D12QueryHeap> queryHeap)
        {
            queryHeap.Release();
        }
        else if (resource is GraphicsResourceLink resourceLink)
        {
            resourceLink.ReferenceCount--;
        }
    }
}

#endif
