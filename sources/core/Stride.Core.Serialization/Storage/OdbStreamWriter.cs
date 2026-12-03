// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Storage;

public abstract class OdbStreamWriter : Stream
{
    protected readonly Stream stream;
    private readonly long initialPosition;
    private bool faulted;

    /// <summary>
    /// Called when the stream is disposed and every write to it succeeded.
    /// </summary>
    public Action<OdbStreamWriter> Disposed;

    /// <summary>
    /// Called instead of <see cref="Disposed"/> when a write to the stream failed: its content is incomplete.
    /// </summary>
    public Action<OdbStreamWriter> Discarded;

    protected OdbStreamWriter(Stream stream, string temporaryName)
    {
        this.stream = stream;
        initialPosition = stream.Position;
        TemporaryName = temporaryName;
    }

    public string TemporaryName;

    public abstract ObjectId CurrentHash { get; }

    public override bool CanRead { get { return false; } }

    public override bool CanSeek { get { return true; } }

    public override bool CanWrite { get { return stream.CanWrite; } }

    // Flush, Seek, Position and Dispose can fail too: a FileStream writes its buffer there.
    public override void Flush()
    {
        try
        {
            stream.Flush();
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    /// <summary>
    /// Writes to the underlying stream, and remembers when that fails.
    /// </summary>
    protected void WriteToStream(ReadOnlySpan<byte> buffer)
    {
        try
        {
            stream.Write(buffer);
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Force hash computation before stream is closed.
        var hash = CurrentHash;
        try
        {
            stream.Dispose();
        }
        catch
        {
            faulted = true;
            throw;
        }
        finally
        {
            (faulted ? Discarded : Disposed)?.Invoke(this);
        }
    }

    public override long Length
    {
        get
        {
            return stream.Length - initialPosition;
        }
    }

    public override long Position
    {
        get
        {
            return stream.Position - initialPosition;
        }
        set
        {
            try
            {
                stream.Position = initialPosition + value;
            }
            catch
            {
                faulted = true;
                throw;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new InvalidOperationException();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        try
        {
            return stream.Seek(offset, origin);
        }
        catch
        {
            faulted = true;
            throw;
        }
    }

    public override void SetLength(long value)
    {
        throw new InvalidOperationException();
    }
}
