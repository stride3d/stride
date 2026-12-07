// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Stride.Core.Collections;
using Stride.Core.Mathematics;
using Stride.Games;
using Stride.Input;
using System.Numerics;

namespace Stride.VirtualReality
{
    /// <summary>
    /// A VR hand controller. It is an input device: an owner such as a VR menu can capture it, and while it is captured
    /// its buttons, touches and axes report no input to scripts and systems. Its pose and haptics are not affected.
    /// </summary>
    /// <remarks>
    /// Backends provide the controller's input through the protected raw members. The public queries apply the
    /// controller's <see cref="CaptureState"/> to them.
    /// </remarks>
    public abstract class TouchController : IInputDevice, IDisposable
    {
        private static readonly TouchControllerButton[] Buttons = Enum.GetValues<TouchControllerButton>();

        private readonly HashSet<TouchControllerButton> pressedButtons = new();
        private readonly HashSet<TouchControllerButton> pressedDownButtons = new();
        private readonly HashSet<TouchControllerButton> pressReleasedButtons = new();
        private readonly HashSet<TouchControllerButton> touchedButtons = new();
        private readonly HashSet<TouchControllerButton> touchedDownButtons = new();
        private readonly HashSet<TouchControllerButton> touchReleasedButtons = new();
        private readonly ButtonCaptureTracker<TouchControllerButton> pressTracker;
        private readonly ButtonCaptureTracker<TouchControllerButton> touchTracker;
        private readonly AnalogCaptureTracker analogTracker;
        private IInputSource source;

        // The channels of the analog tracker: trigger, grip, then the thumb axis and the thumbstick as one control each
        private const int TriggerChannel = 0;
        private const int GripChannel = 1;
        private const int ThumbAxisChannel = 2;
        private const int ThumbstickChannel = 3;
        private const int AnalogChannelCount = 4;

        // Until the input manager updates the controller, the button queries report the backend's input as it is
        private bool sampled;

        protected TouchController()
        {
            pressTracker = CaptureState.TrackButtons(new ReadOnlySet<TouchControllerButton>(pressedButtons), new ReadOnlySet<TouchControllerButton>(pressedDownButtons), new ReadOnlySet<TouchControllerButton>(pressReleasedButtons));
            touchTracker = CaptureState.TrackButtons(new ReadOnlySet<TouchControllerButton>(touchedButtons), new ReadOnlySet<TouchControllerButton>(touchedDownButtons), new ReadOnlySet<TouchControllerButton>(touchReleasedButtons));
            analogTracker = CaptureState.TrackAnalog(AnalogChannelCount, ReadAnalogMagnitude, ReadAnalogThreshold);
        }

        private float ReadAnalogMagnitude(int channel) => channel switch
        {
            TriggerChannel => Math.Abs(RawTrigger),
            GripChannel => Math.Abs(RawGrip),
            ThumbAxisChannel => RawThumbAxis.Length(),
            _ => RawThumbstickAxis.Length(),
        };

        // The thumb controls pass their raw values with no deadzone, and a worn thumbstick can rest well above the default threshold
        private static float ReadAnalogThreshold(int channel) =>
            channel is ThumbAxisChannel or ThumbstickChannel ? AnalogCaptureTracker.ThumbstickThreshold : AnalogCaptureTracker.NeutralThreshold;

        public abstract Vector3 Position { get; }

        public abstract Quaternion Rotation { get; }

        public abstract Vector3 LinearVelocity { get; }

        public abstract Vector3 AngularVelocity { get; }

        public abstract DeviceState State { get; }

        public virtual void Update(GameTime time)
        {
        }

        /// <summary>
        /// Gets the trigger value, from 0 to 1. It reads 0 while the controller is captured, and while a value
        /// held when a capture ended has not returned to neutral.
        /// </summary>
        public float Trigger => CaptureState.IsMasked ? 0.0f : analogTracker.IsHidden(TriggerChannel) ? 0.0f : RawTrigger;

        /// <summary>
        /// Gets the grip value, from 0 to 1. It reads 0 while the controller is captured, and while a value
        /// held when a capture ended has not returned to neutral.
        /// </summary>
        public float Grip => CaptureState.IsMasked ? 0.0f : analogTracker.IsHidden(GripChannel) ? 0.0f : RawGrip;

        /// <summary>
        /// Gets whether the index finger points, off the trigger. It reads <c>false</c> while the controller is captured.
        /// </summary>
        public bool IndexPointing => !CaptureState.IsMasked && RawIndexPointing;

        /// <summary>
        /// Gets whether the index finger rests on the trigger. It reads <c>false</c> while the controller is captured.
        /// </summary>
        public bool IndexResting => !CaptureState.IsMasked && RawIndexResting;

        /// <summary>
        /// Gets whether the thumb is up, off the thumb controls. It reads <c>false</c> while the controller is captured.
        /// </summary>
        public bool ThumbUp => !CaptureState.IsMasked && RawThumbUp;

        /// <summary>
        /// Gets whether the thumb rests on the thumb controls. It reads <c>false</c> while the controller is captured.
        /// </summary>
        public bool ThumbResting => !CaptureState.IsMasked && RawThumbResting;

        /// <summary>
        /// Gets the thumb position on the touchpad or the thumbstick, depending on the backend. It reads zero while the controller
        /// is captured, and while a position held when a capture ended has not returned to neutral.
        /// </summary>
        public Vector2 ThumbAxis
        {
            get
            {
                if (CaptureState.IsMasked)
                    return Vector2.Zero;

                return analogTracker.IsHidden(ThumbAxisChannel) ? Vector2.Zero : RawThumbAxis;
            }
        }

        /// <summary>
        /// Gets the thumbstick position. It reads zero while the controller is captured, and while a position
        /// held when a capture ended has not returned to neutral.
        /// </summary>
        public Vector2 ThumbstickAxis
        {
            get
            {
                if (CaptureState.IsMasked)
                    return Vector2.Zero;

                return analogTracker.IsHidden(ThumbstickChannel) ? Vector2.Zero : RawThumbstickAxis;
            }
        }

        /// <summary>
        /// Gets the trigger value reported by the backend, whether or not the controller is captured.
        /// </summary>
        protected abstract float RawTrigger { get; }

        /// <summary>
        /// Gets the grip value reported by the backend, whether or not the controller is captured.
        /// </summary>
        protected abstract float RawGrip { get; }

        /// <summary>
        /// Gets whether the backend reports the index finger pointing, whether or not the controller is captured.
        /// </summary>
        protected abstract bool RawIndexPointing { get; }

        /// <summary>
        /// Gets whether the backend reports the index finger resting on the trigger, whether or not the controller is captured.
        /// </summary>
        protected abstract bool RawIndexResting { get; }

        /// <summary>
        /// Gets whether the backend reports the thumb up, whether or not the controller is captured.
        /// </summary>
        protected abstract bool RawThumbUp { get; }

        /// <summary>
        /// Gets whether the backend reports the thumb resting on the thumb controls, whether or not the controller is captured.
        /// </summary>
        protected abstract bool RawThumbResting { get; }

        /// <summary>
        /// Gets the thumb position on the touchpad or the thumbstick reported by the backend, whether or not the controller is captured.
        /// </summary>
        protected abstract Vector2 RawThumbAxis { get; }

        /// <summary>
        /// Gets the thumbstick position reported by the backend, whether or not the controller is captured.
        /// </summary>
        protected abstract Vector2 RawThumbstickAxis { get; }

        public enum ControllerHaptics
        {
            None,
            Limited,
            LimitedFrequency,
            LimitedAmplitude,
            Full
        }
        /// <summary>
        /// Degree to which this touch controller type supports haptics.
        /// None: no haptics support, controller does not vibrate.
        /// Limited: cannot vibrate at any specific frequency or amplitude. Corresponding parameter is ignored.
        /// Full: vibrate method respects both frequency and vibration parameters
        /// </summary>
        public abstract ControllerHaptics HapticsSupport { get; }

        /// <summary>
        /// Returns true if in this frame the button switched to pressed state
        /// </summary>
        public bool IsPressedDown(TouchControllerButton button) => !sampled ? IsRawPressedDown(button) : pressTracker.Pressed.Contains(button);

        /// <summary>
        /// Returns true if button is in the pressed state
        /// </summary>
        public bool IsPressed(TouchControllerButton button) => !sampled ? IsRawPressed(button) : pressTracker.Down.Contains(button);

        /// <summary>
        /// Returns true if in this frame the button was released
        /// </summary>
        public bool IsPressReleased(TouchControllerButton button) => !sampled ? IsRawPressReleased(button) : pressTracker.Released.Contains(button);

        /// <summary>
        /// Returns true if in this frame the button switched to touched state
        /// </summary>
        public bool IsTouchedDown(TouchControllerButton button) => !sampled ? IsRawTouchedDown(button) : touchTracker.Pressed.Contains(button);

        /// <summary>
        /// Returns true if button is in the touched state
        /// </summary>
        public bool IsTouched(TouchControllerButton button) => !sampled ? IsRawTouched(button) : touchTracker.Down.Contains(button);

        /// <summary>
        /// Returns true if in this frame the button stopped being touched
        /// </summary>
        public bool IsTouchReleased(TouchControllerButton button) => !sampled ? IsRawTouchReleased(button) : touchTracker.Released.Contains(button);

        /// <summary>
        /// Returns true if the backend reports that the button switched to the pressed state this frame.
        /// </summary>
        protected abstract bool IsRawPressedDown(TouchControllerButton button);

        /// <summary>
        /// Returns true if the backend reports the button in the pressed state.
        /// </summary>
        protected abstract bool IsRawPressed(TouchControllerButton button);

        /// <summary>
        /// Returns true if the backend reports that the button was released this frame.
        /// </summary>
        protected abstract bool IsRawPressReleased(TouchControllerButton button);

        /// <summary>
        /// Returns true if the backend reports that the button switched to the touched state this frame.
        /// </summary>
        protected abstract bool IsRawTouchedDown(TouchControllerButton button);

        /// <summary>
        /// Returns true if the backend reports the button in the touched state.
        /// </summary>
        protected abstract bool IsRawTouched(TouchControllerButton button);

        /// <summary>
        /// Returns true if the backend reports that the button stopped being touched this frame.
        /// </summary>
        protected abstract bool IsRawTouchReleased(TouchControllerButton button);

        /// <summary>
        /// Vibrate the controller for a fixed duration. Do so at specified frequency/amplitude if supported by runtime.
        /// Oculus runtime supports vibrating at frequency 0.0, 0.5, or 1.0, and amplitude in range [0.0, 1.0]
        /// openVR supports vibrating, but does not support frequency or amplitude
        /// openXR and WindowsMixedReality currently do not support vibration.
        /// </summary>
        /// <param name="durationMs">Vibration duration, in milliseconds</param>
        /// <param name="frequency">Frequency of vibration in range [0.0, 1.0]</param>
        /// <param name="amplitude">Amplitude of vibration in range [0.0, 1.0]</param>
        /// <returns></returns>
        public abstract Task Vibrate(int durationMs, float frequency = 1, float amplitude = 1);

        /// <inheritdoc />
        public virtual string Name => GetType().Name;

        /// <inheritdoc />
        public Guid Id { get; } = Guid.NewGuid();

        /// <inheritdoc />
        public int Priority { get; set; }

        /// <summary>
        /// Gets the input source the controller is registered with, or <c>null</c> before the VR system registers it.
        /// </summary>
        public IInputSource Source
        {
            get => source;
            internal set
            {
                source = value;
                if (value == null)
                    sampled = false;
            }
        }

        /// <inheritdoc />
        public DeviceCaptureState CaptureState { get; } = new DeviceCaptureState();

        // Called by the input manager once per frame, after the VR system has updated the controller
        void IInputDevice.Update(List<InputEvent> inputEvents)
        {
            sampled = true;
            pressedButtons.Clear();
            pressedDownButtons.Clear();
            pressReleasedButtons.Clear();
            touchedButtons.Clear();
            touchedDownButtons.Clear();
            touchReleasedButtons.Clear();

            foreach (var button in Buttons)
            {
                if (IsRawPressed(button))
                    pressedButtons.Add(button);
                if (IsRawPressedDown(button))
                    pressedDownButtons.Add(button);
                if (IsRawPressReleased(button))
                    pressReleasedButtons.Add(button);
                if (IsRawTouched(button))
                    touchedButtons.Add(button);
                if (IsRawTouchedDown(button))
                    touchedDownButtons.Add(button);
                if (IsRawTouchReleased(button))
                    touchReleasedButtons.Add(button);
            }
        }

        public virtual void Dispose()
        {
        }
    }
}
