// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;

namespace Stride.Tests.ScreenshotComparator;

/// <summary>
/// Prompt of the sample screenshot tests, for in-game (rendered scene) captures: a YES / NO question, tolerant because the games
/// move and some have random content. <see cref="Default"/> carries the curated preset; bare <c>new()</c> is a blank slate. Tweak
/// via <c>GameplayComparisonPrompt.Default with { ... }</c>.
/// </summary>
public sealed record GameplayComparisonPrompt
{
    /// <summary>Optional per-frame guidance appended to the prompt (e.g. "exact pose phase varies between runs").</summary>
    public string? ExtraHint { get; init; }

    // Tolerances — sources of false-positive drift between runs.
    public bool TolerateHudValues { get; init; }
    public bool ToleratePoseAndCameraAngle { get; init; }
    public bool TolerateAnimationPhase { get; init; }
    public bool TolerateParticleAndPostFxNoise { get; init; }

    // Regression triggers — visible differences that ARE a real regression.
    public bool RegressionOnColorShift { get; init; }
    public bool RegressionOnMissingGeometry { get; init; }
    public bool RegressionOnMissingTextures { get; init; }
    public bool RegressionOnMissingPostProcess { get; init; }
    public bool RegressionOnUiPageChange { get; init; }
    public bool RegressionOnWrongScene { get; init; }

    /// <summary>Curated preset for sample screenshot tests.</summary>
    public static readonly GameplayComparisonPrompt Default = new()
    {
        TolerateHudValues = true,
        ToleratePoseAndCameraAngle = true,
        TolerateAnimationPhase = true,
        TolerateParticleAndPostFxNoise = true,
        RegressionOnColorShift = true,
        RegressionOnMissingGeometry = true,
        RegressionOnMissingTextures = true,
        RegressionOnMissingPostProcess = true,
        RegressionOnUiPageChange = true,
        RegressionOnWrongScene = true,
    };

    /// <summary>
    /// Composes the full prompt sent to Claude vision. <paramref name="baselineCount"/> &gt; 1 reframes
    /// the comparison as "is the capture consistent with the variance shown across N baselines?".
    /// </summary>
    public string Build(int baselineCount = 1)
    {
        var sb = new StringBuilder(Intro(baselineCount));
        sb.Append("YES (not a regression):\n");
        AppendIf(sb, TolerateHudValues, "HUD numeric values differ (ammo, score, timer, FPS, health). Gameplay state.");
        AppendIf(sb, ToleratePoseAndCameraAngle, "Character / weapon / camera pose, aim angle, hand-bob phase differs. Animation phase.");
        AppendIf(sb, TolerateAnimationPhase, "Animation phase / IK / skinning state differs.");
        AppendIf(sb, TolerateParticleAndPostFxNoise, "Particle / smoke / fire / cloth / water / lighting / post-process noise differs.");
        sb.Append("\nNO (real regression):\n");
        AppendIf(sb, RegressionOnColorShift, "Whole-frame color / gamma / brightness shift (capture noticeably darker, washed-out, wrong sRGB encoding), or hues changed across the frame (red and blue exchanged: orange surfaces turned blue and blue ones orange). Lighting noise changes brightness in places, never the hue of the materials.");
        AppendIf(sb, RegressionOnMissingGeometry, "Missing or corrupt geometry (broken meshes, distorted models, holes).");
        AppendIf(sb, RegressionOnMissingTextures, "Missing or wrong textures (pink/purple checkerboard, all-black surfaces, wrong materials).");
        AppendIf(sb, RegressionOnMissingPostProcess, "Missing post-process pass (no bloom / shadow / SSAO / tonemapping where baseline has them).");
        AppendIf(sb, RegressionOnUiPageChange, "Different UI page, missing UI elements, wrong UI text labels (label text, not numeric values).");
        AppendIf(sb, RegressionOnWrongScene, "Wrong scene entirely (different level, camera angle differs by 90°+, missing major objects).");
        sb.Append(OutroWithHint());
        return sb.ToString();
    }

    /// <summary>One-line opener describing the comparison and its tolerance bias.</summary>
    private static string Intro(int baselineCount) =>
        baselineCount <= 1
            ? "Compare these two Stride engine screenshots — BASELINE (expected) vs CAPTURE (this run). " +
              "Both came from the same code; visible differences are typically harness-timing nondeterminism, " +
              "NOT a regression. Be tolerant.\n\n"
            : $"Compare CAPTURE against {baselineCount} Stride engine BASELINES that show the acceptable variance " +
              "for this frame. The capture is acceptable if its content falls within the range of variation " +
              "demonstrated by the baselines (it does not have to match any single baseline exactly). Flag a " +
              "regression only when the capture exhibits a quality / structural problem that NONE of the " +
              "baselines show.\n\n";

    /// <summary>Optional per-frame hint, then how to fill the answer: the differences first, then the verdict.</summary>
    private string OutroWithHint() =>
        (string.IsNullOrEmpty(ExtraHint) ? "" : "\nFrame context: " + ExtraHint + "\n")
        + "\nFirst list the visible differences in \"differences\", each in a short line with the rule above that covers it. "
        + "Then give \"verdict\", YES or NO, and \"reason\", in one line. "
        + "Answer NO only for a difference that matches a NO rule and that no YES rule covers.";

    /// <summary>Appends "- {line}\n" to <paramref name="sb"/> when <paramref name="flag"/> is true.</summary>
    private static void AppendIf(StringBuilder sb, bool flag, string line)
    {
        if (flag) sb.Append("- ").Append(line).Append('\n');
    }
}
