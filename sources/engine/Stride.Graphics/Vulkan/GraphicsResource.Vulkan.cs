// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Text;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Stride.Graphics
{
    /// <summary>
    /// GraphicsResource class
    /// </summary>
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
        ///   The recording (<see cref="CompiledCommandList.RecordingId"/>) that copies into the resource and has not been
        ///   executed yet, or 0. Its execution sets <see cref="WriteSyncPoint"/> and clears it.
        /// </summary>
        internal long UpdatingRecording;

        /// <summary>
        ///   Whether the resource is in host-visible memory, which the CPU maps and writes directly. Set at creation.
        /// </summary>
        internal bool IsHostVisibleHeap;

        /// <summary>
        ///   ID of the command list that last recorded a barrier transition for this resource.
        ///   Used to detect when a resource is first used on a different command list, in which
        ///   case the barrier must be re-issued even if the layout already matches.
        /// </summary>
        internal int LastBarrierCommandListId;

        internal VkDeviceMemory NativeMemory;

        private VkPipelineStageFlags nativePipelineStageMask;

        // A Texture View has no state of its own: this is its parent Texture's
        internal VkPipelineStageFlags NativePipelineStageMask
        {
            get => this is Texture { ParentTexture: { } parent } ? parent.nativePipelineStageMask : nativePipelineStageMask;
            set
            {
                if (this is Texture { ParentTexture: { } parent })
                    parent.nativePipelineStageMask = value;
                else
                    nativePipelineStageMask = value;
            }
        }

        protected override void OnNameChanged()
        {
            base.OnNameChanged();
            SetDebugName();
        }

        /// <summary>
        /// Gives the resource's name to its native image or buffer, where the validation layer and debuggers read it.
        /// </summary>
        internal unsafe void SetDebugName()
        {
            if (GraphicsDevice is not { IsProfilingSupported: true } || string.IsNullOrEmpty(Name))
                return;

            // A texture view shares its parent's image: naming it would rename the parent.
            var (objectType, objectHandle) = this switch
            {
                Texture { ParentTexture: null } texture when texture.NativeImage != VkImage.Null => (VkObjectType.Image, texture.NativeImage.Handle),
                Buffer buffer when buffer.NativeBuffer != VkBuffer.Null => (VkObjectType.Buffer, buffer.NativeBuffer.Handle),
                _ => (VkObjectType.Unknown, 0UL),
            };
            if (objectHandle == 0)
                return;

            var name = Encoding.UTF8.GetBytes(Name + "\0");
            fixed (byte* namePointer = name)
            {
                var nameInfo = new VkDebugUtilsObjectNameInfoEXT
                {
                    sType = VkStructureType.DebugUtilsObjectNameInfoEXT,
                    objectType = objectType,
                    objectHandle = objectHandle,
                    pObjectName = namePointer,
                };
                var instanceApi = GraphicsDevice.NativeInstanceApi;
                lock (GraphicsAdapterFactory.LoaderLock)
                    instanceApi.vkSetDebugUtilsObjectNameEXT(GraphicsDevice.NativeDevice, &nameInfo);
            }
        }

        /// <summary>
        /// Allocates the native memory of the resource, of the first memory type with <paramref name="memoryProperties"/>,
        /// preferring one that also has <paramref name="preferredProperties"/>.
        /// </summary>
        protected unsafe void AllocateMemory(VkMemoryPropertyFlags memoryProperties, VkMemoryRequirements memoryRequirements, VkMemoryPropertyFlags preferredProperties = VkMemoryPropertyFlags.None)
        {
            if (NativeMemory != VkDeviceMemory.Null)
                return;

            if (memoryRequirements.size == 0)
                return;

            var allocateInfo = new VkMemoryAllocateInfo
            {
                sType = VkStructureType.MemoryAllocateInfo,
                allocationSize = memoryRequirements.size,
                memoryTypeIndex = GraphicsDevice.FindMemoryTypeIndex(memoryRequirements.memoryTypeBits, memoryProperties, preferredProperties),
            };

            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkAllocateMemory(&allocateInfo, null, out NativeMemory));
        }

        /// <inheritdoc/>
        internal override void SwapInternal(GraphicsResourceBase other)
        {
            var otherResource = (GraphicsResource)other;

            base.SwapInternal(other);

            (WriteSyncPoint, otherResource.WriteSyncPoint)                     = (otherResource.WriteSyncPoint, WriteSyncPoint);
            SwapPendingUpload(otherResource);
            (UpdatingRecording, otherResource.UpdatingRecording)             = (otherResource.UpdatingRecording, UpdatingRecording);
            (NativeMemory, otherResource.NativeMemory)                         = (otherResource.NativeMemory, NativeMemory);
            (NativePipelineStageMask, otherResource.NativePipelineStageMask)   = (otherResource.NativePipelineStageMask, NativePipelineStageMask);
            (IsHostVisibleHeap, otherResource.IsHostVisibleHeap)               = (otherResource.IsHostVisibleHeap, IsHostVisibleHeap);
            (LayoutTracker, otherResource.LayoutTracker)                       = (otherResource.LayoutTracker, LayoutTracker);
            (SubmittedLayouts, otherResource.SubmittedLayouts)                 = (otherResource.SubmittedLayouts, SubmittedLayouts);
        }
    }
}

#endif
