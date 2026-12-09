// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using System.Numerics;

namespace Stride.Graphics.Tests;

/// <summary>
///   A hull shader reads its tessellation factor from a Buffer that the GPU has just written.
/// </summary>
/// <remarks>
///   Run with STRIDE_VULKAN_SYNC_VALIDATION=1 to have Vulkan report the hazard when the barriers after the write do not
///   cover the tessellation stages.
/// </remarks>
public class TestTessellationBufferBarrier : GraphicTestGameBase
{
    private const int TargetSize = 4;

    // One patch that covers the whole target
    private static readonly Vector2[] Positions = [new(-1, -1), new(-1, 3), new(3, -1)];

    private static readonly Vector4 PatchColor = new(0.25f, 0.5f, 0.75f, 1.0f);

    [SkippableFact]
    public void HullShaderReadsBufferWrittenByCopy()
    {
        // Metal aborts when MoltenVK creates the pipeline: "maxTessellationFactor must be >= 1 and <= 64"
        Skip.If(IsIOSSimulator, "The iOS simulator has no tessellation.");

        PerformTest(game =>
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            using var target = Texture.New2D(device, TargetSize, TargetSize, PixelFormat.R32G32B32A32_Float, TextureFlags.RenderTarget);
            using var vertexBuffer = Buffer.Vertex.New(device, Positions);
            // A factor of 0 culls the patch: the target stays black unless the hull shader reads the 1 written below
            using var tessFactor = Buffer.Structured.New(device, new[] { 0.0f });

            var effect = new EffectInstance(game.EffectSystem.LoadEffect("TessellationBufferTestShader").WaitForResult());
            effect.Parameters.Set(TessellationBufferTestShaderKeys.TessFactor, tessFactor);
            effect.Parameters.Set(TessellationBufferTestShaderKeys.Color, PatchColor);
            effect.UpdateEffect(device);

            var pipelineState = new MutablePipelineState(device);
            pipelineState.State.SetDefaults();
            pipelineState.State.RootSignature = effect.RootSignature;
            pipelineState.State.EffectBytecode = effect.Effect.Bytecode;
            pipelineState.State.RasterizerState = RasterizerStates.CullNone;
            pipelineState.State.PrimitiveType = PrimitiveType.PatchList.ControlPointCount(3);
            pipelineState.State.InputElements =
            [
                new InputElementDescription { SemanticName = "POSITION", Format = PixelFormat.R32G32_Float },
            ];

            commandList.Clear(target, Color4.Black);
            // A copy in the command list, which the draw must wait for
            tessFactor.SetData(commandList, new[] { 1.0f });
            commandList.ResourceBarrierTransition(tessFactor, BarrierLayout.ShaderResource);
            commandList.SetRenderTargetAndViewport(null, target);
            pipelineState.State.Output.CaptureState(commandList);
            pipelineState.Update();

            commandList.SetPipelineState(pipelineState.CurrentState);
            commandList.SetVertexBuffer(0, vertexBuffer, 0, 8);
            effect.Apply(game.GraphicsContext);

            commandList.Draw(Positions.Length);

            var pixels = target.ReadBack<Vector4>(commandList).Wait();
            Assert.All(pixels, pixel => Assert.Equal(PatchColor, pixel));
        });
    }
}
