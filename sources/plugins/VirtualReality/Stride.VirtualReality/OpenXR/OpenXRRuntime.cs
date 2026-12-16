// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using Silk.NET.Core;
using Silk.NET.OpenXR;
using Silk.NET.OpenXR.Extensions.FB;
using Stride.Core.Diagnostics;
using Stride.Games;
using Stride.Graphics;

#if STRIDE_GRAPHICS_API_VULKAN
using Silk.NET.Core.Native;
using Vortice.Vulkan;
#endif

namespace Stride.VirtualReality;

/// <summary>
/// The OpenXR instance of a game and the headset system it found. An <see cref="OpenXRHmd"/> takes it and disposes it.
/// </summary>
internal sealed unsafe class OpenXRRuntime : IDisposable
{
    private static readonly Logger Logger = GlobalLogger.GetLogger("OpenXRHmd");

#if STRIDE_GRAPHICS_API_VULKAN
    private OpenXRVulkanCreationHook? vulkanHook;
#endif

    private OpenXRRuntime(XR xr, Instance instance, ulong systemId, bool passthroughEnabled, bool displayRefreshRateEnabled)
    {
        Xr = xr;
        Instance = instance;
        SystemId = systemId;
        PassthroughEnabled = passthroughEnabled;
        DisplayRefreshRateEnabled = displayRefreshRateEnabled;
    }

    public XR Xr { get; }

    public Instance Instance { get; private set; }

    public ulong SystemId { get; }

    /// <summary>
    /// Whether the instance has the <c>XR_FB_passthrough</c> extension.
    /// </summary>
    public bool PassthroughEnabled { get; }

    /// <summary>
    /// Whether the instance has the <c>XR_FB_display_refresh_rate</c> extension.
    /// </summary>
    public bool DisplayRefreshRateEnabled { get; }

    /// <summary>
    /// Whether the game can render to the headset with this runtime: the graphics device was created as OpenXR needs.
    /// </summary>
#if STRIDE_GRAPHICS_API_VULKAN
    public bool IsUsable => vulkanHook is null || !vulkanHook.HasFallenBack;
#else
    public bool IsUsable => true;
#endif

    /// <summary>
    /// Creates the OpenXR instance and finds the headset.
    /// </summary>
    /// <param name="enablePassthrough">Whether to enable <c>XR_FB_passthrough</c>, when the runtime has it.</param>
    /// <returns>The runtime, or <see langword="null"/> when OpenXR has no runtime or no headset (the reason is logged).</returns>
    public static OpenXRRuntime? Create(bool enablePassthrough)
    {
        var xr = XR.GetApi();
        if (xr is null)
        {
            Logger.Info("The OpenXR loader could not be loaded");
            return null;
        }

        var extensions = new List<string>(OpenXRHmd.extensions);
        if (enablePassthrough)
            extensions.Add(OpenXRUtils.XR_FB_PASSTHROUGH_EXTENSION_NAME);
        // CreateRuntime leaves it out when the runtime doesn't list it
        extensions.Add(FBDisplayRefreshRate.ExtensionName);

        var instance = xr.CreateRuntime(extensions, Logger);
        if (instance.Handle == 0)
        {
            xr.Dispose();
            return null;
        }

        var systemId = xr.GetSystem(instance, Logger);
        if (systemId == 0)
        {
            Logger.Info("The OpenXR runtime finds no headset");
            xr.DestroyInstance(instance).CheckResult();
            xr.Dispose();
            return null;
        }

        var passthroughEnabled = enablePassthrough && xr.IsInstanceExtensionPresent(null, OpenXRUtils.XR_FB_PASSTHROUGH_EXTENSION_NAME);
        var displayRefreshRateEnabled = xr.IsInstanceExtensionPresent(null, FBDisplayRefreshRate.ExtensionName);
        return new OpenXRRuntime(xr, instance, systemId, passthroughEnabled, displayRefreshRateEnabled);
    }

    /// <summary>
    /// Starts OpenXR before the graphics device, and makes the device be created on the GPU of the headset. On Vulkan,
    /// the OpenXR runtime also creates the Vulkan instance and device.
    /// </summary>
    /// <param name="required">Whether to throw when OpenXR can't start, instead of returning <see langword="null"/>.</param>
    /// <param name="deviceManager">The device manager of the game, which creates the device on the adapter OpenXR names.</param>
    /// <returns>The runtime, or <see langword="null"/> when OpenXR can't start (the reason is logged).</returns>
    /// <exception cref="InvalidOperationException"><paramref name="required"/> is <see langword="true"/> and OpenXR can't start.</exception>
    public static OpenXRRuntime? StartBeforeDevice(bool required, GraphicsDeviceManager? deviceManager)
    {
        OpenXRRuntime? runtime = null;
        try
        {
            // Passthrough is turned on whenever the runtime has it: the graphics compositor asks for it later
            runtime = Create(enablePassthrough: true)
                ?? throw new InvalidOperationException("there is no OpenXR runtime or no headset");
            var adapterUid = runtime.PrepareGraphicsAdapter(required);
            if (deviceManager is not null)
            {
                if (!string.IsNullOrEmpty(deviceManager.RequiredAdapterUid) && deviceManager.RequiredAdapterUid != adapterUid.ToString())
                    Logger.Info($"The graphics adapter {deviceManager.RequiredAdapterUid} the game asked for is replaced by the one of the headset");
                deviceManager.RequiredAdapterUid = adapterUid.ToString();
            }
            return runtime;
        }
        catch (Exception exception)
        {
            runtime?.Dispose();
            if (required)
                throw new InvalidOperationException($"VR is required at startup, but OpenXR can't start: {exception.Message}", exception);

            Logger.Info($"The game starts without VR: OpenXR can't start ({exception.Message})");
            return null;
        }
    }

    /// <summary>
    /// Gets an OpenXR function of the instance.
    /// </summary>
    public void* GetFunction(string name)
    {
        var function = new PfnVoidFunction();
        Xr.GetInstanceProcAddr(Instance, name, ref function).CheckResult(name);
        return (void*)function.Handle;
    }

    /// <summary>
    /// Finds the graphics adapter the headset is on, as OpenXR requires the device to be created on it.
    /// </summary>
    /// <returns>The <see cref="GraphicsAdapter.AdapterUid"/> of the adapter.</returns>
    private long PrepareGraphicsAdapter(bool required)
    {
#if STRIDE_GRAPHICS_API_DIRECT3D11
        var requirements = new GraphicsRequirementsD3D11KHR { Type = StructureType.GraphicsRequirementsD3D11Khr };
        GetGraphicsRequirements("xrGetD3D11GraphicsRequirementsKHR", &requirements);
        return (long)requirements.AdapterLuid;
#elif STRIDE_GRAPHICS_API_DIRECT3D12
        var requirements = new GraphicsRequirementsD3D12KHR { Type = StructureType.GraphicsRequirementsD3D12Khr };
        GetGraphicsRequirements("xrGetD3D12GraphicsRequirementsKHR", &requirements);
        return (long)requirements.AdapterLuid;
#elif STRIDE_GRAPHICS_API_VULKAN
        // openxr.h makes each XR_TYPE_*_VULKAN2_KHR an alias of the XR_TYPE_*_VULKAN_KHR type, but Silk.NET gives the
        // *Vulkan2Khr values other numbers, which runtimes refuse: the *VulkanKhr values are used for the Vulkan2 structures
        var requirements = new GraphicsRequirementsVulkan2KHR { Type = StructureType.GraphicsRequirementsVulkanKhr };
        GetGraphicsRequirements("xrGetVulkanGraphicsRequirements2KHR", &requirements);
        if (requirements.MinApiVersionSupported > OpenXRVulkanCreationHook.VulkanApiVersion)
            throw new InvalidOperationException($"the OpenXR runtime needs Vulkan {FormatVersion(requirements.MinApiVersionSupported)}, and Stride uses Vulkan 1.3");

        vulkanHook = new OpenXRVulkanCreationHook(this, required);
        GraphicsAdapterFactory.SetVulkanCreationHook(vulkanHook);

        // Lists the adapters, with an instance the runtime creates
        var instance = GraphicsAdapterFactory.GetInstance(enableValidation: false).NativeInstance;
        if (vulkanHook.HasFallenBack)
            throw new InvalidOperationException("the OpenXR runtime could not create the Vulkan instance");

        var physicalDevice = vulkanHook.GetPhysicalDevice(instance);
        foreach (var adapter in GraphicsAdapterFactory.Adapters)
        {
            if (adapter.GetPhysicalDevice(enableValidation: false) == physicalDevice)
                return adapter.AdapterUid;
        }
        throw new InvalidOperationException("the GPU of the headset is not a Vulkan adapter Stride lists");

        static string FormatVersion(ulong version) => $"{version >> 48}.{(version >> 32) & 0xFFFF}";
#else
        throw new NotSupportedException("OpenXR needs Direct3D 11, Direct3D 12 or Vulkan");
#endif
    }

    /// <summary>
    /// Calls one of the <c>xrGet*GraphicsRequirements*KHR</c> functions, which OpenXR needs before the session and, on
    /// Vulkan, before the instance.
    /// </summary>
    public void GetGraphicsRequirements(string functionName, void* requirements)
    {
        var getRequirements = (delegate* unmanaged[Stdcall]<Instance, ulong, void*, Result>)GetFunction(functionName);
        getRequirements(Instance, SystemId, requirements).CheckResult(functionName);
    }

    public void Dispose()
    {
#if STRIDE_GRAPHICS_API_VULKAN
        // The instances and devices it created stay valid without OpenXR: their later devices are Vulkan's own
        if (vulkanHook is not null)
        {
            vulkanHook.Detach();
            if (GraphicsAdapterFactory.CreationHook == vulkanHook)
                GraphicsAdapterFactory.SetVulkanCreationHook(null);
            vulkanHook = null;
        }
#endif

        if (Instance.Handle != 0)
        {
            Xr.DestroyInstance(Instance).CheckResult();
            Instance = default;
        }

        Xr.Dispose();
    }

#if STRIDE_GRAPHICS_API_VULKAN
    /// <summary>
    /// Creates the Vulkan instances and devices through OpenXR (<c>XR_KHR_vulkan_enable2</c>), which adds the extensions
    /// it needs. When VR is not required and OpenXR fails, it creates them as Stride does, and the game runs without VR.
    /// </summary>
    private sealed class OpenXRVulkanCreationHook(OpenXRRuntime runtime, bool required) : VulkanCreationHook
    {
        /// <summary>
        /// The Vulkan version Stride creates its instance with, as an OpenXR version.
        /// </summary>
        public const ulong VulkanApiVersion = (1ul << 48) | (3ul << 32);

        /// <summary>
        /// Gets whether OpenXR failed to create an instance or a device, which Stride created instead.
        /// </summary>
        public bool HasFallenBack { get; private set; }

        // Set once the OpenXR instance is destroyed
        private bool detached;

        private bool UsesOpenXR => !HasFallenBack && !detached;

        /// <summary>
        /// Makes the hook create the next instances and devices as Stride does, once the OpenXR instance is destroyed.
        /// </summary>
        public void Detach() => detached = true;

        private static PfnVoidFunction GetInstanceProcAddr
            => new((delegate* unmanaged[Cdecl]<void>)(void*)Vortice.Vulkan.Vulkan.vkGetInstanceProcAddr_ptr);

        public override VkResult CreateInstance(VkInstanceCreateInfo* createInfo, out VkInstance instance)
        {
            if (UsesOpenXR)
            {
                var info = new VulkanInstanceCreateInfoKHR
                {
                    Type = StructureType.VulkanInstanceCreateInfoKhr,
                    SystemId = runtime.SystemId,
                    PfnGetInstanceProcAddr = GetInstanceProcAddr,
                    VulkanCreateInfo = createInfo,
                };
                var createVulkanInstance = (delegate* unmanaged[Stdcall]<Instance, VulkanInstanceCreateInfoKHR*, nint*, VkResult*, Result>)runtime.GetFunction("xrCreateVulkanInstanceKHR");

                nint handle = 0;
                var vulkanResult = VkResult.Success;
                var result = createVulkanInstance(runtime.Instance, &info, &handle, &vulkanResult);
                if (result.Success() && vulkanResult == VkResult.Success)
                {
                    instance = new VkInstance(handle);
                    return VkResult.Success;
                }

                if (Fail($"xrCreateVulkanInstanceKHR failed ({result}, {vulkanResult})"))
                {
                    instance = default;
                    return vulkanResult != VkResult.Success ? vulkanResult : VkResult.ErrorInitializationFailed;
                }
            }

            return Vortice.Vulkan.Vulkan.vkCreateInstance(createInfo, out instance);
        }

        public override VkResult CreateDevice(VkInstance instance, VkPhysicalDevice physicalDevice, VkDeviceCreateInfo* createInfo, out VkDevice device)
        {
            if (UsesOpenXR)
            {
                // OpenXR creates a device only on the GPU it names for this instance
                if (GetPhysicalDevice(instance) != physicalDevice)
                {
                    if (Fail("the device is created on another GPU than the one of the headset"))
                    {
                        device = default;
                        return VkResult.ErrorInitializationFailed;
                    }
                }
                else
                {
                    var info = new VulkanDeviceCreateInfoKHR
                    {
                        Type = StructureType.VulkanDeviceCreateInfoKhr,
                        SystemId = runtime.SystemId,
                        PfnGetInstanceProcAddr = GetInstanceProcAddr,
                        VulkanPhysicalDevice = new VkHandle(physicalDevice.Handle),
                        VulkanCreateInfo = createInfo,
                    };
                    var createVulkanDevice = (delegate* unmanaged[Stdcall]<Instance, VulkanDeviceCreateInfoKHR*, nint*, VkResult*, Result>)runtime.GetFunction("xrCreateVulkanDeviceKHR");

                    nint handle = 0;
                    var vulkanResult = VkResult.Success;
                    var result = createVulkanDevice(runtime.Instance, &info, &handle, &vulkanResult);
                    if (result.Success() && vulkanResult == VkResult.Success)
                    {
                        device = new VkDevice(handle);
                        return VkResult.Success;
                    }

                    if (Fail($"xrCreateVulkanDeviceKHR failed ({result}, {vulkanResult})"))
                    {
                        device = default;
                        return vulkanResult != VkResult.Success ? vulkanResult : VkResult.ErrorInitializationFailed;
                    }
                }
            }

            return new VkInstanceApi(instance).vkCreateDevice(physicalDevice, in *createInfo, null, out device);
        }

        /// <summary>
        /// Gets the GPU of the headset, which OpenXR creates the device on (<c>xrGetVulkanGraphicsDevice2KHR</c>).
        /// </summary>
        public VkPhysicalDevice GetPhysicalDevice(VkInstance instance)
        {
            var info = new VulkanGraphicsDeviceGetInfoKHR
            {
                Type = StructureType.VulkanGraphicsDeviceGetInfoKhr,
                SystemId = runtime.SystemId,
                VulkanInstance = new VkHandle(instance.Handle),
            };
            var getGraphicsDevice = (delegate* unmanaged[Stdcall]<Instance, VulkanGraphicsDeviceGetInfoKHR*, nint*, Result>)runtime.GetFunction("xrGetVulkanGraphicsDevice2KHR");

            nint handle = 0;
            getGraphicsDevice(runtime.Instance, &info, &handle).CheckResult("xrGetVulkanGraphicsDevice2KHR");
            return new VkPhysicalDevice(handle);
        }

        /// <summary>
        /// Records that OpenXR failed. Returns whether the failure is an error (VR is required); otherwise Stride creates
        /// the object, and the game runs without VR.
        /// </summary>
        private bool Fail(string reason)
        {
            if (required)
            {
                Logger.Error($"VR is required at startup, but {reason}");
                return true;
            }

            Logger.Info($"The game runs without VR: {reason}");
            HasFallenBack = true;
            return false;
        }
    }
#endif
}
