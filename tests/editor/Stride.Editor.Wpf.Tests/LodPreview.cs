// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

// GameStudio capture of the LOD preview: create a new game, import a model with three LOD levels
// (red, green, blue) and capture the preview panel while the thresholds vary, and the property grid once.
using System;
using System.IO;
using System.Threading.Tasks;
using Stride.GameStudio.AutoTesting;

namespace Stride.Editor.Wpf.Tests;

[UITest(SampleTemplateId = NewGameTemplateId)]
public class LodPreview : IUITest
{
    private const string NewGameTemplateId = "81d2adea-37b1-4711-834c-0d73a05c206c";
    private const string Thresholds = "LodScreenSizes";
    private const string CullSize = "CullScreenSize";

    private IUITestContext ctx = null!;
    private Guid modelId;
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

        var sample = Path.Combine(Path.GetDirectoryName(typeof(LodPreview).Assembly.Location)!, "samples", "LodBall.gltf");
        var import = ctx.ImportModelFile(sample);
        if (!await ctx.WaitForWindow("ModelAssetTemplateWindow", timeoutSeconds: 30)) { ctx.Exit(1); return; }
        if (!await ctx.CloseModalWithOk("ModelAssetTemplateWindow")) { ctx.Exit(1); return; }
        modelId = await import;
        if (modelId == Guid.Empty) { ctx.Exit(1); return; }
        await ctx.WaitIdle();
        if (await ctx.SelectAsset("LodBall") != modelId) { ctx.Exit(1); return; }
        if (!await ctx.WaitForPreview(modelId)) { ctx.Exit(1); return; }
        await ctx.WaitIdle();

        await Capture("01-no-thresholds", "Level 0");

        await Set(Thresholds, new[] { 0.9f, 0.5f });
        await Set(CullSize, 0f);
        await ctx.WaitIdle();
        await ctx.CapturePanel("PropertyGrid", "02-grid", 900, 800, [Thresholds, CullSize]);

        await Capture("03-auto-level1", "Level 1");

        await Set(Thresholds, new[] { 0.95f, 0.9f });
        await Capture("04-auto-level2", "Level 2");

        await Set(Thresholds, new[] { 0.5f, 0.2f });
        failed |= !await ctx.WaitForPreviewDrawnLevel("Level 0");

        // Option 0 is Auto, so 3 forces level 2 where Auto draws level 0
        failed |= !await ctx.SetPreviewLevelOption(3);
        await Capture("05-forced-level2", "Level 2");

        failed |= !await ctx.SetPreviewLevelOption(0);
        await Set(CullSize, 0.9f);
        await Capture("06-culled", "Culled");

        ctx.Exit(failed ? 1 : 0);
    }

    private async Task Set(string member, object value) => failed |= !await ctx.SetAssetMember(modelId, member, value);

    private async Task Capture(string name, string drawnLevel)
    {
        failed |= !await ctx.WaitForPreviewDrawnLevel(drawnLevel);
        await ctx.WaitIdle();
        await ctx.CapturePanel("AssetPreview", name, 1200, 900);
    }
}
