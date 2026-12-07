// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Threading;

using Silk.NET.Core.Native;
using Silk.NET.DXGI;
using Silk.NET.Direct3D12;

using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics;

public unsafe partial class GraphicsDevice
{
    /// <summary>
    ///   Provides helper functionality for managing and synchronizing Direct3D 12 fence operations,
    ///   enabling CPU-GPU synchronization and signaling within a Graphics Device context.
    /// </summary>
    /// <remarks>
    ///   Values are signaled in order: <see cref="Signal"/> uses <see cref="NextFenceValue"/>, then increments it.
    ///   <para/>
    ///   Call <see cref="Dispose"/> to release the Direct3D 12 fence.
    /// </remarks>
    internal sealed class FenceHelper : IDisposable
    {
        private readonly object lockObject = new();

        /// <summary>
        ///   Gets the internal Direct3D 12 Fence.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        public ComPtr<ID3D12Fence> Fence => ToComPtr(fence);
        private readonly ID3D12Fence* fence;

        private ulong nextFenceValue = 1;
        private ulong lastSignaledValue;
        private ulong lastCompletedFence;

        // An event used to signal when the fence has been completed
        [ThreadStatic]
        private static AutoResetEvent fenceEvent;


        /// <summary>
        ///   Initializes a new instance of the <see cref="FenceHelper"/> class, creating
        ///   a Direct3D 12 fence for GPU synchronization.
        /// </summary>
        /// <param name="graphicsDevice">
        ///   The Graphics Device used to create the underlying Direct3D 12 fence. Cannot be <see langword="null"/>.
        /// </param>
        /// <remarks>The fence is initialized with a value of 0.</remarks>
        public FenceHelper(GraphicsDevice graphicsDevice)
        {
            // Fences for next frame and resource cleaning
            HResult result = graphicsDevice.nativeDevice->CreateFence(InitialValue: 0, FenceFlags.None, out ComPtr<ID3D12Fence> gfxFence);

            if (result.IsFailure)
                result.Throw();

            fence = gfxFence.Handle;
        }


        /// <summary>
        ///   Gets the fence value the next <see cref="Signal"/> will use.
        /// </summary>
        public ulong NextFenceValue => Volatile.Read(ref nextFenceValue);

        /// <summary>
        ///   Gets the last fence value a Command Queue was asked to signal, or 0 if none was.
        /// </summary>
        public ulong LastSignaledValue => Volatile.Read(ref lastSignaledValue);

        /// <summary>
        ///   Gets the last fence value known to be completed by the GPU.
        /// </summary>
        public ulong LastCompletedFence => Volatile.Read(ref lastCompletedFence);


        /// <summary>
        ///   Determines whether the specified fence value has been completed by a Command Queue.
        /// </summary>
        /// <param name="fenceValue">The fence value to check for completion.</param>
        /// <returns>
        ///   <see langword="true"/> if the specified fence value has been completed;
        ///   otherwise, <see langword="false"/>.
        /// </returns>
        internal bool IsFenceCompleteInternal(ulong fenceValue)
        {
            // Try to avoid checking the fence if possible
            if (fenceValue <= LastCompletedFence)
                return true;

            return fenceValue <= UpdateLastCompletedFence(fence->GetCompletedValue());
        }

        /// <summary>
        ///   Waits for the specified fence value to be signaled by a Command Queue,
        ///   blocking the calling thread if necessary.
        /// </summary>
        /// <param name="fenceValue">The fence value to wait for.</param>
        /// <exception cref="InvalidOperationException">
        ///   <paramref name="fenceValue"/> has not been signaled yet, so the wait would never end.
        /// </exception>
        /// <remarks>
        ///   <para>
        ///     This method ensures that the specified fence value has been reached before continuing execution.
        ///     If the fence value is already complete, the method returns immediately. Otherwise, it blocks the
        ///     calling thread until the fence value is signaled.
        ///   </para>
        ///   <para>
        ///     Note that this method uses a lock to synchronize access to the underlying native fence,
        ///     which may cause contention in multi-threaded scenarios if multiple threads are waiting
        ///     on different fence values.
        ///   </para>
        /// </remarks>
        internal void WaitForFenceCPUInternal(ulong fenceValue)
        {
            WaitForFenceCPUInternal(fenceValue, Timeout.Infinite);
        }

        /// <summary>
        ///   Waits for the specified fence value to be signaled by a Command Queue, blocking
        ///   the calling thread up to <paramref name="millisecondsTimeout"/>.
        /// </summary>
        /// <param name="fenceValue">The fence value to wait for.</param>
        /// <param name="millisecondsTimeout">
        ///   The maximum time to wait, or <see cref="Timeout.Infinite"/> to wait indefinitely.
        /// </param>
        /// <returns>
        ///   <see langword="true"/> if the fence value was reached;
        ///   <see langword="false"/> if the wait timed out.
        /// </returns>
        /// <exception cref="InvalidOperationException">
        ///   <paramref name="fenceValue"/> has not been signaled yet, so the wait would never end.
        /// </exception>
        internal bool WaitForFenceCPUInternal(ulong fenceValue, int millisecondsTimeout)
        {
            if (IsFenceCompleteInternal(fenceValue))
                return true;

            ThrowIfNotSignaled(fenceValue);

            // TODO: D3D12: In case of concurrency, this lock could end up blocking too long a second thread with lower fenceValue than the first one
            lock (lockObject)
            {
                var localFenceEvent = fenceEvent ??= new AutoResetEvent(initialState: false);

                fence->SetEventOnCompletion(fenceValue, (void*) localFenceEvent.GetSafeWaitHandle().DangerousGetHandle());
                if (!localFenceEvent.WaitOne(millisecondsTimeout))
                {
                    // A late completion would still signal the abandoned event; replace it so the
                    // next wait on this thread cannot wake up spuriously.
                    fenceEvent = new AutoResetEvent(initialState: false);
                    return false;
                }
                UpdateLastCompletedFence(fenceValue);
                return true;
            }
        }

        /// <summary>
        ///   Signals <see cref="NextFenceValue"/> from the GPU (i.e., using a Command Queue), then increments it.
        ///   Call under <see cref="QueueLock"/>.
        /// </summary>
        /// <param name="nativeCommandQueue">The Command Queue to signal the fence.</param>
        /// <returns>The signaled fence value.</returns>
        internal ulong Signal(ID3D12CommandQueue* nativeCommandQueue)
        {
            var fenceValue = nextFenceValue;
            HResult result = nativeCommandQueue->Signal(fence, fenceValue);

            if (result.IsFailure)
                result.Throw();

            Volatile.Write(ref lastSignaledValue, fenceValue);
            Volatile.Write(ref nextFenceValue, fenceValue + 1);
            return fenceValue;
        }

        /// <summary>
        ///   Queues a GPU-side wait, and returns immediately.
        ///   A GPU-side wait is where the GPU waits until the specified fence reaches or exceeds the specified value.
        /// </summary>
        /// <param name="nativeCommandQueue">The Command Queue to wait the fence.</param>
        /// <param name="fenceValue">The fence value to wait for.</param>
        internal void Wait(ID3D12CommandQueue* nativeCommandQueue, ulong fenceValue)
        {
            HResult result = nativeCommandQueue->Wait(fence, fenceValue);

            if (result.IsFailure)
                result.Throw();
        }

        // Nothing will ever signal a value above the last signaled one: the wait would never end
        private void ThrowIfNotSignaled(ulong fenceValue)
        {
            var lastSignaled = LastSignaledValue;
            if (fenceValue > lastSignaled)
                throw new InvalidOperationException($"Waiting on fence value {fenceValue}, but the last value signaled is {lastSignaled}.");
        }

        // Several threads update it: it only moves forward
        private ulong UpdateLastCompletedFence(ulong completedValue)
        {
            var current = LastCompletedFence;
            while (completedValue > current)
            {
                var previous = Interlocked.CompareExchange(ref lastCompletedFence, completedValue, current);
                if (previous == current)
                    return completedValue;
                current = previous;
            }
            return current;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            fence->Release();
        }
    }
}
#endif
