// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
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
        ///   The copies and the command lists run on the same queue, so the last submitted write completes after the others.
        ///   It is set under <see cref="GraphicsDevice.QueueLock"/>, in submission order.
        /// </remarks>
        internal GpuSyncPoint WriteSyncPoint;
        /// <summary>
        /// Command list which updated the resource (i.e. <see cref="CommandList.Copy(GraphicsResource, GraphicsResource)"/>) before it has been submitted. Its submission sets <see cref="WriteSyncPoint"/>.
        /// </summary>
        internal CommandList UpdatingCommandList;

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
            // A staging texture has a buffer instead of an image.
            var (objectType, objectHandle) = this switch
            {
                Texture { ParentTexture: null } texture when texture.NativeImage != VkImage.Null => (VkObjectType.Image, texture.NativeImage.Handle),
                Texture { ParentTexture: null } texture when texture.NativeBuffer != VkBuffer.Null => (VkObjectType.Buffer, texture.NativeBuffer.Handle),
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
                GraphicsDevice.NativeInstanceApi.vkSetDebugUtilsObjectNameEXT(GraphicsDevice.NativeDevice, &nameInfo);
            }
        }

        protected unsafe void AllocateMemory(VkMemoryPropertyFlags memoryProperties, VkMemoryRequirements memoryRequirements)
        {
            if (NativeMemory != VkDeviceMemory.Null)
                return;

            if (memoryRequirements.size == 0)
                return;

            var allocateInfo = new VkMemoryAllocateInfo
            {
                sType = VkStructureType.MemoryAllocateInfo,
                allocationSize = memoryRequirements.size,
            };

            GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceMemoryProperties(GraphicsDevice.NativePhysicalDevice, out var physicalDeviceMemoryProperties);
            var typeBits = memoryRequirements.memoryTypeBits;
            for (uint i = 0; i < physicalDeviceMemoryProperties.memoryTypeCount; i++)
            {
                if ((typeBits & 1) == 1)
                {
                    // Type is available, does it match user properties?
                    var memoryType = *(&physicalDeviceMemoryProperties.memoryTypes[0] + i);
                    if ((memoryType.propertyFlags & memoryProperties) == memoryProperties)
                    {
                        allocateInfo.memoryTypeIndex = i;
                        break;
                    }
                }
                typeBits >>= 1;
            }

            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkAllocateMemory(GraphicsDevice.NativeDevice, &allocateInfo, null, out NativeMemory));
        }

        /// <inheritdoc/>
        internal override void SwapInternal(GraphicsResourceBase other)
        {
            var otherResource = (GraphicsResource)other;

            base.SwapInternal(other);

            (WriteSyncPoint, otherResource.WriteSyncPoint)                     = (otherResource.WriteSyncPoint, WriteSyncPoint);
            (UpdatingCommandList, otherResource.UpdatingCommandList)           = (otherResource.UpdatingCommandList, UpdatingCommandList);
            (NativeMemory, otherResource.NativeMemory)                         = (otherResource.NativeMemory, NativeMemory);
            (NativePipelineStageMask, otherResource.NativePipelineStageMask)   = (otherResource.NativePipelineStageMask, NativePipelineStageMask);
            (IsHostVisibleHeap, otherResource.IsHostVisibleHeap)               = (otherResource.IsHostVisibleHeap, IsHostVisibleHeap);
            (LayoutTracker, otherResource.LayoutTracker)                       = (otherResource.LayoutTracker, LayoutTracker);
            (SubmittedLayouts, otherResource.SubmittedLayouts)                 = (otherResource.SubmittedLayouts, SubmittedLayouts);
        }
    }
}

#endif
