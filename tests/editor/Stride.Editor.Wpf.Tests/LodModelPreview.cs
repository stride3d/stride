// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// GameStudio capture of a LOD model: create a new game, import three models, combine them in a LOD model asset
// and capture its property grid, and its preview at level 0 and at a forced level 1.
using System;
using System.IO;
using System.Threading.Tasks;
using Stride.GameStudio.AutoTesting;

namespace Stride.Editor.Wpf.Tests;

[UITest(SampleTemplateId = NewGameTemplateId)]
public class LodModelPreview : IUITest
{
    private const string NewGameTemplateId = "81d2adea-37b1-4711-834c-0d73a05c206c";
    private const string LodModelTemplateId = "7229B384-54A2-451C-9949-47F010066FC7";
    private const string Levels = "Levels";

    private IUITestContext ctx = null!;
    private bool failed;

    public async Task Run(IUITestContext context)
    {
        ctx = context;
        await ctx.WaitDispatcherIdle();

        if (!await ctx.WaitForWindow("ProjectSelectionWindow", timeoutSeconds: 30)) { ctx.Exit(1); return; }
        if (!await ctx.SelectTemplate(new Guid(NewGameTemplateId))) { ctx.Exit(1); return; }
        await ctx.WaitFrames(2);
        if (!await ctx.CloseModalWithOk("ProjectSelectionWindow")) { ctx.Exit(1); return; }
        if (!await ctx.WaitForWindow("DotNetNewTemplateParametersWindow", timeoutSeconds: 30)) { ctx.Exit(1); return; }
        if (!await ctx.CloseModalWithOk("DotNetNewTemplateParametersWindow")) { ctx.Exit(1); return; }
        if (!await ctx.WaitForWindow("GameStudioWindow", timeoutSeconds: 180)) { ctx.Exit(1); return; }
        await ctx.SetWindowSize("GameStudioWindow", 2560, 1440);
        await ctx.WaitIdle();

        var highId = await Import("LodModelHigh");
        if (highId == Guid.Empty) { ctx.Exit(1); return; }
        var midId = await Import("LodModelMid");
        if (midId == Guid.Empty) { ctx.Exit(1); return; }
        var lowId = await Import("LodModelLow");
        if (lowId == Guid.Empty) { ctx.Exit(1); return; }

        var lodModelId = await ctx.AddAssetFromTemplate(new Guid(LodModelTemplateId));
        if (lodModelId == Guid.Empty) { ctx.Exit(1); return; }

        // The new asset is selected while it has no level: the preview shows another asset while the levels are set
        if (await ctx.SelectAsset("LodModelHigh") != highId) { ctx.Exit(1); return; }
        if (!await ctx.WaitForPreview(highId)) { ctx.Exit(1); return; }
        if (!await ctx.SetLodModelLevels(lodModelId, [(highId, 0.5f), (midId, 0.2f), (lowId, 0.05f)])) { ctx.Exit(1); return; }
        await ctx.WaitIdle();
        if (await ctx.SelectAsset("LodModel") != lodModelId) { ctx.Exit(1); return; }
        if (!await ctx.WaitForPreview(lodModelId)) { ctx.Exit(1); return; }
        failed |= !await ctx.WaitForPreviewDrawnLevel("Level 0");
        await ctx.WaitIdle();

        await ctx.CapturePanel("PropertyGrid", "01-grid", 900, 580, revealProperties: [Levels]);

        await Capture("02-level0", "Level 0");

        // Option 0 is Auto, so 2 forces level 1
        failed |= !await ctx.SetPreviewLevelOption(2);
        await Capture("03-level1", "Level 1");

        ctx.Exit(failed ? 1 : 0);
    }

    private async Task<Guid> Import(string name)
    {
        var sample = Path.Combine(Path.GetDirectoryName(typeof(LodModelPreview).Assembly.Location)!, "samples", name + ".gltf");
        var import = ctx.ImportModelFile(sample);
        if (!await ctx.WaitForWindow("ModelAssetTemplateWindow", timeoutSeconds: 30)) return Guid.Empty;
        if (!await ctx.CloseModalWithOk("ModelAssetTemplateWindow")) return Guid.Empty;
        var modelId = await import;
        await ctx.WaitIdle();
        return modelId;
    }

    private async Task Capture(string name, string drawnLevel)
    {
        failed |= !await ctx.WaitForPreviewDrawnLevel(drawnLevel);
        await ctx.WaitIdle();
        await ctx.CapturePanel("AssetPreview", name, 1200, 900);
    }
}
