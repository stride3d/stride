// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

public partial class Buffer
{
    /// <summary>
    ///   Helper methods for creating <strong>read-back Buffers</strong>: Buffers the GPU copies into and the CPU reads.
    /// </summary>
    /// <remarks>
    ///   A read-back Buffer is <see cref="CpuAccess.Read"/> and has no bind flags: the GPU only copies into it, with
    ///   <see cref="CommandList.CopyBuffer"/> or <see cref="CommandList.CopyTextureToBuffer"/>, and the CPU reads it with
    ///   <see cref="ReadBack{T}(CommandList)"/> or <see cref="Map"/>. <see cref="BufferReadback"/> and
    ///   <see cref="TextureReadback"/> keep one and read it without waiting.
    /// </remarks>
    public static class Readback
    {
        /// <summary>
        ///   Creates a new read-back Buffer.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="sizeInBytes">The size of the Buffer, in bytes.</param>
        /// <returns>A new read-back Buffer.</returns>
        public static Buffer New(GraphicsDevice device, int sizeInBytes)
            => Buffer.New(device, sizeInBytes, BufferFlags.None, CpuAccess.Read);
    }
}
