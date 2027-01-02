#if STRIDE_AUTOTESTING
using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Stride.Core.Mathematics;
using Stride.Games.AutoTesting;
using Stride.Input;
using Stride.Physics;
using System.Numerics;

namespace ThirdPersonPlatformer.Tests;

[ScreenshotTest(TemplateId = "990311E4-152B-458D-8CBD-180903845DA7")]
public class ThirdPersonPlatformerScreenshots : IScreenshotTest
{
    [ModuleInitializer]
    internal static void Register() => AutoTestingBootstrap.RegisterTest(new ThirdPersonPlatformerScreenshots());

    public async Task Run(IScreenshotTestContext ctx)
    {
        const string PoseHint = "Same arena, same camera framing, same character standing on the middle of the floor. The idle animation phase varies; ignore it.";
        await ctx.WaitTime(TimeSpan.FromMilliseconds(2000));
        await ctx.Tap(new Vector2(0.5f, 0.7f), TimeSpan.FromMilliseconds(500));
        await ctx.WaitTime(TimeSpan.FromMilliseconds(500));

        // On slow frames (software rendering on CI) physics runs behind game time, so the length of the jump varies:
        // wait for the landing, then for the end of the landing animation.
        var character = ctx.Game.SceneSystem.SceneInstance.RootScene.Entities
            .Select(entity => entity.Get<CharacterComponent>())
            .First(component => component != null);
        ctx.PressKey(Keys.Space);
        await WaitUntil(ctx, () => !character.IsGrounded, "Pressing Space did not make the character jump.");
        ctx.ReleaseKey(Keys.Space);
        await WaitUntil(ctx, () => character.IsGrounded, "The character did not land.");
        await ctx.WaitTime(TimeSpan.FromMilliseconds(1500));
        await ctx.Screenshot("after-jump", claudeFallback: PoseHint);
        ctx.Exit();
    }

    private static async Task WaitUntil(IScreenshotTestContext ctx, Func<bool> condition, string timeoutMessage)
    {
        var deadline = ctx.Game.UpdateTime.Total + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (ctx.Game.UpdateTime.Total > deadline)
                throw new TimeoutException(timeoutMessage);
            await ctx.WaitFrames(1);
        }
    }
}
#endif
