// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_PLATFORM_ANDROID
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Java.Interop;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Embedding;
using Stride.Engine;
using Stride.Games;
using Stride.Graphics;

namespace Stride.Maui.Platforms.Android;

/// <summary>
/// An Android <see cref="SurfaceView"/> that hosts a Stride <see cref="Game"/>.
/// </summary>
/// <remarks>
/// The game runs on a thread of its own. Call the members on the UI thread.
/// </remarks>
public sealed class StrideSurfaceView : SurfaceView, ISurfaceHolderCallback, INativeSurfaceProvider, IGameHostView
{
    [DllImport("android")]
    private static extern IntPtr ANativeWindow_fromSurface(IntPtr jniEnv, IntPtr surface);

    [DllImport("android")]
    private static extern void ANativeWindow_release(IntPtr window);

    private readonly object surfaceLock = new();
    private readonly List<IntPtr> windowsToRelease = new();
    private readonly TouchInputBridge inputBridge = new();
    private readonly GameHost host;
    private IntPtr nativeSurface;
    private int surfaceWidth;
    private int surfaceHeight;
    private volatile bool isVisible;
    private volatile bool isFocused;
    private EventHandler? sizeChanged;
    private EventHandler? focusChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrideSurfaceView"/> class.
    /// </summary>
    public StrideSurfaceView()
        : base(CreateContext())
    {
        host = new GameHost(this, inputBridge);
        host.GameStarted += (_, e) => GameStarted?.Invoke(this, e);
        host.GameStopped += OnHostGameStopped;
        host.GameFaulted += (_, error) => GameFaulted?.Invoke(this, error);

        Focusable = true;
        FocusableInTouchMode = true;
        Holder?.AddCallback(this);
    }

    /// <summary>
    /// Occurs on the UI thread when the game thread starts.
    /// </summary>
    public event EventHandler? GameStarted;

    /// <summary>
    /// Occurs on the UI thread when the game has stopped.
    /// </summary>
    public event EventHandler? GameStopped;

    /// <summary>
    /// Occurs on the UI thread when the game ended with an exception, before <see cref="GameStopped"/>.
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

    int INativeSurfaceProvider.Width => SurfaceWidth;

    int INativeSurfaceProvider.Height => SurfaceHeight;

    bool INativeSurfaceProvider.IsVisible => isVisible;

    bool INativeSurfaceProvider.IsFocused => isFocused;

    IntPtr INativeSurfaceProvider.NativeSurface => NativeSurface;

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

    bool IGameHostView.CanStartGame => NativeSurface != IntPtr.Zero && SurfaceWidth > 0 && SurfaceHeight > 0;

    int IGameHostView.PixelWidth => SurfaceWidth;

    int IGameHostView.PixelHeight => SurfaceHeight;

    string IGameHostView.GameThreadName => "Stride MAUI Android game";

    private int SurfaceWidth => Volatile.Read(ref surfaceWidth);

    private int SurfaceHeight => Volatile.Read(ref surfaceHeight);

    private IntPtr NativeSurface
    {
        get
        {
            lock (surfaceLock)
                return nativeSurface;
        }
    }

    /// <summary>
    /// Starts the game once the view has a surface.
    /// </summary>
    /// <param name="game">The game to run. The view owns it from now on, and disposes it when it stops.</param>
    public void Start(Game game) => host.Start(game);

    /// <summary>
    /// Stops the game. A running game stops at its next update, and <see cref="GameStopped"/> occurs once it has.
    /// </summary>
    public void Stop() => host.Stop();

    /// <inheritdoc/>
    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null)
            return false;

        var width = Width;
        var height = Height;
        if (width <= 0 || height <= 0)
            return true;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
            {
                var index = e.ActionIndex;
                inputBridge.Down(e.GetPointerId(index), new Vector2(e.GetX(index) / width, e.GetY(index) / height));
                break;
            }

            case MotionEventActions.Move:
                for (var i = 0; i < e.PointerCount; i++)
                    inputBridge.Move(e.GetPointerId(i), new Vector2(e.GetX(i) / width, e.GetY(i) / height));
                break;

            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            {
                var index = e.ActionIndex;
                inputBridge.Up(e.GetPointerId(index), new Vector2(e.GetX(index) / width, e.GetY(index) / height));
                break;
            }

            case MotionEventActions.Cancel:
                inputBridge.CancelAll();
                break;
        }

        return true;
    }

    /// <inheritdoc/>
    public void SurfaceCreated(ISurfaceHolder holder)
    {
        var surface = holder.Surface;
        if (surface == null)
            return;

        SetNativeSurface(ANativeWindow_fromSurface(JniEnvironment.EnvironmentPointer, surface.Handle));
        UpdateVisibility();
    }

    /// <inheritdoc/>
    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        UpdateSurfaceSize(width, height);
        UpdateVisibility();
        host.TryStartPending();
    }

    /// <inheritdoc/>
    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        SetNativeSurface(IntPtr.Zero);
        UpdateVisibility();
        inputBridge.CancelAll();
    }

    /// <inheritdoc/>
    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        UpdateSurfaceSize(w, h);
    }

    /// <inheritdoc/>
    protected override void OnFocusChanged(bool gainFocus, FocusSearchDirection direction, global::Android.Graphics.Rect? previouslyFocusedRect)
    {
        base.OnFocusChanged(gainFocus, direction, previouslyFocusedRect);
        if (isFocused == gainFocus)
            return;

        isFocused = gainFocus;
        focusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        UpdateVisibility();
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromWindow()
    {
        inputBridge.CancelAll();
        base.OnDetachedFromWindow();
        UpdateVisibility();
    }

    /// <inheritdoc/>
    protected override void OnVisibilityChanged(global::Android.Views.View changedView, ViewStates visibility)
    {
        base.OnVisibilityChanged(changedView, visibility);
        UpdateVisibility();
    }

    /// <inheritdoc/>
    protected override void OnWindowVisibilityChanged(ViewStates visibility)
    {
        base.OnWindowVisibilityChanged(visibility);
        UpdateVisibility();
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

        Holder?.RemoveCallback(this);
        SetNativeSurface(IntPtr.Zero);
        host.Dispose(() =>
        {
            ReleasePendingWindows();
            base.Dispose(true);
        });
    }

    GameContext IGameHostView.CreateGameContext(int width, int height) => new GameContextNativeSurface(this, width, height);

    void IGameHostView.PostToUIThread(Action action) => Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(action);

    private static Context CreateContext()
    {
        var context = (Context?)Microsoft.Maui.ApplicationModel.Platform.CurrentActivity ?? global::Android.App.Application.Context;
        PlatformAndroid.Context ??= context;
        return context;
    }

    private void OnHostGameStopped(object? sender, EventArgs e)
    {
        ReleasePendingWindows();
        GameStopped?.Invoke(this, e);
    }

    private void SetNativeSurface(IntPtr window)
    {
        // Each ANativeWindow_fromSurface takes a reference of its own, also when it returns the same window
        lock (surfaceLock)
        {
            if (nativeSurface != IntPtr.Zero)
                windowsToRelease.Add(nativeSurface);
            nativeSurface = window;
        }

        // Without a game thread, nothing uses the previous window any more
        if (!host.IsRunning)
            ReleasePendingWindows();
    }

    private void UpdateSurfaceSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return;

        var changed = width != SurfaceWidth || height != SurfaceHeight;
        Volatile.Write(ref surfaceWidth, width);
        Volatile.Write(ref surfaceHeight, height);
        if (changed)
        {
            sizeChanged?.Invoke(this, EventArgs.Empty);
            host.TryStartPending();
        }
    }

    private void UpdateVisibility()
    {
        isVisible = Visibility == ViewStates.Visible
            && IsAttachedToWindow
            && WindowVisibility == ViewStates.Visible
            && NativeSurface != IntPtr.Zero;
    }

    // Called only when no game thread uses the windows: the Vulkan surface of a running game can still point to one.
    private void ReleasePendingWindows()
    {
        List<IntPtr> windows;
        lock (surfaceLock)
        {
            windows = new List<IntPtr>(windowsToRelease);
            windowsToRelease.Clear();
        }

        foreach (var window in windows)
            ANativeWindow_release(window);
    }
}
#endif
