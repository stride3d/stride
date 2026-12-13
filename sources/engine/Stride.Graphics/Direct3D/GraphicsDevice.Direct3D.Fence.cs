// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Threading;

using Silk.NET.Core.Native;
#if STRIDE_GRAPHICS_API_DIRECT3D11
using Silk.NET.Direct3D11;

using NativeFence = Silk.NET.Direct3D11.ID3D11Fence;
#else
using Silk.NET.Direct3D12;

using NativeFence = Silk.NET.Direct3D12.ID3D12Fence;
#endif

namespace Stride.Graphics;

public unsafe partial class GraphicsDevice
{
    /// <summary>
    ///   A native fence that the GPU signals in order, which the CPU checks or waits for.
    /// </summary>
    /// <remarks>
    ///   Values are signaled in order: <see cref="Signal"/> uses <see cref="NextFenceValue"/>, then increments it.
    ///   The checks and the waits never touch a command queue or a device context, so any thread can make them.
    ///   <para/>
    ///   Call <see cref="Dispose"/> to release the native fence.
    /// </remarks>
    internal sealed class FenceHelper : IDisposable
    {
        private readonly object lockObject = new();

        private readonly NativeFence* fence;

        private ulong nextFenceValue = 1;
        private ulong lastSignaledValue;
        private ulong lastCompletedFence;

        // An event used to signal when the fence has been completed
        [ThreadStatic]
        private static AutoResetEvent fenceEvent;


#if STRIDE_GRAPHICS_API_DIRECT3D11
        private FenceHelper(GraphicsDevice device, NativeFence* fence)
        {
            Device = device;
            this.fence = fence;
        }

        /// <summary>
        ///   Creates a fence that starts at 0, or returns <see langword="null"/> when the driver has no <c>ID3D11Fence</c>
        ///   (it needs Direct3D 11.4).
        /// </summary>
        public static FenceHelper TryCreate(GraphicsDevice graphicsDevice, ID3D11Device* device)
        {
            HResult result = device->QueryInterface(out ComPtr<ID3D11Device5> device5);
            if (result.IsFailure)
                return null;

            try
            {
                result = device5.CreateFence(InitialValue: 0, FenceFlag.None, out ComPtr<NativeFence> nativeFence);
                return result.IsSuccess ? new FenceHelper(graphicsDevice, nativeFence.Handle) : null;
            }
            finally
            {
                device5.Dispose();
            }
        }
#else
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
            Device = graphicsDevice;

            // Fences for next frame and resource cleaning
            HResult result = graphicsDevice.nativeDevice->CreateFence(InitialValue: 0, FenceFlags.None, out ComPtr<NativeFence> gfxFence);

            if (result.IsFailure)
                result.Throw();

            fence = gfxFence.Handle;
        }
#endif


        /// <summary>
        ///   Gets the Graphics Device of the fence.
        /// </summary>
        public GraphicsDevice Device { get; }

        /// <summary>
        ///   Gets the native fence, for a queue or a context that waits for one of its values.
        /// </summary>
        internal NativeFence* NativeFence => fence;

        /// <summary>
        ///   Gets the fence value the next <see cref="Signal"/> will use.
        /// </summary>
        public ulong NextFenceValue => Volatile.Read(ref nextFenceValue);

        /// <summary>
        ///   Gets the last fence value the GPU was asked to signal, or 0 if none was.
        /// </summary>
        public ulong LastSignaledValue => Volatile.Read(ref lastSignaledValue);

        /// <summary>
        ///   Gets the sync point of the last signal: once it is completed, all the work signaled on this fence is.
        /// </summary>
        public GpuSyncPoint LastSignaled => new(this, LastSignaledValue);

        /// <summary>
        ///   Gets the last fence value known to be completed by the GPU.
        /// </summary>
        public ulong LastCompletedFence => Volatile.Read(ref lastCompletedFence);


        /// <summary>
        ///   Determines whether the GPU has completed the specified fence value.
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
        ///   Waits for the GPU to complete the specified fence value, blocking the calling thread up to
        ///   <paramref name="millisecondsTimeout"/>.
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

            // TODO: In case of concurrency, this lock could end up blocking too long a second thread with lower fenceValue than the first one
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
        ///   Gets the last fence value the GPU has completed.
        /// </summary>
        internal ulong GetCompletedValue() => fence->GetCompletedValue();

#if STRIDE_GRAPHICS_API_DIRECT3D11
        /// <summary>
        ///   Signals <see cref="NextFenceValue"/> after the commands recorded so far on the immediate context, then
        ///   increments it. Only the render thread calls it, as it uses the context.
        /// </summary>
        /// <param name="context">The immediate context.</param>
        /// <returns>The sync point of the signaled value.</returns>
        internal GpuSyncPoint Signal(ID3D11DeviceContext4* context)
        {
            var fenceValue = nextFenceValue;
            HResult result = context->Signal(fence, fenceValue);
#else
        /// <summary>
        ///   Signals <see cref="NextFenceValue"/> from the GPU (i.e., using a Command Queue), then increments it.
        ///   Only the <see cref="CommandQueue"/> that owns the fence calls it, under its lock.
        /// </summary>
        /// <param name="nativeCommandQueue">The Command Queue to signal the fence.</param>
        /// <returns>The sync point of the signaled value.</returns>
        internal GpuSyncPoint Signal(ID3D12CommandQueue* nativeCommandQueue)
        {
            var fenceValue = nextFenceValue;
            HResult result = nativeCommandQueue->Signal(fence, fenceValue);
#endif

            if (result.IsFailure)
                result.Throw();

            Volatile.Write(ref lastSignaledValue, fenceValue);
            Volatile.Write(ref nextFenceValue, fenceValue + 1);
            return new GpuSyncPoint(this, fenceValue);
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
