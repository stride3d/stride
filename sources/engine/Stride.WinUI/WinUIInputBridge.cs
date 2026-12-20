// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Stride.Core.Mathematics;
using Stride.Embedding;
using Stride.Input;
using Windows.System;
using MouseButton = Stride.Input.MouseButton;
using StrideKeys = Stride.Input.Keys;

namespace Stride.WinUI;

/// <summary>
/// Gives the pointer and keyboard events of a <see cref="StrideView"/> to its game through a simulated mouse and keyboard.
/// </summary>
internal sealed class WinUIInputBridge : IGameHostInput
{
    private static readonly IReadOnlyDictionary<VirtualKey, StrideKeys> KeyMap = CreateKeyMap();

    private readonly StrideView view;
    private readonly SwapChainPanel panel;
    private readonly ConcurrentQueue<PendingInput> pending = new();
    private readonly HashSet<MouseButton> downButtons = [];
    private readonly HashSet<StrideKeys> downKeys = [];
    private readonly HashSet<MouseButton> pressedThisUpdate = [];
#pragma warning disable CA2213 // Owned by InputManager.Sources, which disposes it with the input manager.
    private InputSourceSimulated source;
#pragma warning restore CA2213
    private MouseSimulated mouse;
    private KeyboardSimulated keyboard;
    private Vector2? lastPosition;
    private PendingInput held;
    private volatile bool isAttached;
    private bool disposed;

    public WinUIInputBridge(StrideView view, SwapChainPanel panel)
    {
        this.view = view;
        this.panel = panel;

        view.PointerMoved += OnPointerMoved;
        view.PointerPressed += OnPointerPressed;
        view.PointerReleased += OnPointerReleased;
        view.PointerCanceled += OnPointerCanceled;
        view.PointerCaptureLost += OnPointerCaptureLost;
        view.PointerWheelChanged += OnPointerWheelChanged;
        view.KeyDown += OnKeyDown;
        view.KeyUp += OnKeyUp;
        view.LostFocus += OnLostFocus;
    }

    /// <inheritdoc/>
    public void Update(InputManager input)
    {
        if (source == null)
        {
            source = new InputSourceSimulated();
            input.Sources.Add(source);
            mouse = source.AddMouse();
            keyboard = source.AddKeyboard();
            isAttached = true;
        }

        Apply();
    }

    /// <inheritdoc/>
    public void Detach()
    {
        // The input manager disposed the source with the game: don't remove it from this thread.
        isAttached = false;
        pending.Clear();
        downButtons.Clear();
        downKeys.Clear();
        pressedThisUpdate.Clear();
        held = null;
        lastPosition = null;
        source = null;
        mouse = null;
        keyboard = null;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        view.PointerMoved -= OnPointerMoved;
        view.PointerPressed -= OnPointerPressed;
        view.PointerReleased -= OnPointerReleased;
        view.PointerCanceled -= OnPointerCanceled;
        view.PointerCaptureLost -= OnPointerCaptureLost;
        view.PointerWheelChanged -= OnPointerWheelChanged;
        view.KeyDown -= OnKeyDown;
        view.KeyUp -= OnKeyUp;
        view.LostFocus -= OnLostFocus;
    }

    private void Apply()
    {
        pressedThisUpdate.Clear();
        while (TakeNext() is { } next)
        {
            if (next.Released is { } released && pressedThisUpdate.Contains(released))
            {
                held = next;
                break;
            }

            next.Apply(mouse, keyboard);

            if (next.Pressed is { } pressed)
                pressedThisUpdate.Add(pressed);
        }
    }

    // No game reads the queue before the first Update or after Detach.
    private void Enqueue(PendingInput input)
    {
        if (isAttached)
            pending.Enqueue(input);
    }

    private PendingInput TakeNext()
    {
        if (held is { } next)
        {
            held = null;
            return next;
        }

        return pending.TryDequeue(out var queued) ? queued : null;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        QueuePosition(e);
        e.Handled = true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        view.Focus(FocusState.Pointer);
        view.CapturePointer(e.Pointer);
        QueuePosition(e);

        var point = e.GetCurrentPoint(panel);
        var button = ToMouseButton(point.Properties.PointerUpdateKind);
        if (downButtons.Add(button))
        {
            Enqueue(new PendingInput((m, _) => m.SimulateMouseDown(button))
            {
                Pressed = button,
            });
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        QueuePosition(e);

        var point = e.GetCurrentPoint(panel);
        var button = ToMouseButton(point.Properties.PointerUpdateKind);
        if (downButtons.Remove(button))
            Enqueue(Release(button));
        if (downButtons.Count == 0)
            view.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        ReleaseButtons();
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        ReleaseButtons();
        e.Handled = true;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(panel).Properties.MouseWheelDelta / 120f;
        Enqueue(new PendingInput((m, _) => m.SimulateMouseWheel(delta)));
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // An unhandled Tab lets XAML move the focus to the next control.
        if (!KeyMap.TryGetValue(e.Key, out var key) || (key == StrideKeys.Tab && !view.AcceptsTab))
            return;

        // Enqueue every KeyDown, including OS key repeats, so Stride sees the same repeat counts as with WinForms and SDL.
        downKeys.Add(key);
        Enqueue(new PendingInput((_, k) => k.SimulateDown(key)));
        e.Handled = true;
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!KeyMap.TryGetValue(e.Key, out var key))
            return;

        if (downKeys.Remove(key))
            Enqueue(new PendingInput((_, k) => k.SimulateUp(key)));

        e.Handled = true;
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        foreach (var key in downKeys)
            Enqueue(new PendingInput((_, k) => k.SimulateUp(key)));
        downKeys.Clear();
        ReleaseButtons();
    }

    private void ReleaseButtons()
    {
        foreach (var button in downButtons)
            Enqueue(Release(button));
        downButtons.Clear();
    }

    private static PendingInput Release(MouseButton button) => new((m, _) => m.SimulateMouseUp(button))
    {
        Released = button,
    };

    private void QueuePosition(PointerRoutedEventArgs e)
    {
        var width = panel.ActualWidth;
        var height = panel.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var point = e.GetCurrentPoint(panel).Position;
        var position = new Vector2((float)(point.X / width), (float)(point.Y / height));
        Enqueue(new PendingInput((m, _) => MoveTo(m, position)));
    }

    private void MoveTo(MouseSimulated simulatedMouse, Vector2 position)
    {
        if (simulatedMouse.IsPositionLocked && lastPosition is { } last)
            simulatedMouse.SetPosition(simulatedMouse.Position + (position - last));
        else
            simulatedMouse.SetPosition(position);

        lastPosition = position;
    }

    private static MouseButton ToMouseButton(PointerUpdateKind kind)
    {
        return kind switch
        {
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => MouseButton.Right,
            PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => MouseButton.Middle,
            PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => MouseButton.Extended1,
            PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => MouseButton.Extended2,
            _ => MouseButton.Left,
        };
    }

    private static IReadOnlyDictionary<VirtualKey, StrideKeys> CreateKeyMap()
    {
        var map = new Dictionary<VirtualKey, StrideKeys>();
        for (var i = 0; i < 26; i++)
            map[(VirtualKey)((int)VirtualKey.A + i)] = (StrideKeys)((int)StrideKeys.A + i);
        for (var i = 0; i < 10; i++)
        {
            map[(VirtualKey)((int)VirtualKey.Number0 + i)] = (StrideKeys)((int)StrideKeys.D0 + i);
            map[(VirtualKey)((int)VirtualKey.NumberPad0 + i)] = (StrideKeys)((int)StrideKeys.NumPad0 + i);
        }
        for (var i = 0; i < 24; i++)
            map[(VirtualKey)((int)VirtualKey.F1 + i)] = (StrideKeys)((int)StrideKeys.F1 + i);

        map[VirtualKey.Back] = StrideKeys.Back;
        map[VirtualKey.Tab] = StrideKeys.Tab;
        map[VirtualKey.Enter] = StrideKeys.Enter;
        map[VirtualKey.Escape] = StrideKeys.Escape;
        map[VirtualKey.Space] = StrideKeys.Space;
        map[VirtualKey.Left] = StrideKeys.Left;
        map[VirtualKey.Up] = StrideKeys.Up;
        map[VirtualKey.Right] = StrideKeys.Right;
        map[VirtualKey.Down] = StrideKeys.Down;
        map[VirtualKey.Shift] = StrideKeys.LeftShift;
        map[VirtualKey.LeftShift] = StrideKeys.LeftShift;
        map[VirtualKey.RightShift] = StrideKeys.RightShift;
        map[VirtualKey.Control] = StrideKeys.LeftCtrl;
        map[VirtualKey.LeftControl] = StrideKeys.LeftCtrl;
        map[VirtualKey.RightControl] = StrideKeys.RightCtrl;
        map[VirtualKey.Menu] = StrideKeys.LeftAlt;
        map[VirtualKey.LeftMenu] = StrideKeys.LeftAlt;
        map[VirtualKey.RightMenu] = StrideKeys.RightAlt;
        map[VirtualKey.LeftWindows] = StrideKeys.LeftWin;
        map[VirtualKey.RightWindows] = StrideKeys.RightWin;
        map[VirtualKey.Application] = StrideKeys.Apps;
        map[VirtualKey.CapitalLock] = StrideKeys.CapsLock;
        map[VirtualKey.NumberKeyLock] = StrideKeys.NumLock;
        map[VirtualKey.Scroll] = StrideKeys.Scroll;
        map[VirtualKey.Pause] = StrideKeys.Pause;
        map[VirtualKey.Print] = StrideKeys.Print;
        map[VirtualKey.Snapshot] = StrideKeys.PrintScreen;
        map[VirtualKey.PageUp] = StrideKeys.PageUp;
        map[VirtualKey.PageDown] = StrideKeys.PageDown;
        map[VirtualKey.Home] = StrideKeys.Home;
        map[VirtualKey.End] = StrideKeys.End;
        map[VirtualKey.Insert] = StrideKeys.Insert;
        map[VirtualKey.Delete] = StrideKeys.Delete;
        map[VirtualKey.Multiply] = StrideKeys.Multiply;
        map[VirtualKey.Add] = StrideKeys.Add;
        map[VirtualKey.Separator] = StrideKeys.Separator;
        map[VirtualKey.Subtract] = StrideKeys.Subtract;
        map[VirtualKey.Decimal] = StrideKeys.Decimal;
        map[VirtualKey.Divide] = StrideKeys.Divide;
        map[(VirtualKey)0xAD] = StrideKeys.VolumeMute;
        map[(VirtualKey)0xAE] = StrideKeys.VolumeDown;
        map[(VirtualKey)0xAF] = StrideKeys.VolumeUp;
        return map;
    }

    private sealed record PendingInput(Action<MouseSimulated, KeyboardSimulated> Apply)
    {
        public MouseButton? Pressed { get; init; }

        public MouseButton? Released { get; init; }
    }
}
