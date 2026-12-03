// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Stride.Core.Presentation.Avalonia.Windows;

/// <summary>
/// The name of the application in the menu bar of macOS.
/// </summary>
/// <remarks>
/// AppKit takes it from the <c>CFBundleName</c> of the main bundle, which for <c>dotnet</c> has none, so it shows "dotnet".
/// Avalonia's <c>Application.Name</c> renames the application in LaunchServices, and the menu bar follows only when that
/// name changes: in an application bundle of the same name, it is already that name, and the menu bar keeps "dotnet".
/// </remarks>
public static class MacApplicationName
{
    const uint kCFStringEncodingUTF8 = 0x08000100;

    /// <summary>Shows <paramref name="name"/> in the menu bar. Call it before Avalonia starts, which creates the application.</summary>
    [SupportedOSPlatform("macos")]
    public static void Set(string name)
    {
        // The info dictionary of a bundle is mutable: CoreFoundation fills it in after reading it.
        var info = CFBundleGetInfoDictionary(CFBundleGetMainBundle());
        if (info == 0)
            return;
        var key = CFStringCreateWithCString(0, "CFBundleName", kCFStringEncodingUTF8);
        var value = CFStringCreateWithCString(0, name, kCFStringEncodingUTF8);
        if (key != 0 && value != 0)
            CFDictionarySetValue(info, key, value);
        if (key != 0)
            CFRelease(key);
        if (value != 0)
            CFRelease(value);
    }

    const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(CoreFoundation)]
    static extern nint CFBundleGetMainBundle();

    [DllImport(CoreFoundation)]
    static extern nint CFBundleGetInfoDictionary(nint bundle);

    [DllImport(CoreFoundation)]
    static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);

    [DllImport(CoreFoundation)]
    static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [DllImport(CoreFoundation)]
    static extern void CFRelease(nint value);
}
