// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Text;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Xunit;

namespace Stride.Assets.Tests;

/// <summary>
/// Tests the upgrades that name model nodes as the importer does: skeletons 2.1.0.0, and the node links of scenes and
/// prefabs 3.1.0.2.
/// </summary>
public class TestNodeNameUpgraders
{
    [Fact]
    public void NodeWithASpaceTakesTheImportersName()
    {
        var upgraded = Upgrade("mannequinModel Skeleton.sdskel", Skeleton(
            ("backplaterightup", 2, true),
            ("back platerightdown", 3, false)));

        Assert.Contains("{Name: backplaterightdown, Depth: 3, Preserve: false}", upgraded);
        Assert.Contains("{Name: backplaterightup, Depth: 2}", upgraded);
        Assert.Contains("SerializedVersion: {Stride: 2.1.0.0}", upgraded);
    }

    [Fact]
    public void HumanoidBoneFollowsItsNode()
    {
        var upgraded = Upgrade("Biped Skeleton.sdskel", Skeleton([("Bip01 L Hand", 1, true), ("Bip01 Head", 1, true)], ("LeftHand", "Bip01 L Hand"), ("Head", "Bip01 Head")));

        Assert.Contains("{Bone: LeftHand, NodeName: Bip01LHand}", upgraded);
        Assert.Contains("{Bone: Head, NodeName: Bip01Head}", upgraded);
        Assert.DoesNotContain("Bip01 ", upgraded);
    }

    [Fact]
    public void NodesThatCleanToTheSameNameAreLeftForAReimport()
    {
        var upgraded = Upgrade("Collision Skeleton.sdskel", Skeleton(("back plate", 1, true), ("backplate", 1, true)));

        Assert.Contains("{Name: back plate, Depth: 1}", upgraded);
        Assert.Contains("{Name: backplate, Depth: 1}", upgraded);
    }

    [Theory]
    [InlineData("!ModelNodeLinkComponent")]
    [InlineData("!UIElementLinkComponent")]
    [InlineData("!RigidbodyComponent")]
    public void NodeLinkTakesTheImportersName(string tag)
    {
        var upgraded = Upgrade("MainScene.sdscene", Scene(tag, "Bip01 L Hand"));

        Assert.Contains("NodeName: Bip01LHand", upgraded);
        Assert.Contains("SerializedVersion: {Stride: 3.1.0.2}", upgraded);
    }

    [Fact]
    public void SpriteStudioNodeKeepsItsName()
    {
        var upgraded = Upgrade("MainScene.sdscene", Scene("!SpriteStudioNodeLinkComponent", "Bip01 L Hand"));

        Assert.Contains("NodeName: Bip01 L Hand", upgraded);
    }

    [Fact]
    public void ProceduralCapsuleKeepsOldDefaults()
    {
        var upgraded = Upgrade("CapsuleModel.sdpromodel", ProceduralModelAssetCapsuleWithDefaultLengthAndRadius());
        Assert.Contains("Length: 0.5", upgraded);
        Assert.Contains("Radius: 0.35", upgraded);
    }

    [Fact]
    public void ProceduralCapsuleKeepsOldNonDefaultValues()
    {
        var upgraded = Upgrade("CapsuleModel.sdpromodel", ProceduralModelAssetCapsuleWithExistingLengthAndRadius());
        Assert.Contains("Length: 2.0", upgraded);
        Assert.Contains("Radius: 0.2", upgraded);
    }

    private static string Skeleton(params (string Name, int Depth, bool Preserve)[] nodes) => Skeleton(nodes, []);

    private static string Skeleton((string Name, int Depth, bool Preserve)[] nodes, params (string Bone, string Node)[] bones)
    {
        var yaml = new StringBuilder("""
            !Skeleton
            Id: 1ce3c383-bb85-42f5-8341-626ccb59dbf8
            SerializedVersion: {Stride: 2.0.0.0}
            Tags: []
            Source: Models/mannequinModel.fbx
            PivotPosition: {X: 0.0, Y: 0.0, Z: 0.0}
            Nodes:

            """);
        for (var i = 0; i < nodes.Length; ++i)
            yaml.Append($"    {i + 1:x32}: {{Name: {nodes[i].Name}, Depth: {nodes[i].Depth}{(nodes[i].Preserve ? "" : ", Preserve: false")}}}\n");
        if (bones.Length > 0)
        {
            yaml.Append("HumanoidBones:\n");
            for (var i = 0; i < bones.Length; ++i)
                yaml.Append($"    {i + 101:x32}: {{Bone: {bones[i].Bone}, NodeName: {bones[i].Node}}}\n");
        }
        return yaml.ToString();
    }

    private static string Scene(string componentTag, string nodeName) => $$"""
        !SceneAsset
        Id: 8f0d1c7a-4f3e-4f63-9a4e-0b8d5f6f1a01
        SerializedVersion: {Stride: 3.1.0.1}
        Tags: []
        ChildrenIds: []
        Offset: {X: 0.0, Y: 0.0, Z: 0.0}
        Hierarchy:
            RootParts:
                - ref!! 5d3f2c1b-7a6e-4b8d-9c0f-1e2d3c4b5a02
            Parts:
                -   Entity:
                        Id: 5d3f2c1b-7a6e-4b8d-9c0f-1e2d3c4b5a02
                        Name: Sword
                        Components:
                            00000000000000000000000000000001: !TransformComponent
                                Id: 6e4a3d2c-8b7f-4c9e-a01f-2f3e4d5c6b03
                                Position: {X: 0.0, Y: 0.0, Z: 0.0}
                                Rotation: {X: 0.0, Y: 0.0, Z: 0.0, W: 1.0}
                                Scale: {X: 1.0, Y: 1.0, Z: 1.0}
                                Children: {}
                            00000000000000000000000000000002: {{componentTag}}
                                Id: 7f5b4e3d-9c80-4daf-b120-3f4e5d6c7d04
                                NodeName: {{nodeName}}

        """;

    private static string ProceduralModelAssetCapsuleWithDefaultLengthAndRadius() => """
        !ProceduralModelAsset
        Id: e605b0eb-9e73-4f87-ba69-4aed6d80c7c9
        SerializedVersion: {Stride: 2.0.0.0}
        Tags: []
        Type: !CapsuleProceduralModel
            Scale: {X: 1.0, Y: 1.0, Z: 1.0}
            UvScale: {X: 1.0, Y: 1.0}
            LocalOffset: {X: 0.0, Y: 0.0, Z: 0.0}
            NumberOfTextureCoordinates: 10
        """;

    private static string ProceduralModelAssetCapsuleWithExistingLengthAndRadius() => """
        !ProceduralModelAsset
        Id: e605b0eb-9e73-4f87-ba69-4aed6d80c7c9
        SerializedVersion: {Stride: 2.0.0.0}
        Tags: []
        Type: !CapsuleProceduralModel
            Length: 2.0
            Radius: 0.2
            Scale: {X: 1.0, Y: 1.0, Z: 1.0}
            UvScale: {X: 1.0, Y: 1.0}
            LocalOffset: {X: 0.0, Y: 0.0, Z: 0.0}
            NumberOfTextureCoordinates: 10
        """;

    private static string Upgrade(string fileName, string yaml)
    {
        var directory = Path.Combine(Path.GetTempPath(), "StrideTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, fileName);
            File.WriteAllText(path, yaml);

            var logger = new LoggerResult();
            var file = new PackageLoadingAssetFile(path, directory);
            var context = new AssetMigrationContext(null, file.ToReference(), file.FilePath.ToOSPath(), logger);
            Assert.True(AssetMigration.MigrateAssetIfNeeded(context, file, "Stride"), $"{fileName} should need the upgrade.");
            Assert.False(logger.HasErrors, logger.ToText());
            return Encoding.UTF8.GetString(file.AssetContent);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
