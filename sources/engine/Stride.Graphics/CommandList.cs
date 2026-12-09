// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

using Stride.Core.Mathematics;

namespace Stride.Graphics
{
    /// <summary>
    ///   Represents a list of graphics commands for playback, which can include resource binding, primitive-based rendering, etc.
    /// </summary>
    /// <remarks>
    ///   Its operations on memory map to GPU commands on memory the caller controls: the typed copies
    ///   (<see cref="CopyBuffer"/>, <see cref="CopyTexture"/>, <see cref="CopyTextureToBuffer"/>, <see cref="CopyBufferToTexture"/>),
    ///   <see cref="AllocateTransient"/>, and the read-back objects <c>TextureReadback</c> and <c>BufferReadback</c>.
    ///   None of them copies on the CPU behind the caller's back, so there is no public UpdateSubresource here: on Direct3D 12
    ///   and Vulkan it would always be a CPU copy into upload memory and a GPU copy. <c>SetData</c> and <c>ReadBack</c> on
    ///   Buffers and Textures are the conveniences that copy for you.
    /// </remarks>
    public partial class CommandList : GraphicsResourceBase
    {
        /// <summary>
        ///   The maximum number of Render Targets that can be bound simultaneously by Stride.
        /// </summary>
        public const int MaxRenderTargetCount = 8;
        /// <summary>
        ///   The maximum number of Viewports or Scissor Rectangles that can be set simultaneously by Stride.
        /// </summary>
        public const int MaxViewportAndScissorRectangleCount = 16;

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowCommandListClosed()
        {
            throw new InvalidOperationException("The command list is closed: record commands between Reset and Close. RenderContext.GetThreadContext().CommandList is open only inside RootRenderFeature.Draw.");
        }

        private uint drawCalls;
        private uint drawnVertexCount;

        /// <summary>
        ///   Counts a draw call and the vertices or indices it draws, until <see cref="AddDrawsToFrameCounters"/>.
        /// </summary>
        private void CountDraw(int vertexCount = 0)
        {
            drawCalls++;
            drawnVertexCount += (uint)vertexCount;
        }

        /// <summary>
        ///   Adds the draws counted since the last call to <see cref="GraphicsDevice.FrameDrawCalls"/> and
        ///   <see cref="GraphicsDevice.FrameTriangleCount"/>.
        /// </summary>
        /// <remarks>
        ///   A Command List calls it when it closes. The main Command List of a game, which closes only at the end of a frame,
        ///   is also added before the counters are read or reset.
        /// </remarks>
        internal void AddDrawsToFrameCounters()
        {
            if (drawCalls == 0)
                return;

            // Command lists of several threads close at the same time
            Interlocked.Add(ref GraphicsDevice.FrameDrawCalls, drawCalls);
            Interlocked.Add(ref GraphicsDevice.FrameTriangleCount, drawnVertexCount);
            drawCalls = 0;
            drawnVertexCount = 0;
        }

        #region Viewports

        private bool viewportDirty = false;

        private int boundViewportCount;
        private readonly Viewport[] viewports = new Viewport[MaxViewportAndScissorRectangleCount];


        /// <summary>
        ///   Gets the first viewport bound to the rasterizer stage of the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set the viewport, use one of the <see cref="SetViewport"/> or <see cref="SetViewports"/> methods,
        ///   or the <see cref="SetRenderTargetAndViewport"/>, or <see cref="SetRenderTargetsAndViewport(Texture, ReadOnlySpan{Texture})">SetRenderTargetsAndViewport</see> methods.
        /// </remarks>
        public Viewport Viewport => viewports[0];

        /// <summary>
        ///   Gets the viewports currently bound to the rasterizer stage of the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set the viewport, use one of the <see cref="SetViewport"/> or <see cref="SetViewports"/> methods,
        ///   or the <see cref="SetRenderTargetAndViewport"/>, or <see cref="SetRenderTargetsAndViewport(Texture, ReadOnlySpan{Texture})">SetRenderTargetsAndViewport</see> methods.
        /// </remarks>
        public ReadOnlySpan<Viewport> Viewports => viewports.AsSpan(0, boundViewportCount);

        /// <summary>
        ///   Gets the number of viewports currently bound to the rasterizer stage of the pipeline.
        /// </summary>
        public int ViewportCount => boundViewportCount;

        /// <summary>
        ///   Gets how draws access the currently bound Depth-Stencil Buffer.
        ///   Part of the binding: reset to <see cref="DepthStencilAccess.Write"/> by any
        ///   <see cref="SetRenderTargets(Texture, ReadOnlySpan{Texture})">SetRenderTargets</see> call.
        ///   Stopgap until render pass objects declare this per pass.
        /// </summary>
        internal DepthStencilAccess DepthStencilAccess { get; set; }


        /// <summary>
        ///   Binds a single viewport to the rasterizer stage of the pipeline.
        /// </summary>
        /// <value>The viewport to set.</value>
        public void SetViewport(in Viewport viewport)
        {
            viewportDirty |= boundViewportCount != 1;
            boundViewportCount = 1;

            if (viewports[0] != viewport)
            {
                viewportDirty = true;
                viewports[0] = viewport;
            }
        }

        /// <summary>
        ///   Binds an array of viewports to the rasterizer stage of the pipeline.
        /// </summary>
        /// <param name="viewports">The viewports to set.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="viewports"/> contains too many viewports to set.
        /// </exception>
        public void SetViewports(params ReadOnlySpan<Viewport> viewports)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(viewports.Length, MaxViewportAndScissorRectangleCount);

            viewportDirty |= boundViewportCount != viewports.Length;
            boundViewportCount = viewports.Length;

            for (int i = 0; i < viewports.Length; i++)
            {
                if (this.viewports[i] != viewports[i])
                {
                    viewportDirty = true;
                    this.viewports[i] = viewports[i];
                }
            }
        }

        #endregion

        #region Scissor rectangles

        private int boundScissorCount;
        private readonly Rectangle[] scissors = new Rectangle[MaxViewportAndScissorRectangleCount];

#pragma warning disable 414 // The field 'CommandList.scissorsDirty' is assigned but its value is never used
        // This field is used in CommandList.Direct3D12.cs and CommandList.Vulkan.cs
        private bool scissorsDirty = false;
#pragma warning restore 414


        /// <summary>
        ///   Gets the first scissor rectangle bound to the rasterizer stage of the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set the scissor rectangles, use one of the <see cref="SetScissorRectangle"/> or
        ///   <see cref="SetScissorRectangles"/> methods.
        /// </remarks>
        public Rectangle Scissor => scissors[0];

        /// <summary>
        ///   Gets scissor rectangles currently bound to the rasterizer stage of the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set the scissor rectangles, use one of the <see cref="SetScissorRectangle"/> or
        ///   <see cref="SetScissorRectangles"/> methods.
        /// </remarks>
        public ReadOnlySpan<Rectangle> Scissors => scissors.AsSpan(0, boundScissorCount);

        /// <summary>
        ///   Gets the number of scissor rectangles currently bound to the rasterizer stage of the pipeline.
        /// </summary>
        public int ScissorCount => boundScissorCount;


        /// <summary>
        ///   Binds a single scissor rectangle to the rasterizer stage.
        /// </summary>
        /// <param name="rectangle">The scissor rectangle to set.</param>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-set-the-scissor">Set the scissor</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetScissorRectangle(in Rectangle rectangle)
        {
            scissorsDirty = true;
            boundScissorCount = 1;
            scissors[0] = rectangle;
            SetScissorRectangleImpl(in rectangle);
        }

        /// <summary>
        ///   Binds a set of scissor rectangles to the rasterizer stage.
        /// </summary>
        /// <param name="scissorRectangles">The set of scissor rectangles to bind.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="scissorRectangles"/> contains too many scissor rectangles to set.
        /// </exception>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-set-the-scissor">Set the scissor</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetScissorRectangles(params ReadOnlySpan<Rectangle> scissorRectangles)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(scissorRectangles.Length, MaxViewportAndScissorRectangleCount);

            boundScissorCount = scissorRectangles.Length;
            scissorRectangles.CopyTo(scissors);

            if (scissorRectangles.Length == 1)
            {
                SetScissorRectangleImpl(in scissors[0]);
            }
            else if (scissorRectangles.Length > 1)
            {
                SetScissorRectanglesImpl(scissorRectangles);
            }
        }


        /// <summary>
        ///   Platform-specific implementation that sets a scissor rectangle to the rasterizer stage.
        /// </summary>
        /// <param name="scissorRectangle">The scissor rectangle to set.</param>
        private unsafe partial void SetScissorRectangleImpl(ref readonly Rectangle scissorRectangle);

        /// <summary>
        ///   Platform-specific implementation that sets one or more scissor rectangles to the rasterizer stage.
        /// </summary>
        /// <param name="scissorRectangles">The set of scissor rectangles to bind.</param>
        private unsafe partial void SetScissorRectanglesImpl(ReadOnlySpan<Rectangle> scissorRectangles);

        #endregion

        #region Render Targets / Depth-Stencil Buffer

        private Texture depthStencilBuffer;

        private readonly Texture[] renderTargets = new Texture[MaxRenderTargetCount];
        private int renderTargetCount;


        /// <summary>
        ///   Gets the Depth-Stencil Buffer (Z-Buffer) currently bound to the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set the Depth-Stencil Buffer, use one of the <see cref="SetRenderTargetAndViewport"/>,
        ///   or <see cref="SetRenderTargetsAndViewport(Texture, ReadOnlySpan{Texture})">SetRenderTargetsAndViewport</see>, or <see cref="SetRenderTargets(Texture, ReadOnlySpan{Texture})">SetRenderTargets</see> methods.
        /// </remarks>
        public Texture DepthStencilBuffer => depthStencilBuffer;

        /// <summary>
        ///   Gets the first Render Target currently bound to the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set Render Targets, use one of the <see cref="SetRenderTargetAndViewport"/>,
        ///   or <see cref="SetRenderTargetsAndViewport(Texture, ReadOnlySpan{Texture})">SetRenderTargetsAndViewport</see>, or <see cref="SetRenderTargets(Texture, ReadOnlySpan{Texture})">SetRenderTargets</see> methods.
        /// </remarks>
        public Texture RenderTarget => renderTargets[0];

        /// <summary>
        ///   Gets the set of Render Targets currently bound to the pipeline.
        /// </summary>
        /// <remarks>
        ///   To set Render Targets, use one of the <see cref="SetRenderTargetAndViewport"/>,
        ///   or <see cref="SetRenderTargetsAndViewport(Texture, ReadOnlySpan{Texture})">SetRenderTargetsAndViewport</see>, or <see cref="SetRenderTargets(Texture, ReadOnlySpan{Texture})">SetRenderTargets</see> methods.
        /// </remarks>
        public ReadOnlySpan<Texture> RenderTargets => renderTargets.AsSpan(0, renderTargetCount);

        /// <summary>
        ///   Gets the number of Render Targets currently bound to the pipeline.
        /// </summary>
        public int RenderTargetCount => renderTargetCount;


        /// <summary>
        ///   Unbinds all the Render Targets and the Depth-Stencil Buffer from the output-merger stage.
        /// </summary>
        public void ResetTargets()
        {
            ResetTargetsImpl();

            depthStencilBuffer = null;
            DepthStencilAccess = DepthStencilAccess.Write;
            renderTargets.AsSpan().Clear();
            // Else RenderTargets keeps null entries, which a flush (Direct3D 12) binds again
            renderTargetCount = 0;
        }

        /// <summary>
        ///   Binds a Depth-Stencil Buffer and a single Render Target to the output-merger stage,
        ///   setting also the viewport according to their dimensions.
        /// </summary>
        /// <param name="depthStencilView">
        ///   A view of the Depth-Stencil Buffer to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Depth-Stencil Buffer.
        /// </param>
        /// <param name="renderTargetView">
        ///   A view of the Render Target to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Render Targets.
        /// </param>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-use-a-render-target">Use a Render Target</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetRenderTargetAndViewport(Texture depthStencilView, Texture renderTargetView)
        {
            depthStencilBuffer = depthStencilView;
            DepthStencilAccess = DepthStencilAccess.Write;

            renderTargets[0] = renderTargetView;  // TODO: Should we clear the other entries?
            renderTargetCount = renderTargetView is not null ? 1 : 0;

            SetRenderTargetsAndViewportImpl(depthStencilBuffer, renderTargetCount > 0 ? [ renderTargetView ] : []);
        }

        /// <summary>
        ///   Binds one or more Render Targets atomically to the output-merger stage,
        ///   setting also the viewport according to their dimensions.
        ///   Also unbinds the current Depth-Stencil Buffer.
        /// </summary>
        /// <param name="renderTargetViews">
        ///   A set of Render Targets to bind.
        ///   Specify an empty collection to unbind the currently bound Render Targets.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="renderTargetViews"/> contains too many Render Targets to set.
        /// </exception>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-use-a-render-target">Use a Render Target</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetRenderTargetsAndViewport(ReadOnlySpan<Texture> renderTargetViews)
        {
            depthStencilBuffer = null;
            DepthStencilAccess = DepthStencilAccess.Write;

            renderTargetCount = renderTargetViews.Length;
            renderTargetViews.CopyTo(renderTargets);

            SetRenderTargetsAndViewportImpl(depthStencilView: null, renderTargetViews);
        }

        /// <summary>
        ///   Binds a Depth-Stencil Buffer and one or more Render Targets atomically to the output-merger stage,
        ///   setting also the viewport according to their dimensions.
        /// </summary>
        /// <param name="depthStencilView">
        ///   A view of the Depth-Stencil Buffer to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Depth-Stencil Buffer.
        /// </param>
        /// <param name="renderTargetViews">
        ///   A set of Render Targets to bind.
        ///   Specify an empty collection to unbind the currently bound Render Targets.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="renderTargetViews"/> contains too many Render Targets to set.
        /// </exception>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-use-a-render-target">Use a Render Target</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetRenderTargetsAndViewport(Texture depthStencilView, params ReadOnlySpan<Texture> renderTargetViews)
        {
            depthStencilBuffer = depthStencilView;
            DepthStencilAccess = DepthStencilAccess.Write;

            renderTargetCount = renderTargetViews.Length;
            renderTargetViews.CopyTo(renderTargets);  // TODO: Should we clear the other entries?

            SetRenderTargetsAndViewportImpl(depthStencilBuffer, renderTargetViews);
        }

        /// <summary>
        ///   Binds a Depth-Stencil Buffer and a single Render Target to the output-merger stage.
        /// </summary>
        /// <param name="depthStencilView">
        ///   A view of the Depth-Stencil Buffer to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Depth-Stencil Buffer.
        /// </param>
        /// <param name="renderTargetView">
        ///   A view of the Render Target to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Render Targets.
        /// </param>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-use-a-render-target">Use a Render Target</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetRenderTarget(Texture depthStencilView, Texture renderTargetView)
        {
            depthStencilBuffer = depthStencilView;
            DepthStencilAccess = DepthStencilAccess.Write;

            renderTargetCount = renderTargetView is not null ? 1 : 0;
            renderTargets[0] = renderTargetView;  // TODO: Should we clear the other entries?

            SetRenderTargetsImpl(depthStencilBuffer, renderTargetCount > 0 ? [ renderTargetView ] : []);
        }

        /// <summary>
        ///   Binds one or more Render Targets atomically to the output-merger stage,
        ///   and unbinds any Depth-Stencil Buffer.
        /// </summary>
        /// <param name="renderTargetViews">
        ///   A set of Render Targets to bind.
        ///   Specify an empty collection to unbind the currently bound Render Targets.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="renderTargetViews"/> contains too many Render Targets to set.
        /// </exception>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-use-a-render-target">Use a Render Target</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetRenderTargets(ReadOnlySpan<Texture> renderTargetViews)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(renderTargetViews.Length, MaxRenderTargetCount);

            depthStencilBuffer = null;
            DepthStencilAccess = DepthStencilAccess.Write;

            renderTargetCount = renderTargetViews.Length;
            renderTargetViews.CopyTo(renderTargets);  // TODO: Should we clear the other entries?

            SetRenderTargetsImpl(depthStencilView: null, renderTargetViews);
        }

        /// <summary>
        ///   Binds a Depth-Stencil Buffer and one or more Render Targets atomically to the output-merger stage.
        /// </summary>
        /// <param name="depthStencilView">
        ///   A view of the Depth-Stencil Buffer to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Depth-Stencil Buffer.
        /// </param>
        /// <param name="renderTargetViews">
        ///   A set of Render Targets to bind.
        ///   Specify an empty collection to unbind the currently bound Render Targets.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="renderTargetViews"/> contains too many Render Targets to set.
        /// </exception>
        /// <remarks>
        ///   See <see href="https://doc.stride3d.net/latest/en/manual/graphics/low-level-api/textures-and-render-textures.html#code-use-a-render-target">Use a Render Target</see>
        ///   in the manual for more information.
        /// </remarks>
        public void SetRenderTargets(Texture depthStencilView, params ReadOnlySpan<Texture> renderTargetViews)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(renderTargetViews.Length, MaxRenderTargetCount);

            depthStencilBuffer = depthStencilView;
            DepthStencilAccess = DepthStencilAccess.Write;

            renderTargetCount = renderTargetViews.Length;
            renderTargetViews.CopyTo(renderTargets);  // TODO: Should we clear the other entries?

            SetRenderTargetsImpl(depthStencilBuffer, renderTargetViews);
        }


        /// <summary>
        ///   Binds a Depth-Stencil Buffer and one or more Render Targets atomically to the output-merger stage,
        ///   setting also the viewport according to their dimensions.
        /// </summary>
        /// <param name="depthStencilView">
        ///   A view of the Depth-Stencil Buffer to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Depth-Stencil Buffer.
        /// </param>
        /// <param name="renderTargetViews">
        ///   The set of Render Targets to bind.
        ///   Specify an empty collection to unbind the currently bound Render Targets.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="renderTargetViews"/> contains too many Render Targets to set.
        /// </exception>
        private void SetRenderTargetsAndViewportImpl(Texture depthStencilView, ReadOnlySpan<Texture> renderTargetViews)
        {
            if (depthStencilView is not null)
            {
                SetViewport(new Viewport(x: 0, y: 0, depthStencilView.ViewWidth, depthStencilView.ViewHeight));
            }
            else if (!renderTargetViews.IsEmpty)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(renderTargetViews.Length, MaxRenderTargetCount);

                // Setup the viewport from the first Render Target View
                var rtv = renderTargetViews[0];
                SetViewport(new Viewport(x: 0, y: 0, rtv.ViewWidth, rtv.ViewHeight));
            }

            SetRenderTargetsImpl(depthStencilView, renderTargetViews);
        }

        /// <summary>
        ///   Binds a Depth-Stencil Buffer and a set of Render Targets to the output-merger stage.
        /// </summary>
        /// <param name="depthStencilView">
        ///   A view of the Depth-Stencil Buffer to bind.
        ///   Specify <see langword="null"/> to unbind the currently bound Depth-Stencil Buffer.
        /// </param>
        /// <param name="renderTargetViews">
        ///   The set of Render Targets to bind.
        ///   Specify an empty collection to unbind the currently bound Render Targets.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="renderTargetViews"/> contains too many Render Targets to set.
        /// </exception>
        private partial void SetRenderTargetsImpl(Texture depthStencilView, ReadOnlySpan<Texture> renderTargetViews);

        #endregion

        /// <summary>
        ///   Resets a Command List back to its initial state as if a new Command List was just created.
        /// </summary>
        public unsafe partial void Reset();

        /// <summary>
        ///   Closes and executes the Command List.
        /// </summary>
        /// <returns>
        ///   The sync point of the execution: once it is completed, the GPU has run the commands recorded until now.
        /// </returns>
        public partial GpuSyncPoint Flush();

        /// <summary>
        ///   Indicates that recording to the Command List has finished.
        /// </summary>
        /// <returns>
        ///   A <see cref="CompiledCommandList"/> representing the frozen list of recorded commands
        ///   that can be executed at a later time.
        /// </returns>
        public partial CompiledCommandList Close();

        /// <summary>
        ///   Clears and restores the state of the Graphics Device.
        /// </summary>
        public void ClearState()
        {
            ClearStateImpl();

            DepthStencilAccess = DepthStencilAccess.Write;

            // Setup empty viewports
            Array.Clear(viewports);

            // Setup empty scissors
            scissorsDirty = true;
            Array.Clear(scissors);

            // Setup the default Render Target and Depth-Stencil Buffer
            var deviceDepthStencilBuffer = GraphicsDevice.Presenter?.DepthStencilBuffer;
            var deviceBackBuffer = GraphicsDevice.Presenter?.BackBuffer;
            SetRenderTargetAndViewport(deviceDepthStencilBuffer, deviceBackBuffer);
        }

        /// <summary>
        ///   Platform-specific implementation that clears and restores the state of the Graphics Device.
        /// </summary>
        private partial void ClearStateImpl();


        // TODO GRAPHICS REFACTOR what should we do with this?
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
        /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   <paramref name="resource"/> is a <see cref="Texture"/>, but its <see cref="Texture.Dimension"/> is not one of the supported types.
        /// </exception>
        /// <exception cref="InvalidOperationException"><paramref name="resource"/> is of an unknown type and cannot be updated.</exception>
        /// <inheritdoc cref="UpdateSubResource(GraphicsResource, int, ReadOnlySpan{byte}, ResourceRegion)" path="/remarks" />
        internal unsafe partial void UpdateSubResource(GraphicsResource resource, int subResourceIndex, DataBox sourceData, ResourceRegion region);

        /// <summary>
        ///   Gets the region that covers a whole sub-resource of a Graphics Resource.
        /// </summary>
        private static ResourceRegion GetWholeSubResourceRegion(GraphicsResource resource, int subResourceIndex)
        {
            if (resource is Texture texture)
            {
                var mipLevel = subResourceIndex % texture.MipLevelCount;

                var width = Texture.CalculateMipSize(texture.Width, mipLevel);
                var height = Texture.CalculateMipSize(texture.Height, mipLevel);
                var depth = Texture.CalculateMipSize(texture.Depth, mipLevel);

                return new ResourceRegion(left: 0, top: 0, front: 0, width, height, depth);
            }

            if (resource is Buffer buffer)
                return new ResourceRegion(left: 0, top: 0, front: 0, buffer.SizeInBytes, bottom: 1, back: 1);

            throw new InvalidOperationException("Unknown resource type");
        }

        /// <summary>
        ///   Gets the pitches of texture data that holds the rows and slices of <paramref name="region"/> packed one after the other.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="lengthInBytes"/> is smaller than the region.</exception>
        private static void GetPackedPitches(Texture texture, ResourceRegion region, int lengthInBytes, out int rowPitch, out int slicePitch)
        {
            var format = texture.Format;
            rowPitch = (region.Right - region.Left + format.BlockWidth - 1) / format.BlockWidth * format.BlockSize;
            slicePitch = rowPitch * ((region.Bottom - region.Top + format.BlockHeight - 1) / format.BlockHeight);
            var requiredLength = slicePitch * (region.Back - region.Front);

            if (lengthInBytes < requiredLength)
                throw new ArgumentException($"The source data ({lengthInBytes} bytes) is smaller than the region ({requiredLength} bytes).", "sourceData");
        }

        /// <summary>
        ///   Describes the data of a span: the whole span for a Buffer, packed rows and slices of <paramref name="region"/> for a Texture.
        /// </summary>
        private static DataBox GetSpanDataBox(GraphicsResource resource, nint dataPointer, int lengthInBytes, ResourceRegion region)
        {
            if (resource is not Texture texture)
                return new DataBox(dataPointer, lengthInBytes, 0);

            GetPackedPitches(texture, region, lengthInBytes, out var rowPitch, out var slicePitch);
            return new DataBox(dataPointer, rowPitch, slicePitch);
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
        public unsafe partial MappedResource MapSubResource(GraphicsResource resource, int subResourceIndex, MapMode mapMode, bool doNotWait = false, int offsetInBytes = 0, int lengthInBytes = 0);

        // TODO GRAPHICS REFACTOR what should we do with this?
        /// <summary>
        ///   Unmaps a sub-resource of a Graphics Resource, which was previously mapped to CPU memory with <see cref="MapSubResource"/>,
        ///   and in the process re-enables the GPU access to that sub-resource.
        /// </summary>
        /// <param name="mappedResource">
        ///   A <see cref="MappedResource"/> structure identifying the sub-resource to unmap.
        /// </param>
        public unsafe partial void UnmapSubResource(MappedResource mappedResource);

        /// <summary>
        ///   Submits the Command List when it records a GPU write of the resource, so that the CPU can wait for that write.
        /// </summary>
        internal void SubmitWritesOf(GraphicsResource resource)
        {
#if STRIDE_GRAPHICS_API_DIRECT3D11
            // The immediate context records every copy: a copy not signaled yet is in it
            if (resource.UpdatingRecording != 0)
                Flush();
#elif STRIDE_GRAPHICS_API_DIRECT3D12 || STRIDE_GRAPHICS_API_VULKAN
            if (resource.UpdatingRecording == currentCommandList.RecordingId)
                FlushInternal(wait: false);
#endif
        }

        /// <summary>
        ///   Copies a subresource of a Texture, or a box of texels of one, into a Buffer at an offset.
        /// </summary>
        /// <param name="texture">The Texture to copy from. Not a multi-sampled one, or a depth-stencil one with a stencil.</param>
        /// <param name="subresource">
        ///   The index of the subresource of the whole Texture (the parent of a View): <c>arraySlice * MipLevelCount + mipLevel</c>.
        /// </param>
        /// <param name="buffer">The Buffer to copy into.</param>
        /// <param name="bufferOffset">
        ///   Where the texels start in <paramref name="buffer"/>: an offset the graphics API accepts for the format, such as
        ///   the <see cref="TextureFootprint.Offset"/> of <see cref="Texture.GetCopyableFootprint(int, long)"/> or a multiple of
        ///   <see cref="GraphicsDeviceFeatures.TextureCopyPlacementAlignment"/>.
        /// </param>
        /// <param name="region">The box of texels of the subresource to copy, or <see langword="null"/> for the whole subresource.</param>
        /// <returns>
        ///   Where the texels go in <paramref name="buffer"/>: the footprint <see cref="Texture.GetCopyableFootprint(int, long)"/>
        ///   or <see cref="Texture.GetCopyableFootprint(int, ResourceRegion, long)"/> gives at <paramref name="bufferOffset"/>.
        /// </returns>
        /// <remarks>
        ///   The CPU can read a <see cref="CpuAccess.Read"/> Buffer once the submission of the Command List completed.
        ///   Direct3D 11 can't copy a Texture into a Buffer: there the Buffer must be <see cref="CpuAccess.Read"/>, and its
        ///   next CPU access or copy waits for this copy.
        /// </remarks>
        /// <exception cref="ArgumentException">
        ///   <paramref name="bufferOffset"/> is not one the graphics API accepts for the format, or the texels don't fit in
        ///   <paramref name="buffer"/>.
        /// </exception>
        /// <exception cref="NotSupportedException">
        ///   <paramref name="texture"/> is a multi-sampled Texture or a depth-stencil one with a stencil, or the device can't copy into
        ///   <paramref name="buffer"/> (Direct3D 11 with a Buffer that is not <see cref="CpuAccess.Read"/>), or Direct3D 11 with a
        ///   <paramref name="region"/> of a depth-stencil Texture.
        /// </exception>
        public TextureFootprint CopyTextureToBuffer(Texture texture, int subresource, Buffer buffer, long bufferOffset, ResourceRegion? region = null)
        {
            var footprint = CheckTextureBufferCopy(texture, subresource, buffer, bufferOffset, region);
            RecordDebugCounter(DebugCounterKind.Copy);
            CopyTextureToBufferImpl(texture.RootTexture, subresource, buffer, footprint, region);
            return footprint;
        }

        /// <summary>
        ///   Copies the texels of a subresource of a Texture, or of a box of texels of one, from a Buffer at an offset.
        /// </summary>
        /// <param name="buffer">
        ///   The Buffer to copy from. Not a <see cref="CpuAccess.Read"/> one: the GPU only ever copies into those.
        /// </param>
        /// <param name="bufferOffset">
        ///   Where the texels start in <paramref name="buffer"/>, laid out as the footprint
        ///   <see cref="Texture.GetCopyableFootprint(int, long)"/> or <see cref="Texture.GetCopyableFootprint(int, ResourceRegion, long)"/>
        ///   gives at that offset: an offset the graphics API accepts for the format.
        /// </param>
        /// <param name="texture">The Texture to copy into. Not a multi-sampled one, or a depth-stencil one with a stencil.</param>
        /// <param name="subresource">
        ///   The index of the subresource of the whole Texture (the parent of a View): <c>arraySlice * MipLevelCount + mipLevel</c>.
        /// </param>
        /// <param name="region">The box of texels of the subresource to write, or <see langword="null"/> for the whole subresource.</param>
        /// <returns>Where the texels were read in <paramref name="buffer"/>.</returns>
        /// <remarks>
        ///   <para>
        ///     The direct path for Texture updates every frame, of whole subresources or of boxes such as the glyphs of an atlas:
        ///     allocate <see cref="AllocateTransient"/> memory with an alignment of <see cref="GraphicsDeviceFeatures.TextureCopyPlacementAlignment"/>,
        ///     write the texels at the footprint <see cref="Texture.GetCopyableFootprint(int, ResourceRegion, long)"/> gives at
        ///     the offset of the allocation, then copy. No other copy happens on Direct3D 12 and Vulkan.
        ///   </para>
        ///   <para>
        ///     Direct3D 11 can't copy a Buffer into a Texture. There <see cref="AllocateTransient"/> memory, still on the CPU,
        ///     goes in with UpdateSubresource, and another Buffer throws <see cref="NotSupportedException"/>: its bytes would
        ///     reach the CPU only once the GPU has run all the work before. A depth-stencil Texture goes through a staging
        ///     Texture there, and that copy blocks until the GPU has run the work before on the Texture.
        ///   </para>
        /// </remarks>
        /// <exception cref="ArgumentException">
        ///   <paramref name="buffer"/> is <see cref="CpuAccess.Read"/>, or <paramref name="bufferOffset"/> is not one the graphics
        ///   API accepts for the format, or the texels don't fit in <paramref name="buffer"/>.
        /// </exception>
        /// <exception cref="NotSupportedException">
        ///   <paramref name="texture"/> is a multi-sampled Texture or a depth-stencil one with a stencil, or Direct3D 11 with a
        ///   <paramref name="region"/> of a depth-stencil Texture, or with a <paramref name="buffer"/> that is not
        ///   <see cref="AllocateTransient"/> memory.
        /// </exception>
        public TextureFootprint CopyBufferToTexture(Buffer buffer, long bufferOffset, Texture texture, int subresource, ResourceRegion? region = null)
        {
            var footprint = CheckTextureBufferCopy(texture, subresource, buffer, bufferOffset, region);
            if (buffer.CpuAccess == CpuAccess.Read)
                throw new ArgumentException("A Read Buffer is only a copy destination: Direct3D 12 can't read a read-back heap on the GPU.", nameof(buffer));

            RecordDebugCounter(DebugCounterKind.Copy);
            CopyBufferToTextureImpl(buffer, footprint, texture.RootTexture, subresource, region);
            return footprint;
        }

        // Checks a copy between a Texture and a Buffer, and gives the footprint of the texels in the Buffer
        private static TextureFootprint CheckTextureBufferCopy(Texture texture, int subresource, Buffer buffer, long bufferOffset, ResourceRegion? region)
        {
            ArgumentNullException.ThrowIfNull(texture);
            ArgumentNullException.ThrowIfNull(buffer);

            var root = texture.RootTexture;
            if (root.IsMultiSampled)
                throw new NotSupportedException("A multi-sampled Texture can't be copied to or from a Buffer: resolve it into a Texture that is not multi-sampled first (CommandList.CopyMultisample).");
            if (root.IsDepthStencil && root.Format is PixelFormat.D24_UNorm_S8_UInt or PixelFormat.D32_Float_S8X24_UInt or PixelFormat.R24G8_Typeless or PixelFormat.R32G8X24_Typeless)
                throw new NotSupportedException("Copies between Buffers and depth-stencil Textures with a stencil are not supported yet: a depth-only format (D16_UNorm, D32_Float) is.");

            var footprint = region is ResourceRegion box ? root.GetCopyableFootprint(subresource, box, bufferOffset) : root.GetCopyableFootprint(subresource, bufferOffset);
            if (footprint.Offset != bufferOffset)
                throw new ArgumentException($"The texels of a {root.Format} Texture start at an offset the graphics API accepts, such as {footprint.Offset} (see GraphicsDeviceFeatures.TextureCopyPlacementAlignment).", nameof(bufferOffset));
            if (footprint.Offset + footprint.Size > buffer.SizeInBytes)
                throw new ArgumentException($"The texels end at byte {footprint.Offset + footprint.Size}, past the end of the Buffer ({buffer.SizeInBytes} bytes).", nameof(buffer));
            return footprint;
        }

        private partial void CopyTextureToBufferImpl(Texture texture, int subresource, Buffer buffer, TextureFootprint footprint, ResourceRegion? region);

        /// <summary>
        ///   Gets a box of texels on whole blocks of a block-compressed format, as Direct3D counts the boxes of a mip-level
        ///   whose size is not on blocks.
        /// </summary>
        internal static ResourceRegion ToBlocks(ResourceRegion region, PixelFormat format)
        {
            if (!format.IsCompressed)
                return region;

            region.Right = (region.Right + format.BlockWidth - 1) / format.BlockWidth * format.BlockWidth;
            region.Bottom = (region.Bottom + format.BlockHeight - 1) / format.BlockHeight * format.BlockHeight;
            return region;
        }

        private partial void CopyBufferToTextureImpl(Buffer buffer, TextureFootprint footprint, Texture texture, int subresource, ResourceRegion? region);

        /// <summary>
        ///   Copies a range of bytes from a Buffer to another one, or within one Buffer.
        /// </summary>
        /// <param name="source">The Buffer to copy from. Not a <see cref="CpuAccess.Read"/> one: the GPU only ever copies into those.</param>
        /// <param name="sourceOffset">The offset of the first byte to copy in <paramref name="source"/>.</param>
        /// <param name="destination">The Buffer to copy into.</param>
        /// <param name="destinationOffset">The offset in <paramref name="destination"/> the first byte goes to.</param>
        /// <param name="size">The number of bytes to copy.</param>
        /// <remarks>
        ///   The CPU can read a <see cref="CpuAccess.Read"/> <paramref name="destination"/> once the submission of the
        ///   Command List completed. Within one Buffer, the two ranges must not overlap.
        /// </remarks>
        /// <exception cref="ArgumentException">
        ///   <paramref name="source"/> is <see cref="CpuAccess.Read"/>, or a range is outside its Buffer.
        /// </exception>
        public void CopyBuffer(Buffer source, long sourceOffset, Buffer destination, long destinationOffset, long size)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            if (source.CpuAccess == CpuAccess.Read)
                throw new ArgumentException("A Read Buffer is only a copy destination: Direct3D 12 can't read a read-back heap on the GPU.", nameof(source));
            if (sourceOffset < 0 || size < 0 || sourceOffset + size > source.SizeInBytes)
                throw new ArgumentException($"Bytes {sourceOffset} to {sourceOffset + size} are not all in the source Buffer ({source.SizeInBytes} bytes).", nameof(sourceOffset));
            if (destinationOffset < 0 || destinationOffset + size > destination.SizeInBytes)
                throw new ArgumentException($"Bytes {destinationOffset} to {destinationOffset + size} are not all in the destination Buffer ({destination.SizeInBytes} bytes).", nameof(destinationOffset));
            if (size == 0)
                return;

            RecordDebugCounter(DebugCounterKind.Copy);
            CopyBufferImpl(source, sourceOffset, destination, destinationOffset, size);
        }

        /// <summary>
        ///   Copies texels from a subresource of a Texture to a subresource of another one, or of the same one.
        /// </summary>
        /// <param name="source">The Texture to copy from.</param>
        /// <param name="sourceSubresource">
        ///   The index of the subresource of the whole <paramref name="source"/> (the parent of a View):
        ///   <c>arraySlice * MipLevelCount + mipLevel</c>.
        /// </param>
        /// <param name="sourceRegion">
        ///   The box of texels to copy, or <see langword="null"/> for the whole subresource. A block-compressed format copies
        ///   whole blocks.
        /// </param>
        /// <param name="destination">The Texture to copy into.</param>
        /// <param name="destinationSubresource">The index of the subresource of the whole <paramref name="destination"/>.</param>
        /// <param name="dstX">The X coordinate, in texels, the box goes to in the destination subresource.</param>
        /// <param name="dstY">The Y coordinate, in texels, the box goes to.</param>
        /// <param name="dstZ">The Z coordinate, in texels, the box goes to.</param>
        /// <remarks>
        ///   The two Textures have the same format, or formats of the same group (such as <see cref="PixelFormat.R8G8B8A8_UNorm"/>
        ///   and <see cref="PixelFormat.R8G8B8A8_UNorm_SRgb"/>), and the same multi-sample count.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">A subresource is not one of its Texture.</exception>
        public void CopyTexture(Texture source, int sourceSubresource, ResourceRegion? sourceRegion, Texture destination, int destinationSubresource, int dstX = 0, int dstY = 0, int dstZ = 0)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            var sourceRoot = source.RootTexture;
            var destinationRoot = destination.RootTexture;
            if ((uint) sourceSubresource >= (uint) (sourceRoot.MipLevelCount * sourceRoot.ArraySize))
                throw new ArgumentOutOfRangeException(nameof(sourceSubresource));
            if ((uint) destinationSubresource >= (uint) (destinationRoot.MipLevelCount * destinationRoot.ArraySize))
                throw new ArgumentOutOfRangeException(nameof(destinationSubresource));

            RecordDebugCounter(DebugCounterKind.Copy);
            CopyTextureImpl(sourceRoot, sourceSubresource, sourceRegion, destinationRoot, destinationSubresource, dstX, dstY, dstZ);
        }

        /// <summary>
        ///   Copies all of a Graphics Resource into another one: every subresource of a Texture (of the whole Texture, for a
        ///   View), or the bytes of a Buffer.
        /// </summary>
        /// <param name="source">The Graphics Resource to copy from.</param>
        /// <param name="destination">The Graphics Resource to copy into, of the same type, size and format group.</param>
        /// <remarks>
        ///   A Texture goes in one copy of the whole resource; a Buffer as with <see cref="CopyBuffer"/>.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        ///   One is a Texture and the other a Buffer, or the two Textures differ in size, mip-levels or array size.
        /// </exception>
        public void Copy(GraphicsResource source, GraphicsResource destination)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            RecordDebugCounter(DebugCounterKind.Copy);

            if (source is Texture sourceTexture && destination is Texture destinationTexture)
            {
                var sourceRoot = sourceTexture.RootTexture;
                var destinationRoot = destinationTexture.RootTexture;
                if (sourceRoot.Width != destinationRoot.Width || sourceRoot.Height != destinationRoot.Height || sourceRoot.Depth != destinationRoot.Depth ||
                    sourceRoot.ArraySize != destinationRoot.ArraySize || sourceRoot.MipLevelCount != destinationRoot.MipLevelCount)
                    throw new InvalidOperationException("The two Textures differ in size, mip-levels or array size.");

                CopyWholeTextureImpl(sourceRoot, destinationRoot);
            }
            else if (source is Buffer sourceBuffer && destination is Buffer destinationBuffer)
            {
                CopyBufferImpl(sourceBuffer, sourceOffset: 0, destinationBuffer, destinationOffset: 0, sourceBuffer.SizeInBytes);
            }
            else throw new InvalidOperationException($"Cannot copy data between GraphicsResources of types [{source.GetType()}] and [{destination.GetType()}].");
        }

        /// <summary>
        ///   Copies a region of a subresource into a subresource of another Graphics Resource of the same type, or of the same one.
        /// </summary>
        /// <param name="source">The Graphics Resource to copy from.</param>
        /// <param name="sourceSubResourceIndex">The subresource of <paramref name="source"/> to copy from; 0 for a Buffer.</param>
        /// <param name="sourceRegion">
        ///   The region to copy, or <see langword="null"/> for the whole subresource: a box of texels for a Texture; for a
        ///   Buffer, its <see cref="ResourceRegion.Left"/> and <see cref="ResourceRegion.Right"/> are bytes.
        /// </param>
        /// <param name="destination">The Graphics Resource to copy into.</param>
        /// <param name="destinationSubResourceIndex">The subresource of <paramref name="destination"/> to copy into; 0 for a Buffer.</param>
        /// <param name="dstX">Where the region goes in the destination: the X coordinate in texels, or the offset in bytes for a Buffer.</param>
        /// <param name="dstY">The Y coordinate the region goes to, in texels.</param>
        /// <param name="dstZ">The Z coordinate the region goes to, in texels.</param>
        /// <remarks>
        ///   It copies with <see cref="CopyTexture"/> or <see cref="CopyBuffer"/>, which take texel boxes and byte ranges
        ///   without the mixed coordinates of a Buffer region.
        /// </remarks>
        /// <exception cref="InvalidOperationException">One is a Texture and the other a Buffer.</exception>
        public void CopyRegion(GraphicsResource source, int sourceSubResourceIndex, ResourceRegion? sourceRegion,
                               GraphicsResource destination, int destinationSubResourceIndex, int dstX = 0, int dstY = 0, int dstZ = 0)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            RecordDebugCounter(DebugCounterKind.Copy);

            if (source is Texture sourceTexture && destination is Texture destinationTexture)
            {
                CopyTextureImpl(sourceTexture.RootTexture, sourceSubResourceIndex, sourceRegion, destinationTexture.RootTexture, destinationSubResourceIndex, dstX, dstY, dstZ);
            }
            else if (source is Buffer sourceBuffer && destination is Buffer destinationBuffer)
            {
                var sourceOffset = sourceRegion?.Left ?? 0;
                var size = sourceRegion is { } region ? region.Right - region.Left : sourceBuffer.SizeInBytes;
                CopyBufferImpl(sourceBuffer, sourceOffset, destinationBuffer, dstX, size);
            }
            else throw new InvalidOperationException("Cannot copy data between Buffers and Textures.");
        }

        private partial void CopyBufferImpl(Buffer source, long sourceOffset, Buffer destination, long destinationOffset, long size);

        private partial void CopyTextureImpl(Texture source, int sourceSubresource, ResourceRegion? sourceRegion, Texture destination, int destinationSubresource, int x, int y, int z);

        /// <summary>
        ///   Copies every subresource of a Texture into another one of the same size, mip-levels, array size and format group,
        ///   as one copy of the whole resource. Both are whole Textures, not Views.
        /// </summary>
        private partial void CopyWholeTextureImpl(Texture source, Texture destination);

        /// <summary>
        ///   Inserts a barrier that transitions a Graphics Resource to the layout matching a <see cref="GraphicsResourceState"/>.
        /// </summary>
        /// <param name="resource">The Graphics Resource to transition.</param>
        /// <param name="newState">
        ///   The new state of <paramref name="resource"/>. A state with no matching layout, such as a combination of
        ///   read states, transitions to <see cref="BarrierLayout.Common"/>.
        /// </param>
        [Obsolete("Use the BarrierLayout overload instead.")]
        public void ResourceBarrierTransition(GraphicsResource resource, GraphicsResourceState newState)
        {
            var newLayout = newState switch
            {
                GraphicsResourceState.RenderTarget => BarrierLayout.RenderTarget,
                GraphicsResourceState.UnorderedAccess => BarrierLayout.UnorderedAccess,
                GraphicsResourceState.DepthWrite => BarrierLayout.DepthStencilWrite,
                GraphicsResourceState.DepthRead => BarrierLayout.DepthStencilRead,
                GraphicsResourceState.NonPixelShaderResource or
                GraphicsResourceState.PixelShaderResource or
                GraphicsResourceState.AllShaderResource => BarrierLayout.ShaderResource,
                GraphicsResourceState.IndirectArgument => BarrierLayout.IndirectArgument,
                GraphicsResourceState.CopyDestination => BarrierLayout.CopyDest,
                GraphicsResourceState.CopySource => BarrierLayout.CopySource,
                GraphicsResourceState.ResolveDestination => BarrierLayout.ResolveDest,
                GraphicsResourceState.ResolveSource => BarrierLayout.ResolveSource,
                _ => BarrierLayout.Common
            };
            ResourceBarrierTransition(resource, newLayout);
        }
    }
}
