// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   Measures how long a small upload takes while 384 MB upload. Skipped unless <c>STRIDE_UPLOAD_LATENCY_CSV</c> names
///   the CSV file to add the trials to.
/// </summary>
/// <remarks>
///   <para>
///     Each trial uploads 96 resources of 4 MB, then a small Buffer 1 ms after their first submission, and measures the
///     time until the CPU sees the small upload complete, from before the Buffer is created and from the submission after
///     it, and the time until it sees the large upload complete. The large upload is needed in this frame (Buffers on the
///     copy lane, submitted every <see cref="ResourceUploader.SubmitSize"/> while they are recorded), in the background
///     (Textures, all their pieces submitted at once, as at the end of a frame with a large budget), or absent. The small
///     upload is 64 KB (the copy lane) or 63 KB (the graphics queue). 15 trials per cell, after one round to warm up.
///   </para>
///   <para>
///     Run it on a GPU, for one API at a time, with <c>STRIDE_TESTS_GPU=1</c> and <c>STRIDE_GRAPHICS_API</c>, and
///     <c>STRIDE_UPLOAD_LATENCY_LABEL</c> to name the run in the CSV. The debug layers are off.
///     <c>STRIDE_UPLOAD_LATENCY_LARGE</c> keeps some large modes (for example <c>Frame</c>, or <c>None,Background</c>):
///     each trial disposes 384 MB, which a headless Vulkan device frees only when it executes a Command List, so run one
///     large mode per process there.
///   </para>
/// </remarks>
public class UploadLatencyMeasurement : BackendTestGameBase
{
    private const int LargeCount = 96;
    private const int LargeSize = 4 << 20;
    private const int TrialsPerCell = 15;
    private static readonly int[] SmallSizes = [64 << 10, 63 << 10];

    private enum Large { None, Frame, Background }

    public UploadLatencyMeasurement()
    {
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.None;
    }

    [SkippableFact]
    public void ASmallUploadWhileALargeOneRuns()
    {
        var csvPath = Environment.GetEnvironmentVariable("STRIDE_UPLOAD_LATENCY_CSV");
        Skip.If(string.IsNullOrEmpty(csvPath), "A measurement: set STRIDE_UPLOAD_LATENCY_CSV to the CSV file to write.");
        var label = Environment.GetEnvironmentVariable("STRIDE_UPLOAD_LATENCY_LABEL") ?? "";

        var modes = Environment.GetEnvironmentVariable("STRIDE_UPLOAD_LATENCY_LARGE") is { Length: > 0 } names
            ? names.Split(',').Select(Enum.Parse<Large>).ToArray()
            : Enum.GetValues<Large>();
        var cells = (from large in modes from small in SmallSizes select (Large: large, Small: small)).ToArray();
        var largeData = new byte[LargeSize];
        var smallData = new byte[SmallSizes.Max()];
        var rows = new List<string>();

        var game = new UploadLatencyMeasurement();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        // One trial per frame, cells in turn, so that a drift of the GPU clocks spreads over all of them
        var frame = 0;
        for (var round = -1; round < TrialsPerCell; round++)
        {
            foreach (var cell in cells)
            {
                var currentRound = round;
                game.FrameGameSystem.Draw(frame++, () =>
                {
                    var trial = Trial(game.GraphicsDevice, cell.Large, cell.Small, largeData, smallData);
                    var adapter = game.GraphicsDevice.Adapter.Description.Replace(',', ' ');
                    if (currentRound >= 0)
                        rows.Add($"{label},{GraphicsDevice.Platform},{currentRound},{cell.Large},{cell.Small >> 10},{trial},{adapter}");
                });
            }
        }
        RunGameTest(game);

        Assert.Equal(cells.Length * TrialsPerCell, rows.Count);
        var exists = File.Exists(csvPath);
        using var writer = File.AppendText(csvPath);
        if (!exists)
            writer.WriteLine("label,api,round,large,smallKB,smallQueue,smallLatencyUs,smallSubmitToDoneUs,smallAfterFirstSubmitUs,largeRecordUs,largeTotalUs,adapter");
        foreach (var row in rows)
            writer.WriteLine(row);
    }

    // Returns the CSV columns from smallQueue on
    private static string Trial(GraphicsDevice device, Large large, int smallSize, byte[] largeData, byte[] smallData)
    {
        device.WaitForGpuIdle();
        var uploader = device.Uploader;
        var resources = new GraphicsResource[large == Large.None ? 0 : LargeCount];

        long firstSubmit = 0;
        long recordTicks = 0;
        var recording = Task.CompletedTask;
        switch (large)
        {
            case Large.Frame:
            {
                // Recorded on another thread, as a loading task does: the copy lane submits a batch every 32 MB
                var fence = uploader.CopyLane.Queue.Fence;
                var before = fence.LastSignaledValue;
                recording = Task.Run(() =>
                {
                    var start = Stopwatch.GetTimestamp();
                    for (var i = 0; i < LargeCount; i++)
                        resources[i] = Buffer.New(device, largeData, elementSize: 0, BufferFlags.VertexBuffer);
                    uploader.Submit();
                    recordTicks = Stopwatch.GetTimestamp() - start;
                });
                while (fence.LastSignaledValue == before && !recording.IsCompleted)
                    Thread.SpinWait(10);
                firstSubmit = Stopwatch.GetTimestamp();
                break;
            }
            case Large.Background:
                recordTicks = RecordBackground(device, resources, largeData);
                firstSubmit = Stopwatch.GetTimestamp();
                lock (uploader.Lock)
                    uploader.SubmitFrameLocked();
                break;
        }

        if (large != Large.None)
        {
            var at = firstSubmit + Stopwatch.Frequency / 1000;
            while (Stopwatch.GetTimestamp() < at)
                Thread.SpinWait(10);
        }

        // The large upload completes in order: its last resource completes last
        long largeEnd = 0;
        var nextLarge = 0;
        bool PollLarge()
        {
            if (largeEnd != 0)
                return true;
            if (!recording.IsCompleted)
                return false;
            while (nextLarge < resources.Length && resources[nextLarge].WriteSyncPoint.IsCompleted)
                nextLarge++;
            if (nextLarge < resources.Length)
                return false;
            largeEnd = Stopwatch.GetTimestamp();
            return true;
        }

        var smallStart = Stopwatch.GetTimestamp();
        using var small = Buffer.New(device, smallData.AsSpan(0, smallSize), elementSize: 0, BufferFlags.VertexBuffer);
        var smallCreated = Stopwatch.GetTimestamp();
        uploader.Submit();
        var smallSync = small.WriteSyncPoint;
        Assert.NotNull(smallSync.Fence);
        while (!smallSync.IsCompleted)
        {
            PollLarge();
            Thread.SpinWait(1);
        }
        var smallEnd = Stopwatch.GetTimestamp();

        recording.Wait();
        while (!PollLarge())
            Thread.SpinWait(1);
        foreach (var resource in resources)
            resource.Dispose();

        var smallQueue = smallSync.Fence == device.GraphicsQueue.Fence ? "graphics"
                       : smallSync.Fence == device.CopyQueue.Fence ? "copy"
                       : "copy2";
        return large == Large.None
            ? $"{smallQueue},{Us(smallEnd - smallStart):F1},{Us(smallEnd - smallCreated):F1},,,"
            : $"{smallQueue},{Us(smallEnd - smallStart):F1},{Us(smallEnd - smallCreated):F1},{Us(smallStart - firstSubmit):F1},{Us(recordTicks):F1},{Us(largeEnd - firstSubmit):F1}";
    }

    // Textures of 1024 x 1024 RGBA8 in the background lane, then a budget that lets all their pieces be in flight at once
    private static long RecordBackground(GraphicsDevice device, GraphicsResource[] resources, byte[] data)
    {
        const int Size = 1024;
        var start = Stopwatch.GetTimestamp();
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var description = TextureDescription.New2D(Size, Size, PixelFormat.R8G8B8A8_UNorm, TextureFlags.ShaderResource);
            var box = new DataBox(handle.AddrOfPinnedObject(), Size * 4, LargeSize);
            for (var i = 0; i < resources.Length; i++)
                resources[i] = Texture.New(device, description, new TextureViewDescription(), [box], UploadUrgency.Background);
        }
        finally
        {
            handle.Free();
        }
        device.UploadBudget = long.MaxValue;
        return Stopwatch.GetTimestamp() - start;
    }

    private static double Us(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;
}

#endif
