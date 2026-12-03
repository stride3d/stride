// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Storage;

public class DigestStream : OdbStreamWriter
{
    private ObjectIdBuilder builder;

    public override ObjectId CurrentHash
    {
        get
        {
            return builder.ComputeHash();
        }
    }

    public DigestStream(Stream stream) : base(stream, null)
    {
    }

    internal DigestStream(Stream stream, string temporaryName) : base(stream, temporaryName)
    {
    }

    public void Reset()
    {
        Position = 0;
        builder.Reset();
    }

    public override void WriteByte(byte value)
    {
        builder.WriteByte(value);
        WriteToStream(new ReadOnlySpan<byte>(in value));
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        builder.Write(buffer, offset, count);
        WriteToStream(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        builder.Write(buffer);
        WriteToStream(buffer);
    }
}
