// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using Vortice.Vulkan;

namespace Stride.Graphics;

internal sealed partial class UploadBuffer
{
    /// <summary>
    ///   Gets the native buffer.
    /// </summary>
    public VkBuffer Buffer { get; init; }

    /// <summary>
    ///   Gets the host-visible, host-coherent memory of <see cref="Buffer"/>.
    /// </summary>
    public VkDeviceMemory Memory { get; init; }
}

internal sealed unsafe partial class UploadBufferPool
{
    protected override UploadBuffer CreateBuffer(int size)
    {
        var api = device.NativeDeviceApi;
        var bufferCreateInfo = new VkBufferCreateInfo
        {
            sType = VkStructureType.BufferCreateInfo,
            size = (ulong) size,
            flags = VkBufferCreateFlags.None,
            usage = VkBufferUsageFlags.TransferSrc,
        };

        // The uploads and the command lists read it: shared by their queue families, without ownership transfers
        var queueFamilyIndices = stackalloc uint[] { device.GraphicsQueue.FamilyIndex, device.CopyQueue.FamilyIndex };
        if (device.CopyQueue.FamilyIndex != device.GraphicsQueue.FamilyIndex)
        {
            bufferCreateInfo.sharingMode = VkSharingMode.Concurrent;
            bufferCreateInfo.queueFamilyIndexCount = 2;
            bufferCreateInfo.pQueueFamilyIndices = queueFamilyIndices;
        }
        device.CheckResult(api.vkCreateBuffer(&bufferCreateInfo, null, out var buffer));

        api.vkGetBufferMemoryRequirements(buffer, out var memoryRequirements);
        var allocateInfo = new VkMemoryAllocateInfo
        {
            sType = VkStructureType.MemoryAllocateInfo,
            allocationSize = memoryRequirements.size,
            // Vulkan guarantees that a buffer can take host-visible, coherent memory
            memoryTypeIndex = device.FindMemoryTypeIndex(memoryRequirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };

        void* mappedAddress = null;
        var result = api.vkAllocateMemory(&allocateInfo, null, out var memory);
        if (result == VkResult.Success)
        {
            result = api.vkBindBufferMemory(buffer, memory, 0);
            if (result == VkResult.Success)
                result = api.vkMapMemory(memory, 0, (ulong) size, VkMemoryMapFlags.None, &mappedAddress);
            if (result != VkResult.Success)
                api.vkFreeMemory(memory, null);
        }
        if (result != VkResult.Success)
        {
            // Nothing is left of the failed buffer; out of memory throws an OutOfMemoryException
            api.vkDestroyBuffer(buffer, null);
            device.CheckResult(result);
        }

        return new UploadBuffer { Buffer = buffer, Memory = memory, MappedAddress = (nint) mappedAddress, Size = size };
    }

    protected override void DestroyBuffer(UploadBuffer buffer)
    {
        // Freeing the memory unmaps it
        device.NativeDeviceApi.vkDestroyBuffer(buffer.Buffer, null);
        device.NativeDeviceApi.vkFreeMemory(buffer.Memory, null);
    }
}

#endif
