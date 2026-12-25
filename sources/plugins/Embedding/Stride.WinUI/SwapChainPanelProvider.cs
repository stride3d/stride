// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stride.Graphics;
using WinRT;

namespace Stride.WinUI;

internal sealed class SwapChainPanelProvider : ISwapChainPanelProvider
{
    [ComImport]
    [Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        [PreserveSig]
        int SetSwapChain(IntPtr swapChain);
    }

    private readonly StrideView view;
    private readonly SwapChainPanel panel;
    private readonly DispatcherQueue dispatcher;
    private int width;
    private int height;
    private float compositionScaleX = 1f;
    private float compositionScaleY = 1f;
    private volatile bool isFocused;
    private volatile bool isVisible;
    private volatile bool disposed;
    private bool isPanelLoaded;

    // A swap chain set before the panel is loaded, with a reference of its own, until the panel takes it
    private IntPtr pendingSwapChain;

    public SwapChainPanelProvider(StrideView view, SwapChainPanel panel)
    {
        this.view = view;
        this.panel = panel;
        dispatcher = view.DispatcherQueue;

        panel.SizeChanged += OnPanelSizeChanged;
        panel.CompositionScaleChanged += OnPanelCompositionScaleChanged;
        panel.Loaded += OnPanelLoaded;
        panel.Unloaded += OnPanelUnloaded;
        view.GotFocus += OnViewGotFocus;
        view.LostFocus += OnViewLostFocus;
        view.SizeChanged += OnViewSizeChanged;

        UpdateSnapshot(raiseEvents: false);
    }

    public int Width => Volatile.Read(ref width);

    public int Height => Volatile.Read(ref height);

    public float CompositionScaleX => Volatile.Read(ref compositionScaleX);

    public float CompositionScaleY => Volatile.Read(ref compositionScaleY);

    public bool IsFocused => isFocused;

    public bool IsVisible => isVisible;

    public event EventHandler SizeChanged;

    public event EventHandler FocusChanged;

    public void SetSwapChain(IntPtr swapChain)
    {
        if (disposed)
            return;

        if (dispatcher.HasThreadAccess)
        {
            SetSwapChainCore(swapChain);
            return;
        }

        if (swapChain == IntPtr.Zero)
        {
            dispatcher.TryEnqueue(() => SetSwapChainCore(IntPtr.Zero));
            return;
        }

        using var completed = new ManualResetEventSlim();
        ExceptionDispatchInfo error = null;
        if (!dispatcher.TryEnqueue(() =>
        {
            try
            {
                SetSwapChainCore(swapChain);
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                completed.Set();
            }
        }))
        {
            throw new InvalidOperationException("The WinUI dispatcher is not available.");
        }

        completed.Wait();
        error?.Throw();
    }

    internal void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        isVisible = false;
        panel.SizeChanged -= OnPanelSizeChanged;
        panel.CompositionScaleChanged -= OnPanelCompositionScaleChanged;
        panel.Loaded -= OnPanelLoaded;
        panel.Unloaded -= OnPanelUnloaded;
        view.GotFocus -= OnViewGotFocus;
        view.LostFocus -= OnViewLostFocus;
        view.SizeChanged -= OnViewSizeChanged;
        ReleasePendingSwapChain();
    }

    private void SetSwapChainCore(IntPtr swapChain)
    {
        ReleasePendingSwapChain();
        if (disposed)
            return;

        if (!isPanelLoaded)
        {
            if (swapChain != IntPtr.Zero)
            {
                Marshal.AddRef(swapChain);
                pendingSwapChain = swapChain;
            }
            return;
        }

        AttachSwapChain(swapChain);
    }

    private void AttachSwapChain(IntPtr swapChain)
    {
        var panelNative = panel.As<ISwapChainPanelNative>();
        var result = panelNative.SetSwapChain(swapChain);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    }

    private void UpdateSnapshot(bool raiseEvents)
    {
        var scaleX = (float)panel.CompositionScaleX;
        var scaleY = (float)panel.CompositionScaleY;
        if (scaleX <= 0)
            scaleX = 1f;
        if (scaleY <= 0)
            scaleY = 1f;

        var newWidth = (int)Math.Round(panel.ActualWidth * scaleX);
        var newHeight = (int)Math.Round(panel.ActualHeight * scaleY);
        var visible = isPanelLoaded && newWidth > 0 && newHeight > 0 && panel.Visibility == Visibility.Visible && view.Visibility == Visibility.Visible;
        var sizeChanged = newWidth != Volatile.Read(ref width)
            || newHeight != Volatile.Read(ref height)
            || scaleX != Volatile.Read(ref compositionScaleX)
            || scaleY != Volatile.Read(ref compositionScaleY);

        Volatile.Write(ref compositionScaleX, scaleX);
        Volatile.Write(ref compositionScaleY, scaleY);
        Volatile.Write(ref width, newWidth);
        Volatile.Write(ref height, newHeight);
        isVisible = visible;

        if (raiseEvents && sizeChanged)
            SizeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSnapshot(true);

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSnapshot(true);

    private void OnPanelCompositionScaleChanged(SwapChainPanel sender, object args) => UpdateSnapshot(true);

    private void OnPanelLoaded(object sender, RoutedEventArgs e)
    {
        isPanelLoaded = true;
        if (pendingSwapChain != IntPtr.Zero)
        {
            var swapChain = pendingSwapChain;
            pendingSwapChain = IntPtr.Zero;
            try
            {
                AttachSwapChain(swapChain);
            }
            finally
            {
                Marshal.Release(swapChain);
            }
        }

        UpdateSnapshot(true);
    }

    private void ReleasePendingSwapChain()
    {
        if (pendingSwapChain == IntPtr.Zero)
            return;

        Marshal.Release(pendingSwapChain);
        pendingSwapChain = IntPtr.Zero;
    }

    private void OnPanelUnloaded(object sender, RoutedEventArgs e)
    {
        isPanelLoaded = false;
        UpdateSnapshot(true);
    }

    private void OnViewGotFocus(object sender, RoutedEventArgs e)
    {
        isFocused = true;
        FocusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnViewLostFocus(object sender, RoutedEventArgs e)
    {
        isFocused = false;
        FocusChanged?.Invoke(this, EventArgs.Empty);
    }
}
