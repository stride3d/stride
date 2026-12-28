// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
//
// Copyright (c) 2010-2013 SharpDX - Alexandre Mutel
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.
#pragma warning disable SA1402 // File may only contain a single type

using System;
using System.Collections.Generic;
using System.Threading;
using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Graphics;

namespace Stride.Games
{
    internal abstract class GamePlatform : ReferenceBase, IGraphicsDeviceFactory, IGamePlatform
    {
        private static readonly Logger Log = GlobalLogger.GetLogger(nameof(GamePlatform));

        // FindBestDevices runs again on each device change: warn once per adapter
        private static readonly HashSet<long> skippedAdaptersWarned = [];

        private bool hasExitRan = false;

        protected readonly GameBase game;

        protected readonly IServiceRegistry Services;

        protected GameWindow gameWindow;

        // Shared mobile (Android/iOS) app-lifecycle marshalling. The OS delivers lifecycle
        // callbacks on the UI/main thread, but window activation, the Suspend event and the
        // pre-suspend GPU drain must run on the game thread. Platform layers call the Notify*
        // methods; the work is applied from OnRunCallback via ProcessPendingAppLifecycle.
        private readonly object lifecycleLock = new object();
        private readonly AutoResetEvent suspendDrained = new AutoResetEvent(false);
        private volatile bool lifecyclePending;
        private bool pendingActivate, pendingDeactivate, pendingForeground, pendingBackground;
        // The thread that runs the game loop: NotifyAppBackground can't wait on it from that thread.
        private int gameThreadId;

        public string FullName { get; protected set; } = string.Empty;

        protected GamePlatform(GameBase game)
        {
            this.game = game;
            Services = game.Services;
        }

        public static GamePlatform Create(GameBase game)
        {
#if STRIDE_PLATFORM_ANDROID
            return new GamePlatformAndroid(game);
#elif STRIDE_PLATFORM_IOS
            return new GamePlatformiOS(game);
#else
            // Here we cover all Desktop variants: OpenTK, SDL, Winforms,...
            return new GamePlatformDesktop(game);
#endif
        }

        public abstract string DefaultAppDirectory { get; }

        public object WindowContext { get; set; }

        public event EventHandler<EventArgs> Activated;

        public event EventHandler<EventArgs> Deactivated;

        public event EventHandler<EventArgs> Exiting;

        public event EventHandler<EventArgs> Idle;

        public event EventHandler<EventArgs> Resume;

        public event EventHandler<EventArgs> Suspend;

        public event EventHandler<EventArgs> WindowCreated;

        public GameWindow MainWindow
        {
            get
            {
                return gameWindow;
            }
        }

        internal abstract GameWindow GetSupportedGameWindow(AppContextType type);

        public virtual GameWindow CreateWindow(GameContext gameContext)
        {
            var window = GetSupportedGameWindow(gameContext.ContextType);
            if (window != null)
            {
                window.Services = Services;

                // Pass initial size
                var requestedSize = new Int2(gameContext.RequestedWidth, gameContext.RequestedHeight);
                window.PreferredWindowedSize = requestedSize;
                window.PreferredFullscreenSize = requestedSize;

                window.Initialize(gameContext);
                return window;
            }

            throw new ArgumentException("Game Window context not supported on this platform");
        }

        /// <summary>
        /// If <c>true</c>, <see cref="GameBase.Run(GameContext)"/> is blocking until the game is exited, i.e. internal main loop is used.
        /// If <c>false</c>, <see cref="GameBase.Run(GameContext)"/> returns immediately and the caller has to manage the main loop by invoking the <see cref="GameWindow.RunCallback"/>.
        /// </summary>
        public bool IsBlockingRun { get; protected set; }

        /// <summary>
        /// Checks, before the game starts, that the device can run it, and tells the player when it can't.
        /// </summary>
        /// <returns><see langword="false"/> when the player was told that the device can't run the game.</returns>
        internal virtual bool CheckDeviceCanRun(GameContext gameContext) => true;

        public void Run(GameContext gameContext)
        {
            IsBlockingRun = !gameContext.IsUserManagingRun;

            gameWindow = CreateWindow(gameContext);

            // Register on Activated
            gameWindow.Activated += OnActivated;
            gameWindow.Deactivated += OnDeactivated;
            gameWindow.InitCallback = OnInitCallback;
            gameWindow.RunCallback = OnRunCallback;

            WindowCreated?.Invoke(this, EventArgs.Empty);

            gameWindow.Run();
        }

        private void OnRunCallback()
        {
            // Apply any app-lifecycle transitions queued by the OS thread, on the game thread.
            if (lifecyclePending)
                ProcessPendingAppLifecycle();

            // If/else outside of try-catch to separate user-unhandled exceptions properly
            var unhandledException = game.UnhandledExceptionInternal;
            if (unhandledException != null)
            {
                // Catch exceptions and transmit them to UnhandledException event
                try
                {
                    Tick();
                }
                catch (Exception e)
                {
                    // Some system was listening for exceptions
                    unhandledException(this, new GameUnhandledExceptionEventArgs(e, false));
                    game.Exit();
                }
            }
            else
            {
                Tick();
            }
        }

        private void OnInitCallback()
        {
            gameThreadId = Environment.CurrentManagedThreadId;

            // If/else outside of try-catch to separate user-unhandled exceptions properly
            var unhandledException = game.UnhandledExceptionInternal;
            if (unhandledException != null)
            {
                // Catch exceptions and transmit them to UnhandledException event
                try
                {
                    game.InitializeBeforeRun();
                }
                catch (Exception e)
                {
                    // Some system was listening for exceptions
                    unhandledException(this, new GameUnhandledExceptionEventArgs(e, false));
                    game.Exit();
                }
            }
            else
            {
                game.InitializeBeforeRun();
            }
        }

        private void Tick()
        {
            game.Tick();

            if (!IsBlockingRun && game.IsExiting && !hasExitRan)
            {
                hasExitRan = true;
                OnExiting(this, EventArgs.Empty);
            }
        }

        public virtual void Exit()
        {
            // Notifies that the GameWindow should exit.
            gameWindow.Exiting = true;
        }

        protected void OnActivated(object source, EventArgs e)
        {
            Activated?.Invoke(this, e);
        }

        protected void OnDeactivated(object source, EventArgs e)
        {
            Deactivated?.Invoke(this, e);
        }

        protected void OnExiting(object source, EventArgs e)
        {
            Exiting?.Invoke(this, e);
        }

        protected void OnIdle(object source, EventArgs e)
        {
            Idle?.Invoke(this, e);
        }

        protected void OnResume(object source, EventArgs e)
        {
            Resume?.Invoke(this, e);
        }

        protected void OnSuspend(object source, EventArgs e)
        {
            Suspend?.Invoke(this, e);
        }

        // --- Shared mobile app-lifecycle entry points (called by Android/iOS platform layers) ---

        /// <summary>The app window gained focus / became active. Marshalled to the game thread.</summary>
        protected void NotifyAppActivated() => QueueAppLifecycle(activate: true);

        /// <summary>The app window lost focus / resigned active. Marshalled to the game thread.</summary>
        protected void NotifyAppDeactivated() => QueueAppLifecycle(deactivate: true);

        /// <summary>The app is entering the foreground. Marshalled to the game thread.</summary>
        protected void NotifyAppForeground() => QueueAppLifecycle(foreground: true);

        /// <summary>
        /// The app is entering the background. Marshalled to the game thread, or run inline when already on it;
        /// returns once the GPU has been drained (bounded), since the OS may freeze the process right after.
        /// </summary>
        protected void NotifyAppBackground()
        {
            // A game that is not running has nothing in flight, and no loop to drain it.
            if (!game.IsRunning)
                return;

            suspendDrained.Reset();
            QueueAppLifecycle(background: true);

            // iOS posts the notification on the main thread from inside the game loop's event pump:
            // the loop can't reach the drain while this thread waits, so drain here, on the loop's own thread.
            if (Environment.CurrentManagedThreadId == gameThreadId)
            {
                ProcessPendingAppLifecycle();
                return;
            }

            // Wait for the game thread to drain on the render thread (correct Vulkan ordering).
            // If the loop is already parked and doesn't reach the drain in time, fall back to a
            // best-effort inline drain (render thread is idle in that case, so it is safe).
            if (!suspendDrained.WaitOne(TimeSpan.FromSeconds(2)))
                game.GraphicsDevice?.WaitForGpuIdle();
        }

        /// <summary>The OS reported memory pressure. GC is thread-safe, so this runs inline.</summary>
        protected void NotifyAppMemoryWarning()
        {
            Log.Warning("App memory warning — running full GC");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private void QueueAppLifecycle(bool activate = false, bool deactivate = false, bool foreground = false, bool background = false)
        {
            lock (lifecycleLock)
            {
                // Activation is an axis: a newer signal supersedes a still-pending opposite one.
                if (activate) { pendingActivate = true; pendingDeactivate = false; }
                if (deactivate) { pendingDeactivate = true; pendingActivate = false; }
                if (foreground) pendingForeground = true;
                if (background) pendingBackground = true;
            }
            lifecyclePending = true;
        }

        private void ProcessPendingAppLifecycle()
        {
            bool activate, deactivate, foreground, background;
            lock (lifecycleLock)
            {
                activate = pendingActivate; deactivate = pendingDeactivate;
                foreground = pendingForeground; background = pendingBackground;
                pendingActivate = pendingDeactivate = pendingForeground = pendingBackground = false;
                lifecyclePending = false;
            }

            // Resume side first, then suspend side (they don't normally coexist in one frame).
            if (foreground) OnResume(this, EventArgs.Empty);
            if (activate) gameWindow?.OnResume();
            if (deactivate) gameWindow?.OnPause();
            if (background)
            {
                OnSuspend(this, EventArgs.Empty);
                game.GraphicsDevice?.WaitForGpuIdle();
                suspendDrained.Set();
            }
        }

        protected void AddDevice(DisplayMode mode,  GraphicsDeviceInformation deviceBaseInfo, GameGraphicsParameters preferredParameters, List<GraphicsDeviceInformation> graphicsDeviceInfos)
        {
            // TODO: Temporary woraround
            if (mode == null)
                mode = new DisplayMode(PixelFormat.R8G8B8A8_UNorm, 800, 480, new Rational(60, 1));

            var deviceInfo = deviceBaseInfo.Clone();

            deviceInfo.PresentationParameters.RefreshRate = mode.RefreshRate;

            if (preferredParameters.IsFullScreen)
            {
                deviceInfo.PresentationParameters.BackBufferFormat = mode.Format;
                deviceInfo.PresentationParameters.BackBufferWidth = mode.Width;
                deviceInfo.PresentationParameters.BackBufferHeight = mode.Height;
            }
            else
            {
                deviceInfo.PresentationParameters.BackBufferFormat = preferredParameters.PreferredBackBufferFormat;
                deviceInfo.PresentationParameters.BackBufferWidth = preferredParameters.PreferredBackBufferWidth;
                deviceInfo.PresentationParameters.BackBufferHeight = preferredParameters.PreferredBackBufferHeight;
            }

            deviceInfo.PresentationParameters.DepthStencilFormat = preferredParameters.PreferredDepthStencilFormat;
            deviceInfo.PresentationParameters.MultisampleCount = preferredParameters.PreferredMultisampleCount;

            if (!graphicsDeviceInfos.Contains(deviceInfo))
            {
                graphicsDeviceInfos.Add(deviceInfo);
            }
        }

        public virtual List<GraphicsDeviceInformation> FindBestDevices(GameGraphicsParameters preferredParameters)
        {
            var graphicsDeviceInfos = new List<GraphicsDeviceInformation>();

            // Software rasterizers (WARP, llvmpipe) only when asked for by uid, or when no hardware adapter exists.
            var skipSoftwareAdapters = false;
            if (string.IsNullOrEmpty(preferredParameters.RequiredAdapterUid))
            {
                foreach (var graphicsAdapter in GraphicsAdapterFactory.Adapters)
                    skipSoftwareAdapters |= !graphicsAdapter.IsSoftwareAdapter;
            }

            var candidateAdapters = new List<GraphicsAdapter>();
            foreach (var graphicsAdapter in GraphicsAdapterFactory.Adapters)
            {
                var adapterUid = graphicsAdapter.AdapterUid.ToString();

                if (!string.IsNullOrEmpty(preferredParameters.RequiredAdapterUid) && adapterUid != preferredParameters.RequiredAdapterUid)
                    continue;

                if (skipSoftwareAdapters && graphicsAdapter.IsSoftwareAdapter)
                    continue;

                candidateAdapters.Add(graphicsAdapter);
            }

            // Adapters Stride can't use are skipped when another one can be used; otherwise the device creation reports why
            if (candidateAdapters.Count > 1 && candidateAdapters.Exists(adapter => adapter.UnsupportedReason is null))
            {
                foreach (var adapter in candidateAdapters.FindAll(adapter => adapter.UnsupportedReason is not null))
                {
                    if (skippedAdaptersWarned.Add(adapter.AdapterUid))
                        Log.Warning($"Skipping graphics adapter {adapter.Description}: {adapter.UnsupportedReason}");
                    candidateAdapters.Remove(adapter);
                }
            }

            // Iterate on each adapter
            foreach (var graphicsAdapter in candidateAdapters)
            {
                var preferredGraphicsProfiles = preferredParameters.PreferredGraphicsProfile;

                // Iterate on each preferred graphics profile
                foreach (var featureLevel in preferredGraphicsProfiles)
                {
                    // Check if this profile is supported.
                    if (graphicsAdapter.IsProfileSupported(featureLevel))
                    {
                        var deviceInfo = new GraphicsDeviceInformation
                        {
                            Adapter = graphicsAdapter,
                            GraphicsProfile = featureLevel,
                            PresentationParameters =
                            {
                                MultisampleCount = preferredParameters.PreferredMultisampleCount,
                                IsFullScreen = preferredParameters.IsFullScreen,
                                PreferredFullScreenOutputIndex = preferredParameters.PreferredFullScreenOutputIndex,
                                PresentationInterval = preferredParameters.SynchronizeWithVerticalRetrace ? PresentInterval.One : PresentInterval.Immediate,
                                DeviceWindowHandle = MainWindow.NativeWindow,
                                ColorSpace = preferredParameters.ColorSpace,
                            },
                        };

                        var preferredMode = new DisplayMode(preferredParameters.PreferredBackBufferFormat,
                            preferredParameters.PreferredBackBufferWidth,
                            preferredParameters.PreferredBackBufferHeight,
                            preferredParameters.PreferredRefreshRate);

                        // if we want to switch to fullscreen, try to find only needed output, otherwise check them all
                        if (preferredParameters.IsFullScreen)
                        {
                            if (preferredParameters.PreferredFullScreenOutputIndex < graphicsAdapter.Outputs.Length)
                            {
                                var output = graphicsAdapter.Outputs[preferredParameters.PreferredFullScreenOutputIndex];
                                var displayMode = output.FindClosestMatchingDisplayMode(preferredGraphicsProfiles, preferredMode);
                                AddDevice(displayMode, deviceInfo, preferredParameters, graphicsDeviceInfos);
                            }
                        }
                        else
                        {
                            AddDevice(preferredMode, deviceInfo, preferredParameters, graphicsDeviceInfos);
                        }

                        // If the profile is supported, we are just using the first best one
                        break;
                    }
                }
            }

            return graphicsDeviceInfos;
        }

        public virtual GraphicsDevice CreateDevice(GraphicsDeviceInformation deviceInformation)
        {
            var graphicsDevice = GraphicsDevice.New(deviceInformation.Adapter, deviceInformation.DeviceCreationFlags, gameWindow.NativeWindow, deviceInformation.GraphicsProfile);
            graphicsDevice.ColorSpace = deviceInformation.PresentationParameters.ColorSpace;

            graphicsDevice.Presenter = gameWindow is GameWindowHeadless
                ? new HeadlessGraphicsPresenter(graphicsDevice, deviceInformation.PresentationParameters)
                : new SwapChainGraphicsPresenter(graphicsDevice, deviceInformation.PresentationParameters);

            DeviceChanged(graphicsDevice, deviceInformation);

            return graphicsDevice;
        }

        public virtual void DeviceChanged(GraphicsDevice currentDevice, GraphicsDeviceInformation deviceInformation)
        {
            // Force to resize the gameWindow
            gameWindow.Resize(deviceInformation.PresentationParameters.BackBufferWidth, deviceInformation.PresentationParameters.BackBufferHeight);
        }

        protected override void Destroy()
        {
            if (gameWindow != null)
            {
                gameWindow.Dispose();
                gameWindow = null;
            }

            Activated = null;
            Deactivated = null;
            Exiting = null;
            Idle = null;
            Resume = null;
            Suspend = null;

            suspendDrained.Dispose();
        }
    }
}
