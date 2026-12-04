
using System;
using System.Threading;
using Stride.Games;
using Stride.Graphics.Regression;
using Stride.XunitRunner.ViewModels;

namespace Stride.XunitRunner
{
    class Program
    {
        private const string SdlWindowSmokeOption = "--sdl-window-smoke";

        public static void Main(string[] args)
        {
            if (Array.IndexOf(args, SdlWindowSmokeOption) >= 0)
            {
                Environment.ExitCode = RunSdlWindowSmoke();
                return;
            }

            StrideXunitRunner.Main(args,
                interactiveMode => GameTestBase.ForceInteractiveMode = interactiveMode,
                forceSaveImage => GameTestBase.ForceSaveImageOnSuccess = forceSaveImage,
                renderDocMode => GameTestBase.RenderDocMode = renderDocMode,
                subscribe => ImageTester.ImageComparisonCompleted += (s, e) =>
                    subscribe(new ImageCompareResult(e.CurrentPath, e.ReferencePath, e.Passed, e.Stats.ToString())));
        }

        /// <summary>
        /// Runs a game in a visible SDL window for a few frames on the main thread, as a real game does: on macOS,
        /// SDL needs the main thread, which test threads never are. Returns the exit code of the process.
        /// </summary>
        private static int RunSdlWindowSmoke()
        {
            // The game blocks this thread until it exits, so a continuation posted to its context (AppKit's, on macOS) would never run
            SynchronizationContext.SetSynchronizationContext(null);
            var game = new SdlWindowSmokeGame();
            try
            {
                GameTester.RunGameTest(game);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"SDL window smoke: the game failed: {e}");
                return 1;
            }

            if (game.DrawnFrames < SdlWindowSmokeGame.FrameCount)
            {
                Console.Error.WriteLine($"SDL window smoke: the game drew {game.DrawnFrames} of {SdlWindowSmokeGame.FrameCount} frames");
                return 1;
            }
            Console.WriteLine($"SDL window smoke: drew {game.DrawnFrames} frames on {game.AdapterDescription}");
            return 0;
        }

        private sealed class SdlWindowSmokeGame : GameTestBase
        {
            public const int FrameCount = 10;

            public int DrawnFrames { get; private set; }

            public string AdapterDescription { get; private set; }

            public SdlWindowSmokeGame()
            {
                ContextType = AppContextType.DesktopSDL;
                MakeWindowVisibleOnRun = true;
            }

            protected override void Draw(GameTime gameTime)
            {
                base.Draw(gameTime);
                AdapterDescription ??= GraphicsDevice.Adapter.Description;
                if (++DrawnFrames == FrameCount)
                    Exit();
            }
        }
    }
}
