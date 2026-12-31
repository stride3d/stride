// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Stride.Core;
using Stride.Core.Diagnostics;
using Vortice.Vulkan;

namespace Stride.Graphics
{
    /// <summary>
    /// Graphics presenter for SwapChain.
    /// </summary>
    public class SwapChainGraphicsPresenter : GraphicsPresenter
    {
        private static readonly Logger Log = GlobalLogger.GetLogger(nameof(SwapChainGraphicsPresenter));
        private static bool hasWarnedFullScreenExclusiveUnavailable;

        private VkSwapchainKHR swapChain;
        private VkSurfaceKHR surface;
        private IntPtr surfaceNativeSurface;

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

        // NVIDIA's driver on Windows sometimes never signals an acquired image when a game has two windows. A queue that waits
        // for it blocks for good, so the CPU waits instead, with a time limit.
        private const ulong ImageTimeoutNanoseconds = 1_000_000_000;
        private readonly bool canLoseImages;
        private VkFence acquireFence;

        // The driver loses the image of a window when the swapchain of another one goes while its last present is still on
        // its way to the screen. That present may never get there (hidden window), so its wait has a time limit too.
        // Both waits can go once NVIDIA fixes its driver.
        private const ulong PresentTimeoutNanoseconds = 200_000_000;
        private ulong presentId;
        private bool hasPendingPresent;

        private struct SwapChainImageInfo
        {
            public VkImage NativeImage;
            public VkImageView NativeColorAttachmentView;
        }

        public unsafe SwapChainGraphicsPresenter(GraphicsDevice device, PresentationParameters presentationParameters)
            : base(device, presentationParameters)
        {
            PresentInterval = presentationParameters.PresentationInterval;
            canLoseImages = device.CanLoseSwapchainImages;

            backBuffer = new Texture(device);

            if (!CreateSurface())
                throw new InvalidOperationException("The native surface provider has no surface.");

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

        /// <inheritdoc/>
        /// <remarks>
        ///   Vulkan has no full-screen state of its own: the window covers the display (changing the display mode
        ///   for exclusive full screen) and the swapchain follows the window's extent. With VK_EXT_full_screen_exclusive
        ///   the swapchain also allows exclusive full screen when this is <see langword="true"/>, and disallows it
        ///   otherwise, so a borderless full-screen window stays composited.
        /// </remarks>
        public override bool IsFullScreen
        {
            get => Description.IsFullScreen;
            set
            {
                if (Description.IsFullScreen == value)
                    return;

                Description.IsFullScreen = value;

                // Whether exclusive full screen is allowed is fixed when the swapchain is created
                if (GraphicsDevice.HasFullScreenExclusiveSupport && swapChain != VkSwapchainKHR.Null)
                    RecreateBackBuffer(Description.BackBufferWidth, Description.BackBufferHeight, Description.BackBufferFormat);
            }
        }

        public override unsafe void Present()
        {
            // Code is inspired from https://docs.vulkan.org/guide/latest/swapchain_semaphore_reuse.html (good code example)
            // except we start the loop from vkQueueSubmit+vkQueuePresent and then proceed with preparing next frame resources

            var queue = GraphicsDevice.GraphicsQueue;
            lock (queue.Lock)
            {
                // Signal the semaphore the present waits on. Its signal follows every command submitted before on the
                // queue, so the batch needs no wait.
                var submitSemaphore = submitSemaphores[currentBufferIndex];
                var signalInfo = GraphicsDevice.SemaphoreSubmit(submitSemaphore);
                var submitInfo = new VkSubmitInfo2
                {
                    sType = VkStructureType.SubmitInfo2,
                    signalSemaphoreInfoCount = 1,
                    pSignalSemaphoreInfos = &signalInfo,
                };

                queue.Submit(submitInfo, frameFences[currentFrameIndex]);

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

                var presentIdCopy = ++presentId;
                var presentIdInfo = new VkPresentIdKHR
                {
                    sType = VkStructureType.PresentIdKHR,
                    swapchainCount = 1,
                    pPresentIds = &presentIdCopy,
                };
                if (GraphicsDevice.HasPresentWaitSupport)
                    presentInfo.pNext = &presentIdInfo;

                // Present
                var presentResult = GraphicsDevice.NativeDeviceApi.vkQueuePresentKHR(queue.NativeQueue, &presentInfo);
                hasPendingPresent = presentResult is VkResult.Success or VkResult.SuboptimalKHR;
                if (presentResult == VkResult.ErrorOutOfDateKHR || presentResult == VkResult.SuboptimalKHR || presentResult == VkResult.ErrorSurfaceLostKHR
                    || presentResult == VkResult.ErrorFullScreenExclusiveModeLostEXT || presentResult == VkResult.ErrorMemoryMapFailed)
                {
                    // Resize/rotation (OutOfDate/Suboptimal), Android suspend (SurfaceLost), a lost exclusive
                    // full screen (another window took the display), or a window minimized and restored since the
                    // acquire (MemoryMapFailed, from NVIDIA's driver on a desktop that isn't shown) — recreate.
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
            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkWaitForFences(frameFences[currentFrameIndex], VkBool32.True, ulong.MaxValue));
            GraphicsDevice.NativeDeviceApi.vkResetFences(frameFences[currentFrameIndex]);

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
            var result = canLoseImages
                ? AcquireImageOnCpu()
                : GraphicsDevice.NativeDeviceApi.vkAcquireNextImageKHR(swapChain, ulong.MaxValue, acquireSemaphores[currentFrameIndex], VkFence.Null, out currentBufferIndex);
            if (result == VkResult.ErrorOutOfDateKHR || result == VkResult.ErrorSurfaceLostKHR || result == VkResult.ErrorFullScreenExclusiveModeLostEXT)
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

            if (result == VkResult.Timeout)
            {
                Log.Warning("The driver gave no image of the swapchain in time: the next frame recreates it");
                recreationPending = true;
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

            lock (GraphicsDevice.GraphicsQueue.Lock)
            {
                // The layouts the submissions left belong to the previous image
                backBuffer.SubmittedLayouts = default;

                // The CPU already waited for the image
                if (canLoseImages)
                    return;

                // The commands submitted from now on wait for the image: the wait of an empty batch also holds the
                // batches submitted after it on the queue
                var waitInfo = GraphicsDevice.SemaphoreSubmit(acquireSemaphores[currentFrameIndex]);
                var submitInfo = new VkSubmitInfo2
                {
                    sType = VkStructureType.SubmitInfo2,
                    waitSemaphoreInfoCount = 1,
                    pWaitSemaphoreInfos = &waitInfo,
                };

                GraphicsDevice.GraphicsQueue.Submit(submitInfo, VkFence.Null);
            }
        }

        /// <summary>
        ///   Acquires the next swapchain image and waits for it on the CPU, with a time limit.
        /// </summary>
        private VkResult AcquireImageOnCpu()
        {
            var result = GraphicsDevice.NativeDeviceApi.vkAcquireNextImageKHR(swapChain, ImageTimeoutNanoseconds, VkSemaphore.Null, acquireFence, out currentBufferIndex);
            if (result is not (VkResult.Success or VkResult.SuboptimalKHR))
                return result;

            var waitResult = GraphicsDevice.NativeDeviceApi.vkWaitForFences(acquireFence, VkBool32.True, ImageTimeoutNanoseconds);
            if (waitResult != VkResult.Success)
                return waitResult;

            GraphicsDevice.NativeDeviceApi.vkResetFences(acquireFence);
            return result;
        }

        /// <summary>
        ///   Waits on the CPU until the last present is on the screen, with a time limit.
        /// </summary>
        private void WaitForLastPresent()
        {
            // A timeout or an out of date swapchain doesn't matter: there is nothing more to wait for
            if (GraphicsDevice.HasPresentWaitSupport && hasPendingPresent)
                GraphicsDevice.NativeDeviceApi.vkWaitForPresentKHR(swapChain, presentId, PresentTimeoutNanoseconds);
            hasPendingPresent = false;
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
            DestroySurface();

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

        private bool HasNativeSurface()
        {
            var window = Description.DeviceWindowHandle;
            if (window?.Context != Games.AppContextType.NativeSurface)
                return true;

            return window.NativeWindow is INativeSurfaceProvider provider && provider.NativeSurface != IntPtr.Zero;
        }

        private bool NativeSurfaceChanged()
        {
            var window = Description.DeviceWindowHandle;
            if (window?.Context != Games.AppContextType.NativeSurface)
                return false;

            return window.NativeWindow is not INativeSurfaceProvider provider || provider.NativeSurface != surfaceNativeSurface;
        }

        private void RecreateBackBuffer(int width, int height, PixelFormat format)
        {
            // Keep the old swapchain while the native view has no surface (Android SurfaceDestroyed).
            if (!HasNativeSurface())
            {
                recreationPending = true;
                return;
            }

            // A swapchain cannot be 0x0: keep the current one until the window is restored;
            // Description keeps the requested size and format, which CreateSwapChain reads then
            if (!NativeSurfaceChanged() && IsSurfaceEmpty())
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

            WaitForLastPresent();
            GraphicsDevice.WaitIdle();

            backBuffer.OnDestroyed(true);

            foreach (var semaphore in submitSemaphores)
            {
                GraphicsDevice.NativeDeviceApi.vkDestroySemaphore(semaphore);
            }
            submitSemaphores = null;

            foreach (var swapchainImage in swapchainImages)
            {
                GraphicsDevice.NativeDeviceApi.vkDestroyImageView(swapchainImage.NativeColorAttachmentView, null);
            }
            swapchainImages = null;

            for (int i = 0; i < kNumberOfFramesInFlight; i++)
            {
                GraphicsDevice.NativeDeviceApi.vkDestroySemaphore(acquireSemaphores[i]);
                GraphicsDevice.NativeDeviceApi.vkDestroyFence(frameFences[i]);
            }
            acquireSemaphores = null;
            frameFences = null;
            GraphicsDevice.NativeDeviceApi.vkDestroyFence(acquireFence);
            acquireFence = VkFence.Null;

            var oldSwapChain = swapChain;
            swapChain = VkSwapchainKHR.Null;
            RunOnLayerThread(() => GraphicsDevice.NativeDeviceApi.vkDestroySwapchainKHR(oldSwapChain, null));
        }

        private unsafe void DestroySurface()
        {
            if (surface == VkSurfaceKHR.Null)
                return;

            var oldSurface = surface;
            surface = VkSurfaceKHR.Null;
            surfaceNativeSurface = IntPtr.Zero;
            RunOnLayerThread(() => GraphicsDevice.NativeInstanceApi.vkDestroySurfaceKHR(oldSurface, null));
        }

        /// <summary>
        ///   Runs a call that creates or destroys a surface or a swapchain. On iOS it runs on the main thread: MoltenVK changes
        ///   the <c>CAMetalLayer</c> and observes its view in these calls, which UIKit only allows on the main thread.
        /// </summary>
        /// <remarks>
        ///   The main thread waits for the game thread only with a timeout (GamePlatform.NotifyAppBackground), so waiting for the main thread here can stall until that timeout, but can't deadlock.
        ///   An exception of the call is thrown again on the calling thread.
        /// </remarks>
        private static void RunOnLayerThread(Action action)
        {
#if STRIDE_PLATFORM_IOS
            if (!Foundation.NSThread.Current.IsMainThread)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo error = null;
                UIKit.UIApplication.SharedApplication.InvokeOnMainThread(() =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
                    }
                });
                error?.Throw();
                return;
            }
#endif
            action();
        }

        private unsafe void CreateSwapChain(int width, int height, PixelFormat desiredFormat)
        {
            // Recreate the surface when it was lost or when the native view now exposes a different surface.
            // The native view can drop its surface at any time (Android SurfaceDestroyed): retry at a later frame then.
            if (surface == VkSurfaceKHR.Null || NativeSurfaceChanged())
            {
                var created = surface == VkSurfaceKHR.Null ? CreateSurface() : RecreateSurface();
                if (!created)
                {
                    recreationPending = true;
                    return;
                }
            }
            else
            {
                var probeResult = GraphicsDevice.NativeInstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(GraphicsDevice.NativePhysicalDevice, surface, out _);
                if (probeResult == VkResult.ErrorSurfaceLostKHR && !RecreateSurface())
                {
                    recreationPending = true;
                    return;
                }
            }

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
                    VkFormat.A2B10G10R10UnormPack32 => VkFormat.A2R10G10B10UnormPack32,
                    VkFormat.A2R10G10B10UnormPack32 => VkFormat.A2B10G10R10UnormPack32,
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

            // A surface without a size of its own (native Wayland) takes the one of its swapchain
            if (surfaceCapabilities.currentExtent.width == uint.MaxValue)
            {
                swapchainWidth = (int)Math.Clamp((uint)Description.BackBufferWidth, surfaceCapabilities.minImageExtent.width, surfaceCapabilities.maxImageExtent.width);
                swapchainHeight = (int)Math.Clamp((uint)Description.BackBufferHeight, surfaceCapabilities.minImageExtent.height, surfaceCapabilities.maxImageExtent.height);
            }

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
                // Immediate tears, as Direct3D does with the tearing flag; Mailbox where the surface has no Immediate (Wayland, some Android drivers).
                if (presentModes.Contains(VkPresentModeKHR.Immediate))
                    swapChainPresentMode = VkPresentModeKHR.Immediate;
                else if (presentModes.Contains(VkPresentModeKHR.Mailbox))
                    swapChainPresentMode = VkPresentModeKHR.Mailbox;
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

            // Exclusive full screen when the presenter is full screen; otherwise never, so a borderless
            // full-screen window is not promoted to exclusive by the driver
            var fullScreenExclusiveInfo = new VkSurfaceFullScreenExclusiveInfoEXT
            {
                sType = VkStructureType.SurfaceFullScreenExclusiveInfoEXT,
                fullScreenExclusive = Description.IsFullScreen ? VkFullScreenExclusiveEXT.Allowed : VkFullScreenExclusiveEXT.Disallowed,
            };
            if (GraphicsDevice.HasFullScreenExclusiveSupport)
                swapchainCreateInfo.pNext = &fullScreenExclusiveInfo;
            else if (Description.IsFullScreen && Platform.Type == PlatformType.Windows && !hasWarnedFullScreenExclusiveUnavailable)
            {
                hasWarnedFullScreenExclusiveUnavailable = true;
                Log.Warning("VK_EXT_full_screen_exclusive is not available: the driver decides whether the full-screen window gets exclusive mode");
            }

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

            // Not possible any more once the new swapchain replaces this one
            WaitForLastPresent();

            var swapchainCreateInfoPointer = (IntPtr)(&swapchainCreateInfo);
            var newSwapChain = VkSwapchainKHR.Null;
            RunOnLayerThread(() =>
            {
                lock (GraphicsAdapterFactory.LoaderLock)
                    GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateSwapchainKHR((VkSwapchainCreateInfoKHR*)swapchainCreateInfoPointer, null, out newSwapChain));
            });

            DestroySwapchain();

            swapChain = newSwapChain;
            CreateBackBuffers();
        }

        /// <returns><see langword="false"/> when the native view has no surface to create the new one from.</returns>
        private unsafe bool RecreateSurface()
        {
            // Swapchain must be torn down before the surface (Vulkan spec + Android ANativeWindow exclusivity).
            DestroySwapchain();
            DestroySurface();
            return CreateSurface();
        }

        /// <returns><see langword="false"/> when the native view has no surface to create the Vulkan surface from.</returns>
        private unsafe bool CreateSurface()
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
            if (Description.DeviceWindowHandle.Context == Games.AppContextType.NativeSurface)
            {
                if (Description.DeviceWindowHandle.NativeWindow is not INativeSurfaceProvider provider)
                    return false;

                var nativeSurface = provider.NativeSurface;
                if (nativeSurface == IntPtr.Zero)
                    return false;

#if STRIDE_PLATFORM_ANDROID
                var createInfo = new VkAndroidSurfaceCreateInfoKHR
                {
                    sType = VkStructureType.AndroidSurfaceCreateInfoKHR,
                    window = nativeSurface,
                };
                GraphicsDevice.CheckResult(GraphicsDevice.NativeInstanceApi.vkCreateAndroidSurfaceKHR(&createInfo, null, out surface));
                surfaceNativeSurface = nativeSurface;
#elif STRIDE_PLATFORM_IOS
                var createInfo = new VkMetalSurfaceCreateInfoEXT
                {
                    sType = VkStructureType.MetalSurfaceCreateInfoEXT,
                    pLayer = nativeSurface,
                };
                var createInfoPointer = (IntPtr)(&createInfo);
                RunOnLayerThread(() => GraphicsDevice.CheckResult(GraphicsDevice.NativeInstanceApi.vkCreateMetalSurfaceEXT((VkMetalSurfaceCreateInfoEXT*)createInfoPointer, null, out surface)));
                surfaceNativeSurface = nativeSurface;
#else
                throw new PlatformNotSupportedException("Native surfaces are only supported on Android and iOS.");
#endif
            }
            else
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
                if (Description.DeviceWindowHandle.Context == Games.AppContextType.WinUI3)
                    throw new NotSupportedException("A WinUI 3 SwapChainPanel needs Direct3D 11 or Direct3D 12: don't set StrideGraphicsApi to Vulkan in the app project.");

                var controlHandle = Description.DeviceWindowHandle.Handle;
                if (controlHandle == IntPtr.Zero)
                {
                    throw new NotSupportedException($"Form of type [{Description.DeviceWindowHandle.GetType().Name}] is not supported. Only System.Windows.Control are supported");
                }

                var surfaceCreateInfo = new VkWin32SurfaceCreateInfoKHR
                {
                    sType = VkStructureType.Win32SurfaceCreateInfoKHR,
                    hinstance = NativeLibrary.GetMainProgramHandle(),
                    hwnd = controlHandle,
                };
                GraphicsDevice.CheckResult(GraphicsDevice.NativeInstanceApi.vkCreateWin32SurfaceKHR(&surfaceCreateInfo, null, out surface));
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
            return true;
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
                MultisampleCount = MultisampleCount.None
            };
            backBuffer.InitializeWithoutResources(backBufferDescription);

            var createInfo = new VkImageViewCreateInfo
            {
                sType = VkStructureType.ImageViewCreateInfo,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                format = backBuffer.NativeFormat,
                viewType = VkImageViewType.Image2D,
            };

            GraphicsDevice.NativeDeviceApi.vkGetSwapchainImagesKHR(swapChain, out uint swapchainImageCount);
            Span<VkImage> buffers = stackalloc VkImage[(int)swapchainImageCount];
            GraphicsDevice.NativeDeviceApi.vkGetSwapchainImagesKHR(swapChain, buffers);
            swapchainImages = new SwapChainImageInfo[buffers.Length];

            for (int index = 0; index < buffers.Length; index++)
            {
                // Create image views
                swapchainImages[index].NativeImage = createInfo.image = buffers[index];
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateImageView(&createInfo, null, out swapchainImages[index].NativeColorAttachmentView));
            }

            // Create submit semaphores
            submitSemaphores = new VkSemaphore[buffers.Length];
            var semaphoreCreateInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo };
            for (int i = 0; i < submitSemaphores.Length; ++i)
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateSemaphore(&semaphoreCreateInfo, null, out submitSemaphores[i]));

            frameFences = new VkFence[kNumberOfFramesInFlight];
            acquireSemaphores = new VkSemaphore[kNumberOfFramesInFlight];
            var fenceCreateInfo = new VkFenceCreateInfo { sType = VkStructureType.FenceCreateInfo };
            for (int i = 0; i < kNumberOfFramesInFlight; i++)
            {
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateSemaphore(&semaphoreCreateInfo, null, out acquireSemaphores[i]));
                // Make all fence except 0 as signaled (so that next Present()=>vkWaitForFences is not blocked when fetching secondary buffers for first time)
                fenceCreateInfo.flags = i == 0 ? VkFenceCreateFlags.None : VkFenceCreateFlags.Signaled;
                GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateFence(&fenceCreateInfo, null, out frameFences[i]));
            }

            fenceCreateInfo.flags = VkFenceCreateFlags.None;
            GraphicsDevice.CheckResult(GraphicsDevice.NativeDeviceApi.vkCreateFence(&fenceCreateInfo, null, out acquireFence));

            // The views of the back buffer need an image, also when the acquire gives none in time
            backBuffer.SetNativeHandles(swapchainImages[0].NativeImage, swapchainImages[0].NativeColorAttachmentView);

            // Get next image
            currentFrameIndex = 0;

            AcquireNextImage();
        }
    }
}
#endif
