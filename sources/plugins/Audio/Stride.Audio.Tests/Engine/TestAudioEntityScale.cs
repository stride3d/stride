// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Games;
using Stride.Rendering;
using Xunit;
using System.Numerics;

namespace Stride.Audio.Tests.Engine
{
    /// <summary>
    /// A listener or an emitter follows the position and the rotation of its entity, never its scale.
    /// With a scale of zero on an axis, it keeps the orientation it had.
    /// </summary>
    public class TestAudioEntityScale
    {
        private static readonly Vector3[] ZeroScales = [new Vector3(1, 1, 0), new Vector3(1, 0, 1), Vector3.Zero];

        private TimeSpan total;

        private void DrawFrame(Game game, SceneInstance scene)
        {
            total += TimeSpan.FromSeconds(1);
            var context = RenderContext.GetShared(game.Services);
            context.Time = new GameTime(total, TimeSpan.FromSeconds(1));
            scene.Draw(context);
        }

        [Fact]
        public void ListenerIgnoresTheScale()
        {
            TestUtilities.CreateAndRunGame(ListenerIgnoresTheScaleImpl, TestUtilities.ExitGame);
        }

        private void ListenerIgnoresTheScaleImpl(Game game)
        {
            var component = new AudioListenerComponent();
            var entity = new Entity { component };
            entity.Transform.Scale = Vector3.Zero;
            var scene = new SceneInstance(game.Services, new Scene { Entities = { entity } });
            var listener = component.Listener;

            CheckTransform(game, scene, entity, () => (listener.Position, listener.Forward, listener.Up, listener.WorldTransform));
        }

        [Fact]
        public void EmitterIgnoresTheScale()
        {
            TestUtilities.CreateAndRunGame(EmitterIgnoresTheScaleImpl, TestUtilities.ExitGame);
        }

        private void EmitterIgnoresTheScaleImpl(Game game)
        {
            var component = new AudioEmitterComponent();
            var entity = new Entity { component };
            entity.Transform.Scale = Vector3.Zero;
            var scene = new SceneInstance(game.Services, new Scene());
            var probe = new EmitterProbe();
            scene.Processors.Add(probe);
            scene.RootScene.Entities.Add(entity);
            var emitter = probe.GetEmitter(component);

            CheckTransform(game, scene, entity, () => (emitter.Position, emitter.Forward, emitter.Up, emitter.WorldTransform));
        }

        private void CheckTransform(Game game, SceneInstance scene, Entity entity, Func<(Vector3 Position, Vector3 Forward, Vector3 Up, Matrix4x4 WorldTransform)> read)
        {
            // An entity that never had a scale leaves the default orientation.
            DrawFrame(game, scene);
            AssertNear(new Vector3(0, 0, 1), read().Forward);
            AssertNear(new Vector3(0, 1, 0), read().Up);
            AssertNear(Matrix4x4.Identity, read().WorldTransform);

            // A quarter turn around X: forward points down and up points forward.
            var quarterTurnX = Matrix4x4.CreateRotationX(MathUtil.PiOverTwo);
            entity.Transform.Scale = Vector3.One;
            entity.Transform.Rotation = Quaternion.CreateRotationX(MathUtil.PiOverTwo);
            DrawFrame(game, scene);
            AssertNear(new Vector3(0, -1, 0), read().Forward);
            AssertNear(new Vector3(0, 0, 1), read().Up);
            AssertNear(quarterTurnX, read().WorldTransform);

            // The entity turns and moves while an axis has no scale: only the position follows.
            entity.Transform.Rotation = Quaternion.CreateRotationY(MathUtil.PiOverTwo);
            for (var i = 0; i < ZeroScales.Length; i++)
            {
                var position = new Vector3(i + 1, 0, 0);
                entity.Transform.Scale = ZeroScales[i];
                entity.Transform.Position = position;
                DrawFrame(game, scene);
                Assert.Equal(position, read().Position);
                AssertNear(new Vector3(0, -1, 0), read().Forward);
                AssertNear(new Vector3(0, 0, 1), read().Up);
                AssertNear(quarterTurnX * Matrix4x4.CreateTranslation(position), read().WorldTransform);
            }

            // With a scale again, the orientation follows the rotation: a quarter turn around Y brings forward to X.
            // The scale itself stays out of the transform.
            entity.Transform.Scale = new Vector3(2);
            DrawFrame(game, scene);
            AssertNear(new Vector3(1, 0, 0), read().Forward);
            AssertNear(new Vector3(0, 1, 0), read().Up);
            AssertNear(Matrix4x4.CreateRotationY(MathUtil.PiOverTwo) * Matrix4x4.CreateTranslation(entity.Transform.Position), read().WorldTransform);
        }

        private static void AssertNear(Vector3 expected, Vector3 actual)
        {
            Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"Expected {expected}, was {actual}");
        }

        private static void AssertNear(Matrix4x4 expected, Matrix4x4 actual)
        {
            for (var i = 0; i < 16; i++)
                Assert.True(MathF.Abs(expected[i / 4, i % 4] - actual[i / 4, i % 4]) < 1e-4f, $"Expected {expected}, was {actual}");
        }

        /// <summary>
        /// Gives the test access to the <see cref="AudioEmitter"/> the processor keeps for a component.
        /// </summary>
        private class EmitterProbe : AudioEmitterProcessor
        {
            public AudioEmitter GetEmitter(AudioEmitterComponent component) => ComponentDatas[component].AudioEmitter;
        }
    }
}
