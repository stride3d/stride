// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stride.Core;
using Stride.Core.Serialization.Contents;

namespace Stride.Graphics.Data
{
    /// <summary>
    /// Content of a GPU buffer (vertex buffer, index buffer, etc...).
    /// </summary>
    [DataContract]
    [ContentSerializer(typeof(DataContentSerializerWithReuse<BufferData>))]
    public class BufferData
    {
        public BufferData()
        {
        }

        public BufferData(BufferFlags bufferFlags, byte[] content)
        {
            Content = content;
            BufferFlags = bufferFlags;
        }

        /// <summary>
        /// Gets or sets the buffer content.
        /// </summary>
        /// <value>
        /// The buffer content.
        /// </value>
        public byte[] Content { get; set; }

        /// <summary>
        /// Buffer flags describing the type of buffer.
        /// </summary>
        public BufferFlags BufferFlags { get; set; }

        /// <summary>
        /// How the CPU reaches the memory of the buffer.
        /// </summary>
        public CpuAccess CpuAccess { get; set; }

        /// <summary>
        /// The size of the structure (in bytes) when it represents a structured/typed buffer.
        /// </summary>
        public int StructureByteStride { get; set; }

        /// <summary>
        /// Creates a new instance of <see cref="BufferData"/> from a typed buffer.
        /// </summary>
        /// <typeparam name="T">Type of the element to store in the buffer data.</typeparam>
        /// <param name="bufferFlags">The flags indicating the type of buffer</param>
        /// <param name="content">An array of data</param>
        /// <returns>A buffer data.</returns>
        public static BufferData New<T>(BufferFlags bufferFlags, T[] content) where T : struct
        {
            var sizeOf = Unsafe.SizeOf<T>() * content.Length;
            var buffer = new byte[sizeOf];
            var source = MemoryMarshal.AsBytes(content.AsSpan());
            source.CopyTo(buffer.AsSpan());
            return new BufferData(bufferFlags, buffer);
        }
    }
}
