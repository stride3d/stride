// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using Stride.GameStudio.Plugin;
using Xunit;

namespace Stride.GameStudio.Tests;

/// <summary>
/// The clean-up of the shared asset-build cache that Game Studio runs at start (<see cref="StrideEditorPlugin.CollectBuildCache"/>).
/// </summary>
public sealed class TestBuildCacheCollection
{
    [Fact]
    public void TheBuildCacheCollectionKeepsOnlyTheLastBlobOfARewrittenUrl()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Stride.GameStudio.Tests", Guid.NewGuid().ToString("N"));
        var replaced = CreateStaleBlob(directory, "11111111111111111111111111111111");
        var current = CreateStaleBlob(directory, "22222222222222222222222222222222");
        var other = CreateStaleBlob(directory, "33333333333333333333333333333333");
        // The effect cache appends to its index each time a link changes
        File.WriteAllLines(Path.Combine(directory, "db", "index.effects"),
        [
            "__shaders_bytecode__/aaaa 11111111111111111111111111111111",
            "__shaders_bytecode__/bbbb 33333333333333333333333333333333",
            "__shaders_bytecode__/aaaa 22222222222222222222222222222222",
        ]);
        try
        {
            StrideEditorPlugin.CollectBuildCache(directory);

            Assert.False(File.Exists(replaced));
            Assert.True(File.Exists(current));
            Assert.True(File.Exists(other));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void TheBuildCacheCollectionKeepsTheBlobsOfUrlsWithSpaces()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Stride.GameStudio.Tests", Guid.NewGuid().ToString("N"));
        var skybox = CreateStaleBlob(directory, "44444444444444444444444444444444");
        var texture = CreateStaleBlob(directory, "55555555555555555555555555555555");
        File.WriteAllLines(Path.Combine(directory, "db", "index.Game.Windows.Windows.Direct3D11"),
        [
            "/Game/Skybox 44444444444444444444444444444444",
            "/Game/Skybox Texture 55555555555555555555555555555555",
        ]);
        try
        {
            StrideEditorPlugin.CollectBuildCache(directory);

            Assert.True(File.Exists(skybox));
            Assert.True(File.Exists(texture));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Creates the object file of <paramref name="id"/> in the build cache, old enough to be deleted unless an index lists it.
    /// </summary>
    private static string CreateStaleBlob(string directory, string id)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "db", id[..2])).FullName;
        var path = Path.Combine(folder, id[2..]);
        File.WriteAllText(path, id);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(365));
        return path;
    }
}
