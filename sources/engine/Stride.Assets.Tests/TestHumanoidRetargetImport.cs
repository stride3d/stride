// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Stride.Animations;
using Stride.Assets.Models;
using Stride.Assets.Models.Humanoid;
using Stride.Core.Assets;
using Stride.Core.Mathematics;
using Stride.Core.Serialization.Contents;
using Stride.Importer.ThreeD;
using Stride.Rendering;
using Xunit;
using System.Numerics;

namespace Stride.Assets.Tests;

/// <summary>
/// The retargeting of real animation files: the walk of the mannequin pack onto the mannequin itself, and the run of the knight onto the mannequin.
/// </summary>
/// <remarks>
/// The skeleton asset is a copy of the pack's, since the test lanes check out without the samples.
/// </remarks>
public class TestHumanoidRetargetImport
{
    private static readonly string ModelPath = Path.Combine(AppContext.BaseDirectory, "app_data", "Stride.Assets.Tests", "bones", "mannequinModel.fbx");
    private static readonly string AnimationPath = Path.Combine(AppContext.BaseDirectory, "app_data", "Stride.Assets.Tests", "retarget", "Walk.fbx");
    private static readonly string KnightRunPath = Path.Combine(AppContext.BaseDirectory, "app_data", "Stride.Assets.Tests", "retarget", "he03_run.fbx");
    private static readonly string SkeletonPath = Path.Combine(AppContext.BaseDirectory, "app_data", "Stride.Assets.Tests", "retarget", "mannequinModel Skeleton.sdskel");

    [Fact]
    public void SameSkeletonGivesThePlainImport()
    {
        var skeleton = new MeshConverter(null).ConvertSkeleton(ModelPath, ModelPath);
        var fileSkeleton = new MeshConverter(null).ConvertSkeleton(AnimationPath, AnimationPath);
        var animation = new MeshConverter(null).ConvertAnimation(AnimationPath, AnimationPath, 0);
        var mapping = MapMannequin(skeleton);

        var command = new ImportThreeDCommand { Retarget = new() { SourceBones = mapping, TargetBones = mapping } };
        var clip = new AnimationClip { Duration = animation.Duration };
        command.RetargetAnimation(skeleton, fileSkeleton, skeleton, animation.AnimationClips, animation.Duration, clip);

        // A rotation curve per mapped node and the hips position, and the curves of the file on the unmapped nodes under the hips
        var mappedNodes = mapping.Select(x => Array.FindIndex(skeleton.Nodes, n => n.Name == x.NodeName)).ToArray();
        var hips = mappedNodes[mapping.FindIndex(x => x.Bone == HumanoidBone.Hips)];
        var bodyNodes = Enumerable.Range(0, skeleton.Nodes.Length).Where(x => IsUnder(skeleton, x, hips)).ToArray();
        var copiedNodes = bodyNodes.Except(mappedNodes).Where(x => animation.AnimationClips.ContainsKey(skeleton.Nodes[x].Name)).ToArray();
        Assert.NotEmpty(copiedNodes);
        var copiedChannels = copiedNodes.Sum(x => animation.AnimationClips[skeleton.Nodes[x].Name].Channels.Count);
        Assert.Equal(mappedNodes.Length + 1 + copiedChannels, clip.Channels.Count);
        var hipsPositions = Curve<Vector3>(clip, $"[ModelComponent.Key].Skeleton.NodeTransformations[{hips}].Transform.Position");
        Assert.True(hipsPositions.KeyFrames.Count > 10);

        var plainLocals = new TransformTRS[skeleton.Nodes.Length];
        var retargetedLocals = new TransformTRS[skeleton.Nodes.Length];
        var plainWorld = new Matrix4x4[skeleton.Nodes.Length];
        var retargetedWorld = new Matrix4x4[skeleton.Nodes.Length];
        for (var key = 0; key < hipsPositions.KeyFrames.Count; ++key)
        {
            var time = hipsPositions.KeyFrames[key].Time;

            // The plain import plays the curves of the file on the nodes of the same name
            PlayFile(skeleton, animation.AnimationClips, time, plainLocals);
            for (var i = 0; i < skeleton.Nodes.Length; ++i)
                retargetedLocals[i] = skeleton.Nodes[i].Transform;

            // The retargeted clip: every curve is keyed at the same times
            foreach (var (channelName, channel) in clip.Channels)
            {
                var node = int.Parse(channelName.Split('[', ']')[3]);
                var curve = clip.Curves[channel.CurveIndex];
                if (channelName.EndsWith(".Rotation", StringComparison.Ordinal))
                {
                    var keyFrame = ((AnimationCurve<Quaternion>)curve).KeyFrames[key];
                    Assert.Equal(time, keyFrame.Time);
                    retargetedLocals[node].Rotation = keyFrame.Value;
                }
                else
                {
                    var keyFrame = ((AnimationCurve<Vector3>)curve).KeyFrames[key];
                    Assert.Equal(time, keyFrame.Time);
                    if (channelName.EndsWith(".Position", StringComparison.Ordinal))
                        retargetedLocals[node].Position = keyFrame.Value;
                    else
                        retargetedLocals[node].Scale = keyFrame.Value;
                }
            }

            HumanoidRetargeter.ComputeWorldMatrices(skeleton.Nodes, plainLocals, plainWorld);
            HumanoidRetargeter.ComputeWorldMatrices(skeleton.Nodes, retargetedLocals, retargetedWorld);
            foreach (var node in bodyNodes)
            {
                plainWorld[node].Decompose(out _, out Quaternion expected, out var expectedPosition);
                retargetedWorld[node].Decompose(out _, out Quaternion actual, out var actualPosition);
                TestHumanoidRetarget.AssertClose(expected, actual, 1e-3f, $"{skeleton.Nodes[node].Name} at {time}");
                Assert.True(Vector3.Distance(expectedPosition, actualPosition) < 1e-3f, $"{skeleton.Nodes[node].Name} at {time}: expected {expectedPosition}, got {actualPosition}");
            }
        }
    }

    private static bool IsUnder(Skeleton skeleton, int node, int ancestor)
    {
        for (; node >= 0; node = skeleton.Nodes[node].ParentIndex)
        {
            if (node == ancestor)
                return true;
        }
        return false;
    }

    [Fact]
    public void OptionalBoneTheFileLacksIsLeftUnmapped()
    {
        var skeleton = new MeshConverter(null).ConvertSkeleton(ModelPath, ModelPath);
        var fileSkeleton = new MeshConverter(null).ConvertSkeleton(AnimationPath, AnimationPath);
        var animation = new MeshConverter(null).ConvertAnimation(AnimationPath, AnimationPath, 0);
        var mapping = MapMannequin(skeleton);

        // The source skeleton has a left eye that the file does not animate
        var head = Array.FindIndex(skeleton.Nodes, x => x.Name == mapping.Single(m => m.Bone == HumanoidBone.Head).NodeName);
        var eye = new ModelNodeDefinition { Name = "LeftEyeOfSource", ParentIndex = head, Transform = new TransformTRS { Rotation = Quaternion.Identity, Scale = Vector3.One } };
        var source = new Skeleton { Nodes = [.. skeleton.Nodes, eye] };
        var sourceMapping = mapping.Append(new HumanoidBoneMapping { Bone = HumanoidBone.LeftEye, NodeName = eye.Name }).ToList();

        var expected = new AnimationClip { Duration = animation.Duration };
        new ImportThreeDCommand { Retarget = new() { SourceBones = mapping, TargetBones = mapping } }
            .RetargetAnimation(skeleton, fileSkeleton, skeleton, animation.AnimationClips, animation.Duration, expected);
        var actual = new AnimationClip { Duration = animation.Duration };
        new ImportThreeDCommand { Retarget = new() { SourceBones = sourceMapping, TargetBones = mapping } }
            .RetargetAnimation(source, fileSkeleton, skeleton, animation.AnimationClips, animation.Duration, actual);

        Assert.Equal(expected.Channels.Keys.Order(), actual.Channels.Keys.Order());
    }

    [Fact]
    public void ImportDependsOnItsSkeletons()
    {
        var command = new ImportThreeDCommand { Mode = ImportModelCommand.ExportMode.Animation, SourcePath = AnimationPath, SkeletonUrl = "Models/Target Skeleton" };
        var file = new ObjectUrl(UrlType.File, command.SourcePath);
        var target = new ObjectUrl(UrlType.Content, "Models/Target Skeleton");
        Assert.Equal([file, target], command.GetInputFiles());

        command.Retarget = new() { SourceSkeletonUrl = "Mocap/Source Skeleton" };
        Assert.Equal([file, target, new ObjectUrl(UrlType.Content, "Mocap/Source Skeleton")], command.GetInputFiles());

        command.Retarget = null;
        command.SkeletonUrl = null;
        Assert.Equal([file], command.GetInputFiles());

        command.Mode = ImportModelCommand.ExportMode.Model;
        command.SkeletonUrl = "Models/Target Skeleton";
        Assert.Equal([file, target], command.GetInputFiles());
    }

    [Fact]
    public void MannequinSkeletonMapsItsHumanoidBones()
    {
        var asset = LoadMannequinSkeleton();

        Assert.Empty(HumanoidBones.GetMissingRequired(asset.HumanoidBones));
        Assert.Equal(asset.HumanoidBones.Count, asset.HumanoidBones.Select(x => x.Bone).Distinct().Count());
        Assert.All(asset.HumanoidBones, x => Assert.True(asset.Nodes.Single(n => n.Name == x.NodeName).Preserve, x.NodeName));
        // Its node names are the CAT names: auto-map finds the same bones
        Assert.Equal(HumanoidAutoMapper.Map(asset.Nodes, out _).OrderBy(x => x.Key).Select(x => (x.Key, x.Value)),
            asset.HumanoidBones.OrderBy(x => x.Bone).Select(x => (x.Bone, x.NodeName)));
    }

    [Fact]
    public void HeadOfTheMannequinTurnsWithTheHeadOfAnotherRig()
    {
        var knight = new MeshConverter(null).ConvertSkeleton(KnightRunPath, KnightRunPath);
        var animation = new MeshConverter(null).ConvertAnimation(KnightRunPath, KnightRunPath, 0);
        var mannequin = new MeshConverter(null).ConvertSkeleton(ModelPath, ModelPath);
        var knightBones = MapKnight(knight);
        var mannequinBones = MapMannequin(mannequin);

        var clip = new AnimationClip { Duration = animation.Duration };
        new ImportThreeDCommand { Retarget = new() { SourceBones = knightBones, TargetBones = mannequinBones } }
            .RetargetAnimation(knight, knight, mannequin, animation.AnimationClips, animation.Duration, clip);

        // The head the skin follows: the mapped head, or its nearest ancestor that moves vertices
        var skinBones = new MeshConverter(null).Convert(ModelPath, ModelPath, false).Meshes
            .Where(x => x.Skinning != null).SelectMany(x => x.Skinning.Bones).Select(x => x.NodeIndex).ToHashSet();
        var head = NodeOf(mannequin, mannequinBones, HumanoidBone.Head);
        while (!skinBones.Contains(head))
            head = mannequin.Nodes[head].ParentIndex;
        var chest = NodeOf(mannequin, mannequinBones, HumanoidBone.UpperChest);
        var knightHead = NodeOf(knight, knightBones, HumanoidBone.Head);
        var knightChest = NodeOf(knight, knightBones, HumanoidBone.Chest);

        // How far each head turns from its rest against its chest, over the run
        var knightLocals = new TransformTRS[knight.Nodes.Length];
        var mannequinLocals = mannequin.Nodes.Select(x => x.Transform).ToArray();
        var knightRest = HeadInChest(knight, knight.Nodes.Select(x => x.Transform).ToArray(), knightChest, knightHead);
        var mannequinRest = HeadInChest(mannequin, mannequinLocals, chest, head);
        var knightTurns = new List<float>();
        var mannequinTurns = new List<float>();
        var hips = NodeOf(mannequin, mannequinBones, HumanoidBone.Hips);
        var hipsPositions = Curve<Vector3>(clip, $"[ModelComponent.Key].Skeleton.NodeTransformations[{hips}].Transform.Position");
        for (var key = 0; key < hipsPositions.KeyFrames.Count; ++key)
        {
            // Every curve of the retargeted clip is keyed at the same times
            foreach (var (channelName, channel) in clip.Channels)
            {
                if (clip.Curves[channel.CurveIndex] is AnimationCurve<Quaternion> rotation)
                    mannequinLocals[int.Parse(channelName.Split('[', ']')[3])].Rotation = rotation.KeyFrames[key].Value;
            }
            PlayFile(knight, animation.AnimationClips, hipsPositions.KeyFrames[key].Time, knightLocals);
            knightTurns.Add(TurnAngle(Quaternion.Concatenate(HeadInChest(knight, knightLocals, knightChest, knightHead), Quaternion.Inverse(knightRest))));
            mannequinTurns.Add(TurnAngle(Quaternion.Concatenate(HeadInChest(mannequin, mannequinLocals, chest, head), Quaternion.Inverse(mannequinRest))));
        }

        var knightRange = knightTurns.Max() - knightTurns.Min();
        var mannequinRange = mannequinTurns.Max() - mannequinTurns.Min();
        Assert.True(knightRange > 20, $"the knight's head turns {knightRange} degrees");
        Assert.True(mannequinRange > knightRange / 2, $"the mannequin's head turns {mannequinRange} degrees, the knight's {knightRange}");
    }

    private static SkeletonAsset LoadMannequinSkeleton() => AssetFileSerializer.Load<SkeletonAsset>(SkeletonPath).Asset;

    /// <summary>
    /// The humanoid bones of the knight, whose node names no preset of Auto-map knows.
    /// </summary>
    private static List<HumanoidBoneMapping> MapKnight(Skeleton skeleton)
    {
        var bones = new List<HumanoidBoneMapping>();
        void Map(HumanoidBone bone, string name) => bones.Add(new HumanoidBoneMapping
        {
            Bone = bone,
            NodeName = skeleton.Nodes.Single(x => x.Name == name || x.Name.EndsWith(":" + name, StringComparison.Ordinal)).Name,
        });

        Map(HumanoidBone.Hips, "CenterRoot");
        Map(HumanoidBone.Spine, "CenterSpineA");
        Map(HumanoidBone.Chest, "CenterSpineB");
        Map(HumanoidBone.Neck, "CenterNeck");
        Map(HumanoidBone.Head, "CenterHead");
        foreach (var side in new[] { "Left", "Right" })
        {
            foreach (var (bone, node) in new[] { ("Shoulder", "Collar"), ("UpperArm", "Shoulder"), ("LowerArm", "Elbow"), ("Hand", "Hand"), ("UpperLeg", "Hip"), ("LowerLeg", "Knee"), ("Foot", "Foot"), ("Toes", "MiddleToe") })
                Map(Enum.Parse<HumanoidBone>(side + bone), side + node);
        }
        return bones;
    }

    private static int NodeOf(Skeleton skeleton, List<HumanoidBoneMapping> bones, HumanoidBone bone)
        => Array.FindIndex(skeleton.Nodes, x => x.Name == bones.Single(b => b.Bone == bone).NodeName);

    /// <summary>
    /// Plays the curves of an animation file on the nodes of the same name, from the rest pose.
    /// </summary>
    private static void PlayFile(Skeleton skeleton, Dictionary<string, AnimationClip> clips, CompressedTimeSpan time, TransformTRS[] locals)
    {
        for (var i = 0; i < skeleton.Nodes.Length; ++i)
            locals[i] = skeleton.Nodes[i].Transform;
        foreach (var (nodeName, nodeClip) in clips)
        {
            var node = Array.FindIndex(skeleton.Nodes, x => x.Name == nodeName);
            if (node < 0)
                continue;
            foreach (var (channelName, channel) in nodeClip.Channels)
            {
                var curve = nodeClip.Curves[channel.CurveIndex];
                if (channelName == "Transform.Position")
                    locals[node].Position = ImportModelCommand.Sample((AnimationCurve<Vector3>)curve, time, Vector3.Lerp);
                else if (channelName == "Transform.Rotation")
                    locals[node].Rotation = ImportModelCommand.Sample((AnimationCurve<Quaternion>)curve, time, (a, b, amount) => Quaternion.Slerp(a, b, amount));
                else if (channelName == "Transform.Scale")
                    locals[node].Scale = ImportModelCommand.Sample((AnimationCurve<Vector3>)curve, time, Vector3.Lerp);
            }
        }
    }

    private static Quaternion HeadInChest(Skeleton skeleton, TransformTRS[] locals, int chest, int head)
    {
        var world = new Matrix4x4[skeleton.Nodes.Length];
        HumanoidRetargeter.ComputeWorldMatrices(skeleton.Nodes, locals, world);
        world[chest].Decompose(out _, out Quaternion chestRotation, out _);
        world[head].Decompose(out _, out Quaternion headRotation, out _);
        return Quaternion.Concatenate(headRotation, Quaternion.Inverse(chestRotation));
    }

    private static float TurnAngle(Quaternion rotation)
    {
        rotation = Quaternion.Normalize(rotation);
        return 2 * MathF.Acos(Math.Min(1, MathF.Abs(rotation.W))) * 180 / MathF.PI;
    }

    /// <summary>
    /// The humanoid bones of the mannequin, as in its skeleton asset.
    /// </summary>
    private static List<HumanoidBoneMapping> MapMannequin(Skeleton skeleton)
    {
        var mapping = LoadMannequinSkeleton().HumanoidBones;
        Assert.All(mapping, x => Assert.Contains(skeleton.Nodes, n => n.Name == x.NodeName));
        return mapping;
    }

    private static AnimationCurve<T> Curve<T>(AnimationClip clip, string channel)
        => (AnimationCurve<T>)clip.Curves[clip.Channels[channel].CurveIndex];
}
