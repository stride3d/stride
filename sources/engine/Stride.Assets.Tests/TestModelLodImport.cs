// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Stride.Assets.Models;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization.Contents;
using Stride.Rendering;
using Xunit;

namespace Stride.Assets.Tests;

/// <summary>
/// Meshes named with a <c>_LOD&lt;n&gt;</c> suffix import as the LOD levels of the model.
/// </summary>
public sealed class TestModelLodImport : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("stride-model-lod-import-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void GltfMeshNamesGiveTheLevels()
    {
        var model = Import("model.gltf", Gltf(["Rock_LOD0", "Rock_LOD1"]));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel).Order());
    }

    [Fact]
    public void GltfNodeNamesGiveTheLevelsOfMeshesWithoutSuffix()
    {
        var model = Import("model.gltf", Gltf(["Rock", "Rock"], nodeNames: ["Rock_LOD0", "Rock_LOD1"]));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel).Order());
    }

    // The importer adds _1, _2 to names that occur more than once, and Assimp adds -0, -1 to the primitives of a glTF mesh
    [Theory]
    [InlineData(1, new[] { 0, 1, 1 })]
    [InlineData(2, new[] { 0, 0, 1, 1, 1, 1 })]
    public void GltfSuffixesAddedByTheImportKeepTheLevel(int primitives, int[] levels)
    {
        var model = Import("model.gltf", Gltf(["Rock_LOD0", "Rock_LOD1", "Rock_LOD1"], primitives: primitives));

        Assert.Equal(levels, model.Meshes.Select(x => x.LodLevel).Order());
    }

    [Fact]
    public void GltfDuplicateNodeNamesKeepTheLevel()
    {
        var model = Import("model.gltf", Gltf(["Rock", "Rock", "Rock"], nodeNames: ["Rock_LOD0", "Rock_LOD1", "Rock_LOD1"]));

        Assert.Equal([0, 1, 1], model.Meshes.Select(x => x.LodLevel).Order());
    }

    [Theory]
    [InlineData(new[] { "Rock_LOD2" }, new[] { 0 })]
    [InlineData(new[] { "Rock_LOD0", "Rock_LOD2" }, new[] { 0, 1 })]
    [InlineData(new[] { "Rock_LOD1", "Rock_LOD3", "Rock_LOD7" }, new[] { 0, 1, 2 })]
    [InlineData(new[] { "Rock_LOD2000000000" }, new[] { 0 })]
    public void TheLevelsOfAModelAreNumberedFrom0WithoutGaps(string[] meshNames, int[] levels)
    {
        var model = Import("model.gltf", Gltf(meshNames));

        Assert.Equal(levels, model.Meshes.Select(x => x.LodLevel).Order());
    }

    [Fact]
    public void NamesWithoutSuffixImportAtLevel0()
    {
        var model = Import("model.gltf", Gltf(["Rock", "RockLOD1", "Rock_LOD1a", "Rock_LOD"], nodeNames: ["node0", "node1", "node2", "node3"]));

        Assert.Equal([0, 0, 0, 0], model.Meshes.Select(x => x.LodLevel));
        Assert.All(model.Meshes, x => Assert.Equal(3, x.Draw.DrawCount));
    }

    // Only meshes with 32-bit indices, so of more than 65535 vertices, are combined into one
    private const int LargeMeshTriangles = 22000;

    [Fact]
    public void LargeMeshesWithoutSuffixAreCombined()
    {
        var model = Import("model.gltf", Gltf(["Rock", "Rock"], triangles: LargeMeshTriangles));

        var mesh = Assert.Single(model.Meshes);
        Assert.Equal(2 * 3 * LargeMeshTriangles, mesh.Draw.DrawCount);
    }

    [Fact]
    public void LargeMeshesOfDifferentLevelsStaySeparate()
    {
        var model = Import("model.gltf", Gltf(["Rock_LOD0", "Rock_LOD1"], triangles: LargeMeshTriangles));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel).Order());
        Assert.All(model.Meshes, x => Assert.Equal(3 * LargeMeshTriangles, x.Draw.DrawCount));
    }

    [Fact]
    public void FbxMeshNamesOnOneNodeGiveTheLevels()
    {
        var model = Import("model.fbx", Fbx(geometryNames: ["Rock_lod0", "Rock_lod1"], nodeNames: ["Rock"]));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel).Order());
    }

    [Fact]
    public void FbxDuplicateNodeNamesKeepTheLevel()
    {
        var model = Import("model.fbx", Fbx(geometryNames: ["", "", ""], nodeNames: ["Rock_LOD0", "Rock_LOD1", "Rock_LOD1"]));

        Assert.Equal([0, 1, 1], model.Meshes.Select(x => x.LodLevel).Order());
    }

    // Imports the file with a default model asset, which runs the merge step
    private Model Import(string fileName, string content)
    {
        var assets = Directory.CreateDirectory(Path.Combine(folder, "Assets")).FullName;
        File.WriteAllText(Path.Combine(assets, fileName), content);
        var asset = new ModelAsset { Source = fileName };
        var package = new Package { FullPath = Path.Combine(folder, "Game" + Package.PackageFileExtension), Meta = { Name = "Game" } };
        var item = new AssetItem("Model", asset);
        package.Assets.Add(item);

        using var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        context.SetGameSettingsAsset(GameSettingsFactory.Create());
        var result = new ModelAssetCompiler().Prepare(context, item);
        Assert.False(result.HasErrors, result.ToText());

        var buildPath = Path.Combine(folder, "Build");
        var logger = new LoggerResult();
        Builder.OpenObjectDatabase(buildPath, "index");
        try
        {
            using var builder = new Builder(logger, buildPath, "index") { ThreadCount = 1 };
            builder.Root.Add(result.BuildSteps);
            Assert.True(builder.Run(Builder.Mode.Build) == BuildResultCode.Successful, logger.ToText());
            builder.WriteIndexFile(true);

            using var index = ContentIndexMap.NewTool("index");
            index.LoadNewValues();
            var contentManager = new ContentManager(new DatabaseFileProviderService(new DatabaseFileProvider(index, Builder.ObjectDatabase)));
            return contentManager.Load<Model>("Model");
        }
        finally
        {
            Builder.CloseObjectDatabase();
        }
    }

    // A glTF scene with a root node per mesh name, all with the same material. Each primitive has the same separate triangles.
    private static string Gltf(string[] meshNames, string[] nodeNames = null, int primitives = 1, int triangles = 1)
    {
        var positions = new float[9 * triangles];
        for (var i = 0; i < triangles; i++)
        {
            float[] triangle = [i, 0, 0, i + 0.5f, 0, 0, i, 1, 0];
            triangle.CopyTo(positions, 9 * i);
        }
        var byteLength = sizeof(float) * positions.Length;
        var data = Convert.ToBase64String(MemoryMarshal.AsBytes(positions.AsSpan()));
        nodeNames ??= meshNames.Select((_, i) => "node" + i).ToArray();
        var primitive = new { attributes = new { POSITION = 0 }, material = 0 };
        return JsonSerializer.Serialize(new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = Enumerable.Range(0, meshNames.Length).ToArray() } },
            nodes = meshNames.Select((_, i) => new { mesh = i, name = nodeNames[i] }).ToArray(),
            meshes = meshNames.Select(name => new { name, primitives = Enumerable.Repeat(primitive, primitives).ToArray() }).ToArray(),
            materials = new[] { new { name = "Stone" } },
            buffers = new[] { new { byteLength, uri = "data:application/octet-stream;base64," + data } },
            bufferViews = new[] { new { buffer = 0, byteLength } },
            accessors = new[] { new { bufferView = 0, componentType = 5126, count = 3 * triangles, type = "VEC3", min = new[] { 0f, 0, 0 }, max = new[] { triangles - 0.5f, 1, 0 } } },
        });
    }

    // An ASCII FBX scene with one triangle per geometry and one material. A single node has all the geometries, else each node has its own.
    private static string Fbx(string[] geometryNames, string[] nodeNames)
    {
        var text = new StringBuilder();
        void Line(string line) => text.Append(line).Append('\n');

        Line("; FBX 7.4.0 project file");
        Line("FBXHeaderExtension: { FBXHeaderVersion: 1003 FBXVersion: 7400 }");
        Line("Objects: {");
        for (var i = 0; i < geometryNames.Length; i++)
        {
            Line($"Geometry: {10 + i}, \"Geometry::{geometryNames[i]}\", \"Mesh\" {{");
            Line("Vertices: *9 { a: 0,0,0,1,0,0,0,1,0 }");
            Line("PolygonVertexIndex: *3 { a: 0,1,-3 }");
            Line("GeometryVersion: 124");
            Line("}");
        }
        for (var i = 0; i < nodeNames.Length; i++)
            Line($"Model: {20 + i}, \"Model::{nodeNames[i]}\", \"Mesh\" {{ Version: 232 }}");
        Line("Material: 40, \"Material::stone\", \"\" { Version: 102 }");
        Line("}");
        Line("Connections: {");
        for (var i = 0; i < nodeNames.Length; i++)
        {
            Line($"C: \"OO\",{20 + i},0");
            Line($"C: \"OO\",40,{20 + i}");
        }
        for (var i = 0; i < geometryNames.Length; i++)
            Line($"C: \"OO\",{10 + i},{20 + (nodeNames.Length == 1 ? 0 : i)}");
        Line("}");
        return text.ToString();
    }
}
