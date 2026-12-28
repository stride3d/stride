// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Xunit;

using Stride.Core;

namespace Stride.Graphics.Tests;

/// <summary>
///   An SDL window that nobody disposed is unregistered by its finalizer, then destroyed by the thread that processes the
///   events: the next windows, which can get the same SDL address, still open.
/// </summary>
public class TestSdlWindowFinalizer
{
    [SkippableFact]
    public void WindowsThatNobodyDisposedAreDestroyed()
    {
        Skip.If(Platform.Type != PlatformType.Windows, "Win32 tells whether the native window still exists.");

        for (int i = 0; i < 10; i++)
        {
            var hwnd = OpenWindow();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SDL.Application.ProcessEvents();

            Assert.False(IsWindow(hwnd));
        }
    }

    // Not inlined, so that nothing references the window once it returns
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IntPtr OpenWindow() => new SDL.Window("Never disposed").Handle;

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
}
