// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Stride.Games.AutoTesting;

/// <summary>
/// Compiled into the game that the RunGame scenario starts: the game takes a picture of itself, then exits.
/// </summary>
internal sealed class GamePicture : IScreenshotTest
{
    [ModuleInitializer]
    internal static void Register() => AutoTestingBootstrap.RegisterTest(new GamePicture());

    public async Task Run(IScreenshotTestContext ctx)
    {
        await ctx.WaitFrames(60);
        await ctx.Screenshot("game");
        ctx.Exit();
    }
}
