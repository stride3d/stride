// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Stride.Launcher.Services;

/// <summary>
/// The icon of the launcher in the Dock of macOS.
/// </summary>
/// <remarks>
/// The launcher runs outside of any application bundle, also when the menu entry starts it, so macOS has no icon file for it,
/// and Avalonia doesn't set the Dock icon from <c>Window.Icon</c>.
/// </remarks>
[SupportedOSPlatform("macos")]
internal static class MacDockIcon
{
    /// <summary>Shows <paramref name="image"/>, PNG data, as the icon of the application.</summary>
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
