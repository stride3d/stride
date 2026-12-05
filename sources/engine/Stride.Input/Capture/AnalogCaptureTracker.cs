// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

namespace Stride.Input;

/// <summary>
/// Hides the analog controls of a device that are not neutral when a capture of the device ends,
/// until they return to neutral.
/// </summary>
/// <remarks>
/// <para>
/// While the device is masked, analog input already reads neutral. When masking ends, a control that is still
/// deflected would come back at once, like the trigger pull that closed a menu acting again in the game.
/// Instead, each control that is not neutral at that moment keeps reading neutral until it returns below
/// its threshold: the analog equivalent of a held button staying hidden until it is pressed again.
/// </para>
/// <para>
/// A control is one analog input as the user holds it: a trigger or a single axis is one value,
/// a thumbstick is one control whose magnitude is the length of its vector.
/// </para>
/// </remarks>
public sealed class AnalogCaptureTracker
{
    /// <summary>
    /// The default magnitude below which an analog value counts as neutral. It covers the noise of a control at rest,
    /// which rarely reads exactly zero.
    /// </summary>
    public const float NeutralThreshold = 0.05f;

    /// <summary>
    /// The magnitude below which a thumbstick counts as neutral, around the deadzone Microsoft recommends for
    /// XInput thumbsticks. A worn stick can rest well above <see cref="NeutralThreshold"/>; with the smaller
    /// threshold it would stay hidden until the player happens to move it back through the center.
    /// </summary>
    public const float ThumbstickThreshold = 0.24f;

    private readonly Func<int, float> readMagnitude;
    private readonly Func<int, float> readThreshold;
    private readonly bool[] suppressed;

    internal AnalogCaptureTracker(DeviceCaptureState capture, int channelCount, Func<int, float> readMagnitude, Func<int, float> readThreshold)
    {
        this.readMagnitude = readMagnitude;
        this.readThreshold = readThreshold;
        suppressed = new bool[channelCount];
        capture.MaskChanged += OnMaskChanged;
        capture.DeviceUpdated += OnDeviceUpdated;
    }

    /// <summary>
    /// Gets whether a control is hidden, because it was not neutral when masking ended and has not returned
    /// to neutral since.
    /// </summary>
    /// <param name="channel">The control's channel.</param>
    public bool IsHidden(int channel) => suppressed[channel];

    private void OnMaskChanged(bool masked)
    {
        if (masked)
            return;

        for (var i = 0; i < suppressed.Length; i++)
            suppressed[i] = readMagnitude(i) >= Threshold(i);
    }

    private void OnDeviceUpdated()
    {
        for (var i = 0; i < suppressed.Length; i++)
        {
            if (suppressed[i] && readMagnitude(i) < Threshold(i))
                suppressed[i] = false;
        }
    }

    private float Threshold(int channel) => readThreshold?.Invoke(channel) ?? NeutralThreshold;
}
