// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Rendering;
using Xunit;
using Xunit.Abstractions;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Counts LOD flicker of a forest along camera paths, with different margins around the thresholds. A flicker is a switch
/// back to the level which the model just left, with culled counted as a level.
/// Distances are in metres. The camera has a 45 degree vertical field of view and runs at 60 frames per second for 10 seconds.
/// The models are placed by a fixed seed, so the counts repeat. The test output holds the counts.
/// </summary>
public class TestModelLodFlicker
{
    private const int Seed = 1;
    private const int ModelCount = 1000;
    private const int FrameRate = 60;
    private const int FrameCount = 10 * FrameRate;
    private const float FieldOfView = MathUtil.PiOverFour;
    private const float ThresholdDistance = 60;
    // The models stand at distances within this fraction of the threshold distance
    private const float Spread = 0.1f;
    // Trees 10 m high
    private const float TreeRadius = 5;
    private const int Culled = -1;
    private const float CharacterThresholdDistance = 24;
    // Wider than Spread, because the walk makes the component sphere of a character up to a quarter larger
    private const float CharacterSpread = 0.3f;

    private readonly ITestOutputHelper output;

    public TestModelLodFlicker(ITestOutputHelper output)
    {
        this.output = output;
    }

    public enum Scenario
    {
        HeadSway,
        Orbit,
        SlowApproach,
        // Skinned characters walk on the spot in front of a still camera
        SkinnedWalk,
    }

    private static readonly Scenario[] CameraPaths = [Scenario.HeadSway, Scenario.Orbit, Scenario.SlowApproach];
    private static readonly float[] Margins = [0, 0.01f, 0.05f, 0.1f];

    [Fact]
    public void CameraPathsFlickerWithoutMargin()
    {
        var total = CameraPaths.Sum(path => Run(path, 0).Flickers);

        Assert.True(total > 0);
    }

    [Theory]
    [InlineData(Scenario.HeadSway)]
    [InlineData(Scenario.Orbit)]
    [InlineData(Scenario.SlowApproach)]
    [InlineData(Scenario.SkinnedWalk)]
    public void NoModelFlickersAtTheDefaultMargin(Scenario scenario)
    {
        Assert.Equal(0, Run(scenario, null).FlickeringModels);
    }

    [Fact]
    public void CameraPathCounts()
    {
        foreach (var path in CameraPaths)
        {
            foreach (var margin in Margins)
                Run(path, margin);
        }
    }

    [Fact]
    public void SkinnedModelCounts()
    {
        foreach (var margin in Margins)
        {
            var smallest = new float[ModelCount];
            var largest = new float[ModelCount];
            Array.Fill(smallest, float.MaxValue);
            Run(Scenario.SkinnedWalk, margin, scene =>
            {
                for (int i = 0; i < ModelCount; i++)
                {
                    var radius = scene.Components[i].BoundingSphere.Radius;
                    smallest[i] = MathF.Min(smallest[i], radius);
                    largest[i] = MathF.Max(largest[i], radius);
                }
            });

            output.WriteLine(FormattableString.Invariant($"Model component sphere radius: {smallest.Min():F3} to {largest.Max():F3} m"));
            // The animation really changes the sphere of every model
            Assert.All(Enumerable.Range(0, ModelCount), i => Assert.True(largest[i] > smallest[i]));
        }
    }

    private Counts Run(Scenario scenario, float? margin, Action<LodScene> onFrame = null)
    {
        using var scene = new LodScene();
        if (margin.HasValue)
            scene.System.LodMargin = margin.Value;
        // The trees stand in every direction of the path, and only LOD shall remove one
        scene.Camera.CullingMode = CameraCullingMode.None;
        switch (scenario)
        {
            case Scenario.Orbit:
                AddTreesAtTheOrbitCenter(scene);
                break;
            case Scenario.SkinnedWalk:
                AddCharacters(scene);
                break;
            default:
                AddForest(scene);
                break;
        }
        scene.Update();

        var counter = new FlickerCounter(scene);
        for (int frame = 0; frame < FrameCount; frame++)
        {
            var time = (float)frame / FrameRate;
            Place(scene.Camera, scenario, time);
            if (scenario == Scenario.SkinnedWalk)
                Walk(scene, time);
            onFrame?.Invoke(scene);
            counter.CollectFrame();
        }

        var counts = counter.Counts;
        output.WriteLine($"{scenario}, margin {margin ?? scene.System.LodMargin:P0}: {counts}");
        return counts;
    }

    /// <summary>
    /// Trees in front of the camera, at most 35 degrees to the side, around the threshold distance.
    /// </summary>
    private static void AddForest(LodScene scene)
    {
        var model = CreateTree(ScreenSize(TreeRadius, ThresholdDistance));
        var random = new Random(Seed);
        for (int i = 0; i < ModelCount; i++)
        {
            var angle = MathUtil.DegreesToRadians(70 * random.NextSingle() - 35);
            var distance = ThresholdDistance * (1 + Spread * (2 * random.NextSingle() - 1));
            scene.Add(model, new Vector3(MathF.Sin(angle), 0, -MathF.Cos(angle)) * distance, TreeRadius);
        }
    }

    /// <summary>
    /// Trees of 5 to 15 m, each with the threshold which it reaches at the radius of the orbit. All stand at its center.
    /// </summary>
    private static void AddTreesAtTheOrbitCenter(LodScene scene)
    {
        var random = new Random(Seed);
        for (int i = 0; i < ModelCount; i++)
        {
            var radius = TreeRadius * (0.5f + random.NextSingle());
            scene.Add(CreateTree(ScreenSize(radius, ThresholdDistance)), Vector3.Zero, radius);
        }
    }

    /// <summary>
    /// Characters 1.8 m high in front of the camera, around the threshold distance. Arms and legs are bones of their own.
    /// </summary>
    private static void AddCharacters(LodScene scene)
    {
        var model = CreateCharacter(ScreenSize(1, CharacterThresholdDistance));
        var random = new Random(Seed);
        for (int i = 0; i < ModelCount; i++)
        {
            var angle = MathUtil.DegreesToRadians(70 * random.NextSingle() - 35);
            var distance = CharacterThresholdDistance * (1 + CharacterSpread * (2 * random.NextSingle() - 1));
            // The middle of a character is at the height of the camera
            var position = new Vector3(MathF.Sin(angle) * distance, -0.9f, -MathF.Cos(angle) * distance);
            scene.Add(model, position);
        }
    }

    /// <summary>
    /// A model with one skinned mesh, two levels and one threshold. Node 0 moves the torso, nodes 1 to 4 the limbs.
    /// </summary>
    private static Model CreateCharacter(float threshold)
    {
        // Shoulders at 1.4 m and hips at 0.9 m
        Vector3[] joints = [Vector3.Zero, new(-0.2f, 1.4f, 0), new(0.2f, 1.4f, 0), new(-0.1f, 0.9f, 0), new(0.1f, 0.9f, 0)];
        var nodes = new ModelNodeDefinition[joints.Length];
        var bones = new MeshBoneDefinition[joints.Length];
        for (int i = 0; i < joints.Length; i++)
        {
            nodes[i] = new ModelNodeDefinition { ParentIndex = i == 0 ? -1 : 0, Flags = ModelNodeFlags.Default };
            nodes[i].Transform.Position = joints[i];
            nodes[i].Transform.Rotation = Quaternion.Identity;
            nodes[i].Transform.Scale = Vector3.One;
            bones[i] = new MeshBoneDefinition { NodeIndex = i, LinkToMeshMatrix = Matrix4x4.CreateTranslation(-joints[i]) };
        }

        var model = CreateTree(threshold);
        model.Skeleton = new Skeleton { Nodes = nodes };
        model.BoundingSphere = new BoundingSphere(new Vector3(0, 0.9f, 0), 1);
        model.BoundingBox = new BoundingBox(new Vector3(-0.4f, 0, -0.4f), new Vector3(0.4f, 1.8f, 0.4f));
        foreach (var mesh in model.Meshes)
        {
            mesh.Skinning = new MeshSkinningDefinition { Bones = bones };
            mesh.BoundingSphere = model.BoundingSphere;
            mesh.BoundingBox = model.BoundingBox;
        }
        return model;
    }

    /// <summary>
    /// The Screen size of a sphere at a distance.
    /// </summary>
    private static float ScreenSize(float radius, float distance) => radius / MathF.Tan(FieldOfView / 2) / distance;

    /// <summary>
    /// A model with two levels and one threshold.
    /// </summary>
    private static Model CreateTree(float threshold)
    {
        return new Model
        {
            Materials = { new Material { Passes = { new MaterialPass() } } },
            Meshes = { TestModelLod.CreateMesh(0), TestModelLod.CreateMesh(1) },
            Lods = { new ModelLod { ScreenSize = threshold } },
        };
    }

    /// <summary>
    /// A walk on the spot at 1 cycle per second, with arms and legs which swing 30 degrees to each side. Each character
    /// starts at its own point of the cycle.
    /// </summary>
    private static void Walk(LodScene scene, float time)
    {
        var random = new Random(Seed);
        foreach (var component in scene.Components)
        {
            var swing = MathUtil.DegreesToRadians(30) * MathF.Sin(MathF.Tau * (time + random.NextSingle()));
            var nodes = component.Skeleton.NodeTransformations;
            // Left arm and right leg swing forwards while right arm and left leg swing back
            nodes[1].Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, swing);
            nodes[2].Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -swing);
            nodes[3].Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -swing);
            nodes[4].Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, swing);
        }
        scene.Update();
    }

    private static void Place(RenderView view, Scenario scenario, float time)
    {
        switch (scenario)
        {
            case Scenario.HeadSway:
                // A standing player: 10 cm to each side at 0.5 Hz, and 5 cm forwards and back at 0.8 Hz
                var head = new Vector3(0.1f * MathF.Sin(MathF.Tau * 0.5f * time), 0, 0.05f * MathF.Sin(MathF.Tau * 0.8f * time));
                LookAt(view, head, head - Vector3.UnitZ);
                break;
            case Scenario.Orbit:
                // One turn in 10 seconds, at the threshold distance from the trees
                var angle = MathF.Tau * time / 10;
                LookAt(view, new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle)) * ThresholdDistance, Vector3.Zero);
                break;
            case Scenario.SlowApproach:
                // Walking pace of 1 m/s, with a vibration of 2 cm to each side at 12 Hz along the way
                var position = new Vector3(0, 0, -time + 0.02f * MathF.Sin(MathF.Tau * 12 * time));
                LookAt(view, position, position - Vector3.UnitZ);
                break;
            case Scenario.SkinnedWalk:
                LookAt(view, Vector3.Zero, -Vector3.UnitZ);
                break;
        }
    }

    private static void LookAt(RenderView view, Vector3 position, Vector3 target)
    {
        view.View = Matrix4x4.CreateLookAt(position, target, Vector3.UnitY);
        view.Projection = Matrix4x4.CreatePerspectiveFieldOfView(FieldOfView, 16f / 9f, 0.1f, 1000);
        view.ViewProjection = view.View * view.Projection;
        view.NearClipPlane = 0.1f;
        view.FarClipPlane = 1000;
    }

    private readonly record struct Counts(int FlickeringModels, int Flickers, int Switches)
    {
        public override string ToString() => $"{FlickeringModels} models flicker, {Flickers} flickers, {Switches} switches";
    }

    /// <summary>
    /// Follows the sequence of distinct levels of every model in the scene.
    /// </summary>
    private sealed class FlickerCounter
    {
        private readonly LodScene scene;
        private readonly Dictionary<object, int> indices = new();
        private readonly int[] frameLevels;
        private readonly int?[] currentLevels;
        private readonly int?[] leftLevels;
        private readonly int[] flickers;
        private int switches;

        public FlickerCounter(LodScene scene)
        {
            this.scene = scene;
            foreach (var component in scene.Components)
                indices.Add(component, indices.Count);
            frameLevels = new int[indices.Count];
            currentLevels = new int?[indices.Count];
            leftLevels = new int?[indices.Count];
            flickers = new int[indices.Count];
        }

        public Counts Counts => new(flickers.Count(count => count > 0), flickers.Sum(), switches);

        public void CollectFrame()
        {
            Array.Fill(frameLevels, Culled);
            scene.Collect(scene.Camera);
            foreach (var renderObject in scene.Camera.RenderObjects)
            {
                var renderMesh = (RenderMesh)renderObject;
                frameLevels[indices[renderMesh.Source]] = renderMesh.Mesh.LodLevel;
            }
            scene.System.Reset();

            for (int i = 0; i < frameLevels.Length; i++)
            {
                var level = frameLevels[i];
                if (currentLevels[i] is int current && current != level)
                {
                    switches++;
                    if (leftLevels[i] == level)
                        flickers[i]++;
                    leftLevels[i] = current;
                }
                currentLevels[i] = level;
            }
        }
    }
}
