// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Games;
using Stride.Rendering;
using Xunit;

namespace Stride.Audio.Tests.Engine
{
    /// <summary>
    /// A listener or an emitter whose entity has a scale of zero on an axis keeps the orientation it had, and still follows the position.
    /// </summary>
    public class TestAudioZeroScale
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
        public void ListenerKeepsItsOrientation()
        {
            TestUtilities.CreateAndRunGame(ListenerKeepsItsOrientationImpl, TestUtilities.ExitGame);
        }

        private void ListenerKeepsItsOrientationImpl(Game game)
        {
            var component = new AudioListenerComponent();
            var entity = new Entity { component };
            var scene = new SceneInstance(game.Services, new Scene { Entities = { entity } });
            var listener = component.Listener;

            CheckOrientation(game, scene, entity, () => (listener.Position, listener.Forward, listener.Up));
        }

        [Fact]
        public void EmitterKeepsItsOrientation()
        {
            TestUtilities.CreateAndRunGame(EmitterKeepsItsOrientationImpl, TestUtilities.ExitGame);
        }

        private void EmitterKeepsItsOrientationImpl(Game game)
        {
            var component = new AudioEmitterComponent();
            var entity = new Entity { component };
            var scene = new SceneInstance(game.Services, new Scene());
            var probe = new EmitterProbe();
            scene.Processors.Add(probe);
            scene.RootScene.Entities.Add(entity);
            var emitter = probe.GetEmitter(component);

            CheckOrientation(game, scene, entity, () => (emitter.Position, emitter.Forward, emitter.Up));
        }

        private void CheckOrientation(Game game, SceneInstance scene, Entity entity, Func<(Vector3 Position, Vector3 Forward, Vector3 Up)> read)
        {
            // A quarter turn around X: forward points down and up points forward.
            entity.Transform.Rotation = Quaternion.RotationX(MathUtil.PiOverTwo);
            DrawFrame(game, scene);
            AssertNear(new Vector3(0, -1, 0), read().Forward);
            AssertNear(new Vector3(0, 0, 1), read().Up);

            // The entity turns and moves while an axis has no scale: only the position follows.
            entity.Transform.Rotation = Quaternion.RotationY(MathUtil.PiOverTwo);
            for (var i = 0; i < ZeroScales.Length; i++)
            {
                entity.Transform.Scale = ZeroScales[i];
                entity.Transform.Position = new Vector3(i + 1, 0, 0);
                DrawFrame(game, scene);
                Assert.Equal(new Vector3(i + 1, 0, 0), read().Position);
                AssertNear(new Vector3(0, -1, 0), read().Forward);
                AssertNear(new Vector3(0, 0, 1), read().Up);
            }

            // With a scale again, the orientation follows the rotation: a quarter turn around Y brings forward to X.
            entity.Transform.Scale = new Vector3(2);
            DrawFrame(game, scene);
            AssertNear(new Vector3(1, 0, 0), read().Forward);
            AssertNear(new Vector3(0, 1, 0), read().Up);
        }

        private static void AssertNear(Vector3 expected, Vector3 actual)
        {
            Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"Expected {expected}, was {actual}");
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
