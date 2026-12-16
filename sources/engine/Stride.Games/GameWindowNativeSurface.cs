// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Graphics;

namespace Stride.Games;

/// <summary>
/// A <see cref="GameWindow"/> that renders into a native platform view.
/// </summary>
internal sealed class GameWindowNativeSurface : GameWindow<INativeSurfaceProvider>
{
    private const int DefaultWidth = 800;
    private const int DefaultHeight = 480;

    private INativeSurfaceProvider surface;
    private int requestedWidth;
    private int requestedHeight;
    private bool isMouseVisible = true;
    private volatile bool focused;

    public override bool AllowUserResizing
    {
        get => false;
        set { }
    }

    public override Rectangle ClientBounds
    {
        get
        {
            var width = surface?.Width ?? 0;
            var height = surface?.Height ?? 0;
            if (width <= 0 || height <= 0)
            {
                width = requestedWidth > 0 ? requestedWidth : DefaultWidth;
                height = requestedHeight > 0 ? requestedHeight : DefaultHeight;
            }

            return new Rectangle(0, 0, width, height);
        }
    }

    public override DisplayOrientation CurrentOrientation => DisplayOrientation.Default;

    public override bool IsMinimized => surface == null
        || surface.NativeSurface == IntPtr.Zero
        || surface.Width <= 0
        || surface.Height <= 0
        || !surface.IsVisible;

    public override bool Focused => focused;

    public override bool IsMouseVisible
    {
        get => isMouseVisible;
        set => isMouseVisible = value;
    }

    public override WindowHandle NativeWindow => surface == null
        ? null
        : new WindowHandle(AppContextType.NativeSurface, surface, surface.NativeSurface);

    public override bool Visible
    {
        get => surface?.IsVisible ?? false;
        set { }
    }

    public override double Opacity
    {
        get => 1.0;
        set { }
    }

    public override bool IsBorderLess
    {
        get => true;
        set { }
    }

    internal override bool UsesExclusiveFullscreen => false;

    public override void BeginScreenDeviceChange(bool willBeFullScreen)
    {
    }

    public override void EndScreenDeviceChange(int clientWidth, int clientHeight)
    {
    }

    protected internal override void SetSupportedOrientations(DisplayOrientation orientations)
    {
    }

    protected override void SetTitle(string title)
    {
    }

    protected override void Initialize(GameContext<INativeSurfaceProvider> context)
    {
        surface = context.Control ?? throw new ArgumentNullException(nameof(context.Control));
        requestedWidth = context.RequestedWidth;
        requestedHeight = context.RequestedHeight;
        focused = surface.IsFocused;
        surface.SizeChanged += OnSurfaceSizeChanged;
        surface.FocusChanged += OnSurfaceFocusChanged;
    }

    internal override void Resize(int width, int height)
    {
        requestedWidth = width;
        requestedHeight = height;
    }

    internal override void Run()
    {
        Debug.Assert(InitCallback != null, $"{nameof(InitCallback)} is null");
        Debug.Assert(RunCallback != null, $"{nameof(RunCallback)} is null");

        InitCallback?.Invoke();

        while (!Exiting)
        {
            RunCallback?.Invoke();
        }

        // Closing lets the game wait for the GPU before the surface goes away
        OnClosing(this, EventArgs.Empty);
        Destroy();
        ExitCallback?.Invoke();
    }

    protected override void Destroy()
    {
        if (surface != null)
        {
            surface.SizeChanged -= OnSurfaceSizeChanged;
            surface.FocusChanged -= OnSurfaceFocusChanged;
            surface = null;
        }

        base.Destroy();
    }

    private void OnSurfaceSizeChanged(object sender, EventArgs e)
    {
        if (surface is { Width: > 0, Height: > 0 })
            OnClientSizeChanged(sender, e);
    }

    private void OnSurfaceFocusChanged(object sender, EventArgs e)
    {
        // An embedded game keeps running while the host view does not have focus.
        focused = surface?.IsFocused ?? false;
    }
}
