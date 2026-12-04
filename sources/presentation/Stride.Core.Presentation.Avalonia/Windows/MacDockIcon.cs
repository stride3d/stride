// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;

namespace Stride.Core.Presentation.Avalonia.Windows;

/// <summary>
/// The icon of the application in the Dock of macOS.
/// </summary>
/// <remarks>
/// The launcher and Game Studio run outside of any application bundle, so macOS has no icon file for them, and Avalonia
/// doesn't set the Dock icon from <c>Window.Icon</c>.
/// </remarks>
public static class MacDockIcon
{
    /// <summary>Shows the largest PNG image of the <c>.ico</c> resource at <paramref name="ico"/> as the icon of the application.</summary>
    [SupportedOSPlatform("macos")]
    public static void Set(Uri ico)
    {
        using var stream = AssetLoader.Open(ico);
        if (LargestPng(stream) is { } image)
            Set(image);
    }

    /// <summary>Shows <paramref name="image"/>, PNG data, as the icon of the application.</summary>
    [SupportedOSPlatform("macos")]
    public static void Set(byte[] image)
    {
        var data = objc_msgSend(objc_msgSend(objc_getClass("NSData"), sel_registerName("alloc")), sel_registerName("initWithBytes:length:"), image, (nuint)image.Length);
        var nsImage = objc_msgSend(objc_msgSend(objc_getClass("NSImage"), sel_registerName("alloc")), sel_registerName("initWithData:"), data);
        objc_msgSend(data, sel_registerName("release"));
        if (nsImage == 0)
            return;
        var application = objc_msgSend(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        objc_msgSend(application, sel_registerName("setApplicationIconImage:"), nsImage);
        objc_msgSend(nsImage, sel_registerName("release"));
    }

    /// <summary>The largest PNG image of an <c>.ico</c> file, or null when it has none: its 256-pixel image is usually one.</summary>
    public static byte[]? LargestPng(Stream ico)
    {
        using var memory = new MemoryStream();
        ico.CopyTo(memory);
        var data = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        if (data.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) != 1)
            return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        byte[]? largest = null;
        var largestWidth = 0;
        for (var i = 0; i < count && 6 + 16 * (i + 1) <= data.Length; i++)
        {
            var entry = data.Slice(6 + 16 * i, 16);
            // 0 stands for 256.
            var width = entry[0] == 0 ? 256 : entry[0];
            var size = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
            if (width <= largestWidth || size < 8 || offset < 0 || offset > data.Length - size)
                continue;
            var image = data.Slice(offset, size);
            if (image.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
            {
                largest = image.ToArray();
                largestWidth = width;
            }
        }
        return largest;
    }

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern nint objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern nint sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern nint objc_msgSend(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern nint objc_msgSend(nint receiver, nint selector, nint argument);

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern nint objc_msgSend(nint receiver, nint selector, byte[] bytes, nuint length);
}
