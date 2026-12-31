// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Threading.Tasks;
using Xunit;
using Stride.Core.Mathematics;
using Stride.Core.Presentation.Controls;
using System.Numerics;

namespace Stride.Core.Presentation.Tests;

public sealed class TestVectorEditorPrecision
{
    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public Task ExcessiveDecimalPlacesRoundComponentsToSixPlaces(int decimalPlaces) => RunOnUIThread(() =>
    {
        var value = new Vector3(1.2345678f, -1.2345678f, 3);
        var editor = new Vector3Editor { OverridesDefaultStyle = true };
        editor.BeginInit();
        editor.DecimalPlaces = decimalPlaces;
        editor.Value = value;
        editor.EndInit();
        Assert.Equal(1.234568f, editor.X);
        Assert.Equal(-1.234568f, editor.Y);
        Assert.Equal(3f, editor.Z);
        Assert.Equal(value, editor.Value);
        Assert.Equal(decimalPlaces, editor.DecimalPlaces);
    });

    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public Task ComponentEditsAfterIncreasingDecimalPlacesRoundToSixPlaces(int decimalPlaces) => RunOnUIThread(() =>
    {
        var editor = new Vector3Editor { OverridesDefaultStyle = true, DecimalPlaces = 3, Value = new Vector3(1, 2, 3) };
        editor.DecimalPlaces = decimalPlaces;
        editor.X = 1.2345678f;

        Assert.Equal(1.234568f, editor.X);
        Assert.Equal(new Vector3(1.234568f, 2, 3), editor.Value);
        Assert.Equal(decimalPlaces, editor.DecimalPlaces);

        editor.X = null;
        Assert.Null(editor.X);
        Assert.Null(editor.Value);
    });

    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public Task SetVectorFromValueWithExcessiveDecimalPlacesRoundsEveryComponent(int decimalPlaces) => RunOnUIThread(() =>
    {
        var editor = new Vector3Editor { OverridesDefaultStyle = true, DecimalPlaces = 3, Value = Vector3.Zero };
        editor.DecimalPlaces = decimalPlaces;
        editor.SetVectorFromValue(1.2345678f);

        Assert.Equal(1.234568f, editor.X);
        Assert.Equal(1.234568f, editor.Y);
        Assert.Equal(1.234568f, editor.Z);
        Assert.Equal(new Vector3(1.2345678f), editor.Value);
        Assert.Equal(decimalPlaces, editor.DecimalPlaces);
    });

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-2)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public Task SupportedDecimalPlacesKeepTheirRoundingBehavior(int decimalPlaces) => RunOnUIThread(() =>
    {
        const float value = 1.2345678f;
        var expected = decimalPlaces < 0 ? value : MathF.Round(value, decimalPlaces);
        var editor = new Vector3Editor { OverridesDefaultStyle = true, DecimalPlaces = decimalPlaces, Value = new Vector3(value, 2, 3) };
        Assert.Equal(expected, editor.X);
        Assert.Equal(new Vector3(value, 2, 3), editor.Value);

        editor.Y = value;
        Assert.Equal(expected, editor.Y);
        Assert.Equal(new Vector3(value, expected, 3), editor.Value);

        editor.SetVectorFromValue(-value);
        Assert.Equal(-expected, editor.X);
        Assert.Equal(-expected, editor.Y);
        Assert.Equal(-expected, editor.Z);
        Assert.Equal(decimalPlaces, editor.DecimalPlaces);

        editor.X = null;
        Assert.Null(editor.X);
        Assert.Null(editor.Value);
    });

    [Fact]
    public Task ComponentRoundingKeepsMidpointsToEven() => RunOnUIThread(() =>
    {
        var editor = new Vector3Editor { OverridesDefaultStyle = true, DecimalPlaces = 0, Value = Vector3.Zero };
        editor.X = 2.5f;
        editor.Y = 3.5f;
        editor.Z = -2.5f;

        Assert.Equal(new Vector3(2, 4, -2), editor.Value);
    });

    private static async Task RunOnUIThread(Action action)
    {
        var dispatcher = await WindowManagerHelper.CreateUIThread();
        try
        {
            await dispatcher.InvokeAsync(action).Task;
        }
        finally
        {
            WindowManagerHelper.ShutdownUIThread(dispatcher);
        }
    }
}
