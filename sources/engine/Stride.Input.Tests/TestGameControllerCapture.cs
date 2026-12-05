// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Xunit;

namespace Stride.Input.Tests;

/// <summary>
/// Covers what scripts and systems see of a captured game controller.
/// </summary>
public class TestGameControllerCapture
{
    [Fact]
    public void AxisHeldThroughCaptureEndIsHiddenUntilReleased()
    {
        var (headless, controller) = Create();
        using var _ = headless;
        var owner = new object();
        headless.Input.TryCapture(controller, owner);
        controller.SetAxis(0, 0.8f);
        headless.Update();

        headless.Input.Release(controller, owner);

        Assert.Equal(0f, controller.GetAxis(0));

        controller.SetAxis(0, 0f);
        headless.Update();

        Assert.Equal(0f, controller.GetAxis(0));

        controller.SetAxis(0, 0.6f);
        headless.Update();

        Assert.Equal(0.6f, controller.GetAxis(0));
    }

    [Fact]
    public void DirectionHeldThroughCaptureEndIsHiddenUntilNeutral()
    {
        var (headless, controller) = Create();
        using var _ = headless;
        var owner = new object();
        headless.Input.TryCapture(controller, owner);
        controller.SetDirection(0, Direction.Right);
        headless.Update();

        headless.Input.Release(controller, owner);

        Assert.Equal(Direction.None, controller.GetDirection(0));

        controller.SetDirection(0, Direction.None);
        headless.Update();

        Assert.Equal(Direction.None, controller.GetDirection(0));

        controller.SetDirection(0, Direction.Left);
        headless.Update();

        Assert.Equal(Direction.Left, controller.GetDirection(0));
    }

    [Fact]
    public void AxisNeutralAtCaptureEndIsNotHidden()
    {
        var (headless, controller) = Create();
        using var _ = headless;
        var owner = new object();
        headless.Input.TryCapture(controller, owner);
        headless.Update();

        headless.Input.Release(controller, owner);

        controller.SetAxis(1, -0.5f);
        headless.Update();

        Assert.Equal(-0.5f, controller.GetAxis(1));
    }

    [Fact]
    public void AxisRestingAwayFromZeroIsNotHiddenAtCaptureEnd()
    {
        // A raw trigger resting at -1, as many game controller triggers do
        var (headless, controller) = Create(-1f);
        using var _ = headless;
        var owner = new object();
        headless.Input.TryCapture(controller, owner);
        headless.Update();

        headless.Input.Release(controller, owner);

        // The axis was never deflected: it keeps reading its rest value, not 0 (half pressed)
        Assert.Equal(-1f, controller.GetAxis(0));
    }

    [Fact]
    public void DeflectedAxisReadsItsRestValueWhileHidden()
    {
        var (headless, controller) = Create(-1f);
        using var _ = headless;
        var owner = new object();
        headless.Input.TryCapture(controller, owner);
        controller.SetAxis(0, 0.5f);
        headless.Update();

        headless.Input.Release(controller, owner);

        Assert.Equal(-1f, controller.GetAxis(0));

        controller.SetAxis(0, -1f);
        headless.Update();

        Assert.Equal(-1f, controller.GetAxis(0));

        controller.SetAxis(0, 0.5f);
        headless.Update();

        Assert.Equal(0.5f, controller.GetAxis(0));
    }

    private static (HeadlessInput Headless, FakeGameController Controller) Create(params float[] initialAxes)
    {
        var headless = new HeadlessInput();
        var source = new FakeControllerSource();
        headless.Input.Sources.Add(source);
        var controller = new FakeGameController(source, initialAxes);
        source.Add(controller);

        // Real backends poll every frame from the start: the first readings calibrate the rest values
        headless.Update();

        return (headless, controller);
    }

    private sealed class FakeControllerSource : InputSourceBase
    {
        public override void Initialize(InputManager inputManager)
        {
        }

        public void Add(IInputDevice device) => RegisterDevice(device);
    }

    private sealed class FakeGameController : GameControllerDeviceBase
    {
        private static readonly GameControllerButtonInfo[] Buttons = [new GameControllerButtonInfo()];
        private static readonly GameControllerAxisInfo[] Axes = [new GameControllerAxisInfo(), new GameControllerAxisInfo()];
        private static readonly GameControllerDirectionInfo[] Directions = [new GameControllerDirectionInfo()];

        private readonly float[] axisValues = new float[2];
        private readonly Direction[] directionValues = new Direction[1];

        public FakeGameController(IInputSource source, float[] initialAxes)
        {
            Source = source;
            InitializeButtonStates();
            for (var i = 0; i < initialAxes.Length; i++)
                axisValues[i] = initialAxes[i];
        }

        public override string Name => "Fake";
        public override Guid Id { get; } = Guid.NewGuid();
        public override IInputSource Source { get; }
        public override IReadOnlyList<GameControllerButtonInfo> ButtonInfos => Buttons;
        public override IReadOnlyList<GameControllerAxisInfo> AxisInfos => Axes;
        public override IReadOnlyList<GameControllerDirectionInfo> DirectionInfos => Directions;

        public void SetAxis(int index, float value) => axisValues[index] = value;

        public void SetDirection(int index, Direction direction) => directionValues[index] = direction;

        public override void Update(List<InputEvent> inputEvents)
        {
            // Poll like a real backend, so the rest values calibrate from the first frames
            for (var i = 0; i < axisValues.Length; i++)
                HandleAxis(i, axisValues[i]);
            for (var i = 0; i < directionValues.Length; i++)
                HandleDirection(i, directionValues[i]);
            base.Update(inputEvents);
        }
    }
}
