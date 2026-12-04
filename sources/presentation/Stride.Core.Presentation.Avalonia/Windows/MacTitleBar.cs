// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Stride.Core.Presentation.Avalonia.Windows;

/// <summary>
/// The title bar of a window on macOS: the Stride logo, the title and the <see cref="WindowTitleBar"/> content, right of the
/// window buttons of macOS. Nothing on other systems, where TitleBar.axaml draws the title bar.
/// </summary>
/// <remarks>
/// Avalonia draws no window decorations on macOS: there the window keeps its native frame and buttons (WindowDecorations Full,
/// extended into the client area), and this bar, placed at the top of its content, takes the place of TitleBar.axaml.
/// Avalonia moves the window when the bar is pressed and zooms it on a double-click, as for any element with the TitleBar role;
/// in full screen, the bar has no role (see <see cref="UpdateRole"/>).
/// </remarks>
public sealed class MacTitleBar : Border
{
    /// <summary>The room that the close, minimize and zoom buttons of macOS take on the left, with the gap after them.</summary>
    const double WindowButtonsWidth = 84;

    public MacTitleBar()
    {
        IsVisible = OperatingSystem.IsMacOS();
        Height = 32;
        VerticalAlignment = VerticalAlignment.Top;
        // A background, so that a press anywhere on the bar hits it rather than the content under it
        Background = Brushes.Transparent;
        WindowDecorationProperties.SetElementRole(this, WindowDecorationsElementRole.TitleBar);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!OperatingSystem.IsMacOS() || Child is not null || TopLevel.GetTopLevel(this) is not Window window)
            return;

        // The logo and the title let presses through to the bar, which moves the window
        var logo = new PathIcon { Height = 20, Margin = new Thickness(0, 0, 12, 0), IsHitTestVisible = false };
        logo.Bind(PathIcon.DataProperty, logo.GetResourceObservable("GeometryStrideLogo"));
        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false };
        title.Bind(TextBlock.TextProperty, window.GetObservable(Window.TitleProperty));

        var panel = new DockPanel { Margin = new Thickness(WindowButtonsWidth, 0, 0, 0) };
        // On macOS TitleBar.axaml shows nothing, so the content of the window's title bar has no other parent
        if (WindowTitleBar.GetContent(window) is { } content)
        {
            DockPanel.SetDock(content, Dock.Right);
            panel.Children.Add(content);
        }
        DockPanel.SetDock(logo, Dock.Left);
        panel.Children.Add(logo);
        panel.Children.Add(title);
        Child = panel;

        UpdateRole(window.WindowState);
        window.PropertyChanged += (_, args) =>
        {
            if (args.Property == Window.WindowStateProperty)
                UpdateRole(window.WindowState);
        };
    }

    /// <summary>
    /// Enters or leaves full screen as the green window button does.
    /// </summary>
    /// <remarks>
    /// Not through <see cref="Window.WindowState"/>, which leaves the title bar of macOS opaque after full screen (see <see cref="UpdateRole"/>).
    /// </remarks>
    [SupportedOSPlatform("macos")]
    public static void ToggleFullScreen(Window window)
    {
        if (window.TryGetPlatformHandle() is { HandleDescriptor: "NSWindow", Handle: not 0 } nsWindow)
            objc_msgSend(nsWindow.Handle, sel_registerName("toggleFullScreen:"), 0);
    }

    /// <summary>
    /// Gives the bar the TitleBar role, except in full screen.
    /// </summary>
    /// <remarks>
    /// In full screen, a double-click on a TitleBar element makes Avalonia 12 leave full screen, and then the title bar of macOS
    /// stays opaque over the bar: a gray strip with only the window buttons. WindowImpl::SetWindowState of Avalonia.Native sets
    /// the new state before the full screen ends, so WindowStateChanged sees no change and doesn't make the title bar
    /// transparent again. When Avalonia fixes that, the bar can keep its role in full screen.
    /// </remarks>
    void UpdateRole(WindowState state)
        => WindowDecorationProperties.SetElementRole(this, state == WindowState.FullScreen ? WindowDecorationsElementRole.None : WindowDecorationsElementRole.TitleBar);

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern nint sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.dylib")]
    static extern void objc_msgSend(nint receiver, nint selector, nint argument);
}
