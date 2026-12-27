// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using StbImageNext;

namespace Stride.Editor.Avalonia.ScreenshotTests;

/// <summary>
/// A picture of a window, compared the same way with a baseline of another system: the text is smoothed with colors on Windows
/// and Linux, and in gray on macOS, so averages of neighbor pixels are compared, the brightness apart from the color.
/// </summary>
internal sealed class Picture
{
    // In good pictures of another system, at most 6 pixels are over the first limits, and none over the second ones. An icon
    // that goes missing gives 90 and more, a small icon that loses its color 46.
    private const int BrightnessRadius = 2, BrightnessTolerance = 24, MaxBrightnessPixels = 30;
    private const int ColorRadius = 6, ColorTolerance = 20, MaxColorPixels = 20;

    private readonly int width;
    private readonly int height;
    private readonly int[] brightness;
    private readonly int[] redGreen;
    private readonly int[] blueGreen;

    private Picture(int width, int height, byte[] rgb)
    {
        this.width = width;
        this.height = height;
        brightness = Average(i => (rgb[i] * 299 + rgb[i + 1] * 587 + rgb[i + 2] * 114) / 1000, BrightnessRadius);
        redGreen = Average(i => rgb[i] - rgb[i + 1], ColorRadius);
        blueGreen = Average(i => rgb[i + 2] - rgb[i + 1], ColorRadius);
    }

    public static Picture Load(string path)
    {
        using var stream = File.OpenRead(path);
        var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlue);
        return new Picture(image.Width, image.Height, image.Data);
    }

    public Difference CompareTo(Picture other)
    {
        if (width != other.width || height != other.height)
            return new Difference(false, $"the size is {width}x{height} instead of {other.width}x{other.height}");

        int brightnessPixels = 0, colorPixels = 0;
        int left = width, top = height, right = 0, bottom = 0;
        for (var i = 0; i < brightness.Length; i++)
        {
            var isBrightness = Math.Abs(brightness[i] - other.brightness[i]) > BrightnessTolerance;
            var isColor = Math.Abs(redGreen[i] - other.redGreen[i]) > ColorTolerance || Math.Abs(blueGreen[i] - other.blueGreen[i]) > ColorTolerance;
            if (!isBrightness && !isColor)
                continue;
            if (isBrightness)
                brightnessPixels++;
            if (isColor)
                colorPixels++;
            var (y, x) = Math.DivRem(i, width);
            (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
        }
        var where = brightnessPixels + colorPixels > 0 ? $", within x {left}-{right}, y {top}-{bottom}" : "";
        return new Difference(brightnessPixels <= MaxBrightnessPixels && colorPixels <= MaxColorPixels,
            $"{brightnessPixels} pixels differ in brightness (at most {MaxBrightnessPixels}), {colorPixels} in color (at most {MaxColorPixels}){where}");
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
internal sealed record Difference(bool IsMatch, string Description)
{
    public override string ToString() => Description;
}
