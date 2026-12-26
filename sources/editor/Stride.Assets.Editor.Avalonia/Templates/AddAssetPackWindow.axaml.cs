// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia.Controls;
using Avalonia.Interactivity;
using Stride.Assets.Editor.Templates;

namespace Stride.Assets.Editor.Avalonia.Templates;

/// <summary>
/// The <em>Add asset pack</em> window (<see cref="AddAssetPackViewModel"/>): the packs that can be added to the open project and
/// the package that gets them. It closes once every ticked pack is added, and stays open while packs are being added.
/// </summary>
public sealed partial class AddAssetPackWindow : Window
{
    public AddAssetPackWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets the packs shown.
    /// </summary>
    public AddAssetPackViewModel? Packs => DataContext as AddAssetPackViewModel;

    /// <inheritdoc/>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (Packs is { IsAdding: true } && !e.IsProgrammatic)
            e.Cancel = true;
        base.OnClosing(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
