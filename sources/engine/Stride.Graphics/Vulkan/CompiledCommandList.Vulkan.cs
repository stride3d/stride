// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System.Collections.Generic;
using Vortice.Vulkan;

namespace Stride.Graphics
{
    public partial struct CompiledCommandList
    {
        internal CommandList Builder;

    /// <summary>
    ///   Identifies the recording among the recordings of the device (<see cref="CommandList.CommandListId"/>); never 0.
    /// </summary>
    internal long RecordingId;
        internal VkCommandBuffer NativeCommandBuffer;
        internal List<VkDescriptorPool> DescriptorPools;
        internal List<GraphicsResource> ReadbackResources;
        internal List<QueryPool> QueryPools;
        internal List<RecordedTransition> RecordedTransitions;
        internal List<PendingUpload> UploadUses;
        internal List<UploadBuffer> UploadBuffers;
    }
}
#endif
