// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Stride.Core;
using Stride.Core.Threading;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Stride.Graphics
{
    public partial class GraphicsDevice
    {
        /// <summary>
        ///   Counter for generating unique command list IDs. Incremented atomically on each CommandList.Reset.
        /// </summary>
        internal int NextCommandListId;

        internal int ConstantBufferDataPlacementAlignment;

        internal readonly ConcurrentPool<List<VkDescriptorPool>> DescriptorPoolLists = new ConcurrentPool<List<VkDescriptorPool>>(() => new List<VkDescriptorPool>());
        internal readonly ConcurrentPool<List<GraphicsResource>> StagingResourceLists = new ConcurrentPool<List<GraphicsResource>>(() => new List<GraphicsResource>());
        internal readonly ConcurrentPool<List<QueryPool>> QueryPoolLists = new ConcurrentPool<List<QueryPool>>(() => new List<QueryPool>());
        internal readonly ConcurrentPool<List<RecordedTransition>> RecordedTransitionLists = new ConcurrentPool<List<RecordedTransition>>(() => new List<RecordedTransition>());

        private const GraphicsPlatform GraphicPlatform = GraphicsPlatform.Vulkan;
        internal GraphicsProfile RequestedProfile;

        /// <summary>
        ///   The core features enabled on the logical device. Only these may be used, whatever the physical device offers.
        /// </summary>
        internal VkPhysicalDeviceFeatures EnabledFeatures;

        /// <summary>
        ///   The pipeline stages that run shaders: vertex, fragment and compute, and tessellation and geometry when their
        ///   features are enabled. A barrier on a resource that shaders access waits for, or blocks, all of them.
        /// </summary>
        internal VkPipelineStageFlags ShaderStages;

        private bool simulateReset = false;
        // Set by the first VK_ERROR_DEVICE_LOST: Vulkan has no query for it, a lost device only answers that to its calls
        private bool deviceLost;
        private string rendererName;

        private bool serializeImageCreation;
        private readonly Lock imageCreationLock = new();

        // The instance-level VK_EXT_debug_utils messenger doesn't know which device a validation
        // message belongs to, so we keep a single weak reference and route through it. Stride
        // typically runs one device; multi-device debugging would need per-device messengers.
        internal static GraphicsDevice DebugMessengerDevice;

        private VkDevice nativeDevice;
        private VkDeviceApi nativeDeviceApi;

        /// <summary>
        ///   The pipeline cache every pipeline of the device is built through; <see cref="MergePipelineCache"/> adds
        ///   the pipelines of an earlier run to it.
        /// </summary>
        internal VkPipelineCache NativePipelineCache;

        /// <summary>
        ///   The queue that runs the command lists and the presents.
        /// </summary>
        internal CommandQueue GraphicsQueue;

        /// <summary>
        ///   Whether the device can export memory and semaphores as POSIX file descriptors (<see cref="ExportableTexture"/>).
        /// </summary>
        internal bool HasExternalObjectsSupport;

        /// <summary>
        ///   The queue the initial data of the Graphics Resources is uploaded on: a queue of a transfer-only family, or
        ///   <see cref="GraphicsQueue"/> when the GPU has none or <see cref="UseCopyQueue"/> is off.
        /// </summary>
        internal CommandQueue CopyQueue;

        /// <summary>
        ///   Records the initial data of the Graphics Resources and submits it in batches on <see cref="CopyQueue"/>.
        /// </summary>
        internal ResourceUploader Uploader;

        // Command buffers that move subresources into the layouts the next command buffer assumed (see SubmittedLayoutReplay)
        private CommandBufferPool layoutCorrectionCommandBuffers;
        private readonly List<RecordedTransition> layoutCorrections = new();
        private readonly List<VkImageMemoryBarrier2> layoutCorrectionBarriers = new();
        private readonly List<List<PendingUpload>> submittedUploadUses = new();
        private NativeResourceCollector nativeResourceCollector;
        private GraphicsResourceLinkCollector graphicsResourceLinkCollector;

        // Buffers that hold retired native allocations, so that the idle ones are trimmed once per frame
        private readonly HashSet<Buffer> buffersWithRetiredAllocations = new();
        private readonly List<Buffer> buffersToTrim = new();

        private VkBuffer nativeUploadBuffer;
        private VkDeviceMemory nativeUploadBufferMemory;
        private IntPtr nativeUploadBufferStart;
        private int nativeUploadBufferSize;
        private int nativeUploadBufferOffset;
        private UploadBufferLease nativeUploadBufferLease;   // The callers still writing the current upload buffer
        private object nativeUploadBufferLock = new();

        /// <summary>
        ///   The frames of the device, which end at sync points of <see cref="GraphicsQueue"/> and <see cref="CopyQueue"/>.
        /// </summary>
        internal readonly FrameTimeline Frames = new();

        internal HeapPool DescriptorPools;
        internal const uint MaxDescriptorSetCount = 256;
        internal readonly uint[] MaxDescriptorTypeCounts =
        [
            256, // Sampler
            0, // CombinedImageSampler
            512, // SampledImage
            64, // StorageImage
            64, // UniformTexelBuffer
            64, // StorageTexelBuffer
            512, // UniformBuffer
            64, // StorageBuffer
            0, // UniformBufferDynamic
            0, // StorageBufferDynamic
            0 // InputAttachment
        ];

        internal Buffer EmptyTexelBufferInt, EmptyTexelBufferFloat;
        internal Texture EmptyTexture;

        internal VkPhysicalDevice NativePhysicalDevice => Adapter.GetPhysicalDevice(IsDebugMode);

        internal VkInstance NativeInstance => GraphicsAdapterFactory.GetInstance(IsDebugMode).NativeInstance;
        internal VkInstanceApi NativeInstanceApi => GraphicsAdapterFactory.GetInstance(IsDebugMode).NativeInstanceApi;

        private readonly Dictionary<PixelFormat, PixelFormat> supportedDepthStencilFormats = new();

        /// <summary>
        ///   Gets the depth-stencil format the device will really use for <paramref name="format"/>.
        /// </summary>
        /// <remarks>
        ///   Vulkan guarantees only that one of <c>D24_UNORM_S8_UINT</c> or <c>D32_SFLOAT_S8_UINT</c> is supported as a
        ///   depth-stencil attachment, so a requested format may be substituted. The answer depends only on the physical
        ///   device, so it is resolved once and cached. Formats without a stencil are returned unchanged.
        /// </remarks>
        internal PixelFormat GetSupportedDepthStencilFormat(PixelFormat format)
        {
            lock (supportedDepthStencilFormats)
            {
                if (supportedDepthStencilFormats.TryGetValue(format, out var supported))
                    return supported;

                supported = format;
                if (format is PixelFormat.D24_UNorm_S8_UInt or PixelFormat.D32_Float_S8X24_UInt)
                {
                    // The requested one first, so a device that supports it keeps it
                    foreach (var candidate in new[] { format, PixelFormat.D32_Float_S8X24_UInt, PixelFormat.D24_UNorm_S8_UInt })
                    {
                        NativeInstanceApi.vkGetPhysicalDeviceFormatProperties(NativePhysicalDevice, VulkanConvertExtensions.ConvertPixelFormat(candidate), out var formatProperties);
                        if ((formatProperties.optimalTilingFeatures & VkFormatFeatureFlags.DepthStencilAttachment) != 0)
                        {
                            supported = candidate;
                            break;
                        }
                    }
                }

                supportedDepthStencilFormats.Add(format, supported);
                return supported;
            }
        }

        internal struct BufferInfo
        {
            public long FenceValue;

            public VkBuffer Buffer;

            public VkDeviceMemory Memory;

            public BufferInfo(long fenceValue, VkBuffer buffer, VkDeviceMemory memory)
            {
                FenceValue = fenceValue;
                Buffer = buffer;
                Memory = memory;
            }
        }

        /// <summary>
        /// The tick frquency of timestamp queries in Hertz.
        /// </summary>
        public long TimestampFrequency { get; private set; }

        /// <summary>
        ///     Gets the status of this device.
        /// </summary>
        /// <value>The graphics device status.</value>
        public GraphicsDeviceStatus GraphicsDeviceStatus
        {
            get
            {
                // A simulated loss stays, like a real one
                if (simulateReset)
                    return GraphicsDeviceStatus.Reset;

                return deviceLost ? GraphicsDeviceStatus.Lost : GraphicsDeviceStatus.Normal;
            }
        }

        /// <summary>
        ///     Gets the native device.
        /// </summary>
        /// <value>The native device.</value>
        internal VkDevice NativeDevice
        {
            get { return nativeDevice; }
        }

        /// <summary>
        ///     Gets the native device API.
        /// </summary>
        /// <value>The native device API.</value>
        internal VkDeviceApi NativeDeviceApi
        {
            get { return nativeDeviceApi; }
        }

        /// <summary>
        ///   Creates a native image, one at a time on the drivers that need it.
        /// </summary>
        internal unsafe VkResult CreateNativeImage(VkImageCreateInfo* createInfo, out VkImage image)
        {
            if (serializeImageCreation)
            {
                lock (imageCreationLock)
                    return NativeDeviceApi.vkCreateImage(createInfo, allocator: null, out image);
            }

            return NativeDeviceApi.vkCreateImage(createInfo, allocator: null, out image);
        }

        /// <summary>
        ///   Whether VK_EXT_full_screen_exclusive is enabled, which lets a swapchain allow or disallow
        ///   exclusive full screen instead of leaving it to the driver (Windows only).
        /// </summary>
        internal bool HasFullScreenExclusiveSupport { get; private set; }

        /// <summary>
        ///   Whether VK_KHR_swapchain_mutable_format is enabled, which lets the swapchain images be viewed
        ///   in the sRGB or UNORM twin of their format.
        /// </summary>
        internal bool HasSwapchainMutableFormatSupport { get; private set; }

#if STRIDE_PLATFORM_ANDROID
        // True when VK_ANDROID_external_memory_android_hardware_buffer + dependencies were enabled.
        internal bool HasAndroidHardwareBufferSupport { get; private set; }
#endif

#if STRIDE_PLATFORM_IOS || STRIDE_PLATFORM_MACOS
        // True when VK_EXT_metal_objects was enabled — lets us import CVPixelBuffer IOSurfaces as VkImage.
        internal bool HasMetalObjectsSupport { get; private set; }
#endif

        /// <summary>
        ///   Builds a <see cref="VkSemaphoreSubmitInfo"/> for a <see cref="VkDeviceApi.vkQueueSubmit2"/> wait or signal.
        /// </summary>
        internal static VkSemaphoreSubmitInfo SemaphoreSubmit(VkSemaphore semaphore, ulong value = 0) => new()
        {
            sType = VkStructureType.SemaphoreSubmitInfo,
            semaphore = semaphore,
            value = value,
            stageMask = VkPipelineStageFlags2.AllCommands,
        };

        /// <summary>
        ///   Builds a <see cref="VkCommandBufferSubmitInfo"/> for a <see cref="VkDeviceApi.vkQueueSubmit2"/> call.
        /// </summary>
        internal static VkCommandBufferSubmitInfo CommandBufferSubmit(VkCommandBuffer commandBuffer) => new()
        {
            sType = VkStructureType.CommandBufferSubmitInfo,
            commandBuffer = commandBuffer,
        };

        /// <summary>
        ///     Marks context as active on the current thread.
        /// </summary>
        public void Begin()
        {
            FrameTriangleCount = 0;
            FrameDrawCalls = 0;
        }

        /// <summary>
        ///   Enables or disables profiling.
        /// </summary>
        /// <param name="enabledFlag"><see langword="true"/> to enable profiling; <see langword="false"/> to disable it.</param>
        public void EnableProfile(bool enabledFlag)
        {
        }

        /// <summary>
        ///     Unmarks context as active on the current thread.
        /// </summary>
        public void End()
        {
            // The frame ends after the uploads recorded in it, and after the graphics queue took over the ones of the
            // resources released in it: their native resources are released once the frame is completed
            ulong frame;
            lock (Uploader.Lock)
            {
                Uploader.SubmitLocked();
                var copyEnd = CopyQueue != GraphicsQueue ? CopyQueue.Fence.LastSignaled : default;
                lock (GraphicsQueue.Lock)
                    frame = Frames.EndFrame(Uploader.TakeOverAndSignal(), copyEnd);
            }

            // Throttle CPU ahead of GPU so the deferred-release queue stays bounded. The copy queue may be many more frames
            // behind: a long upload doesn't hold the rendering back
            if (frame >= (ulong)MaxFramesInFlight)
            {
                Frames.WaitForGraphicsQueue(frame + 1 - (ulong)MaxFramesInFlight);
                if (frame >= (ulong)MaxFramesOfUploads)
                    Frames.Wait(frame + 1 - (ulong)MaxFramesOfUploads);
                nativeResourceCollector.Release();
                graphicsResourceLinkCollector.Release();
                TrimRetiredBufferAllocations();
            }
        }

        internal void AddBufferWithRetiredAllocations(Buffer buffer)
        {
            lock (buffersWithRetiredAllocations)
            {
                buffersWithRetiredAllocations.Add(buffer);
            }
        }

        internal void RemoveBufferWithRetiredAllocations(Buffer buffer)
        {
            lock (buffersWithRetiredAllocations)
            {
                buffersWithRetiredAllocations.Remove(buffer);
            }
        }

        // Called once per frame: the buffers are trimmed outside the registry lock, as they take their own lock then the registry's
        private void TrimRetiredBufferAllocations()
        {
            lock (buffersWithRetiredAllocations)
            {
                if (buffersWithRetiredAllocations.Count == 0)
                    return;

                buffersToTrim.AddRange(buffersWithRetiredAllocations);
            }

            foreach (var buffer in buffersToTrim)
            {
                buffer.TrimFreeAllocations();
            }
            buffersToTrim.Clear();
        }

        /// <summary>
        /// Executes multiple deferred command lists.
        /// </summary>
        /// <param name="count">Number of command lists to execute.</param>
        /// <param name="commandLists">The deferred command lists.</param>
        /// <returns>
        ///   The sync point of the submission: once it is completed, the GPU has run the commands of the Command Lists.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="commandLists"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="count"/> is greater than the length of <paramref name="commandLists"/>.
        /// </exception>
        public unsafe GpuSyncPoint ExecuteCommandLists(int count, CompiledCommandList[] commandLists)
        {
            if (commandLists == null) throw new ArgumentNullException(nameof(commandLists));
            if (count > commandLists.Length) throw new ArgumentOutOfRangeException(nameof(count));

            // The handover of the uploads first, then each command list, preceded by the barriers that bring what it assumed into place
            var commandBufferInfos = stackalloc VkCommandBufferSubmitInfo[count * 2 + 1];
            var commandBufferCount = 0;

            // The command lists can use the resources whose upload is in the batch
            Uploader.Submit();

            ulong commandListFenceValue;
            GpuSyncPoint syncPoint;
            lock (GraphicsQueue.Lock)
            {
                // No GPU wait on the semaphore for the earlier submissions: pipeline barriers order the commands of a queue
                // across its submissions. A wait on a value this queue signals drains the GPU.
                commandListFenceValue = GraphicsQueue.Fence.NextFenceValue;

                submittedUploadUses.Clear();
                for (int i = 0; i < count; i++)
                    submittedUploadUses.Add(commandLists[i].UploadUses);
                if (Uploader.TakeOver(CollectionsMarshal.AsSpan(submittedUploadUses), commandListFenceValue, out var uploadWait) is { } handover)
                    commandBufferInfos[commandBufferCount++] = CommandBufferSubmit(handover);

                for (int i = 0; i < count; i++)
                {
                    if (CorrectAssumedLayouts(commandLists[i].RecordedTransitions, commandListFenceValue) is { } correction)
                        commandBufferInfos[commandBufferCount++] = CommandBufferSubmit(correction);
                    commandBufferInfos[commandBufferCount++] = CommandBufferSubmit(commandLists[i].NativeCommandBuffer);
                }

                syncPoint = GraphicsQueue.Submit(commandBufferInfos, (uint)commandBufferCount, uploadWait);
                for (int i = 0; i < count; i++)
                    SetWriteSyncPoints(commandLists[i], syncPoint);

                if (IsDebugMode)
                {
                    for (int i = 0; i < count; i++)
                        DebugAggregateLocalCounters(commandLists[i].Builder.DebugScopeExtractLocalCounters());
                }
            }

            // Collect resources
            for (int i = 0; i < count; i++)
            {
                RecycleCommandListResources(commandLists[i], commandListFenceValue);
            }

            nativeResourceCollector.Release();
            graphicsResourceLinkCollector.Release();
            return syncPoint;
        }

        internal void CheckResult(VkResult vkResult, [CallerArgumentExpression("vkResult")] string call = null)
        {
            if (vkResult == VkResult.Success)
                return;

            if (vkResult == VkResult.ErrorDeviceLost)
            {
                deviceLost = true;
                throw new GraphicsDeviceException($"Vulkan call {call} returned {vkResult}", GraphicsDeviceStatus.Lost);
            }

            // As Direct3D's E_OUTOFMEMORY: the call did nothing, and the device goes on
            if (vkResult is VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorOutOfHostMemory)
                throw new OutOfMemoryException($"Vulkan call {call} returned {vkResult}");

            throw new InvalidOperationException($"Vulkan call {call} returned {vkResult}");
        }

        /// <summary>
        ///   Finds the first memory type allowed by <paramref name="memoryTypeBits"/> that has all the <paramref name="properties"/>.
        /// </summary>
        /// <exception cref="NotSupportedException">No memory type of the device matches.</exception>
        internal uint FindMemoryTypeIndex(uint memoryTypeBits, VkMemoryPropertyFlags properties)
        {
            NativeInstanceApi.vkGetPhysicalDeviceMemoryProperties(NativePhysicalDevice, out var memoryProperties);
            for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
            {
                if ((memoryTypeBits & (1u << i)) != 0 && (memoryProperties.memoryTypes[i].propertyFlags & properties) == properties)
                    return (uint)i;
            }

            throw new NotSupportedException($"No Vulkan memory type of the device has the properties {properties} (allowed types: 0x{memoryTypeBits:X}).");
        }

        /// <summary>
        ///   Initializes the platform-specific features of the Graphics Device once it has been fully initialized.
        /// </summary>
        private unsafe partial void InitializePostFeatures()
        {
            if (IsDebugMode)
                DebugMessengerDevice = this;
        }

        // Vulkan messages fire synchronously through the messenger callback, which logs them
        // inline. End-of-frame drain just dumps the scope tree if anything fired.
        partial void DrainDebugMessages()
        {
            if (debugSawDrawIssue)
                DebugDumpTree();
            debugSawDrawIssue = false;
        }

        private partial string GetRendererName() => rendererName;

        // Past VK_ERROR_DEVICE_LOST, only VK_EXT_device_fault would tell more, and it is not used
        internal partial string GetDeviceLostDetails() => null;

        public void SimulateReset()
        {
            simulateReset = true;
        }

        /// <summary>
        ///   Initialize the platform-specific implementation of the Graphics Device.
        /// </summary>
        /// <param name="graphicsProfiles">A non-<see langword="null"/> list of the graphics profiles to try, in order of preference.</param>
        /// <param name="deviceCreationFlags">The device creation flags.</param>
        /// <param name="windowHandle">The window handle.</param>
        private unsafe partial void InitializePlatformDevice(GraphicsProfile[] graphicsProfiles, DeviceCreationFlags deviceCreationFlags, object windowHandle)
        {
            rendererName = Adapter.Description;

            if (PipelineBarriers.UseLegacyBarriers)
                Log.Info("Vulkan: Android emulator driver (gfxstream), barriers are recorded with vkCmdPipelineBarrier (its vkCmdPipelineBarrier2 leaves emulated ETC2 / ASTC textures compressed)");
            if (VulkanDriver.IsGfxstream)
                Log.Info("Vulkan: Android emulator driver (gfxstream), no GPU markers or resource names (its vkSetDebugUtilsObjectNameEXT crashes)");

            NativeInstanceApi.vkGetPhysicalDeviceProperties(NativePhysicalDevice, out var physicalDeviceProperties);
            ConstantBufferDataPlacementAlignment = (int)physicalDeviceProperties.limits.minUniformBufferOffsetAlignment;
            TimestampFrequency = (long)(1.0e9 / physicalDeviceProperties.limits.timestampPeriod); // Resolution in nanoseconds

            // Apple's paravirtual Metal driver (macOS VMs, such as CI runners) can free the answer of a texture size query
            // while another thread still reads it, when several threads ask at once. MoltenVK asks in vkCreateImage.
            serializeImageCreation = Marshal.PtrToStringAnsi((IntPtr)physicalDeviceProperties.deviceName) == "Apple Paravirtual device";
            if (serializeImageCreation)
                Log.Info("Vulkan: Apple Paravirtual device, vkCreateImage calls are made one at a time (its driver isn't thread-safe there)");

            // Configure descriptor type max counts
            void SetMaxDescriptorTypeCount(VkDescriptorType type, uint limit)
                => MaxDescriptorTypeCounts[(int)type] = Math.Min(MaxDescriptorTypeCounts[(int)type], limit);

            SetMaxDescriptorTypeCount(VkDescriptorType.Sampler, physicalDeviceProperties.limits.maxDescriptorSetSamplers);
            SetMaxDescriptorTypeCount(VkDescriptorType.CombinedImageSampler, 0); // Not defined.
            SetMaxDescriptorTypeCount(VkDescriptorType.SampledImage, physicalDeviceProperties.limits.maxDescriptorSetSampledImages);
            SetMaxDescriptorTypeCount(VkDescriptorType.StorageImage, physicalDeviceProperties.limits.maxDescriptorSetStorageImages);
            SetMaxDescriptorTypeCount(VkDescriptorType.UniformTexelBuffer, physicalDeviceProperties.limits.maxDescriptorSetSampledImages); // No individual limit
            SetMaxDescriptorTypeCount(VkDescriptorType.StorageTexelBuffer, physicalDeviceProperties.limits.maxDescriptorSetStorageImages); // No individual limit
            SetMaxDescriptorTypeCount(VkDescriptorType.UniformBuffer, physicalDeviceProperties.limits.maxDescriptorSetUniformBuffers);
            SetMaxDescriptorTypeCount(VkDescriptorType.StorageBuffer, physicalDeviceProperties.limits.maxDescriptorSetStorageBuffers);
            SetMaxDescriptorTypeCount(VkDescriptorType.UniformBufferDynamic, physicalDeviceProperties.limits.maxDescriptorSetUniformBuffersDynamic);
            SetMaxDescriptorTypeCount(VkDescriptorType.StorageBufferDynamic, physicalDeviceProperties.limits.maxDescriptorSetStorageBuffersDynamic);
            SetMaxDescriptorTypeCount(VkDescriptorType.InputAttachment, physicalDeviceProperties.limits.maxDescriptorSetInputAttachments);

            RequestedProfile = graphicsProfiles.First();

            NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(NativePhysicalDevice, out uint queueFamilyCount);
            Span<VkQueueFamilyProperties> queueFamilies = stackalloc VkQueueFamilyProperties[(int)queueFamilyCount];
            NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(NativePhysicalDevice, queueFamilies);
            //IsProfilingSupported = queueProperties[0].TimestampValidBits > 0;

            // Command lists are thread-safe and execute deferred
            IsDeferred = true;

            // TODO VULKAN
            // Create Vulkan device based on profile
            float queuePriorities = 0;
            var queueCreateInfos = stackalloc VkDeviceQueueCreateInfo[2];
            var queueCreateInfoCount = 0u;
            queueCreateInfos[queueCreateInfoCount++] = new VkDeviceQueueCreateInfo
            {
                sType = VkStructureType.DeviceQueueCreateInfo,
                queueFamilyIndex = 0,
                queueCount = 1,
                pQueuePriorities = &queuePriorities,
            };

            // The uploads run on a family with transfer but neither graphics nor compute: the copy engines of the GPU.
            // Without one, they run on the graphics queue.
            var copyFamilyIndex = -1;
            for (int i = 0; i < queueFamilies.Length && UseCopyQueue; i++)
            {
                var flags = queueFamilies[i].queueFlags;
                if ((flags & VkQueueFlags.Transfer) != 0 && (flags & (VkQueueFlags.Graphics | VkQueueFlags.Compute)) == 0 && queueFamilies[i].queueCount > 0)
                {
                    copyFamilyIndex = i;
                    break;
                }
            }
            if (copyFamilyIndex >= 0)
            {
                queueCreateInfos[queueCreateInfoCount++] = new VkDeviceQueueCreateInfo
                {
                    sType = VkStructureType.DeviceQueueCreateInfo,
                    queueFamilyIndex = (uint) copyFamilyIndex,
                    queueCount = 1,
                    pQueuePriorities = &queuePriorities,
                };
            }

            NativeInstanceApi.vkGetPhysicalDeviceFeatures(NativePhysicalDevice, out var deviceFeatures);

            // Only request features that the device actually supports
            var enabledFeature = new VkPhysicalDeviceFeatures
            {
                fillModeNonSolid = deviceFeatures.fillModeNonSolid,
                shaderClipDistance = deviceFeatures.shaderClipDistance,
                shaderCullDistance = deviceFeatures.shaderCullDistance,
                samplerAnisotropy = deviceFeatures.samplerAnisotropy,
                depthClamp = deviceFeatures.depthClamp,
                depthBiasClamp = deviceFeatures.depthBiasClamp,
                tessellationShader = deviceFeatures.tessellationShader,
                shaderStorageImageReadWithoutFormat = deviceFeatures.shaderStorageImageReadWithoutFormat,
                shaderStorageImageWriteWithoutFormat = deviceFeatures.shaderStorageImageWriteWithoutFormat,
                geometryShader = deviceFeatures.geometryShader,
                fragmentStoresAndAtomics = deviceFeatures.fragmentStoresAndAtomics,
                // Indirect draw arguments with a non-zero start instance
                drawIndirectFirstInstance = deviceFeatures.drawIndirectFirstInstance,
            };

            Span<VkUtf8String> supportedExtensionProperties = stackalloc VkUtf8String[]
            {
                VK_KHR_SWAPCHAIN_EXTENSION_NAME,
                VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME,
                // Textures shared with another device or API (ExportableTexture, opt-in)
                VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME,
                VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME,
                // Exclusive full screen controlled by the swapchain (Windows)
                VK_EXT_FULL_SCREEN_EXCLUSIVE_EXTENSION_NAME,
                // Views of the swapchain images in their sRGB or UNORM twin format
                VK_KHR_SWAPCHAIN_MUTABLE_FORMAT_EXTENSION_NAME,
#if STRIDE_PLATFORM_IOS || STRIDE_PLATFORM_MACOS
                // IOSurface-backed VkImage import (zero-copy CVPixelBuffer upload on Apple platforms).
                VK_EXT_METAL_OBJECTS_EXTENSION_NAME,
#endif
#if STRIDE_PLATFORM_ANDROID
                // AHardwareBuffer import (zero-copy buffers from camera / MediaCodec / etc.).
                VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME,
                VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME,
                VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME,
                VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME,
                VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME,
                VK_KHR_BIND_MEMORY_2_EXTENSION_NAME,
                VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME,
#endif
            };

            var availableExtensionProperties = GetAvailableExtensionProperties(supportedExtensionProperties);
            ValidateExtensionPropertiesAvailability(availableExtensionProperties);
            var desiredExtensionProperties = new HashSet<VkUtf8String>();

            // Swapchain extension is only needed for presentation (not for headless/asset compilation)
            if (availableExtensionProperties.Contains(VK_KHR_SWAPCHAIN_EXTENSION_NAME))
                desiredExtensionProperties.Add(VK_KHR_SWAPCHAIN_EXTENSION_NAME);

            if (Adapter.UnsupportedReason is { } unsupportedReason)
                throw new NotSupportedException($"Vulkan: {Adapter.Description} can't be used: {unsupportedReason}");

            // Vulkan portability spec: if VK_KHR_portability_subset is advertised, the app MUST enable it.
            // MoltenVK is the only ICD that advertises it; conformant drivers do not.
            bool isPortabilitySubsetDevice = availableExtensionProperties.Contains(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);
            if (isPortabilitySubsetDevice)
                desiredExtensionProperties.Add(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);

#if STRIDE_PLATFORM_IOS || STRIDE_PLATFORM_MACOS
            // VK_EXT_metal_objects lets us import IOSurface-backed CVPixelBuffers as VkImages for
            // zero-copy video upload. MoltenVK 1.2+ supports it; no extra dependency extensions needed.
            HasMetalObjectsSupport = availableExtensionProperties.Contains(VK_EXT_METAL_OBJECTS_EXTENSION_NAME);
            if (HasMetalObjectsSupport)
                desiredExtensionProperties.Add(VK_EXT_METAL_OBJECTS_EXTENSION_NAME);
#endif

#if STRIDE_PLATFORM_ANDROID
            // All extensions in the AHardwareBuffer → VkImage chain must be present together.
            HasAndroidHardwareBufferSupport =
                availableExtensionProperties.Contains(VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_KHR_BIND_MEMORY_2_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
            if (HasAndroidHardwareBufferSupport)
            {
                desiredExtensionProperties.Add(VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_KHR_SAMPLER_YCBCR_CONVERSION_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_KHR_BIND_MEMORY_2_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
            }
#endif

            // Only a host that opts in gets the extensions: the runtime's devices stay as they were
            HasExternalObjectsSupport = ExportableTexture.EnableExternalObjects
                && availableExtensionProperties.Contains(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME)
                && availableExtensionProperties.Contains(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME)
                && CanExportOpaqueFileDescriptors();
            if (HasExternalObjectsSupport)
            {
                desiredExtensionProperties.Add(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME);
                desiredExtensionProperties.Add(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME);
            }

            HasFullScreenExclusiveSupport = GraphicsAdapterFactory.GetInstance(IsDebugMode).HasSurfaceCapabilities2Support
                && availableExtensionProperties.Contains(VK_EXT_FULL_SCREEN_EXCLUSIVE_EXTENSION_NAME);
            if (HasFullScreenExclusiveSupport)
                desiredExtensionProperties.Add(VK_EXT_FULL_SCREEN_EXCLUSIVE_EXTENSION_NAME);

            HasSwapchainMutableFormatSupport = availableExtensionProperties.Contains(VK_KHR_SWAPCHAIN_MUTABLE_FORMAT_EXTENSION_NAME);
            if (HasSwapchainMutableFormatSupport)
                desiredExtensionProperties.Add(VK_KHR_SWAPCHAIN_MUTABLE_FORMAT_EXTENSION_NAME);

            // Profiling labels travel through VK_EXT_debug_utils (instance-level, enabled at factory init).
            // Replaces the deprecated VK_EXT_debug_marker which required a separate device extension and
            // a VK_EXT_debug_report dependency to satisfy validation.
            IsProfilingSupported = (IsDebugMode || deviceCreationFlags.HasFlag(DeviceCreationFlags.GpuMarkers))
                && GraphicsAdapterFactory.GetInstance(IsDebugMode).HasDebugUtilsSupport
                // gfxstream (Android emulator) advertises VK_EXT_debug_utils, but its vkSetDebugUtilsObjectNameEXT crashes
                && !VulkanDriver.IsGfxstream;

            // Activate VK_KHR_uniform_buffer_standard_layout (promoted Vulkan 1.2)
            // Query supported features through the aggregate per-version structs, then enable
            // below only the features Stride uses
            var supportedVulkan13Features = new VkPhysicalDeviceVulkan13Features
            {
                sType = VkStructureType.PhysicalDeviceVulkan13Features,
            };
            var supportedVulkan12Features = new VkPhysicalDeviceVulkan12Features
            {
                sType = VkStructureType.PhysicalDeviceVulkan12Features,
                pNext = &supportedVulkan13Features,
            };
            var supportedVulkan11Features = new VkPhysicalDeviceVulkan11Features
            {
                sType = VkStructureType.PhysicalDeviceVulkan11Features,
                pNext = &supportedVulkan12Features,
            };
            // Portability subset features (MoltenVK only) — queried so we can forward the device-reported
            // capabilities verbatim to vkCreateDevice, which is what the portability spec requires.
            var portabilitySubsetFeatures = new VkPhysicalDevicePortabilitySubsetFeaturesKHR
            {
                sType = VkStructureType.PhysicalDevicePortabilitySubsetFeaturesKHR,
                pNext = &supportedVulkan11Features,
            };
            var physicalDeviceFeatures2 = new VkPhysicalDeviceFeatures2
            {
                sType = VkStructureType.PhysicalDeviceFeatures2,
                pNext = isPortabilitySubsetDevice ? (void*)&portabilitySubsetFeatures : &supportedVulkan11Features,
            };
            NativeInstanceApi.vkGetPhysicalDeviceFeatures2(NativePhysicalDevice, &physicalDeviceFeatures2);

            var enabledVulkan13Features = new VkPhysicalDeviceVulkan13Features
            {
                sType = VkStructureType.PhysicalDeviceVulkan13Features,
                dynamicRendering = VkBool32.True,
                synchronization2 = VkBool32.True,
            };
            var enabledVulkan12Features = new VkPhysicalDeviceVulkan12Features
            {
                sType = VkStructureType.PhysicalDeviceVulkan12Features,
                pNext = &enabledVulkan13Features,
                timelineSemaphore = VkBool32.True,
                uniformBufferStandardLayout = VkBool32.True,
                // FP16 in shaders (SPIR-V Float16 capability) — required by some HLSL→SPIR-V output.
                shaderFloat16 = supportedVulkan12Features.shaderFloat16,
                // Buffers in Direct3D's layout: HLSL packing in cbuffers, the tight layout in structured buffers (GraphicsAdapter checks it)
                scalarBlockLayout = VkBool32.True,
            };
            var enabledVulkan11Features = new VkPhysicalDeviceVulkan11Features
            {
                sType = VkStructureType.PhysicalDeviceVulkan11Features,
                pNext = &enabledVulkan12Features,
                // Needed to keep RenderDoc happy until https://github.com/baldurk/renderdoc/pull/3831 is merged.
                multiview = supportedVulkan11Features.multiview,
            };

            void* pNextChainHead = &enabledVulkan11Features;
            // Re-attach portability subset at the head of the create-info chain so MoltenVK sees the
            // feature flags it reported. The values were populated by the query above; pass them back as-is.
            if (isPortabilitySubsetDevice)
            {
                portabilitySubsetFeatures.pNext = pNextChainHead;
                pNextChainHead = &portabilitySubsetFeatures;
            }

            using VkStringArray ppEnabledExtensionNames = new(desiredExtensionProperties);
            var deviceCreateInfo = new VkDeviceCreateInfo
            {
                sType = VkStructureType.DeviceCreateInfo,
                pNext = pNextChainHead,
                queueCreateInfoCount = queueCreateInfoCount,
                pQueueCreateInfos = queueCreateInfos,
                enabledExtensionCount = ppEnabledExtensionNames.Length,
                ppEnabledExtensionNames = ppEnabledExtensionNames,
                pEnabledFeatures = &enabledFeature,
            };

            CheckResult(GraphicsAdapterFactory.GetInstance(IsDebugMode).CreationHook is { } creationHook
                ? creationHook.CreateDevice(NativeInstance, NativePhysicalDevice, &deviceCreateInfo, out nativeDevice)
                : NativeInstanceApi.vkCreateDevice(NativePhysicalDevice, in deviceCreateInfo, null, out nativeDevice));
            EnabledFeatures = enabledFeature;

            // A barrier may not name the stage of a feature that is not enabled
            ShaderStages = VkPipelineStageFlags.VertexShader | VkPipelineStageFlags.FragmentShader | VkPipelineStageFlags.ComputeShader;
            if (enabledFeature.tessellationShader)
                ShaderStages |= VkPipelineStageFlags.TessellationControlShader | VkPipelineStageFlags.TessellationEvaluationShader;
            if (enabledFeature.geometryShader)
                ShaderStages |= VkPipelineStageFlags.GeometryShader;

            nativeDeviceApi = new VkDeviceApi(NativeInstanceApi, in nativeDevice);

            var pipelineCacheCreateInfo = new VkPipelineCacheCreateInfo { sType = VkStructureType.PipelineCacheCreateInfo };
            CheckResult(NativeDeviceApi.vkCreatePipelineCache(&pipelineCacheCreateInfo, null, out NativePipelineCache));

            GraphicsQueue = new CommandQueue(this, familyIndex: 0, queueIndex: 0);
            CopyQueue = copyFamilyIndex >= 0 ? new CommandQueue(this, (uint) copyFamilyIndex, queueIndex: 0) : GraphicsQueue;
            if (copyFamilyIndex >= 0)
            {
                // The uploads copy whole subresources, which any granularity allows
                var granularity = queueFamilies[copyFamilyIndex].minImageTransferGranularity;
                Log.Info($"Vulkan: uploads on queue family {copyFamilyIndex} (transfer only, minImageTransferGranularity {granularity.width}x{granularity.height}x{granularity.depth})");
            }

            Uploader = new ResourceUploader(this, CopyQueue);
            layoutCorrectionCommandBuffers = new CommandBufferPool(this, false);

            DescriptorPools = new HeapPool(this, true);

            nativeResourceCollector = new NativeResourceCollector(this);
            graphicsResourceLinkCollector = new GraphicsResourceLinkCollector(this);

            EmptyTexelBufferInt = Buffer.Typed.New(this, 1, PixelFormat.R32G32B32A32_UInt);
            EmptyTexelBufferFloat = Buffer.Typed.New(this, 1, PixelFormat.R32G32B32A32_Float);
            EmptyTexture = Texture.New2D(this, 1, 1, PixelFormat.R8G8B8A8_UNorm_SRgb, TextureFlags.ShaderResource);
        }

        private unsafe HashSet<VkUtf8String> GetAvailableExtensionProperties(Span<VkUtf8String> supportedExtensionProperties)
        {
            var availableExtensionProperties = new HashSet<VkUtf8String>();
            NativeInstanceApi.vkEnumerateDeviceExtensionProperties(NativePhysicalDevice, out uint propertyCount).CheckResult();
            Span<VkExtensionProperties> extensionProperties = stackalloc VkExtensionProperties[(int)propertyCount];
            NativeInstanceApi.vkEnumerateDeviceExtensionProperties(NativePhysicalDevice, extensionProperties).CheckResult();

            for (int index = 0; index < extensionProperties.Length; index++)
            {
                var properties = extensionProperties[index];
                var name = new VkUtf8String(properties.extensionName);
                var indexOfExtensionName = supportedExtensionProperties.IndexOf(name);

                if (indexOfExtensionName >= 0)
                    availableExtensionProperties.Add(supportedExtensionProperties[indexOfExtensionName]);
            }

            return availableExtensionProperties;
        }

        private static void ValidateExtensionPropertiesAvailability(HashSet<VkUtf8String> availableExtensionProperties)
        {
            if (!availableExtensionProperties.Contains(VK_KHR_SWAPCHAIN_EXTENSION_NAME))
            {
                string extensionName = Encoding.UTF8.GetString(VK_KHR_SWAPCHAIN_EXTENSION_NAME);

                throw new NotSupportedException($"Required Vulkan extension {extensionName} is not supported by the current physical device.");
            }
        }

        /// <summary>
        ///   Allocates (or reuses) a Buffer prepared for uploading data from the CPU so it can later
        ///   be copied from that Buffer to a destination Graphics Resource on the GPU.
        /// </summary>
        /// <param name="size">The size of the requested upload buffer, in bytes.</param>
        /// <param name="resource">When the method returns, contains the allocated upload Buffer.</param>
        /// <param name="offset">
        ///   When the method returns, contains the offset in bytes from the start of <paramref name="resource"/>
        ///   where data can be written to.
        /// </param>
        /// <param name="lease">
        ///   Passed to <see cref="ReleaseUploadBuffer"/> once the caller is done writing the memory; until then another thread
        ///   can replace the buffer without unmapping it. A replaced buffer is collected only after the current frame, so the
        ///   copies submitted or recorded in it can still read it.
        /// </param>
        /// <returns>
        ///   A pointer to the mapped Buffer memory that can be written. It already takes into account the
        ///   <paramref name="offset"/>.
        /// </returns>
        internal unsafe IntPtr AllocateUploadBuffer(int size, out VkBuffer resource, out int offset, out UploadBufferLease lease)
        {
            lock (nativeUploadBufferLock)
            {
                if (nativeUploadBuffer == VkBuffer.Null || nativeUploadBufferOffset + size > nativeUploadBufferSize)
                {
                    // The replaced upload buffer is unmapped and collected once its last caller is done writing it
                    if (nativeUploadBuffer != VkBuffer.Null)
                    {
                        nativeUploadBufferLease.Replaced = true;
                        if (nativeUploadBufferLease.Count == 0)
                            CollectUploadBuffer(nativeUploadBufferLease);
                    }

                    // Allocate new buffer
                    // TODO D3D12 recycle old ones (using fences to know when GPU is done with them)
                    // TODO D3D12 ResourceStates.CopySource not working?
                    nativeUploadBufferSize = Math.Max(4 * 1024 * 1024, size);

                    var bufferCreateInfo = new VkBufferCreateInfo
                    {
                        sType = VkStructureType.BufferCreateInfo,
                        size = (ulong)nativeUploadBufferSize,
                        flags = VkBufferCreateFlags.None,
                        usage = VkBufferUsageFlags.TransferSrc,
                    };

                    // The uploads and the command lists read it: shared by their queue families, without ownership transfers
                    var queueFamilyIndices = stackalloc uint[] { GraphicsQueue.FamilyIndex, CopyQueue.FamilyIndex };
                    if (CopyQueue.FamilyIndex != GraphicsQueue.FamilyIndex)
                    {
                        bufferCreateInfo.sharingMode = VkSharingMode.Concurrent;
                        bufferCreateInfo.queueFamilyIndexCount = 2;
                        bufferCreateInfo.pQueueFamilyIndices = queueFamilyIndices;
                    }
                    CheckResult(NativeDeviceApi.vkCreateBuffer(&bufferCreateInfo, null, out nativeUploadBuffer));
                    AllocateAndMapUploadBufferMemory();
                    nativeUploadBufferOffset = 0;
                    nativeUploadBufferLease = new UploadBufferLease { Buffer = nativeUploadBuffer, Memory = nativeUploadBufferMemory };
                }

                // Bump allocate
                nativeUploadBufferLease.Count++;
                lease = nativeUploadBufferLease;
                resource = nativeUploadBuffer;
                offset = nativeUploadBufferOffset;
                nativeUploadBufferOffset += size;

                return nativeUploadBufferStart + offset;
            }
        }

        /// <summary>
        ///   The callers that took space in one upload buffer and are still writing it. An upload buffer that is
        ///   replaced stays mapped until the last of them calls <see cref="ReleaseUploadBuffer"/>.
        /// </summary>
        internal sealed class UploadBufferLease
        {
            internal VkBuffer Buffer;
            internal VkDeviceMemory Memory;
            internal int Count;
            internal bool Replaced;
        }

        /// <summary>
        ///   Ends a use of the upload buffer that <see cref="AllocateUploadBuffer"/> gave <paramref name="lease"/> for. The last
        ///   use of a buffer that was replaced meanwhile unmaps it and collects it.
        /// </summary>
        internal void ReleaseUploadBuffer(UploadBufferLease lease)
        {
            lock (nativeUploadBufferLock)
            {
                if (--lease.Count == 0 && lease.Replaced)
                    CollectUploadBuffer(lease);
            }
        }

        private unsafe void CollectUploadBuffer(UploadBufferLease lease)
        {
            NativeDeviceApi.vkUnmapMemory(lease.Memory);
            Collect(lease.Buffer);
            Collect(lease.Memory);
        }

        private unsafe void AllocateAndMapUploadBufferMemory()
        {
            NativeDeviceApi.vkGetBufferMemoryRequirements(nativeUploadBuffer, out var memoryRequirements);

            var allocateInfo = new VkMemoryAllocateInfo
            {
                sType = VkStructureType.MemoryAllocateInfo,
                allocationSize = memoryRequirements.size,
                // Vulkan guarantees that a buffer can take host-visible, coherent memory
                memoryTypeIndex = FindMemoryTypeIndex(memoryRequirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
            };

            var result = NativeDeviceApi.vkAllocateMemory(&allocateInfo, null, out nativeUploadBufferMemory);
            if (result == VkResult.Success)
            {
                result = NativeDeviceApi.vkBindBufferMemory(nativeUploadBuffer, nativeUploadBufferMemory, 0);
                if (result == VkResult.Success)
                {
                    fixed (IntPtr* nativeUploadBufferStartPtr = &nativeUploadBufferStart)
                        result = NativeDeviceApi.vkMapMemory(nativeUploadBufferMemory, 0, (ulong)nativeUploadBufferSize, VkMemoryMapFlags.None, (void**)nativeUploadBufferStartPtr);
                }
                if (result != VkResult.Success)
                    NativeDeviceApi.vkFreeMemory(nativeUploadBufferMemory, null);
            }

            if (result != VkResult.Success)
            {
                // The next upload creates a new buffer
                NativeDeviceApi.vkDestroyBuffer(nativeUploadBuffer, null);
                nativeUploadBuffer = VkBuffer.Null;
                nativeUploadBufferMemory = VkDeviceMemory.Null;
                nativeUploadBufferLease = null;
                CheckResult(result);
            }
        }

        /// <summary>
        ///   Makes Vulkan-specific adjustments to the Pipeline State objects created by the Graphics Device.
        /// </summary>
        /// <param name="pipelineStateDescription">A Pipeline State description that can be modified and adjusted.</param>
        private partial void AdjustDefaultPipelineStateDescription(ref PipelineStateDescription pipelineStateDescription)
        {
        }

        /// <summary>
        ///   Releases the platform-specific Graphics Device and all its associated resources.
        /// </summary>
        partial void WaitForGPUIdle()
        {
            Uploader.Submit();
            WaitIdle();
        }

        /// <summary>
        ///   Whether the physical device can export the memory of a color image and binary semaphores as opaque
        ///   POSIX file descriptors, which <see cref="ExportableTexture"/> needs. Some drivers advertise the
        ///   extensions without supporting that handle type (Lavapipe, for semaphores).
        /// </summary>
        private unsafe bool CanExportOpaqueFileDescriptors()
        {
            var semaphoreInfo = new VkPhysicalDeviceExternalSemaphoreInfo
            {
                sType = VkStructureType.PhysicalDeviceExternalSemaphoreInfo,
                handleType = VkExternalSemaphoreHandleTypeFlags.OpaqueFD,
            };
            var semaphoreProperties = new VkExternalSemaphoreProperties { sType = VkStructureType.ExternalSemaphoreProperties };
            NativeInstanceApi.vkGetPhysicalDeviceExternalSemaphoreProperties(NativePhysicalDevice, &semaphoreInfo, &semaphoreProperties);
            if ((semaphoreProperties.externalSemaphoreFeatures & VkExternalSemaphoreFeatureFlags.Exportable) == 0)
                return false;

            // The same image as ExportableTexture.Create makes
            var externalImageInfo = new VkPhysicalDeviceExternalImageFormatInfo
            {
                sType = VkStructureType.PhysicalDeviceExternalImageFormatInfo,
                handleType = VkExternalMemoryHandleTypeFlags.OpaqueFD,
            };
            var imageInfo = new VkPhysicalDeviceImageFormatInfo2
            {
                sType = VkStructureType.PhysicalDeviceImageFormatInfo2,
                pNext = &externalImageInfo,
                format = VkFormat.R8G8B8A8Unorm,
                type = VkImageType.Image2D,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst,
                flags = VkImageCreateFlags.MutableFormat,
            };
            var externalImageProperties = new VkExternalImageFormatProperties { sType = VkStructureType.ExternalImageFormatProperties };
            var imageProperties = new VkImageFormatProperties2
            {
                sType = VkStructureType.ImageFormatProperties2,
                pNext = &externalImageProperties,
            };
            if (NativeInstanceApi.vkGetPhysicalDeviceImageFormatProperties2(NativePhysicalDevice, &imageInfo, &imageProperties) != VkResult.Success)
                return false;
            return (externalImageProperties.externalMemoryProperties.externalMemoryFeatures & VkExternalMemoryFeatureFlags.Exportable) != 0;
        }

        /// <summary>
        ///   Waits for the device to be idle. A lost device is idle too: its resources can be torn down.
        /// </summary>
        internal void WaitIdle()
        {
            var result = NativeDeviceApi.vkDeviceWaitIdle();
            if (result == VkResult.ErrorDeviceLost)
                deviceLost = true;
            else
                CheckResult(result);
        }

        protected partial void DestroyPlatformDevice()
        {
            ReleaseDevice();
        }

        private unsafe void ReleaseDevice()
        {
            if (ReferenceEquals(DebugMessengerDevice, this))
                DebugMessengerDevice = null;

            EmptyTexelBufferInt.Dispose();
            EmptyTexelBufferInt = null;
            EmptyTexelBufferFloat.Dispose();
            EmptyTexelBufferFloat = null;

            EmptyTexture.Dispose();
            EmptyTexture = null;

            // Mark upload buffer for destruction
            if (nativeUploadBuffer != VkBuffer.Null)
            {
                NativeDeviceApi.vkUnmapMemory(nativeUploadBufferMemory);
                nativeResourceCollector.Add(Frames.LastCompletedFrame, nativeUploadBuffer);
                nativeResourceCollector.Add(Frames.LastCompletedFrame, nativeUploadBufferMemory);

                nativeUploadBuffer = VkBuffer.Null;
                nativeUploadBufferMemory = VkDeviceMemory.Null;
                nativeUploadBufferLease = null;
            }

            // Release fenced resources
            nativeResourceCollector.Dispose();
            DescriptorPools.Dispose();

            Uploader.Dispose();
            if (CopyQueue != GraphicsQueue)
                CopyQueue.Dispose();
            GraphicsQueue.Dispose();

            layoutCorrectionCommandBuffers.Dispose();
            layoutCorrectionCommandBuffers = null;

            if (NativePipelineCache != VkPipelineCache.Null)
            {
                NativeDeviceApi.vkDestroyPipelineCache(NativePipelineCache, null);
                NativePipelineCache = VkPipelineCache.Null;
            }

            NativeDeviceApi.vkDestroyDevice(null);
        }

        partial void MergePipelineCachePlatform(ReadOnlySpan<byte> driverData, ref bool merged)
        {
            // Nothing to merge into once the device is released
            if (NativePipelineCache == VkPipelineCache.Null)
                return;

            // The blob's header names the device and the driver it is for; another's is undefined behaviour to give the
            // driver (VUID-VkPipelineCacheCreateInfo-initialDataSize-00769), and the validation layers cannot check it
            if (!IsPipelineCacheOfThisDevice(driverData))
                return;

            unsafe
            {
                fixed (byte* dataPointer = driverData)
                {
                    var createInfo = new VkPipelineCacheCreateInfo
                    {
                        sType = VkStructureType.PipelineCacheCreateInfo,
                        initialDataSize = (nuint)driverData.Length,
                        pInitialData = dataPointer,
                    };
                    if (NativeDeviceApi.vkCreatePipelineCache(&createInfo, null, out var earlierRun) != VkResult.Success)
                        return;

                    // The caller holds the lock pipelines are built under, which vkMergePipelineCaches requires of dstCache
                    merged = NativeDeviceApi.vkMergePipelineCaches(NativePipelineCache, 1, &earlierRun) == VkResult.Success;
                    NativeDeviceApi.vkDestroyPipelineCache(earlierRun, null);
                }
            }
        }

        private unsafe bool IsPipelineCacheOfThisDevice(ReadOnlySpan<byte> driverData)
        {
            if (driverData.Length < sizeof(VkPipelineCacheHeaderVersionOne))
                return false;

            var header = MemoryMarshal.Read<VkPipelineCacheHeaderVersionOne>(driverData);
            if (header.headerVersion != VkPipelineCacheHeaderVersion.One || header.headerSize != sizeof(VkPipelineCacheHeaderVersionOne))
                return false;

            var driverInfo = Adapter.DriverInfo;
            return header.vendorID == driverInfo.VendorId
                && header.deviceID == driverInfo.DeviceId
                && new Guid(new ReadOnlySpan<byte>(header.pipelineCacheUUID, 16), bigEndian: true) == driverInfo.PipelineCacheUuid;
        }

        partial void GetPipelineCacheDataPlatform(ref byte[] driverData)
        {
            if (NativePipelineCache == VkPipelineCache.Null)
                return;

            unsafe
            {
                // The caller holds the lock pipelines are built under, so the size holds between the two calls
                nuint size = 0;
                if (NativeDeviceApi.vkGetPipelineCacheData(NativePipelineCache, &size, null) != VkResult.Success || size == 0)
                    return;

                var data = new byte[size];
                fixed (byte* dataPointer = data)
                {
                    if (NativeDeviceApi.vkGetPipelineCacheData(NativePipelineCache, &size, dataPointer) != VkResult.Success)
                        return;
                }

                if (size < (nuint)data.Length)
                    Array.Resize(ref data, (int)size);
                driverData = data;
            }
        }

        /// <summary>
        /// Executes a deferred command list.
        /// </summary>
        /// <param name="commandList">The deferred command list.</param>
        /// <returns>
        ///   The sync point of the submission: once it is completed, the GPU has run the commands of the Command List.
        /// </returns>
        public unsafe GpuSyncPoint ExecuteCommandList(CompiledCommandList commandList)
        {
            //if (nativeUploadBuffer != VkBuffer.Null)
            //{
            //    NativeDevice.UnmapMemory(nativeUploadBufferMemory);
            //    TemporaryResources.Enqueue(new BufferInfo(NextFenceValue, nativeUploadBuffer, nativeUploadBufferMemory));

            //    nativeUploadBuffer = VkBuffer.Null;
            //    nativeUploadBufferMemory = VkDeviceMemory.Null;
            //}

            // The command list can use the resources whose upload is in the batch
            Uploader.Submit();

            ulong commandListFenceValue;
            GpuSyncPoint syncPoint;
            lock (GraphicsQueue.Lock)
            {
                // No GPU wait on the semaphore for the earlier submissions, as in ExecuteCommandLists
                commandListFenceValue = GraphicsQueue.Fence.NextFenceValue;

                // Submit commands, after the handover of the uploads and the barriers that bring what it assumed into place
                var commandBufferInfos = stackalloc VkCommandBufferSubmitInfo[3];
                var commandBufferCount = 0;
                if (Uploader.TakeOver(new ReadOnlySpan<List<PendingUpload>>(in commandList.UploadUses), commandListFenceValue, out var uploadWait) is { } handover)
                    commandBufferInfos[commandBufferCount++] = CommandBufferSubmit(handover);
                if (CorrectAssumedLayouts(commandList.RecordedTransitions, commandListFenceValue) is { } correction)
                    commandBufferInfos[commandBufferCount++] = CommandBufferSubmit(correction);
                commandBufferInfos[commandBufferCount++] = CommandBufferSubmit(commandList.NativeCommandBuffer);

                syncPoint = GraphicsQueue.Submit(commandBufferInfos, (uint)commandBufferCount, uploadWait);
                SetWriteSyncPoints(commandList, syncPoint);

                if (IsDebugMode)
                    DebugAggregateLocalCounters(commandList.Builder.DebugScopeExtractLocalCounters());
            }

            // Collect resources
            RecycleCommandListResources(commandList, commandListFenceValue);

            return syncPoint;
        }

        /// <summary>
        ///   Gives the staging Graphics Resources and the Query Pools a Command List writes the sync point of its submission.
        ///   Called under the lock of <see cref="GraphicsQueue"/>, so they always keep the sync point of their last submitted write.
        /// </summary>
        private static void SetWriteSyncPoints(CompiledCommandList commandList, GpuSyncPoint syncPoint)
        {
            foreach (var stagingResource in commandList.StagingResources)
            {
                stagingResource.WriteSyncPoint = syncPoint;
            }

            foreach (var queryPool in commandList.QueryPools)
            {
                queryPool.WriteSyncPoint = syncPoint;
                queryPool.UpdatingCommandList = null;
            }
        }

        /// <summary>
        ///   Replays the layout changes a command list recorded on the layouts the earlier submissions left (see
        ///   <see cref="SubmittedLayoutReplay"/>), and records the barriers it needs before it. Called under the lock of <see cref="GraphicsQueue"/>.
        /// </summary>
        /// <returns>A command buffer to submit just before the command list, or <see langword="null"/> if it needs none.</returns>
        private unsafe VkCommandBuffer? CorrectAssumedLayouts(List<RecordedTransition> recordedTransitions, ulong fenceValue)
        {
            layoutCorrections.Clear();
            SubmittedLayoutReplay.Replay(recordedTransitions, layoutCorrections);

            layoutCorrectionBarriers.Clear();
            foreach (var correction in layoutCorrections)
            {
                var texture = (Texture) correction.Resource;
                if (texture.NativeImage != VkImage.Null)
                    layoutCorrectionBarriers.Add(CommandList.ImageBarrier(texture, correction.Subresource, correction.LayoutBefore, correction.LayoutAfter));
            }
            if (layoutCorrectionBarriers.Count == 0)
                return null;

            var commandBuffer = layoutCorrectionCommandBuffers.GetObject(GraphicsQueue.Fence.GetCompletedValue());
            var beginInfo = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            CheckResult(NativeDeviceApi.vkBeginCommandBuffer(commandBuffer, &beginInfo));
            PipelineBarriers.Record(NativeDeviceApi, commandBuffer, imageBarriers: CollectionsMarshal.AsSpan(layoutCorrectionBarriers));
            CheckResult(NativeDeviceApi.vkEndCommandBuffer(commandBuffer));
            layoutCorrectionCommandBuffers.RecycleObject(fenceValue, commandBuffer);
            return commandBuffer;
        }

        private void RecycleCommandListResources(CompiledCommandList commandList, ulong commandListFenceValue)
        {
            StagingResourceLists.Release(commandList.StagingResources);
            commandList.StagingResources.Clear();

            commandList.UploadUses.Clear();
            PendingUploadLists.Release(commandList.UploadUses);

            commandList.QueryPools.Clear();
            QueryPoolLists.Release(commandList.QueryPools);

            // Recycle all resources
            foreach (var descriptorPool in commandList.DescriptorPools)
            {
                DescriptorPools.RecycleObject(commandListFenceValue, descriptorPool);
            }
            DescriptorPoolLists.Release(commandList.DescriptorPools);
            commandList.DescriptorPools.Clear();

            // CPU-side only, and already replayed at submission: unlike the GPU resources above, they need no fence
            commandList.RecordedTransitions.Clear();
            RecordedTransitionLists.Release(commandList.RecordedTransitions);

            commandList.Builder.CommandBufferPool.RecycleObject(commandListFenceValue, commandList.NativeCommandBuffer);
        }

        internal void Collect(NativeResource nativeResource)
        {
            nativeResourceCollector.Add(Frames.CurrentFrame, nativeResource);
        }

        /// <summary>
        ///   The number of native objects of destroyed resources that wait for the GPU to be done with them.
        /// </summary>
        internal int PendingNativeResourceCount => nativeResourceCollector.Count;

        /// <summary>
        ///   Tags a Graphics Resource as no having alive references, meaning it should be safe to dispose it
        ///   or discard its contents during the next <see cref="CommandList.MapSubResource"/> or <c>SetData</c> operation.
        /// </summary>
        /// <param name="resourceLink">
        ///   A <see cref="GraphicsResourceLink"/> object identifying the Graphics Resource along some related allocation information.
        /// </param>
        internal partial void TagResourceAsNotAlive(GraphicsResourceLink resourceLink)
        {
            switch (resourceLink.Resource)
            {
                case Texture texture:
                    if (texture.Usage == GraphicsResourceUsage.Dynamic)
                    {
                        // Increase the reference count until GPU is done with the resource
                        resourceLink.ReferenceCount++;
                        graphicsResourceLinkCollector.Add(Frames.CurrentFrame, resourceLink);
                    }
                    break;

                case Buffer buffer:
                    if (buffer.Usage == GraphicsResourceUsage.Dynamic)
                    {
                        // Increase the reference count until GPU is done with the resource
                        resourceLink.ReferenceCount++;
                        graphicsResourceLinkCollector.Add(Frames.CurrentFrame, resourceLink);
                    }
                    break;

                case QueryPool _:
                    resourceLink.ReferenceCount++;
                    graphicsResourceLinkCollector.Add(Frames.CurrentFrame, resourceLink);
                    break;
            }
        }

        /// <summary>
        ///   A timeline semaphore whose values are signaled in order, each by one queue submission.
        /// </summary>
        /// <remarks>
        ///   A submission signals <see cref="NextFenceValue"/>, then calls <see cref="MarkSignaled"/>, under the lock of the <see cref="CommandQueue"/> that owns the semaphore.
        /// </remarks>
        internal sealed unsafe class FenceHelper : IDisposable
        {
            private readonly GraphicsDevice graphicsDevice;
            public readonly VkSemaphore Semaphore;

            private ulong nextFenceValue = 1;
            private ulong lastSignaledValue;
            private ulong lastCompletedFence;

            public FenceHelper(GraphicsDevice graphicsDevice)
            {
                this.graphicsDevice = graphicsDevice;
                var timelineInfo = new VkSemaphoreTypeCreateInfo { sType = VkStructureType.SemaphoreTypeCreateInfo, semaphoreType = VkSemaphoreType.Timeline };
                var createInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo, pNext = &timelineInfo };
                graphicsDevice.CheckResult(graphicsDevice.NativeDeviceApi.vkCreateSemaphore(&createInfo, null, out Semaphore));
            }

            /// <summary>
            ///   Gets the value the next submission signals.
            /// </summary>
            public ulong NextFenceValue => Volatile.Read(ref nextFenceValue);

            /// <summary>
            ///   Gets the last value a submission signals, or 0 if none does.
            /// </summary>
            public ulong LastSignaledValue => Volatile.Read(ref lastSignaledValue);

            /// <summary>
            ///   Gets the last value known to be completed by the GPU.
            /// </summary>
            public ulong LastCompletedFence => Volatile.Read(ref lastCompletedFence);

            /// <summary>
            ///   Gets the sync point of the last signal: once it is completed, all the work signaled on this semaphore is.
            /// </summary>
            public GpuSyncPoint LastSignaled => new(this, LastSignaledValue);

            /// <summary>
            ///   Records that a submission signals <paramref name="fenceValue"/>, which must be <see cref="NextFenceValue"/>.
            /// </summary>
            /// <returns>The sync point of the signaled value.</returns>
            internal GpuSyncPoint MarkSignaled(ulong fenceValue)
            {
                Debug.Assert(fenceValue == nextFenceValue);
                Volatile.Write(ref lastSignaledValue, fenceValue);
                Volatile.Write(ref nextFenceValue, fenceValue + 1);
                return new GpuSyncPoint(this, fenceValue);
            }

            internal ulong GetCompletedValue()
            {
                ulong result = 0;
                var vkResult = graphicsDevice.NativeDeviceApi.vkGetSemaphoreCounterValue(Semaphore, &result);
                return CheckLost(vkResult, result, "vkGetSemaphoreCounterValue");
            }

            /// <summary>
            ///   A lost device fails the call, or reports the counter as <c>UINT64_MAX</c> (NVIDIA). Every submit then looks
            ///   complete, and its pending command buffers would be reused (the driver crashes on the next submit).
            /// </summary>
            /// <returns>The completed value; <c>UINT64_MAX</c> once the loss was reported, so teardown can release everything.</returns>
            private ulong CheckLost(VkResult vkResult, ulong completedValue, string call)
            {
                if (vkResult != VkResult.ErrorDeviceLost && completedValue != ulong.MaxValue)
                {
                    graphicsDevice.CheckResult(vkResult, call);
                    return completedValue;
                }

                if (graphicsDevice.deviceLost)
                    return ulong.MaxValue;
                graphicsDevice.CheckResult(VkResult.ErrorDeviceLost, call);
                return ulong.MaxValue;
            }

            internal bool IsFenceCompleteInternal(ulong fenceValue)
            {
                // Try to avoid checking the fence if possible
                if (fenceValue <= LastCompletedFence)
                    return true;

                return fenceValue <= UpdateLastCompletedFence(GetCompletedValue());
            }

            /// <returns><see langword="true"/> if the value was reached; <see langword="false"/> if the wait timed out.</returns>
            /// <exception cref="InvalidOperationException"><paramref name="fenceValue"/> is not signaled yet, so the wait would never end.</exception>
            internal bool WaitForFenceCPUInternal(ulong fenceValue, int millisecondsTimeout)
            {
                if (IsFenceCompleteInternal(fenceValue))
                    return true;

                // Nothing will ever signal a value above the last signaled one
                var lastSignaled = LastSignaledValue;
                if (fenceValue > lastSignaled)
                    throw new InvalidOperationException($"Waiting on fence value {fenceValue}, but the last value signaled is {lastSignaled}.");

                var semaphore = Semaphore;
                var waitInfo = new VkSemaphoreWaitInfo
                {
                    sType = VkStructureType.SemaphoreWaitInfo,
                    semaphoreCount = 1,
                    pSemaphores = &semaphore,
                    pValues = &fenceValue,
                };
                var timeoutInNanoseconds = millisecondsTimeout == Timeout.Infinite ? ulong.MaxValue : (ulong) millisecondsTimeout * 1_000_000;
                var vkResult = graphicsDevice.NativeDeviceApi.vkWaitSemaphores(&waitInfo, timeoutInNanoseconds);
                if (vkResult == VkResult.Timeout)
                    return false;

                // On a lost device the wait returns at once, and only the counter shows the loss
                UpdateLastCompletedFence(Math.Max(fenceValue, CheckLost(vkResult, GetCompletedValue(), "vkWaitSemaphores")));
                return true;
            }

            // Several threads update it: it only moves forward
            private ulong UpdateLastCompletedFence(ulong completedValue)
            {
                var current = LastCompletedFence;
                while (completedValue > current)
                {
                    var previous = Interlocked.CompareExchange(ref lastCompletedFence, completedValue, current);
                    if (previous == current)
                        return completedValue;
                    current = previous;
                }
                return current;
            }

            public void Dispose()
            {
                graphicsDevice.NativeDeviceApi.vkDestroySemaphore(Semaphore);
            }
        }
    }

    internal abstract class ResourcePool<T> : ComponentBase
    {
        protected readonly GraphicsDevice GraphicsDevice;
        private readonly Queue<KeyValuePair<ulong, T>> liveObjects = new();
        private readonly bool threadsafe;

        protected ResourcePool(GraphicsDevice graphicsDevice, bool threadsafe)
        {
            GraphicsDevice = graphicsDevice;
            this.threadsafe = threadsafe;
        }

        public T GetObject(ulong completedFenceValue)
        {
            using (OptionalLock.Lock(liveObjects, threadsafe))
            {
                // Check if first allocator is ready for reuse
                if (liveObjects.Count > 0)
                {
                    var firstAllocator = liveObjects.Peek();
                    if (firstAllocator.Key <= completedFenceValue)
                    {
                        liveObjects.Dequeue();
                        ResetObject(firstAllocator.Value);
                        return firstAllocator.Value;
                    }
                }

                return CreateObject();
            }
        }

        public void RecycleObject(ulong fenceValue, T obj)
        {
            using (OptionalLock.Lock(liveObjects, threadsafe))
            {
                liveObjects.Enqueue(new KeyValuePair<ulong, T>(fenceValue, obj));
            }
        }

        protected abstract T CreateObject();

        protected abstract void ResetObject(T obj);

        protected virtual void DestroyObject(T obj)
        {
        }

        protected override void Destroy()
        {
            using (OptionalLock.Lock(liveObjects, threadsafe))
            { 
                foreach (var item in liveObjects)
                {
                    DestroyObject(item.Value);
                }
            }

            base.Destroy();
        }

        // TODO: do we want to use spinlock instead? (need to measure impact, not good if too long wait)
        private struct OptionalLock : IDisposable
        {
            private readonly object lockObject;
            private readonly bool locked;

            // Use a private constructor to force usage through the static factory methods
            private OptionalLock(object lockObject, bool locked)
            {
                this.lockObject = lockObject;
                this.locked = locked;
            }

            public void Dispose()
            {
                if (locked)
                {
                    Monitor.Exit(lockObject);
                }
            }

            // Factory method for a locked scope
            public static OptionalLock Lock(object lockObject, bool useLock)
            {
                // TODO: do we want to use spinlock instead?
                if (useLock)
                {
                    useLock = false;
                    Monitor.Enter(lockObject, ref useLock);
                }
                return new OptionalLock(lockObject, useLock);
            }
        }
    }

    internal class CommandBufferPool : ResourcePool<VkCommandBuffer>
    {
        private readonly VkCommandPool commandPool;

        /// <summary>
        ///   Creates a pool of command buffers for a queue family, by default the one of the graphics queue.
        /// </summary>
        public unsafe CommandBufferPool(GraphicsDevice graphicsDevice, bool threadsafe, uint? queueFamilyIndex = null) : base(graphicsDevice, threadsafe)
        {
            var commandPoolCreateInfo = new VkCommandPoolCreateInfo
            {
                sType = VkStructureType.CommandPoolCreateInfo,
                queueFamilyIndex = queueFamilyIndex ?? graphicsDevice.GraphicsQueue.FamilyIndex,
                flags = VkCommandPoolCreateFlags.ResetCommandBuffer
            };

            GraphicsDevice.CheckResult(graphicsDevice.NativeDeviceApi.vkCreateCommandPool(&commandPoolCreateInfo, null, out commandPool));
        }

        protected override unsafe VkCommandBuffer CreateObject()
        {
            // No allocator ready to be used, let's create a new one
            var commandBufferAllocationInfo = new VkCommandBufferAllocateInfo
            {
                sType = VkStructureType.CommandBufferAllocateInfo,
                level = VkCommandBufferLevel.Primary,
                commandPool = commandPool,
                commandBufferCount = 1,
            };

            VkCommandBuffer commandBuffer;
            GraphicsDevice.NativeDeviceApi.vkAllocateCommandBuffers(&commandBufferAllocationInfo, &commandBuffer);
            return commandBuffer;
        }

        protected override void ResetObject(VkCommandBuffer obj)
        {
            GraphicsDevice.NativeDeviceApi.vkResetCommandBuffer(obj, VkCommandBufferResetFlags.None);
        }

        protected override unsafe void Destroy()
        {
            base.Destroy();

            GraphicsDevice.NativeDeviceApi.vkDestroyCommandPool(commandPool, null);
        }
    }

    internal class HeapPool : ResourcePool<VkDescriptorPool>
    {
        public HeapPool(GraphicsDevice graphicsDevice, bool threadsafe) : base(graphicsDevice, threadsafe)
        {
        }

        protected override unsafe VkDescriptorPool CreateObject()
        {
            // No allocator ready to be used, let's create a new one
            var poolSizes = GraphicsDevice.MaxDescriptorTypeCounts
                .Select((count, index) => new VkDescriptorPoolSize { type = (VkDescriptorType)index, descriptorCount = count })
                .Where(size => size.descriptorCount > 0)
                .ToArray();

            fixed (VkDescriptorPoolSize* fPoolSizes = poolSizes) { // null if array is empty or null
                var descriptorPoolCreateInfo = new VkDescriptorPoolCreateInfo
                {
                    sType = VkStructureType.DescriptorPoolCreateInfo,
                    poolSizeCount = (uint)poolSizes.Length,
                    pPoolSizes = fPoolSizes,
                    maxSets = GraphicsDevice.MaxDescriptorSetCount,
                };
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateDescriptorPool(&descriptorPoolCreateInfo, null, out var descriptorPool));
                return descriptorPool;
            }
        }

        protected override void ResetObject(VkDescriptorPool obj)
        {
            GraphicsDevice.NativeDeviceApi.vkResetDescriptorPool(obj, VkDescriptorPoolResetFlags.None);
        }

        protected override unsafe void DestroyObject(VkDescriptorPool obj)
        {
            GraphicsDevice.NativeDeviceApi.vkDestroyDescriptorPool(obj, null);
        }
    }

    internal struct NativeResource
    {
        public VkDebugReportObjectTypeEXT type;

        public ulong handle;

        public NativeResource(VkDebugReportObjectTypeEXT type, ulong handle)
        {
            this.type = type;
            this.handle = handle;
        }

        public static unsafe implicit operator NativeResource(VkBuffer handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.Buffer, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkBufferView handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.BufferView, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkImage handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.Image, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkImageView handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.ImageView, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkDeviceMemory handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.DeviceMemory, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkSampler handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.Sampler, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkSemaphore handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.Semaphore, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkFence handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.Fence, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkQueryPool handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.QueryPool, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkPipeline handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.Pipeline, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkPipelineLayout handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.PipelineLayout, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkDescriptorSetLayout handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.DescriptorSetLayout, *(ulong*)&handle);
        }

        public static unsafe implicit operator NativeResource(VkSamplerYcbcrConversion handle)
        {
            return new NativeResource(VkDebugReportObjectTypeEXT.SamplerYcbcrConversion, *(ulong*)&handle);
        }

        public unsafe void Destroy(GraphicsDevice device)
        {
            var handleCopy = handle;

            switch (type)
            {
                case VkDebugReportObjectTypeEXT.Buffer:
                    device.NativeDeviceApi.vkDestroyBuffer(*(VkBuffer*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.BufferView:
                    device.NativeDeviceApi.vkDestroyBufferView(*(VkBufferView*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.Image:
                    device.NativeDeviceApi.vkDestroyImage(*(VkImage*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.ImageView:
                    device.NativeDeviceApi.vkDestroyImageView(*(VkImageView*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.DeviceMemory:
                    device.NativeDeviceApi.vkFreeMemory(*(VkDeviceMemory*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.Sampler:
                    device.NativeDeviceApi.vkDestroySampler(*(VkSampler*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.Semaphore:
                    device.NativeDeviceApi.vkDestroySemaphore(*(VkSemaphore*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.Fence:
                    device.NativeDeviceApi.vkDestroyFence(*(VkFence*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.QueryPool:
                    device.NativeDeviceApi.vkDestroyQueryPool(*(VkQueryPool*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.Pipeline:
                    device.NativeDeviceApi.vkDestroyPipeline(*(VkPipeline*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.PipelineLayout:
                    device.NativeDeviceApi.vkDestroyPipelineLayout(*(VkPipelineLayout*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.DescriptorSetLayout:
                    device.NativeDeviceApi.vkDestroyDescriptorSetLayout(*(VkDescriptorSetLayout*)&handleCopy, null);
                    break;
                case VkDebugReportObjectTypeEXT.SamplerYcbcrConversion:
                    device.NativeDeviceApi.vkDestroySamplerYcbcrConversion(*(VkSamplerYcbcrConversion*)&handleCopy, null);
                    break;
            }
        }
    }

    internal class GraphicsResourceLinkCollector : TemporaryResourceCollector<GraphicsResourceLink>
    {
        public GraphicsResourceLinkCollector(GraphicsDevice graphicsDevice) : base(graphicsDevice)
    {
        }

        protected override void ReleaseObject(GraphicsResourceLink item)
        {
            item.ReferenceCount--;
        }
    }

    internal class NativeResourceCollector : TemporaryResourceCollector<NativeResource>
    {
        public NativeResourceCollector(GraphicsDevice graphicsDevice) : base(graphicsDevice)
    {
        }

        protected override void ReleaseObject(NativeResource item)
        {
            item.Destroy(GraphicsDevice);
        }
    }

    internal abstract class TemporaryResourceCollector<T> : IDisposable
    {
        protected readonly GraphicsDevice GraphicsDevice;
        private readonly Queue<KeyValuePair<ulong, T>> items = new();

        protected TemporaryResourceCollector(GraphicsDevice graphicsDevice)
        {
            GraphicsDevice = graphicsDevice;
        }

        public void Add(ulong frame, T item)
        {
            lock (items)
            {
                items.Enqueue(new KeyValuePair<ulong, T>(frame, item));
            }
        }

        public int Count
        {
            get
            {
                lock (items)
                {
                    return items.Count;
                }
            }
        }

        public void Release()
        {
            lock (items)
            {
                while (items.Count > 0 && GraphicsDevice.Frames.IsCompleted(items.Peek().Key))
                {
                    ReleaseObject(items.Dequeue().Value);
                }
            }
        }

        protected abstract void ReleaseObject(T item);

        public void Dispose()
        {
            while (items.Count > 0)
            {
                ReleaseObject(items.Dequeue().Value);
            }
        }
    }
}
#endif
