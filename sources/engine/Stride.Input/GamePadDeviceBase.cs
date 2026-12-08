// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Collections;
using Stride.Core.Mathematics;
using System.Numerics;

namespace Stride.Input
{
    public abstract class GamePadDeviceBase : IGamePadDevice
    {
        private readonly HashSet<GamePadButton> releasedButtons = new HashSet<GamePadButton>();
        private readonly HashSet<GamePadButton> pressedButtons = new HashSet<GamePadButton>();
        private readonly HashSet<GamePadButton> downButtons = new HashSet<GamePadButton>();
        private int index;
        private readonly ButtonCaptureTracker<GamePadButton> buttonTracker;
        private readonly AnalogCaptureTracker analogTracker;

        // The channels of the analog tracker: the two thumbsticks as one control each, then the two triggers
        private const int LeftThumbChannel = 0;
        private const int RightThumbChannel = 1;
        private const int LeftTriggerChannel = 2;
        private const int RightTriggerChannel = 3;
        private const int AnalogChannelCount = 4;

        public abstract string Name { get; }
        public abstract Guid Id { get; }
        public abstract Guid ProductId { get; }
        /// <summary>
        /// The state of the gamepad as scripts and systems see it: neutral while the gamepad is captured, without buttons
        /// that were held when a capture ended until they are pressed again, and without analog values that were not neutral
        /// when a capture ended until they return to neutral.
        /// </summary>
        public GamePadState State
        {
            get
            {
                if (CaptureState.IsMasked)
                    return default;

                var state = RawState;
                foreach (var button in buttonTracker.Suppressed)
                    state.Buttons &= ~button;
                if (analogTracker.IsHidden(LeftThumbChannel))
                    state.LeftThumb = Vector2.Zero;
                if (analogTracker.IsHidden(RightThumbChannel))
                    state.RightThumb = Vector2.Zero;
                if (analogTracker.IsHidden(LeftTriggerChannel))
                    state.LeftTrigger = 0f;
                if (analogTracker.IsHidden(RightTriggerChannel))
                    state.RightTrigger = 0f;
                return state;
            }
        }

        /// <summary>
        /// The unmasked state reported by the device.
        /// </summary>
        protected abstract GamePadState RawState { get; }
        public bool CanChangeIndex { get; protected set; } = true;
        public int Priority { get; set; }

        /// <inheritdoc/>
        public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();

        public int Index
        {
            get { return index; }
            set
            {
                if (!CanChangeIndex)
                    throw new InvalidOperationException("This GamePad's index can not be changed");
                SetIndexInternal(value, false);
            }
        }

        public Core.Collections.IReadOnlySet<GamePadButton> PressedButtons { get; }
        public Core.Collections.IReadOnlySet<GamePadButton> ReleasedButtons { get; }
        public Core.Collections.IReadOnlySet<GamePadButton> DownButtons { get; }

        public abstract IInputSource Source { get; }

        public event EventHandler<GamePadIndexChangedEventArgs> IndexChanged;

        public abstract void Update(List<InputEvent> inputEvents);
        public abstract void SetVibration(float smallLeft, float smallRight, float largeLeft, float largeRight);

        protected GamePadDeviceBase()
        {
            buttonTracker = CaptureState.TrackButtons(new ReadOnlySet<GamePadButton>(downButtons), new ReadOnlySet<GamePadButton>(pressedButtons), new ReadOnlySet<GamePadButton>(releasedButtons));
            analogTracker = CaptureState.TrackAnalog(AnalogChannelCount, ReadAnalogMagnitude, ReadAnalogThreshold);

            PressedButtons = buttonTracker.Pressed;
            ReleasedButtons = buttonTracker.Released;
            DownButtons = buttonTracker.Down;
        }

        private float ReadAnalogMagnitude(int channel)
        {
            var state = RawState;
            return channel switch
            {
                LeftThumbChannel => state.LeftThumb.Length(),
                RightThumbChannel => state.RightThumb.Length(),
                LeftTriggerChannel => Math.Abs(state.LeftTrigger),
                _ => Math.Abs(state.RightTrigger),
            };
        }

        // The thumbsticks pass their raw values with no deadzone, and a worn stick can rest well above the default threshold
        private static float ReadAnalogThreshold(int channel) =>
            channel is LeftThumbChannel or RightThumbChannel ? AnalogCaptureTracker.ThumbstickThreshold : AnalogCaptureTracker.NeutralThreshold;

        protected void SetIndexInternal(int newIndex, bool isDeviceSideChange = true)
        {
            if (this.index != newIndex)
            {
                this.index = newIndex;
                IndexChanged?.Invoke(this, new GamePadIndexChangedEventArgs() { Index = newIndex, IsDeviceSideChange = isDeviceSideChange });
            }
        }
        
        /// <summary>
        /// Clears previous Pressed/Released states
        /// </summary>
        protected void ClearButtonStates()
        {
            pressedButtons.Clear();
            releasedButtons.Clear();
        }

        /// <summary>
        /// Updates Pressed/Released/Down collections
        /// </summary>
        protected void UpdateButtonState(GamePadButtonEvent evt)
        {
            if (evt.IsDown && !downButtons.Contains(evt.Button))
            {
                pressedButtons.Add(evt.Button);
                downButtons.Add(evt.Button);
            }
            else if (!evt.IsDown && downButtons.Contains(evt.Button))
            {
                releasedButtons.Add(evt.Button);
                downButtons.Remove(evt.Button);
            }
        }
    }
}
