// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Stride.Games;
using Stride.Graphics;
using AvaloniaPixelFormat = Avalonia.Platform.PixelFormat;
using StridePixelFormat = Stride.Graphics.PixelFormat;

namespace Stride.Editor.Avalonia.Engine;

/// <summary>
/// The game side of an offscreen viewport: it sizes the back buffer of a window-less game after its
/// <see cref="OffscreenGameView"/>, and hands each frame over to the view, through a texture shared with the compositor
/// (<see cref="GpuPresenter"/>) or by reading it back to the CPU.
/// </summary>
/// <remarks>
/// The readback is pipelined: each frame is copied with a <see cref="TextureReadback"/>, and the newest copy the GPU is
/// done with is read without waiting (one or two frames of latency instead of a stall of the GPU).
/// </remarks>
internal sealed class OffscreenFrameExporter : IDisposable
{
    private readonly IOffscreenFrameSink sink;
    private TextureReadback? readback;
    private volatile int requestedWidth;
    private volatile int requestedHeight;

    /// <summary>
    /// Creates the exporter of a view: the back buffer follows the size of the view (UI thread).
    /// </summary>
    public OffscreenFrameExporter(OffscreenGameView view)
        : this((IOffscreenFrameSink)view)
    {
        view.PixelSizeChanged += OnPixelSizeChanged;
        var size = view.PixelSize;
        if (size.Width > 0 && size.Height > 0)
            OnPixelSizeChanged(view, size);
    }

    /// <summary>
    /// Creates an exporter that reads the frames back into <paramref name="sink"/>.
    /// </summary>
    internal OffscreenFrameExporter(IOffscreenFrameSink sink)
    {
        this.sink = sink;
    }

    /// <summary>
    /// Gets or sets the presenter of the GPU interop, or <c>null</c> to read the frames back.
    /// </summary>
    public GpuFramePresenter? GpuPresenter { get; set; }

    /// <summary>
    /// Gets the size the view asked for (device pixels), which <see cref="ApplyRequestedSize"/> gives the back buffer.
    /// </summary>
    public PixelSize RequestedSize => new(requestedWidth, requestedHeight);

    /// <summary>
    /// Resizes the back buffer to the size of the view (game thread, between two frames).
    /// </summary>
    public void ApplyRequestedSize(GraphicsDeviceManager graphicsDeviceManager)
    {
        var (width, height) = (requestedWidth, requestedHeight);
        if (width <= 0 || height <= 0)
            return;
        if (graphicsDeviceManager.PreferredBackBufferWidth == width && graphicsDeviceManager.PreferredBackBufferHeight == height)
            return;
        graphicsDeviceManager.PreferredBackBufferWidth = width;
        graphicsDeviceManager.PreferredBackBufferHeight = height;
        graphicsDeviceManager.ApplyChanges();
    }

    /// <summary>
    /// Hands the frame over to the view (game thread, before the command list of the frame is closed).
    /// </summary>
    public void EndFrame(CommandList commandList, Texture backBuffer)
    {
        if (GpuPresenter is { IsActive: true })
        {
            GpuPresenter.CopyFrame(commandList, backBuffer);
            return;
        }
        PublishNewestFrame();
        readback ??= new TextureReadback(backBuffer.GraphicsDevice);
        readback.Copy(commandList, backBuffer);
    }

    /// <summary>
    /// Completes the frame after its command list was submitted (game thread).
    /// </summary>
    public void AfterSubmit()
    {
        GpuPresenter?.AfterSubmit();
    }

    public void Dispose()
    {
        GpuPresenter?.Dispose();
        readback?.Dispose();
    }

    private void OnPixelSizeChanged(object? sender, PixelSize size)
    {
        requestedWidth = size.Width;
        requestedHeight = size.Height;
    }

    private unsafe void PublishNewestFrame()
    {
        // The newest frame the GPU is done with: TryGetData reads the copy whose footprint IsReady and Footprint found
        if (readback is not { IsReady: true })
            return;

        var frame = readback.Footprint;
        var format = ToAvaloniaFormat(frame.Format);
        var bitmap = sink.AcquireBitmap(frame.Width, frame.Height, format);
        bool copied;
        using (var buffer = bitmap.Lock())
        {
            var span = new Span<byte>((void*)buffer.Address, buffer.RowBytes * buffer.Size.Height);
            if (buffer.RowBytes == frame.RowSize)
            {
                copied = readback.TryGetData(span);
            }
            else
            {
                var pixels = new byte[frame.TightSize];
                copied = readback.TryGetData<byte>(pixels);
                for (var y = 0; copied && y < frame.Height; y++)
                    pixels.AsSpan(y * frame.RowSize, frame.RowSize).CopyTo(span.Slice(y * buffer.RowBytes));
            }
        }
        if (copied)
            sink.PublishBitmap(bitmap);
    }

    private static AvaloniaPixelFormat ToAvaloniaFormat(StridePixelFormat format)
    {
        return format.ToNonSRgb() switch
        {
            StridePixelFormat.B8G8R8A8_UNorm or StridePixelFormat.B8G8R8X8_UNorm => AvaloniaPixelFormat.Bgra8888,
            StridePixelFormat.R8G8B8A8_UNorm => AvaloniaPixelFormat.Rgba8888,
            _ => throw new NotSupportedException($"The back buffer format {format} has no Avalonia bitmap format."),
        };
    }
}
