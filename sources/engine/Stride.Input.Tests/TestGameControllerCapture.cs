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

    private static (HeadlessInput Headless, FakeGameController Controller) Create()
    {
        var headless = new HeadlessInput();
        var source = new FakeControllerSource();
        headless.Input.Sources.Add(source);
        var controller = new FakeGameController(source);
        source.Add(controller);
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

        public FakeGameController(IInputSource source)
        {
            Source = source;
            InitializeButtonStates();
        }

        public override string Name => "Fake";
        public override Guid Id { get; } = Guid.NewGuid();
        public override IInputSource Source { get; }
        public override IReadOnlyList<GameControllerButtonInfo> ButtonInfos => Buttons;
        public override IReadOnlyList<GameControllerAxisInfo> AxisInfos => Axes;
        public override IReadOnlyList<GameControllerDirectionInfo> DirectionInfos => Directions;

        public void SetAxis(int index, float value) => HandleAxis(index, value);

        public void SetDirection(int index, Direction direction) => HandleDirection(index, direction);
    }
}
