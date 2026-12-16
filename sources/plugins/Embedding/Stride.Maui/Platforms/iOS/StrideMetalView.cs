// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_PLATFORM_IOS
using System;
using System.Collections.Generic;
using System.Threading;
using CoreAnimation;
using CoreGraphics;
using Foundation;
using Microsoft.Maui.ApplicationModel;
using ObjCRuntime;
using Stride.Core.Mathematics;
using Stride.Embedding;
using Stride.Engine;
using Stride.Games;
using Stride.Graphics;
using UIKit;

namespace Stride.Maui.Platforms.iOS;

/// <summary>
/// An iOS <see cref="UIView"/> backed by a <see cref="CAMetalLayer"/> that hosts a Stride <see cref="Game"/>.
/// </summary>
/// <remarks>
/// The game runs on a thread of its own. Call the members on the main thread.
/// </remarks>
[Register(nameof(StrideMetalView))]
public sealed class StrideMetalView : UIView, INativeSurfaceProvider, IGameHostView
{
    private readonly TouchInputBridge inputBridge = new();
    private readonly GameHost host;
    private readonly Dictionary<IntPtr, int> touchIds = new();
    private readonly CAMetalLayer metalLayer;
    private readonly IntPtr layerHandle;
    private int nextTouchId = 1;
    private int surfaceWidth;
    private int surfaceHeight;
    private volatile bool isVisible;
    private volatile bool isFocused;
    private bool isAppActive = true;
    private NSObject? willResignActiveObserver;
    private NSObject? didBecomeActiveObserver;
    private EventHandler? sizeChanged;
    private EventHandler? focusChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrideMetalView"/> class.
    /// </summary>
    public StrideMetalView()
    {
        host = new GameHost(this, inputBridge);
        host.GameStarted += (_, e) => GameStarted?.Invoke(this, e);
        host.GameStopped += (_, e) => GameStopped?.Invoke(this, e);
        host.GameFaulted += (_, error) => GameFaulted?.Invoke(this, error);

        Opaque = true;
        MultipleTouchEnabled = true;
        UserInteractionEnabled = true;
        isFocused = true;

        metalLayer = (CAMetalLayer)Layer;
        metalLayer.ContentsScale = UIScreen.MainScreen.Scale;
        metalLayer.FramebufferOnly = true;
        layerHandle = (IntPtr)metalLayer.Handle;
    }

    /// <summary>
    /// Occurs on the main thread when the game thread starts.
    /// </summary>
    public event EventHandler? GameStarted;

    /// <summary>
    /// Occurs on the main thread when the game has stopped.
    /// </summary>
    public event EventHandler? GameStopped;

    /// <summary>
    /// Occurs on the main thread when the game ended with an exception, before <see cref="GameStopped"/>.
    /// </summary>
    public event EventHandler<Exception>? GameFaulted;

    /// <summary>
    /// Gets a value indicating whether the game thread is running.
    /// </summary>
    public bool IsRunning => host.IsRunning;

    /// <summary>
    /// Gets the game the view hosts, or <see langword="null"/>.
    /// </summary>
    public Game? CurrentGame => host.CurrentGame;

    /// <summary>
    /// Gets the exception that stopped the last game, or <see langword="null"/>.
    /// </summary>
    public Exception? LastError => host.LastError;

    /// <summary>
    /// Gets or sets a value indicating whether the next game started in the view initializes the asset database.
    /// </summary>
    public bool InitializeDatabase
    {
        get => host.InitializeDatabase;
        set => host.InitializeDatabase = value;
    }

    /// <inheritdoc/>
    public override bool Hidden
    {
        get => base.Hidden;
        set
        {
            base.Hidden = value;
            UpdateVisibility();
            host.TryStartPending();
        }
    }

    /// <inheritdoc/>
    public override nfloat Alpha
    {
        get => base.Alpha;
        set
        {
            base.Alpha = value;
            UpdateVisibility();
            host.TryStartPending();
        }
    }

    int INativeSurfaceProvider.Width => SurfaceWidth;

    int INativeSurfaceProvider.Height => SurfaceHeight;

    IntPtr INativeSurfaceProvider.NativeSurface => layerHandle;

    bool INativeSurfaceProvider.IsVisible => isVisible;

    bool INativeSurfaceProvider.IsFocused => isFocused;

    event EventHandler INativeSurfaceProvider.SizeChanged
    {
        add => sizeChanged += value;
        remove => sizeChanged -= value;
    }

    event EventHandler INativeSurfaceProvider.FocusChanged
    {
        add => focusChanged += value;
        remove => focusChanged -= value;
    }

    bool IGameHostView.CanStartGame => isVisible;

    int IGameHostView.PixelWidth => SurfaceWidth;

    int IGameHostView.PixelHeight => SurfaceHeight;

    string IGameHostView.GameThreadName => "Stride MAUI iOS game";

    private int SurfaceWidth => Volatile.Read(ref surfaceWidth);

    private int SurfaceHeight => Volatile.Read(ref surfaceHeight);

    /// <summary>
    /// Gets the class of the layer that backs the view: a <see cref="CAMetalLayer"/>.
    /// </summary>
    [Export("layerClass")]
    public static Class LayerClass() => new Class(typeof(CAMetalLayer));

    /// <summary>
    /// Starts the game once the view is visible, in a window, and has a size.
    /// </summary>
    /// <param name="game">The game to run. The view owns it from now on, and disposes it when it stops.</param>
    public void Start(Game game) => host.Start(game);

    /// <summary>
    /// Stops the game. A running game stops at its next update, and <see cref="GameStopped"/> occurs once it has.
    /// </summary>
    public void Stop() => host.Stop();

    /// <inheritdoc/>
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();

        var scale = (double)ContentScaleFactor;
        var width = (int)Math.Round((double)Bounds.Width * scale);
        var height = (int)Math.Round((double)Bounds.Height * scale);
        if (width > 0 && height > 0)
        {
            metalLayer.ContentsScale = ContentScaleFactor;
            metalLayer.DrawableSize = new CGSize(width, height);
            UpdateSurfaceSize(width, height);
        }

        UpdateVisibility();
        host.TryStartPending();
    }

    /// <inheritdoc/>
    public override void WillMoveToWindow(UIWindow? window)
    {
        base.WillMoveToWindow(window);
        if (window == null)
        {
            touchIds.Clear();
            inputBridge.CancelAll();
            isVisible = false;
        }
    }

    /// <inheritdoc/>
    public override void MovedToWindow()
    {
        base.MovedToWindow();
        if (Window != null)
            ObserveAppState();
        else
            StopObservingAppState();

        UpdateVisibility();
        host.TryStartPending();
    }

    /// <inheritdoc/>
    public override void TouchesBegan(NSSet touches, UIEvent? evt)
    {
        base.TouchesBegan(touches, evt);
        HandleTouches(touches, TouchPhase.Began);
    }

    /// <inheritdoc/>
    public override void TouchesMoved(NSSet touches, UIEvent? evt)
    {
        base.TouchesMoved(touches, evt);
        HandleTouches(touches, TouchPhase.Moved);
    }

    /// <inheritdoc/>
    public override void TouchesEnded(NSSet touches, UIEvent? evt)
    {
        base.TouchesEnded(touches, evt);
        HandleTouches(touches, TouchPhase.Ended);
    }

    /// <inheritdoc/>
    public override void TouchesCancelled(NSSet touches, UIEvent? evt)
    {
        base.TouchesCancelled(touches, evt);
        touchIds.Clear();
        inputBridge.CancelAll();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        // A finalized view has no game: the game thread would keep it alive
        if (!disposing)
        {
            base.Dispose(false);
            return;
        }

        if (host.IsDisposed)
            return;

        StopObservingAppState();
        touchIds.Clear();
        host.Dispose(() => base.Dispose(true));
    }

    GameContext IGameHostView.CreateGameContext(int width, int height) => new GameContextNativeSurface(this, width, height);

    void IGameHostView.PostToUIThread(Action action) => MainThread.BeginInvokeOnMainThread(action);

    private void HandleTouches(NSSet touches, TouchPhase phase)
    {
        var width = (double)Bounds.Width;
        var height = (double)Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        foreach (var obj in touches)
        {
            if (obj is not UITouch touch)
                continue;

            var location = touch.LocationInView(this);
            var position = new Vector2((float)((double)location.X / width), (float)((double)location.Y / height));
            var handle = (IntPtr)touch.Handle;

            switch (phase)
            {
                case TouchPhase.Began:
                    if (!touchIds.TryGetValue(handle, out var newPointerId))
                    {
                        newPointerId = nextTouchId++;
                        touchIds[handle] = newPointerId;
                    }
                    inputBridge.Down(newPointerId, position);
                    break;
                case TouchPhase.Moved:
                    if (touchIds.TryGetValue(handle, out var movedPointerId))
                        inputBridge.Move(movedPointerId, position);
                    break;
                case TouchPhase.Ended:
                    if (touchIds.Remove(handle, out var endedPointerId))
                        inputBridge.Up(endedPointerId, position);
                    break;
            }
        }
    }

    private void UpdateSurfaceSize(int width, int height)
    {
        var changed = width != SurfaceWidth || height != SurfaceHeight;
        Volatile.Write(ref surfaceWidth, width);
        Volatile.Write(ref surfaceHeight, height);
        if (changed)
            sizeChanged?.Invoke(this, EventArgs.Empty);
    }

    // iOS ends an app that submits GPU work in the background: the game doesn't draw while the app is inactive.
    // Observed only while the view is in a window, so the notification center doesn't keep it alive.
    private void ObserveAppState()
    {
        if (willResignActiveObserver != null)
            return;

        isAppActive = UIApplication.SharedApplication.ApplicationState == UIApplicationState.Active;
        willResignActiveObserver = UIApplication.Notifications.ObserveWillResignActive((_, _) => SetAppActive(false));
        didBecomeActiveObserver = UIApplication.Notifications.ObserveDidBecomeActive((_, _) => SetAppActive(true));
    }

    private void StopObservingAppState()
    {
        willResignActiveObserver?.Dispose();
        willResignActiveObserver = null;
        didBecomeActiveObserver?.Dispose();
        didBecomeActiveObserver = null;
    }

    private void SetAppActive(bool active)
    {
        isAppActive = active;
        UpdateVisibility();
        host.TryStartPending();
    }

    private void UpdateVisibility()
    {
        isVisible = isAppActive
            && Window != null
            && !Hidden
            && Alpha > 0
            && Bounds.Width > 0
            && Bounds.Height > 0
            && SurfaceWidth > 0
            && SurfaceHeight > 0;
    }

    private enum TouchPhase
    {
        Began,
        Moved,
        Ended,
    }
}
#endif
