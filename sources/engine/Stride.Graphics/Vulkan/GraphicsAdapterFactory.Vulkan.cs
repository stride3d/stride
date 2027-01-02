// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;
using Stride.Core;
using Stride.Core.Diagnostics;
using System.Text;
using System.Diagnostics;

namespace Stride.Graphics
{
    public static partial class GraphicsAdapterFactory
    {
        private static GraphicsAdapterFactoryInstance defaultInstance;
        private static GraphicsAdapterFactoryInstance debugInstance;

        /// <summary>
        ///   Held around the Vulkan calls that look up a device in the Vulkan loader or change its lists of drivers and devices,
        ///   which is not thread-safe before loader 1.4.350.
        /// </summary>
        /// <remarks>
        ///   Never call <see cref="GetInstance"/> while holding it, also through <see cref="GraphicsDevice.NativeInstanceApi"/>:
        ///   <see cref="StaticLock"/> is taken first.
        /// </remarks>
        internal static readonly Lock LoaderLock = new();

        /// <summary>
        ///   Gets the hook that creates the Vulkan instances and devices, or <see langword="null"/> when Stride creates them.
        /// </summary>
        internal static VulkanCreationHook CreationHook { get; private set; }

        /// <summary>
        ///   Sets the hook that creates the Vulkan instances and devices, or removes it with <see langword="null"/>.
        /// </summary>
        /// <remarks>
        ///   Set it before a device is created. When the adapters were already listed, their instance was created without
        ///   it: they are listed again. Removing it leaves the instances as they are: each keeps the hook that created it,
        ///   which creates its devices.
        /// </remarks>
        internal static void SetVulkanCreationHook(VulkanCreationHook hook)
        {
            lock (StaticLock)
            {
                if (CreationHook == hook)
                    return;

                CreationHook = hook;
                if (hook is not null && isInitialized)
                    Dispose();
            }
        }

        /// <summary>
        /// Initializes all adapters with the specified factory.
        /// </summary>
        internal static unsafe void InitializeInternal()
        {
            // On macOS, load the same library as SDL. On iOS, MoltenVK is statically linked into the
            // app binary: dlopen the executable itself, which exports vkGetInstanceProcAddr
            // (see Stride.Core.NativeLibraries.targets).
            string vkLibraryName = Platform.Type switch
            {
                PlatformType.macOS => BundledMoltenVK.LibraryPath,
                PlatformType.iOS => Environment.ProcessPath,
                _ => null,
            };
            var result = vkInitialize(vkLibraryName);
            result.CheckResult();

            // Create the default instance to enumerate physical devices
            defaultInstance = new GraphicsAdapterFactoryInstance(false, CreationHook);
            var nativePhysicalDevices = defaultInstance.EnumeratePhysicalDevices();
            if (nativePhysicalDevices.Length == 0)
                throw new Exception("Vulkan: Failed to find GPUs with Vulkan support");

            var physicalDevices = new List<(VkPhysicalDevice Device, VkPhysicalDeviceProperties Properties, VkPhysicalDeviceDriverProperties DriverProperties, long AdapterUid, int EnumerationIndex, bool HasValidLuid)>();
            for (int index = 0; index < nativePhysicalDevices.Length; index++)
            {
                VkPhysicalDeviceProperties properties;
                defaultInstance.NativeInstanceApi.vkGetPhysicalDeviceProperties(nativePhysicalDevices[index], out properties);

                // The device LUID / UUID (core in 1.1) gives the adapter uid
                VkPhysicalDeviceIDProperties idProps = new() { sType = VkStructureType.PhysicalDeviceIdProperties };
                // VK_KHR_driver_properties (core in 1.2) exposes driver identity strings the packed driverVersion can't carry.
                VkPhysicalDeviceDriverProperties driverProps = new() { sType = VkStructureType.PhysicalDeviceDriverProperties, pNext = &idProps };
                VkPhysicalDeviceProperties2 properties2 = new() { sType = VkStructureType.PhysicalDeviceProperties2, pNext = &driverProps };
                if (properties.apiVersion >= VkVersion.Version_1_2)
                    defaultInstance.NativeInstanceApi.vkGetPhysicalDeviceProperties2(nativePhysicalDevices[index], &properties2);

                // The adapter keeps the driver properties: no pointer to this loop's locals
                driverProps.pNext = null;

                physicalDevices.Add((nativePhysicalDevices[index], properties, driverProps, GetAdapterUid(idProps), index, idProps.deviceLUIDValid));
            }

            // The fastest kind first, as DXGI's high-performance order does on Direct3D: a hybrid laptop enumerates its integrated GPU first.
            physicalDevices.Sort((a, b) => PerformanceRank(a.Properties.deviceType).CompareTo(PerformanceRank(b.Properties.deviceType)));

            var adapterList = new List<GraphicsAdapter>();
            var displays = DisplayEnumeration.Capture();
            for (int index = 0; index < physicalDevices.Count; index++)
            {
                var (device, properties, driverProps, adapterUid, enumerationIndex, hasValidLuid) = physicalDevices[index];
                var attachedDisplays = DisplayEnumeration.ForAdapter(displays, hasValidLuid ? adapterUid : null);
                defaultInstance.NativeInstanceApi.vkGetPhysicalDeviceMemoryProperties(device, out var memoryProperties);
                var adapter = new GraphicsAdapter(device, properties, driverProps, in memoryProperties, adapterUid, index, enumerationIndex, attachedDisplays);
                staticCollector.Add(adapter);
                adapterList.Add(adapter);
            }

            defaultAdapter = adapterList.Count > 0 ? adapterList[0] : null;
            adapters = adapterList.ToArray();

            staticCollector.Add(new AnonymousDisposable(Cleanup));
        }

        /// <summary>
        ///   Gets the <see cref="GraphicsAdapter.AdapterUid"/> of a physical device: its LUID when it has one (Windows), the
        ///   same value as the DXGI adapter LUID, so <c>GraphicsDeviceManager.RequiredAdapterUid</c> picks the same GPU on
        ///   every graphics API. Otherwise its device UUID folded to 64 bits.
        /// </summary>
        private static unsafe long GetAdapterUid(VkPhysicalDeviceIDProperties idProperties)
        {
            if (idProperties.deviceLUIDValid)
                return Unsafe.ReadUnaligned<long>(idProperties.deviceLUID);

            var uuid = (ulong*) idProperties.deviceUUID;
            return (long) (uuid[0] ^ uuid[1]);
        }

        private static int PerformanceRank(VkPhysicalDeviceType type) => type switch
        {
            VkPhysicalDeviceType.DiscreteGpu => 0,
            VkPhysicalDeviceType.IntegratedGpu => 1,
            VkPhysicalDeviceType.VirtualGpu => 2,
            VkPhysicalDeviceType.Cpu => 3,
            _ => 4,
        };

        private static void Cleanup()
        {
            if (defaultInstance != null)
            {
                defaultInstance.Dispose();
                defaultInstance = null;
            }

            if (debugInstance != null)
            {
                debugInstance.Dispose();
                debugInstance = null;
            }
        }

        /// <summary>
        /// Gets the <see cref="GraphicsAdapterFactoryInstance"/> used by all GraphicsAdapter.
        /// </summary>
        internal static GraphicsAdapterFactoryInstance GetInstance(bool enableValidation)
        {
            lock (StaticLock)
            {
                Initialize();

                if (enableValidation)
                {
                    return debugInstance ?? (debugInstance = new GraphicsAdapterFactoryInstance(true, CreationHook));
                }
                else
                {
                    return defaultInstance;
                }
            }
        }
    }

    internal class GraphicsAdapterFactoryInstance : IDisposable
    {
        private VkDebugUtilsMessengerEXT debugReportCallback;

        internal VkInstance NativeInstance;
        internal VkInstanceApi NativeInstanceApi;

        /// <summary>
        ///   The hook that created this instance and creates its devices, or <see langword="null"/>.
        /// </summary>
        internal readonly VulkanCreationHook CreationHook;
        internal bool HasXlibSurfaceSupport;
        internal bool HasSurfaceSupport;
        internal bool HasDebugUtilsSupport;
        // VK_KHR_get_surface_capabilities2, which VK_EXT_full_screen_exclusive requires
        internal bool HasSurfaceCapabilities2Support;

        /// <summary>
        ///   Whether synchronization validation also checks the memory accesses shaders make through descriptors.
        /// </summary>
        internal bool HasShaderAccessSyncValidation;

        // Validation layers before this version have no syncval_shader_accesses_heuristic setting.
        // They count a shader's storage writes as reads, so a shader write is never part of a hazard.
        private static readonly VkVersion ShaderAccessesHeuristicMinimumLayerVersion = new(1, 3, 290);

        // We use GraphicsDevice (similar to OpenGL)
        private static readonly Logger Log = GlobalLogger.GetLogger(nameof(GraphicsDevice));

        /// <summary>
        ///   Creates the Vulkan instance and, when requested, its validation layer and debug messenger.
        /// </summary>
        /// <param name="enableValidation">Enable the Khronos validation layer.</param>
        /// <param name="creationHook">The hook that creates the instance and its devices, or <see langword="null"/> for Vulkan's functions.</param>
        /// <remarks>
        ///   <c>STRIDE_VULKAN_SYNC_VALIDATION=1</c> adds synchronization validation. The validation layer
        ///   provides its extension, so the ICD's instance extension list does not include it.
        ///   On layers that have it, the <c>syncval_shader_accesses_heuristic</c> setting is turned on too:
        ///   without it, synchronization validation ignores every buffer and image a shader reads or
        ///   writes through a descriptor.
        ///   <c>STRIDE_VULKAN_GPU_VALIDATION=1</c> adds GPU-assisted validation, which instruments the shaders to check
        ///   their descriptor and buffer accesses on the GPU, like GPU-based validation does on Direct3D 12.
        /// </remarks>
        public unsafe GraphicsAdapterFactoryInstance(bool enableValidation, VulkanCreationHook creationHook = null)
        {
            CreationHook = creationHook;

            var pEngineName = new VkUtf8ReadOnlyString("Stride"u8);
            var applicationInfo = new VkApplicationInfo
            {
                pEngineName = pEngineName,
                apiVersion = new VkVersion(1, 3, 0)
            };

            Span<VkUtf8String> validationLayerNames = stackalloc VkUtf8String[]
            {
                VK_LAYER_KHRONOS_VALIDATION_EXTENSION_NAME,
            };
            var enabledLayerNames = new List<VkUtf8String>();
            var validationLayerVersion = default(VkVersion);

            if (enableValidation)
            {
                uint count = 0;
                var callResult = vkEnumerateInstanceLayerProperties(&count, null);

                if (callResult == VkResult.Success && count > 0)
                {
                    VkLayerProperties[] layers = new VkLayerProperties[(int)count];
                    vkEnumerateInstanceLayerProperties(layers).CheckResult();

                    for (int index = 0; index < count; index++)
                    {
                        var properties = layers[index];
                        var name = new VkUtf8String(properties.layerName);
                        var indexOfLayerName = validationLayerNames.IndexOf(name);

                        if (indexOfLayerName >= 0)
                        {
                            enabledLayerNames.Add(validationLayerNames[indexOfLayerName]);
                            validationLayerVersion = properties.specVersion;
                        }
                    }
                }

                // Reset when the layer isn't actually installed; otherwise vkCreateInstance returns ErrorLayerNotPresent.
                enableValidation = enabledLayerNames.Count > 0;
                Log.Info($"Vulkan validation layer {(enableValidation ? "enabled" : "not found")} for debug instance");
            }

            Span<VkUtf8String> supportedExtensionNames = stackalloc VkUtf8String[]
            {
                VK_KHR_SURFACE_EXTENSION_NAME,
                VK_KHR_WIN32_SURFACE_EXTENSION_NAME,
                VK_KHR_ANDROID_SURFACE_EXTENSION_NAME,
                VK_KHR_XLIB_SURFACE_EXTENSION_NAME,
                VK_KHR_XCB_SURFACE_EXTENSION_NAME,
                VK_EXT_METAL_SURFACE_EXTENSION_NAME,
                VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME,
                VK_EXT_DEBUG_UTILS_EXTENSION_NAME,
                VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME,
                VK_EXT_LAYER_SETTINGS_EXTENSION_NAME,
            };
            var availableExtensionNames = GetAvailableExtensionNames(supportedExtensionNames);
            // Surface extensions are optional at instance creation (not available with headless ICDs).
            // They are validated later when a swapchain is actually created.
            var desiredExtensionNames = new HashSet<VkUtf8String>();
            HasSurfaceSupport = availableExtensionNames.Contains(VK_KHR_SURFACE_EXTENSION_NAME);
            if (HasSurfaceSupport)
            {
                ValidateSurfaceExtensionNamesAvailability(availableExtensionNames);
                desiredExtensionNames.Add(VK_KHR_SURFACE_EXTENSION_NAME);
                desiredExtensionNames.Add(GetPlatformRelatedSurfaceExtensionName(availableExtensionNames));
            }

            HasXlibSurfaceSupport = desiredExtensionNames.Contains(VK_KHR_XLIB_SURFACE_EXTENSION_NAME);

            // Lets a device control exclusive full screen on Windows (VK_EXT_full_screen_exclusive)
            HasSurfaceCapabilities2Support = HasSurfaceSupport && Platform.Type == PlatformType.Windows
                && availableExtensionNames.Contains(VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME);
            if (HasSurfaceCapabilities2Support)
                desiredExtensionNames.Add(VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME);

            // MoltenVK is a non-conformant Vulkan ICD; without VK_KHR_portability_enumeration
            // and the matching create-info flag, vkCreateInstance skips it on macOS/iOS.
            bool enablePortabilityEnumeration = (Platform.Type == PlatformType.macOS || Platform.Type == PlatformType.iOS)
                && availableExtensionNames.Contains(VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME);
            if (enablePortabilityEnumeration)
                desiredExtensionNames.Add(VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME);

            // MoltenVK writes its version, its extensions and each GPU to the error output, unless its log level is lower.
            // It only reads the layer settings below when this extension is enabled.
            bool setMvkLogLevel = (Platform.Type == PlatformType.macOS || Platform.Type == PlatformType.iOS)
                && availableExtensionNames.Contains(VK_EXT_LAYER_SETTINGS_EXTENSION_NAME)
                && Environment.GetEnvironmentVariable("MVK_CONFIG_LOG_LEVEL") == null;
            if (setMvkLogLevel)
                desiredExtensionNames.Add(VK_EXT_LAYER_SETTINGS_EXTENSION_NAME);

            // Also without validation: this instance is created before a device asks for GPU markers
            bool enableDebugUtils = availableExtensionNames.Contains(VK_EXT_DEBUG_UTILS_EXTENSION_NAME);
            if (enableDebugUtils)
                desiredExtensionNames.Add(VK_EXT_DEBUG_UTILS_EXTENSION_NAME);

            bool enableSyncValidation = enableValidation
                && Environment.GetEnvironmentVariable("STRIDE_VULKAN_SYNC_VALIDATION") == "1";
            bool enableGpuValidation = enableValidation
                && Environment.GetEnvironmentVariable("STRIDE_VULKAN_GPU_VALIDATION") == "1";
            if (enableSyncValidation || enableGpuValidation)
                desiredExtensionNames.Add(VK_EXT_VALIDATION_FEATURES_EXTENSION_NAME);

            using VkStringArray ppEnabledLayerNames = new(enabledLayerNames);
            using VkStringArray ppEnabledExtensionNames = new(desiredExtensionNames);

            var instanceCreateInfo = new VkInstanceCreateInfo
            {
                sType = VkStructureType.InstanceCreateInfo,
                flags = enablePortabilityEnumeration ? VkInstanceCreateFlags.EnumeratePortabilityKHR : VkInstanceCreateFlags.None,
                pApplicationInfo = &applicationInfo,
                enabledLayerCount = ppEnabledLayerNames.Length,
                ppEnabledLayerNames = ppEnabledLayerNames,
                enabledExtensionCount = ppEnabledExtensionNames.Length,
                ppEnabledExtensionNames = ppEnabledExtensionNames,
            };

            var enabledValidationFeatures = stackalloc VkValidationFeatureEnableEXT[2];
            uint enabledValidationFeatureCount = 0;
            if (enableSyncValidation)
                enabledValidationFeatures[enabledValidationFeatureCount++] = VkValidationFeatureEnableEXT.SynchronizationValidation;
            if (enableGpuValidation)
                enabledValidationFeatures[enabledValidationFeatureCount++] = VkValidationFeatureEnableEXT.GpuAssisted;
            var validationFeatures = new VkValidationFeaturesEXT
            {
                sType = VkStructureType.ValidationFeaturesEXT,
                enabledValidationFeatureCount = enabledValidationFeatureCount,
                pEnabledValidationFeatures = enabledValidationFeatures,
            };
            if (enabledValidationFeatureCount > 0)
                instanceCreateInfo.pNext = &validationFeatures;

            // The validation layer reads its settings from the same struct, whether VK_EXT_layer_settings is enabled or not
            bool enableShaderAccessesHeuristic = enableSyncValidation && validationLayerVersion >= ShaderAccessesHeuristicMinimumLayerVersion;
            int mvkLogLevel = 2; // 0=off 1=error 2=warning 3=info 4=debug
            VkBool32 shaderAccessesHeuristic = VkBool32.True;
            var layerSettingArray = stackalloc VkLayerSettingEXT[2];
            uint layerSettingCount = 0;
            VkResult result;
            fixed (byte* pMvkLayerName = "MoltenVK"u8)
            fixed (byte* pMvkLogLevelKey = "MVK_CONFIG_LOG_LEVEL"u8)
            fixed (byte* pValidationLayerName = "VK_LAYER_KHRONOS_validation"u8)
            fixed (byte* pShaderAccessesHeuristicKey = "syncval_shader_accesses_heuristic"u8)
            {
                if (setMvkLogLevel)
                {
                    layerSettingArray[layerSettingCount++] = new VkLayerSettingEXT
                    {
                        pLayerName = pMvkLayerName,
                        pSettingName = pMvkLogLevelKey,
                        type = VkLayerSettingTypeEXT.Int32,
                        valueCount = 1,
                        pValues = &mvkLogLevel,
                    };
                }
                if (enableShaderAccessesHeuristic)
                {
                    layerSettingArray[layerSettingCount++] = new VkLayerSettingEXT
                    {
                        pLayerName = pValidationLayerName,
                        pSettingName = pShaderAccessesHeuristicKey,
                        type = VkLayerSettingTypeEXT.Bool32,
                        valueCount = 1,
                        pValues = &shaderAccessesHeuristic,
                    };
                }
                var layerSettings = new VkLayerSettingsCreateInfoEXT
                {
                    sType = VkStructureType.LayerSettingsCreateInfoEXT,
                    pNext = instanceCreateInfo.pNext,
                    settingCount = layerSettingCount,
                    pSettings = layerSettingArray,
                };
                if (layerSettingCount > 0)
                    instanceCreateInfo.pNext = &layerSettings;

                lock (GraphicsAdapterFactory.LoaderLock)
                {
                    result = creationHook is not null
                        ? creationHook.CreateInstance(&instanceCreateInfo, out NativeInstance)
                        : vkCreateInstance(&instanceCreateInfo, out NativeInstance);
                }
            }
            if (result != VK_SUCCESS)
                throw new InvalidOperationException($"Failed to create vulkan instance: {result}");

            HasShaderAccessSyncValidation = enableShaderAccessesHeuristic;
            if (enableSyncValidation)
            {
                Log.Info(enableShaderAccessesHeuristic
                    ? "Vulkan synchronization validation enabled, shader accesses included"
                    : $"Vulkan synchronization validation enabled, shader accesses not checked (validation layer {validationLayerVersion} is older than {ShaderAccessesHeuristicMinimumLayerVersion})");
            }
            if (enableGpuValidation)
                Log.Info("Vulkan GPU-assisted validation enabled");

            NativeInstanceApi = new VkInstanceApi(NativeInstance);

            HasDebugUtilsSupport = enableDebugUtils
                && NativeInstanceApi.vkCmdBeginDebugUtilsLabelEXT_ptr != default
                && NativeInstanceApi.vkCmdEndDebugUtilsLabelEXT_ptr != default
                && NativeInstanceApi.vkSetDebugUtilsObjectNameEXT_ptr != default;

            // Create debug messenger only with the validation layer, and if the extension was actually enabled and the function is available.
            // The Vulkan loader may advertise VK_EXT_debug_utils but fail to provide the function
            // if no validation layers are installed.
            if (enableValidation && enableDebugUtils && NativeInstanceApi.vkCreateDebugUtilsMessengerEXT_ptr != default)
            {
                var createInfo = new VkDebugUtilsMessengerCreateInfoEXT
                {
                    sType = VkStructureType.DebugUtilsMessengerCreateInfoEXT,
                    messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Verbose | VkDebugUtilsMessageSeverityFlagsEXT.Info | VkDebugUtilsMessageSeverityFlagsEXT.Error | VkDebugUtilsMessageSeverityFlagsEXT.Warning,
                    messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation | VkDebugUtilsMessageTypeFlagsEXT.Performance,
                    pfnUserCallback = &DebugReport
                };

                NativeInstanceApi.vkCreateDebugUtilsMessengerEXT(&createInfo, null, out debugReportCallback).CheckResult();
            }
        }

        /// <summary>
        ///   Gets the physical devices of the instance, in the order of the Vulkan loader.
        /// </summary>
        internal unsafe VkPhysicalDevice[] EnumeratePhysicalDevices()
        {
            lock (GraphicsAdapterFactory.LoaderLock)
            {
                uint count = 0;
                NativeInstanceApi.vkEnumeratePhysicalDevices(&count, null).CheckResult();

                var physicalDevices = new VkPhysicalDevice[count];
                NativeInstanceApi.vkEnumeratePhysicalDevices(physicalDevices).CheckResult();
                return physicalDevices;
            }
        }

        private unsafe static HashSet<VkUtf8String> GetAvailableExtensionNames(Span<VkUtf8String> supportedExtensionNames)
        {
            var availableExtensionNames = new HashSet<VkUtf8String>();
            vkEnumerateInstanceExtensionProperties(out uint extensionCount).CheckResult();
            var extensionProperties = new VkExtensionProperties[extensionCount];
            vkEnumerateInstanceExtensionProperties(extensionProperties).CheckResult();

            for (int index = 0; index < extensionCount; index++)
            {
                var extensionProperty = extensionProperties[index];
                var name = new VkUtf8String(extensionProperty.extensionName).Span;
                var indexOfExtensionName = supportedExtensionNames.IndexOf(name);

                if (indexOfExtensionName >= 0)
                    availableExtensionNames.Add(supportedExtensionNames[indexOfExtensionName]);
            }

            return availableExtensionNames;
        }

        private static void ValidateSurfaceExtensionNamesAvailability(HashSet<VkUtf8String> availableExtensionNames)
        {
            if (!availableExtensionNames.Contains(VK_KHR_SURFACE_EXTENSION_NAME))
                throw new InvalidOperationException($"Required extension {Encoding.UTF8.GetString(VK_KHR_SURFACE_EXTENSION_NAME)} is not available");

            if (Platform.Type == PlatformType.Windows)
            {
                if (!availableExtensionNames.Contains(VK_KHR_WIN32_SURFACE_EXTENSION_NAME))
                    throw new InvalidOperationException($"Required extension {Encoding.UTF8.GetString(VK_KHR_WIN32_SURFACE_EXTENSION_NAME)} is not available");
            }
            else if (Platform.Type == PlatformType.Android)
            {
                if (!availableExtensionNames.Contains(VK_KHR_ANDROID_SURFACE_EXTENSION_NAME))
                    throw new InvalidOperationException($"Required extension {Encoding.UTF8.GetString(VK_KHR_ANDROID_SURFACE_EXTENSION_NAME)} is not available");
            }
            else if (Platform.Type == PlatformType.Linux)
            {
                if (!availableExtensionNames.Contains(VK_KHR_XLIB_SURFACE_EXTENSION_NAME)
                    && !availableExtensionNames.Contains(VK_KHR_XCB_SURFACE_EXTENSION_NAME))
                {
                    throw new InvalidOperationException("None of the supported surface extensions VK_KHR_xcb_surface or VK_KHR_xlib_surface is available");
                }
            }
            else if (Platform.Type == PlatformType.macOS || Platform.Type == PlatformType.iOS)
            {
                if (!availableExtensionNames.Contains(VK_EXT_METAL_SURFACE_EXTENSION_NAME))
                    throw new InvalidOperationException($"Required extension {Encoding.UTF8.GetString(VK_EXT_METAL_SURFACE_EXTENSION_NAME)} is not available");
            }
        }

        private static VkUtf8String GetPlatformRelatedSurfaceExtensionName(HashSet<VkUtf8String> availableExtensionNames)
        {
            VkUtf8String surfaceExtensionName = VK_KHR_SURFACE_EXTENSION_NAME;

            if (Platform.Type == PlatformType.Windows)
            {
                surfaceExtensionName = VK_KHR_WIN32_SURFACE_EXTENSION_NAME;
            }
            else if (Platform.Type == PlatformType.Android)
            {
                surfaceExtensionName = VK_KHR_ANDROID_SURFACE_EXTENSION_NAME;
            }
            else if (Platform.Type == PlatformType.Linux)
            {
                if (availableExtensionNames.Contains(VK_KHR_XLIB_SURFACE_EXTENSION_NAME))
                {
                    surfaceExtensionName = VK_KHR_XLIB_SURFACE_EXTENSION_NAME;
                }
                else if (availableExtensionNames.Contains(VK_KHR_XCB_SURFACE_EXTENSION_NAME))
                {
                    surfaceExtensionName = VK_KHR_XCB_SURFACE_EXTENSION_NAME;
                }
            }
            else if (Platform.Type == PlatformType.macOS || Platform.Type == PlatformType.iOS)
            {
                surfaceExtensionName = VK_EXT_METAL_SURFACE_EXTENSION_NAME;
            }

            return surfaceExtensionName;
        }

        [UnmanagedCallersOnly]
        private unsafe static uint DebugReport(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types, VkDebugUtilsMessengerCallbackDataEXT* pCallbackData, void* userData)
        {
            var message = new VkUtf8String(pCallbackData->pMessage).ToString();

            // If a GraphicsDevice is active in debug mode, route through its scope-aware logger
            // so messages get a "[scope]:" prefix and the leaf gets attribution. Validation +
            // Performance categories are draw-relevant; General is mostly init/shutdown noise.
            var device = GraphicsDevice.DebugMessengerDevice;
            bool isDrawCategory = (types & (VkDebugUtilsMessageTypeFlagsEXT.Validation | VkDebugUtilsMessageTypeFlagsEXT.Performance)) != 0;

            // GPU-Assisted Validation (instrumented shaders, results read back on a worker)
            // arrives asynchronously to recording. The Khronos validation layer tags those with
            // ID names containing "GPU-AV"/"GPUAV"/"GPU-Assisted". Skip attribution and the
            // tree-dump trigger so GBV-only frames stay quiet.
            bool isGbv = device is not null && device.DebugGpuValidationEnabled;
            if (!isGbv && pCallbackData->pMessageIdName != null)
            {
                var idName = new VkUtf8String(pCallbackData->pMessageIdName).ToString();
                isGbv = idName.Contains("GPU-AV", StringComparison.Ordinal)
                     || idName.Contains("GPUAV", StringComparison.Ordinal)
                     || idName.Contains("GPU-Assisted", StringComparison.Ordinal);
            }
            bool attributable = device is not null && !isGbv;
            string scopePrefix = "";
            DebugScopeFrame leaf = null;
            if (attributable)
            {
                leaf = device.GetDebugCurrentFrame();
                var leafName = device.GetDebugLeafScopeName();
                if (leafName is not null)
                    scopePrefix = $"[{leafName}]: ";
            }

            if (severity >= VkDebugUtilsMessageSeverityFlagsEXT.Error)
            {
                GraphicsDevice.DebugLog.Error($"[Vulkan] {scopePrefix}{message}");
                if (leaf is not null) leaf.Errors++;
                if (device is not null && isDrawCategory && attributable) device.debugSawDrawIssue = true;
            }
            else if (severity >= VkDebugUtilsMessageSeverityFlagsEXT.Warning)
            {
                GraphicsDevice.DebugLog.Warning($"[Vulkan] {scopePrefix}{message}");
                if (leaf is not null) leaf.Warnings++;
                if (device is not null && isDrawCategory && attributable) device.debugSawDrawIssue = true;
            }
            else if (severity >= VkDebugUtilsMessageSeverityFlagsEXT.Info)
            {
                Log.Info($"[Vulkan] {message}");
            }
            else
            {
                Log.Debug($"[Vulkan] {message}");
            }

            return VK_FALSE;
        }

        public unsafe void Dispose()
        {
            if (debugReportCallback != VkDebugUtilsMessengerEXT.Null)
            {
                NativeInstanceApi.vkDestroyDebugUtilsMessengerEXT(debugReportCallback, null);
                debugReportCallback = VkDebugUtilsMessengerEXT.Null;
            }

            NativeInstanceApi.vkDestroyInstance(null);
        }
    }
}
#endif 
