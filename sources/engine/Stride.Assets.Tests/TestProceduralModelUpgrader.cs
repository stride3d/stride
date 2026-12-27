// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using Stride.Core.Assets;
using Stride.Core.Diagnostics;
using Xunit;

namespace Stride.Assets.Tests;

public class TestProceduralModelUpgrader
{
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
