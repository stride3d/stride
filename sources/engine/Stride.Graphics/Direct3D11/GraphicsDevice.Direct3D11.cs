// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

using Silk.NET.Core.Native;
using Silk.NET.DXGI;
using Silk.NET.Direct3D11;

using Stride.Core;
using Stride.Core.Diagnostics;
using Stride.Core.UnsafeExtensions;

using static Stride.Graphics.ComPtrHelpers;
using static Stride.Graphics.DxgiConstants;

namespace Stride.Graphics
{
    public unsafe partial class GraphicsDevice
    {
        internal readonly int ConstantBufferDataPlacementAlignment = 16;

        private const GraphicsPlatform GraphicPlatform = GraphicsPlatform.Direct3D11;

        private bool simulateReset = false;
        private string rendererName;

        private ID3D11Device* nativeDevice;
        private uint nativeDeviceVersion;

        private ID3D11DeviceContext* nativeDeviceContext;
        private uint nativeDeviceContextVersion;

        // The immediate context as ID3D11DeviceContext4, which signals GraphicsFence; null without GraphicsFence
        private ID3D11DeviceContext4* nativeDeviceContext4;

        /// <summary>
        ///   Gets the fence the immediate context signals at <see cref="CommandList.Flush"/> and at the end of a frame, or
        ///   <see langword="null"/> when the driver has no <c>ID3D11Fence</c>: then every <see cref="GpuSyncPoint"/> is completed.
        /// </summary>
        internal FenceHelper GraphicsFence { get; private set; }

        // The Read Buffers the GPU copies into that the next signal of GraphicsFence follows
        private readonly List<GraphicsResource> unsignaledWrites = [];

        // The thread that uses the immediate context: the last one that created the device, began a frame or recorded a read-back
        private int renderThreadId;

        // The read-backs with a copy the CPU can't read yet, which the render thread maps once the GPU has run it
        private readonly List<IInFlightReadback> inFlightReadbacks = [];

        private ID3D11InfoQueue* nativeInfoQueue;

        // GBV message IDs from D3D11_MESSAGE_ID, populated lazily via reflection so the scan
        // only runs in debug mode (InfoQueue draining never happens in release → Value is
        // never queried). Robust against SDK additions to the GBV enum range.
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
        ///   Gets the internal Direct3D 11 Device.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        public ComPtr<ID3D11Device> NativeDevice => ToComPtr(nativeDevice);

        /// <summary>
        ///   Gets the version number of the native Direct3D device supported.
        /// </summary>
        /// <value>
        ///   This indicates the latest Direct3D device interface version supported by this device.
        ///   For example, if the value is 4, then this device supports up to <see cref="ID3D11Device4"/>.
        /// </value>
        internal uint NativeDeviceVersion => nativeDeviceVersion;

        /// <summary>
        ///   Gets the internal Direct3D 11 Device Context.
        /// </summary>
        /// <remarks>
        ///   If the reference is going to be kept, use <c>AddRef()</c> on the COM pointer to increment the internal
        ///   reference count, and <see cref="ComPtr{T}.Dispose()"/> when no longer needed to release the object.
        /// </remarks>
        internal ComPtr<ID3D11DeviceContext> NativeDeviceContext => ToComPtr(nativeDeviceContext);

        /// <summary>
        ///   Gets the version number of the native Direct3D device context supported.
        /// </summary>
        /// <value>
        ///   This indicates the latest Direct3D device context interface version supported by this device.
        ///   For example, if the value is 4, then this device context supports up to <see cref="ID3D11DeviceContext4"/>.
        /// </value>
        internal uint NativeDeviceContextVersion => nativeDeviceContextVersion;

        private readonly Queue<ComPtr<ID3D11Query>> disjointQueries = new(4);
        private readonly Stack<ComPtr<ID3D11Query>> currentDisjointQueries = new(2);

        /// <summary>
        ///   The requested graphics profile for the Graphics Device.
        /// </summary>
        internal GraphicsProfile RequestedProfile;

        private CreateDeviceFlag creationFlags;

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

                var result = (DeviceRemoveReason) nativeDevice->GetDeviceRemovedReason();

                return result switch
                {
                    DeviceRemoveReason.DeviceRemoved => GraphicsDeviceStatus.Removed,
                    DeviceRemoveReason.DeviceReset => GraphicsDeviceStatus.Reset,
                    DeviceRemoveReason.DeviceHung => GraphicsDeviceStatus.Hung,
                    DeviceRemoveReason.DriverInternalError => GraphicsDeviceStatus.InternalError,
                    DeviceRemoveReason.InvalidCall => GraphicsDeviceStatus.InvalidCall,

                    < 0 => GraphicsDeviceStatus.Lost,
                    _ => GraphicsDeviceStatus.Normal
                };
            }
        }

        /// <summary>
        ///   Marks the Graphics Device Context as <strong>active</strong> on the current thread.
        /// </summary>
        public void Begin()
        {
            const int S_FALSE = 1;

            BeginFrame();
            Volatile.Write(ref renderThreadId, Environment.CurrentManagedThreadId);
            MapCompletedReadbacks();

            FrameTriangleCount = 0;
            FrameDrawCalls = 0;

            Unsafe.SkipInit(out QueryDataTimestampDisjoint queryResult);

            ComPtr<ID3D11Query> currentDisjointQuery = default;

            // Try to read back the oldest disjoint query and reuse it. If not ready, create a new one
            if (disjointQueries.Count > 0)
            {
                currentDisjointQuery = disjointQueries.Peek();

                var dataSize = currentDisjointQuery.GetDataSize();
                HResult result = nativeDeviceContext->GetData(currentDisjointQuery, ref queryResult, dataSize, (int) AsyncGetdataFlag.Donotflush);

                if (result == S_FALSE)
                {
                    // The query is not ready yet, so we cannot reuse it. Create a new one
                    currentDisjointQuery = CreateQuery();
                }
                else if (result.IsFailure)
                {
                    // If we failed to get the data, throw an exception
                    result.Throw();
                }
                else
                {
                    // The query is ready, we can reuse it
                    TimestampFrequency = (long)queryResult.Frequency;
                    currentDisjointQuery = disjointQueries.Dequeue();
                }
            }
            else
            {
                // If we have no disjoint queries available, create a new one
                currentDisjointQuery = CreateQuery();
            }

            currentDisjointQueries.Push(currentDisjointQuery);

            nativeDeviceContext->Begin(currentDisjointQuery);

            //
            // Creates a new disjoint query for timestamp profiling.
            //
            ComPtr<ID3D11Query> CreateQuery()
            {
                var disjointQueryDescription = new QueryDesc(Query.TimestampDisjoint);
                ComPtr<ID3D11Query> query = default;

                HResult result = nativeDevice->CreateQuery(in disjointQueryDescription, ref query);

                if (result.IsFailure)
                    result.Throw();

                return query;
            }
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
            EndFrame();

            // If this fails, it means Begin() / End() don't match, something is very wrong
            var currentDisjointQuery = currentDisjointQueries.Pop();
            nativeDeviceContext->End(currentDisjointQuery);
            disjointQueries.Enqueue(currentDisjointQuery);

            TransientBuffers.EndFrame();
            TransientBuffers.Reclaim();

            // The copies of the frame complete at a sync point; the Present before has flushed the rest of the frame
            if (unsignaledWrites.Count > 0)
            {
                SignalGraphics();
                nativeDeviceContext->Flush();
            }

            if (IsDebugMode)
            {
                // Process any messages in the InfoQueue
                ProcessInfoQueueMessages();
            }
        }

        /// <summary>
        ///   Executes a Compiled Command List.
        /// </summary>
        /// <param name="commandList">The Compiled Command List to execute.</param>
        /// <returns>
        ///   The sync point of the submission: once it is completed, the GPU has run the commands of the Command List.
        /// </returns>
        /// <exception cref="NotImplementedException">Deferred CommandList execution is not implemented for Direct3D 11.</exception>"
        /// <remarks>
        ///   A Compiled Command List is a list of commands that have been recorded for execution on the Graphics Device
        ///   at a later time. This method executes the commands in the list. This is known as <em>deferred execution</em>.
        /// </remarks>
        public GpuSyncPoint ExecuteCommandList(CompiledCommandList commandList) => throw new NotImplementedException();

        /// <summary>
        ///   Executes multiple Compiled Command Lists.
        /// </summary>
        /// <param name="count">The number of Compiled Command Lists to execute.</param>
        /// <param name="commandLists">The Compiled Command Lists to execute.</param>
        /// <returns>
        ///   The sync point of the submission: once it is completed, the GPU has run the commands of the Command Lists.
        /// </returns>
        /// <exception cref="NotImplementedException">Deferred CommandList execution is not implemented for Direct3D 11.</exception>"
        /// <remarks>
        ///   A Compiled Command List is a list of commands that have been recorded for execution on the Graphics Device
        ///   at a later time. This method executes the commands in the list. This is known as <em>deferred execution</em>.
        /// </remarks>
        public GpuSyncPoint ExecuteCommandLists(int count, CompiledCommandList[] commandLists) => throw new NotImplementedException();

        /// <summary>
        ///   Gets a value indicating whether the calling thread uses the immediate context: the last thread that created the
        ///   device, began a frame or recorded a copy into a Read Buffer. Only that thread records commands and maps resources.
        /// </summary>
        internal bool IsRenderThread => Environment.CurrentManagedThreadId == Volatile.Read(ref renderThreadId);

        /// <summary>
        ///   Signals <see cref="GraphicsFence"/> after the commands recorded so far, and gives the Read Buffers copied into
        ///   since the last signal its sync point. Called on the render thread, which then flushes the context.
        /// </summary>
        /// <returns>The sync point of the signal, or <see langword="default"/> without <see cref="GraphicsFence"/>.</returns>
        internal GpuSyncPoint SignalGraphics()
        {
            if (GraphicsFence is null)
                return default;

            var syncPoint = GraphicsFence.Signal(nativeDeviceContext4);
            foreach (var resource in unsignaledWrites)
            {
                resource.WriteSyncPoint = syncPoint;
                // Last, for the read-backs that check it on other threads
                Volatile.Write(ref resource.UpdatingRecording, 0);
            }
            unsignaledWrites.Clear();
            return syncPoint;
        }

        /// <summary>
        ///   Records that the GPU copies into a Read Buffer: its <see cref="GraphicsResource.WriteSyncPoint"/> comes with
        ///   the next signal of <see cref="GraphicsFence"/>, at <see cref="CommandList.Flush"/> or the end of the frame.
        /// </summary>
        internal void TrackGpuWrite(Buffer buffer)
        {
            // A thread can record outside a frame: it then has to map the copy itself
            Volatile.Write(ref renderThreadId, Environment.CurrentManagedThreadId);

            if (GraphicsFence is null || buffer.UpdatingRecording != 0)
                return;

            // The immediate context is the one recording: the fence value of the signal that ends it names it
            buffer.UpdatingRecording = (long) GraphicsFence.NextFenceValue;
            unsignaledWrites.Add(buffer);
        }

        /// <summary>
        ///   A read-back with copies the CPU can't read yet. The render thread maps the Buffer of each once the GPU has
        ///   run it, so that other threads can read it.
        /// </summary>
        internal interface IInFlightReadback
        {
            /// <summary>
            ///   Maps the newest copy the GPU has run, if it is not mapped yet. Called on the render thread.
            /// </summary>
            /// <returns><see langword="true"/> once the last copy is mapped: nothing is left to map.</returns>
            bool MapCompletedCopies();
        }

        /// <summary>
        ///   Has the render thread map the copies of a read-back as the GPU runs them, at the start of each frame and at
        ///   <see cref="CommandList.Flush"/>. Called on the render thread.
        /// </summary>
        internal void AddInFlightReadback(IInFlightReadback readback) => inFlightReadbacks.Add(readback);

        /// <summary>
        ///   Forgets a read-back that is disposed. Called on the render thread.
        /// </summary>
        internal void RemoveInFlightReadback(IInFlightReadback readback) => inFlightReadbacks.Remove(readback);

        /// <summary>
        ///   Maps the copies of the read-backs that the GPU has run. Called on the render thread.
        /// </summary>
        internal void MapCompletedReadbacks()
        {
            for (int i = inFlightReadbacks.Count - 1; i >= 0; i--)
            {
                if (inFlightReadbacks[i].MapCompletedCopies())
                    inFlightReadbacks.RemoveAt(i);
            }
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
        private unsafe partial void InitializePostFeatures()
        {
            // Create the main Command List
            // NOTE: The lifetime of the Command List is managed by this GraphicsDevice, so the Command List
            //       should not Release()
            InternalMainCommandList = new CommandList(this).DisposeBy(this);

            ReadTimestampFrequency();
        }

        /// <summary>
        ///   Reads the tick frequency of timestamp queries with an empty disjoint query, so it is known before
        ///   <see cref="Begin"/> reads back the first frame's disjoint query.
        /// </summary>
        private void ReadTimestampFrequency()
        {
            const int S_FALSE = 1;

            var disjointQueryDescription = new QueryDesc(Query.TimestampDisjoint);
            ComPtr<ID3D11Query> query = default;

            HResult result = nativeDevice->CreateQuery(in disjointQueryDescription, ref query);

            if (result.IsFailure)
                result.Throw();

            try
            {
                nativeDeviceContext->Begin(query);
                nativeDeviceContext->End(query);

                Unsafe.SkipInit(out QueryDataTimestampDisjoint queryResult);

                // GetData flushes the context; an empty query completes as soon as the GPU reaches it
                while ((result = nativeDeviceContext->GetData(query, ref queryResult, query.GetDataSize(), GetDataFlags: 0)) == S_FALSE)
                    Thread.Yield();

                if (result.IsFailure)
                    result.Throw();

                TimestampFrequency = (long) queryResult.Frequency;
            }
            finally
            {
                query.Release();
            }
        }

        private partial string GetRendererName() => rendererName;

        internal partial string GetDeviceLostDetails()
        {
            if (nativeDevice is null)
                return null;

            // The raw reason also names the losses the status can only call Lost (out of memory, etc.)
            int reason = nativeDevice->GetDeviceRemovedReason();
            return reason < 0 ? $"Removal reason: 0x{reason:X8}." : null;
        }

        /// <summary>
        ///   Initialize the platform-specific implementation of the Graphics Device.
        /// </summary>
        /// <param name="graphicsProfiles">A non-<see langword="null"/> list of the graphics profiles to try, in order of preference.</param>
        /// <param name="deviceCreationFlags">The device creation flags.</param>
        /// <param name="windowHandle">The window handle.</param>
        private unsafe partial void InitializePlatformDevice(GraphicsProfile[] graphicsProfiles, DeviceCreationFlags deviceCreationFlags, object windowHandle)
        {
            rendererName = Adapter.Description;

            // GpuMarkers is not a Direct3D 11 flag: CreateDevice would reject it
            creationFlags = (CreateDeviceFlag) (deviceCreationFlags & ~DeviceCreationFlags.GpuMarkers);
            // A WinUI 3 SwapChainPanel presents through DirectComposition, which needs a BGRA-capable device.
            if (windowHandle is WindowHandle { Context: Stride.Games.AppContextType.WinUI3 })
                creationFlags |= CreateDeviceFlag.BgraSupport;

            var d3d11 = D3D11.GetApi(window: null);

            // Create D3D11 Device with feature Level based on profile
            for (int index = 0; index < graphicsProfiles.Length; index++)
            {
                // Map GraphicsProfiles to D3D11 FeatureLevels
                var graphicsProfile = graphicsProfiles[index];
                var featureLevel = graphicsProfile.ToFeatureLevel();

                // INTEL workaround: it seems Intel driver doesn't support properly feature level 9.x. Fallback to 10.
                if (Adapter.VendorId == 0x8086)
                {
                    // TODO: This is relevant still? Newer Intel Arc HW and drivers should have better support for 9.x
                    if (featureLevel < D3DFeatureLevel.Level100)
                        featureLevel = D3DFeatureLevel.Level100;
                }

                // RenderDoc workaround: Force level 10+ (otherwise it crashes on StartFrameCapture)
                if (IsRenderDocLoaded())
                {
                    if (featureLevel < D3DFeatureLevel.Level100)
                        featureLevel = D3DFeatureLevel.Level100;
                }

                var adapter = Adapter.NativeAdapter.AsComPtr<IDXGIAdapter1, IDXGIAdapter>();
                ComPtr<ID3D11Device> device = default;
                ComPtr<ID3D11DeviceContext> deviceContext = default;
                D3DFeatureLevel usedFeatureLevel = 0;

                HResult result = d3d11.CreateDevice(adapter, D3DDriverType.Unknown, Software: 0, (uint) creationFlags,
                                                    in featureLevel, FeatureLevels: 1, D3D11.SdkVersion,
                                                    ref device, ref usedFeatureLevel, ref deviceContext);

                // Without Windows' "Graphics Tools" feature there is no debug layer: go on without it, as the other APIs do
                if (result.Value == ErrorSdkComponentMissing && creationFlags.HasFlag(CreateDeviceFlag.Debug))
                {
                    Log.Warning("[D3D11] The debug layer is not installed (Windows optional feature \"Graphics Tools\"): creating the device without it");
                    creationFlags &= ~CreateDeviceFlag.Debug;
                    IsDebugMode = false;
                    index--;
                    continue;
                }
                if (result.IsFailure)
                {
                    if (index == graphicsProfiles.Length - 1)
                        result.Throw();
                    else
                        continue;
                }

                nativeDevice = device;
                nativeDeviceVersion = GetLatestDeviceVersion(nativeDevice);

                nativeDeviceContext = deviceContext;
                nativeDeviceContextVersion = GetLatestDeviceContextVersion(nativeDeviceContext);

                // INTEL workaround: force ShaderProfile to be 10+ as well
                if (Adapter.VendorId == 0x8086)
                {
                    // TODO: This is relevant still? Newer Intel Arc HW and drivers should have better support for 9.x
                    if (graphicsProfile < GraphicsProfile.Level_10_0 && (!shaderProfile.HasValue || shaderProfile.Value < GraphicsProfile.Level_10_0))
                        shaderProfile = GraphicsProfile.Level_10_0;
                }

                RequestedProfile = graphicsProfile;
                break;
            }

            IsProfilingSupported = IsDebugMode || deviceCreationFlags.HasFlag(DeviceCreationFlags.GpuMarkers);

            GraphicsFence = FenceHelper.TryCreate(nativeDevice);
            if (GraphicsFence is not null)
            {
                HResult result = nativeDeviceContext->QueryInterface(out ComPtr<ID3D11DeviceContext4> context4);
                if (result.IsSuccess)
                {
                    nativeDeviceContext4 = context4.Handle;
                }
                else
                {
                    GraphicsFence.Dispose();
                    GraphicsFence = null;
                }
            }
            renderThreadId = Environment.CurrentManagedThreadId;

            if (IsDebugMode)
            {
                HResult result = nativeDevice->QueryInterface(out ComPtr<ID3D11InfoQueue> infoQueue);

                if (result.IsSuccess && infoQueue.IsNotNull())
                {
                    // RenderDoc intercepts ID3D11InfoQueue with a stub that drops every call (see
                    // DummyID3D11InfoQueue in renderdoc/driver/d3d11/d3d11_device.cpp). The filter
                    // install and message drain below will appear to succeed but emit nothing,
                    // so warn the user upfront.
                    if (Win32.GetModuleHandle("renderdoc.dll") != 0)
                    {
                        Log.Warning("[D3D11] RenderDoc detected — D3D11 debug-layer messages will not surface through the logger (RenderDoc returns a stub ID3D11InfoQueue)");
                    }

                    nativeInfoQueue = infoQueue;

                    infoQueue.SetMessageCountLimit(1000);

                    // Break only under a native debugger, which resumes the debug layer after the break. Without one
                    // (a managed-only debugger included), the break is an exception that leaves the debug layer's lock
                    // held, and its next call on any thread waits forever. The errors reach the log either way.
                    bool breakOnErrors = Win32.IsDebuggerPresent();
                    infoQueue.SetBreakOnSeverity(MessageSeverity.Corruption, breakOnErrors);
                    infoQueue.SetBreakOnSeverity(MessageSeverity.Error, breakOnErrors);
                    infoQueue.SetBreakOnSeverity(MessageSeverity.Warning, false);

                    // Suppress known harmless warnings:
                    // - RT/SRV binding hazards: texture still bound as SRV while set as RT (or vice versa).
                    //   D3D11 auto-unbinds the conflicting slot — on D3D12/Vulkan this is handled
                    //   explicitly by SubresourceLayoutTracker which issues the proper barriers.
                    // - SetPrivateData changing params: debug name size mismatch when reusing resources.
                    var deniedMessages = stackalloc MessageID[]
                    {
                        MessageID.DeviceOmsetrendertargetsHazard,
                        MessageID.DevicePssetshaderresourcesHazard,
                        MessageID.SetprivatedataChangingparams,
                    };

                    Silk.NET.Direct3D11.InfoQueueFilter filter = new()
                    {
                        DenyList = new Silk.NET.Direct3D11.InfoQueueFilterDesc
                        {
                            NumIDs = 3,
                            PIDList = deniedMessages,
                        }
                    };
                    infoQueue.AddStorageFilterEntries(ref filter);
                }
            }

            return;

            //
            // Queries the latest Direct3D 11 device version supported.
            //
            static uint GetLatestDeviceVersion(ID3D11Device* device)
            {
                HResult result;
                uint deviceVersion;

                if ((result = device->QueryInterface<ID3D11Device5>(out _)).IsSuccess)
                {
                    deviceVersion = 5;
                    device->Release();
                }
                else if ((result = device->QueryInterface<ID3D11Device4>(out _)).IsSuccess)
                {
                    deviceVersion = 4;
                    device->Release();
                }
                else if ((result = device->QueryInterface<ID3D11Device3>(out _)).IsSuccess)
                {
                    deviceVersion = 3;
                    device->Release();
                }
                else if ((result = device->QueryInterface<ID3D11Device2>(out _)).IsSuccess)
                {
                    deviceVersion = 2;
                    device->Release();
                }
                else if ((result = device->QueryInterface<ID3D11Device1>(out _)).IsSuccess)
                {
                    deviceVersion = 1;
                    device->Release();
                }
                else
                {
                    deviceVersion = 0;
                }

                return deviceVersion;
            }

            //
            // Queries the latest Direct3D 11 device context version supported.
            //
            static uint GetLatestDeviceContextVersion(ID3D11DeviceContext* deviceContext)
            {
                HResult result;
                uint deviceContextVersion;

                if ((result = deviceContext->QueryInterface<ID3D11DeviceContext4>(out _)).IsSuccess)
                {
                    deviceContextVersion = 4;
                    deviceContext->Release();
                }
                else if ((result = deviceContext->QueryInterface<ID3D11DeviceContext3>(out _)).IsSuccess)
                {
                    deviceContextVersion = 3;
                    deviceContext->Release();
                }
                else if ((result = deviceContext->QueryInterface<ID3D11DeviceContext2>(out _)).IsSuccess)
                {
                    deviceContextVersion = 2;
                    deviceContext->Release();
                }
                else if ((result = deviceContext->QueryInterface<ID3D11DeviceContext1>(out _)).IsSuccess)
                {
                    deviceContextVersion = 1;
                    deviceContext->Release();
                }
                else
                {
                    deviceContextVersion = 0;
                }

                return deviceContextVersion;
            }

            //
            // Determines if RenderDoc is loaded in the current process.
            //
            static bool IsRenderDocLoaded()
            {
                if (OperatingSystem.IsWindows())
                {
                    return Win32.GetModuleHandle("renderdoc.dll") != 0;
                }
                return false;
            }
        }

        /// <summary>
        ///   Called when a message is received from the Direct3D 11 InfoQueue.
        ///   This method calls the <see cref="DeviceInfoQueueMessage"/> event handler.
        /// </summary>
        /// <param name="message">The message received from the InfoQueue.</param>
        private void OnDeviceInfoQueueMessage(ref readonly Message message)
        {
            var description = StringMarshal.GetString(message.PDescription);

            // D3D11 has no synchronous-callback API. CPU-side validation is synchronous with the
            // API call, so draining at every BeginProfile/EndProfile gives accurate leaf
            // attribution. GBV messages arrive asynchronously and we detect them by ID via the
            // reflection-built set. DebugGpuValidationEnabled is the kill-switch override.
            bool isDrawCategory = message.Category is MessageCategory.StateSetting
                                                   or MessageCategory.Execution
                                                   or MessageCategory.ResourceManipulation;
            bool isGbv = DebugGpuValidationEnabled || gbvMessageIds.Value.Contains(message.ID);
            bool attributable = isDrawCategory && !isGbv;
            string scopePrefix = "";
            DebugScopeFrame leaf = null;
            if (attributable)
            {
                leaf = GetDebugCurrentFrame();
                var leafName = GetDebugLeafScopeName();
                if (leafName is not null) scopePrefix = $"[{leafName}]: ";
            }

            switch (message.Severity)
            {
                case MessageSeverity.Corruption:
                case MessageSeverity.Error:
                    DebugLog.Error($"[D3D11] {scopePrefix}{description}");
                    if (leaf is not null) leaf.Errors++;
                    if (attributable) debugSawDrawIssue = true;
                    break;
                case MessageSeverity.Warning:
                    DebugLog.Warning($"[D3D11] {scopePrefix}{description}");
                    if (leaf is not null) leaf.Warnings++;
                    if (attributable) debugSawDrawIssue = true;
                    break;
            }

            DeviceInfoQueueMessage?.Invoke(in message, description);
        }

        /// <summary>
        ///   Processes all messages stored in the information queue, and invokes the <see cref="DeviceInfoQueueMessage"/> event handler
        ///   for each message.
        /// </summary>
        internal void ProcessInfoQueueMessages()
        {
            Debug.Assert(nativeInfoQueue is not null, "NativeInfoQueue is null. Ensure that the Graphics Device is initialized with the Debug flag.");

            var numMessages = nativeInfoQueue->GetNumStoredMessages();
            if (numMessages == 0)
                return;

            for (var i = 0ul; i < numMessages; i++)
            {
                ProcessMessage(i);
            }

            nativeInfoQueue->ClearStoredMessages();

            //
            // Retrieves a message from the InfoQueue and invokes the event handler.
            //
            void ProcessMessage(ulong index)
            {
                nuint messageLength = default;
                HResult result = nativeInfoQueue->GetMessageA(index, pMessage: null, ref messageLength);

                if (result.IsFailure)
                    result.Throw();

                Span<byte> messageBytes = stackalloc byte[(int) messageLength];

                ref var message = ref Unsafe.As<byte, Message>(ref messageBytes.GetReference());
                result = nativeInfoQueue->GetMessageA(index, ref message, ref messageLength);

                if (result.IsFailure)
                    result.Throw();

                OnDeviceInfoQueueMessage(in message);
            }
        }

        // Backend implementation of the partial method declared in GraphicsDevice.DebugScope.cs;
        // called once per frame from DebugEndFrame. D3D11 has no synchronous-callback equivalent
        // of ID3D12InfoQueue1, so we poll the InfoQueue here. Aggregation of the immediate CL's
        // localCounters runs first so the tree has data when the dump fires.
        partial void DrainDebugMessages()
        {
            if (InternalMainCommandList is not null)
                DebugAggregateLocalCounters(InternalMainCommandList.DebugScopeExtractLocalCounters());

            if (nativeInfoQueue is not null)
                ProcessInfoQueueMessages();

            if (debugSawDrawIssue)
                DebugDumpTree();
            debugSawDrawIssue = false;
        }

        /// <summary>
        ///   Represents a method that handles messages related to Graphics Device information.
        /// </summary>
        /// <param name="message">A reference to the message containing graphics device information. This parameter is read-only.</param>
        /// <param name="description">An optional description providing additional context about the message. Can be <see langword="null"/>.</param>
        public delegate void GraphicsDeviceInfoMessageHandler(ref readonly Message message, string? description);

        /// <summary>
        ///   Occurs when a message is received in the Graphics Device information queue.
        /// </summary>
        /// <remarks>
        ///   <para>
        ///     This event is triggered when the Direct3D 11 InfoQueue receives a message.
        ///     This only happens if the Graphics Device was created with the <see cref="DeviceCreationFlags.Debug"/> flag.
        ///   </para>
        ///   <para>
        ///     Subscribe to this event to handle messages related to Graphics Device information.
        ///     The event handler receives an argument of type <see cref="Message"/>, which contains the message data.
        ///   </para>
        /// </remarks>
        public event GraphicsDeviceInfoMessageHandler? DeviceInfoQueueMessage;

        /// <summary>
        ///   Makes Direct3D 11-specific adjustments to the Pipeline State objects created by the Graphics Device.
        /// </summary>
        /// <param name="pipelineStateDescription">A Pipeline State description that can be modified and adjusted.</param>
        private partial void AdjustDefaultPipelineStateDescription(ref PipelineStateDescription pipelineStateDescription)
        {
            // On D3D, default state is Less instead of our LessEqual
            // Let's update default pipeline state so that it correspond to D3D state after a "ClearState()"
            pipelineStateDescription.DepthStencilState.DepthBufferFunction = CompareFunction.Less;
        }

        partial void WaitForGPUIdle()
        {
            // Also runs from Window.Closing so queued Presents finish before the window is destroyed:
            // WARP on the Basic Render adapter never completes them afterwards. Bounded, as a healthy
            // queue drains well within this.
            const int GpuIdleTimeoutMs = 10_000;
            const int S_FALSE = 1;

            if (nativeDevice is null || nativeDeviceContext is null)
                return;

            var eventQueryDescription = new QueryDesc(Query.Event);
            ComPtr<ID3D11Query> query = default;

            HResult result = nativeDevice->CreateQuery(in eventQueryDescription, ref query);
            if (result.IsFailure)
                return;

            try
            {
                nativeDeviceContext->End(query);
                nativeDeviceContext->Flush();

                var elapsed = Stopwatch.StartNew();
                int completed = 0;
                while (nativeDeviceContext->GetData(query, ref completed, sizeof(int), GetDataFlags: 0) == S_FALSE)
                {
                    if (elapsed.ElapsedMilliseconds > GpuIdleTimeoutMs)
                    {
                        Log.Error($"[D3D11] GPU queue did not drain within {GpuIdleTimeoutMs / 1000}s; continuing teardown. A pending Present whose window was already destroyed can never complete.");
                        return;
                    }
                    Thread.Sleep(1);
                }
            }
            finally
            {
                query.Release();
            }
        }

        /// <summary>
        ///   Releases the platform-specific Graphics Device and all its associated resources.
        /// </summary>
        protected partial void DestroyPlatformDevice()
        {
            ReleaseDevice();
        }

        /// <summary>
        ///   Disposes the Direct3D 11 Device and all its associated resources.
        /// </summary>
        private void ReleaseDevice()
        {
            foreach (var query in disjointQueries)
                query.Release();
            disjointQueries.Clear();

            foreach (var query in currentDisjointQueries)
                query.Release();
            currentDisjointQueries.Clear();

            if (IsDebugMode)
            {
                // Drain before the flush below, which can stall: queued messages die with the process
                ProcessInfoQueueMessages();
            }

            nativeDeviceContext->ClearState();
            nativeDeviceContext->Flush();

            SafeRelease(ref nativeDeviceContext4);
            GraphicsFence?.Dispose();
            GraphicsFence = null;

            // The immediate context holds a reference on the device: the device is not freed while it lives
            SafeRelease(ref nativeDeviceContext);

            if (IsDebugMode)
            {
                // Display D3D11 ref counting info. ClearState dropped the context's references to the resources
                // it had bound, so an object reported with references left, other than the device itself, leaked.
                HResult result = nativeDevice->QueryInterface(out ComPtr<ID3D11Debug> debugDevice);

                if (result.IsSuccess && debugDevice.IsNotNull())
                {
                    debugDevice.ReportLiveDeviceObjects(RldoFlags.Detail);
                    debugDevice.Release();
                }

                // Process any messages in the InfoQueue before releasing the device
                ProcessInfoQueueMessages();

                // Release the InfoQueue
                nativeInfoQueue->ClearStoredMessages();
                SafeRelease(ref nativeInfoQueue);
            }

            SafeRelease(ref nativeDevice);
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
            if (resourceLink.Resource is GraphicsResource resource)
                resource.DiscardNextMap = true;
        }
    }
}

#endif
