// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Diagnostics;
using System.Linq;
using Stride.Core;
using Vortice.Vulkan;

namespace Stride.Graphics
{
    /// <summary>
    /// Graphics presenter for SwapChain.
    /// </summary>
    public class SwapChainGraphicsPresenter : GraphicsPresenter
    {
        private VkSwapchainKHR swapChain;
        private VkSurfaceKHR surface;

        private Texture backBuffer;

        // As many as swapchain backbuffer
        private VkSemaphore[] submitSemaphores;
        private SwapChainImageInfo[] swapchainImages;
        private uint currentBufferIndex;

        private const int kNumberOfFramesInFlight = 2;
        private int currentFrameIndex = 0;
        private int acquireRecreateDepth;
        // Out of date while the surface is 0x0 (minimized window)
        private bool recreationPending;
        // The present mode is fixed when the swapchain is created: Immediate or One
        private PresentInterval swapChainPresentInterval;
        private VkSemaphore[] acquireSemaphores;
        private VkFence[] frameFences;

        private struct SwapChainImageInfo
        {
            public VkImage NativeImage;
            public VkImageView NativeColorAttachmentView;
        }

        public unsafe SwapChainGraphicsPresenter(GraphicsDevice device, PresentationParameters presentationParameters)
            : base(device, presentationParameters)
        {
            PresentInterval = presentationParameters.PresentationInterval;

            backBuffer = new Texture(device);

            CreateSurface();

            // Initialize the swap chain
            CreateSwapChain(Description.BackBufferWidth, Description.BackBufferHeight, Description.BackBufferFormat);
        }

        public override Texture BackBuffer
        {
            get
            {
                return backBuffer;
            }
        }

        public override object NativePresenter
        {
            get
            {
                return swapChain;
            }
        }

        public override bool IsFullScreen
        {
            get
            {
                //return swapChain.IsFullScreen;
                return false;
            }

            set
            {
//#if !STRIDE_PLATFORM_UWP
//                if (swapChain == null)
//                    return;

//                var outputIndex = Description.PreferredFullScreenOutputIndex;

//                // no outputs connected to the current graphics adapter
//                var output = GraphicsDevice.Adapter != null && outputIndex < GraphicsDevice.Adapter.Outputs.Length ? GraphicsDevice.Adapter.Outputs[outputIndex] : null;

//                Output currentOutput = null;

//                try
//                {
//                    VkBool32 isCurrentlyFullscreen;
//                    swapChain.GetFullscreenState(out isCurrentlyFullscreen, out currentOutput);

//                    // check if the current fullscreen monitor is the same as new one
//                    if (isCurrentlyFullscreen == value && output != null && currentOutput != null && currentOutput.NativePointer == output.NativeOutput.NativePointer)
//                        return;
//                }
//                finally
//                {
//                    if (currentOutput != null)
//                        currentOutput.Dispose();
//                }

//                bool switchToFullScreen = value;
//                // If going to fullscreen mode: call 1) SwapChain.ResizeTarget 2) SwapChain.IsFullScreen
//                var description = new ModeDescription(backBuffer.ViewWidth, backBuffer.ViewHeight, Description.RefreshRate.ToSharpDX(), (SharpDX.DXGI.Format)Description.BackBufferFormat);
//                if (switchToFullScreen)
//                {
//                    // Force render target destruction
//                    // TODO: We should track all user created render targets that points to back buffer as well (or deny their creation?)
//                    backBuffer.OnDestroyed(true);

//                    OnDestroyed(true);

//                    Description.IsFullScreen = true;

//                    OnRecreated();
//                }
//                else
//                {
//                    Description.IsFullScreen = false;
//                    swapChain.IsFullScreen = false;

//                    // call 1) SwapChain.IsFullScreen 2) SwapChain.Resize
//                    Resize(backBuffer.ViewWidth, backBuffer.ViewHeight, backBuffer.ViewFormat);
//                }

//                // If going to window mode:
//                if (!switchToFullScreen)
//                {
//                    // call 1) SwapChain.IsFullScreen 2) SwapChain.Resize
//                    description.RefreshRate = new SharpDX.DXGI.Rational(0, 0);
//                    swapChain.ResizeTarget(ref description);
//                }
//#endif
            }
        }


        public override unsafe void Present()
        {
            // Code is inspired from https://docs.vulkan.org/guide/latest/swapchain_semaphore_reuse.html (good code example)
            // except we start the loop from vkQueueSubmit+vkQueuePresent and then proceed with preparing next frame resources

            lock (GraphicsDevice.QueueLock)
            {
                // Signal semaphore (that we will wait on during present for GPU=>GPU sync, to make sure all previous command buffers have been executed)
                var submitSemaphore = submitSemaphores[currentBufferIndex];
                var waitInfo = GraphicsDevice.SemaphoreSubmit(GraphicsDevice.FrameFence.Semaphore, GraphicsDevice.FrameFence.NextFenceValue - 1);
                var signalInfo = GraphicsDevice.SemaphoreSubmit(submitSemaphore);
                var submitInfo = new VkSubmitInfo2
                {
                    sType = VkStructureType.SubmitInfo2,
                    waitSemaphoreInfoCount = 1,
                    pWaitSemaphoreInfos = &waitInfo,
                    signalSemaphoreInfoCount = 1,
                    pSignalSemaphoreInfos = &signalInfo,
                };

                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkQueueSubmit2(GraphicsDevice.NativeCommandQueue, 1, &submitInfo, frameFences[currentFrameIndex]));

                var currentBufferIndexCopy = currentBufferIndex;
                var swapChainCopy = swapChain;
                var presentInfo = new VkPresentInfoKHR
                {
                    sType = VkStructureType.PresentInfoKHR,
                    swapchainCount = 1,
                    pSwapchains = &swapChainCopy,
                    pImageIndices = &currentBufferIndexCopy,
                    waitSemaphoreCount = 1,
                    pWaitSemaphores = &submitSemaphore,
                };

                // Present
                var presentResult = GraphicsDevice.NativeDeviceApi.vkQueuePresentKHR(GraphicsDevice.NativeCommandQueue, &presentInfo);
                if (presentResult == VkResult.ErrorOutOfDateKHR || presentResult == VkResult.SuboptimalKHR || presentResult == VkResult.ErrorSurfaceLostKHR)
                {
                    // Resize/rotation (OutOfDate/Suboptimal) or Android suspend (SurfaceLost) — recreate.
                    OnRecreated();
                    return;
                }

                GraphicsDevice.CheckResult(presentResult);
            }

            if (GetSwapChainPresentInterval() != swapChainPresentInterval)
            {
                OnRecreated();
                return;
            }

            currentFrameIndex = (currentFrameIndex + 1) % kNumberOfFramesInFlight;

            // Wait for frame fence to be available
            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkWaitForFences(GraphicsDevice.NativeDevice, frameFences[currentFrameIndex], VkBool32.True, ulong.MaxValue));
            GraphicsDevice.NativeDeviceApi.vkResetFences(GraphicsDevice.NativeDevice, frameFences[currentFrameIndex]);

            AcquireNextImage();
        }

        // Vulkan has no present mode that waits for two refresh periods: Two presents as One
        private PresentInterval GetSwapChainPresentInterval()
            => (GraphicsDevice.Tags.Get(ForcedPresentInterval) ?? PresentInterval) == PresentInterval.Immediate
                ? PresentInterval.Immediate
                : PresentInterval.One;

        /// <summary>
        ///   Acquires the next swapchain image and points the back buffer at it.
        /// </summary>
        /// <remarks>
        ///   The tracked layout is reset to <see cref="VkImageLayout.Undefined"/> here rather than seeded to
        ///   Present at creation. A layout transition is a use of the image, and the specification permits
        ///   use only between acquisition and presentation.
        /// </remarks>
        private unsafe void AcquireNextImage()
        {
            // Get next image
            var result = GraphicsDevice.NativeDeviceApi.vkAcquireNextImageKHR(GraphicsDevice.NativeDevice, swapChain, ulong.MaxValue, acquireSemaphores[currentFrameIndex], VkFence.Null, out currentBufferIndex);
            if (result == VkResult.ErrorOutOfDateKHR || result == VkResult.ErrorSurfaceLostKHR)
            {
                // No image acquired: the surface changed while the swapchain was being (re)created
                // (continuous interactive resize) or was lost. Recreate against the current surface
                // state; bounded, as each attempt re-queries the surface so it converges once the
                // surface settles.
                if (acquireRecreateDepth >= 3)
                    throw new InvalidOperationException($"Could not acquire swapchain image: {result}");
                acquireRecreateDepth++;
                try { OnRecreated(); }
                finally { acquireRecreateDepth--; }
                return;
            }

            // SuboptimalKHR is a success code: an image was acquired and the semaphore will be
            // signaled; the next Present reports it again and recreates the swapchain.
            if (result != VkResult.SuboptimalKHR)
            {
                GraphicsDevice.CheckResult(result, "vkAcquireNextImageKHR");
            }

            // Flip render targets
            backBuffer.SetNativeHandles(swapchainImages[currentBufferIndex].NativeImage, swapchainImages[currentBufferIndex].NativeColorAttachmentView);

            backBuffer.NativeLayout = VkImageLayout.Undefined;
            backBuffer.NativeAccessMask = VkAccessFlags.None;
            backBuffer.NativePipelineStageMask = VkPipelineStageFlags.TopOfPipe;
            backBuffer.LayoutTracker.Set(uint.MaxValue, BarrierLayout.Undefined);

            lock (GraphicsDevice.QueueLock)
            {
                // The layouts the submissions left belong to the previous image
                backBuffer.SubmittedLayouts = default;

                // Signal vkAcquireNextImageKHR Fence => GraphicsDevice.CommandList (so that next command list will wait for this to complete)
                var commandListFenceValue = GraphicsDevice.CommandListFence.NextFenceValue++;
                var nextCommandListFenceValue = commandListFenceValue + 1;
                var waitInfos = stackalloc VkSemaphoreSubmitInfo[]
                {
                    GraphicsDevice.SemaphoreSubmit(GraphicsDevice.CommandListFence.Semaphore, commandListFenceValue),
                    GraphicsDevice.SemaphoreSubmit(acquireSemaphores[currentFrameIndex]),
                };
                var signalInfo = GraphicsDevice.SemaphoreSubmit(GraphicsDevice.CommandListFence.Semaphore, nextCommandListFenceValue);
                var submitInfo = new VkSubmitInfo2
                {
                    sType = VkStructureType.SubmitInfo2,
                    waitSemaphoreInfoCount = 2,
                    pWaitSemaphoreInfos = &waitInfos[0],
                    signalSemaphoreInfoCount = 1,
                    pSignalSemaphoreInfos = &signalInfo,
                };

                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkQueueSubmit2(GraphicsDevice.NativeCommandQueue, 1, &submitInfo, VkFence.Null));
            }
        }

        public override void BeginDraw(CommandList commandList)
        {
            // The back buffer has no acquired swapchain image until the deferred recreation runs
            if (recreationPending)
                return;

            base.BeginDraw(commandList);
            backBuffer.IsInitialized = false;
        }

        public override void EndDraw(CommandList commandList, bool present)
        {
            // Transition the back-buffer to Present before vkQueuePresentKHR sees it.
            // Skipped when the caller won't actually Present (no-draw frames, headless tests).
            if (present)
                commandList.ResourceBarrierTransition(BackBuffer, BarrierLayout.Present);
        }

        protected override void OnNameChanged()
        {
            base.OnNameChanged();
        }

        /// <inheritdoc/>
        protected internal override unsafe void OnDestroyed(bool immediately = false)
        {
            DestroySwapchain();

            GraphicsDevice.NativeInstanceApi.vkDestroySurfaceKHR(GraphicsDevice.NativeInstance, surface, null);
            surface = VkSurfaceKHR.Null;

            base.OnDestroyed(immediately);
        }

        /// <inheritdoc/>
        public override void OnRecreated()
        {
            // Don't seem to get any crashes for calling the following, looks like standard swapchain recreation code.
            // For the time being, comment out the not implemented exception.
            // throw new NotImplementedException();

            base.OnRecreated();

            RecreateBackBuffer(backBuffer.Width, backBuffer.Height, backBuffer.Format);
        }

        /// <inheritdoc/>
        internal override bool CanPresentFrame()
        {
            if (recreationPending)
            {
                OnRecreated();
            }

            return !recreationPending;
        }

        private unsafe bool IsSurfaceEmpty()
        {
            // No surface (after OnDestroyed) or a failed query: left to CreateSwapChain
            if (surface == VkSurfaceKHR.Null)
            {
                return false;
            }
            var result = GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(GraphicsDevice.NativePhysicalDevice, surface, out var surfaceCapabilities);
            return result == VkResult.Success
                && (surfaceCapabilities.currentExtent.width == 0 || surfaceCapabilities.currentExtent.height == 0);
        }

        protected override void ResizeBackBuffer(int width, int height, PixelFormat format)
        {
            RecreateBackBuffer(width, height, format);
        }

        private void RecreateBackBuffer(int width, int height, PixelFormat format)
        {
            // A swapchain cannot be 0x0: keep the current one until the window is restored;
            // Description keeps the requested size and format, which CreateSwapChain reads then
            if (IsSurfaceEmpty())
            {
                recreationPending = true;
                return;
            }
            recreationPending = false;

            // Manually update all children textures
            var fastList = DestroyChildrenTextures(backBuffer);

            CreateSwapChain(width, height, format);

            foreach (var texture in fastList)
            {
                texture.InitializeFrom(backBuffer, texture.ViewDescription);
            }
        }

        protected override void ResizeDepthStencilBuffer(int width, int height, PixelFormat format)
        {
            var newTextureDescription = DepthStencilBuffer.Description;
            newTextureDescription.Width = width;
            newTextureDescription.Height = height;

            // Manually update all children textures
            var fastList = DestroyChildrenTextures(DepthStencilBuffer);

            // Manually update the texture
            DepthStencilBuffer.OnDestroyed(true);

            // Put it in our back buffer texture
            DepthStencilBuffer.InitializeFrom(newTextureDescription);

            foreach (var texture in fastList)
            {
                texture.InitializeFrom(DepthStencilBuffer, texture.ViewDescription);
            }
        }


        private unsafe void DestroySwapchain()
        {
            if (swapChain == VkSwapchainKHR.Null)
                return;

            GraphicsDevice.WaitIdle();

            backBuffer.OnDestroyed(true);

            foreach (var semaphore in submitSemaphores)
            {
                GraphicsDevice.NativeDeviceApi.vkDestroySemaphore(GraphicsDevice.NativeDevice, semaphore);
            }
            submitSemaphores = null;

            foreach (var swapchainImage in swapchainImages)
            {
                GraphicsDevice.NativeDeviceApi.vkDestroyImageView(GraphicsDevice.NativeDevice, swapchainImage.NativeColorAttachmentView, null);
            }
            swapchainImages = null;

            for (int i = 0; i < kNumberOfFramesInFlight; i++)
            {
                GraphicsDevice.NativeDeviceApi.vkDestroySemaphore(GraphicsDevice.NativeDevice, acquireSemaphores[i]);
                GraphicsDevice.NativeDeviceApi.vkDestroyFence(GraphicsDevice.NativeDevice, frameFences[i]);
            }
            acquireSemaphores = null;
            frameFences = null;

            GraphicsDevice.NativeDeviceApi.vkDestroySwapchainKHR(GraphicsDevice.NativeDevice, swapChain, null);
            swapChain = VkSwapchainKHR.Null;
        }

        private unsafe void CreateSwapChain(int width, int height, PixelFormat desiredFormat)
        {
            // Surface lost (Android suspend) — recreate from the current native window before any query.
            var probeResult = GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(GraphicsDevice.NativePhysicalDevice, surface, out _);
            if (probeResult == VkResult.ErrorSurfaceLostKHR)
                RecreateSurface();

            var formats = new[] { desiredFormat, PixelFormat.B8G8R8A8_UNorm_SRgb, PixelFormat.R8G8B8A8_UNorm_SRgb, PixelFormat.B8G8R8A8_UNorm, PixelFormat.R8G8B8A8_UNorm };

            foreach (var format in formats)
            {
                var nativeFromat = VulkanConvertExtensions.ConvertPixelFormat(format);

                GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceFormatProperties(GraphicsDevice.NativePhysicalDevice, nativeFromat, out var formatProperties);

                if ((formatProperties.optimalTilingFeatures & VkFormatFeatureFlags.ColorAttachment) != 0)
                {
                    Description.BackBufferFormat = format;
                    if (format != desiredFormat)
                    {
                        // Investigate what formats we want to allow if desired format can't be created
                        if (Debugger.IsAttached) Debugger.Break();
                    }
                    break;
                }
            }

            // Queue
            // TODO VULKAN: Queue family is needed when creating the Device, so here we can just do a sanity check?
            GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(GraphicsDevice.NativePhysicalDevice, out uint queueFamilyCount);
            Span<VkQueueFamilyProperties> queueFamilies = stackalloc VkQueueFamilyProperties[(int)queueFamilyCount];
            GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(GraphicsDevice.NativePhysicalDevice, queueFamilies);
            var queueNodeIndex = queueFamilies.ToArray()
                .Where((properties, index) => (properties.queueFlags & VkQueueFlags.Graphics) != 0 && GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(GraphicsDevice.NativePhysicalDevice, (uint)index, surface, out var supported) == VkResult.Success && supported)
                .Select((properties, index) => index).First();

            // Surface format. A failed query reports no format, and the fallback below then reads
            // the first one, so check it here.
            GraphicsDevice.CheckResult(
                GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(GraphicsDevice.NativePhysicalDevice, surface, out uint surfaceFormatCount),
                "vkGetPhysicalDeviceSurfaceFormatsKHR");
            Span<VkSurfaceFormatKHR> surfaceFormats = stackalloc VkSurfaceFormatKHR[(int)surfaceFormatCount];
            GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(GraphicsDevice.NativePhysicalDevice, surface, surfaceFormats);
            var backBufferFormat = VulkanConvertExtensions.ConvertPixelFormat(Description.BackBufferFormat);
            if ((surfaceFormats.Length != 1 || surfaceFormats[0].format != VkFormat.Undefined) &&
                !surfaceFormats.ToArray().Any(x => x.format == backBufferFormat))
            {
                // Requested format not available as a surface format (e.g. R8G8B8A8 requested but only B8G8R8A8 available).
                // Try the RGB<->BGR swapped equivalent before falling back to the first available format.
                var swappedFormat = backBufferFormat switch
                {
                    VkFormat.R8G8B8A8Unorm => VkFormat.B8G8R8A8Unorm,
                    VkFormat.B8G8R8A8Unorm => VkFormat.R8G8B8A8Unorm,
                    VkFormat.R8G8B8A8Srgb => VkFormat.B8G8R8A8Srgb,
                    VkFormat.B8G8R8A8Srgb => VkFormat.R8G8B8A8Srgb,
                    _ => backBufferFormat,
                };
                backBufferFormat = surfaceFormats.ToArray().Any(x => x.format == swappedFormat)
                    ? swappedFormat
                    : surfaceFormats[0].format;
                Description.BackBufferFormat = VulkanConvertExtensions.ConvertPixelFormat(backBufferFormat);
            }

            // Create swapchain. A failed query leaves the capabilities zeroed, which silently builds
            // a 0x0 depth buffer and an invalid preTransform, so report it here rather than let
            // vkCreateSwapchainKHR fail with a generic error further down.
            GraphicsDevice.CheckResult(
                GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(GraphicsDevice.NativePhysicalDevice, surface, out var surfaceCapabilities),
                "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");

            // Match currentTransform so the engine skips the rotation compose pass (saves a vsync
            // on Android tile-based GPUs). Renderer folds the rotation into the projection.
            var preTransform = surfaceCapabilities.currentTransform;
            SurfaceRotation = preTransform switch
            {
                VkSurfaceTransformFlagsKHR.Rotate90 => SurfaceRotation.Rotate90,
                VkSurfaceTransformFlagsKHR.Rotate180 => SurfaceRotation.Rotate180,
                VkSurfaceTransformFlagsKHR.Rotate270 => SurfaceRotation.Rotate270,
                _ => SurfaceRotation.Identity,
            };
            // With Rotate90/270 the swapchain images are in device-natural orientation: swap W/H.
            var rotated = SurfaceRotation is SurfaceRotation.Rotate90 or SurfaceRotation.Rotate270;
            var swapchainWidth = rotated ? (int)surfaceCapabilities.currentExtent.height : (int)surfaceCapabilities.currentExtent.width;
            var swapchainHeight = rotated ? (int)surfaceCapabilities.currentExtent.width : (int)surfaceCapabilities.currentExtent.height;

            if (!Description.SkipBackBufferClampToWindow)
            {
                Description.BackBufferWidth = swapchainWidth;
                Description.BackBufferHeight = swapchainHeight;
                // The depth-stencil was created with the pre-clamp Description size at presenter
                // construction (before this method runs); re-size it to match the swapchain extent
                // so attachments don't mismatch (Android Vulkan, rotated surfaces).
                if (DepthStencilBuffer != null
                    && (DepthStencilBuffer.Description.Width != Description.BackBufferWidth
                        || DepthStencilBuffer.Description.Height != Description.BackBufferHeight))
                {
                    ResizeDepthStencilBuffer(Description.BackBufferWidth, Description.BackBufferHeight, DepthStencilBuffer.ViewFormat);
                }
            }

            // Buffer count
            uint desiredImageCount = Math.Max(surfaceCapabilities.minImageCount, 2);
            if (surfaceCapabilities.maxImageCount > 0 && desiredImageCount > surfaceCapabilities.maxImageCount)
            {
                desiredImageCount = surfaceCapabilities.maxImageCount;
            }

            // Find present mode
            GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(GraphicsDevice.NativePhysicalDevice, surface, out uint presentModeCount);
            Span<VkPresentModeKHR> presentModes = stackalloc VkPresentModeKHR[(int)presentModeCount];
            GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(GraphicsDevice.NativePhysicalDevice, surface, presentModes);
            var swapChainPresentMode = VkPresentModeKHR.Fifo; // Always supported
            swapChainPresentInterval = GetSwapChainPresentInterval();
            if (swapChainPresentInterval == PresentInterval.Immediate)
            {
                foreach (var presentMode in presentModes)
                {
                    // Prefer mailbox to immediate
                    if (presentMode == VkPresentModeKHR.Immediate)
                    {
                        swapChainPresentMode = VkPresentModeKHR.Immediate;
                    }
                    else if (presentMode == VkPresentModeKHR.Mailbox)
                    {
                        swapChainPresentMode = VkPresentModeKHR.Mailbox;
                        break;
                    }
                }
            }

            // CompositeAlpha: Android typically only exposes Inherit; pick whichever supported bit
            // matches the priority (Opaque is the historical default on desktop).
            var supportedCompositeAlpha = surfaceCapabilities.supportedCompositeAlpha;
            VkCompositeAlphaFlagsKHR compositeAlpha;
            if ((supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) != 0) compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque;
            else if ((supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.PreMultiplied) != 0) compositeAlpha = VkCompositeAlphaFlagsKHR.PreMultiplied;
            else if ((supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.PostMultiplied) != 0) compositeAlpha = VkCompositeAlphaFlagsKHR.PostMultiplied;
            else compositeAlpha = VkCompositeAlphaFlagsKHR.Inherit;

            // Create swapchain
            var swapchainCreateInfo = new VkSwapchainCreateInfoKHR
            {
                sType = VkStructureType.SwapchainCreateInfoKHR,
                surface = surface,
                imageArrayLayers = 1,
                imageSharingMode = VkSharingMode.Exclusive,
                imageExtent = new VkExtent2D(Description.BackBufferWidth, Description.BackBufferHeight),
                imageFormat = backBufferFormat,
                imageColorSpace = Description.ColorSpace == ColorSpace.Gamma ? VkColorSpaceKHR.SrgbNonLinear : 0,
                imageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferDst | (surfaceCapabilities.supportedUsageFlags & VkImageUsageFlags.TransferSrc), // TODO VULKAN: Use off-screen buffer to emulate
                presentMode = swapChainPresentMode,
                compositeAlpha = compositeAlpha,
                minImageCount = desiredImageCount,
                preTransform = preTransform,
                oldSwapchain = swapChain,
                clipped = true
            };

            // Code that draws into the back buffer from outside the engine can view it in the sRGB or UNORM twin of its format
            var twinFormat = Description.BackBufferFormat.IsSRgb ? Description.BackBufferFormat.ToNonSRgb() : Description.BackBufferFormat.ToSRgb();
            VkFormat* viewFormats = stackalloc VkFormat[] { backBufferFormat, VulkanConvertExtensions.ConvertPixelFormat(twinFormat) };
            var formatListInfo = new VkImageFormatListCreateInfo
            {
                sType = VkStructureType.ImageFormatListCreateInfo,
                viewFormatCount = 2,
                pViewFormats = viewFormats,
            };
            if (GraphicsDevice.HasSwapchainMutableFormatSupport && twinFormat != Description.BackBufferFormat)
            {
                swapchainCreateInfo.flags |= VkSwapchainCreateFlagsKHR.MutableFormat;
                formatListInfo.pNext = swapchainCreateInfo.pNext;
                swapchainCreateInfo.pNext = &formatListInfo;
            }

            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateSwapchainKHR(GraphicsDevice.NativeDevice, &swapchainCreateInfo, null, out var newSwapChain));

            DestroySwapchain();

            swapChain = newSwapChain;
            CreateBackBuffers();
        }

        private unsafe void RecreateSurface()
        {
            // Swapchain must be torn down before the surface (Vulkan spec + Android ANativeWindow exclusivity).
            DestroySwapchain();
            if (surface != VkSurfaceKHR.Null)
            {
                GraphicsDevice.NativeInstanceApi.vkDestroySurfaceKHR(GraphicsDevice.NativeInstance, surface, null);
                surface = VkSurfaceKHR.Null;
            }
            CreateSurface();
        }

        private unsafe void CreateSurface()
        {
            // Check for Window Handle parameter
            if (Description.DeviceWindowHandle == null)
            {
                throw new ArgumentException("DeviceWindowHandle cannot be null");
            }

            // Validate surface extension support (not available with headless ICDs)
            if (!GraphicsAdapterFactory.GetInstance(GraphicsDevice.IsDebugMode).HasSurfaceSupport)
                throw new InvalidOperationException("Cannot create a swapchain: Vulkan surface extensions are not available. This may happen when using a headless ICD.");

            // Create surface
#if STRIDE_UI_SDL
            // iOS reuses the SDL surface-creation path (GameContextiOS inherits GameContextSDL);
            // SDL's VulkanCreateSurface routes to VkMetalSurfaceCreateInfoEXT internally on iOS.
            if (Description.DeviceWindowHandle.Context == Games.AppContextType.DesktopSDL
                || Description.DeviceWindowHandle.Context == Games.AppContextType.iOS)
            {
                var control = Description.DeviceWindowHandle.NativeWindow as SDL.Window;
                Silk.NET.Core.Native.VkNonDispatchableHandle surfaceHandle = default;
                SDL.Window.SDL.VulkanCreateSurface((Silk.NET.SDL.Window*)control.SdlHandle, new Silk.NET.Core.Native.VkHandle(GraphicsDevice.NativeInstance.Handle), ref surfaceHandle);
                surface = new VkSurfaceKHR(surfaceHandle.Handle);
            }
            else
#endif
            if (Platform.Type == PlatformType.Windows)
            {
                var controlHandle = Description.DeviceWindowHandle.Handle;
                if (controlHandle == IntPtr.Zero)
                {
                    throw new NotSupportedException($"Form of type [{Description.DeviceWindowHandle.GetType().Name}] is not supported. Only System.Windows.Control are supported");
                }

                var surfaceCreateInfo = new VkWin32SurfaceCreateInfoKHR
                {
                    sType = VkStructureType.Win32SurfaceCreateInfoKHR,
                    hinstance = Process.GetCurrentProcess().Handle,
                    hwnd = controlHandle,
                };
                GraphicsDevice.CheckResult(GraphicsDevice.NativeInstanceApi.vkCreateWin32SurfaceKHR(GraphicsDevice.NativeInstance, &surfaceCreateInfo, null, out surface));
            }
            else if (Platform.Type == PlatformType.Android)
            {
                throw new NotImplementedException();
            }
            else if (Platform.Type == PlatformType.Linux)
            {
                throw new NotSupportedException("Only SDL is supported for the time being on Linux");
            }
            else
            {
                throw new NotSupportedException();
            }
        }

        private unsafe void CreateBackBuffers()
        {
            // Create the texture object
            var backBufferDescription = new TextureDescription
            {
                ArraySize = 1,
                Dimension = TextureDimension.Texture2D,
                Height = Description.BackBufferHeight,
                Width = Description.BackBufferWidth,
                Depth = 1,
                Flags = TextureFlags.RenderTarget,
                Format = Description.BackBufferFormat,
                MipLevelCount = 1,
                MultisampleCount = MultisampleCount.None,
                Usage = GraphicsResourceUsage.Default
            };
            backBuffer.InitializeWithoutResources(backBufferDescription);

            var createInfo = new VkImageViewCreateInfo
            {
                sType = VkStructureType.ImageViewCreateInfo,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                format = backBuffer.NativeFormat,
                viewType = VkImageViewType.Image2D,
            };

            GraphicsDevice.NativeDeviceApi.vkGetSwapchainImagesKHR(GraphicsDevice.NativeDevice, swapChain, out uint swapchainImageCount);
            Span<VkImage> buffers = stackalloc VkImage[(int)swapchainImageCount];
            GraphicsDevice.NativeDeviceApi.vkGetSwapchainImagesKHR(GraphicsDevice.NativeDevice, swapChain, buffers);
            swapchainImages = new SwapChainImageInfo[buffers.Length];

            for (int index = 0; index < buffers.Length; index++)
            {
                // Create image views
                swapchainImages[index].NativeImage = createInfo.image = buffers[index];
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateImageView(GraphicsDevice.NativeDevice, &createInfo, null, out swapchainImages[index].NativeColorAttachmentView));
            }

            // Create submit semaphores
            submitSemaphores = new VkSemaphore[buffers.Length];
            var semaphoreCreateInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo };
            for (int i = 0; i < submitSemaphores.Length; ++i)
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateSemaphore(GraphicsDevice.NativeDevice, &semaphoreCreateInfo, null, out submitSemaphores[i]));

            frameFences = new VkFence[kNumberOfFramesInFlight];
            acquireSemaphores = new VkSemaphore[kNumberOfFramesInFlight];
            var fenceCreateInfo = new VkFenceCreateInfo { sType = VkStructureType.FenceCreateInfo };
            for (int i = 0; i < kNumberOfFramesInFlight; i++)
            {
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateSemaphore(GraphicsDevice.NativeDevice, &semaphoreCreateInfo, null, out acquireSemaphores[i]));
                // Make all fence except 0 as signaled (so that next Present()=>vkWaitForFences is not blocked when fetching secondary buffers for first time)
                fenceCreateInfo.flags = i == 0 ? VkFenceCreateFlags.None : VkFenceCreateFlags.Signaled;
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateFence(GraphicsDevice.NativeDevice, &fenceCreateInfo, null, out frameFences[i]));
            }

            // Get next image
            currentFrameIndex = 0;

            AcquireNextImage();
        }
    }
}
#endif
