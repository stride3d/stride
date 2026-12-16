// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

using Silk.NET.Core.Native;
using Silk.NET.DXGI;
using Silk.NET.Direct3D12;

using Stride.Core.Diagnostics;
using Stride.Core.Threading;

using static System.Runtime.CompilerServices.Unsafe;
using static Stride.Graphics.ComPtrHelpers;

namespace Stride.Graphics
{
    public unsafe partial class GraphicsDevice
    {
        internal readonly int ConstantBufferDataPlacementAlignment = D3D12.ConstantBufferDataPlacementAlignment;

        private const GraphicsPlatform GraphicPlatform = GraphicsPlatform.Direct3D12;

        // Lock to ensure the Debug Layer is only initialized once
        private static object debugLayerLock = new();
        private static bool debugLayerLoaded = false;

        // On the system runtime, D3D12 devices are singletons per adapter: every GraphicsDevice of the process on the same
        // adapter shares the native device, its info queue and its live objects. Counted so that only the last one reports them.
        private static readonly Dictionary<nint, int> nativeDeviceUsers = new();

        // Debug devices whose message callback is registered, see UnregisterDebugMessageCallbacksAtExit
        private static readonly HashSet<GraphicsDevice> devicesWithCallback = new();

        private ID3D12InfoQueue* nativeInfoQueue;
        private ID3D12InfoQueue1* nativeInfoQueue1;
        private uint debugMessageCallbackCookie;
        private GCHandle debugMessageContext;
        // Set by the callback when a draw-relevant validation message arrives within a scope.
        // Consumed by DrainDebugMessages at the next scope-empty transition.

        // GBV message IDs from D3D12_MESSAGE_ID, populated lazily via reflection so the scan
        // only runs in debug mode (callback never fires in release → Value is never queried).
        // Robust against SDK additions to the GBV enum range.
        private static readonly Lazy<System.Collections.Generic.HashSet<MessageID>> gbvMessageIds = new(BuildGbvMessageIdSet);

        private static System.Collections.Generic.HashSet<MessageID> BuildGbvMessageIdSet()
        {
            var set = new System.Collections.Generic.HashSet<MessageID>();
            foreach (var name in Enum.GetNames<MessageID>())
            {
                if (name.Contains("Gpubased", StringComparison.OrdinalIgnoreCase)
                    && Enum.TryParse<MessageID>(name, out var id))
                    set.Add(id);
            }
            return set;
        }

        /// <summary>
        ///   Concurrent pool for lists of Graphics Resources that are used for staging operations.
        /// </summary>
        internal readonly ConcurrentPool<List<GraphicsResource>> StagingResourceLists = new(() => []);
        /// <summary>
        ///   Concurrent pool for lists of the texture layout changes a Command List records.
        /// </summary>
        internal readonly ConcurrentPool<List<RecordedTransition>> RecordedTransitionLists = new(() => []);
        /// <summary>
        ///   Concurrent pool for lists of native Direct3D 12 Descriptor Heaps.
        /// </summary>
        internal readonly ConcurrentPool<List<ComPtr<ID3D12DescriptorHeap>>> DescriptorHeapLists = new(() => []);

        private bool simulateReset = false;
        private bool deviceRemovedLogged;
        private string rendererName;

        private ID3D12Device* nativeDevice;
        private ID3D12CommandQueue* nativeCommandQueue;

        /// <summary>
        ///   Gets the internal Direct3D 12 Device.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        public ComPtr<ID3D12Device> NativeDevice => ToComPtr(nativeDevice);

        /// <summary>
        ///   Gets the internal Direct3D 12 Command Queue.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D12CommandQueue> NativeCommandQueue => ToComPtr(nativeCommandQueue);

        /// <summary>
        ///   Serializes the native-queue submit sequence (fence inc + ExecuteCommandLists + Signal)
        ///   across all paths that submit to it. Mirrors Vulkan's QueueLock.
        /// </summary>
        internal readonly object QueueLock = new();

        /// <summary>
        ///   The requested graphics profile for the Graphics Device.
        /// </summary>
        internal GraphicsProfile RequestedProfile;
        /// <summary>
        ///   The actual D3D feature level that the Graphics Device is using.
        /// </summary>
        internal D3DFeatureLevel CurrentFeatureLevel;

        private ID3D12CommandQueue* nativeCopyCommandQueue;

        /// <summary>
        ///   Gets the internal Direct3D 12 Command Queue used for copy commands.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D12CommandQueue> NativeCopyCommandQueue => ToComPtr(nativeCopyCommandQueue);

        // The Command Allocator of CommandAllocators the copy Command List records into; under NativeCopyCommandListLock
        private ComPtr<ID3D12CommandAllocator> copyCommandAllocator;

        // Command signatures of the indirect calls: one argument each and no root arguments, so no root signature
        private ID3D12CommandSignature* drawCommandSignature;
        private ID3D12CommandSignature* drawIndexedCommandSignature;
        private ID3D12CommandSignature* dispatchCommandSignature;

        /// <summary>
        ///   Gets the Command Signature of <see cref="CommandList.DrawInstanced(Buffer, int)"/>.
        /// </summary>
        internal ID3D12CommandSignature* DrawCommandSignature => drawCommandSignature;

        /// <summary>
        ///   Gets the Command Signature of <see cref="CommandList.DrawIndexedInstanced(Buffer, int)"/>.
        /// </summary>
        internal ID3D12CommandSignature* DrawIndexedCommandSignature => drawIndexedCommandSignature;

        /// <summary>
        ///   Gets the Command Signature of <see cref="CommandList.Dispatch(Buffer, int)"/>.
        /// </summary>
        internal ID3D12CommandSignature* DispatchCommandSignature => dispatchCommandSignature;

        private ID3D12GraphicsCommandList7* nativeCopyCommandList;

        /// <summary>
        ///   Gets the internal Direct3D 12 Command List used for copy commands.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D12GraphicsCommandList7> NativeCopyCommandList => ToComPtr(nativeCopyCommandList);

        internal object NativeCopyCommandListLock = new();

        // Moves subresources into the layouts the next Command List assumed (see SubmittedLayoutReplay); under QueueLock
        private ID3D12GraphicsCommandList7* layoutCorrectionCommandList;
        private readonly List<RecordedTransition> layoutCorrections = [];

        /// <summary>
        ///   Represents the size, in bytes, of the resource heap dedicated to Shader Resource Views.
        /// </summary>
        internal const int SrvHeapSize = 2048;
        /// <summary>
        ///   Represents the size, in bytes, of the resource heap dedicated to Samplers.
        /// </summary>
        internal const int SamplerHeapSize = 64;

        /// <summary>
        ///   A pool used to manage and reuse Command Allocators.
        /// </summary>
        /// <remarks>
        ///   This class provides functionality to allocate and recycle Command Allocators efficiently.
        ///   It helps reduce the overhead of creating new allocators by reusing existing ones.
        /// </remarks>
        internal CommandAllocatorPool CommandAllocators;
        /// <summary>
        ///   A pool used to manage and reuse Descriptor heaps intended for SRVs and UAVs.
        /// </summary>
        /// <remarks>
        ///   This class provides functionality to allocate and recycle Descriptor heaps for SRVs and UAVs efficiently.
        ///   It helps reduce the overhead of creating new heaps by reusing existing ones.
        /// </remarks>
        internal HeapPool SrvHeaps;
        /// <summary>
        ///   A pool used to manage and reuse Descriptor heaps intended for Samplers.
        /// </summary>
        /// <remarks>
        ///   This class provides functionality to allocate and recycle Descriptor heaps for Samplers efficiently.
        ///   It helps reduce the overhead of creating new heaps by reusing existing ones.
        /// </remarks>
        internal HeapPool SamplerHeaps;

        /// <summary>
        ///   Allocator for Sampler Descriptors.
        /// </summary>
        internal DescriptorAllocator SamplerAllocator;
        /// <summary>
        ///   Allocator for Descriptors for Shader Resource Views (SRVs).
        /// </summary>
        internal DescriptorAllocator ShaderResourceViewAllocator;
        /// <summary>
        ///   Allocator for Descriptors for Unordered Access Views (UAVs).
        /// </summary>
        internal DescriptorAllocator UnorderedAccessViewAllocator => ShaderResourceViewAllocator;
        /// <summary>
        ///   Allocator for Descriptors for Depth-Stencil Views (DSVs).
        /// </summary>
        internal DescriptorAllocator DepthStencilViewAllocator;
        /// <summary>
        ///   Allocator for Descriptors for Render Target Views (RTVs).
        /// </summary>
        internal DescriptorAllocator RenderTargetViewAllocator;

        // Buffer prepared for uploading data from the CPU so it can later be copied from that Buffer
        // to a destination Graphics Resource on the GPU.
        // It's a single large Buffer that is reused for every upload operation. Functions like a bump allocator
        // where the application can request a certain size and it is carved out of the large Buffer and returned.
        private ID3D12Resource* nativeUploadBuffer;
        private nint nativeUploadBufferMappedAddress;   // Start address of the upload buffer mapped to CPU memory
        private int nativeUploadBufferOffset;           // Offset in bytes from the start of the upload buffer where data can be written
        private UploadBufferLease nativeUploadBufferLease;   // The callers still writing the current upload buffer
        private readonly object nativeUploadBufferLock = new();

        /// <summary>
        ///   The size in bytes of a Descriptor in a Descriptor heap for Shader Resource Views (SRVs), Unordered Acess Views (UAVs), etc.
        /// </summary>
        internal int SrvHandleIncrementSize;

        /// <summary>
        ///   Counts the Graphics Resources recreated so far; a Command List compares it to know its Descriptor tables may be out of date.
        /// </summary>
        internal int DescriptorRecreateCount;
        /// <summary>
        ///   The size in bytes of a Descriptor in a Descriptor heap for Samplers.
        /// </summary>
        internal int SamplerHandleIncrementSize;

        /// <summary>
        ///   Fence used to track the completion of commands for the current frame.
        /// </summary>
        internal FenceHelper FrameFence;
        /// <summary>
        ///   Fence used to track the completion of in-flight Command Lists for the Command Queue.
        /// </summary>
        internal FenceHelper CommandListFence;
        internal FenceHelper CopyFence;

        /// <summary>
        ///   Resources awaiting deferred release once the frame fence has been reached.
        /// </summary>
        internal DeferredReleaseQueue FrameTemporaryResources = new();

        /// <summary>
        ///   Resources awaiting deferred release once the copy fence has been reached.
        /// </summary>
        internal DeferredReleaseQueue CopyTemporaryResources = new();

        /// <summary>
        ///   Gets the tick frquency of timestamp queries, in hertz.
        /// </summary>
        public long TimestampFrequency { get; private set; }

        /// <summary>
        ///   Gets the current status of the Graphics Device.
        /// </summary>
        public GraphicsDeviceStatus GraphicsDeviceStatus
        {
            get
            {
                // A simulated loss stays, like a real one
                if (simulateReset)
                    return GraphicsDeviceStatus.Reset;

                // A released device has no native device
                if (nativeDevice is null)
                    return GraphicsDeviceStatus.Removed;

                var result = (DxgiConstants.DeviceRemoveReason) nativeDevice->GetDeviceRemovedReason();

                var status = result switch
                {
                    DxgiConstants.DeviceRemoveReason.DeviceRemoved => GraphicsDeviceStatus.Removed,
                    DxgiConstants.DeviceRemoveReason.DeviceReset => GraphicsDeviceStatus.Reset,
                    DxgiConstants.DeviceRemoveReason.DeviceHung => GraphicsDeviceStatus.Hung,
                    DxgiConstants.DeviceRemoveReason.DriverInternalError => GraphicsDeviceStatus.InternalError,
                    DxgiConstants.DeviceRemoveReason.InvalidCall => GraphicsDeviceStatus.InvalidCall,

                    < 0 => GraphicsDeviceStatus.Lost,
                    _ => GraphicsDeviceStatus.Normal
                };

                // Logged once: the status is polled every frame
                if (status != GraphicsDeviceStatus.Normal && !deviceRemovedLogged)
                {
                    deviceRemovedLogged = true;
                    Log.Error($"[D3D12] Device removed! Reason: {result} (status: {status})");
                    if (IsDebugMode)
                    {
                        FlushDebugMessages();
                        if (GetDredReport() is { } dredReport)
                            Log.Error(dredReport);
                    }
                }

                return status;
            }
        }


        /// <summary>
        ///   Marks the Graphics Device Context as <strong>active</strong> on the current thread.
        /// </summary>
        public void Begin()
        {
            FrameTriangleCount = 0;
            FrameDrawCalls = 0;
        }

        /// <summary>
        ///   Enables or disables profiling.
        /// </summary>
        /// <param name="enabledFlag"><see langword="true"/> to enable profiling; <see langword="false"/> to disable it.</param>
        public void EnableProfile(bool enabledFlag) { }  // TODO: Implement profiling with PIX markers?

        /// <summary>
        ///   Marks the Graphics Device Context as <strong>inactive</strong> on the current thread.
        /// </summary>
        public void End()
        {
            ulong frameFenceValue;
            lock (QueueLock)
                frameFenceValue = FrameFence.Signal(nativeCommandQueue).Value;

            // Throttle CPU ahead of GPU so the deferred-release queue stays bounded.
            if (frameFenceValue >= (ulong)MaxFramesInFlight)
            {
                FrameFence.WaitForFenceCPUInternal(frameFenceValue + 1 - (ulong)MaxFramesInFlight);
                FrameTemporaryResources.ReleaseCompleted(FrameFence);
            }

            // The temporary resources of the copies the GPU finished, such as those of staging textures with initial data
            CopyTemporaryResources.ReleaseCompleted(CopyFence);
        }

        /// <summary>
        ///   Executes a Compiled Command List.
        /// </summary>
        /// <param name="commandList">The Compiled Command List to execute.</param>
        /// <remarks>
        ///   A Compiled Command List is a list of commands that have been recorded for execution on the Graphics Device
        ///   at a later time. This method executes the commands in the list. This is known as <em>deferred execution</em>.
        /// </remarks>
        public void ExecuteCommandList(CompiledCommandList commandList)
        {
            ExecuteCommandListInternal(commandList);
        }

        /// <summary>
        ///   Executes multiple Compiled Command Lists.
        /// </summary>
        /// <param name="count">The number of Compiled Command Lists to execute.</param>
        /// <param name="commandLists">The Compiled Command Lists to execute.</param>
        /// <exception cref="ArgumentNullException"><paramref name="commandLists"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="count"/> is greater than the length of <paramref name="commandLists"/>.
        /// </exception>
        /// <remarks>
        ///   A Compiled Command List is a list of commands that have been recorded for execution on the Graphics Device
        ///   at a later time. This method executes the commands in the list. This is known as <em>deferred execution</em>.
        /// </remarks>
        public void ExecuteCommandLists(int count, CompiledCommandList[] commandLists)
        {
            ArgumentNullException.ThrowIfNull(commandLists);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, commandLists.Length);

            var commandListToExecute = stackalloc ID3D12CommandList*[count];

            ulong commandListFenceValue;
            lock (QueueLock)
            {
                // No GPU wait on the Command List or copy fences: the copies go to this same queue
                // (ExecuteAndWaitCopyQueueGPU), and a queue runs its ExecuteCommandLists calls in order.
                // Waiting here on a value this queue signals drained the GPU before each submission.
                commandListFenceValue = CommandListFence.NextFenceValue;

                // A Command List whose assumed layouts need barriers runs after them, and after the ones before it
                int pendingCount = 0;
                for (int index = 0; index < count; index++)
                {
                    var commandList = commandLists[index];
                    if (RecordLayoutCorrections(commandList.RecordedTransitions, commandListFenceValue))
                    {
                        if (pendingCount > 0)
                            nativeCommandQueue->ExecuteCommandLists((uint) pendingCount, commandListToExecute);
                        pendingCount = 0;
                        var correction = (ID3D12CommandList*) layoutCorrectionCommandList;
                        nativeCommandQueue->ExecuteCommandLists(NumCommandLists: 1, in correction);
                    }
                    commandListToExecute[pendingCount++] = commandList.NativeCommandList.AsComPtr<ID3D12GraphicsCommandList7, ID3D12CommandList>();
                }

                nativeCommandQueue->ExecuteCommandLists((uint) pendingCount, commandListToExecute);

                var syncPoint = CommandListFence.Signal(NativeCommandQueue);
                for (int index = 0; index < count; index++)
                    SetStagingWriteSyncPoints(commandLists[index], syncPoint);
            }

            for (int index = 0; index < count; index++)
                RecycleCommandListResources(commandLists[index], commandListFenceValue);

            if (IsDebugMode)
                FlushDebugMessages();

            ReleaseTemporaryResources();
        }

        /// <summary>
        ///   Simulates a device loss: from now on, the status says <see cref="GraphicsDeviceStatus.Reset"/>.
        /// </summary>
        public void SimulateReset()
        {
            simulateReset = true;
        }

        /// <summary>
        ///   Initializes the platform-specific features of the Graphics Device once it has been fully initialized.
        /// </summary>
        private unsafe partial void InitializePostFeatures() { }

        private partial string GetRendererName() => rendererName;

        internal partial string GetDeviceLostDetails()
        {
            if (nativeDevice is null)
                return null;

            // The raw reason also names the losses the status can only call Lost (out of memory, etc.)
            int reason = nativeDevice->GetDeviceRemovedReason();
            if (reason >= 0)
                return null;

            var details = $"Removal reason: 0x{reason:X8}.";
            // DRED is only enabled with the debug layer
            return IsDebugMode && GetDredReport() is { } dredReport ? details + Environment.NewLine + dredReport : details;
        }

        /// <summary>
        ///   Initialize the platform-specific implementation of the Graphics Device.
        /// </summary>
        /// <param name="graphicsProfiles">A non-<see langword="null"/> list of the graphics profiles to try, in order of preference.</param>
        /// <param name="deviceCreationFlags">The device creation flags.</param>
        /// <param name="windowHandle">The window handle.</param>
        private unsafe partial void InitializePlatformDevice(GraphicsProfile[] graphicsProfiles, DeviceCreationFlags deviceCreationFlags, object windowHandle)
        {
            Debug.Assert(graphicsProfiles is not null && graphicsProfiles.Length > 0, "Graphics profiles must be provided and cannot be empty.");

            rendererName = Adapter.Description;

            // Profiling is supported through PIX markers
            IsProfilingSupported = true;

            // Command lists are thread-safe and execute deferred
            IsDeferred = true;

            // The Debug Layer must be initialized before creating the device
            if (IsDebugMode)
            {
                lock (debugLayerLock)
                {
                    if (!debugLayerLoaded)
                    {
                        debugLayerLoaded = true;
                        EnableDebugLayer();
                    }
                }
            }

            HResult result = default;

            // Create the Direct3D 12 Device with feature Level based on profile
            for (int index = 0; index < graphicsProfiles.Length; index++)
            {
                // Map GraphicsProfiles to D3D12 FeatureLevels
                var graphicsProfile = graphicsProfiles[index];
                var featureLevel = graphicsProfile.ToFeatureLevel();

                // D3D12 supports only feature level 11+
                if (featureLevel < D3DFeatureLevel.Level110)
                    featureLevel = D3DFeatureLevel.Level110;

                result = D3D12Runtime.CreateDevice(Adapter.NativeAdapter.AsIUnknown(), featureLevel, out ComPtr<ID3D12Device> device);

                if (result.IsFailure)
                {
                    if (index == graphicsProfiles.Length - 1)
                        result.Throw();
                    else
                        continue;
                }

                nativeDevice = device;
                deviceRemovedLogged = false;
                lock (nativeDeviceUsers)
                    nativeDeviceUsers[(nint)nativeDevice] = nativeDeviceUsers.GetValueOrDefault((nint)nativeDevice) + 1;

                RequestedProfile = graphicsProfile;
                CurrentFeatureLevel = GetMaximumFeatureLevel(featureLevel);

                // Check Enhanced Barriers support (D3D12_FEATURE_D3D12_OPTIONS12 = 41)
                RequireEnhancedBarriersSupport();

                break;
            }

            // Describe and create the direct (graphics) command queue
            var queueDesc = new CommandQueueDesc { Type = CommandListType.Direct };

            result = nativeDevice->CreateCommandQueue(in queueDesc, out ComPtr<ID3D12CommandQueue> commandQueue);

            if (result.IsFailure)
                result.Throw();

            nativeCommandQueue = commandQueue;

            // Describe and create the copy command queue
            queueDesc.Type = CommandListType.Copy;
            result = nativeDevice->CreateCommandQueue(in queueDesc, out ComPtr<ID3D12CommandQueue> copyQueue);

            if (result.IsFailure)
                result.Throw();

            nativeCopyCommandQueue = copyQueue;

            // Get the tick frequency of the timestamp queries
            ulong timestampFreq = default;
            nativeCommandQueue->GetTimestampFrequency(ref timestampFreq);
            TimestampFrequency = (long) timestampFreq;

            // Cache the descriptor handle increment sizes
            SrvHandleIncrementSize = (int) nativeDevice->GetDescriptorHandleIncrementSize(DescriptorHeapType.CbvSrvUav);
            SamplerHandleIncrementSize = (int) nativeDevice->GetDescriptorHandleIncrementSize(DescriptorHeapType.Sampler);

            if (IsDebugMode)
            {
                // Query the debug device interface to disable some irrelevant warnings
                result = nativeDevice->QueryInterface(out ComPtr<ID3D12DebugDevice> debugDevice);

                if (result.IsSuccess && debugDevice.IsNotNull())
                {
                    result = debugDevice.QueryInterface(out ComPtr<ID3D12InfoQueue> infoQueue);

                    if (result.IsSuccess && infoQueue.IsNotNull())
                    {
                        // RenderDoc intercepts ID3D12InfoQueue with a stub that drops every call (see
                        // DummyID3D12InfoQueue in renderdoc/driver/d3d12/d3d12_device.h). The filter
                        // install and message drain below will appear to succeed but emit nothing,
                        // so warn the user upfront.
                        if (Win32.GetModuleHandle("renderdoc.dll") != 0)
                        {
                            Log.Warning("[D3D12] RenderDoc detected — D3D12 debug-layer messages will not surface through the logger (RenderDoc returns a stub ID3D12InfoQueue)");
                        }

                        var disabledMessages = stackalloc MessageID[]
                        {
                            // These happens when a Render Target's or Depth-Stencil Buffer's clear values are different
                            // than the provided ones during resource allocation
                            MessageID.CleardepthstencilviewMismatchingclearvalue,
                            MessageID.ClearrendertargetviewMismatchingclearvalue,

                            // These happen when capturing with VS diagnostics
                            MessageID.MapInvalidNullrange,
                            MessageID.UnmapInvalidNullrange,

                            // Perf hint when a submitted CL contains only barrier commands; happens e.g. at
                            // frame end after a screenshot flushes the CL and only the Present transition
                            // remains.
                            MessageID.NonOptimalBarrierOnlyExecuteCommandLists,
                        };

                        // Disable irrelevant debug layer warnings
                        Silk.NET.Direct3D12.InfoQueueFilter filter = new()
                        {
                            AllowList = new Silk.NET.Direct3D12.InfoQueueFilterDesc(),
                            DenyList = new Silk.NET.Direct3D12.InfoQueueFilterDesc
                            {
                                NumIDs = 5,
                                PIDList = disabledMessages
                            }
                        };
                        infoQueue.AddStorageFilterEntries(ref filter);

                        //infoQueue.SetBreakOnSeverity(Silk.NET.Direct3D12.MessageSeverity.Error, true);
                        //infoQueue.SetBreakOnSeverity(Silk.NET.Direct3D12.MessageSeverity.Warning, true);

                        // Keep reference to drain messages to log
                        nativeInfoQueue = infoQueue;

                        // ID3D12InfoQueue1 (Win10 21H2+) lets us register a synchronous callback so
                        // each message arrives on the API-call thread with the scope stack intact —
                        // perfect attribution for validation errors. Falls back to queue-poll when
                        // the interface isn't available.
                        HResult callbackResult = infoQueue.QueryInterface(out ComPtr<ID3D12InfoQueue1> infoQueue1);
                        if (callbackResult.IsSuccess && infoQueue1.IsNotNull())
                        {
                            nativeInfoQueue1 = infoQueue1;
                            debugMessageContext = GCHandle.Alloc(this, GCHandleType.Weak);
                            uint cookie = 0;
                            nativeInfoQueue1->RegisterMessageCallback(
                                new PfnMessageFunc(&OnDebugMessageCallback),
                                MessageCallbackFlags.FlagNone,
                                (void*)(IntPtr)debugMessageContext,
                                ref cookie);
                            debugMessageCallbackCookie = cookie;

                            lock (devicesWithCallback)
                            {
                                if (devicesWithCallback.Count == 0)
                                    AppDomain.CurrentDomain.ProcessExit += UnregisterDebugMessageCallbacksAtExit;
                                devicesWithCallback.Add(this);
                            }
                        }
                    }
                    debugDevice.Release();
                }
            }

            // Prepare pools
            CommandAllocators = new CommandAllocatorPool(this, threadSafe: true);
            SrvHeaps = new HeapPool(this, threadSafe: true, SrvHeapSize, DescriptorHeapType.CbvSrvUav);
            SamplerHeaps = new HeapPool(this, threadSafe: true, SamplerHeapSize, DescriptorHeapType.Sampler);

            // Prepare descriptor allocators
            SamplerAllocator = new DescriptorAllocator(this, DescriptorHeapType.Sampler);
            ShaderResourceViewAllocator = new DescriptorAllocator(this, DescriptorHeapType.CbvSrvUav);
            DepthStencilViewAllocator = new DescriptorAllocator(this, DescriptorHeapType.Dsv);
            RenderTargetViewAllocator = new DescriptorAllocator(this, DescriptorHeapType.Rtv);

            // Prepare copy command list (start it closed, so that every new use start with a Reset)
            var commandAllocator = CommandAllocators.GetObject(completedFenceValue: 0);

            result = nativeDevice->CreateCommandList(nodeMask: 0, CommandListType.Direct, commandAllocator, pInitialState: ref NullRef<ID3D12PipelineState>(),
                                                     out ComPtr<ID3D12GraphicsCommandList7> commandList);
            if (result.IsFailure)
                result.Throw();

            nativeCopyCommandList = commandList;

            commandList.Close();

            // Nothing was recorded into it: the first copy can take it again
            CommandAllocators.RecycleObject(fenceValue: 0, commandAllocator);

            drawCommandSignature = CreateCommandSignature(IndirectArgumentType.Draw, (uint) sizeof(DrawArguments));
            drawIndexedCommandSignature = CreateCommandSignature(IndirectArgumentType.DrawIndexed, (uint) sizeof(DrawIndexedArguments));
            dispatchCommandSignature = CreateCommandSignature(IndirectArgumentType.Dispatch, (uint) sizeof(DispatchArguments));

            // Fences for next frame and resource cleaning
            FrameFence = new FenceHelper(this);
            CommandListFence = new FenceHelper(this);

            CopyFence = new FenceHelper(this);

            //
            // Enables the Direct3D 12 debug layer if available.
            //
            void EnableDebugLayer()
            {
                HResult result = D3D12Runtime.GetDebugInterface(D3D12Runtime.CLSID_D3D12Debug, out ComPtr<ID3D12Debug> debugInterface);

                if (result.IsSuccess && debugInterface.IsNotNull())
                {
                    debugInterface.EnableDebugLayer();

                    // GPU-based validation instruments every shader, which makes rendering several times slower:
                    // STRIDE_D3D12_GPU_VALIDATION=1 turns it on, on a GPU only (a software renderer gets far too slow)
                    bool enableGpuValidation = Environment.GetEnvironmentVariable("STRIDE_D3D12_GPU_VALIDATION") == "1"
                        && Environment.GetEnvironmentVariable("STRIDE_GRAPHICS_SOFTWARE_RENDERING") != "1";
                    if (enableGpuValidation)
                    {
                        result = debugInterface.QueryInterface<ID3D12Debug1>(out var debug1);
                        if (result.IsSuccess && debug1.IsNotNull())
                        {
                            debug1.SetEnableGPUBasedValidation(true);
                            debug1.SetEnableSynchronizedCommandQueueValidation(true);
                            debug1.Release();
                        }
                    }
                    debugInterface.Release();
                }

                // Enable DRED (Device Removed Extended Data) for GPU crash diagnostics
                result = D3D12Runtime.GetDebugInterface(D3D12Runtime.CLSID_D3D12DeviceRemovedExtendedData, out ComPtr<ID3D12DeviceRemovedExtendedDataSettings> dredSettings);
                if (result.IsSuccess && dredSettings.IsNotNull())
                {
                    dredSettings.SetAutoBreadcrumbsEnablement(DredEnablement.ForcedOn);
                    dredSettings.SetPageFaultEnablement(DredEnablement.ForcedOn);
                    dredSettings.Release();
                }
            }

            // The device is created with a minimum level and runs at the highest one it supports.
            // GraphicsProfile has no level above 11_1.
            D3DFeatureLevel GetMaximumFeatureLevel(D3DFeatureLevel minimumFeatureLevel)
            {
                var levels = stackalloc D3DFeatureLevel[] { D3DFeatureLevel.Level110, D3DFeatureLevel.Level111 };
                var featureLevels = new FeatureDataFeatureLevels { NumFeatureLevels = 2, PFeatureLevelsRequested = levels };

                HResult hr = nativeDevice->CheckFeatureSupport(Silk.NET.Direct3D12.Feature.FeatureLevels, ref featureLevels,
                                                                (uint) sizeof(FeatureDataFeatureLevels));
                return hr.IsSuccess && featureLevels.MaxSupportedFeatureLevel > minimumFeatureLevel
                    ? featureLevels.MaxSupportedFeatureLevel
                    : minimumFeatureLevel;
            }

            //
            // Requires D3D12 Enhanced Barriers. Throws if unsupported.
            //
            // The runtime must support them: the Agility SDK under D3D12\ (see D3D12Runtime) or a recent
            // Windows 11 system runtime; the Windows 10 system runtime doesn't. Driver floors: NVIDIA 531.18+,
            // AMD 23.5.2+, Intel 31.0.101.4032+. WARP and Xbox Series X|S are supported.
            //
            void RequireEnhancedBarriersSupport()
            {
                if (!D3D12Runtime.IsEnhancedBarriersSupported(nativeDevice))
                {
                    var runtimeHint = D3D12Runtime.IsAgilitySDKLoaded
                        ? ""
                        : " The system D3D12 runtime is in use: ship the D3D12 Agility SDK under D3D12\\ " +
                          "(the Windows 10 runtime has no Enhanced Barriers), and install the Windows updates from September 2023 or newer.";
                    throw new GraphicsDeviceException(
                        "D3D12 Enhanced Barriers are required but not supported by this device/driver. " +
                        $"Update to a recent GPU driver ({D3D12Runtime.EnhancedBarriersDriverVersions})." + runtimeHint);
                }
            }
        }

        /// <summary>
        ///   Allocates (or reuses) a Buffer prepared for uploading data from the CPU so it can later
        ///   be copied from that Buffer to a destination Graphics Resource on the GPU.
        /// </summary>
        /// <param name="size">The size of the requested upload buffer, in bytes.</param>
        /// <param name="resource">When the method returns, contains a pointer to the allocated upload Buffer.</param>
        /// <param name="offset">
        ///   When the method returns, contains the offset in bytes from the start of <paramref name="resource"/>
        ///   where data can be written to.
        /// </param>
        /// <param name="lease">
        ///   Passed to <see cref="ReleaseUploadBuffer"/> once the caller is done writing the memory; until then another thread
        ///   can replace the buffer without unmapping it. A replaced buffer is released only after the current frame, so the
        ///   copies submitted or recorded in it can still read it.
        /// </param>
        /// <param name="alignment">Optional alignment requisites on the returned writeable address.</param>
        /// <returns>
        ///   A pointer to the mapped Buffer memory that can be written. It already takes into account the
        ///   <paramref name="offset"/>.
        /// </returns>
        internal IntPtr AllocateUploadBuffer(int size, out ComPtr<ID3D12Resource> resource, out int offset, out UploadBufferLease lease, int alignment = 0)
        {
            Debug.Assert(size > 0, "Size must be greater than zero.");
            Debug.Assert(alignment >= 0, "Alignment must be zero or greater.");

            lock (nativeUploadBufferLock)
            {
                return AllocateUploadBufferLocked(size, out resource, out offset, out lease, alignment);
            }
        }

        private IntPtr AllocateUploadBufferLocked(int size, out ComPtr<ID3D12Resource> resource, out int offset, out UploadBufferLease lease, int alignment)
        {
            // Ensure the correct alignment for the offset in the current upload buffer
            if (alignment > 0)
                nativeUploadBufferOffset = (nativeUploadBufferOffset + alignment - 1) / alignment * alignment;

            // If we have no upload buffer ready or its size is insufficient
            if (nativeUploadBuffer is null || (ulong)(nativeUploadBufferOffset + size) > nativeUploadBuffer->GetDesc().Width)
            {
                // The replaced upload buffer is unmapped and released once its last caller is done writing it
                if (nativeUploadBuffer is not null)
                {
                    nativeUploadBufferLease.Replaced = true;
                    if (nativeUploadBufferLease.Count == 0)
                        ReleaseReplacedUploadBuffer(nativeUploadBufferLease);
                }

                // Allocate new buffer
                // TODO: D3D12: Recycle old ones (using fences to know when GPU is done with them)
                // TODO: D3D12: ResourceStates.CopySource not working?

                var bufferSize = Math.Max(4 * 1024 * 1024, size); // 4 MB minimum size

                var heapProperties = new HeapProperties { Type = HeapType.Upload };
                var resourceDesc = new ResourceDesc
                {
                    Dimension = ResourceDimension.Buffer,
                    Width = (ulong) bufferSize,
                    Height = 1,
                    DepthOrArraySize = 1,
                    MipLevels = 1,
                    Alignment = 0,

                    SampleDesc = { Count = 1, Quality = 0 },

                    Format = Format.FormatUnknown,
                    Layout = TextureLayout.LayoutRowMajor,
                    Flags = ResourceFlags.None
                };

                HResult result = nativeDevice->CreateCommittedResource(in heapProperties, HeapFlags.None, in resourceDesc,
                                                                       ResourceStates.GenericRead, pOptimizedClearValue: null,
                                                                       out ComPtr<ID3D12Resource> uploadBuffer);
                if (result.IsFailure)
                    result.Throw();

                nativeUploadBuffer = uploadBuffer;

                void* mappedBufferAddress = null;
                result = uploadBuffer.Map(Subresource: 0, pReadRange: in NullRef<Silk.NET.Direct3D12.Range>(), ref mappedBufferAddress);

                if (result.IsFailure)
                    result.Throw();

                nativeUploadBufferMappedAddress = (nint) mappedBufferAddress;
                nativeUploadBufferOffset = 0;
                nativeUploadBufferLease = new UploadBufferLease { Buffer = nativeUploadBuffer };
            }

            // Bump allocate
            nativeUploadBufferLease.Count++;
            lease = nativeUploadBufferLease;
            resource = ToComPtr(nativeUploadBuffer);
            offset = nativeUploadBufferOffset;
            nativeUploadBufferOffset += size;
            return nativeUploadBufferMappedAddress + offset;
        }

        /// <summary>
        ///   The callers that took space in one upload buffer and are still writing it. An upload buffer that is
        ///   replaced stays mapped until the last of them calls <see cref="ReleaseUploadBuffer"/>.
        /// </summary>
        internal sealed class UploadBufferLease
        {
            internal ID3D12Resource* Buffer;
            internal int Count;
            internal bool Replaced;
        }

        /// <summary>
        ///   Ends a use of the upload buffer that <see cref="AllocateUploadBuffer"/> gave <paramref name="lease"/> for. The last
        ///   use of a buffer that was replaced meanwhile unmaps it and puts it in the temporary resources of the frame.
        /// </summary>
        internal void ReleaseUploadBuffer(UploadBufferLease lease)
        {
            lock (nativeUploadBufferLock)
            {
                if (--lease.Count == 0 && lease.Replaced)
                    ReleaseReplacedUploadBuffer(lease);
            }
        }

        private void ReleaseReplacedUploadBuffer(UploadBufferLease lease)
        {
            lease.Buffer->Unmap(Subresource: 0, pWrittenRange: null);
            FrameTemporaryResources.Enqueue(FrameFence.NextFenceValue, ToComPtr(lease.Buffer));
        }

        /// <summary>
        ///   Resets the copy Command List to record into a Command Allocator of <see cref="CommandAllocators"/>.
        ///   Called under <see cref="NativeCopyCommandListLock"/>.
        /// </summary>
        internal void ResetCopyCommandList()
        {
            copyCommandAllocator = CommandAllocators.GetObject(CommandListFence.Fence.GetCompletedValue());

            HResult result = nativeCopyCommandList->Reset(copyCommandAllocator, pInitialState: ref NullRef<ID3D12PipelineState>());
            if (result.IsFailure)
                result.Throw();
        }

        /// <summary>
        ///   Submits the copy Command List, and gives its Command Allocator back to <see cref="CommandAllocators"/>,
        ///   which resets it once the GPU is done with it. Called under <see cref="NativeCopyCommandListLock"/>.
        /// </summary>
        internal void ExecuteCopyCommandList()
        {
            lock (QueueLock)
            {
                // For now, we execute everything on the non-copy Command Queue otherwise ResourceBarrier won't work
                // Improvement: on Copy Queue: we'll need to make sure to use only Common/Copy (and go back to Common before transfer); then a Signal
                //              on Graphics Queue: Wait for Signal and then ResourceBarrier
                //              https://learn.microsoft.com/en-us/windows/win32/direct3d12/user-mode-heap-synchronization
                var commandList = (ID3D12CommandList*) nativeCopyCommandList;
                nativeCommandQueue->ExecuteCommandLists(NumCommandLists: 1, in commandList);

                // The pool reuses a Command Allocator once the Command List fence reaches its value
                var commandListFenceValue = CommandListFence.Signal(NativeCommandQueue).Value;

                CommandAllocators.RecycleObject(commandListFenceValue, copyCommandAllocator);
                copyCommandAllocator = default;
            }
        }

        /// <summary>
        ///   Submits the copy Command List that writes a Graphics Resource, and signals the copy fence after it.
        /// </summary>
        /// <param name="resource">The Graphics Resource the copy writes. Its CPU access waits for the copy.</param>
        /// <returns>The sync point of the copy.</returns>
        internal GpuSyncPoint ExecuteAndWaitCopyQueueGPU(GraphicsResource resource)
        {
            lock (QueueLock)
            {
                ExecuteCopyCommandList();

                var syncPoint = CopyFence.Signal(NativeCommandQueue);
                resource.WriteSyncPoint = syncPoint;
                return syncPoint;
            }
        }

        /// <summary>
        ///   Releases and removes Graphics Resources that were marked for deletion but put temporarily on hold
        ///   until the GPU is done with them.
        /// </summary>
        /// <remarks>
        ///   This method removes and releases the resources if they are determined to be complete based
        ///   on their associated fence values. If they have been signaled as complete, they are released.
        ///   This is performed in a thread-safe manner.
        /// </remarks>
        internal void ReleaseTemporaryResources()
        {
            FrameTemporaryResources.ReleaseCompleted(FrameFence);
            CopyTemporaryResources.ReleaseCompleted(CopyFence);
        }

        /// <summary>
        ///   Makes Direct3D 12-specific adjustments to the Pipeline State objects created by the Graphics Device.
        /// </summary>
        /// <param name="pipelineStateDescription">A Pipeline State description that can be modified and adjusted.</param>
        private partial void AdjustDefaultPipelineStateDescription(ref PipelineStateDescription pipelineStateDescription) { }

        /// <summary>
        ///   Releases the platform-specific Graphics Device and all its associated resources.
        /// </summary>
        partial void WaitForGPUIdle()
        {
            // Bounded: a queued Present can never complete once its window is destroyed, and a
            // healthy queue drains well within this (hardware TDR caps command lists at ~2s).
            const int GpuIdleTimeoutMs = 10_000;

            // A removed device completes no work and refuses the signal: there is nothing left to drain
            if (nativeDevice is null || nativeDevice->GetDeviceRemovedReason() < 0)
                return;

            ulong frameFenceValue;
            lock (QueueLock)
                frameFenceValue = FrameFence.Signal(NativeCommandQueue).Value;
            if (!FrameFence.WaitForFenceCPUInternal(frameFenceValue, GpuIdleTimeoutMs))
                Log.Error($"[D3D12] GPU queue did not drain within {GpuIdleTimeoutMs / 1000}s; continuing teardown. A pending Present whose window was already destroyed can never complete.");
        }

        /// <summary>
        ///   Creates the Command Signature of an indirect call that reads one argument structure and changes no root argument.
        /// </summary>
        private ID3D12CommandSignature* CreateCommandSignature(IndirectArgumentType type, uint byteStride)
        {
            var argument = new IndirectArgumentDesc { Type = type };
            var description = new CommandSignatureDesc
            {
                ByteStride = byteStride,
                NumArgumentDescs = 1,
                PArgumentDescs = &argument,
            };

            ID3D12CommandSignature* commandSignature;
            HResult result = nativeDevice->CreateCommandSignature(&description, pRootSignature: null, SilkMarshal.GuidPtrOf<ID3D12CommandSignature>(), (void**) &commandSignature);
            if (result.IsFailure)
                result.Throw();

            return commandSignature;
        }

        protected partial void DestroyPlatformDevice()
        {
            ReleaseDevice();
        }

        /// <summary>
        ///   Disposes the Direct3D 12 Device and all its associated resources.
        /// </summary>
        private void ReleaseDevice()
        {
            // Release command queue
            SafeRelease(ref nativeCommandQueue);

            SafeRelease(ref nativeCopyCommandQueue);
            SafeRelease(ref nativeCopyCommandList);
            SafeRelease(ref layoutCorrectionCommandList);

            SafeRelease(ref drawCommandSignature);
            SafeRelease(ref drawIndexedCommandSignature);
            SafeRelease(ref dispatchCommandSignature);

            SafeRelease(ref nativeUploadBuffer);
            nativeUploadBufferLease = null;

            // Release all deferred resources (GPU is fully flushed at this point)
            FrameTemporaryResources.ReleaseAll();
            CopyTemporaryResources.ReleaseAll();

            FrameFence.Dispose();
            CommandListFence.Dispose();
            CopyFence.Dispose();

            // Release pools
            CommandAllocators.Dispose();
            SrvHeaps.Dispose();
            SamplerHeaps.Dispose();

            // Release allocators
            SamplerAllocator.Dispose();
            ShaderResourceViewAllocator.Dispose();
            DepthStencilViewAllocator.Dispose();
            RenderTargetViewAllocator.Dispose();

            bool lastUser;
            lock (nativeDeviceUsers)
            {
                // Not counted when the device creation itself failed
                lastUser = nativeDeviceUsers.TryGetValue((nint)nativeDevice, out var users) && --users == 0;
                if (lastUser)
                    nativeDeviceUsers.Remove((nint)nativeDevice);
                else if (users > 0)
                    nativeDeviceUsers[(nint)nativeDevice] = users;
            }

            if (IsDebugMode)
            {
                FlushDebugMessages();

                // The other users of the native device would receive the report through their own callbacks
                if (lastUser)
                {
                    HResult result = nativeDevice->QueryInterface(out ComPtr<ID3D12DebugDevice> debugDevice);

                    if (result.IsSuccess && debugDevice.IsNotNull())
                    {
                        debugDevice.ReportLiveDeviceObjects(RldoFlags.Detail);
                        debugDevice.Release();
                    }
                }

                UnregisterDebugMessageCallback();
                if (debugMessageContext.IsAllocated)
                    debugMessageContext.Free();
                SafeRelease(ref nativeInfoQueue);
            }

            SafeRelease(ref nativeDevice);
        }

        private void UnregisterDebugMessageCallback()
        {
            lock (devicesWithCallback)
            {
                if (nativeInfoQueue1 is null)
                    return;
                if (debugMessageCallbackCookie != 0)
                    nativeInfoQueue1->UnregisterMessageCallback(debugMessageCallbackCookie);
                debugMessageCallbackCookie = 0;
                SafeRelease(ref nativeInfoQueue1);
                devicesWithCallback.Remove(this);
            }
        }

        // A device that is never disposed keeps its callback until the process ends, and the debug layer can still
        // emit a message from its own thread after the runtime shut down: managed code on such a thread is fatal.
        private static void UnregisterDebugMessageCallbacksAtExit(object sender, EventArgs e)
        {
            var devices = new List<GraphicsDevice>();
            lock (devicesWithCallback)
                devices.AddRange(devicesWithCallback);
            foreach (var device in devices)
                device.UnregisterDebugMessageCallback();
        }

        // Backend implementation of the partial method declared in GraphicsDevice.DebugScope.cs;
        // called once per frame when the outermost BeginProfile scope closes.
        partial void DrainDebugMessages()
        {
            if (nativeInfoQueue1 is not null)
            {
                // Callback mode — messages were already logged inline. Just dump the tree if any
                // draw-relevant issue fired during this scope cycle, then reset the flag.
                if (debugSawDrawIssue)
                    DebugDumpTree();
                debugSawDrawIssue = false;
                return;
            }
            // Queue-poll fallback for older Windows without ID3D12InfoQueue1.
            FlushDebugMessages();
        }

        /// <summary>
        ///   Synchronous callback invoked by the D3D12 debug layer (ID3D12InfoQueue1) on the thread
        ///   that triggered the validation message. Logs with the active scope leaf as prefix and
        ///   flags relevant categories so the next DrainDebugMessages dumps the scope tree.
        /// </summary>
        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void OnDebugMessageCallback(MessageCategory category, MessageSeverity severity, MessageID id, byte* description, void* context)
        {
            if (context is null) return;
            var handle = GCHandle.FromIntPtr((IntPtr)context);
            if (handle.Target is not GraphicsDevice device) return;

            var desc = Marshal.PtrToStringAnsi((IntPtr)description) ?? "(no description)";
            bool isDrawCategory = category is MessageCategory.StateSetting
                                            or MessageCategory.Execution
                                            or MessageCategory.ResourceManipulation;

            // GBV messages arrive asynchronously, so leaf attribution would be wrong. We detect
            // them by ID via the reflection-built set. The DebugGpuValidationEnabled override
            // is a kill switch for cases the heuristic misses.
            bool isGbv = device.DebugGpuValidationEnabled || gbvMessageIds.Value.Contains(id);
            bool attributable = !isGbv;
            var leafName = attributable ? device.GetDebugLeafScopeName() : null;
            var scope = leafName is not null ? $"[{leafName}]: " : "";

            // Attribute to the active leaf so the tree dump can flag exactly which scope fired
            // — particularly useful when several scopes share a name (e.g. ImageMultiScaler's
            // chain of "Down2" passes).
            var leaf = attributable ? device.debugCurrentFrame : null;

            // Tree dump only fires for attributable messages — a tree without [!] markers is
            // noise, so GBV-only frames stay quiet (just the log lines).
            switch (severity)
            {
                case MessageSeverity.Corruption:
                case MessageSeverity.Error:
                    DebugLog.Error($"{scope}{desc}");
                    if (leaf is not null) leaf.Errors++;
                    if (isDrawCategory && attributable) device.debugSawDrawIssue = true;
                    break;
                case MessageSeverity.Warning:
                    DebugLog.Warning($"{scope}{desc}");
                    if (leaf is not null) leaf.Warnings++;
                    if (isDrawCategory && attributable) device.debugSawDrawIssue = true;
                    break;
            }
        }

        /// <summary>
        ///   Drains all pending D3D12 debug messages from the InfoQueue and logs them.
        ///   When the ID3D12InfoQueue1 callback is active, the callback is the authoritative
        ///   logger and tree-dump trigger — we just clear the queue here so messages don't
        ///   accumulate (they'd otherwise be reported a second time with mid-frame attribution).
        /// </summary>
        internal void FlushDebugMessages()
        {
            if (nativeInfoQueue is null)
                return;

            if (nativeInfoQueue1 is not null)
            {
                nativeInfoQueue->ClearStoredMessages();
                return;
            }

            var numMessages = nativeInfoQueue->GetNumStoredMessages();
            bool sawDrawIssue = false;
            for (ulong i = 0; i < numMessages; i++)
            {
                nuint messageLength = 0;
                nativeInfoQueue->GetMessageA(i, null, ref messageLength);

                if (messageLength == 0)
                    continue;

                var messageBytes = new byte[(int) messageLength];
                fixed (byte* pMessage = messageBytes)
                {
                    var message = (Silk.NET.Direct3D12.Message*) pMessage;
                    nativeInfoQueue->GetMessageA(i, message, ref messageLength);

                    var description = Marshal.PtrToStringAnsi((nint) message->PDescription) ?? "(no description)";

                    // The native debug layer already prints these to OutputDebugString, so we
                    // don't echo via Debug.WriteLine — that's a third copy in the same sink.

                    // Categories that fire during draw/dispatch recording or GPU execution benefit
                    // from a scope annotation and tree dump — initialization, shader compile,
                    // PSO/heap creation messages don't.
                    bool isDrawCategory = message->Category is MessageCategory.StateSetting
                                                            or MessageCategory.Execution
                                                            or MessageCategory.ResourceManipulation;
                    bool isGbv = DebugGpuValidationEnabled || gbvMessageIds.Value.Contains(message->ID);
                    bool attributable = !isGbv;

                    string prefix = null;
                    if (isDrawCategory && attributable)
                    {
                        var leafName = GetDebugLeafScopeName();
                        prefix = leafName is not null ? $"[{leafName}]: " : null;
                    }

                    switch (message->Severity)
                    {
                        case MessageSeverity.Corruption:
                        case MessageSeverity.Error:
                            DebugLog.Error($"{prefix}{description}");
                            if (isDrawCategory && attributable) sawDrawIssue = true;
                            break;
                        case MessageSeverity.Warning:
                            DebugLog.Warning($"{prefix}{description}");
                            if (isDrawCategory && attributable) sawDrawIssue = true;
                            break;
                    }
                }
            }

            if (sawDrawIssue)
                DebugDumpTree();

            nativeInfoQueue->ClearStoredMessages();
        }


        /// <summary>
        ///   Describes the DRED (Device Removed Extended Data) of a removed device: the command lists the GPU did not
        ///   finish, with the operations around the one it stopped at, and the page fault address if any.
        /// </summary>
        /// <returns>The report, or <see langword="null"/> if DRED has nothing (not enabled, or the device is not removed).</returns>
        internal string GetDredReport()
        {
            // Operations shown on each side of the one the GPU stopped at
            const uint OperationContext = 4;

            if (nativeDevice is null)
                return null;

            HResult result = nativeDevice->QueryInterface(out ComPtr<ID3D12DeviceRemovedExtendedData> dred);
            if (result.IsFailure || dred.IsNull())
                return null;

            var report = new StringBuilder();

            DredAutoBreadcrumbsOutput breadcrumbsOutput = default;
            result = dred.GetAutoBreadcrumbsOutput(ref breadcrumbsOutput);
            if (result.IsSuccess)
            {
                for (var node = breadcrumbsOutput.PHeadAutoBreadcrumbNode; node is not null; node = node->PNext)
                {
                    var completed = node->PLastBreadcrumbValue is not null ? *node->PLastBreadcrumbValue : 0;
                    if (completed >= node->BreadcrumbCount)
                        continue;

                    var cmdListName = Marshal.PtrToStringUni((nint) node->PCommandListDebugNameW) ?? "(unnamed)";
                    var cmdQueueName = Marshal.PtrToStringUni((nint) node->PCommandQueueDebugNameW) ?? "(unnamed)";
                    report.AppendLine($"[DRED] Unfinished command list {cmdListName} on queue {cmdQueueName}: {completed} of {node->BreadcrumbCount} operations done");

                    var first = completed > OperationContext ? completed - OperationContext : 0;
                    var last = Math.Min(node->BreadcrumbCount, completed + OperationContext + 1);
                    for (var i = first; i < last; i++)
                    {
                        var marker = i < completed ? "done" : i == completed ? "STOPPED HERE" : "pending";
                        report.AppendLine($"[DRED]   {i}: {node->PCommandHistory[i]} ({marker})");
                    }
                }
            }

            DredPageFaultOutput pageFaultOutput = default;
            result = dred.GetPageFaultAllocationOutput(ref pageFaultOutput);
            if (result.IsSuccess && pageFaultOutput.PageFaultVA != 0)
                report.AppendLine($"[DRED] Page fault at VA: 0x{pageFaultOutput.PageFaultVA:X16}");

            dred.Release();

            return report.Length > 0 ? report.ToString().TrimEnd() : null;
        }


        /// <summary>
        ///   Executes a Compiled Command List.
        /// </summary>
        /// <param name="commandList">
        ///   The Compiled Command List to execute.
        /// </param>
        /// <returns>The sync point of the execution of the Command List.</returns>
        internal GpuSyncPoint ExecuteCommandListInternal(CompiledCommandList commandList)
        {
            ulong commandListFenceValue;
            GpuSyncPoint syncPoint;
            lock (QueueLock)
            {
                // No GPU wait on our own fences, as in ExecuteCommandLists
                commandListFenceValue = CommandListFence.NextFenceValue;

                if (RecordLayoutCorrections(commandList.RecordedTransitions, commandListFenceValue))
                {
                    var correction = (ID3D12CommandList*) layoutCorrectionCommandList;
                    nativeCommandQueue->ExecuteCommandLists(NumCommandLists: 1, in correction);
                }

                var nativeCommandList = commandList.NativeCommandList.AsComPtr<ID3D12GraphicsCommandList7, ID3D12CommandList>();
                nativeCommandQueue->ExecuteCommandLists(NumCommandLists: 1, ref nativeCommandList);

                syncPoint = CommandListFence.Signal(NativeCommandQueue);
                SetStagingWriteSyncPoints(commandList, syncPoint);

                if (IsDebugMode)
                {
                    // Aggregate this CL's per-scope counters into the device-wide scope tree.
                    // We don't drain debug messages here — that happens once per frame in
                    // PopDebugScope when the outermost scope closes, so the tree is complete
                    // and no misleading "active scope" annotation is shown on per-message logs.
                    DebugAggregateLocalCounters(commandList.Builder.DebugScopeExtractLocalCounters());
                }
            }

            RecycleCommandListResources(commandList, commandListFenceValue);

            return syncPoint;
        }

        /// <summary>
        ///   Gives the staging Graphics Resources a Command List writes the sync point of its submission.
        ///   Called under <see cref="QueueLock"/>, so a resource always keeps the sync point of its last submitted write.
        /// </summary>
        private static void SetStagingWriteSyncPoints(CompiledCommandList commandList, GpuSyncPoint syncPoint)
        {
            foreach (var stagingResource in commandList.StagingResources)
            {
                stagingResource.WriteSyncPoint = syncPoint;
            }
        }

        /// <summary>
        ///   Replays the layout changes a Command List recorded on the layouts the earlier submissions left (see
        ///   <see cref="SubmittedLayoutReplay"/>), and records the barriers it needs before it in
        ///   <see cref="layoutCorrectionCommandList"/>. Called under <see cref="QueueLock"/>.
        /// </summary>
        /// <returns><see langword="true"/> if <see cref="layoutCorrectionCommandList"/> must run just before the Command List.</returns>
        private bool RecordLayoutCorrections(List<RecordedTransition> recordedTransitions, ulong fenceValue)
        {
            layoutCorrections.Clear();
            SubmittedLayoutReplay.Replay(recordedTransitions, layoutCorrections);

            // A resource disposed since its transition was recorded can no longer be used by the Command List
            layoutCorrections.RemoveAll(correction => correction.Resource.NativeResource.Handle is null);
            if (layoutCorrections.Count == 0)
                return false;

            var commandAllocator = CommandAllocators.GetObject(CommandListFence.Fence.GetCompletedValue());
            HResult result;
            if (layoutCorrectionCommandList is null)
            {
                result = nativeDevice->CreateCommandList(nodeMask: 0, CommandListType.Direct, commandAllocator, pInitialState: ref NullRef<ID3D12PipelineState>(),
                                                         out ComPtr<ID3D12GraphicsCommandList7> commandList);
                layoutCorrectionCommandList = commandList;
            }
            else
            {
                result = layoutCorrectionCommandList->Reset(commandAllocator, pInitialState: ref NullRef<ID3D12PipelineState>());
            }
            if (result.IsFailure)
                result.Throw();

            var count = layoutCorrections.Count;
            Span<D3D12TextureBarrier> barriers = count <= 64 ? stackalloc D3D12TextureBarrier[count] : new D3D12TextureBarrier[count];
            for (int i = 0; i < count; i++)
            {
                var correction = layoutCorrections[i];
                barriers[i] = CommandList.TextureBarrier(correction.Resource, correction.Subresource, correction.LayoutBefore, correction.LayoutAfter);
            }
            fixed (D3D12TextureBarrier* pBarriers = barriers)
            {
                var group = new D3D12BarrierGroup { Type = D3D12BarrierType.Texture, NumBarriers = (uint) count, PBarriers = pBarriers };
                layoutCorrectionCommandList->Barrier(1, (BarrierGroup*) &group);
            }

            result = layoutCorrectionCommandList->Close();
            if (result.IsFailure)
                result.Throw();

            CommandAllocators.RecycleObject(fenceValue, commandAllocator);
            return true;
        }

        /// <summary>
        ///   Recycles the resources associated with a Compiled Command List, making them available for reuse.
        /// </summary>
        /// <param name="commandList">The Compiled Command List whose resources are to be recycled.</param>
        /// <param name="fenceValue">
        ///   The fence value associated with the Command List, used to track resource usage and ensure proper
        ///   synchronization.
        /// </param>
        /// <remarks>
        ///   <para>
        ///     This method releases and clears staging Graphics Resources, Descriptor heaps, and other
        ///     resources associated with the specified Compiled Command List.
        ///   </para>
        ///   <para>
        ///     It also enqueues the internal native Command List for reuse and recycles the Command Allocator.
        ///   </para>
        ///   <para>
        ///     Callers should ensure that the specified <paramref name="fenceValue"/> accurately reflects
        ///     the point at which the resources are no longer in use to avoid synchronization issues.
        ///   </para>
        /// </remarks>
        private void RecycleCommandListResources(CompiledCommandList commandList, ulong fenceValue)
        {
            StagingResourceLists.Release(commandList.StagingResources);
            commandList.StagingResources.Clear();

            // CPU-side only, and already replayed at submission: unlike the GPU resources below, they need no fence
            commandList.RecordedTransitions.Clear();
            RecordedTransitionLists.Release(commandList.RecordedTransitions);

            // Recycle resources (SRVs, UAVs, Samplers, etc.)
            foreach (var heap in commandList.SrvHeaps)
            {
                SrvHeaps.RecycleObject(fenceValue, heap);
            }
            commandList.SrvHeaps.Clear();
            DescriptorHeapLists.Release(commandList.SrvHeaps);

            foreach (var heap in commandList.SamplerHeaps)
            {
                SamplerHeaps.RecycleObject(fenceValue, heap);
            }
            commandList.SamplerHeaps.Clear();
            DescriptorHeapLists.Release(commandList.SamplerHeaps);

            var nativeCommandList  = commandList.NativeCommandList;
            commandList.Builder.NativeCommandLists.Enqueue(nativeCommandList);

            CommandAllocators.RecycleObject(fenceValue, commandList.NativeCommandAllocator);
        }

        /// <summary>
        ///   Tags a Graphics Resource as having no alive references, meaning it should be safe to dispose it
        ///   or discard its contents during the next <see cref="CommandList.MapSubResource"/> or <c>SetData</c> operation.
        /// </summary>
        /// <param name="resourceLink">
        ///   A <see cref="GraphicsResourceLink"/> object identifying the Graphics Resource along some related allocation information.
        /// </param>
        internal partial void TagResourceAsNotAlive(GraphicsResourceLink resourceLink)
        {
            // Query Pools come from the allocator too; only dynamic Textures and Buffers need handling
            Debug.Assert(resourceLink?.Resource is not null, "Resource link cannot be null, and must have a Graphics Resource.");

            if (resourceLink.Resource is Texture { Usage: GraphicsResourceUsage.Dynamic })
            {
                // Increase the reference count until GPU is done with the resource
                resourceLink.ReferenceCount++;
                FrameTemporaryResources.Enqueue(FrameFence.NextFenceValue, resourceLink);
            }

            if (resourceLink.Resource is Buffer { Usage: GraphicsResourceUsage.Dynamic })
            {
                // Increase the reference count until GPU is done with the resource
                resourceLink.ReferenceCount++;
                FrameTemporaryResources.Enqueue(FrameFence.NextFenceValue, resourceLink);
            }
        }
    }
}

#endif
