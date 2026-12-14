// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN
using Vortice.Vulkan;

namespace Stride.Graphics;

/// <summary>
///   Creates the Vulkan instances and devices in place of <c>vkCreateInstance</c> and <c>vkCreateDevice</c>, for a library
///   that must create them itself, such as an OpenXR runtime, which adds the extensions it needs.
/// </summary>
/// <remarks>
///   Installed with <see cref="GraphicsAdapterFactory.SetVulkanCreationHook"/>. The objects it creates are destroyed with
///   <c>vkDestroyInstance</c> and <c>vkDestroyDevice</c>.
/// </remarks>
internal abstract unsafe class VulkanCreationHook
{
    /// <summary>
    ///   Creates a Vulkan instance from the create info Stride built.
    /// </summary>
    public abstract VkResult CreateInstance(VkInstanceCreateInfo* createInfo, out VkInstance instance);

    /// <summary>
    ///   Creates a Vulkan device from the create info Stride built, on a physical device of an instance this hook created.
    /// </summary>
    public abstract VkResult CreateDevice(VkInstance instance, VkPhysicalDevice physicalDevice, VkDeviceCreateInfo* createInfo, out VkDevice device);
}
#endif
