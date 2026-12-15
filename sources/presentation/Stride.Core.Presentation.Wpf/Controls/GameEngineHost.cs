// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Stride.Core.Annotations;
using Stride.Core.Mathematics;
using Stride.Core.Presentation.Internal;
using Stride.Core.Presentation.Interop;
using Point = System.Windows.Point;

namespace Stride.Core.Presentation.Controls
{
    /// <summary>
    /// A <see cref="FrameworkElement"/> that can host a game engine window. This control is faster than <see cref="HwndHost"/> but might behave
    /// a bit less nicely on certain cases (such as resize, etc.).
    /// </summary>
    public class GameEngineHost : FrameworkElement, IDisposable, IWin32Window, IKeyboardInputSink
    {
        private readonly List<HwndSource> contextMenuSources = new List<HwndSource>();
        private bool updateRequested;
        private bool detachRequested;
        private HwndSource parentSource;
        private readonly HwndSourceHook parentWindowHook; // HwndSource keeps its hooks with weak references
        private int mouseMoveCount;
        private Point contextMenuPosition;
        private DpiScale dpiScale;
        private Int4 lastBoundingBox;
        private bool attached;
        private bool changingParent;
        private bool? requestedAttachment;
        private IntPtr parentHandle;
        private bool isDisposed;

        static GameEngineHost()
        {
            FocusableProperty.OverrideMetadata(typeof(GameEngineHost), new FrameworkPropertyMetadata(BooleanBoxes.TrueBox));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GameEngineHost"/> class.
        /// </summary>
        /// <param name="childHandle">The hwnd of the child (hosted) window.</param>
        public GameEngineHost(IntPtr childHandle)
        {
            Handle = childHandle;
            parentWindowHook = ParentWindowHook;
            MinWidth = 32;
            MinHeight = 32;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            LayoutUpdated += OnLayoutUpdated;
            IsVisibleChanged += OnIsVisibleChanged;
        }

        public IntPtr Handle { get; }

        IKeyboardInputSite IKeyboardInputSink.KeyboardInputSite { get; set; }

        public void Dispose()
        {
            if (isDisposed)
                return;

            isDisposed = true;
            attached = false;
            UnregisterKeyboardSite();
            lock (contextMenuSources)
            {
                foreach (var source in contextMenuSources)
                    source.RemoveHook(ContextMenuWndProc);
                contextMenuSources.Clear();
            }
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
            LayoutUpdated -= OnLayoutUpdated;
            IsVisibleChanged -= OnIsVisibleChanged;
            parentSource?.RemoveHook(parentWindowHook);
            parentSource = null;
            // TODO: This seems to be blocking when exiting the Game Studio, but doesn't seem to be necessary
            //NativeHelper.SetParent(Handle, IntPtr.Zero);
            NativeHelper.DestroyWindow(Handle);
        }

        /// <inheritdoc />
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            dpiScale = newDpi;
            UpdateWindowPosition();
        }

        private void OnLoaded(object sender, RoutedEventArgs routedEventArgs)
        {
            Attach();
            UpdateWindowPosition();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // Raised after the move when the host moved to another parent (its old parent is unloaded once the host
            // is already visible in the new one): nothing to do, Loaded follows
            if (IsVisible && GetHwndSource() != null)
                return;

            DetachUnlessMoved();
        }

        private void OnLayoutUpdated(object sender, EventArgs e)
        {
            // Remark: this callback is invoked a lot. It is critical to do minimum work if no update is needed.
            UpdateWindowPosition();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var newValue = (bool)e.NewValue;
            if (newValue)
            {
                Attach();
                UpdateWindowPosition();
            }
            else
            {
                DetachUnlessMoved();
            }
        }

        /// <summary>
        /// Hides the game window, unless the host is only moving to another parent: a host that leaves the visual tree
        /// (e.g. its view is replaced by a new one) comes back only after the new parent's layout, and hiding the window
        /// in between shows the WPF background for a few frames, or longer when the UI thread is busy building the new parent.
        /// </summary>
        private void DetachUnlessMoved()
        {
            // Still in the window (e.g. a collapsed panel): really hidden
            if (PresentationSource.FromVisual(this) != null)
            {
                Detach();
                return;
            }

            if (detachRequested)
                return;

            detachRequested = true;
            Dispatcher.InvokeAsync(() =>
            {
                detachRequested = false;
                // Disposed meanwhile (e.g. its editor was closed): the game window is already destroyed
                if (!isDisposed && !IsVisible)
                    Detach();
            }, DispatcherPriority.Input); // After the layout and Loaded passes that would bring the host back
        }

        private void Attach() => SetAttachment(true);
        private void Detach() => SetAttachment(false);

        private void SetAttachment(bool attach)
        {
            requestedAttachment = attach;
            if (changingParent || isDisposed)
                return;

            changingParent = true;
            try
            {
                while (!isDisposed && requestedAttachment is bool desired)
                {
                    requestedAttachment = null;
                    if (desired)
                        AttachCore();
                    else
                        DetachCore();
                }
            }
            finally
            {
                changingParent = false;
            }
        }

        private void AttachCore()
        {
            var hwndSource = GetHwndSource();

            if (attached)
            {
                // Moved without being detached: keep the window, unless the new parent is in another window
                if (hwndSource == null || hwndSource.Handle == parentHandle)
                    return;
                DetachCore();
            }

            if (isDisposed || hwndSource == null)
                return;

            var hwndParent = hwndSource.Handle;
            if (hwndParent == IntPtr.Zero)
                return;

            // Get current DPI
            dpiScale = VisualTreeHelper.GetDpi(this);

            var style = NativeHelper.GetWindowLong(Handle, NativeHelper.GWL_STYLE);
            // Removes Caption bar and the sizing border
            // Must be a child window to be hosted
            style |= NativeHelper.WS_CHILD;

            NativeHelper.SetWindowLong(Handle, NativeHelper.GWL_STYLE, style);
            NativeHelper.ShowWindow(Handle, NativeHelper.SW_HIDE);

            // Update the parent to be the parent of the host
            NativeHelper.SetParent(Handle, hwndParent);
            if (isDisposed) return;
            parentHandle = hwndParent;

            // A closing window destroys its child windows, also when the host is only moving out of it (e.g. a floating
            // panel docked back, while the detach is deferred): take the game window out when the parent is destroyed
            parentSource = hwndSource;
            parentSource.AddHook(parentWindowHook);

            // Register keyboard sink to make shortcuts work
            UnregisterKeyboardSite();
            ((IKeyboardInputSink)this).KeyboardInputSite = ((IKeyboardInputSink)hwndSource).RegisterKeyboardInputSink(this);
            attached = true;
        }

        private void DetachCore()
        {
            if (!attached)
                return;

            // Hide window, clear parent
            NativeHelper.ShowWindow(Handle, NativeHelper.SW_HIDE);

            // A closing window destroys its child windows: keep the game window under the main window while detached.
            var mainWindowHandle = GetMainWindowHandle();
            if (mainWindowHandle != IntPtr.Zero && parentHandle != mainWindowHandle)
            {
                NativeHelper.SetParent(Handle, mainWindowHandle);
                parentHandle = mainWindowHandle;
            }

            parentSource?.RemoveHook(parentWindowHook);
            parentSource = null;

            UnregisterKeyboardSite();

            // Make sure we will actually attach next time Attach() is called
            lastBoundingBox = Int4.Zero;
            attached = false;
        }

        private void UnregisterKeyboardSite()
        {
            var sink = (IKeyboardInputSink)this;
            var site = sink.KeyboardInputSite;
            sink.KeyboardInputSite = null;
            site?.Unregister();
        }

        private IntPtr ParentWindowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // The child windows still exist while their parent handles WM_DESTROY
            if (msg == NativeHelper.WM_DESTROY && hwnd == parentHandle)
                Detach();
            return IntPtr.Zero;
        }

        private static IntPtr GetMainWindowHandle()
        {
            var mainWindow = Application.Current?.MainWindow;
            return mainWindow != null ? new WindowInteropHelper(mainWindow).Handle : IntPtr.Zero;
        }

        private void UpdateWindowPosition()
        {
            if (updateRequested || !attached)
                return;

            updateRequested = true;

            Dispatcher.InvokeAsync(() =>
            {
                updateRequested = false;

                // Out of the visual tree (moving to another parent): leave the window as it is until the host is back
                if (isDisposed || !attached || GetHwndSource() == null)
                    return;

                Visual root = null;
                var shouldShow = true;
                var parent = (Visual)VisualTreeHelper.GetParent(this);
                while (parent != null)
                {
                    root = parent;

                    var parentElement = parent as FrameworkElement;
                    if (parentElement != null)
                    {
                        if (!parentElement.IsLoaded || !parentElement.IsVisible)
                            shouldShow = false;
                    }

                    parent = VisualTreeHelper.GetParent(root) as Visual;
                }

                if (root == null)
                    return;

                // Find proper position for the game
                var positionTransform = TransformToAncestor(root);
                var areaPosition = positionTransform.Transform(new Point(0, 0));
                var boundingBox = new Int4((int)(areaPosition.X*dpiScale.DpiScaleX), (int)(areaPosition.Y*dpiScale.DpiScaleY), (int)(ActualWidth*dpiScale.DpiScaleX), (int)(ActualHeight*dpiScale.DpiScaleY));
                if (boundingBox != lastBoundingBox)
                {
                    lastBoundingBox = boundingBox;
                    // Move the window asynchronously, without activating it, without touching the Z order
                    // TODO: do we want SWP_NOCOPYBITS?
                    const int flags = NativeHelper.SWP_ASYNCWINDOWPOS | NativeHelper.SWP_NOACTIVATE | NativeHelper.SWP_NOZORDER;
                    NativeHelper.SetWindowPos(Handle, NativeHelper.HWND_TOP, boundingBox.X, boundingBox.Y, boundingBox.Z, boundingBox.W, flags);
                }
                
                if (attached)
                {
                    NativeHelper.ShowWindow(Handle, shouldShow ? NativeHelper.SW_SHOWNOACTIVATE : NativeHelper.SW_HIDE);
                }
            }, DispatcherPriority.Input); // This code must be dispatched after the DispatcherPriority.Loaded to properly work since it's checking the IsLoaded flag!
        }

        /// <summary>
        /// Forwards a message that comes from the hosted window to the WPF window. This method can be used for example to forward keyboard events.
        /// </summary>
        /// <param name="hwnd">The hwnd of the hosted window.</param>
        /// <param name="msg">The message identifier.</param>
        /// <param name="wParam">The word parameter of the message.</param>
        /// <param name="lParam">The long parameter of the message.</param>
        public void ForwardMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
        {
            DispatcherOperation task;
            switch (msg)
            {
                case NativeHelper.WM_RBUTTONDOWN:
                    // Workaround for #94 - Missing input in editor when the window is a child of the gamestudio
                    // We're disabling the `WS_CHILD` flag when the user is navigating around the scene (holding right click+wasd)
                    // TODO: Find a proper solution to replace this workaround. Good luck.
                    int style = NativeHelper.GetWindowLong(Handle, NativeHelper.GWL_STYLE);
                    style &= ~NativeHelper.WS_CHILD;
                    NativeHelper.SetWindowLong(Handle, NativeHelper.GWL_STYLE, style);

                    mouseMoveCount = 0;
                    task = Dispatcher.InvokeAsync(() =>
                    {
                        RaiseMouseButtonEvent(Mouse.PreviewMouseDownEvent, MouseButton.Right);
                        RaiseMouseButtonEvent(Mouse.MouseDownEvent, MouseButton.Right);
                    });
                    task.Wait(TimeSpan.FromSeconds(1.0f));
                    break;
                case NativeHelper.WM_RBUTTONUP:
                    // Workaround for #94 - Missing input in editor when the window is a child of the gamestudio
                    // We're re-enabling the `WS_CHILD` flag when the user finished navigating around the scene (released right click)
                    int style2 = NativeHelper.GetWindowLong(Handle, NativeHelper.GWL_STYLE);
                    style2 |= NativeHelper.WS_CHILD;
                    NativeHelper.SetWindowLong(Handle, NativeHelper.GWL_STYLE, style2);

                    task = Dispatcher.InvokeAsync(() =>
                    {
                        RaiseMouseButtonEvent(Mouse.PreviewMouseUpEvent, MouseButton.Right);
                        RaiseMouseButtonEvent(Mouse.MouseUpEvent, MouseButton.Right);
                    });
                    task.Wait(TimeSpan.FromSeconds(1.0f));
                    break;
                case NativeHelper.WM_LBUTTONDOWN:
                    task = Dispatcher.InvokeAsync(() =>
                    {
                        RaiseMouseButtonEvent(Mouse.PreviewMouseDownEvent, MouseButton.Left);
                        RaiseMouseButtonEvent(Mouse.MouseDownEvent, MouseButton.Left);
                    });
                    task.Wait(TimeSpan.FromSeconds(1.0f));
                    break;
                case NativeHelper.WM_LBUTTONUP:
                    task = Dispatcher.InvokeAsync(() =>
                    {
                        RaiseMouseButtonEvent(Mouse.PreviewMouseUpEvent, MouseButton.Left);
                        RaiseMouseButtonEvent(Mouse.MouseUpEvent, MouseButton.Left);
                    });
                    task.Wait(TimeSpan.FromSeconds(1.0f));
                    break;
                case NativeHelper.WM_MOUSEMOVE:
                    ++mouseMoveCount;
                    break;
                case NativeHelper.WM_CONTEXTMENU:
                    // TODO: Tracking drag offset would be better, but might be difficult since we replace the mouse to its initial position each time it is moved.
                    if (mouseMoveCount < 3)
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            DependencyObject dependencyObject = this;
                            while (dependencyObject != null)
                            {
                                var element = dependencyObject as FrameworkElement;
                                if (element?.ContextMenu != null)
                                {
                                    element.Focus();
                                    // Data context will not be properly set if the popup is open this way, so let's set it ourselves
                                    element.ContextMenu.SetCurrentValue(DataContextProperty, element.DataContext);
                                    element.ContextMenu.IsOpen = true;
                                    var source = (HwndSource)PresentationSource.FromVisual(element.ContextMenu);
                                    if (source != null)
                                    {
                                        source.AddHook(ContextMenuWndProc);
                                        contextMenuPosition = Mouse.GetPosition(this);
                                        lock (contextMenuSources)
                                        {
                                            contextMenuSources.Add(source);
                                        }
                                    }
                                    break;
                                }
                                dependencyObject = VisualTreeHelper.GetParent(dependencyObject);
                            }
                        });
                    }
                    break;
                default:
                    var parent = NativeHelper.GetParent(hwnd);
                    NativeHelper.PostMessage(parent, msg, wParam, lParam);
                    break;
            }
        }

        private void RaiseMouseButtonEvent(RoutedEvent routedEvent, MouseButton button)
        {
            RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button)
            {
                RoutedEvent = routedEvent,
                Source = this,
            });
        }

        private IntPtr ContextMenuWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case NativeHelper.WM_LBUTTONDOWN:
                case NativeHelper.WM_RBUTTONDOWN:
                    // We need to change from the context menu coordinates to the HwndHost coordinates and re-encode lParam
                    var position = new Point(-(short)(lParam.ToInt64() & 0xFFFF), -((lParam.ToInt64() & 0xFFFF0000) >> 16));
                    var offset = contextMenuPosition - position;
                    lParam = new IntPtr((short)offset.X + (((short)offset.Y) << 16));
                    var threadId = NativeHelper.GetWindowThreadProcessId(Handle, IntPtr.Zero);
                    NativeHelper.PostThreadMessage(threadId, msg, wParam, lParam);
                    break;
                case NativeHelper.WM_DESTROY:
                    lock (contextMenuSources)
                    {
                        var source = contextMenuSources.FirstOrDefault(x => x.Handle == hwnd);
                        if (source != null)
                        {
                            source.RemoveHook(ContextMenuWndProc);
                            contextMenuSources.Remove(source);
                        }
                    }
                    break;
            }
            return IntPtr.Zero;
        }

        [CanBeNull]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private HwndSource GetHwndSource()
        {
            return (HwndSource)PresentationSource.FromVisual(this);
        }

        IKeyboardInputSite IKeyboardInputSink.RegisterKeyboardInputSink(IKeyboardInputSink sink)
        {
            throw new NotSupportedException();
        }

        bool IKeyboardInputSink.TranslateAccelerator(ref MSG msg, ModifierKeys modifiers)
        {
            return false;
        }

        bool IKeyboardInputSink.TabInto(TraversalRequest request)
        {
            return false;
        }

        bool IKeyboardInputSink.OnMnemonic(ref MSG msg, ModifierKeys modifiers)
        {
            return false;
        }

        bool IKeyboardInputSink.TranslateChar(ref MSG msg, ModifierKeys modifiers)
        {
            return false;
        }

        bool IKeyboardInputSink.HasFocusWithin()
        {
            var focus = NativeHelper.GetFocus();
            return Handle != IntPtr.Zero && (focus == Handle || NativeHelper.IsChild(Handle, focus));
        }
    }
}
