// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Linq;

using Xunit;

using Stride.Core.Mathematics;
using Stride.Graphics.Regression;
using Stride.Rendering;
using Stride.Shaders;

namespace Stride.Graphics.Tests;

/// <summary>
///   A Descriptor Set of a reused Descriptor Pool reads what it holds, whatever the pool held before: a shader resource slot
///   that holds no view reads as a null view.
/// </summary>
public class TestDescriptorSetNullSlots : GraphicTestGameBase
{
    private const int TargetSize = 4;

    // Buffers read through a shader resource view need Direct3D 11 feature level 10 or more
    public TestDescriptorSetNullSlots()
    {
        GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_11_0;
    }

    [SkippableFact]
    public void SlotNeverSetInAReusedPoolReadsZero()
    {
        SkipIfNoNullViews();
        DrawWithBuffer((device, commandList) => null, new Color(0, 0, 0, 0), resetInSameFrame: false);
    }

    [SkippableFact]
    public void SlotSetToABufferWithoutViewReadsZero()
    {
        SkipIfNoNullViews();
        DrawWithBuffer((device, commandList) => Buffer.Raw.New(device, 4 * sizeof(float)), new Color(0, 0, 0, 0), resetInSameFrame: false);
    }

    // In the same frame, the memory of the released buffer is still there: a view of it would read green
    [SkippableFact]
    public void SlotSetToAReleasedBufferReadsZero()
    {
        SkipIfNoNullViews();
        DrawWithBuffer((device, commandList) =>
        {
            var buffer = Drawer.NewColorBuffer(device, commandList, new Color4(0, 1, 0, 1));
            buffer.Dispose();
            return buffer;
        }, new Color(0, 0, 0, 0), resetInSameFrame: true);
    }

    // The Command List stays open between the two draws, as in the thumbnail generator of Game Studio
    [SkippableFact]
    public void SetAllocatedAfterAPoolResetInTheSameFrameReadsItsBuffer()
    {
        DrawWithBuffer((device, commandList) => Drawer.NewColorBuffer(device, commandList, new Color4(0, 1, 0, 1)), new Color(0, 255, 0, 255), resetInSameFrame: true);
    }

    private static void SkipIfNoNullViews()
    {
        Skip.IfNot(GraphicsDevice.Platform is GraphicsPlatform.Direct3D12, "Only Direct3D 12 fills the slots of a Descriptor Set with null views.");
    }

    /// <summary>
    ///   Draws with a Descriptor Set whose buffer slot reads red, then, in the same frame or in the next one, resets the
    ///   Descriptor Pool as the renderer does and draws with a new set whose slot holds what <paramref name="createSecondBuffer"/>
    ///   returns (nothing when <see langword="null"/>), which must read <paramref name="expected"/>.
    /// </summary>
    private static void DrawWithBuffer(Func<GraphicsDevice, CommandList, Buffer> createSecondBuffer, Color expected, bool resetInSameFrame)
    {
        var game = new TestDescriptorSetNullSlots();
        game.FrameGameSystem.IsUnitTestFeeding = true;

        Drawer drawer = null;

        // The new set takes the same place in the pool as the first one, which held the red buffer
        void DrawSecond()
        {
            using (drawer)
            {
                drawer.Pool.Reset();
                Assert.Equal(expected, drawer.Draw(drawer.Second));
            }
        }

        game.FrameGameSystem.Draw(0, () =>
        {
            drawer = new Drawer(game, createSecondBuffer(game.GraphicsDevice, game.GraphicsContext.CommandList));
            Assert.Equal(Color.Red, drawer.Draw(drawer.Red));

            if (resetInSameFrame)
                DrawSecond();
        });

        if (!resetInSameFrame)
            game.FrameGameSystem.Draw(1, DrawSecond);

        RunGameTest(game);
    }

    /// <summary>
    ///   Draws a quad with <c>SimpleBufferEffect</c>, which outputs the first four floats of its buffer.
    /// </summary>
    private sealed class Drawer : IDisposable
    {
        private readonly GameTestBase game;
        private readonly Texture target;
        private readonly EffectInstance effect;
        private readonly DescriptorSetLayoutBuilder[] builders;
        private readonly DescriptorSetLayout[] layouts;
        private readonly MutablePipelineState pipelineState;

        public Buffer Red { get; }

        public Buffer Second { get; }

        public DescriptorPool Pool { get; }

        public Drawer(GameTestBase game, Buffer second)
        {
            this.game = game;
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            target = Texture.New2D(device, TargetSize, TargetSize, PixelFormat.R8G8B8A8_UNorm, TextureFlags.RenderTarget);
            Red = NewColorBuffer(device, commandList, new Color4(1, 0, 0, 1));
            Second = second;

            effect = new EffectInstance(game.EffectSystem.LoadEffect("SimpleBufferEffect").WaitForResult());
            effect.UpdateEffect(device);
            builders = effect.DescriptorReflection.Layouts.Select(layout => layout.Layout).ToArray();
            layouts = builders.Select(builder => DescriptorSetLayout.New(device, builder)).ToArray();

            var poolTypes = builders
                .SelectMany(builder => builder.Entries)
                .GroupBy(entry => entry.Class)
                .Select(group => new DescriptorTypeCount(group.Key, group.Count()))
                .ToArray();
            Pool = DescriptorPool.New(device, poolTypes);

            commandList.SetRenderTargetAndViewport(null, target);
            pipelineState = new MutablePipelineState(device);
            pipelineState.State.SetDefaults();
            pipelineState.State.RootSignature = effect.RootSignature;
            pipelineState.State.EffectBytecode = effect.Effect.Bytecode;
            pipelineState.State.InputElements = PrimitiveQuad.VertexDeclaration.CreateInputElements();
            pipelineState.State.PrimitiveType = PrimitiveQuad.PrimitiveType;
            pipelineState.State.Output.CaptureState(commandList);
            pipelineState.Update();
        }

        /// <summary>
        ///   Creates a buffer that <c>SimpleBufferEffect</c> draws as <paramref name="color"/>.
        /// </summary>
        public static Buffer NewColorBuffer(GraphicsDevice device, CommandList commandList, Color4 color)
        {
            var buffer = Buffer.Raw.New(device, 4 * sizeof(float), BufferFlags.ShaderResource);
            buffer.SetData(commandList, new[] { color });
            commandList.ResourceBarrierTransition(buffer, BarrierLayout.ShaderResource);
            return buffer;
        }

        /// <summary>
        ///   Draws with new Descriptor Sets whose shader resource slots hold <paramref name="buffer"/>, or nothing,
        ///   and returns the color drawn.
        /// </summary>
        public Color Draw(Buffer buffer)
        {
            var device = game.GraphicsDevice;
            var commandList = game.GraphicsContext.CommandList;

            var descriptorSets = layouts.Select(layout => DescriptorSet.New(device, Pool, layout)).ToArray();
            for (var i = 0; i < builders.Length && buffer is not null; i++)
            {
                for (var slot = 0; slot < builders[i].Entries.Count; slot++)
                {
                    if (builders[i].Entries[slot].Class == EffectParameterClass.ShaderResourceView)
                        descriptorSets[i].SetShaderResourceView(slot, buffer);
                }
            }

            commandList.SetRenderTargetAndViewport(null, target);
            commandList.Clear(target, Color.Blue);
            commandList.SetPipelineState(pipelineState.CurrentState);
            commandList.SetDescriptorSets(0, descriptorSets);
            device.PrimitiveQuad.Draw(commandList);

            var pixels = target.ReadBack<Color>(commandList).Wait();
            Assert.All(pixels, pixel => Assert.Equal(pixels[0], pixel));
            return pixels[0];
        }

        public void Dispose()
        {
            Pool.Dispose();
            effect.Dispose();
            Second?.Dispose();
            Red.Dispose();
            target.Dispose();
        }
    }
}
