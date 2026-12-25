// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using Stride.BepuPhysics.Definitions.Colliders;
using Stride.BepuPhysics.Navigation.Processors;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics.Regression;
using Xunit;
using System.Numerics;

namespace Stride.BepuPhysics.Tests
{
    public class NavigationTests : GameTestBase
    {
        [Fact]
        public static void PathGoesAroundWallTest()
        {
            var game = new GameTest();
            game.Script.AddTask(async () =>
            {
                game.ScreenShotAutomationEnabled = false;

                var floor = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new(20, 1, 20) } } } } };
                var wall = new Entity { new StaticComponent { Collider = new CompoundCollider { Colliders = { new BoxCollider { Size = new(1, 4, 12) } } } } };
                floor.Transform.Position.Y = -0.5f;
                wall.Transform.Position.Y = 2;
                game.SceneSystem.SceneInstance.RootScene.Entities.AddRange(new[] { floor, wall });
                await game.Script.NextFrame();

                var navigation = new RecastMeshSystem(game.Services);
                await navigation.RebuildNavMesh();

                var start = new Vector3(-5, 0, 0);
                var end = new Vector3(5, 0, 0);
                var polys = new List<long>();
                var path = new List<Vector3>();
                Assert.True(navigation.TryFindPath(start, end, ref polys, ref path));

                Assert.True(Vector3.Distance(path[^1], end) < 0.5f, $"The path ends at {path[^1]}, not at {end}");
                Assert.Contains(path, p => MathF.Abs(p.Z) > 6);

                game.Exit();
            });
            RunGameTest(game);
        }
    }
}
