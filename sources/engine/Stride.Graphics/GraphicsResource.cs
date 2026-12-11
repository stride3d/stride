// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Threading;

namespace Stride.Graphics
{
    /// <summary>
    ///   Represents an abstract resource that depends on a <see cref="GraphicsDevice"/>.
    /// </summary>
    public abstract partial class GraphicsResource : GraphicsResourceBase
    {
        private SubresourceLayoutTracker layoutTracker;
        private readonly Lock layoutTrackerLock = new();

        /// <summary>
        ///   Tracks the layout of this resource's subresources for cross-platform barrier transitions.
        ///   A Texture View has no state of its own: this is its parent Texture's tracker.
        /// </summary>
        internal ref SubresourceLayoutTracker LayoutTracker
        {
            get
            {
                if (this is Texture { ParentTexture: { } parent })
                    return ref parent.layoutTracker;
                return ref layoutTracker;
            }
        }

        /// <summary>
        ///   Returns an independent copy of the shared layout tracker, taken while no other thread updates it.
        /// </summary>
        internal SubresourceLayoutTracker CloneLayoutTracker()
        {
            var owner = this is Texture { ParentTexture: { } parent } ? parent : this;
            lock (owner.layoutTrackerLock)
                return owner.layoutTracker.Clone();
        }

        /// <summary>
        ///   Replaces the shared layout tracker with a copy of <paramref name="tracker"/>, while no other thread reads it.
        /// </summary>
        internal void StoreLayoutTracker(in SubresourceLayoutTracker tracker)
        {
            var owner = this is Texture { ParentTexture: { } parent } ? parent : this;
            lock (owner.layoutTrackerLock)
                owner.layoutTracker = tracker.Clone();
        }

        /// <summary>
        ///   The layout the command lists submitted so far left each subresource in (<see langword="null"/> while unknown),
        ///   read and written under the queue lock. See <see cref="SubmittedLayoutReplay"/>.
        /// </summary>
        internal SubmittedSubresourceLayouts SubmittedLayouts;

        /// <summary>
        ///   Whether this resource lives on a CPU-visible heap (Upload / Readback on D3D12, host-visible
        ///   memory on Vulkan). The native resource state on such heaps is a fixed lifetime property
        ///   (D3D12: <c>GENERIC_READ</c> or <c>COPY_DEST</c>; Vulkan: no layout transitions needed for
        ///   buffers, and staging textures are handled separately). Barrier code must skip these.
        ///   Set once at resource creation — do not flip at runtime.
        /// </summary>
        internal bool IsHostVisibleHeap;

        /// <summary>
        ///   Initializes a new instance of the <see cref="GraphicsResource"/> class.
        /// </summary>
        protected GraphicsResource() { }

        /// <summary>
        ///   Initializes a new instance of the <see cref="GraphicsResource"/> class attached to a graphics device.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/> this resource belongs to.</param>
        protected GraphicsResource(GraphicsDevice device) : base(device) { }

        /// <summary>
        ///   Initializes a new instance of the <see cref="GraphicsResource"/> class attached to a graphics device.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/> this resource belongs to.</param>
        /// <param name="name">
        ///   A string to use as a name for identifying the resource. Useful when debugging.
        ///   Specify <see langword="null"/> to use the type's name instead.
        /// </param>
        protected GraphicsResource(GraphicsDevice device, string? name) : base(device, name) { }
    }
}
