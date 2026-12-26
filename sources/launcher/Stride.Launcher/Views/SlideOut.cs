// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;

namespace Stride.Launcher.Views;

/// <summary>
/// A panel that slides in from the right side of its place when it opens, and out of it when it closes. It is clipped to its
/// place, so a closed panel shows nowhere, whatever is beside that place.
/// </summary>
public sealed class SlideOut : Decorator
{
    /// <summary>Defines the <see cref="IsOpen"/> property.</summary>
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<SlideOut, bool>(nameof(IsOpen));

    // How far the panel is out, as a fraction of its width (0 open, 1 closed), so that it stays out at any window size
    private static readonly StyledProperty<double> ClosedFractionProperty = AvaloniaProperty.Register<SlideOut, double>("ClosedFraction", 1.0);

    static SlideOut()
    {
        AffectsArrange<SlideOut>(ClosedFractionProperty);
    }

    public SlideOut()
    {
        ClipToBounds = true;
        Transitions = [new DoubleTransition { Property = ClosedFractionProperty, Duration = TimeSpan.FromSeconds(0.5), Easing = new CubicEaseInOut() }];
    }

    /// <summary>Gets or sets whether the panel is in view.</summary>
    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
            SetValue(ClosedFractionProperty, IsOpen ? 0.0 : 1.0);
    }

    // Slides by layout, not with a RenderTransform: only a layout pass updates the effective viewport, which the release notes
    // use to load the images in view.
    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(new Point(GetValue(ClosedFractionProperty) * finalSize.Width, 0), finalSize));
        return finalSize;
    }
}
