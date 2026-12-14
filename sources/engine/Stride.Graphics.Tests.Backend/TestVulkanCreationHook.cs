// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN
using System;
using System.Collections.Generic;
using Vortice.Vulkan;
using Xunit;
using static Vortice.Vulkan.Vulkan;

namespace Stride.Graphics.Tests;

/// <summary>
/// A creation hook, as OpenXR installs on Vulkan, creates the instance from the create info Stride built, and the instance
/// keeps it for its devices.
/// </summary>
public class TestVulkanCreationHook
{
    [Fact]
    public unsafe void HookCreatesTheInstanceFromTheCreateInfoOfStride()
    {
        // Loads the Vulkan loader
        GraphicsAdapterFactory.Initialize();

        var hook = new RecordingHook();
        using var instance = new GraphicsAdapterFactoryInstance(enableValidation: false, hook);

        Assert.Equal(1, hook.InstanceCount);
        Assert.Equal(hook.CreatedInstance, instance.NativeInstance);
        Assert.Same(hook, instance.CreationHook);

        // The extensions Stride asks for reached the hook
        if (instance.HasSurfaceSupport)
            Assert.Contains("VK_KHR_surface", hook.Extensions);

        // The instance works: it lists the GPUs
        uint physicalDeviceCount = 0;
        Assert.Equal(VkResult.Success, instance.NativeInstanceApi.vkEnumeratePhysicalDevices(instance.NativeInstance, &physicalDeviceCount, null));
        Assert.True(physicalDeviceCount > 0);
    }

    private sealed unsafe class RecordingHook : VulkanCreationHook
    {
        public readonly List<string> Extensions = [];
        public int InstanceCount;
        public VkInstance CreatedInstance;

        public override VkResult CreateInstance(VkInstanceCreateInfo* createInfo, out VkInstance instance)
        {
            InstanceCount++;
            for (var i = 0; i < createInfo->enabledExtensionCount; i++)
                Extensions.Add(new VkUtf8String(createInfo->ppEnabledExtensionNames[i]).ToString());

            var result = vkCreateInstance(createInfo, out instance);
            CreatedInstance = instance;
            return result;
        }

        public override VkResult CreateDevice(VkInstance instance, VkPhysicalDevice physicalDevice, VkDeviceCreateInfo* createInfo, out VkDevice device)
            => throw new NotSupportedException("The test creates no device");
    }
}
#endif
