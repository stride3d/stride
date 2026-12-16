// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using Silk.NET.OpenXR;
using Silk.NET.OpenXR.Extensions.FB;
using Stride.Core.Diagnostics;

namespace Stride.VirtualReality;

/// <summary>
/// The display refresh rate of an OpenXR session, through <c>XR_FB_display_refresh_rate</c>.
/// </summary>
internal sealed unsafe class OpenXRDisplayRefreshRate
{
    private static readonly Logger Logger = GlobalLogger.GetLogger("OpenXRHmd");

    private readonly FBDisplayRefreshRate api;
    private readonly Session session;

    /// <summary>
    /// Lists the rates of the session and reads its current rate.
    /// </summary>
    public OpenXRDisplayRefreshRate(OpenXRRuntime runtime, Session session)
    {
        if (!runtime.Xr.TryGetInstanceExtension(null, runtime.Instance, out api))
            throw new InvalidOperationException($"The OpenXR instance has no {FBDisplayRefreshRate.ExtensionName}");
        this.session = session;

        uint count = 0;
        api.EnumerateDisplayRefreshRatesFB(session, 0, &count, null).CheckResult();
        var rates = new float[count];
        fixed (float* ratesPointer = rates)
            api.EnumerateDisplayRefreshRatesFB(session, count, &count, ratesPointer).CheckResult();
        SupportedRates = rates;

        float rate;
        api.GetDisplayRefreshRateFB(session, &rate).CheckResult();
        Current = rate;

        Logger.Info($"The headset runs at {Current} Hz, and supports {string.Join(", ", SupportedRates)} Hz");
    }

    /// <summary>
    /// The rates the headset can run at, in Hz.
    /// </summary>
    public IReadOnlyList<float> SupportedRates { get; }

    /// <summary>
    /// The rate the headset runs at, in Hz, which the session events update.
    /// </summary>
    public float Current { get; set; }

    /// <summary>
    /// Asks the runtime for the supported rate closest to <paramref name="preferredRate"/> (the higher one when two are as
    /// close), or for its own rate when it is <see langword="null"/>.
    /// </summary>
    public void Request(int? preferredRate)
    {
        // 0 tells the runtime that the game has no preference
        var rate = 0f;
        if (preferredRate is { } preferred)
        {
            if (SupportedRates.Count == 0)
                return;

            rate = SupportedRates[0];
            foreach (var supported in SupportedRates)
            {
                var distance = Math.Abs(supported - preferred);
                var bestDistance = Math.Abs(rate - preferred);
                if (distance < bestDistance || (distance == bestDistance && supported > rate))
                    rate = supported;
            }
        }

        var result = api.RequestDisplayRefreshRateFB(session, rate);
        if (result.Success())
            Logger.Info(rate == 0 ? "Asked the headset for the refresh rate of the runtime" : $"Asked the headset for {rate} Hz");
        else
            Logger.Warning($"The headset refused the refresh rate {rate} Hz ({result})");
    }
}
