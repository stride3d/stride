// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using MediaDrawing = Avalonia.Media.Drawing;

namespace Stride.Core.Presentation.Avalonia.Drawing;

/// <summary>
/// Shows the vector icons, drawn for a light background, with converted colors where the theme variant is dark.
/// </summary>
public static class ThemedIcons
{
    // The panels of the dark theme
    private static readonly double DarkBackgroundLuminosity = Color.FromRgb(16, 16, 17).ToHsl().L;

    private static readonly ConditionalWeakTable<MediaDrawing, MediaDrawing> DarkDrawings = [];
    // Shown over the source of each image, which keeps its own value and binding
    private static readonly ConditionalWeakTable<Image, IDisposable> ShownSources = [];
    private static bool enabled;
    // Showing or removing a converted source changes the source of the image again; no lock: UI thread only
    private static bool updating;

    /// <summary>
    /// Converts the icons of every <see cref="Image"/> whose source is a <see cref="DrawingImage"/>, from now on.
    /// </summary>
    public static void Enable()
    {
        if (enabled)
            return;
        enabled = true;
        Image.SourceProperty.Changed.AddClassHandler<Image>((image, _) => Update(image));
        ThemeVariantScope.ActualThemeVariantProperty.Changed.AddClassHandler<Image>((image, _) => Update(image));
    }

    private static void Update(Image image)
    {
        if (updating)
            return;
        updating = true;
        try
        {
            // The converted source shows at the priority of an animation, over the base value
            var source = image.GetBaseValue(Image.SourceProperty);
            var shown = source.HasValue && source.Value is DrawingImage { Drawing: { } drawing } && IsDark(image.ActualThemeVariant)
                ? new DrawingImage(DarkDrawings.GetValue(drawing, ToDark))
                : null;
            if (ShownSources.TryGetValue(image, out var previous))
            {
                ShownSources.Remove(image);
                previous.Dispose();
            }
            if (shown is not null && image.SetValue(Image.SourceProperty, shown, BindingPriority.Animation) is { } disposable)
                ShownSources.Add(image, disposable);
        }
        finally
        {
            updating = false;
        }
    }

    private static bool IsDark(ThemeVariant? variant)
    {
        for (; variant is not null; variant = variant.InheritVariant)
        {
            if (variant == ThemeVariant.Dark)
                return true;
            if (variant == ThemeVariant.Light)
                return false;
        }
        return false;
    }

    private static MediaDrawing ToDark(MediaDrawing drawing)
    {
        switch (drawing)
        {
            case GeometryDrawing geometry:
                return new GeometryDrawing
                {
                    Geometry = geometry.Geometry,
                    Brush = ToDark(geometry.Brush),
                    Pen = geometry.Pen is { } pen
                        ? new ImmutablePen(ToDark(pen.Brush)?.ToImmutable(), pen.Thickness, pen.DashStyle?.ToImmutable(), pen.LineCap, pen.LineJoin, pen.MiterLimit)
                        : null,
                };
            case DrawingGroup group:
                var darkGroup = new DrawingGroup
                {
                    Opacity = group.Opacity,
                    Transform = group.Transform,
                    ClipGeometry = group.ClipGeometry,
                    OpacityMask = group.OpacityMask,
                };
                foreach (var child in group.Children)
                    darkGroup.Children.Add(ToDark(child));
                return darkGroup;
            default:
                return drawing;
        }
    }

    private static IBrush? ToDark(IBrush? brush)
    {
        if (brush is not ISolidColorBrush solid)
            return brush;
        var hsl = solid.Color.ToHsl();
        var color = HslColor.ToRgb(hsl.H, hsl.S, ToDarkLuminosity(hsl), hsl.A);
        return new ImmutableSolidColorBrush(color, solid.Opacity);
    }

    // As Visual Studio converts its icons: the light halo turns dark, the dark lines turn light, the saturated colors stay
    private static double ToDarkLuminosity(HslColor hsl)
    {
        var background = DarkBackgroundLuminosity;
        var luminosity = hsl.L;
        if (luminosity >= 82.0 / 85.0)
            return background * (luminosity - 1.0) / (-3.0 / 85.0);
        var grayness = hsl.S >= 0.2 ? (hsl.S <= 0.3 ? 1.0 - (hsl.S - 0.2) / 0.1 : 0.0) : 1.0;
        var weight = Math.Max(Math.Min(1.0, Math.Abs(hsl.H - 37.0) / 20.0), grayness);
        var target = ((background - 1.0) * 0.66 / (82.0 / 85.0) + 1.0) * weight + 0.66 * (1.0 - weight);
        if (luminosity < 0.66)
            return (target - 1.0) / 0.66 * luminosity + 1.0;
        return (target - background) / (-259.0 / 850.0) * (luminosity - 82.0 / 85.0) + background;
    }
}
