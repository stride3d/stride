// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using Stride.Core.Mathematics;
using Stride.Graphics;

namespace Stride.Games;

/// <summary>
/// A <see cref="GameWindow"/> that renders into a view of a UI framework, which decides its size and visibility.
/// </summary>
internal sealed class GameWindowHosted : GameWindow<IHostSurface>
{
    private IHostSurface surface;
    private bool isMouseVisible = true;
    private volatile bool focused;
    private int sizeChangedPending;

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
            return width > 0 && height > 0 ? new Rectangle(0, 0, width, height) : Rectangle.Empty;
        }
    }

    public override DisplayOrientation CurrentOrientation => DisplayOrientation.Default;

    // A native surface can be gone while its view keeps its size, and iOS ends an app that draws in the background.
    // A swap-chain panel keeps its swap chain while it is hidden, so it only needs a size.
    public override bool IsMinimized => surface is not { Width: > 0, Height: > 0 }
        || (surface is INativeSurfaceProvider native && (native.NativeSurface == IntPtr.Zero || !native.IsVisible));

    public override bool Focused => focused;

    public override bool IsMouseVisible
    {
        get => isMouseVisible;
        set => isMouseVisible = value;
    }

    // Read each time: on Android and iOS, the native surface can change or go away while the game runs
    public override WindowHandle NativeWindow => surface == null
        ? null
        : new WindowHandle(AppContextType.Hosted, surface, (surface as INativeSurfaceProvider)?.NativeSurface ?? IntPtr.Zero);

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

    protected override void Initialize(GameContext<IHostSurface> context)
    {
        surface = context.Control ?? throw new ArgumentNullException(nameof(context.Control));
        focused = surface.IsFocused;
        surface.SizeChanged += OnSurfaceSizeChanged;
        surface.FocusChanged += OnSurfaceFocusChanged;

        // The device starts with the preferred back buffer size, which can differ from the size of the view:
        // the first iteration of Run applies the size of the view
        sizeChangedPending = 1;
    }

    internal override void Resize(int width, int height)
    {
        // The size follows the layout of the view.
    }

    internal override void Run()
    {
        Debug.Assert(InitCallback != null, $"{nameof(InitCallback)} is null");
        Debug.Assert(RunCallback != null, $"{nameof(RunCallback)} is null");

        InitCallback?.Invoke();

        while (!Exiting)
        {
            if (Interlocked.Exchange(ref sizeChangedPending, 0) != 0)
                OnClientSizeChanged(this, EventArgs.Empty);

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

    // The view raises SizeChanged on its UI thread. Run raises ClientSizeChanged on the game thread, between two frames,
    // where GraphicsDeviceManager doesn't change the device and the handlers of the game run as with the other windows.
    private void OnSurfaceSizeChanged(object sender, EventArgs e) => Interlocked.Exchange(ref sizeChangedPending, 1);

    private void OnSurfaceFocusChanged(object sender, EventArgs e)
    {
        // An embedded game keeps running while the host view does not have focus,
        // so focus only updates Window.Focused and does not deactivate the game.
        focused = surface?.IsFocused ?? false;
    }
}
