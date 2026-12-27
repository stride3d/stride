// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Compositing;

namespace Stride.Engine.Tests;

/// <summary>
/// Draws a render stage which uses the picking shader, as the picking renderer of the editor does, and keeps the pixels.
/// </summary>
internal sealed class TestPickingRenderer : SceneRendererBase
{
    public const int Size = 256;

    public RenderStage RenderStage;

    /// <summary>
    /// The model component ID plus the instance ID / 1024, and the mesh and material ID, of each pixel.
    /// </summary>
    public Vector2[] Pixels;

    protected override void CollectCore(RenderContext context)
    {
        base.CollectCore(context);
        RenderStage.Output = new RenderOutputDescription(PixelFormat.R32G32_Float, PixelFormat.D32_Float);
        context.RenderView.RenderStages.Add(RenderStage);
    }

    protected override void DrawCore(RenderContext context, RenderDrawContext drawContext)
    {
        var renderTarget = PushScopedResource(context.Allocator.GetTemporaryTexture2D(Size, Size, PixelFormat.R32G32_Float));
        var depthStencil = PushScopedResource(context.Allocator.GetTemporaryTexture2D(Size, Size, PixelFormat.D32_Float, TextureFlags.DepthStencil));

        using (drawContext.PushRenderTargetsAndRestore())
        {
            drawContext.CommandList.ResourceBarrierTransition(renderTarget, BarrierLayout.RenderTarget);
            drawContext.CommandList.ResourceBarrierTransition(depthStencil, BarrierLayout.DepthStencilWrite);
            drawContext.CommandList.Clear(renderTarget, Color.Transparent);
            drawContext.CommandList.Clear(depthStencil, DepthStencilClearOptions.DepthBuffer);
            drawContext.CommandList.SetRenderTargetAndViewport(depthStencil, renderTarget);
            context.RenderSystem.Draw(drawContext, context.RenderView, RenderStage);
        }

        Pixels = renderTarget.ReadBack<Vector2>(drawContext.CommandList).Wait();
    }
}

/// <summary>
/// Writes the ID which the picking shader adds the instance ID to.
/// </summary>
internal sealed class TestPickingRenderFeature : SubRenderFeature
{
    public const float ComponentId = 5;

    private ConstantBufferOffsetReference pickingData;

    protected override void InitializeCore()
    {
        pickingData = ((RootEffectRenderFeature)RootRenderFeature).CreateDrawCBufferOffsetSlot(PickingShaderKeys.PickingData.Name);
    }

    public override void Prepare(RenderDrawContext context)
    {
        foreach (var renderNode in ((RootEffectRenderFeature)RootRenderFeature).RenderNodes)
        {
            var perDrawLayout = renderNode.RenderEffect.Reflection?.PerDrawLayout;
            if (perDrawLayout == null)
                continue;

            var offset = perDrawLayout.GetConstantBufferOffset(pickingData);
            if (offset == -1)
                continue;

            Marshal.StructureToPtr(new Vector2(ComponentId, 0), IntPtr.Add(renderNode.Resources.ConstantBuffer.Data, offset), false);
        }
    }
}
