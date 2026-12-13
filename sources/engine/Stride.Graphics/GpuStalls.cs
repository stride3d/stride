// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

using Stride.Core.Diagnostics;

namespace Stride.Graphics;

/// <summary>
///   Measures the waits of the CPU for the GPU, and warns once per call site when one happens in a running frame.
/// </summary>
/// <remarks>
///   Only a wait that actually waits counts: a wait for work the GPU had already run is not a stall. The frame pacing of
///   <c>GraphicsDevice.End</c>, <c>WaitForGpuIdle</c>, and the waits of Dispose and Resize don't come here.
/// </remarks>
internal static class GpuStalls
{
    /// <summary>
    ///   The profiling key of the waits of the CPU for the GPU.
    /// </summary>
    public static readonly ProfilingKey ProfilingKey = new("Graphics.GpuStall");

    private static readonly Logger Log = GlobalLogger.GetLogger("Graphics");
    private static readonly ConcurrentDictionary<string, bool> reportedSites = new();
    private static readonly Assembly graphicsAssembly = typeof(GpuStalls).Assembly;

    /// <summary>
    ///   Starts to measure a wait that is going to block. Dispose the result once the wait ends.
    /// </summary>
    /// <param name="device">The device of the GPU work; <see langword="null"/> to only profile the wait.</param>
    /// <param name="api">The member that waits, as the warning names it.</param>
    /// <param name="advice">What to call instead, as the warning gives it.</param>
    public static Scope Begin(GraphicsDevice device, string api, string advice)
        => new(device, api, advice, Profiler.Begin(ProfilingKey), Stopwatch.GetTimestamp());

    /// <summary>
    ///   A wait being measured.
    /// </summary>
    public readonly struct Scope(GraphicsDevice device, string api, string advice, ProfilingState profiling, long start) : IDisposable
    {
        public void Dispose()
        {
            var state = profiling;
            state.End();

            // A frame is running past the first ones, which fill the frames in flight
            if (device is not { IsInFrame: true } || device.FrameNumber <= GraphicsDevice.MaxFramesInFlight)
                return;

            var site = FindCallSite();
            if (!reportedSites.TryAdd(site, true))
                return;

            var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Log.Warning($"{api} waited {milliseconds:F1} ms for the GPU in frame {device.FrameNumber} ({site}). {advice}");
        }
    }

    /// <summary>
    ///   Forgets the call sites already reported, so that each warns again. For tests.
    /// </summary>
    internal static void ResetReportedSites() => reportedSites.Clear();

    // The first frame of the stack outside Stride.Graphics: the code that called the wait
    private static string FindCallSite()
    {
        var trace = new StackTrace(skipFrames: 2, fNeedFileInfo: true);
        foreach (var frame in trace.GetFrames())
        {
            var method = frame.GetMethod();
            if (method is null || method.DeclaringType?.Assembly == graphicsAssembly || method.IsDefined(typeof(StackTraceHiddenAttribute), inherit: false))
                continue;

            var file = frame.GetFileName();
            return file is not null
                ? $"{System.IO.Path.GetFileName(file)}:{frame.GetFileLineNumber()}"
                : $"{method.DeclaringType?.FullName}.{method.Name}";
        }
        return "unknown caller";
    }
}
