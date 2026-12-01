// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Input.Tests;

/// <summary>
/// Covers what scripts and systems see of a captured gamepad.
/// </summary>
public class TestGamePadCapture
{
    [Fact]
    public void CapturedGamePadStateIsNeutral()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        gamePad.SetButton(GamePadButton.A, true);
        gamePad.SetAxis(GamePadAxis.LeftThumbX, 1f);
        headless.Update();
        Assert.Equal(1f, gamePad.State.LeftThumb.X);

        headless.Input.TryCapture(gamePad, new object());

        Assert.Equal(default, gamePad.State);
        Assert.False(gamePad.IsButtonDown(GamePadButton.A));
        Assert.True(gamePad.IsButtonReleased(GamePadButton.A));
    }

    [Fact]
    public void ButtonHeldThroughCaptureEndIsHiddenFromState()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetButton(GamePadButton.A, true);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.False(gamePad.State.Buttons.HasFlag(GamePadButton.A));
        Assert.False(gamePad.IsButtonDown(GamePadButton.A));
    }

    [Fact]
    public void TriggerHeldThroughCaptureEndIsHiddenUntilReleased()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0.8f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.Equal(0f, gamePad.State.LeftTrigger);

        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0f);
        headless.Update();

        Assert.Equal(0f, gamePad.State.LeftTrigger);

        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0.6f);
        headless.Update();

        Assert.Equal(0.6f, gamePad.State.LeftTrigger);
    }

    [Fact]
    public void ThumbstickHeldThroughCaptureEndIsHiddenUntilCentered()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftThumbX, -1f);
        gamePad.SetAxis(GamePadAxis.LeftThumbY, 0.5f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.Equal(0f, gamePad.State.LeftThumb.X);
        Assert.Equal(0f, gamePad.State.LeftThumb.Y);

        gamePad.SetAxis(GamePadAxis.LeftThumbX, 0f);
        headless.Update();

        Assert.Equal(0f, gamePad.State.LeftThumb.X);
        Assert.Equal(0f, gamePad.State.LeftThumb.Y);

        gamePad.SetAxis(GamePadAxis.LeftThumbY, 0f);
        headless.Update();

        gamePad.SetAxis(GamePadAxis.LeftThumbX, -0.7f);
        headless.Update();

        Assert.Equal(-0.7f, gamePad.State.LeftThumb.X);
        Assert.Equal(0f, gamePad.State.LeftThumb.Y);
    }

    [Fact]
    public void ThumbstickRotatingWithoutCenteringStaysHidden()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.RightThumbX, 0.7f);
        gamePad.SetAxis(GamePadAxis.RightThumbY, 0.7f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        gamePad.SetAxis(GamePadAxis.RightThumbY, -0.7f);
        headless.Update();

        Assert.Equal(0f, gamePad.State.RightThumb.X);
        Assert.Equal(0f, gamePad.State.RightThumb.Y);
    }

    [Fact]
    public void AxisNeutralAtCaptureEndIsNotHidden()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.RightTrigger, 0.8f);
        headless.Update();
        gamePad.SetAxis(GamePadAxis.RightTrigger, 0f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.Equal(0f, gamePad.State.RightTrigger);

        gamePad.SetAxis(GamePadAxis.RightTrigger, 0.5f);
        headless.Update();

        Assert.Equal(0.5f, gamePad.State.RightTrigger);
    }

    [Fact]
    public void AxisBelowThresholdAtCaptureEndIsNotHidden()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftThumbX, 0.01f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.Equal(0.01f, gamePad.State.LeftThumb.X);
    }

    [Fact]
    public void ThumbstickWithinDeadzoneAtCaptureEndIsNotHidden()
    {
        // A worn stick resting at 0.08: below the thumbstick threshold it counts as neutral
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftThumbX, 0.08f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.Equal(0.08f, gamePad.State.LeftThumb.X);
    }

    [Fact]
    public void HiddenThumbstickComesBackWithinDeadzone()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftThumbX, 1f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        Assert.Equal(0f, gamePad.State.LeftThumb.X);

        // 0.2 is below the thumbstick threshold: near center counts as neutral, suppression ends
        gamePad.SetAxis(GamePadAxis.LeftThumbX, 0.2f);
        headless.Update();

        Assert.Equal(0.2f, gamePad.State.LeftThumb.X);
    }

    [Fact]
    public void TriggerAboveDeadzoneStaysHiddenUntilReleased()
    {
        // The trigger threshold is smaller than the thumbstick one: 0.1 does not count as neutral for a trigger
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftTrigger, 1f);
        headless.Update();

        headless.Input.Release(gamePad, owner);

        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0.1f);
        headless.Update();

        Assert.Equal(0f, gamePad.State.LeftTrigger);
    }

    [Fact]
    public void TriggerHeldWhenMaskingTurnsOffMidCaptureStaysHidden()
    {
        using var headless = new HeadlessInput();
        var source = new InputSourceSimulated();
        headless.Input.Sources.Add(source);
        var gamePad = source.AddGamePad();
        var owner = new object();
        headless.Input.TryCapture(gamePad, owner);
        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0.8f);
        gamePad.SetButton(GamePadButton.A, true);
        headless.Update();

        headless.Input.MaskCapturedInput = false;

        // Consistent with a held button: the held trigger stays hidden until it returns to neutral
        Assert.Equal(0f, gamePad.State.LeftTrigger);
        Assert.False(gamePad.State.Buttons.HasFlag(GamePadButton.A));

        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0f);
        headless.Update();

        gamePad.SetAxis(GamePadAxis.LeftTrigger, 0.6f);
        headless.Update();

        Assert.Equal(0.6f, gamePad.State.LeftTrigger);
    }
}
