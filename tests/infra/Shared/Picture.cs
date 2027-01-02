// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using StbImageNext;
using StbImageNext.Encoders;

namespace Stride.Tests;

/// <summary>
/// A picture of an editor window, compared the same way with a baseline of another system: the text is smoothed with colors on Windows
/// and Linux, and in gray on macOS, so averages of neighbor pixels are compared, the brightness apart from the color.
/// </summary>
internal sealed class Picture
{
    // In good pictures of another system, at most 4 pixels are over the first limits, and none over the second ones. A small icon
    // that goes missing gives 47 and more, one that loses its color 46.
    private const int BrightnessRadius = 2, BrightnessTolerance = 30, MaxBrightnessPixels = 30;
    private const int ColorRadius = 6, ColorTolerance = 20, MaxColorPixels = 20;

    // Pixels that differ within this distance of each other belong to one area
    private const int AreaTile = 32, MaxAreas = 4;

    private readonly byte[] rgb;
    private readonly int width;
    private readonly int height;
    private readonly int[] brightness;
    private readonly int[] redGreen;
    private readonly int[] blueGreen;

    private Picture(int width, int height, byte[] rgb)
    {
        this.width = width;
        this.height = height;
        this.rgb = rgb;
        brightness = Average(i => (rgb[i] * 299 + rgb[i + 1] * 587 + rgb[i + 2] * 114) / 1000, BrightnessRadius);
        redGreen = Average(i => rgb[i] - rgb[i + 1], ColorRadius);
        blueGreen = Average(i => rgb[i + 2] - rgb[i + 1], ColorRadius);
    }

    /// <summary>The whole picture.</summary>
    public Area Bounds => new(0, 0, width - 1, height - 1);

    public static Picture Load(string path)
    {
        using var stream = File.OpenRead(path);
        var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlue);
        return new Picture(image.Width, image.Height, image.Data);
    }

    public Difference CompareTo(Picture other)
    {
        if (width != other.width || height != other.height)
            return new Difference(false, $"the size is {width}x{height} instead of {other.width}x{other.height}", width * height, []);

        int pixels = 0, brightnessPixels = 0, colorPixels = 0;
        var tiles = new Dictionary<(int X, int Y), Area>();
        for (var i = 0; i < brightness.Length; i++)
        {
            var isBrightness = Math.Abs(brightness[i] - other.brightness[i]) > BrightnessTolerance;
            var isColor = Math.Abs(redGreen[i] - other.redGreen[i]) > ColorTolerance || Math.Abs(blueGreen[i] - other.blueGreen[i]) > ColorTolerance;
            if (!isBrightness && !isColor)
                continue;
            pixels++;
            if (isBrightness)
                brightnessPixels++;
            if (isColor)
                colorPixels++;
            var (y, x) = Math.DivRem(i, width);
            var tile = (x / AreaTile, y / AreaTile);
            var pixel = new Area(x, y, x, y);
            tiles[tile] = tiles.TryGetValue(tile, out var area) ? area.Union(pixel) : pixel;
        }
        var areas = Group(tiles);
        var where = areas.Count > 0 ? $", within {areas.Aggregate((a, b) => a.Union(b))}" : "";
        return new Difference(brightnessPixels <= MaxBrightnessPixels && colorPixels <= MaxColorPixels,
            $"{brightnessPixels} pixels differ in brightness (at most {MaxBrightnessPixels}), {colorPixels} in color (at most {MaxColorPixels}){where}", pixels, areas);
    }

    /// <summary>Encodes a part of the picture as a PNG, with a margin around it, and enlarged when it is small.</summary>
    public byte[] EncodePng(Area area)
    {
        var (partWidth, partHeight, part) = Crop(area);
        return PngEncoder.EncodeToByteArray(part, partWidth, partHeight, ColorComponents.RedGreenBlue);
    }

    /// <summary>Copies the pixels (3 bytes each) that <see cref="EncodePng"/> encodes.</summary>
    public (int Width, int Height, byte[] Rgb) Crop(Area area)
    {
        const int Margin = 40, SmallSize = 500, MaxScale = 4;
        var (left, top) = (Math.Max(0, area.Left - Margin), Math.Max(0, area.Top - Margin));
        var (right, bottom) = (Math.Min(width - 1, area.Right + Margin), Math.Min(height - 1, area.Bottom + Margin));
        var scale = Math.Clamp(SmallSize / Math.Max(right - left + 1, bottom - top + 1), 1, MaxScale);
        var (partWidth, partHeight) = ((right - left + 1) * scale, (bottom - top + 1) * scale);
        var part = new byte[partWidth * partHeight * 3];
        for (var y = 0; y < partHeight; y++)
        {
            for (var x = 0; x < partWidth; x++)
                rgb.AsSpan(((top + y / scale) * width + left + x / scale) * 3, 3).CopyTo(part.AsSpan((y * partWidth + x) * 3));
        }
        return (partWidth, partHeight, part);
    }

    /// <summary>
    /// Joins neighbor tiles into areas, then the areas whose union adds the least, down to <see cref="MaxAreas"/>: every pixel that
    /// differs stays in one of them.
    /// </summary>
    private static List<Area> Group(Dictionary<(int X, int Y), Area> tiles)
    {
        var areas = new List<Area>();
        var toVisit = new Stack<(int X, int Y)>();
        while (tiles.Count > 0)
        {
            var (first, area) = tiles.First();
            tiles.Remove(first);
            toVisit.Push(first);
            while (toVisit.TryPop(out var tile))
            {
                for (var y = tile.Y - 1; y <= tile.Y + 1; y++)
                {
                    for (var x = tile.X - 1; x <= tile.X + 1; x++)
                    {
                        if (!tiles.Remove((x, y), out var neighbor))
                            continue;
                        area = area.Union(neighbor);
                        toVisit.Push((x, y));
                    }
                }
            }
            areas.Add(area);
        }
        while (areas.Count > MaxAreas)
        {
            var (a, b) = (from i in Enumerable.Range(0, areas.Count)
                          from j in Enumerable.Range(0, i)
                          select (areas[i], areas[j])).MinBy(x => x.Item1.Union(x.Item2).Size - x.Item1.Size - x.Item2.Size);
            areas.Remove(a);
            areas.Remove(b);
            areas.Add(a.Union(b));
        }
        return areas;
    }

    /// <summary>
    /// The averages of a value of each pixel over the square around it; the pixels of the border repeat outside of the picture.
    /// </summary>
    private int[] Average(Func<int, int> valueAt, int radius)
    {
        var size = 2 * radius + 1;
        var rows = new int[width * height];
        for (var y = 0; y < height; y++)
        {
            int Value(int x) => valueAt((y * width + Math.Clamp(x, 0, width - 1)) * 3);
            var sum = 0;
            for (var x = -radius; x <= radius; x++)
                sum += Value(x);
            for (var x = 0; x < width; x++)
            {
                rows[y * width + x] = sum;
                sum += Value(x + radius + 1) - Value(x - radius);
            }
        }
        var result = new int[width * height];
        for (var x = 0; x < width; x++)
        {
            int Row(int y) => rows[Math.Clamp(y, 0, height - 1) * width + x];
            var sum = 0;
            for (var y = -radius; y <= radius; y++)
                sum += Row(y);
            for (var y = 0; y < height; y++)
            {
                result[y * width + x] = sum / (size * size);
                sum += Row(y + radius + 1) - Row(y - radius);
            }
        }
        return result;
    }
}

/// <param name="IsMatch">Whether the pictures show the same.</param>
/// <param name="Description">What differs, and where.</param>
/// <param name="Pixels">How many pixels differ: all of them when the sizes do.</param>
/// <param name="Areas">The parts that differ; none when the sizes differ.</param>
internal sealed record Difference(bool IsMatch, string Description, int Pixels, IReadOnlyList<Area> Areas)
{
    public override string ToString() => Description;
}

/// <summary>A part of a picture; the right and bottom pixels belong to it.</summary>
internal readonly record struct Area(int Left, int Top, int Right, int Bottom)
{
    public long Size => (long)(Right - Left + 1) * (Bottom - Top + 1);

    public Area Union(Area other)
        => new(Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    public override string ToString() => $"x {Left}-{Right}, y {Top}-{Bottom}";
}
