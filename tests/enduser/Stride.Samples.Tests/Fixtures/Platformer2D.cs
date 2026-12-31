#if STRIDE_AUTOTESTING
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Stride.Games.AutoTesting;
using Stride.Input;

namespace Platformer2D.Tests;

[ScreenshotTest(TemplateId = "7b8f32f7-80ce-41bb-8671-93493d93d1ec")]
public class Platformer2DScreenshots : IScreenshotTest
{
    [ModuleInitializer]
    internal static void Register() => AutoTestingBootstrap.RegisterTest(new Platformer2DScreenshots());

    public async Task Run(IScreenshotTestContext ctx)
    {
        const string PoseHint = "Side-view pixel art level with the same platforms and one small knight standing on the ground. The rotation of the coins and the idle animation frame of the knight vary; ignore those.";

        // A slow frame (software rendering on CI) advances the game by at most 50 ms, so the knight runs the same distance.
        ctx.Game.MaximumElapsedTime = TimeSpan.FromMilliseconds(50);
        await ctx.WaitTime(TimeSpan.FromMilliseconds(2000));
        await ctx.Screenshot("start", claudeFallback: PoseHint);

        await ctx.PressKey(Keys.Right, TimeSpan.FromMilliseconds(500));
        await ctx.WaitTime(TimeSpan.FromMilliseconds(1000));
        await ctx.Screenshot("after-run", claudeFallback: PoseHint);

        ctx.Exit();
    }
}
#endif
