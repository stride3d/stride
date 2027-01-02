// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using StbImageNext;

namespace Stride.Tests.ScreenshotComparator;

/// <summary>
/// Screenshot comparator. Reads new captures and matching baselines, compares each pair with LPIPS-AlexNet (via ONNX Runtime)
/// or pixel by pixel (<see cref="Picture"/>), and returns one <see cref="ComparisonResult"/> per <c>(sample, frame)</c>
/// pair with the distance and a coarse status (<c>ok</c> / <c>drift</c> / <c>new</c> / <c>missing</c>).
///
/// Layout assumed:
///   newDir       &lt;dir&gt;/&lt;sample&gt;/screenshots/&lt;frame&gt;.png
///   baselineDir  &lt;dir&gt;/&lt;sample&gt;/&lt;frame&gt;.png
/// </summary>
public static class ScreenshotComparator
{
    /// <summary>The LPIPS threshold of the frames whose done.json gives none.</summary>
    private const float DefaultThreshold = 0.05f;

    /// <summary>LPIPS canonical eval resolution.</summary>
    private const int InputSize = 256;

    /// <summary>How many vision checks run at the same time.</summary>
    private const int VisionParallelism = 8;

    /// <summary>
    /// Compare every <paramref name="newDir"/>/&lt;sample&gt;/screenshots/&lt;frame&gt;.png against the matching
    /// baseline. <paramref name="sampleFilter"/> restricts to one sample by name.
    /// <paramref name="isEditor"/> is for the pictures of Game Studio: a pixel comparison replaces LPIPS and its thresholds, and
    /// <see cref="EditorPictureJudge"/> the question about the samples.
    /// </summary>
    public static List<ComparisonResult> Compare(string newDir, string baselineDir, string? sampleFilter = null, bool deferWhenVisionUnavailable = false, bool isEditor = false)
    {
        // The project copies the model to the output of the tests that reference it
        var modelPath = Path.Combine(AppContext.BaseDirectory, "models", "lpips_alex.onnx");
        if (!isEditor && !File.Exists(modelPath))
            throw new FileNotFoundException($"LPIPS model not found at {modelPath}", modelPath);

        using var session = isEditor ? null : new InferenceSession(modelPath, new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL });

        var results = new List<ComparisonResult>();
        var visionFrames = new List<VisionFrame>();
        if (!Directory.Exists(newDir))
            throw new DirectoryNotFoundException($"--new dir not found: {newDir}");

        foreach (var sampleDir in Directory.EnumerateDirectories(newDir))
        {
            var sample = Path.GetFileName(sampleDir);
            if (sampleFilter is not null && !string.Equals(sample, sampleFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            var screenshotsDir = Path.Combine(sampleDir, "screenshots");
            if (!Directory.Exists(screenshotsDir))
                continue;

            // Per-frame metadata emitted by the harness in done.json (threshold + optional Claude
            // fallback). Falls back to DefaultThreshold for samples whose harness predates the schema.
            var perFrameMetadata = LoadPerFrameMetadata(Path.Combine(sampleDir, "done.json"));

            foreach (var newPng in Directory.EnumerateFiles(screenshotsDir, "*.png"))
            {
                var frame = Path.GetFileNameWithoutExtension(newPng);
                var baselines = FindBaselineVariants(Path.Combine(baselineDir, sample), frame);
                perFrameMetadata.TryGetValue(frame, out var meta);
                var frameThreshold = meta.Threshold ?? DefaultThreshold;

                if (baselines.Count == 0)
                {
                    results.Add(new ComparisonResult(sample, frame, null, frameThreshold, "new", "no baseline yet"));
                    continue;
                }

                // Multi-baseline: captures only need to align with ONE of the curated acceptable variants to pass.
                float? distance = null;
                bool isMatch;
                string drift;
                IReadOnlyList<Area> areas = [];
                try
                {
                    if (session is null)
                    {
                        var picture = Picture.Load(newPng);
                        var differences = baselines.Select(b => picture.CompareTo(Picture.Load(b))).ToList();
                        var closest = differences.Find(x => x.IsMatch) ?? differences[0];
                        isMatch = closest.IsMatch;
                        drift = closest.Description;
                        areas = closest.Areas;
                    }
                    else
                    {
                        distance = baselines.Min(b => ComputeLpips(session, b, newPng));
                        isMatch = distance < frameThreshold;
                        drift = "lpips drift";
                    }
                }
                catch (Exception ex)
                {
                    results.Add(new ComparisonResult(sample, frame, null, frameThreshold, "error", ex.Message));
                    continue;
                }

                if (isMatch)
                {
                    results.Add(new ComparisonResult(sample, frame, distance, frameThreshold, "ok", null));
                    continue;
                }

                if (meta.ClaudeFallbackEnabled)
                {
                    // No key in this run (typical on fork PRs, where secrets aren't exposed). Defer
                    // instead of failing closed: a trusted gate re-runs the comparison with the key.
                    if (deferWhenVisionUnavailable && string.IsNullOrEmpty(ClaudeVisionFallback.ApiKey))
                    {
                        results.Add(new ComparisonResult(sample, frame, distance, frameThreshold, "deferred",
                            $"{drift} (vs {baselines.Count} baseline(s)); vision verdict deferred — no {ClaudeVisionFallback.ApiKeyVariables} in this run"));
                        continue;
                    }

                    visionFrames.Add(new(sample, frame, distance, frameThreshold, drift, baselines.Count, isEditor
                        ? () => EditorPictureJudge.Judge(baselines[0], newPng, areas)
                        : () => ClaudeVisionFallback.Compare(baselines, newPng, GameplayComparisonPrompt.Default with { ExtraHint = meta.ClaudeFallbackHint })));
                    continue;
                }

                results.Add(new ComparisonResult(sample, frame, distance, frameThreshold, "drift", drift));
            }
        }

        // Each vision check waits seconds on the network: ask them in parallel
        var verdicts = new ClaudeVisionFallback.Verdict[visionFrames.Count];
        Parallel.For(0, visionFrames.Count, new ParallelOptions { MaxDegreeOfParallelism = VisionParallelism },
            i => verdicts[i] = visionFrames[i].Judge());
        for (var i = 0; i < visionFrames.Count; i++)
        {
            var (sample, frame, distance, threshold, drift, baselineCount, _) = visionFrames[i];
            var verdict = verdicts[i];
            var detail = $"{drift} (vs {baselineCount} baseline(s)); claude: {verdict.Reason}";
            results.Add(new ComparisonResult(sample, frame, distance, threshold, verdict.Pass ? "ok-via-claude" : "drift", detail, verdict.Reason));
        }

        // Walk baselines that have no matching new capture (missing — capture probably failed).
        // Variant files like "main.dark-scene.png" share the same frame name "main", so collapse
        // them to a set of unique frame names before checking the capture dir.
        if (Directory.Exists(baselineDir))
        {
            foreach (var sampleDir in Directory.EnumerateDirectories(baselineDir))
            {
                var sample = Path.GetFileName(sampleDir);
                if (sampleFilter is not null && !string.Equals(sample, sampleFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                var frames = Directory.EnumerateFiles(sampleDir, "*.png")
                    .Select(p => Path.GetFileNameWithoutExtension(p).Split('.')[0])
                    .Distinct(StringComparer.Ordinal);
                foreach (var frame in frames)
                {
                    var newPng = Path.Combine(newDir, sample, "screenshots", frame + ".png");
                    if (File.Exists(newPng))
                        continue;
                    results.Add(new ComparisonResult(sample, frame, null, DefaultThreshold, "missing", "no capture for this baseline"));
                }
            }
        }

        results.Sort((a, b) =>
        {
            var c = string.Compare(a.Sample, b.Sample, StringComparison.Ordinal);
            return c != 0 ? c : string.Compare(a.Frame, b.Frame, StringComparison.Ordinal);
        });
        return results;
    }

    /// <summary>
    /// Returns the set of acceptable baselines for <paramref name="frame"/> in <paramref name="sampleDir"/>:
    /// the canonical <c>frame.png</c> plus any variants named <c>frame.&lt;tag&gt;.png</c>. Empty list if
    /// the sample directory or no matching files exist.
    /// </summary>
    private static List<string> FindBaselineVariants(string sampleDir, string frame)
    {
        var list = new List<string>();
        if (!Directory.Exists(sampleDir)) return list;
        var canonical = Path.Combine(sampleDir, frame + ".png");
        if (File.Exists(canonical)) list.Add(canonical);
        // <frame>.<anything>.png — Win32 glob treats the last "." segment as the extension.
        foreach (var f in Directory.EnumerateFiles(sampleDir, frame + ".*.png"))
            list.Add(f);
        return list;
    }

    private static float ComputeLpips(InferenceSession session, string pathA, string pathB)
    {
        var tensorA = ToTensor(pathA);
        var tensorB = ToTensor(pathB);

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("a", tensorA),
            NamedOnnxValue.CreateFromTensor("b", tensorB),
        };

        using var results = session.Run(inputs);
        var distance = ((DenseTensor<float>)results[0].Value)[0];
        if (!float.IsFinite(distance))
            throw new InvalidOperationException($"LPIPS against {Path.GetFileName(pathA)} is {distance}");
        return distance;
    }

    /// <summary>PNG image → NCHW float32 in [-1, 1], matching the preprocessing the lpips Python lib does.</summary>
    private static DenseTensor<float> ToTensor(string path)
    {
        using var stream = File.OpenRead(path);
        var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlue);
        var data = BicubicResize.Rgb24ToTensorData(image.Data, image.Width, image.Height, InputSize, InputSize);
        return new DenseTensor<float>(data, [1, 3, InputSize, InputSize]);
    }

    /// <summary>
    /// Reads <c>done.json</c> for one sample and returns a frame-name → threshold map. The harness
    /// emits <c>screenshots: [{name, threshold}]</c>; older runs may have <c>screenshots: [string]</c>
    /// in which case we return an empty map and let the caller fall back to the default threshold.
    /// </summary>
    private static Dictionary<string, FrameMetadata> LoadPerFrameMetadata(string donePath)
    {
        var result = new Dictionary<string, FrameMetadata>(StringComparer.Ordinal);
        if (!File.Exists(donePath))
            return result;
        try
        {
            using var stream = File.OpenRead(donePath);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("screenshots", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("Name", out var nameEl) && !entry.TryGetProperty("name", out nameEl)) continue;
                var name = nameEl.GetString();
                if (name is null) continue;
                float? threshold = null;
                if (entry.TryGetProperty("Threshold", out var thrEl) || entry.TryGetProperty("threshold", out thrEl))
                {
                    if (thrEl.ValueKind == JsonValueKind.Number)
                        threshold = thrEl.GetSingle();
                }
                // ClaudeFallback: null absent / true (generic prompt) / string (extra guidance).
                bool fallbackEnabled = false;
                string? fallbackHint = null;
                if (entry.TryGetProperty("ClaudeFallback", out var fbEl) || entry.TryGetProperty("claudeFallback", out fbEl))
                {
                    if (fbEl.ValueKind == JsonValueKind.True) fallbackEnabled = true;
                    else if (fbEl.ValueKind == JsonValueKind.String) { fallbackEnabled = true; fallbackHint = fbEl.GetString(); }
                }
                result[name] = new FrameMetadata(threshold, fallbackEnabled, fallbackHint);
            }
        }
        catch
        {
            // Malformed done.json — fall back to default threshold for everything in this sample.
        }
        return result;
    }

    private readonly record struct FrameMetadata(float? Threshold, bool ClaudeFallbackEnabled, string? ClaudeFallbackHint);

    private readonly record struct VisionFrame(string Sample, string Frame, float? Distance, float Threshold, string Drift, int BaselineCount, Func<ClaudeVisionFallback.Verdict> Judge);
}

/// <summary>One row per (sample, frame) compared. <see cref="Lpips"/> is null for status="new" / "missing" / "error", and
/// when the pixels were compared: <see cref="Detail"/> says how many differ.
/// <see cref="VisionReason"/> is the vision model's own reason, when it judged the frame (also part of <see cref="Detail"/>).</summary>
public sealed record ComparisonResult(string Sample, string Frame, float? Lpips, float Threshold, string Status, string? Detail, string? VisionReason = null);
