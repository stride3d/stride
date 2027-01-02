// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BufferPool = BepuUtilities.Memory.BufferPool;
using NRigidPose = BepuPhysics.RigidPose;
using Stride.BepuPhysics.Components;
using Stride.BepuPhysics.Constraints;
using Stride.BepuPhysics.Debug;
using Stride.BepuPhysics.Debug.Effects;
using Stride.BepuPhysics.Definitions;
using Stride.BepuPhysics.Definitions.Colliders;
using Stride.BepuPhysics.Definitions.Contacts;
using Stride.Core.Mathematics;
using Xunit;
using Stride.Engine;
using Stride.Graphics;
using Stride.Graphics.Regression;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.ProceduralModels;
using System.Threading.Tasks;
using System.Threading;
using System.Numerics;

namespace Stride.BepuPhysics.Tests
{
    public class BepuTests : GameTestBase
    {
        [Fact]
        public static void MatrixTest()
        {
            // Some initial expectation as to how the layers are laid out in memory
            Assert.Equal(0, CollisionMatrix.LayersToIndex(CollisionLayer.Layer0, CollisionLayer.Layer0));
            Assert.Equal(1, CollisionMatrix.LayersToIndex(CollisionLayer.Layer1, CollisionLayer.Layer0));
            Assert.Equal(1, CollisionMatrix.LayersToIndex(CollisionLayer.Layer0, CollisionLayer.Layer1));
            Assert.Equal(32, CollisionMatrix.LayersToIndex(CollisionLayer.Layer1, CollisionLayer.Layer1));

            // Ensure that all combinations have exactly one bit associated to them
            int previous = 0;
            for (CollisionLayer l = 0; l <= CollisionLayer.Layer31; l++)
            {
                for (CollisionLayer l2 = l; l2 <= CollisionLayer.Layer31; l2++)
                {
                    int index = CollisionMatrix.LayersToIndex(l, l2);
                    Assert.InRange(index, 0, CollisionMatrix.DataBits-1);
                    Assert.Equal(previous, index);
                    previous++;
                }
            }

            // Ensure iterating reads from the same bits as single shot sample
            for (int otherLayer = 0, head = CollisionMatrix.LayersToIndex(0, CollisionLayer.Layer31);
                  otherLayer <= (int)CollisionLayer.Layer31;
                  head += (otherLayer >= (int)CollisionLayer.Layer31 ? 1 : 31 - otherLayer), otherLayer++)
            {
                Assert.Equal(CollisionMatrix.LayersToIndex((CollisionLayer)otherLayer, CollisionLayer.Layer31), head);
            }

            // Test that basic writes lead to expected outcome
            CollisionMatrix collisions = default;
            collisions.Set(CollisionLayer.Layer1, CollisionLayer.Layer8, true);
            collisions.Set(CollisionLayer.Layer7, CollisionLayer.Layer17, true);
            collisions.Set(CollisionLayer.Layer1, CollisionLayer.Layer0, true);
            collisions.Set(CollisionLayer.Layer2, CollisionLayer.Layer31, true);
            collisions.Set(CollisionLayer.Layer31, CollisionLayer.Layer31, true);
            collisions.Set(CollisionLayer.Layer3, CollisionLayer.Layer8, true);

            Assert.Equal(CollisionMask.Layer31 | CollisionMask.Layer2, collisions.Get(CollisionLayer.Layer31));
            Assert.Equal(CollisionMask.Layer8, collisions.Get(CollisionLayer.Layer3));
            Assert.Equal(CollisionMask.Layer1 | CollisionMask.Layer3, collisions.Get(CollisionLayer.Layer8));
            Assert.Equal(CollisionMask.Layer8 | CollisionMask.Layer0, collisions.Get(CollisionLayer.Layer1));
            Assert.Equal(CollisionMask.Layer7, collisions.Get(CollisionLayer.Layer17));
            Assert.Equal(CollisionMask.Layer17, collisions.Get(CollisionLayer.Layer7));
            Assert.Equal(CollisionMask.Layer31, collisions.Get(CollisionLayer.Layer2));

            collisions.Set(CollisionLayer.Layer1, CollisionLayer.Layer8, false);
            collisions.Set(CollisionLayer.Layer7, CollisionLayer.Layer17, false);
            collisions.Set(CollisionLayer.Layer1, CollisionLayer.Layer0, false);
            collisions.Set(CollisionLayer.Layer2, CollisionLayer.Layer31, false);
            collisions.Set(CollisionLayer.Layer31, CollisionLayer.Layer31, false);
            collisions.Set(CollisionLayer.Layer3, CollisionLayer.Layer8, false);

            Assert.Equal(new CollisionMatrix(), collisions);
        }

        [Fact]
        public static void ConvexHullRotationLocalAppliesToRecenteringOffset()
        {
            Vector3[] points =
            [
                new(0, 0, 0),
                new(2, 0, 0),
                new(0, 2, 0),
                new(0, 0, 2),
            ];
            var hull = new DecomposedHulls([new DecomposedHulls.DecomposedMesh([new DecomposedHulls.Hull(points, [])])]);
            var collider = new ConvexHullCollider { Hull = hull };
            var pool = new BufferPool();
            var shapes = new Shapes(pool, 1);
            var builder = new CompoundBuilder(pool, shapes, 1);

            try
            {
                var position = new System.Numerics.Vector3(1, 2, 3);
                var orientation = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, MathF.PI / 2);
                var localPose = new NRigidPose(position, orientation);

                collider.AddToCompoundBuilder(null!, pool, ref builder, localPose);

                var center = new System.Numerics.Vector3(0.5f);
                var expected = position + System.Numerics.Vector3.Transform(center, orientation);
                var actual = builder.Children[0].LocalPose.Position;
                Assert.True((actual - expected).Length() < 0.0001f, $"Expected hull center {expected}, got {actual}");
            }
            finally
            {
                builder.Dispose();
                shapes.Dispose();
                collider.OnDetach(pool);
                pool.Clear();
            }
        }

        [Fact]
        public static void ConstraintsTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var e1 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var e2 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var e3 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var c = new HingeConstraintComponent { A = e1, B = e2 };

                Assert.False(c.Attached);

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new EntityComponent[]{ e1, e2, e3, c }.Select(x => new Entity{ x }));

                Assert.True(c.Attached);

                e1.SimulationSelector = new IndexBasedSimulationSelector { Index = 1 };

                Assert.False(c.Attached);

                e1.SimulationSelector = new IndexBasedSimulationSelector { Index = 0 };

                Assert.True(c.Attached);

                e1.Entity.Scene = null;

                Assert.False(c.Attached);

                c.A = e3;

                Assert.True(c.Attached);

                ((BoxCollider)((CompoundCollider)e3.Collider).Colliders[0]).Mass *= 2f;

                Assert.True(c.Attached);

                c.A = null;

                Assert.False(c.Attached);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void ThreadContextTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                var thread = Thread.CurrentThread;

                game.ScreenShotAutomationEnabled = false;

                var e1 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var e2 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var e3 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new EntityComponent[] { e1, e2, e3 }.Select(x => new Entity { x }));

                await Task.Run(() =>
                {
                    Assert.NotEqual(Thread.CurrentThread, thread);
                });

                Assert.Equal(Thread.CurrentThread, thread);

                await e1.Simulation!.AfterUpdate();

                Assert.Equal(Thread.CurrentThread, thread);

                await Task.Run(() =>
                {
                    Assert.NotEqual(Thread.CurrentThread, thread);
                });

                Assert.Equal(Thread.CurrentThread, thread);

                await e1.Simulation!.NextUpdate();

                Assert.Equal(Thread.CurrentThread, thread);

                await Task.Run(() =>
                {
                    Assert.NotEqual(Thread.CurrentThread, thread);
                });

                Assert.Equal(Thread.CurrentThread, thread);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void ReshapeKeepsPoseVelocityAndAnchorsTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var compound = new CompoundCollider
                {
                    Colliders =
                    {
                        new BoxCollider { PositionLocal = new Vector3(-1, 0, 0) },
                        new BoxCollider { PositionLocal = new Vector3(0, 0, 0) },
                        new BoxCollider { PositionLocal = new Vector3(1, 0, 0) },
                    }
                };
                var body = new BodyComponent { Collider = compound };
                var other = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var hinge = new HingeConstraintComponent
                {
                    A = body, B = other,
                    LocalOffsetA = new Vector3(0, 1, 0), LocalOffsetB = new Vector3(0, -1, 0),
                    LocalHingeAxisA = Vector3.UnitX, LocalHingeAxisB = Vector3.UnitX,
                };

                var otherEntity = new Entity { other };
                otherEntity.Transform.Position = new Vector3(0, 2, 0);
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { new Entity { body }, otherEntity, new Entity { hinge } });
                body.Simulation!.PoseGravity = Vector3.Zero;

                Assert.True(hinge.Attached);
                Assert.Equal(Vector3.Zero, body.CenterOfMass);
                var entityPosition = body.Entity.Transform.Position;
                var anchor = body.Position + body.Orientation * hinge.LocalOffsetA;

                compound.Colliders.RemoveAt(2);

                Assert.True(hinge.Attached);
                AssertNear(new Vector3(-0.5f, 0, 0), body.CenterOfMass);
                AssertNear(new Vector3(-0.5f, 0, 0), body.Position);
                AssertNear(new Vector3(0.5f, 1, 0), hinge.LocalOffsetA);
                AssertNear(anchor, body.Position + body.Orientation * hinge.LocalOffsetA);

                await body.Simulation.AfterUpdate();

                AssertNear(entityPosition, body.Entity.Transform.Position);
                AssertNear(anchor, body.Position + body.Orientation * hinge.LocalOffsetA);

                var linear = new Vector3(0, 0, 3);
                var angular = new Vector3(0, 2, 0);
                body.LinearVelocity = linear;
                body.AngularVelocity = angular;
                anchor = body.Position + body.Orientation * hinge.LocalOffsetA;

                compound.Colliders.RemoveAt(0);

                var shift = body.Orientation * new Vector3(0.5f, 0, 0);
                Assert.True(hinge.Attached);
                AssertNear(Vector3.Zero, body.CenterOfMass);
                AssertNear(angular, body.AngularVelocity);
                AssertNear(linear + Vector3.Cross(angular, shift), body.LinearVelocity);
                AssertNear(anchor, body.Position + body.Orientation * hinge.LocalOffsetA);

                compound.Colliders.RemoveAt(0);

                Assert.False(hinge.Attached);
                Assert.Null(body.Simulation);

                game.Exit();
            });
            RunGameTest(game);

            static void AssertNear(Vector3 expected, Vector3 actual)
            {
                Assert.True((expected - actual).Length() < 1e-4f, $"expected {expected}, got {actual}");
            }
        }

        [Fact]
        public static void ReshapeKeepsAWeldInPlaceTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var compoundA = new CompoundCollider { Colliders = { new BoxCollider(), new BoxCollider { PositionLocal = new Vector3(0, 0, 1) } } };
                var compoundB = new CompoundCollider { Colliders = { new BoxCollider(), new BoxCollider { PositionLocal = new Vector3(2, 0, 0) } } };
                var a = new BodyComponent { Collider = compoundA };
                var b = new BodyComponent { Collider = compoundB };

                var entityA = new Entity { a };
                entityA.Transform.Rotation = Quaternion.RotationY(MathUtil.DegreesToRadians(30));
                var entityB = new Entity { b };
                entityB.Transform.Position = new Vector3(0, 3, 0);
                entityB.Transform.Rotation = Quaternion.RotationZ(MathUtil.DegreesToRadians(70));
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { entityA, entityB });
                a.Simulation!.PoseGravity = Vector3.Zero;

                var weld = new WeldConstraintComponent
                {
                    A = a, B = b,
                    LocalOffset = Quaternion.Invert(a.Orientation) * (b.Position - a.Position),
                    LocalOrientation = b.Orientation * Quaternion.Invert(a.Orientation),
                };
                game.SceneSystem.SceneInstance.RootScene.Entities.Add(new Entity { weld });

                Assert.True(weld.Attached);
                AssertNear(b.Orientation * Vector3.UnitX, a.Orientation * (weld.LocalOrientation * Vector3.UnitX));
                AssertNear(b.Position, a.Position + a.Orientation * weld.LocalOffset);

                compoundB.Colliders.RemoveAt(1);

                AssertNear(Vector3.Zero, b.CenterOfMass);
                AssertNear(b.Position, a.Position + a.Orientation * weld.LocalOffset);

                compoundA.Colliders.RemoveAt(1);

                AssertNear(Vector3.Zero, a.CenterOfMass);
                AssertNear(b.Position, a.Position + a.Orientation * weld.LocalOffset);

                await a.Simulation.AfterUpdate();

                AssertNear(Vector3.Zero, entityA.Transform.Position);
                AssertNear(new Vector3(0, 3, 0), entityB.Transform.Position);

                game.Exit();
            });
            RunGameTest(game);

            static void AssertNear(Vector3 expected, Vector3 actual)
            {
                Assert.True((expected - actual).Length() < 1e-4f, $"expected {expected}, got {actual}");
            }
        }

        [Fact]
        public static void ReshapeKeepsAStaticInPlaceTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var compound = new CompoundCollider
                {
                    Colliders =
                    {
                        new BoxCollider { PositionLocal = new Vector3(-1, 0, 0) },
                        new BoxCollider { PositionLocal = new Vector3(0, 0, 0) },
                        new BoxCollider { PositionLocal = new Vector3(1, 0, 0) },
                    }
                };
                var @static = new StaticComponent { Collider = compound };
                var entity = new Entity { @static };
                var origin = new Vector3(0, 2, 0);
                var rotation = Quaternion.RotationY(MathF.PI / 2);
                entity.Transform.Position = origin;
                entity.Transform.Rotation = rotation;
                game.SceneSystem.SceneInstance.RootScene.Entities.Add(entity);

                var simulation = @static.Simulation!;
                bool Hit(Vector3 localBox, out HitInfo hit) => simulation.RayCast(origin + rotation * localBox + new Vector3(0, 10, 0), -Vector3.UnitY, 20, out hit);

                Assert.True(Hit(new Vector3(1, 0, 0), out _));
                Assert.True(Hit(Vector3.Zero, out var middleBefore));

                compound.Colliders.RemoveAt(2);

                AssertNear(new Vector3(-0.5f, 0, 0), @static.CenterOfMass);
                AssertNear(origin, @static.Position - rotation * @static.CenterOfMass);
                Assert.True(Hit(Vector3.Zero, out var middleAfter));
                AssertNear(middleBefore.Point, middleAfter.Point);
                Assert.False(Hit(new Vector3(1, 0, 0), out _));

                await simulation.AfterUpdate();

                Assert.True(Hit(Vector3.Zero, out middleAfter));
                AssertNear(middleBefore.Point, middleAfter.Point);
                Assert.False(Hit(new Vector3(1, 0, 0), out _));

                game.Exit();
            });
            RunGameTest(game);

            static void AssertNear(Vector3 expected, Vector3 actual)
            {
                Assert.True((expected - actual).Length() < 1e-4f, $"expected {expected}, got {actual}");
            }
        }

        [Fact]
        public static void ConstraintsForceTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var e1 = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var c = new OneBodyLinearMotorConstraintComponent
                {
                    A = e1,
                    LocalOffset = Vector3.Zero,
                    MotorMaximumForce = 3,
                    MotorDamping = 1,
                };

                Assert.Equal(0f, c.GetAccumulatedForceMagnitude());

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new EntityComponent[] { e1, c }.Select(x => new Entity { x }));

                Assert.Equal(0f, c.GetAccumulatedForceMagnitude());

                do
                {
                    await e1.Simulation!.AfterUpdate();

                    // Given current gravity, the constraint should pull the body in under 5 seconds,
                    // otherwise something is wrong and this loop would likely continue indefinitely
                    Assert.True(game.UpdateTime.Total.TotalSeconds < 5d);
                } while (c.GetAccumulatedForceMagnitude() < float.BitDecrement(c.MotorMaximumForce));

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void OnContactRemovalTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var touching = new HashSet<CollidableComponent>();
                var contacts = new ContactEvents { NoContactResponse = false };
                contacts.StartedTouching += (_, other) => touching.Add(other);
                contacts.StoppedTouching += (_, other) => touching.Remove(other);

                var c1 = new CharacterComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } }, ContactEventHandler = contacts };
                var c2 = new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };

                var e1 = new Entity { c1 };
                var e2 = new Entity { c2 };

                e1.Transform.Position.Y = 3;

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { e1, e2 });

                var simulation = e1.GetSimulation();

                while (touching.Count == 0)
                {
                    await simulation.AfterUpdate(); // Wait for a collision
                    Assert.True(game.UpdateTime.Total.TotalSeconds < 5d);
                }

                foreach (var component in touching.ToArray())
                    component.Entity.Scene = null;

                Assert.Empty(touching);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void OnContactRollTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                int contactStarted = 0, contactStopped = 0, passedGoal = 0;
                var killTrigger = new ContactEvents { NoContactResponse = true };
                var contacts = new ContactEvents { NoContactResponse = false };
                var sphere = new Entity { new BodyComponent { Collider = new CompoundCollider { Colliders = { new SphereCollider() } } } };
                var slope = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new(2, 0.1f, 2) } } }, ContactEventHandler = contacts } };
                var goal = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new(10, 0.1f, 10) } } }, ContactEventHandler = killTrigger } };
                contacts.StartedTouching += (_, _) => contactStarted++;
                contacts.StoppedTouching += (_, _) => contactStopped++;
                killTrigger.StoppedTouching += (_, _) => passedGoal++;

                sphere.Transform.Position.Y = 3;
                slope.Transform.Rotation = Quaternion.CreateRotationZ(10);
                goal.Transform.Position.Y = -10;

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { sphere, slope, goal });

                var simulation = sphere.GetSimulation();

                while (passedGoal == 0)
                    await simulation.AfterUpdate();

                Assert.Equal(1, contactStarted);

                Assert.Equal(contactStarted, contactStopped);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void BodiesWokeAndFellAsleepTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var resting = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var dropped = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var floor = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new(10, 1, 10) } } } } };
                var restingEntity = new Entity { resting };
                restingEntity.Transform.Position.Y = 1f;

                var woke = new List<BodyComponent>();
                var fellAsleep = new List<BodyComponent>();
                var raised = 0;
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { floor, restingEntity });
                var simulation = resting.Simulation!;
                simulation.BodiesWoke += (sim, bodies) =>
                {
                    Assert.Same(simulation, sim);
                    raised++;
                    woke.AddRange(bodies);
                };
                simulation.BodiesFellAsleep += (sim, bodies) =>
                {
                    Assert.Same(simulation, sim);
                    raised++;
                    fellAsleep.AddRange(bodies);
                };

                // A body that is attached is awake and raises nothing
                await simulation.AfterUpdate();
                Assert.Empty(woke);

                // The body comes to rest and the solver puts it to sleep
                for (var tick = 0; tick < 600 && fellAsleep.Count == 0; tick++)
                    await simulation.AfterUpdate();
                Assert.Equal(new[] { resting }, fellAsleep);
                Assert.Empty(woke);
                Assert.False(resting.Awake);

                // A body that falls on it wakes it
                fellAsleep.Clear();
                var droppedEntity = new Entity { dropped };
                droppedEntity.Transform.Position.Y = 3f;
                game.SceneSystem.SceneInstance.RootScene.Entities.Add(droppedEntity);
                for (var tick = 0; tick < 120 && woke.Count == 0; tick++)
                    await simulation.AfterUpdate();
                Assert.Equal(new[] { resting }, woke);

                // A body forced asleep is reported in the tick that follows, with its island
                woke.Clear();
                var before = raised;
                dropped.Awake = false;
                await simulation.AfterUpdate();
                Assert.Equal(before + 1, raised);
                Assert.Contains(dropped, fellAsleep);
                Assert.Contains(resting, fellAsleep);
                Assert.Empty(woke);

                // A body that is detached raises nothing
                fellAsleep.Clear();
                dropped.Awake = true;
                await simulation.AfterUpdate();
                woke.Clear();
                droppedEntity.Scene = null;
                for (var tick = 0; tick < 5; tick++)
                    await simulation.AfterUpdate();
                Assert.DoesNotContain(dropped, fellAsleep);
                Assert.DoesNotContain(dropped, woke);

                // A body that moves to another simulation raises nothing in either
                resting.Awake = true;
                await simulation.AfterUpdate();
                await game.Script.NextFrame(); // Outside of the tick, as it enumerates the simulations
                var otherSimulation = new BepuSimulation();
                var simulations = resting.Processor!.BepuConfiguration.BepuSimulations;
                simulations.Add(otherSimulation);
                otherSimulation.BodiesWoke += (_, _) => raised++;
                otherSimulation.BodiesFellAsleep += (_, _) => raised++;
                before = raised;
                resting.SimulationSelector = new IndexBasedSimulationSelector { Index = simulations.Count - 1 };
                for (var frame = 0; frame < 5; frame++)
                    await game.Script.NextFrame();
                Assert.Same(otherSimulation, resting.Simulation);
                Assert.Equal(before, raised);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void BodyDetachedInBodiesWokeTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var bodies = new BodyComponent[3];
                for (var i = 0; i < bodies.Length; i++)
                {
                    bodies[i] = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                    var entity = new Entity { bodies[i] };
                    entity.Transform.Position.X = i * 10f;
                    game.SceneSystem.SceneInstance.RootScene.Entities.Add(entity);
                }

                var simulation = bodies[0].Simulation!;
                simulation.PoseGravity = Vector3.Zero;
                bodies[0].Awake = false;
                await simulation.AfterUpdate();
                await game.Script.NextFrame();

                // In one tick the first body wakes and the others fall asleep, one of which is detached before the second event
                var fellAsleep = new List<BodyComponent>();
                simulation.BodiesWoke += (_, _) => bodies[1].Entity.Scene = null;
                simulation.BodiesFellAsleep += (_, list) => fellAsleep.AddRange(list);
                bodies[0].Awake = true;
                bodies[1].Awake = false;
                bodies[2].Awake = false;
                await game.Script.NextFrame();
                await game.Script.NextFrame();
                Assert.Null(bodies[1].Simulation);
                Assert.Equal(new[] { bodies[2] }, fellAsleep);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void OnTriggerRemovalTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                int startedTouching = 0, stoppedTouching = 0;
                var trigger = new ContactEvents { NoContactResponse = true };
                var e1 = new Entity { new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } }, ContactEventHandler = trigger } };
                var e2 = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } } };
                trigger.StartedTouching += (_, _) => startedTouching++;
                trigger.StoppedTouching += (_, _) => stoppedTouching++;

                // Remove the component as soon as it enters the trigger to test if the system handles that case properly
                trigger.StartedTouching += (_, _) => e1.Scene = null;

                e1.Transform.Position.Y = 3;

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { e1, e2 });

                var simulation = e1.GetSimulation();

                while (stoppedTouching == 0)
                    await simulation.AfterUpdate();

                Assert.Equal(1, startedTouching);

                Assert.Equal(startedTouching, stoppedTouching);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void StaticTriggerMoveTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                int staticEnter = 0, staticExit = 0;
                int exitedFloor = 0;
                var staticTrigger = new ContactEvents { NoContactResponse = true };
                var floorTrigger = new ContactEvents { NoContactResponse = true };
                var bodyA = new Entity { new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } } };
                var bodyB = new Entity { new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } } };
                var staticA = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() { Size = new(0.5f, 1, 0.5f) } } }, ContactEventHandler = staticTrigger } };
                var floor = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() { Size = new(10, 1, 10) }  } }, ContactEventHandler = floorTrigger } };
                staticTrigger.StartedTouching += (_, _) => staticEnter++;
                staticTrigger.StoppedTouching += (_, _) => staticExit++;
                floorTrigger.StoppedTouching += (_, _) => exitedFloor++;

                floor.Transform.Position.Y = -10;
                bodyA.Transform.Position.Y = 3;
                bodyB.Transform.Position.X = 2;
                bodyB.Transform.Position.Y = 3;

                // Move the static component under the other entity to test that moving the static does still capture trigger events
                staticTrigger.StartedTouching += (_, _) => staticA.Transform.Position = new Vector3(bodyB.Transform.Position.X, 0, 0);

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { bodyA, staticA, bodyB, floor });

                var simulation = bodyA.GetSimulation();

                while (exitedFloor == 0)
                    await simulation.AfterUpdate();
                await simulation.AfterUpdate();

                Assert.Equal(2, staticEnter);

                Assert.Equal(staticEnter, staticExit);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public void ContactImpulseTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var contactE = new ContactSampleForces();
                var e1 = new Entity { new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } }, ContactEventHandler = contactE } };
                var e2 = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } } };

                var source = e1.Get<BodyComponent>()!;
                source.ContinuousDetectionMode = ContinuousDetectionMode.Continuous;
                e1.Transform.Position.Y = 3;

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { e1, e2 });
                source.LinearVelocity = new Vector3(0, -100, 0);

                var simulation = e1.GetSimulation();

                while (contactE.Exit == false)
                    await simulation.AfterUpdate();

                Assert.Contains(contactE.ImpactForces, x => x.Length() > 100);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void SleepingCharacterMovesTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var character = new CharacterComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var floor = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new Vector3(100f, 1f, 100f) } } } } };
                var characterEntity = new Entity { character };
                characterEntity.Transform.Position.Y = 1f;
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { floor, characterEntity });

                var simulation = character.Simulation!;
                character.MoveVector = new(0f, 1f);
                await simulation.AfterUpdate();
                await game.Script.NextFrame();

                // The goal stays the same while the character sleeps
                character.Awake = false;
                character.LinearVelocity = default;
                var start = character.Position;
                for (var tick = 0; tick < 30; tick++)
                    await simulation.AfterUpdate();

                Assert.True(character.Awake);
                Assert.True((character.Position - start).Length() > 1f);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void BlockedCharacterStaysAwakeTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var character = new CharacterComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var floor = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new Vector3(100f, 1f, 100f) } } } } };
                var wall1 = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new Vector3(10f, 10f, 1f) } } } } };
                var wall2 = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new Vector3(10f, 10f, 1f) } } } } };
                var characterEntity = new Entity { character };
                characterEntity.Transform.Position.Y = 1f;
                wall1.Transform.Position.Z = 1.5f;
                wall2.Transform.Position.Z = -1.5f;
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { floor, wall1, wall2, characterEntity });

                var simulation = character.Simulation!;
                character.MoveVector = new(0f, 1f);
                for (var tick = 0; tick < 200; tick++)
                {
                    await simulation.AfterUpdate();
                    Assert.True(character.Awake);
                }

                Assert.True(character.LinearVelocity.Length() < character.SleepThreshold);

                // Without a goal it falls asleep as usual
                character.MoveVector = default;
                for (var tick = 0; tick < 200; tick++)
                    await simulation.AfterUpdate();

                Assert.False(character.Awake);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void ContactImpulseOnStoppedBodyTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var contacts = new ContactSampleForces();
                var target = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } }, ContactEventHandler = contacts };
                var hitter = new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var hitterEntity = new Entity { hitter };
                hitterEntity.Transform.Position.X = -10f;
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { new Entity { target }, hitterEntity });

                var simulation = target.Simulation!;
                simulation.PoseGravity = Vector3.Zero;
                target.LinearVelocity = new Vector3(6f, 0f, 0f);
                await simulation.AfterUpdate();
                await game.Script.NextFrame();

                // The moving body is stopped and put to sleep, and is hit in the next tick
                target.Awake = false;
                target.LinearVelocity = default;
                hitter.Teleport(target.Position - new Vector3(0.99f, 0f, 0f), Quaternion.Identity);
                hitter.LinearVelocity = new Vector3(10f, 0f, 0f);
                for (var tick = 0; tick < 10 && contacts.ImpactForces.Count == 0; tick++)
                    await simulation.AfterUpdate();
                await game.Script.NextFrame();

                // Half of the unit mass, at 10 units per second, in a sixtieth of a second
                Assert.NotEmpty(contacts.ImpactForces);
                Assert.All(contacts.ImpactForces, force => Assert.InRange(force.X, 290f, 310f));

                game.Exit();
            });
            RunGameTest(game);
        }

        private class ContactSampleForces : IContactHandler
        {
            public bool NoContactResponse => false;

            public List<Vector3> ImpactForces = new();
            public bool Exit;

            public void OnStartedTouching<TManifold>(Contacts<TManifold> contacts) where TManifold : unmanaged, IContactManifold<TManifold>
            {
                foreach (var contact in contacts)
                {
                    ImpactForces.Add(contacts.ComputeImpactForce(contact));
                }
            }

            public void OnTouching<TManifold>(Contacts<TManifold> manifold) where TManifold : unmanaged, IContactManifold<TManifold>
            {
            }

            public void OnStoppedTouching<TManifold>(Contacts<TManifold> manifold) where TManifold : unmanaged, IContactManifold<TManifold>
            {
                Exit = true;
            }
        }

        [Fact]
        public static void OnTriggerTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                int startedTouching = 0, stoppedTouching = 0;
                var trigger = new ContactEvents { NoContactResponse = true };
                var e1 = new Entity { new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } }, ContactEventHandler = trigger } };
                var e2 = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } } };
                trigger.StartedTouching += (_, _) => startedTouching++;
                trigger.StoppedTouching += (_, _) => stoppedTouching++;

                e1.Transform.Position.Y = 3;

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { e1, e2 });

                var simulation = e1.GetSimulation();

                while (stoppedTouching == 0)
                    await simulation.AfterUpdate();

                Assert.Equal(1, startedTouching);

                Assert.Equal(startedTouching, stoppedTouching);

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public static void OnRaycastRemovalTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var c1 = new CharacterComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };
                var c2 = new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };

                var e1 = new Entity { c1 };
                var e2 = new Entity { c2 };

                e1.Transform.Position.Y = 3;

                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new []{ e1, e2 });

                var simulation = e1.GetSimulation();

                Assert.Equal(2, TestRemovalUnsafe(simulation));
                Assert.Equal(0, TestRemovalUnsafe(simulation));

                game.Exit();
            });
            RunGameTest(game);

            int TestRemovalUnsafe(BepuSimulation simulation)
            {
                Span<HitInfoStack> list = stackalloc HitInfoStack[16];
                var hits = simulation.RayCastPenetrating(new Vector3(0, 6, 0), new Vector3(0, -1, 0), 10, list);
                foreach (var hitInfo in hits)
                {
                    hitInfo.Collidable.Entity.Scene = null;
                }

                return hits.Span.Length;
            }
        }

        [Fact]
        public static void OnSimulationUpdateRemovalTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var listOfUpdate = new List<int>();
                var c2 = new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } };

                var allEntities = game.SceneSystem.SceneInstance.RootScene.Entities;

                Entity a, b, c, d, e;
                allEntities.AddRange(new[]
                {
                    a = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(0); } } },
                    b = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(1); } } },
                    c = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(2); } } },
                    d = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(3); } } },
                    new Entity { c2 },
                });

                var simulation = allEntities[0].GetSimulation();


                // First test, check if every component received its update
                {
                    await simulation.AfterUpdate();

                    Assert.Equal([0, 1, 2, 3], listOfUpdate);
                }


                // Second test, check if removing works appropriately
                {
                    listOfUpdate.Clear();
                    allEntities.Remove(b);
                    allEntities.Remove(c);

                    await simulation.AfterUpdate();

                    // We've removed the second and third before running sim,
                    // so only the first and fourth should report as having received the update
                    Assert.Equal([0, 3], listOfUpdate);
                }


                // Clearing multiple listeners while running a listener
                {
                    listOfUpdate.Clear();
                    allEntities.Remove(a);
                    allEntities.Remove(d);

                    var toRemove = new List<Entity>();
                    allEntities.AddRange(new[]
                    {
                        a = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(0); } } },
                        b = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(1); } } },
                        c = new Entity
                        {
                            new SimUpdateListener
                            {
                                SimUpdate = () =>
                                {
                                    listOfUpdate.Add(2);
                                    foreach (var entity in toRemove)
                                        allEntities.Remove(entity);
                                }
                            }
                        },
                        d = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(3); } } },
                        e = new Entity { new SimUpdateListener { SimUpdate = () => { listOfUpdate.Add(4); } } }
                    });

                    toRemove.AddRange([a, b, c, e]);

                    await simulation.AfterUpdate();

                    // We've removed a, b and c right after running them, e before it could run and haven't removed d
                    Assert.Equal([0, 1, 2, 3], listOfUpdate);
                }

                game.Exit();
            });
            RunGameTest(game);
        }

        [Theory]
        [InlineData(true, 2, 2, 3, 5, 5)]
        [InlineData(false, 2, 4, 5, 7, 9)]
        public static void PostponedTicksTest(
            bool dropPostponedTicks, int expectedTicksA, int expectedTicksB, int expectedTicksC, int expectedTicksD, int expectedTicksE)
        {
            using var simulation = new BepuSimulation
            {
                MaximumTimeSpanToProcess = TimeSpan.FromSeconds(2f),
                DropPostponedTicks = dropPostponedTicks,
                FixedTimeStep = TimeSpan.FromSeconds(1f),
            };
            int ticks = 0;
            simulation.Register(new SimUpdateListener { SimUpdate = () => ticks++ });

            simulation.Update(simulation.FixedTimeStep * 4);
            Assert.Equal(expectedTicksA, ticks);
            simulation.Update(simulation.FixedTimeStep / 2);
            Assert.Equal(expectedTicksB, ticks);
            simulation.Update(simulation.FixedTimeStep / 2);
            Assert.Equal(expectedTicksC, ticks);
            simulation.Update(simulation.FixedTimeStep * 4);
            Assert.Equal(expectedTicksD, ticks);
            simulation.Update(simulation.FixedTimeStep * 0);
            Assert.Equal(expectedTicksE, ticks);
        }

        [Fact]
        public static void FractionalTicksPastMaxTest()
        {
            using var simulation = new BepuSimulation
            {
                MaximumTimeSpanToProcess = TimeSpan.FromSeconds(1f),
                DropPostponedTicks = true,
                FixedTimeStep = TimeSpan.FromSeconds(1f),
            };
            int ticks = 0;
            simulation.Register(new SimUpdateListener { SimUpdate = () => ticks++ });

            simulation.Update(simulation.MaximumTimeSpanToProcess + simulation.MaximumTimeSpanToProcess * 0);
            Assert.Equal(1, ticks);
            simulation.Update(simulation.MaximumTimeSpanToProcess + simulation.MaximumTimeSpanToProcess / 2);
            Assert.Equal(2, ticks);
            simulation.Update(simulation.MaximumTimeSpanToProcess / 2);
            Assert.Equal(3, ticks);
        }

        [Fact]
        public static void NoTicksTest()
        {
            var maximumTimespanUnderFixedTimeStep = TimeSpan.FromSeconds(0.5f);
            using var simulation = new BepuSimulation
            {
                MaximumTimeSpanToProcess = maximumTimespanUnderFixedTimeStep,
                FixedTimeStep = TimeSpan.FromSeconds(1f),
            };
            int ticks = 0;
            simulation.Register(new SimUpdateListener { SimUpdate = () => ticks++ });

            simulation.DropPostponedTicks = true;
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(0, ticks); ticks = 0;
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(0, ticks); ticks = 0;
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(0, ticks); ticks = 0;

            simulation.MaximumTimeSpanToProcess = TimeSpan.FromSeconds(10f);
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(1, ticks); ticks = 0;
            simulation.MaximumTimeSpanToProcess = maximumTimespanUnderFixedTimeStep;

            simulation.DropPostponedTicks = false;
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(0, ticks); ticks = 0;
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(0, ticks); ticks = 0;
            simulation.Update(simulation.FixedTimeStep);
            Assert.Equal(0, ticks); ticks = 0;

            simulation.MaximumTimeSpanToProcess = TimeSpan.FromSeconds(10f);
            simulation.Update(TimeSpan.Zero);
            Assert.Equal(3, ticks); ticks = 0;
        }

        [Theory]
        [InlineData(0f, 1f, 0f, 0.2f)]
        [InlineData(1f, 1f, 0f, 2.5f)]
        [InlineData(0f, 0f, 1f, 4f)] // Past pi, the shortest arc goes the other way
        public static void SetTargetPoseOrientationTest(float axisX, float axisY, float axisZ, float angle)
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var body = new BodyComponent { Collider = new CompoundCollider { Colliders = { new SphereCollider() } } };
                game.SceneSystem.SceneInstance.RootScene.Entities.Add(new Entity { body });

                var simulation = body.Simulation!;
                simulation.PoseGravity = Vector3.Zero;
                simulation.PoseAngularDamping = 0f;

                var start = Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.1f);
                var target = Quaternion.Concatenate(start, Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(axisX, axisY, axisZ)), angle));
                body.Teleport(Vector3.Zero, start);

                body.SetTargetPose(target);

                float shortestAngle = 2f * MathF.Acos(MathF.Min(1f, MathF.Abs(Quaternion.Dot(start, target))));
                Assert.Equal(shortestAngle / (float)simulation.FixedTimeStep.TotalSeconds, body.AngularVelocity.Length(), 2);

                await simulation.AfterUpdate();

                // A sphere has no gyroscopic effect, one step at that velocity lands exactly on the target
                Assert.True(MathUtil.WithinEpsilon(MathF.Abs(Quaternion.Dot(body.Orientation, target)), 1f, 1e-4f),$"Reached {body.Orientation}, expected {target}");

                game.Exit();
            });
            RunGameTest(game);
        }

        [Fact]
        public void SoftStartResetWhileRunningTest()
        {
            var simulation = new BepuSimulation { SolverSubStep = 2 };
            simulation.SoftStartDuration = simulation.FixedTimeStep * 4;
            int substepsDuring = 0, substepsAfter = 0;

            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                game.Services.GetOrCreate<BepuConfiguration>().BepuSimulations.Add(simulation);

                simulation.ResetSoftStart();
                await simulation.AfterUpdate();
                simulation.ResetSoftStart();
                await simulation.AfterUpdate();
                substepsDuring = simulation.Simulation.Solver.SubstepCount;

                // The three ticks left of the soft start, then two more
                for (var tick = 0; tick < 5; tick++)
                    await simulation.AfterUpdate();
                substepsAfter = simulation.Simulation.Solver.SubstepCount;

                game.Exit();
            });
            RunGameTest(game);

            // Out of the script: an assert that fails after AfterUpdate would leave the game running
            Assert.Equal(2 * simulation.SoftStartSubstepFactor, substepsDuring);
            Assert.Equal(2, substepsAfter);
        }

        private class SimUpdateListener : ScriptComponent, ISimulationUpdate
        {
            public Action? SimUpdate, AfterSimUpdate;

            public void SimulationUpdate(BepuSimulation simulation, float simTimeStep) => SimUpdate?.Invoke();

            public void AfterSimulationUpdate(BepuSimulation simulation, float simTimeStep) => AfterSimUpdate?.Invoke();
        }

        private class ContactEvents : IContactHandler
        {
            public required bool NoContactResponse { get; init; }

            public event Action<CollidableComponent, CollidableComponent>? StartedTouching, Touching, StoppedTouching;

            public void OnStartedTouching<TManifold>(Contacts<TManifold> manifold) where TManifold : unmanaged, IContactManifold<TManifold>
            {
                StartedTouching?.Invoke(manifold.EventSource, manifold.Other);
            }

            public void OnTouching<TManifold>(Contacts<TManifold> manifold) where TManifold : unmanaged, IContactManifold<TManifold>
            {
                Touching?.Invoke(manifold.EventSource, manifold.Other);
            }

            public void OnStoppedTouching<TManifold>(Contacts<TManifold> manifold) where TManifold : unmanaged, IContactManifold<TManifold>
            {
                StoppedTouching?.Invoke(manifold.EventSource, manifold.Other);
            }
        }

        [Fact]
        public static void DebugRenderDrawsWithoutValidationErrors()
        {
            var game = new GameTest();

            // The debug shaders do not compile for the 9.x profile the test project's game settings would otherwise pick
            game.GraphicsDeviceManager.PreferredGraphicsProfile = [GraphicsProfile.Level_10_0];
            game.GraphicsDeviceManager.ShaderProfile = GraphicsProfile.Level_10_0;

            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                // The engine's default compositor has a shadow-map renderer; the test project's own compositor has none
                var compositor = GraphicsCompositorHelper.CreateDefault(false, graphicsProfile: GraphicsProfile.Level_10_0);
                game.SceneSystem.GraphicsCompositor = compositor;

                // A shadow-casting light adds the shadow-map views the debug renderer used to draw into (#3455)
                var light = new Entity { new LightComponent { Type = new LightDirectional { Shadow = { Enabled = true } } } };

                // The cube rests on the ground, so there are contacts for the contact points and normals to draw
                var ground = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new(10, 1, 10) } } } } };
                ground.Transform.Position = new Vector3(0f, -0.5f, 0f);

                var cube = new Entity
                {
                    new ModelComponent(new CubeProceduralModel().Generate(game.Services)),
                    new BodyComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider() } } },
                    new DebugRenderComponent { Visible = true, ShowContactPoints = true, ShowContactNormals = true },
                };
                cube.Transform.Position = new Vector3(0f, 0.5f, 0f);

                var scene = game.SceneSystem.SceneInstance.RootScene;
                var camera = new Entity { new CameraComponent { Slot = compositor.Cameras[0].ToSlotId() } };

                scene.Entities.Add(camera);
                scene.Entities.Add(light);
                scene.Entities.Add(ground);
                scene.Entities.Add(cube);

                // RunGameTest fails on any GPU validation error or warning reported while these frames render
                for (var i = 0; i < 10; i++) await game.Script.NextFrame();

                // Without contacts the line feature skips its draw, and this test would cover nothing there
                var contactLines = game.SceneSystem.SceneInstance.VisibilityGroups.First().RenderObjects.OfType<LineRenderObject>().Single();
                Assert.True(contactLines.VertexCount > 0, "No contact lines were drawn");

                game.Exit();
            });
            RunGameTest(game);
        }
    }
}
