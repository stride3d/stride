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
    /// A listener that no component updates gives its state to the audio layer when a sound is placed with <see cref="SoundInstance.Apply3D"/>.
    /// </summary>
    public class TestListenerWithoutComponent
    {
        [Fact]
        public void Apply3DSendsAChangedListener()
        {
            TestUtilities.CreateAndRunGame(Apply3DSendsAChangedListenerImpl, TestUtilities.ExitGame);
        }

        private static void Apply3DSendsAChangedListenerImpl(Game game)
        {
            var engine = game.Audio.AudioEngine;
            // Without an audio device, nothing is sent.
            if (engine.State == AudioEngineState.Invalidated)
                return;

            var listener = engine.DefaultListener;
            var emitter = new AudioEmitter();
            using var instance = game.Content.Load<Sound>("Effect44100Hz").CreateInstance(listener);

            Assert.False(listener.IsUpToDate);
            instance.Apply3D(emitter);
            Assert.True(listener.IsUpToDate);

            listener.Position = new Vector3(1, 2, 3);
            Assert.False(listener.IsUpToDate);
            instance.Apply3D(emitter);
            Assert.True(listener.IsUpToDate);

            listener.Velocity = new Vector3(0, 0, 4);
            listener.Forward = new Vector3(1, 0, 0);
            Assert.False(listener.IsUpToDate);
            instance.Apply3D(emitter);
            Assert.True(listener.IsUpToDate);
        }

        [Fact]
        public void ListenerOfAComponentIsUpToDateAfterDraw()
        {
            TestUtilities.CreateAndRunGame(ListenerOfAComponentIsUpToDateAfterDrawImpl, TestUtilities.ExitGame);
        }

        private static void ListenerOfAComponentIsUpToDateAfterDrawImpl(Game game)
        {
            if (game.Audio.AudioEngine.State == AudioEngineState.Invalidated)
                return;

            var component = new AudioListenerComponent();
            var entity = new Entity { component };
            entity.Transform.Position = new Vector3(1, 2, 3);
            var scene = new SceneInstance(game.Services, new Scene { Entities = { entity } });

            var context = RenderContext.GetShared(game.Services);
            context.Time = new GameTime(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            scene.Draw(context);

            // So Apply3D does not send it again for each sound of an emitter.
            Assert.Equal(new Vector3(1, 2, 3), component.Listener.Position);
            Assert.True(component.Listener.IsUpToDate);
        }
    }
}
