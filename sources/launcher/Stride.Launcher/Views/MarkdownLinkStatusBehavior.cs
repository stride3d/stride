// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;
using MarkView.Avalonia;

namespace Stride.Launcher.Views;

/// <summary>Shows the address of the link under the mouse in a <see cref="MarkdownViewer"/>, in a status bar as a web browser does.</summary>
public sealed class MarkdownLinkStatusBehavior : Behavior<MarkdownViewer>
{
    /// <summary>Defines the <see cref="StatusTarget"/> property.</summary>
    public static readonly StyledProperty<string?> StatusTargetProperty =
        AvaloniaProperty.Register<MarkdownLinkStatusBehavior, string?>(nameof(StatusTarget), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Defines the <see cref="DefaultValue"/> property.</summary>
    public static readonly StyledProperty<string?> DefaultValueProperty =
        AvaloniaProperty.Register<MarkdownLinkStatusBehavior, string?>(nameof(DefaultValue));

    private bool showsLink;

    /// <summary>Gets or sets the text of the status bar: the address of the link under the mouse, or <see cref="DefaultValue"/> when it leaves the link.</summary>
    public string? StatusTarget
    {
        get => GetValue(StatusTargetProperty);
        set => SetValue(StatusTargetProperty, value);
    }

    /// <summary>Gets or sets the text of the status bar when the mouse is over no link.</summary>
    public string? DefaultValue
    {
        get => GetValue(DefaultValueProperty);
        set => SetValue(DefaultValueProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnAttached()
    {
        base.OnAttached();
        // Tunnel: the viewer handles the moves while text is selected
        AssociatedObject?.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AssociatedObject?.PointerExited += OnPointerExited;
    }

    /// <inheritdoc/>
    protected override void OnDetaching()
    {
        AssociatedObject?.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
        AssociatedObject?.PointerExited -= OnPointerExited;
        base.OnDetaching();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (AssociatedObject is { } viewer && MarkdownLinks.FindAt(viewer, e.GetPosition(viewer)) is { } url)
            Show(MarkdownLinks.Target(url));
        else
            Hide();
    }

    private void OnPointerExited(object? sender, PointerEventArgs e) => Hide();

    private void Show(string url)
    {
        showsLink = true;
        if (StatusTarget != url)
            SetCurrentValue(StatusTargetProperty, url);
    }

    // Only when it showed a link, so as not to overwrite what something else shows
    private void Hide()
    {
        if (!showsLink)
            return;
        showsLink = false;
        SetCurrentValue(StatusTargetProperty, DefaultValue);
    }
}
