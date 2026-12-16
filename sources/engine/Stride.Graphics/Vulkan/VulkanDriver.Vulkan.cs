// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Runtime.InteropServices;

namespace Stride.Graphics;

/// <summary>
///   Identifies the Vulkan driver the game runs on, where its behavior needs a workaround.
/// </summary>
internal static unsafe class VulkanDriver
{
#if STRIDE_PLATFORM_ANDROID
    [DllImport("libc.so")]
    private static extern int __system_property_get(string name, byte* value);

    /// <summary>
    ///   Gets whether the Vulkan driver is gfxstream, the Android emulator's guest driver (vulkan.ranchu.so).
    /// </summary>
    public static readonly bool IsGfxstream = DetectGfxstream();

    private static bool DetectGfxstream()
    {
        // Android loads vulkan.<ro.hardware.vulkan>.so: gfxstream's guest driver is vulkan.ranchu.so
        const int MaxPropertyValueLength = 92;
        var value = stackalloc byte[MaxPropertyValueLength];
        int length = __system_property_get("ro.hardware.vulkan", value);
        return length > 0 && new ReadOnlySpan<byte>(value, length).SequenceEqual("ranchu"u8);
    }
#else
    public static readonly bool IsGfxstream = false;
#endif
}

#endif
