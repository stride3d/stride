// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Linq;
using System.Collections.Generic;
using Xunit;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Engine;
using System.Numerics;

namespace Stride.Physics.Tests
{
    public class CharacterTest : GameTest
    {
        public CharacterTest() : base("CharacterTest")
        {
        }

        public static bool ScreenPositionToWorldPositionRaycast(Vector2 screenPos, CameraComponent camera, Simulation simulation)
        {
            Matrix4x4.InvertSafe(camera.ViewProjectionMatrix, out var invViewProj);

            Vector3 sPos;
            sPos.X = screenPos.X * 2f - 1f;
            sPos.Y = 1f - screenPos.Y * 2f;

            sPos.Z = 0f;
            var vectorNear = Vector4.Transform(sPos, invViewProj);
            vectorNear /= vectorNear.W;

            sPos.Z = 1f;
            var vectorFar = Vector4.Transform(sPos, invViewProj);
            vectorFar /= vectorFar.W;

            var result = new List<HitResult>();
            simulation.RaycastPenetrating(vectorNear.XYZ(), vectorFar.XYZ(), result);
            foreach (var hitResult in result)
            {
                if (hitResult.Succeeded)
                {
                    return true;
                }
            }

            return false;
        }
        
        [Fact]
        public void WorldMatrixVersionFollowsTheCharacter()
        {
            var game = new CharacterTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                await game.Script.NextFrame();
                await game.Script.NextFrame();

                var character = game.SceneSystem.SceneInstance.RootScene.Entities.First(ent => ent.Name == "Character");
                character.Get<CharacterComponent>().Orientation = Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.1f);
                var transform = character.Transform;

                // The character falls to the ground
                var moves = 0;
                for (var frame = 0; frame < 60; frame++)
                {
                    var worldMatrix = transform.WorldMatrix;
                    var version = transform.WorldMatrixVersion;
                    await game.Script.NextFrame();
                    if (transform.WorldMatrix == worldMatrix)
                        continue;

                    moves++;
                    Assert.NotEqual(version, transform.WorldMatrixVersion);
                }

                Assert.NotEqual(0, moves);

                // Then it stands still
                var versionAtRest = transform.WorldMatrixVersion;
                for (var frame = 0; frame < 10; frame++)
                    await game.Script.NextFrame();
                Assert.Equal(versionAtRest, transform.WorldMatrixVersion);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public void CharacterTest1()
        {
            var game = new CharacterTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                await game.Script.NextFrame();
                await game.Script.NextFrame();

                var character = game.SceneSystem.SceneInstance.RootScene.Entities.First(ent => ent.Name == "Character");
                var controller = character.Get<CharacterComponent>();
                var simulation = controller.Simulation;

                //let the controller land
                var twoSeconds = 120;
                while (twoSeconds-- > 0)
                {
                    await game.Script.NextFrame();
                }

                Assert.True(controller.IsGrounded);

                controller.Jump();

                await game.Script.NextFrame();

                Assert.False(controller.IsGrounded);

                //let the controller land
                twoSeconds = 120;
                while (twoSeconds-- > 0)
                {
                    await game.Script.NextFrame();
                }

                Assert.True(controller.IsGrounded);

                var currentPos = character.Transform.Position;

                controller.SetVelocity(Vector3.UnitX * 3);

                await game.Script.NextFrame();

                Assert.NotEqual(currentPos, character.Transform.Position);
                var target = currentPos + Vector3.UnitX*3*simulation.FixedTimeStep;
                Assert.Equal(character.Transform.Position.X, target.X, 15f);
                Assert.Equal(character.Transform.Position.Y, target.Y, 15f);
                Assert.Equal(character.Transform.Position.Z, target.Z, 15f);

                currentPos = character.Transform.Position;

                await game.Script.NextFrame();

                Assert.NotEqual(currentPos, character.Transform.Position);
                target = currentPos + Vector3.UnitX * 3 * simulation.FixedTimeStep;
                Assert.Equal(character.Transform.Position.X, target.X, 15f);
                Assert.Equal(character.Transform.Position.Y, target.Y, 15f);
                Assert.Equal(character.Transform.Position.Z, target.Z, 15f);

                controller.SetVelocity(Vector3.Zero);

                await game.Script.NextFrame();

                currentPos = character.Transform.Position;

                await game.Script.NextFrame();

                Assert.Equal(currentPos, character.Transform.Position);

                var collider = game.SceneSystem.SceneInstance.RootScene.Entities.First(ent => ent.Name == "Collider").Get<StaticColliderComponent>();

                game.Script.AddTask(async () =>
                {
                    var fourSeconds = 240;
                    while (fourSeconds-- > 0)
                    {
                        await game.Script.NextFrame();
                    }
                    Assert.Fail("Character controller never collided with test collider.");
                });

                controller.SetVelocity(Vector3.UnitX * 2.5f);

                await collider.NewCollision();

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public void CharacterWithCompoundShapeIsNotSimulated()
        {
            var game = new CharacterTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var errors = new List<string>();
                void OnMessageLogged(ILogMessage message)
                {
                    if (message.Type == LogMessageType.Error)
                        errors.Add(message.Text);
                }

                GlobalLogger.GlobalMessageLogged += OnMessageLogged;
                try
                {
                    await game.Script.NextFrame();

                    var rootScene = game.SceneSystem.SceneInstance.RootScene;
                    var reference = rootScene.Entities.First(ent => ent.Name == "Character").Get<CharacterComponent>();

                    var controller = new CharacterComponent();
                    controller.ColliderShapes.Add(new BoxColliderShapeDesc());
                    controller.ColliderShapes.Add(new BoxColliderShapeDesc { LocalOffset = new Vector3(0, 1, 0) });
                    var entity = new Entity("CompoundCharacter") { controller };
                    entity.Transform.Position = new Vector3(0, 1, -3);
                    rootScene.Entities.Add(entity);

                    // let both characters fall
                    var twoSeconds = 120;
                    while (twoSeconds-- > 0)
                    {
                        await game.Script.NextFrame();
                    }

                    Assert.True(reference.IsGrounded);
                    Assert.False(controller.IsGrounded);
                    Assert.Contains(errors, error => error.Contains("CompoundCharacter") && error.Contains(nameof(CompoundColliderShape)));

                    rootScene.Entities.Remove(entity);
                    await game.Script.NextFrame();
                }
                finally
                {
                    GlobalLogger.GlobalMessageLogged -= OnMessageLogged;
                }

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public void CharacterIsRemovedWhenComposedShapeIsNotConvex()
        {
            var game = new CharacterTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var errors = new List<string>();
                void OnMessageLogged(ILogMessage message)
                {
                    if (message.Type == LogMessageType.Error)
                        errors.Add(message.Text);
                }

                GlobalLogger.GlobalMessageLogged += OnMessageLogged;
                try
                {
                    await game.Script.NextFrame();

                    var rootScene = game.SceneSystem.SceneInstance.RootScene;
                    var character = rootScene.Entities.First(ent => ent.Name == "Character");
                    var controller = character.Get<CharacterComponent>();

                    // let the controller land
                    var twoSeconds = 120;
                    while (twoSeconds-- > 0)
                    {
                        await game.Script.NextFrame();
                    }

                    Assert.True(controller.IsGrounded);

                    controller.ColliderShapes.Add(new BoxColliderShapeDesc { LocalOffset = new Vector3(0, 1, 0) });
                    controller.ComposeShape();

                    Assert.False(controller.IsGrounded);
                    Assert.Contains(errors, error => error.Contains("Entity Character has") && error.Contains(nameof(CompoundColliderShape)));

                    await game.Script.NextFrame();

                    rootScene.Entities.Remove(character);
                    await game.Script.NextFrame();
                }
                finally
                {
                    GlobalLogger.GlobalMessageLogged -= OnMessageLogged;
                }

                game.Exit();
            });
            RunGameTest(game);
        }
    }
}
