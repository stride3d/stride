// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;
using StbImageNext;
using StbImageNext.Encoders;

namespace Stride.Tests.ScreenshotComparator;

/// <summary>
/// Keeps in a folder the frames that differ the most from their baseline, each as one picture: the baseline on the left and the
/// capture on the right, first the areas that differ, then the whole pictures with these areas framed in red.
/// </summary>
public static partial class WorstPictures
{
    private const int MaxPictures = 2;
    // Whole pictures wider than this are shown at half their size
    private const int MaxWholeWidth = 1300;
    private const int Gap = 16;

    /// <summary>
    /// Adds <paramref name="results"/> to <paramref name="folder"/>, then deletes all but the worst pictures. A file is named
    /// <c>&lt;pixels that differ&gt;-&lt;sample&gt;-&lt;frame&gt;.png</c>; a frame that fails on several graphics APIs is kept once.
    /// </summary>
    public static void Update(string folder, IEnumerable<ComparisonResult> results, string newDir, string baselineDir)
    {
        Directory.CreateDirectory(folder);
        foreach (var result in results)
        {
            var baselinePath = Path.Combine(baselineDir, result.Sample, result.Frame + ".png");
            var capturePath = Path.Combine(newDir, result.Sample, "screenshots", result.Frame + ".png");
            if (!File.Exists(baselinePath) || !File.Exists(capturePath))
                continue;
            var (baseline, capture) = (Picture.Load(baselinePath), Picture.Load(capturePath));
            var difference = capture.CompareTo(baseline);
            // The names come from the artifact of a pull request
            var name = UnsafeCharacters().Replace($"{result.Sample}-{result.Frame}", "_");
            File.WriteAllBytes(Path.Combine(folder, $"{difference.Pixels:D8}-{name}.png"), Draw(baseline, capture, difference.Areas));
        }

        var worst = Directory.GetFiles(folder, "*.png").OrderDescending(StringComparer.Ordinal).ToList();
        var kept = worst.DistinctBy(path => Path.GetFileName(path)[9..]).Take(MaxPictures).ToHashSet();
        foreach (var path in worst.Where(path => !kept.Contains(path)))
            File.Delete(path);
    }

    private static byte[] Draw(Picture baseline, Picture capture, IReadOnlyList<Area> areas)
    {
        // An area that covers most of the picture shows nothing more than the whole picture
        var rows = areas.Where(area => area.Size < baseline.Bounds.Size / 2)
            .Select(area => (Left: baseline.Crop(area), Right: capture.Crop(area)))
            .Append((Left: Whole(baseline, areas), Right: Whole(capture, areas)))
            .ToList();

        var column = rows.Max(row => Math.Max(row.Left.Width, row.Right.Width));
        var width = column * 2 + Gap * 3;
        var height = rows.Sum(row => Math.Max(row.Left.Height, row.Right.Height) + Gap) + Gap;
        var rgb = new byte[width * height * 3];
        Array.Fill(rgb, (byte)128);
        var y = Gap;
        foreach (var (left, right) in rows)
        {
            Copy(left, Gap, y);
            Copy(right, column + Gap * 2, y);
            y += Math.Max(left.Height, right.Height) + Gap;
        }
        return PngEncoder.EncodeToByteArray(rgb, width, height, ColorComponents.RedGreenBlue);

        void Copy((int Width, int Height, byte[] Rgb) part, int x, int y)
        {
            for (var row = 0; row < part.Height; row++)
                part.Rgb.AsSpan(row * part.Width * 3, part.Width * 3).CopyTo(rgb.AsSpan(((y + row) * width + x) * 3));
        }
    }

    private static (int Width, int Height, byte[] Rgb) Whole(Picture picture, IReadOnlyList<Area> areas)
    {
        var (width, height, rgb) = picture.Crop(picture.Bounds);
        foreach (var area in areas)
            DrawFrame(area);
        if (width <= MaxWholeWidth)
            return (width, height, rgb);

        var half = new byte[width / 2 * (height / 2) * 3];
        for (var y = 0; y < height / 2; y++)
        {
            for (var i = 0; i < width / 2 * 3; i++)
            {
                var source = y * 2 * width * 3 + i / 3 * 6 + i % 3;
                half[y * (width / 2) * 3 + i] = (byte)((rgb[source] + rgb[source + 3] + rgb[source + width * 3] + rgb[source + width * 3 + 3]) / 4);
            }
        }
        return (width / 2, height / 2, half);

        void DrawFrame(Area area)
        {
            const int Distance = 6, Thickness = 4;
            for (var y = Math.Max(0, area.Top - Distance - Thickness); y <= Math.Min(height - 1, area.Bottom + Distance + Thickness); y++)
            {
                for (var x = Math.Max(0, area.Left - Distance - Thickness); x <= Math.Min(width - 1, area.Right + Distance + Thickness); x++)
                {
                    if (x >= area.Left - Distance && x <= area.Right + Distance && y >= area.Top - Distance && y <= area.Bottom + Distance)
                        continue;
                    var i = (y * width + x) * 3;
                    (rgb[i], rgb[i + 1], rgb[i + 2]) = (255, 0, 0);
                }
            }
        }
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacters();
}
