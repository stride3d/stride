// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using Stride.Core.Diagnostics;
using Stride.Engine;
using Stride.Games;

#if STRIDE_PLATFORM_ANDROID || STRIDE_PLATFORM_IOS
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Stride.Core;
using Stride.Games;
#endif

#if STRIDE_PLATFORM_IOS
using System.Numerics;
using Stride.Input;
using UIKit;
#endif

namespace Stride.Graphics.Regression
{
    /// <summary>
    ///   Provides functionality to execute game tests in a platform-specific environment.
    /// </summary>
    public class GameTester
    {
        public static readonly Logger Logger = GlobalLogger.GetLogger("GameTester");

#if STRIDE_PLATFORM_ANDROID || STRIDE_PLATFORM_IOS
        private static object uniThreadLock = new();
#endif

        /// <summary>
        ///   Runs the specified game test in a platform-specific environment.
        /// </summary>
        /// <param name="game">The <see cref="Game"/> instance to run. This parameter cannot be <see langword="null"/>.</param>
        /// <remarks>
        ///   This method handles the execution of the <paramref name="game"/> differently depending
        ///   on the target platform:
        ///   <list type="bullet">
        ///     <item>
        ///       On desktop platforms, the game is executed in a blocking manner.
        ///     </item>
        ///     <item>
        ///       On iOS and Android platforms, the game is executed within a platform-specific activity or view,
        ///       with proper handling for game completion and exceptions.
        ///       It also uses synchronization mechanisms to ensure thread safety and waits for the game to
        ///       complete before returning.
        ///     </item>
        ///   </list>
        /// </remarks>
        public static void RunGameTest(Game game)
        {
#if STRIDE_PLATFORM_DESKTOP

            using (game)
            {
                try
                {
                    // Use headless context when not in interactive mode (no window/display needed)
                    var context = game switch
                    {
                        GameTestBase { ContextType: { } contextType } => GameContextFactory.NewGameContext(contextType),
                        GameTestBase { ScreenShotAutomationEnabled: true } => GameContextFactory.NewGameContext(AppContextType.Headless),
                        _ => null, // null = auto-detect (creates a window)
                    };
                    game.Run(context);
                }
                finally
                {
                    // End/Discard RenderDoc capture while the device is still alive (before Dispose/Destroy)
                    if (game is GameTestBase testGame)
                        testGame.EndOrDiscardRenderDocCapture();
                }
            }

            // Log process memory for diagnostics (helps detect resource leaks across tests)
            using var process = Process.GetCurrentProcess();
            Logger.Info($"Process memory: working set={process.WorkingSet64 / 1024 / 1024}MB, private={process.PrivateMemorySize64 / 1024 / 1024}MB, GC={GC.GetTotalMemory(false) / 1024 / 1024}MB");

#elif STRIDE_PLATFORM_IOS || STRIDE_PLATFORM_ANDROID

#if STRIDE_PLATFORM_ANDROID || STRIDE_PLATFORM_IOS
            // Headless path mirrors desktop: when ScreenShotAutomationEnabled (set from
            // !ForceInteractiveMode), run offscreen in-process — no separate Activity (Android)
            // or SDL-over-Avalonia window switch (iOS), no per-test process. Interactive runs
            // fall through to the SDL-window path below for visual inspection.
            if (game is GameTestBase { ScreenShotAutomationEnabled: true })
            {
                try
                {
                    var context = GameContextFactory.NewGameContext(AppContextType.Headless);
                    game.Run(context);
                }
                finally
                {
                    // Swallow Dispose so the original Run exception (if any) propagates.
                    try { game.Dispose(); } catch { }
                }
                return;
            }
#endif
            lock(uniThreadLock)
            {
                // Prepare finish callback
                var tcs = new TaskCompletionSource<bool>();
                EventHandler<EventArgs> gameFinishedCallback = (sender, e) =>
                {
                    // Notify waiters that the Game has exited
                    Logger.Info("Game finished.");
                    tcs.TrySetResult(true);
                };

                EventHandler<GameUnhandledExceptionEventArgs> exceptionhandler = (sender, e) =>
                {
                    // Notify waiters that the Game has thrown an exception
                    Logger.Error($"Game finished with exception = {e}.");
                    tcs.TrySetException((Exception) e.ExceptionObject);
                };

                // Transmit data to activity
                // TODO: Avoid static with string intent + Dictionary?
                try
                {
                    game.UnhandledException += exceptionhandler;

                    Logger.Info(@"Starting activity");
#if STRIDE_PLATFORM_IOS
                    // Marshal to the iOS main thread: SDL_Init/SDL_CreateWindow must run on the main
                    // thread. InvokeOnMainThread blocks the calling (test) thread until the lambda
                    // returns, and the lambda contains the blocking game.Run call — so test-thread
                    // synchronization is implicit. game.Exit() (called by the test or by the
                    // EdgeSwipeExit game system) ends the game loop, the lambda returns, control
                    // flows back to the test thread.
                    // Avalonia.iOS's run loop is paused while we hold the main thread; that's fine
                    // for an interactive test session (the user is looking at the game, not the
                    // runner UI). When the SDL window is disposed, iOS makes Avalonia's window key
                    // again automatically.
                    WaitForConnectedScene();
                    Exception runError = null;
                    UIApplication.SharedApplication.InvokeOnMainThread(() =>
                    {
                        Stride.Graphics.SDL.Window sdlWindow = null;
                        try
                        {
                            // SDL2 detects the already-running UIApplication (Avalonia.iOS) and
                            // creates only a new UIWindow rather than installing its own delegate.
                            sdlWindow = new Stride.Graphics.SDL.Window("Stride Tests");

                            // A swipe in from the left edge of the game picture exits, as Android's back gesture does.
                            game.GameSystems.Add(new EdgeSwipeExit(game));

                            var gameContext = new GameContextiOS(sdlWindow);
                            game.Run(gameContext);  // blocks main thread; returns on game.Exit()
                        }
                        catch (Exception ex) { runError = ex; }
                        finally
                        {
                            // Dispose on the main thread; this also removes the platform's app-lifecycle observers.
                            // Swallow Dispose so the Run exception (if any) propagates.
                            try { game.Dispose(); } catch { }
                            // Already disposed by the game window on exit (GameWindowSDL.Destroy); a second Dispose does nothing.
                            sdlWindow?.Dispose();
                        }
                    });
                    if (runError != null) ExceptionDispatchInfo.Capture(runError).Throw();
                    // The Android path below uses tcs.Task.Wait — iOS doesn't need it because
                    // InvokeOnMainThread already blocked us until game.Run completed.
#elif STRIDE_PLATFORM_ANDROID
                    // Start activity
                    AndroidGameTestActivity.GameToStart = game;
                    AndroidGameTestActivity.Destroyed += gameFinishedCallback;
                    PlatformAndroid.Context.StartActivity(typeof(AndroidGameTestActivity));
                    // Wait for completion
                    // TODO: Should we put a timeout and issue a Game.Exit() in main thread if too long?
                    tcs.Task.Wait();
#endif

                    Logger.Info(@"Activity ended");
                }
                catch (AggregateException e)
                {
                    // Unwrap aggregate exceptions
                    if (e.InnerExceptions.Count == 1)
                        ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                }
                finally
                {
#if STRIDE_PLATFORM_ANDROID
                    AndroidGameTestActivity.Destroyed -= gameFinishedCallback;
                    AndroidGameTestActivity.GameToStart = null;
#endif
                }
            }
#endif
        }

#if STRIDE_PLATFORM_IOS
        // The test run can start during launch, before UIKit connects the app's scene, and an SDL window needs that scene to be shown.
        private static void WaitForConnectedScene()
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                var connected = false;
                UIApplication.SharedApplication.InvokeOnMainThread(() => connected = UIApplication.SharedApplication.ConnectedScenes.Count > 0);
                if (connected)
                    return;
                System.Threading.Thread.Sleep(50);
            }
            Logger.Warning("No scene connected after 10 s.");
        }

        // Exits the game on a swipe in from the left edge of the game picture: once the finger passes ExitDistance, or when it
        // lifts after a quick, mostly horizontal flick to the right. It reads Stride's pointer input
        // (normalized, in the game's current orientation): a UIKit edge recognizer judges edges by the window's
        // orientation when it was added, and its action does not run while game.Run holds the main thread.
        private sealed class EdgeSwipeExit : GameSystemBase
        {
            private const float EdgeWidth = 0.04f;
            private const float ExitDistance = 0.33f;
            // A flick goes at least this far (in screen widths), at this average speed (widths per second), and no steeper.
            private const float FlickMinDistance = 0.08f;
            private const float FlickMinSpeed = 0.5f;
            private const float FlickMaxSlope = 0.5f;
            private readonly Game game;
            private int? swipePointerId;
            private Vector2 swipeStart;
            private TimeSpan swipeTime;

            public EdgeSwipeExit(Game game) : base(game.Services)
            {
                this.game = game;
                Enabled = true;
                // After the input system and the scripts, so it reads this frame's pointer events.
                UpdateOrder = int.MaxValue;
            }

            public override void Update(GameTime gameTime)
            {
                var input = game.Input;
                if (input is null)
                    return;
                foreach (var pointerEvent in input.PointerEvents)
                {
                    switch (pointerEvent.EventType)
                    {
                        case PointerEventType.Pressed when swipePointerId is null && pointerEvent.Position.X < EdgeWidth:
                            swipePointerId = pointerEvent.PointerId;
                            swipeStart = pointerEvent.AbsolutePosition;
                            swipeTime = TimeSpan.Zero;
                            break;
                        case PointerEventType.Moved when pointerEvent.PointerId == swipePointerId:
                            swipeTime += pointerEvent.DeltaTime;
                            if (pointerEvent.Position.X > ExitDistance)
                            {
                                swipePointerId = null;
                                game.Exit();
                                return;
                            }
                            break;
                        case PointerEventType.Released when pointerEvent.PointerId == swipePointerId:
                            swipePointerId = null;
                            swipeTime += pointerEvent.DeltaTime;
                            if (IsFlick(pointerEvent))
                            {
                                game.Exit();
                                return;
                            }
                            break;
                        case PointerEventType.Canceled when pointerEvent.PointerId == swipePointerId:
                            swipePointerId = null;
                            break;
                    }
                }
            }

            // DeltaTime is the time since the pointer's previous event, so swipeTime is the time since the press.
            private bool IsFlick(PointerEvent release)
            {
                var move = release.AbsolutePosition - swipeStart;
                var distance = move.X / release.Pointer.SurfaceSize.X;
                return distance >= FlickMinDistance
                    && Math.Abs(move.Y) <= move.X * FlickMaxSlope
                    && distance >= FlickMinSpeed * (float)swipeTime.TotalSeconds;
            }
        }
#endif
    }
}
