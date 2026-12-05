// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.Core.Collections;

namespace Stride.Input
{
    /// <summary>
    /// Base class for gamepads, contains common functionality for gamepad devices
    /// </summary>
    public abstract class GameControllerDeviceBase : IGameControllerDevice
    {
        private readonly HashSet<int> pressedButtons = new HashSet<int>();
        private readonly HashSet<int> releasedButtons = new HashSet<int>();
        private readonly HashSet<int> downButtons = new HashSet<int>();

        private readonly List<InputEvent> events = new List<InputEvent>();
        private readonly ButtonCaptureTracker<int> buttonTracker;
        private AnalogCaptureTracker analogTracker;
        private AxisRest[] axisRests;

        protected bool[] ButtonStates;
        protected float[] AxisStates;
        protected Direction[] DirectionStates;

        protected GameControllerDeviceBase()
        {
            buttonTracker = CaptureState.TrackButtons(new ReadOnlySet<int>(downButtons), new ReadOnlySet<int>(pressedButtons), new ReadOnlySet<int>(releasedButtons));

            PressedButtons = buttonTracker.Pressed;
            ReleasedButtons = buttonTracker.Released;
            DownButtons = buttonTracker.Down;
        }

        public abstract string Name { get; }
        public abstract Guid Id { get; }
        public virtual Guid ProductId => Id;

        public int Priority { get; set; }

        /// <inheritdoc/>
        public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();

        public abstract IInputSource Source { get; }
        public abstract IReadOnlyList<GameControllerButtonInfo> ButtonInfos { get; }
        public abstract IReadOnlyList<GameControllerAxisInfo> AxisInfos { get; }
        public abstract IReadOnlyList<GameControllerDirectionInfo> DirectionInfos { get; }

        public Core.Collections.IReadOnlySet<int> PressedButtons { get; }
        public Core.Collections.IReadOnlySet<int> ReleasedButtons { get; }
        public Core.Collections.IReadOnlySet<int> DownButtons { get; }

        /// <summary>
        /// Creates the correct amount of states based on the amount of object infos that are set
        /// </summary>
        protected void InitializeButtonStates()
        {
            ButtonStates = new bool[ButtonInfos.Count];
            AxisStates = new float[AxisInfos.Count];
            DirectionStates = new Direction[DirectionInfos.Count];
            axisRests = new AxisRest[AxisInfos.Count];
            analogTracker ??= CaptureState.TrackAnalog(AxisInfos.Count + DirectionInfos.Count, ReadAnalogMagnitude);
        }

        // The channels of the analog tracker: the axes, then one channel per direction controller.
        // Raw axes do not all rest at 0 (triggers often rest at -1, pedals anywhere), so an axis is measured
        // from its rest value, and reads its rest value while it is hidden: 0 would mean half pressed on such an axis.
        private float ReadAnalogMagnitude(int channel)
        {
            if (channel < AxisStates.Length)
                return Math.Abs(AxisStates[channel] - axisRests[channel].Value);

            return DirectionStates[channel - AxisStates.Length] == Direction.None ? 0f : 1f;
        }

        public virtual float GetAxis(int index)
        {
            if (CaptureState.IsMasked)
                return 0.0f;

            if (index < 0 || index > AxisStates.Length)
                return 0.0f;

            if (analogTracker != null && analogTracker.IsHidden(index))
                return axisRests[index].Value;
            return AxisStates[index];
        }

        public virtual Direction GetDirection(int index)
        {
            if (CaptureState.IsMasked)
                return Direction.None;

            if (analogTracker != null && analogTracker.IsHidden(AxisStates.Length + index))
                return Direction.None;
            return DirectionStates[index];
        }

        /// <summary>
        /// Raise gamepad events collected by Handle... functions
        /// </summary>
        public virtual void Update(List<InputEvent> inputEvents)
        {
            pressedButtons.Clear();
            releasedButtons.Clear();

            // Collect events from queue
            foreach (var evt in events)
            {
                inputEvents.Add(evt);

                var buttonEvent = evt as GameControllerButtonEvent;
                if (buttonEvent != null)
                {
                    if (buttonEvent.IsDown)
                    {
                        pressedButtons.Add(buttonEvent.Index);
                        downButtons.Add(buttonEvent.Index);
                    }
                    else
                    {
                        releasedButtons.Add(buttonEvent.Index);
                        downButtons.Remove(buttonEvent.Index);
                    }
                }
            }
            events.Clear();
        }

        protected void HandleButton(int index, bool state)
        {
            if (index < 0 || index > ButtonStates.Length)
                throw new IndexOutOfRangeException();

            if (ButtonStates[index] != state)
            {
                ButtonStates[index] = state;
                var buttonEvent = InputEventPool<GameControllerButtonEvent>.GetOrCreate(this);
                buttonEvent.IsDown = state;
                buttonEvent.Index = index;
                events.Add(buttonEvent);
            }
        }

        protected void HandleAxis(int index, float state)
        {
            if (index < 0 || index > AxisStates.Length)
                throw new IndexOutOfRangeException();

            axisRests[index].Observe(state);

            if (AxisStates[index] != state)
            {
                AxisStates[index] = state;
                var axisEvent = InputEventPool<GameControllerAxisEvent>.GetOrCreate(this);
                axisEvent.Value = state;
                axisEvent.Index = index;
                events.Add(axisEvent);
            }
        }

        protected void HandleDirection(int index, Direction state)
        {
            if (index < 0 || index > DirectionStates.Length)
                throw new IndexOutOfRangeException();

            if (DirectionStates[index] != state)
            {
                DirectionStates[index] = state;
                var directionEvent = InputEventPool<GameControllerDirectionEvent>.GetOrCreate(this);
                directionEvent.Index = index;
                directionEvent.Direction = state;
                events.Add(directionEvent);
            }
        }
    }
}