// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;

namespace Stride.Tests.ScreenshotComparator;

/// <summary>
/// Prompt tuned for GameStudio editor UI captures (docked panels, dialogs, scene-document floats).
/// <see cref="Default"/> carries the curated preset used by editor screenshot tests; bare
/// <c>new()</c> is a blank slate. Tweak via <c>EditorComparisonPrompt.Default with { ... }</c>.
/// </summary>
public sealed record EditorComparisonPrompt : ComparisonPrompt
{
    // Tolerances — sources of false-positive drift in editor captures.
    public bool TolerateBuildLogTimestamps { get; init; }
    public bool TolerateNuGetAuditWarnings { get; init; }
    public bool TolerateAssetCounts { get; init; }
    public bool TolerateScenePreviewDrift { get; init; }
    public bool TolerateFontRasterization { get; init; }
    public bool TolerateScrollPosition { get; init; }
    public bool TolerateSelectionHighlight { get; init; }
    public bool TolerateCodeText { get; init; }
    public bool TolerateSourcePath { get; init; }

    // Regression triggers — visible differences that ARE a real regression.
    public bool RegressionOnBlankPanel { get; init; }
    public bool RegressionOnExceptionDialog { get; init; }
    public bool RegressionOnBrokenLayout { get; init; }
    public bool RegressionOnMissingControls { get; init; }
    public bool RegressionOnWrongLabels { get; init; }
    public bool RegressionOnBrokenScenePreview { get; init; }
    public bool RegressionOnWrongThumbnail { get; init; }
    public bool RegressionOnMissingThumbnail { get; init; }
    public bool RegressionOnThemeColorShift { get; init; }
    public bool RegressionOnBuildLogErrors { get; init; }
    public bool RegressionOnMissingSyntaxHighlighting { get; init; }
    public bool RegressionOnWrongLodPreview { get; init; }
    public bool RegressionOnWrongLodModelPreview { get; init; }

    /// <summary>Curated preset for editor screenshot tests.</summary>
    public static readonly EditorComparisonPrompt Default = new()
    {
        TolerateBuildLogTimestamps = true,
        TolerateNuGetAuditWarnings = true,
        TolerateAssetCounts = true,
        TolerateScenePreviewDrift = true,
        TolerateFontRasterization = true,
        TolerateScrollPosition = true,
        TolerateSelectionHighlight = true,
        RegressionOnBlankPanel = true,
        RegressionOnExceptionDialog = true,
        RegressionOnBrokenLayout = true,
        RegressionOnMissingControls = true,
        RegressionOnWrongLabels = true,
        RegressionOnBrokenScenePreview = true,
        RegressionOnWrongThumbnail = true,
        RegressionOnMissingThumbnail = true,
        RegressionOnThemeColorShift = true,
        RegressionOnBuildLogErrors = true,
    };

    /// <summary>
    /// Preset for the RoslynPad script-editor capture: the literal script text is irrelevant — only
    /// that the document renders as syntax-highlighted C# in the editor theme. Guards the RoslynPad/
    /// Roslyn MEF composition, whose failure leaves the editor blank or unstyled.
    /// </summary>
    public static readonly EditorComparisonPrompt ScriptEditor = Default with
    {
        TolerateCodeText = true,
        RegressionOnWrongLabels = false,        // the script body is content, not a UI label, and may change
        RegressionOnMissingSyntaxHighlighting = true,
    };

    /// <summary>
    /// Preset for the captures of the Model preview of a model with LOD levels: what the preview draws is the subject, so
    /// viewport drift is not tolerated.
    /// </summary>
    public static readonly EditorComparisonPrompt LodPreview = Default with
    {
        TolerateScenePreviewDrift = false,
        TolerateSourcePath = true,
        RegressionOnWrongLodPreview = true,
    };

    /// <summary>
    /// Preset for the captures of a LOD model, whose levels are three different models: what the preview draws is the
    /// subject, so viewport drift is not tolerated.
    /// </summary>
    public static readonly EditorComparisonPrompt LodModelPreview = Default with
    {
        TolerateScenePreviewDrift = false,
        RegressionOnWrongLodModelPreview = true,
    };

    /// <summary>The preset of an editor screenshot fixture, for the test that captures it and for the vision gate.</summary>
    public static EditorComparisonPrompt ForFixture(string fixture)
    {
        if (string.Equals(fixture, "ScriptEditor", StringComparison.OrdinalIgnoreCase))
            return ScriptEditor;
        if (string.Equals(fixture, "LodPreview", StringComparison.OrdinalIgnoreCase))
            return LodPreview;
        if (string.Equals(fixture, "LodModelPreview", StringComparison.OrdinalIgnoreCase))
            return LodModelPreview;
        return Default;
    }

    public override string Build(int baselineCount = 1)
    {
        var sb = new StringBuilder(Intro("Stride GameStudio editor UI", baselineCount));
        sb.Append("YES (not a regression):\n");
        AppendIf(sb, TolerateBuildLogTimestamps, "Timestamps / elapsed-time strings / dates in build or output logs.");
        AppendIf(sb, TolerateNuGetAuditWarnings, "NuGet package vulnerability warnings (NU1901-NU1904, \"has a known ... severity vulnerability\") in build or output logs: ignore those lines completely and compare the logs as if they were not there. Advisories get published after the baseline was captured, they are not caused by the change under test.");
        AppendIf(sb, TolerateAssetCounts, "Asset, file, or item counts differ slightly (template content drift between runs).");
        AppendIf(sb, TolerateScenePreviewDrift, "Embedded 3D scene viewport content differs (camera angle, lighting, frame timing — nondeterministic).");
        AppendIf(sb, TolerateFontRasterization, "Sub-pixel font rasterization differences (ClearType, theme variations).");
        AppendIf(sb, TolerateScrollPosition, "Scroll position / first-visible-item differs in lists or trees.");
        AppendIf(sb, TolerateSelectionHighlight, "Selection / hover / focus highlight on a different item.");
        AppendIf(sb, TolerateCodeText, "The literal source-code text in a code/script editor differs — only that it renders as syntax-highlighted C# matters, not the specific code.");
        AppendIf(sb, TolerateSourcePath, "The folder part of the Source file path in the property grid differs.");
        sb.Append("\nNO (real regression):\n");
        AppendIf(sb, RegressionOnBlankPanel, "Panel is blank / black / shows only chrome with no content.");
        AppendIf(sb, RegressionOnExceptionDialog, "An error / exception / crash dialog is visible.");
        AppendIf(sb, RegressionOnBrokenLayout, "Broken layout (panels overlapping, controls clipped, docking glitches, content overflowing chrome).");
        AppendIf(sb, RegressionOnMissingControls, "Missing UI controls (toolbar buttons, menu items, tab headers, treeview nodes).");
        AppendIf(sb, RegressionOnWrongLabels, "Wrong UI text labels (button captions, panel titles, menu item names — not numeric values).");
        AppendIf(sb, RegressionOnBrokenScenePreview, "Embedded scene preview is BROKEN (pink-checker, all-black, distorted, red and blue exchanged, debug-error overlay) — distinct from normal viewport drift.");
        AppendIf(sb, RegressionOnWrongThumbnail, "A rendered asset thumbnail shows another asset's image (a texture tile showing a different texture, a model showing another model), or the right image in clearly other colors (another hue, red and blue exchanged), where the baseline's thumbnail of the same asset name shows its own — compare thumbnails by asset name, since the order of the items may differ.");
        AppendIf(sb, RegressionOnMissingThumbnail, "An asset tile shows the loading placeholder (a dark square with a small grey bar), a spinner or nothing, where the baseline shows a thumbnail for the same asset name. One such tile is enough, and it is not harness timing: the capture waits for the thumbnails.");
        AppendIf(sb, RegressionOnThemeColorShift, "Whole-window color / theme shift (light vs dark theme, wrong accent color throughout).");
        AppendIf(sb, RegressionOnBuildLogErrors, "Build/output log shows error or warning lines (color-coded red/yellow vs the normal info-level color) — but timestamps and elapsed-time numbers in those lines are still tolerated"
            + (TolerateNuGetAuditWarnings ? ", and so are NuGet package vulnerability warnings." : "."));
        AppendIf(sb, RegressionOnMissingSyntaxHighlighting, "A code/script editor shows plain monochrome text with no C# syntax highlighting (keywords, types, strings, comments should appear in distinct theme colors).");
        AppendIf(sb, RegressionOnWrongLodPreview, "The level of detail shown differs from the baseline. In the Asset preview the model is a ball which is red and round at level 0, green and coarser at level 1, blue and very coarse at level 2, and its color must match the \"Drawn: Level n\" readout; with \"Drawn: Culled\" the viewport is empty. The level selector (Auto or a level) and the drawn level must be those of the baseline. A line saying that levels are never drawn appears only if the baseline has it. In the property grid, the rows \"Level 0\", \"Level 1\" and \"Level 2 / Cull size\" under \"LOD levels\" must be present with the baseline's values.");
        AppendIf(sb, RegressionOnWrongLodModelPreview, "The level of detail shown differs from the baseline. In the Asset preview level 0 is a gold ball with bumps and level 1 is a cyan faceted ball (level 2, a pink cube, is not captured), and the shape and color must match the \"Drawn: Level n\" readout. The level selector (Auto or a level) and the drawn level must be those of the baseline. A line saying that levels are never drawn appears only if the baseline has it. In the property grid, the rows \"Level 0\", \"Level 1\" and \"Level 2 (Cull size)\" under \"LOD levels\" must be present and expanded, each showing its Model and Screen size with the baseline's values.");
        sb.Append(OutroWithHint());
        return sb.ToString();
    }
}
