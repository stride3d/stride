// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Threading;

using Stride.Core.Threading;

namespace Stride.Graphics;

/// <summary>
///   An upload of a Graphics Resource that the graphics queue has not taken over yet (see <see cref="ResourceUploader"/>).
/// </summary>
/// <remarks>
///   The first submission of the graphics queue that uses the resource takes the upload over: it waits for it on the GPU
///   and moves the native resource into the layout and the queue family the Command Lists expect. An upload is never
///   dropped: Command Lists recorded earlier may use its native resource until the end of the frame.
/// </remarks>
internal sealed partial class PendingUpload
{
    /// <summary>
    ///   The resource the upload writes. A swap of the native resources moves the upload to the other resource.
    /// </summary>
    public GraphicsResource Owner;

    /// <summary>
    ///   The sync point of the submission of the upload, once <see cref="IsSubmitted"/>.
    /// </summary>
    public GpuSyncPoint SyncPoint;

    /// <summary>
    ///   Whether the upload was submitted. Until then it is in the batch that <see cref="ResourceUploader"/> records.
    /// </summary>
    /// <remarks>
    ///   Written last with <see cref="Volatile.Write{T}(ref T, T)"/>, under the lock of the graphics queue: after
    ///   <see cref="SyncPoint"/>, the <see cref="GraphicsResource.WriteSyncPoint"/> of <see cref="Owner"/>, and the list of
    ///   the uploads the graphics queue takes over. A thread that reads it without a lock, such as
    ///   <see cref="GraphicsResource.IsUploadComplete"/>, and sees <see langword="true"/> reads those after it.
    /// </remarks>
    public bool IsSubmitted;

    /// <summary>
    ///   Whether the graphics queue took the upload over.
    /// </summary>
    public bool IsTakenOver;

    /// <summary>
    ///   Whether <see cref="Owner"/> no longer has the native resource the upload writes, because it was destroyed or
    ///   recreated. The next submission of the graphics queue, or the end of the frame, takes the upload over.
    /// </summary>
    public bool IsOrphaned;
}

public partial class GraphicsDevice
{
    /// <summary>
    ///   Whether the devices created from now on upload the initial data of the resources on a queue of their own when the
    ///   GPU has one, rather than on the graphics queue. The environment variable <c>STRIDE_GRAPHICS_COPY_QUEUE=0</c> turns it off.
    /// </summary>
    internal static bool UseCopyQueue = Environment.GetEnvironmentVariable("STRIDE_GRAPHICS_COPY_QUEUE") != "0";

    /// <summary>
    ///   Concurrent pool for lists of the pending uploads a Command List uses.
    /// </summary>
    internal readonly ConcurrentPool<List<PendingUpload>> PendingUploadLists = new(() => []);
}

public abstract partial class GraphicsResource
{
    private PendingUpload pendingUpload;

    /// <summary>
    ///   Gets or sets the upload of the native resource that the graphics queue has not taken over yet, or <see langword="null"/>.
    ///   A Texture View has the upload of its parent Texture.
    /// </summary>
    internal PendingUpload PendingUpload
    {
        get => this is Texture { ParentTexture: { } parent } ? parent.pendingUpload : pendingUpload;
        set
        {
            if (this is Texture { ParentTexture: { } parent })
                parent.pendingUpload = value;
            else
                pendingUpload = value;
        }
    }

    /// <summary>
    ///   Gets a value indicating whether the graphics queue can use the resource without waiting for its initial upload:
    ///   there is none, it completed, or it was submitted on the graphics queue itself, which runs its submissions in order.
    ///   An upload still in the batch being recorded is not complete. Neither waits nor submits the batch.
    /// </summary>
    internal bool IsUploadComplete
    {
        get
        {
            if (PendingUpload is not { } upload)
                return true;
            if (!Volatile.Read(ref upload.IsSubmitted))
                return false;
            return upload.SyncPoint.Fence == GraphicsDevice.GraphicsQueue.Fence || upload.SyncPoint.IsCompleted;
        }
    }

    /// <summary>
    ///   Leaves the upload of the native resource, if any, to the graphics queue: the resource itself, not the parent of a
    ///   View, is destroyed or gets a new native resource.
    /// </summary>
    /// <remarks>
    ///   The upload is submitted first, if it was not. The native resource is released once the current frame completes,
    ///   and the frame covers the copies submitted before it ends: a background upload would otherwise wait for the
    ///   upload budget of later frames and write the resource after its release.
    /// </remarks>
    internal void OrphanPendingUpload()
    {
        if (pendingUpload is { } upload)
        {
            if (!Volatile.Read(ref upload.IsSubmitted))
                GraphicsDevice.Uploader.SubmitUploadOf(this);
            Volatile.Write(ref upload.IsOrphaned, true);
            pendingUpload = null;
        }
    }

    /// <summary>
    ///   Swaps the pending uploads with another resource, along with the native resources they write.
    /// </summary>
    private void SwapPendingUpload(GraphicsResource other)
    {
        (pendingUpload, other.pendingUpload) = (other.pendingUpload, pendingUpload);

        if (pendingUpload is not null)
            pendingUpload.Owner = this;
        if (other.pendingUpload is not null)
            other.pendingUpload.Owner = other;
    }

    /// <summary>
    ///   Adds the pending upload of a resource a Command List uses, if it has one, to the uploads its submission takes over.
    /// </summary>
    internal static void TrackUpload(List<PendingUpload> uses, GraphicsResource resource)
    {
        if (resource?.PendingUpload is { } upload)
            uses.Add(upload);
    }
}

#else

namespace Stride.Graphics;

public abstract partial class GraphicsResource
{
    /// <summary>
    ///   Gets a value indicating whether the graphics queue can use the resource without waiting for its initial upload:
    ///   always, as this graphics API uploads the initial data when it creates the resource.
    /// </summary>
    internal bool IsUploadComplete => true;
}

#endif
