// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D12

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

using Silk.NET.Core.Native;
using Silk.NET.DXGI;
using Silk.NET.Direct3D12;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Core.UnsafeExtensions;

using D3D12Box = Silk.NET.Direct3D12.Box;
using D3D12Range = Silk.NET.Direct3D12.Range;
using D3D12Viewport = Silk.NET.Direct3D12.Viewport;
using SilkBox2I = Silk.NET.Maths.Box2D<int>;

using static System.Runtime.CompilerServices.Unsafe;

using System.Numerics;

namespace Stride.Graphics
{
    public unsafe partial class CommandList
    {
        // The last RecordingId given, for all the Command Lists of the process
        private static long lastRecordingId;

        // Descriptor heap for Shader Resource Views (SRV), Constant Buffers (CBV), and Unordered Access Views (UAV)
        private DescriptorHeapWrapper srvHeap;
        private int srvHeapOffset = GraphicsDevice.SrvHeapSize;

        // Descriptor heap for Samplers
        private DescriptorHeapWrapper samplerHeap;
        private int samplerHeapOffset = GraphicsDevice.SamplerHeapSize;

        private PipelineState boundPipelineState;
        private DescriptorSet[] boundDescriptorSets;
        // Set on the native Command List since its last reset, for a flush to set them again on the next one
        private int? boundStencilReference;
        private Color4? boundBlendFactor;
        private int descriptorRecreateCount;
        private readonly ID3D12DescriptorHeap*[] descriptorHeaps = new ID3D12DescriptorHeap*[2];
        private readonly List<ResourceBarrierDescription> pendingBarriers = new(16);

        /// <summary>
        ///   The number of barriers recorded and not flushed yet (checked by the tests).
        /// </summary>
        internal int PendingBarrierCount => pendingBarriers.Count;

        // Scratch list for the barriers of one ResourceBarrierTransition. Reused to avoid per-call allocs.
        private readonly List<SubresourceTransition> barrierTransitions = new(16);

        // The layouts the textures of a copy had before it, to put them back after it
        private readonly List<SubresourceTransition> sourceTransferTransitions = new(16);
        private readonly List<SubresourceTransition> destinationTransferTransitions = new(16);

        // Scratch map for FlushResourceBarriers coalescing. Reused to avoid per-flush allocs.
        private readonly Dictionary<(GraphicsResource, uint), int> barrierCoalesceMap = new(16);

        // Per-CL layout state. Seeded from GraphicsResource.LayoutTracker on first touch; used by
        // ResourceBarrierTransition so the read path can't race concurrent writes. Writes still
        // mirror to the shared tracker (matches Vulkan 03a246a1b8), and texture layout changes are
        // recorded so submission corrects the first-touch guess (SubmittedLayoutReplay).
        private readonly Dictionary<GraphicsResource, SubresourceLayoutTracker> cbLayouts = new();

        // Mappings from CPU-side Descriptor Handles to GPU-side Descriptor Handles. The key also holds the pool reset count
        // of a Descriptor Set (DescriptorSet.PoolResetCount), since a set allocated after a pool reset reuses the handles
        // of an earlier one; it is 0 for the Descriptor of a single view.
        private readonly Dictionary<(nuint Handle, int PoolResetCount), GpuDescriptorHandle> srvMapping = [];
        private readonly Dictionary<(nuint Handle, int PoolResetCount), GpuDescriptorHandle> samplerMapping = [];

        internal readonly Queue<ComPtr<ID3D12GraphicsCommandList7>> NativeCommandLists = new();

        private CompiledCommandList currentCommandList;

        private ref CompiledCommandList OpenCommandList
        {
            get
            {
                if (currentCommandList.Builder is null)
                    ThrowCommandListClosed();
                return ref currentCommandList;
            }
        }

        private ComPtr<ID3D12GraphicsCommandList7> NativeCommandList => OpenCommandList.NativeCommandList;

        private bool IsComputePipelineStateBound => boundPipelineState?.IsCompute is true;


        /// <summary>
        ///   Creates a new <see cref="CommandList"/>.
        /// </summary>
        /// <param name="device">The Graphics Device.</param>
        /// <returns>The new instance of <see cref="CommandList"/>.</returns>
        public static CommandList New(GraphicsDevice device)
        {
            return new CommandList(device);
        }

        /// <summary>
        ///   Initializes a new instance of the <see cref="CommandList"/> class.
        /// </summary>
        /// <param name="device">The Graphics Device.</param>
        private CommandList(GraphicsDevice device) : base(device)
        {
            Reset();
        }

        /// <inheritdoc/>
        protected internal override void OnDestroyed(bool immediately = false)
        {
            // Release current active heaps
            if (srvHeap.Heap.IsNotNull())
            {
                srvHeap.Heap.Release();
                srvHeap.Heap = default;
            }
            if (samplerHeap.Heap.IsNotNull())
            {
                samplerHeap.Heap.Release();
                samplerHeap.Heap = default;
            }

            // Release any heaps accumulated in the current command list
            if (currentCommandList.SrvHeaps is not null)
            {
                foreach (var heap in currentCommandList.SrvHeaps)
                    heap.Release();
                currentCommandList.SrvHeaps.Clear();
            }
            if (currentCommandList.SamplerHeaps is not null)
            {
                foreach (var heap in currentCommandList.SamplerHeaps)
                    heap.Release();
                currentCommandList.SamplerHeaps.Clear();
            }

            RetireUnsubmittedUploadBuffers();
            RetireTransientBuffers();

            // Never submitted, so available right now
            // TODO: Note that it won't be available right away because CommandAllocators is currently not using a PriorityQueue but a simple Queue
            if (currentCommandList.NativeCommandAllocator.IsNotNull())
            {
                GraphicsDevice.CommandAllocators.RecycleObject(GraphicsDevice.GraphicsQueue.Fence.LastSignaledValue, currentCommandList.NativeCommandAllocator);
                currentCommandList.NativeCommandAllocator = null;
            }

            if (currentCommandList.NativeCommandList.IsNotNull())
            {
                NativeCommandLists.Enqueue(currentCommandList.NativeCommandList);
                currentCommandList.NativeCommandList = null;
            }

            while (NativeCommandLists.Count > 0)
            {
                var commandList = NativeCommandLists.Dequeue();
                commandList.Release();
            }

            base.OnDestroyed(immediately);
        }


        /// <summary>
        ///   Resets a Command List back to its initial state as if a new Command List was just created.
        /// </summary>
        public unsafe partial void Reset()
        {
            if (currentCommandList.Builder is not null)
                return;

            DebugScopeResetForNewRecording();

            FlushResourceBarriers();
            ResetSrvHeap(createNewHeap: true);
            ResetSamplerHeap(createNewHeap: true);

            // Clear descriptor mappings
            srvMapping.Clear();
            samplerMapping.Clear();

            cbLayouts.Clear();
            ClearBoundBuffers();

            currentCommandList.Builder = this;
            currentCommandList.RecordingId = Interlocked.Increment(ref lastRecordingId);
            currentCommandList.SrvHeaps = GraphicsDevice.DescriptorHeapLists.Acquire();
            currentCommandList.SamplerHeaps = GraphicsDevice.DescriptorHeapLists.Acquire();
            currentCommandList.StagingResources = GraphicsDevice.StagingResourceLists.Acquire();
            currentCommandList.RecordedTransitions = GraphicsDevice.RecordedTransitionLists.Acquire();
            currentCommandList.UploadUses = GraphicsDevice.PendingUploadLists.Acquire();
            currentCommandList.UploadBuffers = GraphicsDevice.UploadBufferLists.Acquire();

            // Get a new allocator and unused command list
            currentCommandList.NativeCommandAllocator = GraphicsDevice.CommandAllocators.GetObject(GraphicsDevice.GraphicsQueue.Fence.GetCompletedValue());
            ResetCommandList();

            boundPipelineState = null;
            boundDescriptorSets = null;
            boundStencilReference = null;
            boundBlendFactor = null;

            // The new native command list has no viewport or scissor: the next draw sets them again, even if they did not change
            viewportDirty = true;
            scissorsDirty = true;

            //
            // Reset the command list state.
            //
            void ResetCommandList()
            {
                scoped ref var nullInitialPipelineState = ref NullRef<ID3D12PipelineState>();

                if (NativeCommandLists.TryDequeue(out ComPtr<ID3D12GraphicsCommandList7> nativeCommandList))
                {
                    currentCommandList.NativeCommandList = nativeCommandList;

                    HResult result = currentCommandList.NativeCommandList.Reset(currentCommandList.NativeCommandAllocator, ref nullInitialPipelineState);

                    if (result.IsFailure)
                        result.Throw();
                }
                else
                {
                    var commandAllocator = currentCommandList.NativeCommandAllocator;
                    HResult result = NativeDevice.CreateCommandList(nodeMask: 0, CommandListType.Direct, commandAllocator, ref nullInitialPipelineState,
                                                                    out ComPtr<ID3D12GraphicsCommandList7> commandList);
                    if (result.IsFailure)
                        result.Throw();

                    currentCommandList.NativeCommandList = commandList;
                }

                currentCommandList.NativeCommandList.SetDescriptorHeaps(NumDescriptorHeaps: 2, in descriptorHeaps[0]);
            }
        }

        /// <summary>
        ///   Closes and executes the Command List.
        /// </summary>
        public partial GpuSyncPoint Flush()
        {
            return GraphicsDevice.ExecuteCommandList(Close());
        }

        /// <summary>
        ///   Indicates that recording to the Command List has finished.
        /// </summary>
        /// <returns>
        ///   A <see cref="CompiledCommandList"/> representing the frozen list of recorded commands
        ///   that can be executed at a later time.
        /// </returns>
        public partial CompiledCommandList Close()
        {
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();

            AddDrawsToFrameCounters();
            FlushResourceBarriers();

            HResult result = NativeCommandList.Close();

            if (result.IsFailure)
            {
                if (IsDebugMode)
                    GraphicsDevice.FlushDebugMessages();

                result.Throw();
            }

            // Recycle heaps
            ResetSrvHeap(createNewHeap: false);
            ResetSamplerHeap(createNewHeap: false);

            ClearBoundBuffers();
            boundDescriptorSets = null;

            // The next recording fills upload buffers of its own: these ones are retired when this one is submitted
            uploadBuffer = null;

            var commandList = currentCommandList;
            currentCommandList = default;
            return commandList;
        }

        /// <summary>
        ///   Flushes the current Command List and optionally waits for its completion.
        /// </summary>
        /// <param name="wait">
        ///   A value indicating whether to wait for the Command List execution to complete.
        ///   <see langword="true"/> to wait for completion; otherwise, <see langword="false"/>.
        /// </param>
        /// <remarks>
        ///   This method finalizes the current Command List, submits it for execution, and starts a new one
        ///   with the same state bound. If <paramref name="wait"/> is <see langword="true"/>,
        ///   the method will block until the Command List execution is finished.
        /// </remarks>
        internal void FlushInternal(bool wait)
        {
            // The new native Command List starts with nothing bound: keep the state of the old one, so recording goes on as without a flush
            var pipelineState = boundPipelineState;
            var descriptorSets = boundDescriptorSets;
            var boundBuffers = SaveBoundBuffers();
            var stencilReference = boundStencilReference;
            var blendFactor = boundBlendFactor;

            var commandList = Close();
            var syncPoint = GraphicsDevice.ExecuteCommandList(commandList);

            if (wait)
                syncPoint.Wait();

            Reset();

            SetRenderTargetsImpl(depthStencilBuffer, RenderTargets);
            if (pipelineState is not null)
            {
                SetPipelineState(pipelineState);
                if (descriptorSets is not null)
                    SetDescriptorSets(0, descriptorSets);
            }
            RestoreBoundBuffers(boundBuffers);
            if (stencilReference is not null)
                SetStencilReference(stencilReference.Value);
            if (blendFactor is not null)
                SetBlendFactor(blendFactor.Value);
        }

        /// <summary>
        ///   Direct3D 12 implementation that clears and restores the state of the Graphics Device.
        /// </summary>
        private partial void ClearStateImpl() { }

        /// <summary>
        ///   Unbinds the Depth-Stencil Buffer and all the Render Targets from the output-merger stage.
        /// </summary>
        private void ResetTargetsImpl() { }

        /// <summary>
        ///   Binds a Depth-Stencil Buffer and a set of Render Targets to the output-merger stage.
        /// </summary>
        /// <param name="depthStencilBuffer">The Depth-Stencil Buffer to bind.</param>
        /// <param name="renderTargetViews">The Render Targets to bind.</param>
        private partial void SetRenderTargetsImpl(Texture depthStencilBuffer, ReadOnlySpan<Texture> renderTargetViews)
        {
            TrackUpload(depthStencilBuffer);
            foreach (var renderTarget in renderTargetViews)
                TrackUpload(renderTarget);

            int renderTargetCount = renderTargetViews.Length;

            var renderTargetHandles = stackalloc CpuDescriptorHandle[renderTargetCount];

            for (int i = 0; i < renderTargetCount; ++i)
            {
                renderTargetHandles[i] = renderTargetViews[i].NativeRenderTargetView;
            }

            bool hasDepthStencilTargetToSet = depthStencilBuffer is not null;
            scoped ref var depthStencilView = ref hasDepthStencilTargetToSet
                ? ref depthStencilBuffer.NativeDepthStencilView
                : ref NullRef<CpuDescriptorHandle>();

            NativeCommandList.OMSetRenderTargets((uint) renderTargetCount, in renderTargetHandles[0],
                                                                    RTsSingleHandleToDescriptorRange: false,
                                                                    in depthStencilView);
        }

        /// <summary>
        ///   Sets the viewports to the rasterizer stage.
        /// </summary>
        private void SetViewportImpl()
        {
            if (!viewportDirty && !scissorsDirty)
                return;

            scoped ref var viewport = ref viewports.GetReference();

            if (viewportDirty)
            {
                // NOTE: We assume the same layout and size as DIRECT3D12_VIEWPORT struct
                Debug.Assert(sizeof(Viewport) == sizeof(D3D12Viewport));
                scoped ref var d3dViewport = ref As<Viewport, D3D12Viewport>(ref viewport);

                NativeCommandList.RSSetViewports(NumViewports: 1, in d3dViewport);

                var scissorRect = new SilkBox2I
                {
                    Min = { X = (int) viewport.X, Y = (int) viewport.Y },
                    Max = { X = (int) (viewport.X + viewport.Width), Y = (int) (viewport.Y + viewport.Height) }
                };
                NativeCommandList.RSSetScissorRects(NumRects: 1, in scissorRect);
                viewportDirty = false;
            }

            if (boundPipelineState?.HasScissorEnabled ?? false)
            {
                if (scissorsDirty)
                {
                    // Use manual scissor
                    scoped ref var scissor = ref scissors.GetReference();
                    var scissorRect = new SilkBox2I
                    {
                        Min = { X = scissor.X, Y = scissor.Y },
                        Max = { X = scissor.Right, Y = scissor.Bottom }
                    };
                    NativeCommandList.RSSetScissorRects(NumRects: 1, in scissorRect);
                }
            }
            else
            {
                // Use viewport
                // Always update, because either scissor or viewport was dirty and we use viewport size
                var scissorRect = new SilkBox2I
                {
                    Min = { X = (int) viewport.X, Y = (int) viewport.Y },
                    Max = { X = (int) (viewport.X + viewport.Width), Y = (int) (viewport.Y + viewport.Height) }
                };
                NativeCommandList.RSSetScissorRects(NumRects: 1, in scissorRect);
            }

            scissorsDirty = false;
        }

        /// <summary>
        ///   Direct3D 12 implementation that sets a scissor rectangle to the rasterizer stage.
        /// </summary>
        /// <param name="scissorRectangle">The scissor rectangle to set.</param>
        private unsafe partial void SetScissorRectangleImpl(ref readonly Rectangle scissorRectangle)
        {
            // Do nothing. Direct3D 12 already sets the scissor rectangle as part of PrepareDraw()
        }

        /// <summary>
        ///   Direct3D 12 implementation that sets one or more scissor rectangles to the rasterizer stage.
        /// </summary>
        /// <param name="scissorRectangles">The set of scissor rectangles to bind.</param>
        private unsafe partial void SetScissorRectanglesImpl(ReadOnlySpan<Rectangle> scissorRectangles)
        {
            // Do nothing. Direct3D 12 already sets the scissor rectangles as part of PrepareDraw()
        }

        /// <summary>
        ///   Prepares the Command List for a subsequent draw command.
        /// </summary>
        /// <remarks>
        ///    This method is called before each Draw() method to setup the correct Viewport.
        /// </remarks>
        private void PrepareDraw(bool isDispatch = false)
        {
            FlushResourceBarriers();
            SetViewportImpl();

            RecordDebugCounter(isDispatch ? DebugCounterKind.Dispatch : DebugCounterKind.Draw);
        }

        /// <summary>
        ///   Sets the reference value for Depth-Stencil tests.
        /// </summary>
        /// <param name="stencilReference">Reference value to perform against when doing a Depth-Stencil test.</param>
        /// <seealso cref="SetPipelineState(PipelineState)"/>
        public void SetStencilReference(int stencilReference)
        {
            boundStencilReference = stencilReference;
            NativeCommandList.OMSetStencilRef((uint) stencilReference);
        }

        /// <summary>
        ///   Sets the blend factors for blending each of the RGBA components.
        /// </summary>
        /// <param name="blendFactor">
        ///   <para>
        ///     A <see cref="Color4"/> representing the blend factors for each RGBA component.
        ///     The blend factors modulate values for the pixel Shader, Render Target, or both.
        ///   </para>
        ///   <para>
        ///     If you have configured the Blend-State object with <see cref="Blend.BlendFactor"/> or <see cref="Blend.InverseBlendFactor"/>,
        ///     the blending stage uses the blend factors specified by <paramref name="blendFactor"/>.
        ///     Otherwise, the blend factors will not be taken into account for the blend stage.
        ///   </para>
        /// </param>
        /// <seealso cref="SetPipelineState(PipelineState)"/>
        public void SetBlendFactor(Color4 blendFactor)
        {
            boundBlendFactor = blendFactor;
            scoped Span<float> blendFactorFloats = blendFactor.AsSpan<Color4, float>();

            NativeCommandList.OMSetBlendFactor(blendFactorFloats);
        }

        /// <summary>
        ///   Sets the configuration of the graphics pipeline which, among other things, control the shaders, input layout,
        ///   render states, and output settings.
        /// </summary>
        /// <param name="pipelineState">The Pipeline State object to set. Specify <see langword="null"/> to use the default one.</param>
        /// <seealso cref="PipelineState"/>
        public void SetPipelineState(PipelineState pipelineState)
        {
            if (boundPipelineState != pipelineState &&
                pipelineState is { CompiledState.Handle: not null })
            {
                // If scissor state changed, force a refresh
                scissorsDirty |= (boundPipelineState?.HasScissorEnabled ?? false) != pipelineState.HasScissorEnabled;

                NativeCommandList.SetPipelineState(pipelineState.CompiledState);

                if (pipelineState.IsCompute)
                    NativeCommandList.SetComputeRootSignature(pipelineState.RootSignature);
                else
                    NativeCommandList.SetGraphicsRootSignature(pipelineState.RootSignature);

                boundPipelineState = pipelineState;
                boundDescriptorSets = null;
                NativeCommandList.IASetPrimitiveTopology(pipelineState.PrimitiveTopology);
            }
        }

        /// <summary>
        ///   Sets a Vertex Buffer for the input assembler stage of the pipeline.
        /// </summary>
        /// <param name="index">
        ///   The input slot for binding the Vertex Buffer;
        ///   The maximum number of input slots available depends on platform and graphics profile, usually 16 or 32.
        /// </param>
        /// <param name="buffer">
        ///   The Vertex Buffer to set. It must have been created with <see cref="BufferFlags.VertexBuffer"/>.
        /// </param>
        /// <param name="offset">
        ///   The number of bytes between the first element of the Vertex Buffer and the first element that will be used.
        /// </param>
        /// <param name="stride">
        ///   The size (in bytes) of the elements that are to be used from the Vertex Buffer.
        /// </param>
        public void SetVertexBuffer(int index, Buffer buffer, int offset, int stride)
        {
            TrackUpload(buffer);
            TrackVertexBuffer(index, buffer, offset, stride);

            if (buffer is null)
            {
                scoped ref var nullVertexBufferView = ref NullRef<VertexBufferView>();

                // Unset the Vertex Buffer from the slot
                NativeCommandList.IASetVertexBuffers(StartSlot: (uint) index, NumViews: 1, in nullVertexBufferView);
                return;
            }

            var vertexBufferView = new VertexBufferView
            {
                BufferLocation = buffer.NativeResource.GetGPUVirtualAddress() + (ulong) offset,
                StrideInBytes = (uint) stride,
                SizeInBytes = (uint) (buffer.SizeInBytes - offset)
            };
            NativeCommandList.IASetVertexBuffers(StartSlot: (uint) index, NumViews: 1, in vertexBufferView);
        }

        /// <summary>
        ///   Sets the Index Buffer for the input assembler stage of the pipeline.
        /// </summary>
        /// <param name="buffer">
        ///   The Index Buffer to set. It must have been created with <see cref="BufferFlags.IndexBuffer"/>.
        /// </param>
        /// <param name="offset">Offset (in bytes) from the start of the Index Buffer to the first index to use.</param>
        /// <param name="is32bits">
        ///   A value indicating if the Index Buffer elements are 32-bit indices (<see langword="true"/>), or 16-bit (<see langword="false"/>).
        /// </param>
        public void SetIndexBuffer(Buffer buffer, int offset, bool is32Bits) // TODO: Use IndexElementSize?
        {
            TrackUpload(buffer);
            TrackIndexBuffer(buffer, offset, is32Bits);

            if (buffer is null)
            {
                scoped ref var nullIndexBufferView = ref NullRef<IndexBufferView>();

                NativeCommandList.IASetIndexBuffer(in nullIndexBufferView);
                return;
            }

            var indexBufferView = new IndexBufferView
            {
                BufferLocation = buffer.NativeResource.GetGPUVirtualAddress() + (ulong) offset,
                Format = is32Bits ? Format.FormatR32Uint : Format.FormatR16Uint,
                SizeInBytes = (uint) (buffer.SizeInBytes - offset)
            };
            NativeCommandList.IASetIndexBuffer(in indexBufferView);
        }

        /// <summary>
        ///   Inserts a barrier that transitions a Graphics Resource to a new layout, ensuring proper synchronization
        ///   between the GPU operations accessing it before and after.
        /// </summary>
        /// <param name="resource">
        ///   The Graphics Resource to transition. For a Texture View, only the mip-levels and array slices it covers move,
        ///   so a mip chain can read one mip-level while it writes the next. A View of a depth-stencil Texture moves the
        ///   whole Texture.
        /// </param>
        /// <param name="newLayout">The new layout of <paramref name="resource"/>.</param>
        /// <param name="subresource">
        ///   The sub-Resource to transition, numbered in the Texture as <see cref="Texture.GetSubResourceIndex"/> does (also
        ///   when <paramref name="resource"/> is a View of it), or <see cref="uint.MaxValue"/> for the whole
        ///   <paramref name="resource"/>.
        /// </param>
        public void ResourceBarrierTransition(GraphicsResource resource, BarrierLayout newLayout, uint subresource = uint.MaxValue)
        {
            TrackUpload(resource);
            if (currentCommandList.Builder is null)
                ThrowCommandListClosed();

            Debug.Assert(resource is not null, "Resource must not be null.");

            RecordDebugCounter(DebugCounterKind.Barrier);

            // Texture views share the native resource of their parent; barrier the parent instead, and only the
            // subresources the view covers: a mip chain reads one mip while it writes the next
            TextureSubresourceRange? viewRange = null;
            int mipLevelCount = 1;
            if (resource is Texture texture)
            {
                if (subresource == uint.MaxValue)
                    viewRange = texture.GetBarrierRange();
                resource = texture.RootTexture;
                mipLevelCount = texture.MipLevelCount;
            }

            // Seed CL-local tracker from shared on first touch; Clone to avoid aliasing its
            // perSubresource array.
            ref var tracker = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(cbLayouts, resource, out bool exists);
            bool recordTransitions = resource is Texture && !resource.IsHostVisibleHeap;
            if (!exists)
            {
                tracker = resource.CloneLayoutTracker();
                if (recordTransitions)
                    SubmittedLayoutReplay.RecordAssumed(OpenCommandList.RecordedTransitions, resource, tracker);
            }

            barrierTransitions.Clear();
            if (viewRange is { } range)
                tracker.Transition(range, mipLevelCount, newLayout, barrierTransitions);
            else
                tracker.Transition(subresource, newLayout, barrierTransitions);

            if (barrierTransitions.Count == 0)
                return;

            // A whole-resource barrier and subresource barriers of the same resource overlap: don't put them in the same
            // barrier call, record the pending ones first, so each barrier starts from the layout the previous one left
            bool whole = barrierTransitions[0].Subresource == uint.MaxValue;
            foreach (var pending in pendingBarriers)
            {
                if (pending.Resource == resource && (pending.Subresource == uint.MaxValue) != whole)
                {
                    FlushResourceBarriers();
                    break;
                }
            }

            foreach (var transition in barrierTransitions)
            {
                pendingBarriers.Add(new ResourceBarrierDescription(resource, transition.LayoutBefore, newLayout)
                {
                    Subresource = transition.Subresource
                });
                if (recordTransitions)
                    OpenCommandList.RecordedTransitions.Add(new RecordedTransition(resource, transition.Subresource, transition.LayoutBefore, newLayout));
            }
            resource.StoreLayoutTracker(tracker);
        }

        /// <summary>
        ///   Moves a Graphics Resource, or one subresource of it, to the layout of a copy, and keeps in
        ///   <paramref name="transitions"/> the layouts of the subresources of a Texture it moves, so
        ///   <see cref="RestoreAfterTransfer"/> can put them back. A staging Texture and a Buffer have no layout to put back.
        /// </summary>
        private void BeginTransfer(GraphicsResource resource, BarrierLayout transferLayout, List<SubresourceTransition> transitions, uint subresource = uint.MaxValue)
        {
            ResourceBarrierTransition(resource, transferLayout, subresource);

            transitions.Clear();
            if (resource is Texture { CpuAccess: not CpuAccess.Read })
                transitions.AddRange(barrierTransitions);
        }

        /// <summary>
        ///   After a copy, moves each subresource <see cref="BeginTransfer"/> moved back to the layout it had. One that
        ///   had no defined layout keeps the transfer one, so a copy destination keeps what was written. The destination
        ///   goes back first: when the source is the same Texture, it ends in the layout it had before the copy.
        /// </summary>
        private void RestoreAfterTransfer(GraphicsResource resource, List<SubresourceTransition> transitions)
        {
            if (resource is not Texture texture)
                return;

            foreach (var transition in transitions)
            {
                if (transition.LayoutBefore != BarrierLayout.Undefined)
                    ResourceBarrierTransition(texture.RootTexture, transition.LayoutBefore, transition.Subresource);
            }
        }

        /// <summary>
        ///   Flushes all pending Graphics Resource barriers using D3D12 Enhanced Barriers.
        /// </summary>
        private unsafe void FlushResourceBarriers()
        {
            int count = pendingBarriers.Count;
            if (count == 0)
                return;

            // Dedup on (resource, subresource) in O(n) with insertion order preserved.
            // A→B followed by B→C collapses to A→C; A→B→A collapses to A→A (dropped below).
            if (count > 1)
            {
                barrierCoalesceMap.Clear();
                int write = 0;
                for (int read = 0; read < count; read++)
                {
                    var desc = pendingBarriers[read];
                    var key = (desc.Resource, desc.Subresource);
                    if (barrierCoalesceMap.TryGetValue(key, out int existing))
                    {
                        var merged = pendingBarriers[existing];
                        merged.LayoutAfter = desc.LayoutAfter;
                        pendingBarriers[existing] = merged;
                    }
                    else
                    {
                        barrierCoalesceMap[key] = write;
                        pendingBarriers[write++] = desc;
                    }
                }

                // Drop no-ops in-place.
                int finalCount = 0;
                for (int i = 0; i < write; i++)
                {
                    var desc = pendingBarriers[i];
                    if (desc.LayoutBefore != desc.LayoutAfter)
                        pendingBarriers[finalCount++] = desc;
                }

                count = finalCount;
                if (count < pendingBarriers.Count)
                    pendingBarriers.RemoveRange(count, pendingBarriers.Count - count);
            }

            if (count == 0)
                return;

            // Split texture and buffer barriers — D3D12 Enhanced requires separate BarrierGroups.
            scoped Span<D3D12TextureBarrier> textureBarriers = stackalloc D3D12TextureBarrier[count];
            scoped Span<D3D12BufferBarrier> bufferBarriers = stackalloc D3D12BufferBarrier[count];
            int textureCount = 0;
            int bufferCount = 0;

            for (int i = 0; i < count; i++)
            {
                var desc = pendingBarriers[i];

                // A resource disposed since its transition was requested can no longer be used by this command list
                if (desc.Resource.NativeResource.Handle is null)
                    continue;

                if (desc.Resource is Texture)
                {
                    textureBarriers[textureCount++] = TextureBarrier(desc.Resource, desc.Subresource, desc.LayoutBefore, desc.LayoutAfter);
                }
                else
                {
                    var syncBefore = BarrierMapping.ToEnhancedSync(desc.LayoutBefore);
                    var syncAfter = BarrierMapping.ToEnhancedSync(desc.LayoutAfter);
                    var accessBefore = BarrierMapping.ToEnhancedAccess(desc.LayoutBefore);
                    var accessAfter = BarrierMapping.ToEnhancedAccess(desc.LayoutAfter);

                    bufferBarriers[bufferCount++] = new D3D12BufferBarrier
                    {
                        SyncBefore = syncBefore,
                        SyncAfter = syncAfter,
                        AccessBefore = accessBefore,
                        AccessAfter = accessAfter,
                        PResource = desc.Resource.NativeResource,
                        Offset = 0,
                        Size = ulong.MaxValue, // Entire buffer
                    };
                }
            }

            pendingBarriers.Clear();

            // Submit barrier groups — both fixed blocks must be active during the Barrier call
            fixed (D3D12TextureBarrier* pTextureBarriers = textureBarriers)
            fixed (D3D12BufferBarrier* pBufferBarriers = bufferBarriers)
            {
                var groups = stackalloc D3D12BarrierGroup[2];
                int groupCount = 0;

                if (textureCount > 0)
                {
                    groups[groupCount++] = new D3D12BarrierGroup
                    {
                        Type = D3D12BarrierType.Texture,
                        NumBarriers = (uint)textureCount,
                        PBarriers = pTextureBarriers,
                    };
                }

                if (bufferCount > 0)
                {
                    groups[groupCount++] = new D3D12BarrierGroup
                    {
                        Type = D3D12BarrierType.Buffer,
                        NumBarriers = (uint)bufferCount,
                        PBarriers = pBufferBarriers,
                    };
                }

                if (groupCount > 0)
                {
                    NativeCommandList.Barrier((uint)groupCount, (BarrierGroup*)groups);
                }
            }
        }

        /// <summary>
        ///   Records that the Command List uses a Graphics Resource, so that its submission takes the pending upload of the resource over.
        /// </summary>
        /// <remarks>
        ///   Does nothing on a closed list: the command that called it throws.
        /// </remarks>
        private void TrackUpload(GraphicsResource resource)
        {
            if (currentCommandList.UploadUses is { } uses)
                GraphicsResource.TrackUpload(uses, resource);
        }

        /// <summary>
        ///   Gets the barrier that moves a subresource of a Texture (not a View), or the whole Texture with
        ///   <see cref="uint.MaxValue"/>, between two layouts.
        /// </summary>
        internal static D3D12TextureBarrier TextureBarrier(GraphicsResource texture, uint subresource, BarrierLayout layoutBefore, BarrierLayout layoutAfter) => new()
        {
            SyncBefore = BarrierMapping.ToEnhancedSync(layoutBefore),
            SyncAfter = BarrierMapping.ToEnhancedSync(layoutAfter),
            AccessBefore = BarrierMapping.ToEnhancedAccess(layoutBefore),
            AccessAfter = BarrierMapping.ToEnhancedAccess(layoutAfter),
            LayoutBefore = BarrierMapping.ToEnhancedLayout(layoutBefore),
            LayoutAfter = BarrierMapping.ToEnhancedLayout(layoutAfter),
            PResource = texture.NativeResource,
            Subresources = subresource == uint.MaxValue
                ? D3D12SubresourceRange.All
                : D3D12SubresourceRange.Single(subresource),
            Flags = 0,
        };

        /// <summary>
        ///   Makes the unordered access writes to a Graphics Resource visible to the next unordered accesses to it, such as
        ///   a dispatch that writes a buffer, then a dispatch that reads or writes it.
        /// </summary>
        /// <param name="resource">The Graphics Resource written as unordered access.</param>
        /// <remarks>
        ///   A transition to <see cref="BarrierLayout.UnorderedAccess"/> can't do this: it is dropped when the resource
        ///   already has that layout. The resource must already be in <see cref="BarrierLayout.UnorderedAccess"/>: this
        ///   doesn't transition it.
        /// </remarks>
        public void UnorderedAccessBarrier(GraphicsResource resource)
        {
            ArgumentNullException.ThrowIfNull(resource);

            FlushResourceBarriers();
            UnorderedAccessSync(resource, D3D12BarrierSync.AllShading, D3D12BarrierSync.AllShading);
        }

        /// <summary>
        ///   Makes all unordered access writes visible to the next unordered accesses, such as a pass that writes several
        ///   buffers, then a pass that reads them.
        /// </summary>
        /// <remarks>
        ///   The resources stay in <see cref="BarrierLayout.UnorderedAccess"/>: transition them first if they aren't.
        /// </remarks>
        public unsafe void UnorderedAccessBarrier()
        {
            FlushResourceBarriers();
            EnhancedBarriers.GlobalBarrier(NativeCommandList.Handle, D3D12BarrierSync.AllShading, D3D12BarrierSync.AllShading,
                                           D3D12BarrierAccess.UnorderedAccess, D3D12BarrierAccess.UnorderedAccess);
        }

        /// <summary>
        ///   Orders the unordered accesses to a Graphics Resource of a synchronization scope before those of another one.
        ///   The resource must be in <see cref="BarrierLayout.UnorderedAccess"/> (for a Texture View, the sub-Resources it covers).
        /// </summary>
        private unsafe void UnorderedAccessSync(GraphicsResource resource, D3D12BarrierSync syncBefore, D3D12BarrierSync syncAfter)
        {
            // Texture views share the native resource of their parent, and cover only some of its subresources
            D3D12SubresourceRange? subresources = null;
            if (resource is Texture texture)
            {
                if (texture.GetBarrierRange() is { } range)
                    subresources = D3D12SubresourceRange.FromRange(range);
                resource = texture.RootTexture;
            }

            const D3D12BarrierAccess Access = D3D12BarrierAccess.UnorderedAccess;
            if (resource is Texture)
            {
                var layout = BarrierMapping.ToEnhancedLayout(BarrierLayout.UnorderedAccess);
                EnhancedBarriers.TextureBarrier(NativeCommandList.Handle, resource.NativeResource, syncBefore, syncAfter, Access, Access, layout, layout, subresources);
            }
            else
            {
                EnhancedBarriers.BufferBarrier(NativeCommandList.Handle, resource.NativeResource, syncBefore, syncAfter, Access, Access);
            }
        }

        /// <summary>
        ///   Binds an array of Descriptor Sets at the specified index in the current pipeline's Root Signature,
        ///   making shader resources available for rendering operations.
        /// </summary>
        /// <param name="index">
        ///   The index of the first set that <paramref name="descriptorSets"/> binds. Only <c>0</c> is supported for now.
        /// </param>
        /// <param name="descriptorSets">
        ///   An array of Descriptor Sets containing resource bindings (such as Textures, Samplers, and Constant Buffers)
        ///   to be used by the currently active Pipeline State.
        /// </param>
        public void SetDescriptorSets(int index, DescriptorSet[] descriptorSets)
        {
            if (index != 0)
                throw new NotImplementedException("Only the Descriptor Set index 0 is supported for now.");

            boundDescriptorSets = descriptorSets;

            // A recreated resource changes the Descriptors of the Descriptor Sets written from it: copy them again
            var recreateCount = GraphicsDevice.DescriptorRecreateCount;
            if (descriptorRecreateCount != recreateCount)
            {
                descriptorRecreateCount = recreateCount;
                srvMapping.Clear();
            }

        RestartWithNewHeap:
            var descriptorTableIndex = 0;

            for (int i = 0; i < descriptorSets.Length; ++i)
            {
                // Find what is already mapped
                scoped ref var descriptorSet = ref descriptorSets[i];

                var srvBindCount = boundPipelineState.SrvBindCountPerLayout[i];
                var samplerBindCount = boundPipelineState.SamplerBindCountPerLayout[i];

                // Descriptors for SRVs, UAVs, and CBVs
                if (srvBindCount > 0 && descriptorSet.SrvStart.Ptr != 0)
                {
                    // Check if we need to copy them to Shader-visible Descriptor heap
                    if (!srvMapping.TryGetValue((descriptorSet.SrvStart.Ptr, descriptorSet.PoolResetCount), out GpuDescriptorHandle gpuSrvStart))
                    {
                        var srvCount = descriptorSet.Description.SrvCount;

                        // Make sure heap is big enough
                        if (srvHeapOffset + srvCount > GraphicsDevice.SrvHeapSize)
                        {
                            ResetSrvHeap(createNewHeap: true);

                            NativeCommandList.SetDescriptorHeaps(NumDescriptorHeaps: 2, in descriptorHeaps[0]);
                            goto RestartWithNewHeap;
                        }

                        descriptorSet.RefreshStaleDescriptors();
                        descriptorSet.TrackUploads(currentCommandList.UploadUses);

                        // Copy
                        var destHandle = new CpuDescriptorHandle(srvHeap.CPUDescriptorHandleForHeapStart.Ptr +
                                                                 (nuint) (srvHeapOffset * GraphicsDevice.SrvHandleIncrementSize));

                        NativeDevice.CopyDescriptorsSimple((uint) srvCount, destHandle, descriptorSet.SrvStart, DescriptorHeapType.CbvSrvUav);

                        // Store mapping
                        gpuSrvStart = new GpuDescriptorHandle(srvHeap.GPUDescriptorHandleForHeapStart.Ptr +
                                                              (nuint) (srvHeapOffset * GraphicsDevice.SrvHandleIncrementSize));

                        srvMapping.Add((descriptorSet.SrvStart.Ptr, descriptorSet.PoolResetCount), gpuSrvStart);

                        // Bump
                        srvHeapOffset += srvCount;
                    }

                    // Bind resource tables
                    // NOTE: Done once per stage, until we solve how to choose shader registers effect-wide at compile time (TODO)
                    if (IsComputePipelineStateBound)
                    {
                        for (int j = 0; j < srvBindCount; ++j)
                            NativeCommandList.SetComputeRootDescriptorTable((uint) descriptorTableIndex++, gpuSrvStart);
                    }
                    else
                    {
                        for (int j = 0; j < srvBindCount; ++j)
                            NativeCommandList.SetGraphicsRootDescriptorTable((uint) descriptorTableIndex++, gpuSrvStart);
                    }
                }

                // Descriptors for Samplers
                if (samplerBindCount > 0 && descriptorSet.SamplerStart.Ptr != 0)
                {
                    // Check if we need to copy them to Shader-visible Descriptor heap
                    if (!samplerMapping.TryGetValue((descriptorSet.SamplerStart.Ptr, descriptorSet.PoolResetCount), out var gpuSamplerStart))
                    {
                        var samplerCount = descriptorSet.Description.SamplerCount;

                        // Make sure heap is big enough
                        if (samplerHeapOffset + samplerCount > GraphicsDevice.SamplerHeapSize)
                        {
                            ResetSamplerHeap(createNewHeap: true);

                            NativeCommandList.SetDescriptorHeaps(NumDescriptorHeaps: 2, in descriptorHeaps[0]);
                            goto RestartWithNewHeap;
                        }

                        // Copy
                        var destHandle = new CpuDescriptorHandle(samplerHeap.CPUDescriptorHandleForHeapStart.Ptr +
                                                                 (nuint) (samplerHeapOffset * GraphicsDevice.SamplerHandleIncrementSize));

                        NativeDevice.CopyDescriptorsSimple((uint) samplerCount, destHandle, descriptorSet.SamplerStart, DescriptorHeapType.Sampler);

                        // Store mapping
                        gpuSamplerStart = new GpuDescriptorHandle(samplerHeap.GPUDescriptorHandleForHeapStart.Ptr +
                                                                  (nuint) (samplerHeapOffset * GraphicsDevice.SamplerHandleIncrementSize));

                        samplerMapping.Add((descriptorSet.SamplerStart.Ptr, descriptorSet.PoolResetCount), gpuSamplerStart);

                        // Bump
                        samplerHeapOffset += samplerCount;
                    }

                    // Bind resource tables
                    // NOTE: Done once per stage, until we solve how to choose shader registers effect-wide at compile time (TODO)
                    if (IsComputePipelineStateBound)
                    {
                        for (int j = 0; j < samplerBindCount; ++j)
                            NativeCommandList.SetComputeRootDescriptorTable((uint) descriptorTableIndex++, gpuSamplerStart);
                    }
                    else
                    {
                        for (int j = 0; j < samplerBindCount; ++j)
                            NativeCommandList.SetGraphicsRootDescriptorTable((uint) descriptorTableIndex++, gpuSamplerStart);
                    }
                }
            }
        }

        /// <summary>
        ///   Binds the Descriptor Sets again if one of them was written from the specified Graphics Resource,
        ///   so the next draws read its new native resource.
        /// </summary>
        private void RebindDescriptorSets(GraphicsResource resource)
        {
            if (boundDescriptorSets is null)
                return;

            foreach (var descriptorSet in boundDescriptorSets)
            {
                if (descriptorSet.UsesResource(resource))
                {
                    SetDescriptorSets(0, boundDescriptorSets);
                    return;
                }
            }
        }

        /// <summary>
        ///   Resets the current Descriptor heap for Shader Resource Views (SRV), optionally creating a new heap.
        /// </summary>
        /// <param name="createNewHeap">
        ///   A value indicating whether to create a new SRV heap.
        ///   If <see langword="true"/>, a new heap is retrieved from the pool; otherwise, the current heap is recycled.
        /// </param>
        /// <remarks>
        ///   This method manages the lifecycle of the SRV heap by either recycling the existing heap or
        ///   creating a new one from the pool.
        ///   The current heap is cleared and its resources are prepared for reuse if applicable.
        ///   The method also updates the Descriptor heap array to reference the new active SRV heap.
        /// </remarks>
        private void ResetSrvHeap(bool createNewHeap)
        {
            // If there is currently a heap, recycle it
            if (srvHeap.Heap.IsNotNull())
            {
                OpenCommandList.SrvHeaps.Add(srvHeap);
                srvHeap.Heap = default;
            }

            // If we need to create a new heap, get one from the pool
            if (createNewHeap)
            {
                srvHeap = GraphicsDevice.SrvHeaps.GetObject(GraphicsDevice.GraphicsQueue.Fence.GetCompletedValue());
                srvHeapOffset = 0;
                srvMapping.Clear();
            }

            // Update the Descriptor heap array to reference the new active SRV heap
            descriptorHeaps[0] = srvHeap.Heap;
        }

        /// <summary>
        ///   Resets the current Descriptor heap for Samplers, optionally creating a new heap.
        /// </summary>
        /// <param name="createNewHeap">
        ///   A value indicating whether to create a new Samplers heap.
        ///   If <see langword="true"/>, a new heap is retrieved from the pool; otherwise, the current heap is recycled.
        /// </param>
        /// <remarks>
        ///   This method manages the lifecycle of the Samplers heap by either recycling the existing heap or
        ///   creating a new one from the pool.
        ///   The current heap is cleared and its resources are prepared for reuse if applicable.
        ///   The method also updates the Descriptor heap array to reference the new active Samplers heap.
        /// </remarks>
        private void ResetSamplerHeap(bool createNewHeap)
        {
            // If there is currently a heap, recycle it
            if (samplerHeap.Heap.IsNotNull())
            {
                OpenCommandList.SamplerHeaps.Add(samplerHeap);
                samplerHeap.Heap = default;
            }

            // If we need to create a new heap, get one from the pool
            if (createNewHeap)
            {
                samplerHeap = GraphicsDevice.SamplerHeaps.GetObject(GraphicsDevice.GraphicsQueue.Fence.GetCompletedValue());
                samplerHeapOffset = 0;
                samplerMapping.Clear();
            }

            // Update the Descriptor heap array to reference the new active Samplers heap
            descriptorHeaps[1] = samplerHeap.Heap;
        }

        /// <summary>
        ///   Dispatches a Compute Shader workload with the specified number of thread groups in each dimension.
        /// </summary>
        /// <param name="threadCountX">Number of thread groups in the X dimension.</param>
        /// <param name="threadCountY">Number of thread groups in the Y dimension.</param>
        /// <param name="threadCountZ">Number of thread groups in the Z dimension.</param>
        public void Dispatch(int threadCountX, int threadCountY, int threadCountZ)
        {
            PrepareDraw(isDispatch: true); // TODO: PrepareDraw for Compute dispatch?

            NativeCommandList.Dispatch((uint) threadCountX, (uint) threadCountY, (uint) threadCountZ);
        }

        /// <summary>
        ///   Dispatches a Compute Shader workload using an Indirect Buffer, allowing the thread group count to be determined at runtime.
        /// </summary>
        /// <param name="indirectBuffer">
        ///   A Buffer containing the dispatch parameters, structured as <c>(threadCountX, threadCountY, threadCountZ)</c>.
        /// </param>
        /// <param name="offsetInBytes">
        ///   The byte offset within the <paramref name="indirectBuffer"/> where the dispatch parameters are located.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="indirectBuffer"/> is <see langword="null"/>.</exception>
        public void Dispatch(Buffer indirectBuffer, int offsetInBytes)
        {
            TrackUpload(indirectBuffer);
            ArgumentNullException.ThrowIfNull(indirectBuffer);

            PrepareDraw(isDispatch: true);

            ExecuteIndirect(GraphicsDevice.DispatchCommandSignature, indirectBuffer, offsetInBytes);
        }

        /// <summary>
        ///   Records one indirect call that reads its arguments from <paramref name="argumentsBuffer"/>.
        /// </summary>
        /// <remarks>
        ///   The caller transitions <paramref name="argumentsBuffer"/> to <see cref="BarrierLayout.IndirectArgument"/>
        ///   after a GPU write; the Command List does not do it.
        /// </remarks>
        private unsafe void ExecuteIndirect(ID3D12CommandSignature* commandSignature, Buffer argumentsBuffer, int offsetInBytes)
        {
            // One command, no count buffer
            NativeCommandList.ExecuteIndirect(commandSignature, 1, (ID3D12Resource*) argumentsBuffer.NativeResource, (ulong) offsetInBytes, (ID3D12Resource*) null, 0);
        }

        /// <summary>
        ///   Issues a non-indexed draw call, rendering a sequence of vertices directly from the bound Vertex Buffer.
        /// </summary>
        /// <param name="vertexCount">The number of vertices to draw.</param>
        /// <param name="startVertexLocation">
        ///   Index of the first vertex in the Vertex Buffer to begin rendering from;
        ///   it could also be used as the first vertex id generated for a shader parameter marked with the <c>SV_TargetId</c> system-value semantic.
        /// </param>
        public void Draw(int vertexCount, int startVertexLocation = 0)
        {
            PrepareDraw();

            NativeCommandList.DrawInstanced((uint) vertexCount, InstanceCount: 1,
                                                               (uint) startVertexLocation, StartInstanceLocation: 0);

            CountDraw(vertexCount);
        }

        /// <summary>
        ///   Issues a draw call for geometry of unknown size, typically used with Vertex or Index Buffers populated via Stream Output.
        ///   The vertex count is inferred from the data written by the GPU.
        /// </summary>
        public void DrawAuto()
        {
            PrepareDraw();

            throw new NotImplementedException(); // TODO: Implement DrawAuto
        }

        /// <summary>
        ///   Issues an indexed non-instanced draw call using the currently bound Index Buffer.
        /// </summary>
        /// <param name="indexCount">Number of indices to draw.</param>
        /// <param name="startIndexLocation">The location of the first index read by the GPU from the Index Buffer.</param>
        /// <param name="baseVertexLocation">A value added to each index before reading a vertex from the Vertex Buffer.</param>
        public void DrawIndexed(int indexCount, int startIndexLocation = 0, int baseVertexLocation = 0)
        {
            PrepareDraw();

            NativeCommandList.DrawIndexedInstanced((uint) indexCount, InstanceCount: 1,
                                                                      (uint) startIndexLocation, baseVertexLocation,
                                                                      StartInstanceLocation: 0);
            CountDraw(indexCount);
        }

        /// <summary>
        ///   Issues an indexed instanced draw call, rendering multiple instances of indexed geometry.
        /// </summary>
        /// <param name="indexCountPerInstance">Number of indices read from the Index Buffer for each instance.</param>
        /// <param name="instanceCount">Number of instances to draw.</param>
        /// <param name="startIndexLocation">The location of the first index read by the GPU from the Index Buffer.</param>
        /// <param name="baseVertexLocation">A value added to each index before reading a vertex from the Vertex Buffer.</param>
        /// <param name="startInstanceLocation">A value added to each index before reading per-instance data from a Vertex Buffer.</param>
        public void DrawIndexedInstanced(int indexCountPerInstance, int instanceCount, int startIndexLocation = 0, int baseVertexLocation = 0, int startInstanceLocation = 0)
        {
            PrepareDraw();

            NativeCommandList.DrawIndexedInstanced((uint) indexCountPerInstance,
                                                                      (uint) instanceCount,
                                                                      (uint) startIndexLocation, baseVertexLocation,
                                                                      (uint) startInstanceLocation);
            CountDraw(indexCountPerInstance * instanceCount);
        }

        /// <summary>
        ///   Issues an indexed instanced draw call using an Indirect Arguments Buffer, allowing parameters to be determined at runtime.
        /// </summary>
        /// <param name="argumentsBuffer">A Buffer containing the draw parameters (index count, instance count, etc.).</param>
        /// <param name="alignedByteOffsetForArgs">
        ///   Byte offset within the <paramref name="argumentsBuffer"/> where the draw arguments are located.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="argumentsBuffer"/> is <see langword="null"/>.</exception>
        public void DrawIndexedInstanced(Buffer argumentsBuffer, int alignedByteOffsetForArgs = 0)
        {
            TrackUpload(argumentsBuffer);
            ArgumentNullException.ThrowIfNull(argumentsBuffer);

            PrepareDraw();

            ExecuteIndirect(GraphicsDevice.DrawIndexedCommandSignature, argumentsBuffer, alignedByteOffsetForArgs);

            CountDraw();
        }

        /// <summary>
        ///   Issues a non-indexed instanced draw call, rendering multiple instances of geometry using a Vertex Buffer.
        /// </summary>
        /// <param name="vertexCountPerInstance">The number of vertices to draw per instance.</param>
        /// <param name="instanceCount">The number of instances to draw.</param>
        /// <param name="startVertexLocation">The index of the first vertex in the Vertex Buffer.</param>
        /// <param name="startInstanceLocation">A value added to each index before reading per-instance data from a Vertex Buffer.</param>
        public void DrawInstanced(int vertexCountPerInstance, int instanceCount, int startVertexLocation = 0, int startInstanceLocation = 0)
        {
            PrepareDraw();

            NativeCommandList.DrawInstanced((uint) vertexCountPerInstance, (uint) instanceCount,
                                                               (uint) startVertexLocation, (uint) startInstanceLocation);
            CountDraw(vertexCountPerInstance * instanceCount);
        }

        /// <summary>
        ///   Issues a non-indexed instanced draw call using an Indirect Arguments Buffer, allowing parameters to be determined at runtime.
        /// </summary>
        /// <param name="argumentsBuffer">A Buffer containing the draw parameters (vertex count, instance count, etc.).</param>
        /// <param name="alignedByteOffsetForArgs">
        ///   Byte offset within the <paramref name="argumentsBuffer"/> where the draw arguments are located.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="argumentsBuffer"/> is <see langword="null"/>.</exception>
        public void DrawInstanced(Buffer argumentsBuffer, int alignedByteOffsetForArgs = 0)
        {
            TrackUpload(argumentsBuffer);
            ArgumentNullException.ThrowIfNull(argumentsBuffer);

            PrepareDraw();

            ExecuteIndirect(GraphicsDevice.DrawCommandSignature, argumentsBuffer, alignedByteOffsetForArgs);

            CountDraw();
        }

        /// <summary>
        ///   Submits a GPU timestamp Query.
        /// </summary>
        /// <param name="queryPool">The <see cref="QueryPool"/> owning the Query.</param>
        /// <param name="index">The index of the Query to write.</param>
        public void WriteTimestamp(QueryPool queryPool, int index)
        {
            NativeCommandList.EndQuery(queryPool.NativeQueryHeap, Silk.NET.Direct3D12.QueryType.Timestamp, (uint) index);

            queryPool.WrittenSinceReadback = true;
        }

        /// <summary>
        ///   Marks the beginning of a profile section.
        /// </summary>
        /// <param name="profileColor">A color that a profiling tool can use to display the event.</param>
        /// <param name="name">A descriptive name for the profile section.</param>
        /// <remarks>
        ///   <para>
        ///     Each call to <see cref="BeginProfile"/> must be matched with a corresponding call to <see cref="EndProfile"/>,
        ///     which defines a region of code that can be identified with a name and possibly a color in a compatible
        ///     profiling tool.
        ///   </para>
        ///   <para>
        ///     A pair of calls to <see cref="BeginProfile"/> and <see cref="EndProfile"/> can be nested inside a call
        ///     to <see cref="BeginProfile"/> and <see cref="EndProfile"/> in an upper level in the call stack.
        ///     This allows to form a hierarchy of profile sections.
        ///   </para>
        /// </remarks>
        public void BeginProfile(Color4 profileColor, string name)
        {
            // Scope tracking lives on GraphicsDevice (single-rendering-thread mutation).
            // Tier 1 (stack) is always on — used to annotate validation log messages.
            // Tier 2 (tree) is added when IsDebugMode is set.
            GraphicsDevice.PushDebugScope(name);

            if (!GraphicsDevice.IsProfilingSupported)
                return;

            if (WinPixNative.IsAvailable)
            {
                WinPixNative.PIXBeginEventOnCommandList(NativeCommandList, profileColor, name);
            }
            else
            {
                // Fallback: use D3D12 built-in event markers (visible in RenderDoc, NSight, etc.)
                // Metadata 1 = PIX_EVENT_ANSI_VERSION, matching the ANSI payload — tools (and the
                // debug layer's event accounting) can't decode the marker otherwise.
                var maxBytes = System.Text.Encoding.ASCII.GetMaxByteCount(name.Length) + 1;
                var nameBytes = stackalloc byte[maxBytes];
                int written = System.Text.Encoding.ASCII.GetBytes(name, new Span<byte>(nameBytes, maxBytes));
                nameBytes[written] = 0;
                NativeCommandList.BeginEvent(Metadata: 1, nameBytes, (uint)(written + 1));
            }
        }

        /// <summary>
        ///   Marks the end of a profile section previously started by a call to <see cref="BeginProfile"/>.
        /// </summary>
        /// <inheritdoc cref="BeginProfile(Color4, string)" path="/remarks"/>
        public void EndProfile()
        {
            GraphicsDevice.PopDebugScope();

            if (!GraphicsDevice.IsProfilingSupported)
                return;

            if (WinPixNative.IsAvailable)
                WinPixNative.PIXEndEventOnCommandList(NativeCommandList);
            else
                NativeCommandList.EndEvent();
        }

        /// <summary>
        ///   Clears the specified Depth-Stencil Buffer.
        /// </summary>
        /// <param name="depthStencilBuffer">The Depth-Stencil Buffer to clear.</param>
        /// <param name="options">
        ///   A combination of <see cref="DepthStencilClearOptions"/> flags identifying what parts of the Depth-Stencil Buffer to clear.
        /// </param>
        /// <param name="depth">The depth value to use for clearing the Depth Buffer.</param>
        /// <param name="stencil">The stencil value to use for clearing the Stencil Buffer.</param>
        /// <exception cref="ArgumentNullException"><paramref name="depthStencilBuffer"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">Cannot clear a Stencil Buffer without a Stencil Buffer format.</exception>
        public void Clear(Texture depthStencilBuffer, DepthStencilClearOptions options, float depth = 1, byte stencil = 0)
        {
            ArgumentNullException.ThrowIfNull(depthStencilBuffer);

            ResourceBarrierTransition(depthStencilBuffer, BarrierLayout.DepthStencilWrite);
            FlushResourceBarriers();

            // Check that the Depth-Stencil Buffer has a Stencil if Clear Stencil is requested
            if (options.HasFlag(DepthStencilClearOptions.Stencil))
            {
                if (!depthStencilBuffer.HasStencil)
                    throw new InvalidOperationException(string.Format(FrameworkResources.NoStencilBufferForDepthFormat, depthStencilBuffer.ViewFormat));
            }

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();

            NativeCommandList.ClearDepthStencilView(depthStencilBuffer.NativeDepthStencilView,
                                                                       (ClearFlags) options, depth, stencil,
                                                                       NumRects: 0, in nullRect);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears the specified Render Target.
        /// </summary>
        /// <param name="renderTarget">The Render Target to clear.</param>
        /// <param name="color">The color to use to clear the Render Target.</param>
        /// <exception cref="ArgumentNullException"><paramref name="renderTarget"/> is <see langword="null"/>.</exception>
        public void Clear(Texture renderTarget, Color4 color)
        {
            ArgumentNullException.ThrowIfNull(renderTarget);

            ResourceBarrierTransition(renderTarget, BarrierLayout.RenderTarget);
            FlushResourceBarriers();

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearColorFloats = ref color.AsSpan<Color4, float>()[0];

            NativeCommandList.ClearRenderTargetView(renderTarget.NativeRenderTargetView, ref clearColorFloats,
                                                                        NumRects: 0, in nullRect);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears a Read-Write Buffer.
        /// </summary>
        /// <param name="buffer">The Buffer to clear. It must have been created with read-write / unordered access flags.</param>
        /// <param name="value">The value to use to clear the Buffer.</param>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="buffer"/> must support Unordered Access.</exception>
        public void ClearReadWrite(Buffer buffer, Vector4 value)
        {
            TrackUpload(buffer);
            ArgumentNullException.ThrowIfNull(buffer);

            if (buffer.NativeUnorderedAccessView.Ptr == 0)
                throw new ArgumentException("Expecting a Buffer supporting UAV", nameof(buffer));

            ResourceBarrierTransition(buffer, BarrierLayout.UnorderedAccess);
            FlushResourceBarriers();
            UnorderedAccessSync(buffer, D3D12BarrierSync.AllShading, D3D12BarrierSync.ClearUnorderedAccessView);

            var cpuHandle = buffer.NativeUnorderedAccessView;
            var gpuHandle = GetGpuDescriptorHandle(cpuHandle);

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearValue = ref value.AsSpan<Vector4, float>()[0];

            NativeCommandList.ClearUnorderedAccessViewFloat(gpuHandle, cpuHandle, buffer.NativeResource,
                                                                               ref clearValue, NumRects: 0, in nullRect);
            UnorderedAccessSync(buffer, D3D12BarrierSync.ClearUnorderedAccessView, D3D12BarrierSync.AllShading);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears a Read-Write Buffer.
        /// </summary>
        /// <param name="buffer">The Buffer to clear. It must have been created with read-write / unordered access flags.</param>
        /// <param name="value">The value to use to clear the Buffer.</param>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="buffer"/> must support Unordered Access.</exception>
        public void ClearReadWrite(Buffer buffer, Int4 value)
        {
            TrackUpload(buffer);
            ArgumentNullException.ThrowIfNull(buffer);

            if (buffer.NativeUnorderedAccessView.Ptr == 0)
                throw new ArgumentException("Expecting a Buffer supporting UAV", nameof(buffer));

            ResourceBarrierTransition(buffer, BarrierLayout.UnorderedAccess);
            FlushResourceBarriers();
            UnorderedAccessSync(buffer, D3D12BarrierSync.AllShading, D3D12BarrierSync.ClearUnorderedAccessView);

            var cpuHandle = buffer.NativeUnorderedAccessView;
            var gpuHandle = GetGpuDescriptorHandle(cpuHandle);

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearValue = ref value.AsSpan<Int4, uint>()[0];

            NativeCommandList.ClearUnorderedAccessViewUint(gpuHandle, cpuHandle, buffer.NativeResource,
                                                                              ref clearValue, NumRects: 0, in nullRect);
            UnorderedAccessSync(buffer, D3D12BarrierSync.ClearUnorderedAccessView, D3D12BarrierSync.AllShading);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears a Read-Write Buffer.
        /// </summary>
        /// <param name="buffer">The Buffer to clear. It must have been created with read-write / unordered access flags.</param>
        /// <param name="value">The value to use to clear the Buffer.</param>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="buffer"/> must support Unordered Access.</exception>
        public void ClearReadWrite(Buffer buffer, UInt4 value)
        {
            TrackUpload(buffer);
            ArgumentNullException.ThrowIfNull(buffer);

            if (buffer.NativeUnorderedAccessView.Ptr == 0)
                throw new ArgumentException("Expecting a Buffer supporting UAV", nameof(buffer));

            ResourceBarrierTransition(buffer, BarrierLayout.UnorderedAccess);
            FlushResourceBarriers();
            UnorderedAccessSync(buffer, D3D12BarrierSync.AllShading, D3D12BarrierSync.ClearUnorderedAccessView);

            var cpuHandle = buffer.NativeUnorderedAccessView;
            var gpuHandle = GetGpuDescriptorHandle(cpuHandle);

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearValue = ref value.AsSpan<UInt4, uint>()[0];

            NativeCommandList.ClearUnorderedAccessViewUint(gpuHandle, cpuHandle, buffer.NativeResource,
                                                                              ref clearValue, NumRects: 0, in nullRect);
            UnorderedAccessSync(buffer, D3D12BarrierSync.ClearUnorderedAccessView, D3D12BarrierSync.AllShading);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears a Read-Write Texture.
        /// </summary>
        /// <param name="texture">The Texture to clear. It must have been created with read-write / unordered access flags.</param>
        /// <param name="value">The value to use to clear the Texture.</param>
        /// <exception cref="ArgumentNullException"><paramref name="texture"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="texture"/> must support Unordered Access.</exception>
        public void ClearReadWrite(Texture texture, Vector4 value)
        {
            TrackUpload(texture);
            ArgumentNullException.ThrowIfNull(texture);

            if (texture.NativeUnorderedAccessView.Ptr == 0)
                throw new ArgumentException("Expecting texture supporting UAV", nameof(texture));

            ResourceBarrierTransition(texture, BarrierLayout.UnorderedAccess);
            FlushResourceBarriers();
            UnorderedAccessSync(texture, D3D12BarrierSync.AllShading, D3D12BarrierSync.ClearUnorderedAccessView);

            var cpuHandle = texture.NativeUnorderedAccessView;
            var gpuHandle = GetGpuDescriptorHandle(cpuHandle);

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearValue = ref value.AsSpan<Vector4, float>()[0];

            NativeCommandList.ClearUnorderedAccessViewFloat(gpuHandle, cpuHandle, texture.NativeResource,
                                                                               ref clearValue, NumRects: 0, in nullRect);
            UnorderedAccessSync(texture, D3D12BarrierSync.ClearUnorderedAccessView, D3D12BarrierSync.AllShading);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears a Read-Write Texture.
        /// </summary>
        /// <param name="texture">The Texture to clear. It must have been created with read-write / unordered access flags.</param>
        /// <param name="value">The value to use to clear the Texture.</param>
        /// <exception cref="ArgumentNullException"><paramref name="texture"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="texture"/> must support Unordered Access.</exception>
        public void ClearReadWrite(Texture texture, Int4 value)
        {
            TrackUpload(texture);
            ArgumentNullException.ThrowIfNull(texture);

            if (texture.NativeUnorderedAccessView.Ptr == 0)
                throw new ArgumentException("Expecting texture supporting UAV", nameof(texture));

            ResourceBarrierTransition(texture, BarrierLayout.UnorderedAccess);
            FlushResourceBarriers();
            UnorderedAccessSync(texture, D3D12BarrierSync.AllShading, D3D12BarrierSync.ClearUnorderedAccessView);

            var cpuHandle = texture.NativeUnorderedAccessView;
            var gpuHandle = GetGpuDescriptorHandle(cpuHandle);

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearValue = ref value.AsSpan<Int4, uint>()[0];

            NativeCommandList.ClearUnorderedAccessViewUint(gpuHandle, cpuHandle, texture.NativeResource,
                                                                              ref clearValue, NumRects: 0, in nullRect);
            UnorderedAccessSync(texture, D3D12BarrierSync.ClearUnorderedAccessView, D3D12BarrierSync.AllShading);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Clears a Read-Write Texture.
        /// </summary>
        /// <param name="texture">The Texture to clear. It must have been created with read-write / unordered access flags.</param>
        /// <param name="value">The value to use to clear the Texture.</param>
        /// <exception cref="ArgumentNullException"><paramref name="texture"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="texture"/> must support Unordered Access.</exception>
        public void ClearReadWrite(Texture texture, UInt4 value)
        {
            TrackUpload(texture);
            ArgumentNullException.ThrowIfNull(texture);

            if (texture.NativeUnorderedAccessView.Ptr == 0)
                throw new ArgumentException("Expecting texture supporting UAV", nameof(texture));

            ResourceBarrierTransition(texture, BarrierLayout.UnorderedAccess);
            FlushResourceBarriers();
            UnorderedAccessSync(texture, D3D12BarrierSync.AllShading, D3D12BarrierSync.ClearUnorderedAccessView);

            var cpuHandle = texture.NativeUnorderedAccessView;
            var gpuHandle = GetGpuDescriptorHandle(cpuHandle);

            scoped ref SilkBox2I nullRect = ref NullRef<SilkBox2I>();
            scoped ref var clearValue = ref value.AsSpan<UInt4, uint>()[0];

            NativeCommandList.ClearUnorderedAccessViewUint(gpuHandle, cpuHandle, texture.NativeResource,
                                                                              ref clearValue, NumRects: 0, in nullRect);
            UnorderedAccessSync(texture, D3D12BarrierSync.ClearUnorderedAccessView, D3D12BarrierSync.AllShading);
            RecordDebugCounter(DebugCounterKind.Clear);
        }

        /// <summary>
        ///   Retrieves the GPU Descriptor handle corresponding to the specified CPU Descriptor handle.
        /// </summary>
        /// <param name="cpuHandle">The CPU descriptor handle for which the GPU descriptor handle is requested.</param>
        /// <returns>
        ///   A <see cref="GpuDescriptorHandle"/> that corresponds to the provided <paramref name="cpuHandle"/>.
        ///   If the mapping does not already exist, a new GPU Descriptor handle is created, and the mapping is stored.
        /// </returns>
        private GpuDescriptorHandle GetGpuDescriptorHandle(CpuDescriptorHandle cpuHandle)
        {
            if (!srvMapping.TryGetValue((cpuHandle.Ptr, 0), out var resultGpuHandle))
            {
                var srvCount = 1;

                // Make sure heap is big enough
                if (srvHeapOffset + srvCount > GraphicsDevice.SrvHeapSize)
                {
                    ResetSrvHeap(createNewHeap: true);

                    NativeCommandList.SetDescriptorHeaps(NumDescriptorHeaps: 2, in descriptorHeaps[0]);
                }

                // Copy
                var destHandle = new CpuDescriptorHandle(srvHeap.CPUDescriptorHandleForHeapStart.Ptr +
                                                         (nuint) (srvHeapOffset * GraphicsDevice.SrvHandleIncrementSize));

                NativeDevice.CopyDescriptorsSimple((uint) srvCount, destHandle, cpuHandle, DescriptorHeapType.CbvSrvUav);

                // Store mapping
                resultGpuHandle = new GpuDescriptorHandle(srvHeap.GPUDescriptorHandleForHeapStart.Ptr +
                                                          (nuint) (srvHeapOffset * GraphicsDevice.SrvHandleIncrementSize));

                srvMapping.Add((cpuHandle.Ptr, 0), resultGpuHandle);

                // Bump
                srvHeapOffset += srvCount;
            }

            return resultGpuHandle;
        }

        /// <summary>
        ///   Copies the data from a Graphics Resource to another.
        ///   Views are ignored and the full underlying data is copied.
        /// </summary>
        /// <param name="source">The source Graphics Resource.</param>
        /// <param name="destination">The destination Graphics Resource.</param>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        ///   The source and destination Graphics Resources are of incompatible types.
        /// </exception>
        public void Copy(GraphicsResource source, GraphicsResource destination)
        {
            TrackUpload(source);
            TrackUpload(destination);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);

            RecordDebugCounter(DebugCounterKind.Copy);

            // Copy Texture -> Texture
            if (source is Texture sourceTexture &&
                destination is Texture destinationTexture)
            {
                CopyBetweenTextures(sourceTexture, destinationTexture);
            }
            // Copy Buffer -> Buffer
            else if (source is Buffer sourceBuffer &&
                     destination is Buffer destinationBuffer)
            {
                CopyBetweenBuffers(sourceBuffer, destinationBuffer);
            }
            else throw new InvalidOperationException($"Cannot copy data between GraphicsResources of types [{source.GetType()}] and [{destination.GetType()}].");

            //
            // Copies the data from a Texture to another Texture.
            //
            void CopyBetweenTextures(Texture sourceTexture, Texture destinationTexture)
            {
                // Get the parent Textures in case these are Texture Views
                var sourceParent = sourceTexture.RootTexture;
                var destinationParent = destinationTexture.RootTexture;

                if (destinationTexture.CpuAccess == CpuAccess.Read)
                {
                    // Copy staging Texture -> staging Texture
                    if (sourceTexture.CpuAccess == CpuAccess.Read)
                    {
                        CopyStagingTextureToStagingTexture(sourceTexture, destinationTexture);
                    }
                    else // Copy Texture -> staging Texture
                    {
                        CopyTextureToStagingTexture(sourceTexture, sourceParent, destinationTexture);
                    }

                    // Host access waits for the submission
                    destinationParent.UpdatingRecording = OpenCommandList.RecordingId;
                    OpenCommandList.StagingResources.Add(destinationParent);
                }
                else // Copy Texture -> Texture
                {
                    CopyTextureToTexture(sourceTexture, destinationTexture);
                }
            }

            //
            // Copies the data from a staging Texture to another staging Texture.
            //
            void CopyStagingTextureToStagingTexture(Texture sourceTexture, Texture destinationTexture)
            {
                // Wait for the pending GPU writes (e.g. InitializeStagingData) before reading
                GraphicsDevice.Uploader.SubmitUploadOf(sourceTexture);
                sourceTexture.WriteSyncPoint.Wait();

                var size = destinationTexture.ComputeBufferTotalSize();

                scoped ref var fullRange = ref NullRef<D3D12Range>();

                void* destinationMapped = null;
                HResult result = destinationTexture.NativeResource.Map(Subresource: 0, in fullRange, ref destinationMapped);

                if (result.IsFailure)
                    result.Throw();

                void* sourceMapped = null;
                var sourceRange = new D3D12Range { Begin = 0, End = (nuint) size };
                result = sourceTexture.NativeResource.Map(Subresource: 0, in sourceRange, ref sourceMapped);

                if (result.IsFailure)
                    result.Throw();

                MemoryUtilities.CopyWithAlignmentFallback(destinationMapped, sourceMapped, (uint) size);

                sourceTexture.NativeResource.Unmap(Subresource: 0, ref fullRange);
                destinationTexture.NativeResource.Unmap(Subresource: 0, ref fullRange);
            }

            //
            // Copies the data from a Texture to a staging Texture.
            //
            void CopyTextureToStagingTexture(Texture sourceTexture, Texture sourceParent, Texture destinationTexture)
            {
                BeginTransfer(sourceTexture, BarrierLayout.CopySource, sourceTransferTransitions);
                ResourceBarrierTransition(destinationTexture, BarrierLayout.CopyDest);
                FlushResourceBarriers();

                int copyOffset = 0;
                for (int arraySlice = 0; arraySlice < sourceParent.ArraySize; ++arraySlice)
                {
                    for (int mipLevel = 0; mipLevel < sourceParent.MipLevelCount; ++mipLevel)
                    {
                        // A footprint of a block-compressed format covers whole blocks
                        var (footprintWidth, footprintHeight) = Image.GetMipDimensions(destinationTexture.Format, destinationTexture.Width, destinationTexture.Height, mipLevel);

                        var destRegion = new TextureCopyLocation
                        {
                            PResource = destinationTexture.NativeResource,
                            Type = TextureCopyType.PlacedFootprint,
                            PlacedFootprint = new()
                            {
                                Offset = (ulong) copyOffset,
                                Footprint =
                                        {
                                            Width = (uint) footprintWidth,
                                            Height = (uint) footprintHeight,
                                            Depth = (uint) Texture.CalculateMipSize(destinationTexture.Depth, mipLevel),
                                            Format = (Format) destinationTexture.Format,
                                            RowPitch = (uint) destinationTexture.ComputeRowPitch(mipLevel)
                                        }
                            }
                        };
                        var srcRegion = new TextureCopyLocation
                        {
                            PResource = sourceTexture.NativeResource,
                            Type = TextureCopyType.SubresourceIndex,
                            SubresourceIndex = (uint) (arraySlice * sourceParent.MipLevelCount + mipLevel)
                        };

                        NativeCommandList.CopyTextureRegion(in destRegion, DstX: 0, DstY: 0, DstZ: 0,
                                                                               in srcRegion, pSrcBox: null);

                        copyOffset += destinationTexture.ComputeSubResourceSize(mipLevel);
                    }
                }

                RestoreAfterTransfer(sourceTexture, sourceTransferTransitions);
            }

            //
            // Copies the data from a Texture to another Texture.
            //
            void CopyTextureToTexture(Texture sourceTexture, Texture destinationTexture)
                => CopyWholeTextureImpl(sourceTexture.RootTexture, destinationTexture.RootTexture);

            //
            // Copies the data from a Buffer to another Buffer.
            //
            void CopyBetweenBuffers(Buffer sourceBuffer, Buffer destinationBuffer)
                => CopyBufferImpl(sourceBuffer, sourceOffset: 0, destinationBuffer, destinationOffset: 0, sourceBuffer.SizeInBytes);
        }

        /// <summary>
        ///   Copies a Texture to a Direct3D 12 resource that Stride doesn't track, such as an OpenXR swapchain image.
        /// </summary>
        /// <param name="source">The Texture to copy.</param>
        /// <param name="destination">The resource to copy to, of the same size and format family as <paramref name="source"/>.</param>
        /// <param name="destinationState">The legacy resource state <paramref name="destination"/> is in, before and after the copy.</param>
        internal void CopyToExternalResource(Texture source, ID3D12Resource* destination, ResourceStates destinationState)
            => CopyWithExternalResource(source, destination, destinationState, toExternal: true);

        /// <summary>
        ///   Copies a Direct3D 12 resource that Stride doesn't track, such as an OpenXR swapchain image, to a Texture.
        /// </summary>
        /// <param name="source">The resource to copy, of the same size and format family as <paramref name="destination"/>.</param>
        /// <param name="sourceState">The legacy resource state <paramref name="source"/> is in, before and after the copy.</param>
        /// <param name="destination">The Texture to copy to.</param>
        internal void CopyFromExternalResource(ID3D12Resource* source, ResourceStates sourceState, Texture destination)
            => CopyWithExternalResource(destination, source, sourceState, toExternal: false);

        /// <summary>
        ///   Copies between a Texture and a resource that Stride doesn't track. The Texture moves with enhanced barriers; the
        ///   resource with legacy ones, as interop with enhanced barriers needs it in the common state, and others (OpenXR)
        ///   keep it in another one.
        /// </summary>
        private void CopyWithExternalResource(Texture texture, ID3D12Resource* externalResource, ResourceStates externalState, bool toExternal)
        {
            RecordDebugCounter(DebugCounterKind.Copy);

            var transitions = toExternal ? sourceTransferTransitions : destinationTransferTransitions;
            BeginTransfer(texture, toExternal ? BarrierLayout.CopySource : BarrierLayout.CopyDest, transitions);
            FlushResourceBarriers();

            var copyState = toExternal ? ResourceStates.CopyDest : ResourceStates.CopySource;
            ExternalResourceBarrier(externalResource, externalState, copyState);
            if (toExternal)
                NativeCommandList.CopyResource(externalResource, texture.NativeResource.Handle);
            else
                NativeCommandList.CopyResource(texture.NativeResource.Handle, externalResource);
            ExternalResourceBarrier(externalResource, copyState, externalState);

            RestoreAfterTransfer(texture, transitions);

            void ExternalResourceBarrier(ID3D12Resource* resource, ResourceStates before, ResourceStates after)
            {
                if (before == after)
                    return;

                var barrier = new ResourceBarrier { Type = ResourceBarrierType.Transition };
                barrier.Transition.PResource = resource;
                barrier.Transition.Subresource = uint.MaxValue; // All subresources
                barrier.Transition.StateBefore = before;
                barrier.Transition.StateAfter = after;
                NativeCommandList.ResourceBarrier(1, in barrier);
            }
        }

        /// <summary>
        ///   Copies the data from a multi-sampled Texture (which is resolved) to another Texture.
        /// </summary>
        /// <param name="sourceMultiSampledTexture">The source multi-sampled Texture.</param>
        /// <param name="sourceSubResourceIndex">The sub-resource index of the source Texture.</param>
        /// <param name="destinationTexture">The destination Texture.</param>
        /// <param name="destinationSubResourceIndex">The sub-resource index of the destination Texture.</param>
        /// <param name="format">
        ///   A <see cref="PixelFormat"/> that indicates how the multi-sampled Texture will be resolved to a single-sampled resource.
        /// </param>
        /// <exception cref="ArgumentException"><paramref name="sourceMultiSampledTexture"/> is not a multi-sampled Texture.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="sourceMultiSampledTexture"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="destinationTexture"/> is <see langword="null"/>.</exception>
        /// <remarks>
        ///   The <paramref name="sourceMultiSampledTexture"/> and <paramref name="destinationTexture"/> must have the same dimensions.
        ///   In addition, they must have compatible formats. There are three scenarios for this:
        ///   <list type="table">
        ///    <listheader>
        ///      <term>Scenario</term>
        ///      <description>Requirements</description>
        ///    </listheader>
        ///    <item>
        ///      <term>Source and destination are prestructured and typed</term>
        ///      <description>
        ///        Both the source and destination must have identical formats and that format must be specified in the <paramref name="format"/> parameter.
        ///      </description>
        ///    </item>
        ///    <item>
        ///      <term>One resource is prestructured and typed and the other is prestructured and typeless</term>
        ///      <description>
        ///        The typed resource must have a format that is compatible with the typeless resource (i.e. the typed resource is <see cref="PixelFormat.R32_Float"/>
        ///        and the typeless resource is <see cref="PixelFormat.R32_Typeless"/>).
        ///        The format of the typed resource must be specified in the <paramref name="format"/> parameter.
        ///      </description>
        ///    </item>
        ///    <item>
        ///      <term>Source and destination are prestructured and typeless</term>
        ///      <description>
        ///        <para>
        ///          Both the source and destination must have the same typeless format (i.e. both must have <see cref="PixelFormat.R32_Typeless"/>), and the
        ///          <paramref name="format"/> parameter must specify a format that is compatible with the source and destination
        ///          (i.e. if both are <see cref="PixelFormat.R32_Typeless"/> then <see cref="PixelFormat.R32_Float"/> could be specified in the
        ///          <paramref name="format"/> parameter).
        ///        </para>
        ///        <para>
        ///          For example, given the <see cref="PixelFormat.R16G16B16A16_Typeless"/> format:
        ///          <list type="bullet">
        ///            <item>The source (or destination) format could be <see cref="PixelFormat.R16G16B16A16_UNorm"/>.</item>
        ///            <item>The destination (or source) format could be <see cref="PixelFormat.R16G16B16A16_Float"/>.</item>
        ///          </list>
        ///        </para>
        ///      </description>
        ///    </item>
        ///   </list>
        /// </remarks>
        public void CopyMultisample(Texture sourceMultiSampledTexture, int sourceSubResourceIndex,
                                    Texture destinationTexture, int destinationSubResourceIndex,
                                    PixelFormat format = PixelFormat.None)
        {
            TrackUpload(sourceMultiSampledTexture);
            TrackUpload(destinationTexture);
            ArgumentNullException.ThrowIfNull(sourceMultiSampledTexture);
            ArgumentNullException.ThrowIfNull(destinationTexture);

            RecordDebugCounter(DebugCounterKind.Copy);

            if (!sourceMultiSampledTexture.IsMultiSampled)
                throw new ArgumentException("Source Texture is not a MSAA Texture", nameof(sourceMultiSampledTexture));

            BeginTransfer(sourceMultiSampledTexture, BarrierLayout.ResolveSource, sourceTransferTransitions);
            BeginTransfer(destinationTexture, BarrierLayout.ResolveDest, destinationTransferTransitions);
            FlushResourceBarriers();

            NativeCommandList.ResolveSubresource(destinationTexture.NativeResource, (uint) destinationSubResourceIndex,
                                                                    sourceMultiSampledTexture.NativeResource, (uint) sourceSubResourceIndex,
                                                                    (Format)(format == PixelFormat.None ? destinationTexture.Format : format));

            RestoreAfterTransfer(destinationTexture, destinationTransferTransitions);
            RestoreAfterTransfer(sourceMultiSampledTexture, sourceTransferTransitions);
        }

        /// <summary>
        ///   Copies a region from a source Graphics Resource to a destination Graphics Resource.
        /// </summary>
        /// <param name="source">The source Graphics Resource to copy from.</param>
        /// <param name="sourceSubResourceIndex">The index of the sub-resource of <paramref name="source"/> to copy from.</param>
        /// <param name="sourceRegion">
        ///   <para>
        ///     An optional <see cref="ResourceRegion"/> that defines the source sub-resource to copy from.
        ///     Specify <see langword="null"/> the entire source sub-resource is copied.
        ///   </para>
        ///   <para>
        ///     An empty region makes this method to not perform a copy operation.
        ///     It is considered empty if the top value is greater than or equal to the bottom value,
        ///     or the left value is greater than or equal to the right value, or the front value is greater than or equal to the back value.
        ///   </para>
        /// </param>
        /// <param name="destination">The destination Graphics Resource to copy to.</param>
        /// <param name="destinationSubResourceIndex">The index of the sub-resource of <paramref name="destination"/> to copy to.</param>
        /// <param name="dstX">The X-coordinate of the upper left corner of the destination region.</param>
        /// <param name="dstY">The Y-coordinate of the upper left corner of the destination region. For a 1D sub-resource, this must be zero.</param>
        /// <param name="dstZ">The Z-coordinate of the upper left corner of the destination region. For a 1D or 2D sub-resource, this must be zero.</param>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
        /// <exception cref="NotImplementedException">Copying regions of staging resources is not currently supported.</exception>
        /// <exception cref="InvalidOperationException">
        ///   The Graphics Resources are incompatible. Cannot copy data between Buffers and Textures.
        /// </exception>
        /// <remarks>
        ///   <para>
        ///     The <paramref name="sourceRegion"/> must be within the size of the source resource.
        ///     The destination offsets, (<paramref name="dstX"/>, <paramref name="dstY"/>, and <paramref name="dstZ"/>),
        ///     allow the source region to be offset when writing into the destination resource;
        ///     however, the dimensions of the source region and the offsets must be within the size of the resource.
        ///   </para>
        ///   <para>
        ///     If the resources are Buffers, all coordinates are in bytes; if the resources are Textures, all coordinates are in texels.
        ///   </para>
        ///   <para>
        ///     <see cref="CopyRegion"/> performs the copy on the GPU (similar to a <c>memcpy</c> by the CPU). As a consequence,
        ///     the source and destination resources:
        ///     <list type="bullet">
        ///       <item>Must be different sub-resources (although they can be from the same Graphics Resource).</item>
        ///       <item>Must be the same type.</item>
        ///       <item>
        ///         Must have compatible formats (identical or from the same type group). For example, a <see cref="PixelFormat.R32G32B32_Float"/> Texture
        ///         can be copied to a <see cref="PixelFormat.R32G32B32_UInt"/> Texture since both of these formats are in the
        ///         <see cref="PixelFormat.R32G32B32_Typeless"/> group.
        ///       </item>
        ///       <item>May not be currently mapped with <see cref="MapSubResource(GraphicsResource, int, MapMode, bool, int, int)"/>.</item>
        ///     </list>
        ///   </para>
        ///   <para>
        ///     <see cref="CopyRegion"/> only supports copy; it doesn't support any stretch, color key, or blend.
        ///   </para>
        /// </remarks>
        public void CopyRegion(GraphicsResource source, int sourceSubResourceIndex, ResourceRegion? sourceRegion,
                               GraphicsResource destination, int destinationSubResourceIndex, int dstX = 0, int dstY = 0, int dstZ = 0)
        {
            TrackUpload(source);
            TrackUpload(destination);
            RecordDebugCounter(DebugCounterKind.Copy);

            if (source is Texture sourceTexture &&
                destination is Texture destinationTexture)
            {
                CopyBetweenTextures(sourceTexture, destinationTexture);
            }
            else if (source is Buffer sourceBuffer &&
                     destination is Buffer destinationBuffer)
            {
                CopyBetweenBuffers(sourceBuffer, destinationBuffer);
            }
            else throw new InvalidOperationException("Cannot copy data between Buffers and Textures.");

            //
            // Copies a region from a Texture to another Texture.
            //
            void CopyBetweenTextures(Texture sourceTexture, Texture destinationTexture)
            {
                if (sourceTexture.CpuAccess == CpuAccess.Read &&
                    destinationTexture.CpuAccess == CpuAccess.Read)
                {
                    throw new NotImplementedException("Copy region of staging resources is not supported yet"); // TODO: Implement copy region for staging resources
                }

                if (sourceTexture.CpuAccess == CpuAccess.Read)
                {
                    throw new NotImplementedException("Copy region from staging texture is not supported yet");
                }

                if (destinationTexture.CpuAccess != CpuAccess.Read)
                {
                    CopyTextureImpl(sourceTexture.RootTexture, sourceSubResourceIndex, sourceRegion, destinationTexture.RootTexture, destinationSubResourceIndex, dstX, dstY, dstZ);
                    return;
                }

                BeginTransfer(source, BarrierLayout.CopySource, sourceTransferTransitions);
                BeginTransfer(destination, BarrierLayout.CopyDest, destinationTransferTransitions);
                FlushResourceBarriers();

                var srcRegion = new TextureCopyLocation
                {
                    PResource = source.NativeResource,
                    Type = TextureCopyType.SubresourceIndex,
                    SubresourceIndex = (uint) sourceSubResourceIndex
                };

                SkipInit(out TextureCopyLocation destRegion);

                if (destinationTexture.CpuAccess == CpuAccess.Read)
                {
                    var destinationParent = destinationTexture.RootTexture;

                    SkipInit(out PlacedSubresourceFootprint footprint);
                    uint numRows = 0;
                    ulong rowSizeInBytes = 0;
                    ulong totalBytes = 0;
                    NativeDevice.GetCopyableFootprints(ref destinationTexture.NativeTextureDescription,
                                                       (uint) destinationSubResourceIndex, NumSubresources: 1, BaseOffset: 0,
                                                       ref footprint, ref numRows, ref rowSizeInBytes, ref totalBytes);

                    destRegion = new TextureCopyLocation
                    {
                        PResource = destinationTexture.NativeResource,
                        Type = TextureCopyType.PlacedFootprint,
                        PlacedFootprint = footprint
                    };

                    // Host access waits for the submission
                    destinationParent.UpdatingRecording = OpenCommandList.RecordingId;
                    OpenCommandList.StagingResources.Add(destinationParent);
                }
                else // Regular Texture
                {
                    destRegion = new TextureCopyLocation
                    {
                        PResource = destination.NativeResource,
                        Type = TextureCopyType.SubresourceIndex,
                        SubresourceIndex = (uint) destinationSubResourceIndex
                    };
                }

                if (sourceRegion is ResourceRegion srcResourceRegion)
                {
                    // NOTE: We assume the same layout and size as D3D12_BOX
                    Debug.Assert(sizeof(D3D12Box) == sizeof(ResourceRegion));
                    var sourceBox = srcResourceRegion.BitCast<ResourceRegion, D3D12Box>();

                    NativeCommandList.CopyTextureRegion(in destRegion, (uint) dstX, (uint) dstY, (uint) dstZ,
                                                                           in srcRegion, in sourceBox);
                }
                else
                {
                    NativeCommandList.CopyTextureRegion(in destRegion, (uint) dstX, (uint) dstY, (uint) dstZ,
                                                                           in srcRegion, pSrcBox: null);
                }

                RestoreAfterTransfer(destination, destinationTransferTransitions);
                RestoreAfterTransfer(source, sourceTransferTransitions);
            }

            //
            // Copies a region from a Buffer to another Buffer.
            //
            void CopyBetweenBuffers(Buffer sourceBuffer, Buffer destinationBuffer)
            {
                var sourceOffset = sourceRegion?.Left ?? 0;
                var size = sourceRegion is { } region ? region.Right - region.Left : sourceBuffer.SizeInBytes;
                CopyBufferImpl(sourceBuffer, sourceOffset, destinationBuffer, dstX, size);
            }
        }

        private partial void CopyBufferImpl(Buffer source, long sourceOffset, Buffer destination, long destinationOffset, long size)
        {
            TrackUpload(source);
            TrackUpload(destination);

            ResourceBarrierTransition(source, BarrierLayout.CopySource);
            ResourceBarrierTransition(destination, BarrierLayout.CopyDest);
            FlushResourceBarriers();

            NativeCommandList.CopyBufferRegion(destination.NativeResource, (ulong) destinationOffset, source.NativeResource, (ulong) sourceOffset, (ulong) size);

            if (destination.CpuAccess == CpuAccess.Read)
            {
                // Host access waits for the submission
                destination.UpdatingRecording = OpenCommandList.RecordingId;
                OpenCommandList.StagingResources.Add(destination);
            }
        }

        private partial void CopyWholeTextureImpl(Texture source, Texture destination)
        {
            TrackUpload(source);
            TrackUpload(destination);

            BeginTransfer(source, BarrierLayout.CopySource, sourceTransferTransitions);
            BeginTransfer(destination, BarrierLayout.CopyDest, destinationTransferTransitions);
            FlushResourceBarriers();

            NativeCommandList.CopyResource(destination.NativeResource, source.NativeResource);

            RestoreAfterTransfer(destination, destinationTransferTransitions);
            RestoreAfterTransfer(source, sourceTransferTransitions);
        }

        private partial void CopyTextureImpl(Texture source, int sourceSubresource, ResourceRegion? sourceRegion, Texture destination, int destinationSubresource, int x, int y, int z)
        {
            TrackUpload(source);
            TrackUpload(destination);

            BeginTransfer(source, BarrierLayout.CopySource, sourceTransferTransitions, (uint) sourceSubresource);
            BeginTransfer(destination, BarrierLayout.CopyDest, destinationTransferTransitions, (uint) destinationSubresource);
            FlushResourceBarriers();

            // A depth-stencil format with a stencil has a plane each for depth and stencil
            var planeCount = source.IsDepthStencil && source.Format is PixelFormat.D24_UNorm_S8_UInt or PixelFormat.D32_Float_S8X24_UInt or PixelFormat.R24G8_Typeless or PixelFormat.R32G8X24_Typeless ? 2 : 1;
            for (int plane = 0; plane < planeCount; plane++)
            {
                var sourceLocation = new TextureCopyLocation
                {
                    PResource = source.NativeResource,
                    Type = TextureCopyType.SubresourceIndex,
                    SubresourceIndex = (uint) (sourceSubresource + plane * source.MipLevelCount * source.ArraySize)
                };
                var destinationLocation = new TextureCopyLocation
                {
                    PResource = destination.NativeResource,
                    Type = TextureCopyType.SubresourceIndex,
                    SubresourceIndex = (uint) (destinationSubresource + plane * destination.MipLevelCount * destination.ArraySize)
                };

                if (sourceRegion is ResourceRegion region)
                {
                    // ResourceRegion has the layout of D3D12_BOX
                    var box = region.BitCast<ResourceRegion, D3D12Box>();
                    NativeCommandList.CopyTextureRegion(in destinationLocation, (uint) x, (uint) y, (uint) z, in sourceLocation, in box);
                }
                else
                {
                    NativeCommandList.CopyTextureRegion(in destinationLocation, (uint) x, (uint) y, (uint) z, in sourceLocation, pSrcBox: null);
                }
            }

            RestoreAfterTransfer(destination, destinationTransferTransitions);
            RestoreAfterTransfer(source, sourceTransferTransitions);
        }

        private partial void CopyTextureToBufferImpl(Texture texture, int subresource, Buffer buffer, TextureFootprint footprint, ResourceRegion? region)
        {
            TrackUpload(texture);
            TrackUpload(buffer);

            BeginTransfer(texture, BarrierLayout.CopySource, sourceTransferTransitions, (uint) subresource);
            ResourceBarrierTransition(buffer, BarrierLayout.CopyDest);
            FlushResourceBarriers();

            var destination = PlacedFootprintLocation(buffer, footprint);
            var source = new TextureCopyLocation { PResource = texture.NativeResource, Type = TextureCopyType.SubresourceIndex, SubresourceIndex = (uint) subresource };
            if (region is ResourceRegion box)
            {
                // ResourceRegion has the layout of D3D12_BOX
                var sourceBox = ToBlocks(box, texture.Format).BitCast<ResourceRegion, D3D12Box>();
                NativeCommandList.CopyTextureRegion(in destination, DstX: 0, DstY: 0, DstZ: 0, in source, in sourceBox);
            }
            else
            {
                NativeCommandList.CopyTextureRegion(in destination, DstX: 0, DstY: 0, DstZ: 0, in source, pSrcBox: null);
            }

            RestoreAfterTransfer(texture, sourceTransferTransitions);

            if (buffer.CpuAccess == CpuAccess.Read)
            {
                // Host access waits for the submission
                buffer.UpdatingRecording = OpenCommandList.RecordingId;
                OpenCommandList.StagingResources.Add(buffer);
            }
        }

        private partial void CopyBufferToTextureImpl(Buffer buffer, TextureFootprint footprint, Texture texture, int subresource, ResourceRegion? region)
        {
            TrackUpload(buffer);
            TrackUpload(texture);

            ResourceBarrierTransition(buffer, BarrierLayout.CopySource);
            BeginTransfer(texture, BarrierLayout.CopyDest, destinationTransferTransitions, (uint) subresource);
            FlushResourceBarriers();

            var source = PlacedFootprintLocation(buffer, footprint);
            var destination = new TextureCopyLocation { PResource = texture.NativeResource, Type = TextureCopyType.SubresourceIndex, SubresourceIndex = (uint) subresource };
            var corner = region ?? default;
            NativeCommandList.CopyTextureRegion(in destination, (uint) corner.Left, (uint) corner.Top, (uint) corner.Front, in source, pSrcBox: null);

            RestoreAfterTransfer(texture, destinationTransferTransitions);
        }

        /// <summary>
        ///   Gets the copy location of a footprint in a Buffer. Its size is in whole blocks, as Direct3D 12 wants for a
        ///   block-compressed format.
        /// </summary>
        private static TextureCopyLocation PlacedFootprintLocation(Buffer buffer, TextureFootprint footprint)
        {
            var format = footprint.Format;
            var blockWidth = format.IsCompressed ? format.BlockWidth : 1;
            var blockHeight = format.IsCompressed ? format.BlockHeight : 1;

            return new TextureCopyLocation
            {
                PResource = buffer.NativeResource,
                Type = TextureCopyType.PlacedFootprint,
                PlacedFootprint = new PlacedSubresourceFootprint
                {
                    Offset = (ulong) footprint.Offset,
                    Footprint = new SubresourceFootprint
                    {
                        Format = (Format) format,
                        Width = (uint) ((footprint.Width + blockWidth - 1) / blockWidth * blockWidth),
                        Height = (uint) ((footprint.Height + blockHeight - 1) / blockHeight * blockHeight),
                        Depth = (uint) footprint.Depth,
                        RowPitch = (uint) footprint.RowPitch
                    }
                }
            };
        }

        /// <summary>
        ///   Copies data from a Buffer holding variable length data to another Buffer.
        /// </summary>
        /// <param name="sourceBuffer">
        ///   A Structured Buffer created with either <see cref="BufferFlags.StructuredAppendBuffer"/> or <see cref="BufferFlags.StructuredCounterBuffer"/>.
        ///   These types of resources have hidden counters tracking "how many" records have been written.
        /// </param>
        /// <param name="destinationBuffer">
        ///   A Buffer resource to copy the data to. Any Buffer that other copy commands, such as <see cref="Copy"/> or <see cref="CopyRegion"/>, are able to write to.
        /// </param>
        /// <param name="destinationOffsetInBytes">
        ///   The offset in bytes from the start of <paramref name="destinationBuffer"/> to write 32-bit <see langword="uint"/>
        ///   structure (vertex) count from <paramref name="sourceBuffer"/>.
        ///   The offset must be aligned to 4 bytes.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="sourceBuffer"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="destinationBuffer"/> is <see langword="null"/>.</exception>
        public void CopyCount(Buffer sourceBuffer, Buffer destinationBuffer, int destinationOffsetInBytes)
        {
            TrackUpload(sourceBuffer);
            TrackUpload(destinationBuffer);
            ArgumentNullException.ThrowIfNull(sourceBuffer);
            ArgumentNullException.ThrowIfNull(destinationBuffer);

            ResourceBarrierTransition(sourceBuffer, BarrierLayout.CopySource);
            ResourceBarrierTransition(destinationBuffer, BarrierLayout.CopyDest);
            FlushResourceBarriers();

            NativeCommandList.CopyBufferRegion(destinationBuffer.NativeResource, (ulong) destinationOffsetInBytes,
                                                                  sourceBuffer.NativeResource, SrcOffset: 0, NumBytes: sizeof(uint));
        }

        /// <summary>
        ///   Copies data from memory to a sub-resource created in non-mappable memory.
        /// </summary>
        /// <param name="resource">The destination Graphics Resource to copy data to.</param>
        /// <param name="subResourceIndex">The sub-resource index of <paramref name="resource"/> to copy data to.</param>
        /// <param name="sourceData">The source data in CPU memory to copy.</param>
        /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        ///   Only <see cref="Texture"/>s and <see cref="Buffer"/>s are supported.
        /// </exception>
        /// <remarks>
        ///   <para>
        ///     If <paramref name="resource"/> is a Constant Buffer, it must be updated in full.
        ///     It is not possible to use this method to partially update a Constant Buffer.
        ///   </para>
        ///   <para>
        ///     A Graphics Resource cannot be used as a destination if:
        ///     <list type="bullet">
        ///       <item>The resource was created with <see cref="CpuAccess.Write"/>.</item>
        ///       <item>The resource was created as a Depth-Stencil Buffer.</item>
        ///       <item>The resource is a Texture created with multi-sampling capability (see <see cref="TextureDescription.MultisampleCount"/>).</item>
        ///     </list>
        ///   </para>
        ///   <para>
        ///     When <see cref="UpdateSubResource"/> returns, the application is free to change or even free the data pointed to by
        ///     <paramref name="sourceData"/> because the method has already copied/snapped away the original contents.
        ///   </para>
        /// </remarks>
        internal unsafe void UpdateSubResource(GraphicsResource resource, int subResourceIndex, ReadOnlySpan<byte> sourceData)
        {
            ArgumentNullException.ThrowIfNull(resource);

            if (sourceData.IsEmpty)
                return;

            var region = GetWholeSubResourceRegion(resource, subResourceIndex);

            fixed (byte* sourceDataPtr = sourceData)
            {
                var sourceDataBox = GetSpanDataBox(resource, (nint) sourceDataPtr, sourceData.Length, region);
                UpdateSubResource(resource, subResourceIndex, sourceDataBox, region);
            }
        }

        /// <summary>
        ///   Copies data from memory to a sub-resource created in non-mappable memory.
        /// </summary>
        /// <param name="resource">The destination Graphics Resource to copy data to.</param>
        /// <param name="subResourceIndex">The sub-resource index of <paramref name="resource"/> to copy data to.</param>
        /// <param name="sourceData">The source data in CPU memory to copy.</param>
        /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        ///   Only <see cref="Texture"/>s and <see cref="Buffer"/>s are supported.
        /// </exception>
        /// <inheritdoc cref="UpdateSubResource(GraphicsResource, int, ReadOnlySpan{byte})" path="/remarks" />
        internal void UpdateSubResource(GraphicsResource resource, int subResourceIndex, DataBox sourceData)
        {
            var region = GetWholeSubResourceRegion(resource, subResourceIndex);
            UpdateSubResource(resource, subResourceIndex, sourceData, region);
        }

        /// <summary>
        ///   Copies data from memory to a sub-resource created in non-mappable memory.
        /// </summary>
        /// <param name="resource">The destination Graphics Resource to copy data to.</param>
        /// <param name="subResourceIndex">The sub-resource index of <paramref name="resource"/> to copy data to.</param>
        /// <param name="sourceData">The source data in CPU memory to copy.</param>
        /// <param name="region">
        ///   <para>
        ///     A <see cref="ResourceRegion"/> that defines the portion of the destination sub-resource to copy the resource data into.
        ///     Coordinates are in bytes for Buffers and in texels for Textures.
        ///     The dimensions of the source must fit the destination.
        ///   </para>
        ///   <para>
        ///     An empty region makes this method to not perform a copy operation.
        ///     It is considered empty if the top value is greater than or equal to the bottom value,
        ///     or the left value is greater than or equal to the right value, or the front value is greater than or equal to the back value.
        ///   </para>
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="resource"/> is a <see cref="Texture"/>, but its <see cref="Texture.Dimension"/> is not one of the supported types.
        /// </exception
        /// <exception cref="InvalidOperationException"><paramref name="resource"/> is of an unknown type and cannot be updated.</exception>
        /// <inheritdoc cref="UpdateSubResource(GraphicsResource, int, ReadOnlySpan{byte})" path="/remarks" />
        internal void UpdateSubResource(GraphicsResource resource, int subResourceIndex, ReadOnlySpan<byte> sourceData, ResourceRegion region)
        {
            ArgumentNullException.ThrowIfNull(resource);

            if (sourceData.IsEmpty)
                return;

            fixed (byte* sourceDataPtr = sourceData)
            {
                var sourceDataBox = GetSpanDataBox(resource, (nint) sourceDataPtr, sourceData.Length, region);
                UpdateSubResource(resource, subResourceIndex, sourceDataBox, region);
            }
        }

        /// <summary>
        ///   Copies data from memory to a sub-resource created in non-mappable memory.
        /// </summary>
        /// <param name="resource">The destination Graphics Resource to copy data to.</param>
        /// <param name="subResourceIndex">The sub-resource index of <paramref name="resource"/> to copy data to.</param>
        /// <param name="sourceData">The source data in CPU memory to copy.</param>
        /// <param name="region">
        ///   <para>
        ///     A <see cref="ResourceRegion"/> that defines the portion of the destination sub-resource to copy the resource data into.
        ///     Coordinates are in bytes for Buffers and in texels for Textures.
        ///     The dimensions of the source must fit the destination.
        ///   </para>
        ///   <para>
        ///     An empty region makes this method to not perform a copy operation.
        ///     It is considered empty if the top value is greater than or equal to the bottom value,
        ///     or the left value is greater than or equal to the right value, or the front value is greater than or equal to the back value.
        ///   </para>
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="resource"/> is a <see cref="Texture"/>, but its <see cref="Texture.Dimension"/> is not one of the supported types.
        /// </exception
        /// <exception cref="InvalidOperationException"><paramref name="resource"/> is of an unknown type and cannot be updated.</exception>
        /// <inheritdoc cref="UpdateSubResource(GraphicsResource, int, ReadOnlySpan{byte}, ResourceRegion)" path="/remarks" />
        internal unsafe partial void UpdateSubResource(GraphicsResource resource, int subResourceIndex, DataBox sourceData, ResourceRegion region)
        {
            TrackUpload(resource);

            if (resource is Texture texture)
            {
                UpdateTexture(texture);
            }
            else if (resource is Buffer)
            {
                UpdateBuffer();
            }
            else throw new InvalidOperationException("Unknown type of Graphics Resource");

            //
            // Updates a Texture with data from CPU memory.
            //
            void UpdateTexture(Texture texture)
            {
                var width = region.Right - region.Left;
                var height = region.Bottom - region.Top;
                var depth = region.Back - region.Front;

                SkipInit(out ResourceDesc resourceDescription);
                switch (texture.Dimension)
                {
                    case TextureDimension.Texture1D:
                        resourceDescription = texture.ConvertToNativeDescription1D();
                        resourceDescription.Width = (ulong) width;
                        resourceDescription.DepthOrArraySize = 1;
                        resourceDescription.MipLevels = 1;
                        break;

                    case TextureDimension.Texture2D:
                    case TextureDimension.TextureCube:
                        resourceDescription = texture.ConvertToNativeDescription2D();
                        resourceDescription.Width = (ulong) width;
                        resourceDescription.Height = (uint) height;
                        resourceDescription.DepthOrArraySize = 1;
                        resourceDescription.MipLevels = 1;
                        break;

                    case TextureDimension.Texture3D:
                        resourceDescription = texture.ConvertToNativeDescription3D();
                        resourceDescription.Width = (ulong) width;
                        resourceDescription.Height = (uint) height;
                        resourceDescription.DepthOrArraySize = (ushort) depth;
                        resourceDescription.MipLevels = 1;
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(texture), "The Graphics Resource is a Texture, but its dimension is not one of the supported types.");
                }

                // The region is laid out in the upload buffer as the only subresource of a texture of its size
                SkipInit(out PlacedSubresourceFootprint footprint);
                uint rowCount = 0;
                ulong rowSizeInBytes = 0;
                ulong uploadSize = 0;
                NativeDevice.GetCopyableFootprints(in resourceDescription, FirstSubresource: 0, NumSubresources: 1, BaseOffset: 0,
                                                   ref footprint, ref rowCount, ref rowSizeInBytes, ref uploadSize);

                var uploadMemory = AllocateUploadMemory((int)uploadSize, D3D12.TextureDataPlacementAlignment, out var uploadBuffer, out var uploadOffset);

                var uploadRowPitch = (int)footprint.Footprint.RowPitch;
                for (int slice = 0; slice < footprint.Footprint.Depth; slice++)
                {
                    nint destination = uploadMemory + slice * (int)rowCount * uploadRowPitch;
                    nint source = sourceData.DataPointer + slice * sourceData.SlicePitch;

                    for (int row = 0; row < rowCount; row++)
                    {
                        MemoryUtilities.CopyWithAlignmentFallback((void*)destination, (void*)source, (uint)rowSizeInBytes);
                        destination += uploadRowPitch;
                        source += sourceData.RowPitch;
                    }
                }

                footprint.Offset = (ulong)uploadOffset;

                BeginTransfer(resource, BarrierLayout.CopyDest, destinationTransferTransitions);
                FlushResourceBarriers();

                var destRegion = new TextureCopyLocation
                {
                    PResource = resource.NativeResource,
                    Type = TextureCopyType.SubresourceIndex,
                    SubresourceIndex = (uint) subResourceIndex
                };
                var srcRegion = new TextureCopyLocation
                {
                    PResource = uploadBuffer.Resource,
                    Type = TextureCopyType.PlacedFootprint,
                    PlacedFootprint = footprint
                };
                NativeCommandList.CopyTextureRegion(in destRegion, (uint) region.Left, (uint) region.Top, (uint) region.Front,
                                                                       in srcRegion, pSrcBox: null);

                RestoreAfterTransfer(resource, destinationTransferTransitions);
            }

            //
            // Updates a Buffer with data from CPU memory.
            //
            void UpdateBuffer()
            {
                var uploadSize = region.Right - region.Left;
                var uploadMemory = AllocateUploadMemory(uploadSize, alignment: 0, out var uploadBuffer, out var uploadOffset);

                MemoryUtilities.CopyWithAlignmentFallback((void*) uploadMemory, (void*) sourceData.DataPointer, (uint) uploadSize);

                ResourceBarrierTransition(resource, BarrierLayout.CopyDest);
                FlushResourceBarriers();

                NativeCommandList.CopyBufferRegion(pDstBuffer: resource.NativeResource, DstOffset: (ulong)region.Left,
                                                                      uploadBuffer.Resource, (ulong)uploadOffset, (ulong)uploadSize);
            }
        }

        // TODO GRAPHICS REFACTOR what should we do with this?
        /// <summary>
        ///   Maps a sub-resource of a Graphics Resource to be accessible from CPU memory, and in the process denies the GPU access to that sub-resource.
        /// </summary>
        /// <param name="resource">The Graphics Resource to map to CPU memory.</param>
        /// <param name="subResourceIndex">The index of the sub-resource to get access to.</param>
        /// <param name="mapMode">A value of <see cref="MapMode"/> indicating the way the Graphics Resource should be mapped to CPU memory.</param>
        /// <param name="doNotWait">
        ///   A value indicating if this method will return immediately if the Graphics Resource is still being used by the GPU for writing
        ///   <see langword="true"/>. The default value is <see langword="false"/>, which means the method will wait until the GPU is done.
        /// </param>
        /// <param name="offsetInBytes">
        ///   The offset in bytes from the beginning of the mapped memory of the sub-resource.
        ///   Defaults to 0, which means it is mapped from the beginning.
        /// </param>
        /// <param name="lengthInBytes">
        ///   The length in bytes of the memory to map from the sub-resource.
        ///   Defaults to 0, which means the rest of the sub-resource after <paramref name="offsetInBytes"/>.
        /// </param>
        /// <returns>A <see cref="MappedResource"/> structure pointing to the GPU resource mapped for CPU access.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">
        ///   Cannot map a sub-resource of a Graphics Resource that is not a <see cref="Buffer"/> or a <see cref="Texture"/>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        ///   The Graphics Resource is being updated by other Command List, but it is not yet finished.
        /// </exception>
        /// <exception cref="ArgumentException">
        ///   Only CPU-accessible staging Graphics Resources admit reading / writing modes (<see cref="MapMode.Read"/>,
        ///   <see cref="MapMode.Write"/>, or <see cref="MapMode.ReadWrite"/>).
        /// </exception>
        /// <remarks>
        ///   For <see cref="Buffer"/>s:
        ///   <para>
        ///     Usage Instructions:
        ///     <list type="bullet">
        ///       <item>
        ///         Ensure the <paramref name="resource"/> was created with the <see cref="CpuAccess"/> the <see cref="MapMode"/>
        ///         needs: <see cref="CpuAccess.Read"/> for <see cref="MapMode.Read"/>, <see cref="MapMode.Write"/> and
        ///         <see cref="MapMode.ReadWrite"/>.
        ///       </item>
        ///       <item>This method can be called multiple times, and nested calls are supported.</item>
        ///       <item>
        ///         To write a Buffer the GPU reads, use <see cref="AllocateTransient"/> for data written every frame, a
        ///         <see cref="CpuAccess.None"/> Buffer with <see cref="Buffer.SetData{TData}(CommandList, ReadOnlySpan{TData}, int)"/>
        ///         for data written once or now and then, or <see cref="Buffer.Map"/> for memory you synchronize yourself.
        ///       </item>
        ///     </list>
        ///   </para>
        ///   <para>
        ///     Restrictions:
        ///     <list type="bullet">
        ///       <item>
        ///         The <see cref="MappedResource"/> returned by <see cref="MapSubResource"/> is not guaranteed to be consistent across different calls.
        ///         Applications should not rely on the address being the same unless <see cref="MapSubResource"/> is persistently nested.
        ///       </item>
        ///       <item><see cref="MapSubResource"/> may invalidate the CPU cache to ensure that CPU reads reflect any modifications made by the GPU.</item>
        ///       <item>If your graphics API supports them, use fences for synchronization to ensure proper coordination between the CPU and GPU.</item>
        ///       <item>Ensure that the Buffer data is properly aligned to meet the requirements of your graphics API.</item>
        ///       <item>
        ///         Stick to simple models (<see cref="CpuAccess.Write"/> for <strong>upload</strong>, <see cref="CpuAccess.Read"/>
        ///         for <strong>readback</strong>) unless advanced models are necessary for your application.
        ///       </item>
        ///     </list>
        ///   </para>
        ///
        ///   For <see cref="Texture"/>s:
        ///   <para>
        ///     Usage Instructions:
        ///     <list type="bullet">
        ///       <item>
        ///         Ensure to use the correct data format when writing data to the Texture.
        ///       </item>
        ///       <item>Textures can have multiple mipmap levels. You must specify which level you want to map with <paramref name="subResourceIndex"/>.</item>
        ///       <item>
        ///         To update a Texture the GPU reads, use <see cref="Texture.SetData{TData}(CommandList, ReadOnlySpan{TData}, int, int, ResourceRegion?)"/>.
        ///       </item>
        ///     </list>
        ///   </para>
        ///   <para>
        ///     Restrictions:
        ///     <list type="bullet">
        ///       <item>
        ///         Not all <see cref="PixelFormat"/>s are compatible with mapping operations.
        ///       </item>
        ///       <item>Concurrent access to a Texture both from the CPU and the GPU may not be allowed and might require careful synchronization.</item>
        ///       <item>Ensure that the Texture data is properly aligned to meet the requirements of your graphics API and the <see cref="Texture.Format"/>.</item>
        ///     </list>
        ///   </para>
        ///
        ///   For <strong>State Objects</strong> (like <see cref="PipelineState"/>, <see cref="SamplerState"/>, etc):
        ///   <para>
        ///     Restrictions:
        ///     <list type="bullet">
        ///       <item>
        ///         State Objects are not usually mapped nor directly updated. They are created with specific configurations and are treated
        ///         as immutable from now on. Instead, if you need changes, you can create a new State Object with the updated settings.
        ///       </item>
        ///     </list>
        ///   </para>
        ///
        ///   After updating the <paramref name="resource"/>, call <see cref="UnmapSubResource"/> to release the CPU pointer and allow the GPU to access the updated data.
        /// </remarks>
        public unsafe partial MappedResource MapSubResource(GraphicsResource resource, int subResourceIndex, MapMode mapMode, bool doNotWait = false, int offsetInBytes = 0, int lengthInBytes = 0)
        {
            ArgumentNullException.ThrowIfNull(resource);

            var rowPitch = 0;
            var depthStride = 0;
            var memoryOffset = offsetInBytes;
            CpuAccess usage;

            if (resource is Texture texture)
            {
                usage = texture.CpuAccess;

                if (lengthInBytes == 0)
                    lengthInBytes = texture.ComputeSubResourceSize(subResourceIndex) - offsetInBytes;

                rowPitch = texture.ComputeRowPitch(subResourceIndex % texture.MipLevelCount);
                depthStride = texture.ComputeSlicePitch(subResourceIndex % texture.MipLevelCount);

                if (usage == CpuAccess.Read)
                {
                    // Internally it's a Buffer, so adapt resource index and offset
                    memoryOffset += texture.ComputeBufferOffset(subResourceIndex, depthSlice: 0);
                    subResourceIndex = 0;
                }
            }
            else if (resource is Buffer buffer)
            {
                // A discard would also replace the native buffer under Buffer.Map's memory
                buffer.ThrowIfMapped();
                usage = buffer.CpuAccess;

                if (lengthInBytes == 0)
                    lengthInBytes = buffer.SizeInBytes - offsetInBytes;
            }
            else throw new ArgumentException("Only Buffers and Textures can be mapped", nameof(resource));

            if (mapMode is MapMode.Read or MapMode.ReadWrite or MapMode.Write)
            {
                // Is non-staging even possible for Read/Write?
                if (usage != CpuAccess.Read)
                    throw new ArgumentException("Read / Write / ReadWrite is only supported for staging resources", nameof(mapMode));
            }

            // NOTE: This path is quite slow (it creates a new resource).
            //       Once we switch to D3D12 / Vulkan only, we should probably get rid of this use case
            //       by pooling and reusing buffers internally, or explicitly managed at the caller side
            if (mapMode == MapMode.WriteDiscard)
            {
                // Mark old resource for deletion once Command List are executed
                resource.OnDestroyed();

                // Create new resource
                if (resource is Buffer discardedBuffer)
                {
                    discardedBuffer.Recreate(IntPtr.Zero);
                    RebindBuffer(discardedBuffer);
                }
                else
                    ((Texture)resource).Recreate();

                resource.MarkRecreated();
                RebindDescriptorSets(resource);
            }
            else if (mapMode != MapMode.WriteNoOverwrite)   // Write / Read / ReadWrite
            {
                // An upload not submitted yet has no sync point to wait for
                GraphicsDevice.Uploader.SubmitUploadOf(resource);

                // Need to wait?
                if (
                    // copied into by a recording not executed yet? (only valid if our own open one, checked later)
                    resource.UpdatingRecording != 0
                    // written by a submission which hasn't finished yet
                    || !resource.WriteSyncPoint.IsCompleted)
                {
                    if (doNotWait)
                    {
                        return new MappedResource(resource, subResourceIndex, dataBox: default);
                    }

                    if (resource.UpdatingRecording == currentCommandList.RecordingId)
                        // Need to flush? (check if part of current Command List)
                        // Its submission sets resource.WriteSyncPoint
                        FlushInternal(wait: false);
                    else if (resource.UpdatingRecording != 0)
                        throw new InvalidOperationException("CommandList updating the staging resource has not been submitted");
                }
            }

            // Every CPU access waits for the GPU writes: the initial data and its layout transition too
            resource.WriteSyncPoint.Wait();

            scoped ref var fullRange = ref NullRef<D3D12Range>();

            void* mappedMemory = null;
            HResult result = resource.NativeResource.Map((uint) subResourceIndex, pReadRange: in fullRange, ref mappedMemory);

            if (result.IsFailure)
                result.Throw();

            if (resource is Buffer mappedBuffer)
                Interlocked.Increment(ref mappedBuffer.SubResourceMapCount);

            var mappedData = new DataBox((IntPtr)((byte*) mappedMemory + memoryOffset), rowPitch, depthStride);
            return new MappedResource(resource, subResourceIndex, mappedData, offsetInBytes, lengthInBytes);
        }

        // TODO GRAPHICS REFACTOR what should we do with this?
        /// <summary>
        ///   Unmaps a sub-resource of a Graphics Resource, which was previously mapped to CPU memory with <see cref="MapSubResource"/>,
        ///   and in the process re-enables the GPU access to that sub-resource.
        /// </summary>
        /// <param name="mappedResource">
        ///   A <see cref="MappedResource"/> structure identifying the sub-resource to unmap.
        /// </param>
        public unsafe partial void UnmapSubResource(MappedResource unmapped)
        {
            scoped ref var fullRange = ref NullRef<D3D12Range>();

            unmapped.Resource.NativeResource.Unmap((uint) unmapped.SubResourceIndex, pWrittenRange: in fullRange);

            if (unmapped.Resource is Buffer unmappedBuffer)
                Interlocked.Decrement(ref unmappedBuffer.SubResourceMapCount);
        }

        #region DescriptorHeapWrapper structure

        /// <summary>
        ///   Internal structure that wraps a <see cref="ID3D12DescriptorHeap"/> and its cached GPU and CPU pointers.
        /// </summary>
        private struct DescriptorHeapWrapper
        {
            public ComPtr<ID3D12DescriptorHeap> Heap;

            public CpuDescriptorHandle CPUDescriptorHandleForHeapStart;
            public GpuDescriptorHandle GPUDescriptorHandleForHeapStart;


            /// <summary>
            ///   Initializes a new instance of the <see cref="DescriptorHeapWrapper"/> struct with the specified heap.
            /// </summary>
            /// <param name="heap">The Descriptor heap to wrap.</param>
            public DescriptorHeapWrapper(ComPtr<ID3D12DescriptorHeap> heap)
            {
                Heap = heap;

                if (heap.IsNotNull())
                {
                    CPUDescriptorHandleForHeapStart = heap.GetCPUDescriptorHandleForHeapStart();
                    GPUDescriptorHandleForHeapStart = heap.GetGPUDescriptorHandleForHeapStart();
                }
            }

            public static implicit operator ComPtr<ID3D12DescriptorHeap>(DescriptorHeapWrapper wrapper) => wrapper.Heap;
            public static implicit operator DescriptorHeapWrapper(ComPtr<ID3D12DescriptorHeap> heap) => new DescriptorHeapWrapper(heap);
        }

        #endregion

    }
}

#endif
