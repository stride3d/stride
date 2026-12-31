// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#if STRIDE_UI_SDL
using System;
using Stride.Core;
using Stride.Core.Mathematics;
using Silk.NET.SDL;
using Point = Stride.Core.Mathematics.Point;

namespace Stride.Graphics.SDL
{
    public unsafe class Window : IDisposable
    {
        public static Sdl SDL;

        private Silk.NET.SDL.Window* sdlHandle;

#region Initialization

        private static readonly object initLock = new();

        /// <summary>
        /// Ensures SDL is initialized. Deferred from static constructor to avoid initializing
        /// SDL when running in headless mode (no display available).
        /// </summary>
        internal static void EnsureInitialized()
        {
            if (SDL != null)
                return;

            lock (initLock)
            {
                if (SDL != null)
                    return;

                InitializeSDL();
            }
        }

        private static void InitializeSDL()
        {
            var sdl = Silk.NET.SDL.Sdl.GetApi();

            // jklawreszuk: Workaround for wayland (see #2487 for more details)
            // TODO: Wayland SDL_EGL_MakeCurrent does not cover multi-context scenario (https://github.com/libsdl-org/SDL/issues/9072)
            if (OperatingSystem.IsLinux())
                sdl.SetHint("SDL_VIDEODRIVER", "x11");

            sdl.Init(Sdl.InitEverything);

#if STRIDE_GRAPHICS_API_VULKAN
            // SDL looks for Vulkan only by bare library names, which dyld does not find in the app's
            // runtimes folder nor in /opt/homebrew/lib. Windows created with WindowFlags.Vulkan reuse this library.
            if (OperatingSystem.IsMacOS() && sdl.VulkanLoadLibrary(BundledMoltenVK.LibraryPath) != 0)
                throw new Exception($"Cannot load Vulkan library {BundledMoltenVK.LibraryPath}: {sdl.GetErrorS()}");
#endif

            // Pass first mouse event when user clicked on window
            sdl.SetHint(Sdl.HintMouseFocusClickthrough, "1");

            // Don't leave fullscreen on focus loss
            sdl.SetHint(Sdl.HintVideoMinimizeOnFocusLoss, "0");

            // Publish after full initialization (double-checked lock pattern)
            SDL = sdl;
            SdlDisplayProvider.CaptureDisplays();
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Window"/> class with <paramref name="title"/> as the title of the Window.
        /// </summary>
        /// <param name="title">Title of the window, see Text property.</param>
        public Window(string title) : this(title, IntPtr.Zero) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="Window"/> class with <paramref name="title"/> as the title of the Window.
        /// </summary>
        /// <param name="title">Title of the window, see Text property.</param>
        /// <param name="parent">Parent window handle</param>
        public Window(string title, IntPtr parent)
        {
            EnsureInitialized();

            WindowFlags flags = WindowFlags.AllowHighdpi;
#if STRIDE_GRAPHICS_API_VULKAN
            flags |= WindowFlags.Vulkan;
#endif
#if STRIDE_PLATFORM_ANDROID || STRIDE_PLATFORM_IOS
            flags |= WindowFlags.Borderless | WindowFlags.Fullscreen | WindowFlags.Shown;
#else
            flags |= WindowFlags.Hidden | WindowFlags.Resizable;
#endif

            // If there is a parent hwnd
            if (parent != IntPtr.Zero)
            {
                void* parentPtr = parent.ToPointer();

                sdlHandle = SDL.CreateWindowFrom(parentPtr);
            }
            else // no parent window
            {
                // Create the SDL window and then extract the native handle.
                sdlHandle = SDL.CreateWindow(title, Sdl.WindowposUndefined, Sdl.WindowposUndefined, 640, 480, (uint)flags);
            }
            

            if (sdlHandle == null)
            {
                throw new Exception("Cannot allocate SDL Window: " + SDL.GetErrorS()); 
            }

            SysWMInfo info = default;
            SDL.GetVersion(&info.Version);
            if (!SDL.GetWindowWMInfo(sdlHandle, &info))
            {
                throw new Exception("Cannot get Window information: " + SDL.GetErrorS());
            }

            if (Core.Platform.Type == Core.PlatformType.Windows)
            {
                Handle = info.Info.Win.Hwnd;
            }
            else if (Core.Platform.Type == Core.PlatformType.Linux)
            {
                Handle = (IntPtr)info.Info.X11.Window;
                Display = (IntPtr)info.Info.X11.Display;
            }
            else if (Core.Platform.Type == Core.PlatformType.Android)
            {
                Handle = (IntPtr)info.Info.Android.Window;
                Surface = (IntPtr)info.Info.Android.Surface;
            }
            else if (Core.Platform.Type == Core.PlatformType.macOS)
            {
                Handle = (IntPtr)info.Info.Cocoa.Window;
            }
#if STRIDE_PLATFORM_IOS
            AttachToScene((IntPtr)info.Info.UIKit.Window);
#endif
            Application.RegisterWindow(this);
            Application.ProcessEvents();
        }

#if STRIDE_PLATFORM_IOS
        // In an app with a scene manifest, UIKit shows only the windows of a scene, and SDL2 creates its UIWindow without one.
        private static void AttachToScene(IntPtr uiWindowHandle)
        {
            if (Foundation.NSBundle.MainBundle.ObjectForInfoDictionary("UIApplicationSceneManifest") is null)
                return;

            var uiWindow = ObjCRuntime.Runtime.GetNSObject<UIKit.UIWindow>(uiWindowHandle);
            if (uiWindow is null || uiWindow.WindowScene is not null)
                return;

            UIKit.UIWindowScene scene = null;
            foreach (var connected in UIKit.UIApplication.SharedApplication.ConnectedScenes)
            {
                if (connected is UIKit.UIWindowScene windowScene
                    && (scene is null || windowScene.ActivationState == UIKit.UISceneActivationState.ForegroundActive))
                    scene = windowScene;
            }
            if (scene is null)
            {
                Core.Diagnostics.GlobalLogger.GetLogger(nameof(Window)).Warning("No UIWindowScene is connected: the SDL window stays hidden in a scene app.");
                return;
            }

            uiWindow.WindowScene = scene;
            uiWindow.MakeKeyAndVisible();

            // The window only turns to an orientation of the game later: give the view its final size now.
            // A window smaller than the screen (iPad multitasking) does not turn.
            var size = uiWindow.Bounds.Size;
            var screenSize = scene.Screen.Bounds.Size;
            if (Math.Min(size.Width, size.Height) == Math.Min(screenSize.Width, screenSize.Height)
                && Math.Max(size.Width, size.Height) == Math.Max(screenSize.Width, screenSize.Height))
            {
                var controller = uiWindow.RootViewController;
                var current = size.Width > size.Height
                    ? UIKit.UIInterfaceOrientationMask.Landscape
                    : UIKit.UIInterfaceOrientationMask.Portrait | UIKit.UIInterfaceOrientationMask.PortraitUpsideDown;
                if ((controller.GetSupportedInterfaceOrientations() & current) == 0)
                    size = new CoreGraphics.CGSize(size.Height, size.Width);

                controller.View.Frame = new CoreGraphics.CGRect(CoreGraphics.CGPoint.Empty, size);
                controller.View.LayoutIfNeeded();
            }
        }
#endif
#endregion

        /// <summary>
        /// Move window to back.
        /// </summary>
        public virtual void SendToBack()
        {
            //no op
        }

        /// <summary>
        /// Move window to front.
        /// </summary>
        public virtual void BringToFront()
        {
            SDL.RaiseWindow(sdlHandle);
        }

        /// <summary>
        /// Get the mouse position on screen.
        /// </summary>
        public static Point MousePosition
        {
            get { return Application.MousePosition; }
        }

        /// <summary>
        /// Get the coordinate of the mouse in Window coordinates
        /// </summary>
        public Point RelativeCursorPosition
        {
            get
            {
                int x, y;
                SDL.GetMouseState(&x, &y);
                return new Point(x, y);
            }
            set
            {
                SDL.WarpMouseInWindow(sdlHandle, value.X, value.Y);
            }
        }

        /// <summary>
        /// Make the window topmost
        /// </summary>
        public bool TopMost
        {
            get { return SDL.GetHintS(Sdl.HintAllowTopmost) == "1"; }
            set
            {
                // FIXME: This is not yet implemented on SDL. We are using SDL_SetWindowPosition in
                // FIXME: the hope that it will apply the new hint.
                Point loc = Location;
                SDL.SetHint(Sdl.HintAllowTopmost, (value ? "1" : "0"));
                SDL.SetWindowPosition(sdlHandle, loc.X, loc.Y);
            }
        }

        /// <summary>
        /// Minimize the window when focus is lost in fullscreen, default is false.
        /// </summary>
        public bool MinimizeOnFocusLoss
        {
            get { return SDL.GetHintS(Sdl.HintVideoMinimizeOnFocusLoss) == "1"; }
            set { SDL.SetHint(Sdl.HintVideoMinimizeOnFocusLoss, (value ? "1" : "0")); }
        }

        /// <summary>
        /// Show window. The first time a window is shown we execute any actions from 'HandleCreated' />.
        /// </summary>
        public void Show()
        {
            SDL.ShowWindow(sdlHandle);
        }

        /// <summary>
        /// Gets or sets a value indicating whether fullscreen mode should be a borderless window matching the desktop size.
        /// Decides whether to set the SDL_WINDOW_FULLSCREEN_DESKTOP (fake fullscreen) or SDL_WINDOW_FULLSCREEN (real fullscreen) flag.
        /// </summary>
        public bool FullscreenIsBorderlessWindow { get; set; } = false;

        /// <summary>
        /// Are we showing the window in full screen mode?
        /// </summary>
        public bool IsFullScreen
        {
            get
            {
                var flags = SDL.GetWindowFlags(sdlHandle);
                return CheckFullscreenFlag(flags);
            }
            set
            {
                var fsFlag = GetFullscreenFlag();
                SDL.SetWindowFullscreen(sdlHandle, (uint)(value ? fsFlag : 0));
            }
        }

        private WindowFlags GetFullscreenFlag()
        {
            return FullscreenIsBorderlessWindow ? WindowFlags.FullscreenDesktop : WindowFlags.Fullscreen;
        }

        private static bool CheckFullscreenFlag(uint flags)
        {
            return ((flags & (uint)WindowFlags.Fullscreen) != 0) || ((flags & (uint)WindowFlags.FullscreenDesktop) != 0);
        }

        /// <summary>
        /// Is current window visible?
        /// </summary>
        public bool Visible
        {
            get
            {
                return (SDL.GetWindowFlags(sdlHandle) & (uint)WindowFlags.Shown) != 0;
            }
            set
            {
                if (value)
                {
                    SDL.ShowWindow(sdlHandle);
                }
                else
                {
                    SDL.HideWindow(sdlHandle);
                }
            }
        }

        /// <summary>
        /// State of the window which can be either of Normal, Maximized or Minimized.
        /// </summary>
        public FormWindowState WindowState
        {
            get
            {
                uint flags = SDL.GetWindowFlags(sdlHandle);
                if (CheckFullscreenFlag(flags))
                {
                    return FormWindowState.Fullscreen;
                }
                if ((flags & (uint)WindowFlags.Maximized) != 0)
                {
                    return FormWindowState.Maximized;
                }
                else if ((flags & (uint)WindowFlags.Minimized) != 0)
                {
                    return FormWindowState.Minimized;
                }
                else
                {
                    return FormWindowState.Normal;
                }
            }
            set
            {
                switch (value)
                {
                    case FormWindowState.Fullscreen:
                        SDL.SetWindowFullscreen(sdlHandle, (uint)GetFullscreenFlag());
                        break;
                    case FormWindowState.Maximized:
                        SDL.MaximizeWindow(sdlHandle);
                        break;
                    case FormWindowState.Minimized:
                        SDL.MinimizeWindow(sdlHandle);
                        break;
                    case FormWindowState.Normal:
                        SDL.RestoreWindow(sdlHandle);
                        break;
                }
            }
        }

        /// <summary>
        /// Is current window focused?
        /// </summary>
        public bool Focused
        {
            get
            {
                return (SDL.GetWindowFlags(sdlHandle) & (uint)WindowFlags.InputFocus) != 0;
            }
        }

        /// <summary>
        /// Does current window offer a maximize button?
        /// </summary>
        /// <remarks>Setter is not implemented on SDL, since we do have callers, for the time being, the code does nothing instead of throwing an exception.</remarks>
        public bool MaximizeBox
        {
            get { return FormBorderStyle == FormBorderStyle.Sizable; }
            set
            {
                // FIXME: How to implement this since this is being called.
            }
        }

        /// <summary>
        /// Size of window.
        /// </summary>
        public Size2 Size
        {
            get
            {
                int w, h;
                SDL.GetWindowSize(sdlHandle, &w, &h);
                return new Size2(w, h);
            }
            set { SDL.SetWindowSize(sdlHandle, value.Width, value.Height); }
        }
        
        /// <summary>
        /// The opacity of the window.
        /// </summary>
        /// <remarks>The value should be between 0.0f and 1.0f. It will automatically be clamped to this range.</remarks>
        public float Opacity
        {
            get
            {
                var opacity = 1.0f;
                SDL.GetWindowOpacity(sdlHandle,ref opacity);
                return opacity;
            }
            set
            {
                if (value is < 0.0f or > 1.0f)
                {
                    value = Math.Clamp(value, 0.0f, 1.0f);
                }
                SDL.SetWindowOpacity(sdlHandle,value);
            }
        }

        /// <summary>
        /// Size of the client area of a window, in window coordinates (points; equals pixels on Windows).
        /// </summary>
        public unsafe Size2 ClientSize
        {
            get
            {
                int w, h;
                SDL.GetWindowSize(sdlHandle, &w, &h);
                return new Size2(w, h);
            }
            set
            {
                // From SDL documentation: Use this function to set the size of a window's client area.
                SDL.SetWindowSize(sdlHandle, value.Width, value.Height);
            }
        }

        /// <summary>
        /// Size of the drawable surface, in pixels. Can be larger than <see cref="ClientSize"/> on high-DPI displays.
        /// </summary>
        public unsafe Size2 DrawableSize
        {
            get
            {
#if STRIDE_GRAPHICS_API_VULKAN
                int w, h;
                SDL.GLGetDrawableSize(sdlHandle, &w, &h);
                return new Size2(w, h);
#else
                var surface = SDL.GetWindowSurface(sdlHandle);
                return new Size2(surface->W, surface->H);
#endif
            }
        }

        /// <summary>
        /// Client area expressed as a rectangle: position on screen and size, in window coordinates
        /// (points; equals pixels on Windows).
        /// </summary>
        public unsafe Rectangle ClientRectangle
        {
            get
            {
                int w, h, x, y;
                SDL.GetWindowSize(sdlHandle, &w, &h);
                SDL.GetWindowPosition(sdlHandle, &x, &y);
                return new Rectangle(x, y, w, h);
            }
            set
            {
                // From SDL documentation: Use this function to set the size of a window's client area.
                SDL.SetWindowSize(sdlHandle, value.Width, value.Height);
                SDL.SetWindowPosition(sdlHandle, value.X, value.Y);
            }
        }

        /// <summary>
        /// Coordinates of the top-left corner of the window in screen coordinate.
        /// </summary>
        public Point Location
        {
            get
            {
                int x, y;
                SDL.GetWindowPosition(sdlHandle, &x, &y);
                return new Point(x, y);
            }
            set
            {
                SDL.SetWindowPosition(sdlHandle, value.X, value.Y);
            }
        }

        /// <summary>
        /// Text of the title of the Window.
        /// </summary>
        public string Text
        {
            get { return SDL.GetWindowTitleS(sdlHandle); }
            set { SDL.SetWindowTitle(sdlHandle, value); }
        }

        /// <summary>
        /// Style of border. Currently can only be Sizable or FixedSingle.
        /// </summary>
        public FormBorderStyle FormBorderStyle
        {
            get
            {
                uint flags = SDL.GetWindowFlags(sdlHandle);
                var isResizeable = (flags & (uint)WindowFlags.Resizable) != 0;
                var isBorderless = (flags & (uint)WindowFlags.Borderless) != 0;
                if (isBorderless)
                {
                    return FormBorderStyle.None;
                }
                else
                {
                    return isResizeable ? FormBorderStyle.Sizable : FormBorderStyle.FixedSingle;
                }
            }
            set
            {
                SDL.SetWindowBordered(sdlHandle, value == FormBorderStyle.None ? SdlBool.False : SdlBool.True);
                SDL.SetWindowResizable(sdlHandle, value == FormBorderStyle.Sizable ? SdlBool.True : SdlBool.False);
            }
        }

        public void SetRelativeMouseMode(bool enabled)
        {
            SDL.SetRelativeMouseMode(enabled ? SdlBool.True : SdlBool.False);
        }

        // Events that one can hook up.
        public delegate void MouseButtonDelegate(MouseButtonEvent e);
        public delegate void MouseMoveDelegate(MouseMotionEvent e);
        public delegate void MouseWheelDelegate(MouseWheelEvent e);
        public delegate void TextEditingDelegate(TextEditingEvent e);
        public delegate void TextInputDelegate(TextInputEvent e);
        public delegate void WindowEventDelegate(WindowEvent e);
        public delegate void KeyDelegate(KeyboardEvent e);
        public delegate void JoystickDeviceChangedDelegate(int which);
        public delegate void TouchFingerDelegate(TouchFingerEvent e);
        public delegate void NotificationDelegate();
        public delegate void DropEventDelegate(string content);

        public event MouseButtonDelegate PointerButtonPressActions;
        public event MouseButtonDelegate PointerButtonReleaseActions;
        public event MouseWheelDelegate MouseWheelActions;
        public event MouseMoveDelegate MouseMoveActions;
        public event KeyDelegate KeyDownActions;
        public event KeyDelegate KeyUpActions;
        public event TextEditingDelegate TextEditingActions;
        public event TextInputDelegate TextInputActions;
        public event NotificationDelegate CloseActions;
        public event JoystickDeviceChangedDelegate JoystickDeviceAdded;
        public event JoystickDeviceChangedDelegate JoystickDeviceRemoved;
        public event TouchFingerDelegate FingerMoveActions;
        public event TouchFingerDelegate FingerPressActions;
        public event TouchFingerDelegate FingerReleaseActions;
        public event WindowEventDelegate SizeChangedActions;
        public event WindowEventDelegate UserResizedActions;
        public event WindowEventDelegate ActivateActions;
        public event WindowEventDelegate DeActivateActions;
        public event WindowEventDelegate MinimizedActions;
        public event WindowEventDelegate MaximizedActions;
        public event WindowEventDelegate RestoredActions;
        public event WindowEventDelegate MouseEnterActions;
        public event WindowEventDelegate MouseLeaveActions;
        public event WindowEventDelegate FocusGainedActions;
        public event WindowEventDelegate FocusLostActions;
        public event DropEventDelegate DropFileActions;

        /// <summary>
        /// Process events for the current window
        /// </summary>
        public virtual void ProcessEvent(Event e)
        {
            switch ((EventType)e.Type)
            {
                case EventType.Quit:
                        // When SDL sends a SDL_QUIT message, we have actually clicked on the close button.
                    CloseActions?.Invoke();
                    break;

                case EventType.Mousebuttondown:
                    PointerButtonPressActions?.Invoke(e.Button);
                    break;

                case EventType.Mousebuttonup:
                    PointerButtonReleaseActions?.Invoke(e.Button);
                    break;

                case EventType.Mousemotion:
                    MouseMoveActions?.Invoke(e.Motion);
                    break;

                case EventType.Mousewheel:
                    MouseWheelActions?.Invoke(e.Wheel);
                    break;

                case EventType.Keydown:
                    KeyDownActions?.Invoke(e.Key);
                    break;

                case EventType.Keyup:
                    KeyUpActions?.Invoke(e.Key);
                    break;

                case EventType.Textediting:
                    TextEditingActions?.Invoke(e.Edit);
                    break;

                case EventType.Textinput:
                    TextInputActions?.Invoke(e.Text);
                    break;

                case EventType.Joydeviceadded:
                    JoystickDeviceAdded?.Invoke(e.Jdevice.Which);
                    break;

                case EventType.Joydeviceremoved:
                    JoystickDeviceRemoved?.Invoke(e.Jdevice.Which);
                    break;

                case EventType.Fingermotion:
                    FingerMoveActions?.Invoke(e.Tfinger);
                    break;

                case EventType.Fingerdown:
                    FingerPressActions?.Invoke(e.Tfinger);
                    break;

                case EventType.Fingerup:
                    FingerReleaseActions?.Invoke(e.Tfinger);
                    break;
                
                case EventType.Dropfile:
                    DropFileActions?.Invoke(Silk.NET.Core.Native.SilkMarshal.PtrToString((IntPtr)e.Drop.File, Silk.NET.Core.Native.NativeStringEncoding.UTF8));
                    break;

                case EventType.Windowevent:
                {
                    switch ((WindowEventID)e.Window.Event)
                    {
                        case WindowEventID.SizeChanged:
                            SizeChangedActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Resized:
                            UserResizedActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Close:
                            CloseActions?.Invoke();
                            break;

                        case WindowEventID.Shown:
                            ActivateActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Hidden:
                            DeActivateActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Minimized:
                            MinimizedActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Maximized:
                            MaximizedActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Restored:
                            RestoredActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Enter:
                            MouseEnterActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.Leave:
                            MouseLeaveActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.FocusGained:
                            FocusGainedActions?.Invoke(e.Window);
                            break;

                        case WindowEventID.FocusLost:
                            FocusLostActions?.Invoke(e.Window);
                            break;
                    }
                    break;
                }
            }
        }

        /// <summary>
        /// Platform specific handle for Window.
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item>On Windows: the HWND of the window</item>
        /// <item>On Unix: the Window ID (XID). Note that on Unix, the value is 32-bit (See X11/X.h for the typedef of XID).</item>
        /// </list>
        /// </remarks>
        public IntPtr Handle { get; private set; }

        /// <summary>
        /// Display of current Window (valid only for Unix for X11).
        /// </summary>
        public IntPtr Display { get; private set; }

        /// <summary>
        /// Surface of current Window (valid only for Android).
        /// </summary>
        public IntPtr Surface { get; private set; }

        /// <summary>
        /// The SDL window handle.
        /// </summary>
        public IntPtr SdlHandle => (IntPtr)sdlHandle;

        /// <summary>
        /// Is the Window still alive?
        /// </summary>
        public bool Exists
        {
            get { return SdlHandle != IntPtr.Zero; }
        }

#region Disposal
        ~Window()
        {
            Dispose(false);
        }

        /// <summary>
        /// Have we already disposed of the current object?
        /// </summary>
        public bool IsDisposed
        {
            get { return SdlHandle == IntPtr.Zero; }
        }

        /// <summary>
        /// Actions to be called when we dispose of current.
        /// </summary>
        public event EventHandler Disposed;

        /// <summary>
        /// Dispose of current Window.
        /// </summary>
        /// <param name="disposing">If <c>false</c> we are being called from the Finalizer.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (sdlHandle != null)
            {
                if (disposing)
                {
                    // Dispose managed state (managed objects).
                    Disposed?.Invoke(this, EventArgs.Empty);
                    Application.UnregisterWindow(this);
                    SDL.DestroyWindow(sdlHandle);
                }
                else
                {
                    Application.UnregisterFinalizedWindow(this);
                }

                sdlHandle = null;
                Handle = IntPtr.Zero;
            }
        }
  
        // This code added to correctly implement the disposable pattern.
        public void Dispose()
        {
                // Do not change this code. Put cleanup code in Dispose(bool disposing) above.
            Dispose(true);
                // Performance improvement to avoid being called a second time by the GC.
            GC.SuppressFinalize(this);
        }
#endregion
    }
}
#endif
