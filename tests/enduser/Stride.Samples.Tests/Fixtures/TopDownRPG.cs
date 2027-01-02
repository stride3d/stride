#if STRIDE_AUTOTESTING
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Stride.Engine.Events;
using Stride.Games.AutoTesting;
using System.Numerics;
using TopDownRPG.Player;

namespace TopDownRPG.Tests;

[ScreenshotTest(TemplateId = "A363FBC5-89EF-4E7A-B870-6D070813D034")]
public class TopDownRPGScreenshots : IScreenshotTest
{
    [ModuleInitializer]
    internal static void Register() => AutoTestingBootstrap.RegisterTest(new TopDownRPGScreenshots());

    public async Task Run(IScreenshotTestContext ctx)
    {
        await ctx.WaitTime(TimeSpan.FromMilliseconds(2000));

        // The character stops at the first update that finds it near the clicked point. Short frames during the walk
        // make it stop at the same place on every machine.
        var maximumElapsedTime = ctx.Game.MaximumElapsedTime;
        ctx.Game.MaximumElapsedTime = TimeSpan.FromMilliseconds(50);
        using var runSpeed = new EventReceiver<float>(PlayerController.RunSpeedEventKey);
        await ctx.Tap(new Vector2(0.5f, 0.7f), TimeSpan.FromMilliseconds(50));
        await ctx.WaitUntil(() => runSpeed.TryReceive(out var speed) && speed > 0, "Tapping the ground did not make the character walk.");
        await ctx.WaitUntil(() => runSpeed.TryReceive(out var speed) && speed == 0, "The character did not arrive.");
        ctx.Game.MaximumElapsedTime = maximumElapsedTime;

        // The click effect stays 1.2 s
        await ctx.WaitTime(TimeSpan.FromMilliseconds(1500));
        await ctx.Screenshot("after-walk");
        ctx.Exit();
    }
}
#endif
