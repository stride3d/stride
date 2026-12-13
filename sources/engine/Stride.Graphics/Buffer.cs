// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
//
// Copyright (c) 2010-2012 SharpDX - Alexandre Mutel
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Core.UnsafeExtensions;
using Stride.Graphics.Data;

namespace Stride.Graphics
{
    /// <summary>
    ///   All-in-one GPU Buffer that is able to represent many types of Buffers (shader Constant Buffers, Structured Buffers,
    ///   Raw Buffers, Argument Buffers, etc.).
    /// </summary>
    /// <remarks>
    ///   <para><see cref="Buffer"/> constains static methods for creating new Buffers by specifying all their characteristics.</para>
    ///   <para>
    ///     Also look for the following static methods that aid in the creation of specific kinds of Buffers:
    ///     <see cref="Buffer.Argument"/> (for <strong>Argument Buffers</strong>), <see cref="Buffer.Constant"/> (for <strong>Constant Buffers</strong>),
    ///     <see cref="Buffer.Index"/> (for <strong>Index Buffers</strong>), <see cref="Buffer.Raw"/> (for <strong>Raw Buffers</strong>),
    ///     <see cref="Buffer.Structured"/> (for <strong>Structured Buffers</strong>), <see cref="Buffer.Typed"/> (for <strong>Typed Buffers</strong>),
    ///     and <see cref="Buffer.Vertex"/> (for <strong>Vertex Buffers</strong>).
    ///   </para>
    ///   <para>Consult the documentation of your graphics API for more information on each kind of Buffer.</para>
    /// </remarks>
    /// <seealso cref="Buffer{T}"/>
    /// <seealso cref="Buffer.Argument"/>
    /// <seealso cref="Buffer.Constant"/>
    /// <seealso cref="Buffer.Index"/>
    /// <seealso cref="Buffer.Raw"/>
    /// <seealso cref="Buffer.Structured"/>
    /// <seealso cref="Buffer.Typed"/>
    /// <seealso cref="Buffer.Vertex"/>
    [DataSerializer(typeof(BufferSerializer))]
    [ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<Buffer>), Profile = "Content")]
    [ContentSerializer(typeof(DataContentSerializer<Buffer>))]
    public partial class Buffer : GraphicsResource
    {
        protected int elementCount;
        private BufferDescription bufferDescription;


        public Buffer() { }

        /// <summary>
        ///   Initializes a new instance of the <see cref="Buffer"/> class.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/> the Buffer belongs to.</param>
        protected Buffer(GraphicsDevice device) : base(device) { }

        /// <summary>
        ///   Initializes a new instance of the <see cref="Buffer"/> class.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/> the Buffer belongs to.</param>
        /// <param name="name">
        ///   A string to use as a name for identifying the Buffer. Useful when debugging.
        ///   Specify <see langword="null"/> to use the type's name instead.
        /// </param>
        protected Buffer(GraphicsDevice device, string? name) : base(device, name) { }


        /// <summary>
        ///   Gets a description of the Buffer.
        /// </summary>
        public BufferDescription Description => bufferDescription;

        /// <summary>
        ///   Gets how the CPU reaches the memory of the Buffer.
        /// </summary>
        public CpuAccess CpuAccess => bufferDescription.CpuAccess;

        /// <summary>
        ///   Gets a combination of flags describing the type of the Buffer.
        /// </summary>
        public BufferFlags Flags => bufferDescription.BufferFlags;

        /// <summary>
        ///   Gets the size of the Buffer in bytes.
        /// </summary>
        public int SizeInBytes => bufferDescription.SizeInBytes;

        /// <summary>
        ///   Gets the size of the structure (in bytes) when the Buffer represents a typed / structured buffer.
        /// </summary>
        public int StructureByteStride => bufferDescription.StructureByteStride;

        /// <summary>
        ///   Gets the number of elements in the Buffer.
        /// </summary>
        /// <remarks>
        ///   This value is valid for Structured Buffers, Raw Buffers, and Index Buffers that are used as a Shared Resource View.
        /// </remarks>
        public int ElementCount
        {
            get => elementCount;
            protected set => elementCount = value;
        }

        /// <summary>
        ///   Gets a combination of flags describing how a View over the Buffer should behave.
        /// </summary>
        public BufferFlags ViewFlags { get; private set; }

        /// <summary>
        ///   Gets the format of the elements of the Buffer as interpreted through a View.
        /// </summary>
        public PixelFormat ViewFormat { get; private set; }

        /// <summary>
        ///   Gets or sets the initial Append / Consume Buffer counter offset.
        /// </summary>
        /// <value>
        ///    A value of -1 indicates the current offset should be kept.
        ///    Any other values set the hidden counter for that Appendable / Consumable Buffer.
        ///    The default value is -1.
        /// </value>
        /// <remarks>
        ///   This value is only relevant for Buffers which have the <see cref="BufferFlags.StructuredAppendBuffer"/> or
        ///   <see cref="BufferFlags.StructuredCounterBuffer"/> flags, otherwise it is ignored.
        /// </remarks>
        public int InitialCounterOffset { get; set; } = -1;


        /// <summary>
        ///   Returns a staging Buffer that can be read / written by the CPU that is equivalent to the Buffer.
        /// </summary>
        /// <returns>A new instance of the Buffer as a staging resource.</returns>
        public Buffer ToStaging()
        {
            var stagingDesc = Description with { CpuAccess = CpuAccess.Read, BufferFlags = BufferFlags.None };

            var buffer = GraphicsDevice.IsDebugMode
                ? new Buffer(GraphicsDevice, GetDebugName(in stagingDesc, elementType: null, ElementCount))
                : new Buffer(GraphicsDevice, Name);

            return buffer.InitializeFromImpl(in stagingDesc, BufferFlags.None, ViewFormat, dataPointer: IntPtr.Zero);
        }

        /// <summary>
        ///   Returns a new Buffer with exactly the same characteristics as the Buffer, but does not copy its contents.
        /// </summary>
        /// <returns>A clone of the Buffer.</returns>
        public Buffer Clone()
        {
            return new Buffer(GraphicsDevice, Name).InitializeFromImpl(in bufferDescription, ViewFlags, ViewFormat, dataPointer: IntPtr.Zero);
        }

        #region Initialization

        /// <summary>
        ///   Initializes this <see cref="Buffer"/> instance with the provided options.
        /// </summary>
        /// <param name="description">A <see cref="BufferDescription"/> structure describing the Buffer characteristics.</param>
        /// <param name="viewFlags">A combination of flags determining how the Views over the Buffer should behave.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="dataPointer">The data pointer to the data to initialize the Buffer with.</param>
        /// <returns>This same instance of <see cref="Buffer"/> already initialized.</returns>
        protected partial Buffer InitializeFromImpl(ref readonly BufferDescription description, BufferFlags viewFlags, PixelFormat viewFormat, IntPtr dataPointer);

        #endregion

        #region Debug

        /// <summary>
        ///   Generates a debug-friendly name for the Buffer based on its usage, flags, and size.
        /// </summary>
        /// <param name="bufferDescription">The description of the Buffer.</param>
        /// <param name="elementType">The name of the type of the elements in the Buffer.</param>
        /// <param name="elementSize">The size in bytes of an element in the Buffer.</param>
        /// <returns>A string representing the debug name of the Buffer.</returns>
        private static string GetDebugName(ref readonly BufferDescription bufferDescription, string? elementType = null, int elementSize = 0)
        {
            return GetDebugName(bufferDescription.CpuAccess, bufferDescription.BufferFlags, bufferDescription.SizeInBytes, elementType, elementSize);
        }

        /// <summary>
        ///   Generates a debug-friendly name for the Buffer based on its usage, flags, and size.
        /// </summary>
        /// <param name="bufferUsage">The buffer usage.</param>
        /// <param name="bufferFlags">The buffer flags.</param>
        /// <param name="sizeInBytes">The buffer size in bytes.</param>
        /// <param name="elementType">The name of the type of the elements in the Buffer.</param>
        /// <param name="elementSize">The size in bytes of an element in the Buffer.</param>
        /// <returns>A string representing the debug name of the Buffer.</returns>
        private static string GetDebugName(CpuAccess bufferUsage, BufferFlags bufferFlags, int sizeInBytes, string? elementType = null, int elementSize = 0)
        {
            var usage = bufferUsage != CpuAccess.None
                ? $"{bufferUsage} "
                : string.Empty;

            var flags = bufferFlags switch
            {
                BufferFlags.ConstantBuffer => "Constant Buffer",
                BufferFlags.IndexBuffer => "Index Buffer",
                BufferFlags.VertexBuffer => "Vertex Buffer",
                BufferFlags.ArgumentBuffer => "Argument Buffer",
                BufferFlags.RawBuffer => "Raw Buffer",
                BufferFlags.StructuredAppendBuffer => "Structured Append Buffer",
                BufferFlags.StructuredCounterBuffer => "Structured Counter Buffer",

                _ => "Buffer"
            };
            var typeOfElement = elementType is not null ? $" of {elementType}" : string.Empty;
            var elementCount = elementSize > 0 && elementSize < sizeInBytes
                ? sizeInBytes / elementSize
                : 0;
            var elements = elementCount > 0 ? $", {elementCount} elements" : string.Empty;

            return $"{usage}{flags}{typeOfElement} ({sizeInBytes} bytes{elements})";
        }

        #endregion

        /// <summary>
        ///   Records a copy of the Buffer for the CPU to read once the GPU has run it. It never waits.
        /// </summary>
        /// <typeparam name="T">The type of the elements to read.</typeparam>
        /// <param name="commandList">The Command List that records the copy.</param>
        /// <returns>
        ///   The data on its way: as many elements of <typeparamref name="T"/> as the Buffer holds whole. Read it in a later
        ///   frame with <see cref="PendingReadback{T}.TryGetData"/>, or block until the GPU has run the copy with
        ///   <see cref="PendingReadback{T}.Wait()"/>.
        /// </returns>
        /// <remarks>
        ///   A <see cref="CpuAccess.Read"/> Buffer is read in place, once the GPU has run the copies into it; any other one is
        ///   copied into a read-back Buffer of the pool of the device. To read the same Buffer each frame, use a
        ///   <see cref="BufferReadback"/>.
        /// </remarks>
        public unsafe PendingReadback<T> ReadBack<T>(CommandList commandList) where T : unmanaged
            => ReadBack<T>(commandList, offset: 0, count: SizeInBytes / sizeof(T));

        /// <summary>
        ///   Records a copy of a range of the Buffer for the CPU to read once the GPU has run it. It never waits.
        /// </summary>
        /// <typeparam name="T">The type of the elements to read.</typeparam>
        /// <param name="commandList">The Command List that records the copy.</param>
        /// <param name="offset">The index of the first element to read, in elements of <typeparamref name="T"/>.</param>
        /// <param name="count">The number of elements to read.</param>
        /// <returns>
        ///   The data on its way. Read it in a later frame with <see cref="PendingReadback{T}.TryGetData"/>, or block until
        ///   the GPU has run the copy with <see cref="PendingReadback{T}.Wait()"/>.
        /// </returns>
        /// <remarks>
        ///   A <see cref="CpuAccess.Read"/> Buffer is read in place, once the GPU has run the copies into it; any other one is
        ///   copied into a read-back Buffer of the pool of the device. To read the same Buffer each frame, use a
        ///   <see cref="BufferReadback"/>.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The range is not all in the Buffer.</exception>
        public unsafe PendingReadback<T> ReadBack<T>(CommandList commandList, int offset, int count) where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(commandList);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            var byteOffset = (long) offset * sizeof(T);
            var size = (long) count * sizeof(T);
            if (byteOffset + size > SizeInBytes)
                throw new ArgumentOutOfRangeException(nameof(count), $"Bytes {byteOffset} to {byteOffset + size} are not all in the Buffer ({SizeInBytes} bytes).");

            var footprint = new TextureFootprint(byteOffset, RowPitch: (int) size, RowCount: 1, RowSize: (int) size, Width: (int) size, Height: 1, Depth: 1, PixelFormat.None);
            var pool = GraphicsDevice.Readbacks;
            if (CpuAccess == CpuAccess.Read)
            {
                var borrowed = pool.Borrow(this, commandList);
                return new PendingReadback<T>(pool, borrowed.Index, pool.Recorded(borrowed, footprint), count);
            }

            var slot = pool.Acquire(size, commandList);
            try
            {
                if (size > 0)
                    commandList.CopyBuffer(this, byteOffset, slot.Buffer, destinationOffset: 0, size);
            }
            catch
            {
                pool.Abandon(slot);
                throw;
            }
            return new PendingReadback<T>(pool, slot.Index, pool.Recorded(slot, footprint with { Offset = 0 }), count);
        }

        #region GetData: Reading data from the Buffer

        /// <summary>
        ///   Gets the contents of the Buffer as an array of data.
        /// </summary>
        /// <typeparam name="TData">The type of the data to read from the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <returns>An array of data with the contents of the Buffer.</returns>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        ///   <para>
        ///     It copies the Buffer into a temporary staging Buffer, submits the Command List and waits for the GPU: for tools
        ///     and tests. In frame code, read back with a <see cref="BufferReadback"/>, which doesn't wait.
        ///   </para>
        /// </remarks>
        public unsafe TData[] GetData<TData>(CommandList commandList) where TData : unmanaged
        {
            var toData = new TData[SizeInBytes / sizeof(TData)];
            GetData(commandList, toData);
            return toData;
        }

        /// <summary>
        ///   Copies the contents of the Buffer to an array of data.
        /// </summary>
        /// <typeparam name="TData">The type of the data to read from the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="toData">The destination array where to copy the Buffer contents.</param>
        /// <exception cref="ArgumentException">
        ///   The length of the destination data buffer (<paramref name="toData"/>) is larger than the size of the Buffer.
        /// </exception>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        ///   <para>
        ///     It copies the Buffer into a temporary staging Buffer, submits the Command List and waits for the GPU: for tools
        ///     and tests. In frame code, read back with a <see cref="BufferReadback"/>, which doesn't wait.
        ///   </para>
        /// </remarks>
        public void GetData<TData>(CommandList commandList, TData[] toData) where TData : unmanaged
        {
            // Get data from this resource
            if (Description.CpuAccess == CpuAccess.Read)
            {
                // Directly if this is a staging resource
                GetData(commandList, this, toData);
            }
            else
            {
                // Inefficient way to use the Copy method using dynamic staging Buffer
                using var throughStaging = ToStaging();
                GetData(commandList, throughStaging, toData);
            }
        }

        /// <summary>
        ///   Gets a single data element of the Buffer.
        /// </summary>
        /// <typeparam name="TData">The type of the data to read from the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="toData">When this method returns, contains the element read from the Buffer.</param>
        /// <exception cref="ArgumentException">
        ///   The length of the destination data buffer (<paramref name="toData"/>) is larger than the size of the Buffer.
        /// </exception>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        ///   <para>
        ///     It copies the Buffer into a temporary staging Buffer, submits the Command List and waits for the GPU: for tools
        ///     and tests. In frame code, read back with a <see cref="BufferReadback"/>, which doesn't wait.
        ///   </para>
        /// </remarks>
        public void GetData<TData>(CommandList commandList, ref TData toData) where TData : unmanaged
        {
            // Get data from this resource
            if (Description.CpuAccess == CpuAccess.Read)
            {
                // Directly if this is a staging resource
                GetData(commandList, this, ref toData);
            }
            else
            {
                // Inefficient way to use the Copy method using dynamic staging Buffer
                using var throughStaging = ToStaging();
                GetData(commandList, throughStaging, ref toData);
            }
        }

        /// <summary>
        ///   Copies a single data element of the Buffer from GPU memory to data on CPU memory using a specific staging resource.
        /// </summary>
        /// <typeparam name="TData">The type of the data to read from the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="stagingBuffer">The staging buffer used to transfer the data from GPU memory.</param>
        /// <param name="toData">When this method returns, contains the element read from the Buffer.</param>
        /// <exception cref="ArgumentException">
        ///   The length of the destination data buffer (<paramref name="toData"/>) is larger than the size of the Buffer.
        /// </exception>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        /// </remarks>
        public void GetData<TData>(CommandList commandList, Buffer stagingBuffer, ref TData toData) where TData : unmanaged
        {
            GetData(commandList, stagingBuffer, MemoryMarshal.CreateSpan(ref toData, 1));
        }

        /// <summary>
        ///   Copies data from the Buffer from GPU memory into an array on CPU memory using a specific staging resource.
        /// </summary>
        /// <typeparam name="TData">The type of the data to read from the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="stagingBuffer">The staging buffer used to transfer the data from GPU memory.</param>
        /// <param name="toData">Array where the read data should be copied.</param>
        /// <exception cref="ArgumentException">
        ///   The length of the destination data buffer (<paramref name="toData"/>) is larger than the size of the Buffer.
        /// </exception>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        /// </remarks>
        public void GetData<TData>(CommandList commandList, Buffer stagingBuffer, TData[] toData) where TData : unmanaged
        {
            GetData(commandList, stagingBuffer, toData.AsSpan());
        }

        /// <summary>
        ///   Copies the contents of the Buffer from GPU memory to a CPU memory pointer using a specific staging resource.
        /// </summary>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="stagingBuffer">The staging buffer used to transfer the data from GPU memory.</param>
        /// <param name="toData">To destination data pointer.</param>
        /// <exception cref="ArgumentException">
        ///   The length of the destination data buffer (<paramref name="toData"/>) is larger than the size of the Buffer.
        /// </exception>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        /// </remarks>
        [Obsolete("This method is obsolete. Use the Span-based methods instead")]
        public unsafe void GetData(CommandList commandList, Buffer stagingBuffer, DataPointer toData)
        {
            GetData(commandList, stagingBuffer, new Span<byte>((void*) toData.Pointer, toData.Size));
        }

        /// <summary>
        ///   Copies the content of the Buffer from GPU memory to a CPU memory pointer using a specific staging resource.
        /// </summary>
        /// <typeparam name="TData">The type of the data to read from the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="stagingBuffer">The staging buffer used to transfer the data from GPU memory.</param>
        /// <param name="toData">To destination span where the read data will be written.</param>
        /// <exception cref="ArgumentException">
        ///   The length of the destination data buffer (<paramref name="toData"/>) is larger than the size of the Buffer.
        /// </exception>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        /// </remarks>
        public unsafe void GetData<TData>(CommandList commandList, Buffer stagingBuffer, Span<TData> toData) where TData : unmanaged
        {
            // Check destination buffer has valid size
            int toDataSizeInBytes = toData.Length * sizeof(TData);
            if (toDataSizeInBytes > SizeInBytes)
                throw new ArgumentException("The length of the destination data buffer is larger than the size of the Buffer");

            // Copy the Buffer to a staging resource
            if (!ReferenceEquals(this, stagingBuffer))
                commandList.Copy(this, stagingBuffer);

            // Map the staging resource to CPU-readable memory
            var mappedResource = commandList.MapSubResource(stagingBuffer, subResourceIndex: 0, MapMode.Read);
            var fromData = new ReadOnlySpan<TData>((void*) mappedResource.DataBox.DataPointer, toData.Length);
            fromData.CopyTo(toData);
            //Utilities.CopyWithAlignmentFallback(pointer, (void*)mappedResource.DataBox.DataPointer, (uint)toDataInBytes);
            commandList.UnmapSubResource(mappedResource);
        }

        #endregion

        #region SetData: Writing data into the Buffer

        /// <summary>
        ///   Copies the contents an array of data on CPU memory into the Buffer in GPU memory.
        /// </summary>
        /// <typeparam name="TData">The type of the data to write into the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="fromData">The data to copy from.</param>
        /// <param name="offsetInBytes">The offset in bytes to write to.</param>
        /// <exception cref="ArgumentException">
        ///   <paramref name="offsetInBytes"/> is only supported for Buffers declared with <see cref="CpuAccess.None"/>.
        /// </exception>
        /// <remarks>
        ///   See <see cref="CommandList.MapSubResource"/> and <see cref="CommandList.UpdateSubResource(GraphicsResource, int, DataBox, ResourceRegion)">CommandList.UpdateSubResource</see> for more information about
        ///   usage and restrictions.
        /// </remarks>
        public void SetData<TData>(CommandList commandList, ref readonly TData fromData, int offsetInBytes = 0) where TData : unmanaged
        {
            SetData(commandList, MemoryMarshal.CreateReadOnlySpan(in fromData, 1), offsetInBytes);
        }

        /// <summary>
        ///   Copies the contents of an array of data on CPU memory into the Buffer in GPU memory.
        /// </summary>
        /// <typeparam name="TData">The type of the data to write into the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="fromData">The array of data to copy from.</param>
        /// <param name="offsetInBytes">The offset in bytes from the start of the Buffer where data is to be written.</param>
        /// <exception cref="ArgumentException">
        ///   <paramref name="offsetInBytes"/> is only supported for Buffers declared with <see cref="CpuAccess.None"/>.
        /// </exception>
        /// <remarks>
        ///   See <see cref="CommandList.MapSubResource"/> and <see cref="CommandList.UpdateSubResource(GraphicsResource, int, DataBox, ResourceRegion)">CommandList.UpdateSubResource</see> for more information about
        ///   usage and restrictions.
        /// </remarks>
        public void SetData<TData>(CommandList commandList, TData[] fromData, int offsetInBytes = 0) where TData : unmanaged
        {
            SetData(commandList, (ReadOnlySpan<TData>) fromData.AsSpan(), offsetInBytes);
        }

        /// <summary>
        ///   Copies data from a pointer to data on CPU memory into the Buffer in GPU memory.
        /// </summary>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="fromData">The pointer to the data to copy from.</param>
        /// <param name="offsetInBytes">The offset in bytes from the start of the Buffer where data is to be written.</param>
        /// <exception cref="ArgumentException">
        ///   <paramref name="offsetInBytes"/> is only supported for Buffers declared with <see cref="CpuAccess.None"/>.
        /// </exception>
        /// <remarks>
        ///   See <see cref="CommandList.MapSubResource"/> and <see cref="CommandList.UpdateSubResource(GraphicsResource, int, DataBox, ResourceRegion)">CommandList.UpdateSubResource</see> for more information about
        ///   usage and restrictions.
        /// </remarks>
        [Obsolete("This method is obsolete. Use the Span-based methods instead")]
        public unsafe void SetData(CommandList commandList, DataPointer fromData, int offsetInBytes = 0)
        {
            SetData(commandList, new ReadOnlySpan<byte>((void*) fromData.Pointer, fromData.Size), offsetInBytes);
        }

        /// <summary>
        ///   Copies data from a span of data on CPU memory into the Buffer in GPU memory.
        /// </summary>
        /// <typeparam name="TData">The type of the data to write into the Buffer.</typeparam>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="fromData">The span of data to copy from.</param>
        /// <param name="offsetInBytes">The offset in bytes from the start of the Buffer where data is to be written.</param>
        /// <exception cref="ArgumentException">
        ///   The length of <paramref name="fromData"/> is larger than the size of the Buffer.
        /// </exception>
        /// <exception cref="ArgumentException">
        ///   <paramref name="offsetInBytes"/> is only supported for Buffers declared with <see cref="CpuAccess.None"/>.
        /// </exception>
        /// <remarks>
        ///   See <see cref="CommandList.MapSubResource"/> and <see cref="CommandList.UpdateSubResource(GraphicsResource, int, DataBox, ResourceRegion)">CommandList.UpdateSubResource</see> for more information about
        ///   usage and restrictions.
        /// </remarks>
        public unsafe void SetData<TData>(CommandList commandList, ReadOnlySpan<TData> fromData, int offsetInBytes = 0) where TData : unmanaged
        {
            // Check size validity of data to copy from
            var fromDataAsBytes = fromData.AsBytes();
            var fromDataSizeInBytes = fromDataAsBytes.Length;
            if (fromDataAsBytes.Length > SizeInBytes)
                throw new ArgumentException("The length of the source data to upload is larger than the size of the Buffer");

            // A Buffer in GPU memory can only be written with UpdateSubresource, which is not optimal but better than nothing
            if (Description.CpuAccess == CpuAccess.None)
            {
                // Set up the dest region inside the Buffer
                if (Description.BufferFlags.HasFlag(BufferFlags.ConstantBuffer))
                {
                    commandList.UpdateSubResource(this, subResourceIndex: 0, fromDataAsBytes);
                }
                else
                {
                    var destRegion = new ResourceRegion(left: offsetInBytes, top: 0, front: 0, right: offsetInBytes + fromDataSizeInBytes, bottom: 1, back: 1);
                    commandList.UpdateSubResource(this, subResourceIndex: 0, fromDataAsBytes, destRegion);
                }
            }
            else
            {
                if (offsetInBytes > 0)
                    throw new ArgumentException($"Offsets are only supported for Buffers declared with {nameof(CpuAccess)}.{nameof(CpuAccess.None)}", nameof(offsetInBytes));

                // Map the Buffer to CPU-writable memory
                var mappedResource = commandList.MapSubResource(this, subResourceIndex: 0, CpuAccess == CpuAccess.Read ? MapMode.Write : MapMode.WriteDiscard);
                var toData = new Span<TData>((void*) mappedResource.DataBox.DataPointer, fromData.Length);
                fromData.CopyTo(toData);
                //Utilities.CopyWithAlignmentFallback((void*)mappedResource.DataBox.DataPointer, pointer, (uint)sizeInBytes);
                commandList.UnmapSubResource(mappedResource);
            }
        }

        #endregion

        // The memory Map returned, until Unmap
        private unsafe byte* mappedMemory;

        /// <summary>
        ///   Gets a value indicating whether the Buffer is mapped with <see cref="Map"/>.
        /// </summary>
        internal unsafe bool IsMapped => mappedMemory is not null;

        /// <summary>
        ///   The number of <see cref="CommandList.MapSubResource"/> of the Buffer not unmapped yet.
        /// </summary>
        internal int SubResourceMapCount;

        /// <summary>
        ///   Maps the memory of a <see cref="CpuAccess.Write"/> or <see cref="CpuAccess.Read"/> Buffer for the CPU,
        ///   until <see cref="Unmap"/> or until the Buffer is disposed.
        /// </summary>
        /// <returns>The memory of the whole Buffer.</returns>
        /// <remarks>
        ///   <para>
        ///     The Buffer stays mapped while the GPU uses it, for as long as the caller wants: calling <see cref="Map"/> again
        ///     returns the same memory, and one <see cref="Unmap"/> ends the mapping. A <see cref="CpuAccess.Write"/> Buffer is
        ///     written in order and never read: reading it is very slow. A <see cref="CpuAccess.Read"/> Buffer is read
        ///     back, and can be written too.
        ///   </para>
        ///   <para>
        ///     <see cref="Map"/> never waits for the GPU: the caller does, with the <see cref="GpuSyncPoint"/> of the submissions
        ///     (returned by <see cref="GraphicsDevice.ExecuteCommandList"/> and <see cref="CommandList.Flush"/>). Before
        ///     reading what the GPU copied into the Buffer, wait for the submission of the copy. Before writing again what the
        ///     GPU reads, wait for the last submission that read it.
        ///   </para>
        ///   <para>
        ///     While the Buffer is mapped, <see cref="CommandList.MapSubResource"/> and <see cref="SetData{TData}(CommandList, ReadOnlySpan{TData}, int)"/>
        ///     can't map it, and <see cref="CommandList.MapSubResource"/> keeps <see cref="Map"/> from mapping it. To get a
        ///     pointer, use <see langword="fixed"/> on the span; to see it as another type, <see cref="System.Runtime.InteropServices.MemoryMarshal.Cast{TFrom, TTo}(Span{TFrom})"/>.
        ///   </para>
        ///   <para>
        ///     <see cref="Map"/> and <see cref="Unmap"/> record no command, so any thread can call them, while other threads
        ///     record and submit; but not two threads at once for the same Buffer.
        ///   </para>
        /// </remarks>
        /// <example>
        ///   Reading back a Buffer the GPU wrote:
        ///   <code>
        ///   commandList.Copy(gpuBuffer, readbackBuffer);
        ///   device.ExecuteCommandList(commandList.Close()).Wait();
        ///   var values = MemoryMarshal.Cast&lt;byte, int&gt;(readbackBuffer.Map());
        ///   Use(values);
        ///   readbackBuffer.Unmap();
        ///   </code>
        ///   Writing a Buffer the GPU reads, once per frame:
        ///   <code>
        ///   lastRead.Wait();
        ///   WriteInstances(instanceBuffer.Map());
        ///   commandList.Reset();
        ///   commandList.Draw(...);
        ///   lastRead = device.ExecuteCommandList(commandList.Close());
        ///   </code>
        /// </example>
        /// <exception cref="NotSupportedException">
        ///   The device can't map Buffers this way: see <see cref="GraphicsDeviceFeatures.HasBufferMapping"/>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        ///   The Buffer is a <see cref="CpuAccess.None"/> Buffer, or it is mapped with <see cref="CommandList.MapSubResource"/>.
        /// </exception>
        public unsafe Span<byte> Map()
        {
            if (!GraphicsDevice.Features.HasBufferMapping)
                throw new NotSupportedException($"{GraphicsDevice.Platform} can't keep a Buffer mapped while the GPU uses it: map it with {nameof(CommandList)}.{nameof(CommandList.MapSubResource)}.");
            if (CpuAccess == CpuAccess.None)
                throw new InvalidOperationException($"Only a {nameof(CpuAccess)}.{nameof(CpuAccess.Write)} or {nameof(CpuAccess)}.{nameof(CpuAccess.Read)} Buffer can be mapped.");

            if (mappedMemory is null)
            {
                if (SubResourceMapCount > 0)
                    throw new InvalidOperationException($"The Buffer is mapped with {nameof(CommandList)}.{nameof(CommandList.MapSubResource)}.");
                mappedMemory = MapImpl();
            }
            return new Span<byte>(mappedMemory, SizeInBytes);
        }

        /// <summary>
        ///   Waits for the GPU copies recorded into the Buffer so far, whose Command List was submitted (see
        ///   <see cref="CommandList.SubmitWritesOf"/>), so that the CPU can read it.
        /// </summary>
        /// <remarks>On Direct3D 11 only the render thread calls it: it waits with a map, which uses the immediate context.</remarks>
        /// <exception cref="InvalidOperationException">A Command List that copies into the Buffer has not been submitted.</exception>
        internal void WaitForGpuWrites()
        {
#if STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
            GraphicsDevice.Uploader.SubmitUploadOf(this);
#endif
#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
            if (Volatile.Read(ref UpdatingRecording) != 0)
                throw new InvalidOperationException("A Command List that copies into the Buffer has not been submitted.");
#endif
#if STRIDE_GRAPHICS_API_DIRECT3D11
            // Not the event of the fence: with the software renderer (WARP), the editor's thumbnails take a third longer with it.
            // Nothing copies into a mapped Buffer, so it has nothing to wait for.
            if (!IsMapped)
                WaitUntilReadable(doNotWait: false);
#elif STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
            WriteSyncPoint.Wait();
#endif
        }

        /// <summary>
        ///   Maps the memory of the Buffer for the CPU without the checks of <see cref="Map"/>, until <see cref="Unmap"/>:
        ///   for the read-backs, once the GPU has run the copies into it.
        /// </summary>
        /// <remarks>
        ///   On Direct3D 11 only the render thread calls it: the native map uses the immediate context.
        /// </remarks>
        internal unsafe Span<byte> MapMemory()
        {
            if (mappedMemory is null)
                mappedMemory = MapImpl();
            return new Span<byte>(mappedMemory, SizeInBytes);
        }

        /// <summary>
        ///   Ends the mapping of the Buffer that <see cref="Map"/> started: the memory it returned can no longer be used.
        /// </summary>
        /// <exception cref="InvalidOperationException">The Buffer is not mapped with <see cref="Map"/>.</exception>
        public unsafe void Unmap()
        {
            if (mappedMemory is null)
                throw new InvalidOperationException($"The Buffer is not mapped with {nameof(Map)}.");

            UnmapImpl();
            mappedMemory = null;
        }

        // Throws when the native buffer would change under the memory Map returned
        internal void ThrowIfMapped()
        {
            if (IsMapped)
                throw new InvalidOperationException($"The Buffer is mapped with {nameof(Map)}: call {nameof(Unmap)} first.");
        }

        /// <summary>
        ///   Maps the native memory of the Buffer for the CPU.
        /// </summary>
        private unsafe partial byte* MapImpl();

        /// <summary>
        ///   Unmaps the native memory of the Buffer that <see cref="MapImpl"/> mapped.
        /// </summary>
        private partial void UnmapImpl();

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="description">The description of the Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer New(GraphicsDevice device, BufferDescription description, PixelFormat viewFormat = PixelFormat.None)
        {
            var bufferType = description.BufferFlags;

            var buffer = device.IsDebugMode
                ? new Buffer(device, GetDebugName(in description))
                : new Buffer(device);

            return buffer.InitializeFromImpl(in description, bufferType, viewFormat, dataPointer: IntPtr.Zero);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="bufferSize">Size of the Buffer in bytes.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer New(GraphicsDevice device, int bufferSize, BufferFlags bufferFlags, CpuAccess cpuAccess = CpuAccess.None)
        {
            return New(device, bufferSize, elementSize: 0, bufferFlags, viewFormat: PixelFormat.None, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <typeparam name="T">The type of elements the Buffer will contain.</typeparam>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="elementCount">Number of elements of type <typeparamref name="T"/> the Buffer will contain.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer<T> New<T>(GraphicsDevice device, int elementCount, BufferFlags bufferFlags, CpuAccess cpuAccess = CpuAccess.None) where T : unmanaged
        {
            int elementSize = Unsafe.SizeOf<T>();
            int bufferSize = elementSize * elementCount;

            var description = NewDescription(bufferSize, elementSize, bufferFlags, cpuAccess);

            return new Buffer<T>(device, description, bufferFlags, viewFormat: PixelFormat.None, dataPointer: IntPtr.Zero);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="bufferSize">Size of the Buffer in bytes.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer New(GraphicsDevice device, int bufferSize, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None)
        {
            return New(device, bufferSize, elementSize: 0, bufferFlags, viewFormat, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="bufferSize">Size of the Buffer in bytes.</param>
        /// <param name="elementSize">Size of an element in the Buffer.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer New(GraphicsDevice device, int bufferSize, int elementSize, BufferFlags bufferFlags, CpuAccess cpuAccess = CpuAccess.None)
        {
            return New(device, bufferSize, elementSize, bufferFlags, viewFormat: PixelFormat.None, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="bufferSize">Size of the Buffer in bytes.</param>
        /// <param name="elementSize">Size of an element in the Buffer.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer New(GraphicsDevice device, int bufferSize, int elementSize, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None)
        {
            viewFormat = CheckPixelFormat(bufferFlags, elementSize, viewFormat);

            var description = NewDescription(bufferSize, elementSize, bufferFlags, cpuAccess);

            var buffer = device.IsDebugMode
                ? new Buffer(device, GetDebugName(in description, elementType: null, elementSize))
                : new Buffer(device);

            return buffer.InitializeFromImpl(in description, bufferFlags, viewFormat, dataPointer: IntPtr.Zero);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <typeparam name="T">The type of the element the Buffer will contain.</typeparam>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="value">The initial value for the element in the Buffer.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer<T> New<T>(GraphicsDevice device, ref readonly T value, BufferFlags bufferFlags, CpuAccess cpuAccess = CpuAccess.None) where T : unmanaged
        {
            return New(device, in value, bufferFlags, viewFormat: PixelFormat.None, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <typeparam name="T">The type of the element the Buffer will contain.</typeparam>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="value">The initial value for the element in the Buffer.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static unsafe Buffer<T> New<T>(GraphicsDevice device, ref readonly T value, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None) where T : unmanaged
        {
            int sizeOfT = sizeof(T);
            int bufferSize = sizeOfT;
            int elementSize = bufferFlags.HasFlag(BufferFlags.StructuredBuffer) ? sizeOfT : 0;

            viewFormat = CheckPixelFormat(bufferFlags, elementSize, viewFormat);

            var description = NewDescription(bufferSize, elementSize, bufferFlags, cpuAccess);

            fixed (T* ptrValue = &value)
                return device.IsDebugMode
                    ? new Buffer<T>(device, description, bufferFlags, viewFormat, (nint) ptrValue, GetDebugName(in description, typeof(T).Name, elementSize))
                    : new Buffer<T>(device, description, bufferFlags, viewFormat, (nint) ptrValue);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <typeparam name="T">The type of the elements the Buffer will contain.</typeparam>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="initialValue">The initial data the Buffer will contain.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer<T> New<T>(GraphicsDevice device, T[] initialValue, BufferFlags bufferFlags, CpuAccess cpuAccess = CpuAccess.None) where T : unmanaged
        {
            return New(device, (ReadOnlySpan<T>) initialValue.AsSpan(), bufferFlags, viewFormat: PixelFormat.None, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <typeparam name="T">The type of the elements the Buffer will contain.</typeparam>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="initialValue">The initial value of the Buffer.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer<T> New<T>(GraphicsDevice device, T[] initialValue, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None) where T : unmanaged
        {
            return New(device, (ReadOnlySpan<T>) initialValue.AsSpan(), bufferFlags, viewFormat, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <typeparam name="T">The type of the elements the Buffer will contain.</typeparam>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="initialValues">The initial data the Buffer will contain.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static unsafe Buffer<T> New<T>(GraphicsDevice device, ReadOnlySpan<T> initialValues, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None) where T : unmanaged
        {
            int elementSize = sizeof(T);
            int bufferSize = elementSize * initialValues.Length;

            viewFormat = CheckPixelFormat(bufferFlags, elementSize, viewFormat);

            var description = NewDescription(bufferSize, elementSize, bufferFlags, cpuAccess);

            fixed (void* ptrInitialValue = initialValues)
                return device.IsDebugMode
                    ? new Buffer<T>(device, description, bufferFlags, viewFormat, (nint) ptrInitialValue, GetDebugName(in description, typeof(T).Name, elementSize))
                    : new Buffer<T>(device, description, bufferFlags, viewFormat, (nint) ptrInitialValue);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/> from a byte array.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="initialValues">The initial data the Buffer will contain.</param>
        /// <param name="elementSize">
        ///   The size of an element in bytes.
        ///   <list type="bullet">
        ///     <item>For <strong>Index Buffers</strong> this must be equal to 2 (ths size of <see cref="short"/>) or 4 bytes (the size of <see cref="int"/>).</item>
        ///     <item>For <strong>Structured / Typed Buffers</strong> this must be equal to the size of the element <see langword="struct"/>.</item>
        ///     <item>For other types of Buffers, this can be set to 0.</item>
        ///   </list>
        /// </param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        public static Buffer New(GraphicsDevice device, ReadOnlySpan<byte> initialValues, int elementSize, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None)
        {
            var buffer = device.IsDebugMode
                ? new Buffer(device, GetDebugName(CpuAccess.None, bufferFlags, initialValues.Length, elementType: null, elementSize))
                : new Buffer(device);

            return buffer.InitializeFrom(initialValues, elementSize, bufferFlags, viewFormat, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="dataPointer">The data pointer to the initial data the Buffer will contain.</param>
        /// <param name="elementSize">
        ///   The size of an element in bytes.
        ///   <list type="bullet">
        ///     <item>For <strong>Index Buffers</strong> this must be equal to 2 (ths size of <see cref="short"/>) or 4 bytes (the size of <see cref="int"/>).</item>
        ///     <item>For <strong>Structured / Typed Buffers</strong> this must be equal to the size of the element <see langword="struct"/>.</item>
        ///     <item>For other types of Buffers, this can be set to 0.</item>
        ///   </list>
        /// </param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        [Obsolete("This method is obsolete. Use the span-based methods instead")]
        public static Buffer New(GraphicsDevice device, DataPointer dataPointer, int elementSize, BufferFlags bufferFlags, CpuAccess cpuAccess = CpuAccess.None)
        {
            return New(device, dataPointer, elementSize, bufferFlags, viewFormat: PixelFormat.None, cpuAccess);
        }

        /// <summary>
        ///   Creates a new <see cref="Buffer"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="dataPointer">The data pointer to the initial data the Buffer will contain.</param>
        /// <param name="elementSize">
        ///   The size of an element in bytes.
        ///   <list type="bullet">
        ///     <item>For <strong>Index Buffers</strong> this must be equal to 2 (ths size of <see cref="short"/>) or 4 bytes (the size of <see cref="int"/>).</item>
        ///     <item>For <strong>Structured / Typed Buffers</strong> this must be equal to the size of the element <see langword="struct"/>.</item>
        ///     <item>For other types of Buffers, this can be set to 0.</item>
        ///   </list>
        /// </param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new instance of <see cref="Buffer"/>.</returns>
        [Obsolete("This method is obsolete. Use the span-based methods instead")]
        public static Buffer New(GraphicsDevice device, DataPointer dataPointer, int elementSize, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None)
        {
            int bufferSize = dataPointer.Size;

            viewFormat = CheckPixelFormat(bufferFlags, elementSize, viewFormat);

            var description = NewDescription(bufferSize, elementSize, bufferFlags, cpuAccess);

            var buffer = device.IsDebugMode
                ? new Buffer(device, GetDebugName(in description, elementType: null, elementSize))
                : new Buffer(device);

            return new Buffer(device).InitializeFromImpl(in description, bufferFlags, viewFormat, dataPointer.Pointer);
        }

        /// <summary>
        ///   Initializes this <see cref="Buffer"/> instance with the provided options.
        /// </summary>
        /// <param name="initialValues">The initial data the Buffer will contain.</param>
        /// <param name="elementSize">
        ///   The size of an element in bytes.
        ///   <list type="bullet">
        ///     <item>For <strong>Index Buffers</strong> this must be equal to 2 (ths size of <see cref="short"/>) or 4 bytes (the size of <see cref="int"/>).</item>
        ///     <item>For <strong>Structured / Typed Buffers</strong> this must be equal to the size of the element <see langword="struct"/>.</item>
        ///     <item>For other types of Buffers, this can be set to 0.</item>
        ///   </list>
        /// </param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>This same instance of <see cref="Buffer"/> already initialized.</returns>
        internal unsafe Buffer InitializeFrom(ReadOnlySpan<byte> initialValues, int elementSize, BufferFlags bufferFlags, PixelFormat viewFormat = PixelFormat.None, CpuAccess cpuAccess = CpuAccess.None)
        {
            int bufferSize = initialValues.Length;

            viewFormat = CheckPixelFormat(bufferFlags, elementSize, viewFormat);

            var description = NewDescription(bufferSize, elementSize, bufferFlags, cpuAccess);
            fixed (void* ptrInitialValue = initialValues)
                return InitializeFromImpl(description, bufferFlags, viewFormat, (nint) ptrInitialValue);
        }

        /// <summary>
        ///   Checks the intended format for a <see cref="Buffer"/> is compatible with its type and flags.
        /// </summary>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="elementSize">
        ///   The size of an element in bytes.
        ///   <list type="bullet">
        ///     <item>For <strong>Index Buffers</strong> this must be equal to 2 (ths size of <see cref="short"/>) or 4 bytes (the size of <see cref="int"/>).</item>
        ///     <item>For <strong>Structured / Typed Buffers</strong> this must be equal to the size of the element <see langword="struct"/>.</item>
        ///     <item>For other types of Buffers, this can be set to 0.</item>
        ///   </list>
        /// </param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <returns>The proposed <see cref="PixelFormat"/> to use.</returns>
        /// <exception cref="ArgumentException">
        ///   The <see cref="Buffer"/> is an <strong>Index Buffer</strong> that will be bound as a typed <em>Shader Resource</em>,
        ///   but the <paramref name="elementSize"/> is neither 2 bytes (<c>sizeof(short)</c>) nor 4 bytes (<c>sizeof(int)</c>).
        /// </exception>
        private static PixelFormat CheckPixelFormat(BufferFlags bufferFlags, int elementSize, PixelFormat viewFormat)
        {
            // A raw view has its own format (32-bit words), whatever the index size
            if (!bufferFlags.HasFlag(BufferFlags.IndexBuffer) || !bufferFlags.HasFlag(BufferFlags.ShaderResource) || bufferFlags.HasFlag(BufferFlags.RawBuffer))
                return viewFormat;

            if (elementSize != 2 && elementSize != 4)
                throw new ArgumentException("Element size must be set to sizeof(short) = 2 or sizeof(int) = 4 for Index Buffers if bound as a Shader Resource", nameof(elementSize));

            return elementSize == 2 ? PixelFormat.R16_UInt : PixelFormat.R32_UInt;
        }

        /// <summary>
        ///   Checks that a Buffer with raw views is a whole number of 32-bit words, the unit raw views address.
        /// </summary>
        /// <exception cref="ArgumentException">
        ///   <paramref name="viewFlags"/> has <see cref="BufferFlags.RawBuffer"/> and <paramref name="sizeInBytes"/> is not a multiple of 4.
        /// </exception>
        private static void CheckRawBufferSize(int sizeInBytes, BufferFlags viewFlags)
        {
            if (viewFlags.HasFlag(BufferFlags.RawBuffer) && sizeInBytes % sizeof(uint) != 0)
                throw new ArgumentException($"A raw Buffer must be a multiple of 4 bytes in size (it is {sizeInBytes} bytes): pad its data", nameof(sizeInBytes));
        }

        /// <summary>
        ///   Determines the number of elements and the element format depending on the type of buffer and intended view format.
        /// </summary>
        /// <exception cref="ArgumentException">
        ///   The Buffer is a Shader Resource, but it has no view format, no structure stride and no <see cref="BufferFlags.RawBuffer"/> flag.
        /// </exception>
        private void InitCountAndViewFormat(out int count, ref PixelFormat viewFormat)
        {
            if (Description.StructureByteStride == 0)
            {
                // TODO: The way to calculate the count is not always correct depending on the ViewFlags...etc.
                if (ViewFlags.HasFlag(BufferFlags.RawBuffer))
                {
                    count = Description.SizeInBytes / sizeof(int);
                }
                else if (ViewFlags.HasFlag(BufferFlags.ShaderResource))
                {
                    if (viewFormat == PixelFormat.None)
                        throw new ArgumentException("A Shader Resource Buffer needs a view format, a structure stride (Structured Buffer) or the RawBuffer flag", nameof(viewFormat));

                    count = Description.SizeInBytes / viewFormat.SizeInBytes;
                }
                else
                {
                    count = 0;
                }
            }
            else
            {
                // Structured Buffer
                count = Description.SizeInBytes / Description.StructureByteStride;
                viewFormat = PixelFormat.None;
            }
        }

        /// <summary>
        ///   Composes a new <see cref="BufferDescription"/> structure with the provided options.
        /// </summary>
        /// <param name="bufferSize">The size in bytes of the Buffer.</param>
        /// <param name="elementSize">The size in bytes of each element (in case of a <strong>Structured Buffer</strong>).</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="cpuAccess">How the CPU reaches the memory of the Buffer.</param>
        /// <returns>A new <see cref="BufferDescription"/>.</returns>
        private static BufferDescription NewDescription(int bufferSize, int elementSize, BufferFlags bufferFlags, CpuAccess cpuAccess)
        {
            return new BufferDescription
            {
                SizeInBytes = bufferSize,
                StructureByteStride = bufferFlags.HasFlag(BufferFlags.StructuredBuffer) ? elementSize : 0,
                BufferFlags = bufferFlags,
                CpuAccess = cpuAccess
            };
        }

        /// <summary>
        ///   Replaces the native buffer with a new one initialized with the provided data, keeping the description.
        /// </summary>
        /// <typeparam name="T">The type of the elements the Buffer will contain.</typeparam>
        /// <param name="data">The data to use to recreate the Buffer with.</param>
        public unsafe void Recreate<T>(T[] data) where T : unmanaged
        {
            fixed (void* ptrData = data)
                Recreate((nint) ptrData);
        }
    }

    /// <summary>
    ///   All-in-one GPU buffer that is able to represent many types of Buffers (shader Constant Buffers, Structured Buffers,
    ///   Raw Buffers, Argument Buffers, etc.), but with <strong>typed information</strong>.
    /// </summary>
    /// <typeparam name="T">The type of the elements of the Buffer.</typeparam>
    /// <remarks>
    ///   <para><see cref="Buffer{T}"/> constains static methods for creating new Buffers with typed information by specifying all their characteristics.</para>
    ///   <para>
    ///     Also look for the following static methods that aid in the creation of specific kinds of Buffers:
    ///     <see cref="Buffer.Argument"/> (for <strong>Argument Buffers</strong>), <see cref="Buffer.Constant"/> (for <strong>Constant Buffers</strong>),
    ///     <see cref="Buffer.Index"/> (for <strong>Index Buffers</strong>), <see cref="Buffer.Raw"/> (for <strong>Raw Buffers</strong>),
    ///     <see cref="Buffer.Structured"/> (for <strong>Structured Buffers</strong>), <see cref="Buffer.Typed"/> (for <strong>Typed Buffers</strong>),
    ///     and <see cref="Buffer.Vertex"/> (for <strong>Vertex Buffers</strong>).
    ///   </para>
    ///   <para>You can also check the methods of <see cref="Buffer"/> for creating Buffers with the maximum flexibility.</para>
    ///   <para>Consult the documentation of your graphics API for more information on each kind of Buffer.</para>
    /// </remarks>
    /// <seealso cref="Buffer"/>
    /// <seealso cref="Buffer.Argument"/>
    /// <seealso cref="Buffer.Constant"/>
    /// <seealso cref="Buffer.Index"/>
    /// <seealso cref="Buffer.Raw"/>
    /// <seealso cref="Buffer.Structured"/>
    /// <seealso cref="Buffer.Typed"/>
    /// <seealso cref="Buffer.Vertex"/>
    public class Buffer<T> : Buffer where T : unmanaged
    {
        /// <summary>
        ///   Initializes a new instance of typed <see cref="Buffer{T}"/>.
        /// </summary>
        /// <param name="device">The <see cref="GraphicsDevice"/>.</param>
        /// <param name="description">The description of the Buffer's characteristics.</param>
        /// <param name="bufferFlags">The buffer flags to specify the type of Buffer.</param>
        /// <param name="viewFormat">
        ///   View format used if the Buffer is used as a Shader Resource View,
        ///   or <see cref="PixelFormat.None"/> if not.
        /// </param>
        /// <param name="dataPointer">The data pointer to the initial data the Buffer will contain.</param>
        /// <param name="name">
        ///   A name for the Buffer, used for debugging purposes.
        ///   Specify <see langword="null"/> to not set a name and use the name of the type instead.
        /// </param>
        protected internal Buffer(GraphicsDevice device,
                                  BufferDescription description, BufferFlags bufferFlags, PixelFormat viewFormat,
                                  IntPtr dataPointer,
                                  string? name = null)
            : base(device, name)
        {
            InitializeFromImpl(in description, bufferFlags, viewFormat, dataPointer);

            ElementSize = Unsafe.SizeOf<T>();
            ElementCount = SizeInBytes / ElementSize;
        }

        /// <summary>
        ///   The size of the elements in this <see cref="Buffer{T}"/> (i.e. the size of <typeparamref name="T"/>).
        /// </summary>
        public readonly int ElementSize;

        /// <summary>
        ///   Gets the contents of the Buffer as an array of data.
        /// </summary>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <returns>An array of data with the contents of the Buffer.</returns>
        /// <remarks>
        ///   This method only works when called from the main thread that is accessing the main <see cref="GraphicsDevice"/>.
        ///   <para>
        ///     It copies the Buffer into a temporary staging Buffer, submits the Command List and waits for the GPU: for tools
        ///     and tests. In frame code, read back with a <see cref="BufferReadback"/>, which doesn't wait.
        ///   </para>
        /// </remarks>
        public T[] GetData(CommandList commandList)
        {
            return GetData<T>(commandList);
        }

        /// <summary>
        ///   Copies the contents an array of data on CPU memory into the Buffer in GPU memory.
        /// </summary>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="fromData">The data to copy from.</param>
        /// <param name="offsetInBytes">The offset in bytes to write to.</param>
        /// <exception cref="ArgumentException">
        ///   <paramref name="offsetInBytes"/> is only supported for Buffers declared with <see cref="CpuAccess.None"/>.
        /// </exception>
        /// <remarks>
        ///   See <see cref="CommandList.MapSubResource"/> and <see cref="CommandList.UpdateSubResource(GraphicsResource, int, DataBox, ResourceRegion)">CommandList.UpdateSubResource</see> for more information about
        ///   usage and restrictions.
        /// </remarks>
        public void SetData(CommandList commandList, ref readonly T fromData, int offsetInBytes = 0)
        {
            base.SetData(commandList, in fromData, offsetInBytes);
        }

        /// <summary>
        ///   Copies the contents of an array of data on CPU memory into the Buffer in GPU memory.
        /// </summary>
        /// <param name="commandList">The <see cref="CommandList"/>.</param>
        /// <param name="fromData">The array of data to copy from.</param>
        /// <param name="offsetInBytes">The offset in bytes from the start of the Buffer where data is to be written.</param>
        /// <exception cref="ArgumentException">
        ///   <paramref name="offsetInBytes"/> is only supported for Buffers declared with <see cref="CpuAccess.None"/>.
        /// </exception>
        /// <remarks>
        ///   See <see cref="CommandList.MapSubResource"/> and <see cref="CommandList.UpdateSubResource(GraphicsResource, int, DataBox, ResourceRegion)">CommandList.UpdateSubResource</see> for more information about
        ///   usage and restrictions.
        /// </remarks>
        public void SetData(CommandList commandList, T[] fromData, int offsetInBytes = 0)
        {
            base.SetData(commandList, fromData, offsetInBytes);
        }
    }
}
