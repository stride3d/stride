// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using Stride.Core.Mathematics;
using Stride.Graphics;

namespace Stride.Games;

/// <summary>
/// A <see cref="GameWindow"/> that renders into a WinUI 3 <c>SwapChainPanel</c>.
/// </summary>
internal sealed class GameWindowWinUI3 : GameWindow<ISwapChainPanelProvider>
{
    private ISwapChainPanelProvider panel;
    private WindowHandle windowHandle;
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
            var width = panel?.Width ?? 0;
            var height = panel?.Height ?? 0;
            return width > 0 && height > 0 ? new Rectangle(0, 0, width, height) : Rectangle.Empty;
        }
    }

    public override DisplayOrientation CurrentOrientation => DisplayOrientation.Default;

    public override bool IsMinimized => panel != null && (panel.Width <= 0 || panel.Height <= 0);

    public override bool Focused => focused;

    public override bool IsMouseVisible
    {
        get => isMouseVisible;
        set => isMouseVisible = value;
    }

    public override WindowHandle NativeWindow => windowHandle;

    public override bool Visible
    {
        get => panel?.IsVisible ?? false;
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

    protected override void Initialize(GameContext<ISwapChainPanelProvider> context)
    {
        panel = context.Control ?? throw new ArgumentNullException(nameof(context.Control));
        windowHandle = new WindowHandle(AppContextType.WinUI3, panel, IntPtr.Zero);
        focused = panel.IsFocused;
        panel.SizeChanged += OnPanelSizeChanged;
        panel.FocusChanged += OnPanelFocusChanged;
    }

    internal override void Resize(int width, int height)
    {
        // The panel size follows the XAML layout.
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

        OnClosing(this, EventArgs.Empty);
        Destroy();
        ExitCallback?.Invoke();
    }

    protected override void Destroy()
    {
        if (panel != null)
        {
            panel.SizeChanged -= OnPanelSizeChanged;
            panel.FocusChanged -= OnPanelFocusChanged;
            panel = null;
        }

        base.Destroy();
    }

    // The panel raises SizeChanged on the UI thread. Run raises ClientSizeChanged on the game thread, between two frames,
    // where GraphicsDeviceManager doesn't change the device and the handlers of the game run as with the other windows.
    private void OnPanelSizeChanged(object sender, EventArgs e) => Interlocked.Exchange(ref sizeChangedPending, 1);

    private void OnPanelFocusChanged(object sender, EventArgs e)
    {
        // An embedded game keeps running while the host control does not have focus,
        // so focus only updates Window.Focused and does not deactivate the game.
        focused = panel?.IsFocused ?? false;
    }
}
