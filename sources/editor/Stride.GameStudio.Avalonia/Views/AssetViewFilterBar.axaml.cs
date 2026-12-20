// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;

namespace Stride.GameStudio.Avalonia.Views;

/// <summary>
/// The view options (display and sort) and the filters of a list of assets: the asset view and the references panel.
/// </summary>
public sealed partial class AssetViewFilterBar : UserControl
{
    /// <summary>
    /// Defines the <see cref="ShowDisplayModes"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> ShowDisplayModesProperty =
        AvaloniaProperty.Register<AssetViewFilterBar, bool>(nameof(ShowDisplayModes), true);

    public AssetViewFilterBar()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets or sets whether the view options offer the display modes, which show the content of the selected folder.
    /// </summary>
    public bool ShowDisplayModes
    {
        get => GetValue(ShowDisplayModesProperty);
        set => SetValue(ShowDisplayModesProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowDisplayModesProperty)
        {
            var show = change.GetNewValue<bool>();
            DisplayHeader.IsVisible = show;
            DisplayInFolder.IsVisible = show;
            DisplayWithFolders.IsVisible = show;
            DisplayInSubfolders.IsVisible = show;
            DisplaySeparator.IsVisible = show;
        }
    }
}
