// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Stride.Embedding.SampleGame;

namespace Stride.WinUI.Sample;

public sealed partial class MainWindow : Window
{
    private SphereGame? game;

    public MainWindow()
    {
        InitializeComponent();

        StrideView.GameStarted += (_, _) => StatusText.Text = "Running";
        StrideView.GameStopped += (_, _) =>
        {
            if (!StatusText.Text.StartsWith("Error", StringComparison.Ordinal))
                StatusText.Text = "Stopped";
        };
        StrideView.GameFaulted += (_, error) => StatusText.Text = "Error: " + error.Message;
        Closed += (_, _) => StrideView.Dispose();

        UpdateSphereInfo();
        StartGame();
    }

    private void StartGame()
    {
        var newGame = new SphereGame();
        ApplySliderValues(newGame);
        game = newGame;
        StrideView.Start(newGame);
    }

    private void ApplySliderValues(SphereGame target)
    {
        target.SphereX = (float)SliderX.Value;
        target.SphereY = (float)SliderY.Value;
        target.SphereZ = (float)SliderZ.Value;
        target.SphereScale = (float)SliderSize.Value;
    }

    private void OnSphereSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (game != null)
            ApplySliderValues(game);
        UpdateSphereInfo();
    }

    private void UpdateSphereInfo()
    {
        if (SphereInfoText == null || SliderX == null || SliderY == null || SliderZ == null || SliderSize == null)
            return;

        SphereInfoText.Text = $"Position ({SliderX.Value:0.00}, {SliderY.Value:0.00}, {SliderZ.Value:0.00}) · Size {SliderSize.Value:0.00}";
    }
}
