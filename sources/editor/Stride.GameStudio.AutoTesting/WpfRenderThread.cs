// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace Stride.GameStudio.AutoTesting;

/// <summary>
/// Synchronizes with the thread on which WPF draws and presents its windows.
/// </summary>
internal static class WpfRenderThread
{
    private const string MediaContextType = "System.Windows.Media.MediaContext, PresentationCore";

    /// <summary>
    /// Sends the pending drawing commands of the current dispatcher, and blocks until the render thread has processed them.
    /// </summary>
    public static void CompleteRender() => CompleteRender(From(null, Dispatcher.CurrentDispatcher));

    // WPF has no public API for this: the dispatcher only tells when the drawing commands were sent.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompleteRender")]
    private static extern void CompleteRender([UnsafeAccessorType(MediaContextType)] object mediaContext);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "From")]
    [return: UnsafeAccessorType(MediaContextType)]
    private static extern object From([UnsafeAccessorType(MediaContextType)] object? type, Dispatcher dispatcher);
}
