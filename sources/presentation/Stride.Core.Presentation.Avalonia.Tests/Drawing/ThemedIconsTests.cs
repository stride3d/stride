// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Stride.Core.Presentation.Avalonia.Drawing;

namespace Stride.Core.Presentation.Avalonia.Tests.Drawing;

public sealed class ThemedIconsTests
{
    [AvaloniaFact]
    public void AnIconFollowsTheThemeVariantOfItsWindow()
    {
        ThemedIcons.Enable();
        var image = new Image { Source = Icon(0x42) };
        var window = new Window { RequestedThemeVariant = ThemeVariant.Dark, Content = image };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // On the dark theme, the dark lines of the icon turn light, also for the next icon of the image
        AssertLinesAreLight(image);
        var icon = Icon(0x20);
        image.Source = icon;
        AssertLinesAreLight(image);

        // Back on the light theme, the icon shows as drawn
        window.RequestedThemeVariant = ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(icon, image.Source);
        window.Close();
    }

    private static DrawingImage Icon(byte gray) => new(new GeometryDrawing
    {
        Brush = new ImmutableSolidColorBrush(Color.FromRgb(gray, gray, gray)),
        Geometry = new RectangleGeometry(new Rect(0, 0, 16, 16)),
    });

    private static void AssertLinesAreLight(Image image)
    {
        var shown = Assert.IsType<DrawingImage>(image.Source);
        var line = Assert.IsAssignableFrom<ISolidColorBrush>(Assert.IsType<GeometryDrawing>(shown.Drawing).Brush);
        Assert.True(line.Color.ToHsl().L > 0.5, $"the lines are {line.Color}");
    }
}
