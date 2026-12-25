// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Stride.Assets.Entities;
using Stride.Assets.Models;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;
using Stride.Engine;
using Stride.Graphics.Data;
using Stride.Rendering;
using Xunit;

namespace Stride.Assets.Tests;

/// <summary>
/// A prefab model asset merges the meshes of its source models.
/// </summary>
public sealed class TestPrefabModelCompile : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("stride-prefab-model-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void SourceModelsWithoutLevelsCompileToTheSameMeshes()
    {
        var sources = new[] { Source("Rock", ("Rock", 2)), Source("Grass", ("Grass", 1)) };

        var model = Compile(sources, [], Entity("Rock", 0), Entity("Grass", 10), Entity("Rock", 20, scaleX: -1), Entity("Grass", 30, castShadows: false));

        // The values are those of the compiler before it knew LOD levels
        Assert.Equal(
            "materials 2, bounds <0, 0, 0> <30.5, 1, 0> radius 15.437986\n" +
            "level 0, material 0, bounds <0, 0, 0> <20, 1, 0>: 0,1 0.5,0 0,0 1,1 1.5,0 1,0 10,1 10.5,0 10,0 20,1 20,0 19.5,0 19,1 19,0 18.5,0\n" +
            "level 0, material 1, bounds <30, 0, 0> <30.5, 1, 0>: 30,1 30.5,0 30,0\n",
            Describe(model));
    }

    [Fact]
    public void WithoutEntriesOnlyLevel0IsBuilt()
    {
        var sources = new[] { Source("Rock", ("Rock_LOD0", 2), ("Rock_LOD1", 1)) };

        var model = Compile(sources, [], Entity("Rock", 0), Entity("Rock", 10));

        Assert.Equal([0], model.Meshes.Select(x => x.LodLevel));
        Assert.Equal([0, 0.5f, 1, 1.5f, 10, 10.5f, 11, 11.5f], CornersX(model.Meshes[0]));
        Assert.Empty(model.Lods);
    }

    [Fact]
    public void WithEntriesEachLevelHasItsMeshes()
    {
        var sources = new[] { Source("Rock", ("Rock_LOD0", 2), ("Rock_LOD1", 1)), Source("Grass", ("Grass", 1)) };

        var model = Compile(sources, [0.5f, 0.1f], Entity("Rock", 0), Entity("Grass", 10));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel));
        Assert.Equal([0, 0.5f, 1, 1.5f, 10, 10.5f], CornersX(model.Meshes[0]));
        Assert.Equal([0, 0.5f, 10, 10.5f], CornersX(model.Meshes[1]));
        Assert.Single(model.Materials);
        Assert.Equal([0.5f, 0.1f], model.Lods.Select(x => x.ScreenSize));
    }

    [Theory]
    [InlineData(new float[0], new[] { 3 })]
    [InlineData(new[] { 0f, 0.5f }, new[] { 3 })]
    [InlineData(new[] { 0.5f }, new[] { 3, 2 })]
    [InlineData(new[] { 0.5f, 0f }, new[] { 3, 2 })]
    [InlineData(new[] { 0.5f, 0.2f }, new[] { 3, 2, 1 })]
    [InlineData(new[] { 0.5f, 0.2f, 0.1f, 0.05f }, new[] { 3, 2, 1 })]
    public void TheEntriesAboveZeroLimitTheLevels(float[] screenSizes, int[] triangles)
    {
        var sources = new[] { Source("Rock", ("Rock_LOD0", 3), ("Rock_LOD1", 2), ("Rock_LOD2", 1)) };

        var model = Compile(sources, screenSizes, Entity("Rock", 0));

        Assert.Equal(Enumerable.Range(0, triangles.Length), model.Meshes.Select(x => x.LodLevel));
        Assert.Equal(triangles, model.Meshes.Select(x => x.Draw.DrawCount / 3));
        Assert.Equal(screenSizes, model.Lods.Select(x => x.ScreenSize));
    }

    [Fact]
    public void ASourceModelStaysAtItsHighestLevel()
    {
        var sources = new[]
        {
            Source("Rock", ("Rock_LOD0", 3), ("Rock_LOD1", 2), ("Rock_LOD2", 1)),
            Source("Bush", ("Bush_LOD0", 2), ("Bush_LOD1", 1)),
        };

        var model = Compile(sources, [0.5f, 0.2f], Entity("Rock", 0), Entity("Bush", 10));

        Assert.Equal([0, 0.5f, 10, 10.5f], CornersX(model.Meshes[2]));
    }

    [Theory]
    [InlineData(new float[0], 0.5f)]
    [InlineData(new[] { 0.5f }, 2.5f)]
    public void TheBoundsCoverTheBuiltLevels(float[] screenSizes, float maximumX)
    {
        var sources = new[] { Source("Rock", ("Rock_LOD0", 1), ("Rock_LOD1", 3)) };

        var model = Compile(sources, screenSizes, Entity("Rock", 0));

        Assert.Equal(maximumX, model.BoundingBox.Maximum.X);
    }

    [Fact]
    public void EntriesAreSaved()
    {
        var asset = new PrefabModelAsset();
        asset.Lods.Add(new ModelLod { ScreenSize = 0.5f });
        asset.Lods.Add(new ModelLod { ScreenSize = 0.1f });

        var loaded = Load(Save(asset));

        Assert.Equal([0.5f, 0.1f], loaded.Lods.Select(x => x.ScreenSize));
    }

    [Fact]
    public void AnAssetWithoutEntriesSavesNothingNewAndLoads()
    {
        var yaml = Save(new PrefabModelAsset());

        Assert.DoesNotContain("Lods", yaml);
        Assert.Empty(Load(yaml).Lods);
    }

    [Fact]
    public void AChangedEntryChangesTheBuildHash()
    {
        var withoutEntries = ComputeCommandHash();

        Assert.Equal(withoutEntries, ComputeCommandHash());
        Assert.NotEqual(withoutEntries, ComputeCommandHash(0.5f));
        Assert.NotEqual(ComputeCommandHash(0.5f), ComputeCommandHash(0.4f));
    }

    private static string Save(PrefabModelAsset asset)
    {
        using var stream = new MemoryStream();
        AssetFileSerializer.Save(stream, asset, null);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static PrefabModelAsset Load(string yaml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
        return AssetFileSerializer.Load<PrefabModelAsset>(stream, "PrefabModel.sdprefabmodel").Asset;
    }

    private ObjectId ComputeCommandHash(params float[] screenSizes)
    {
        // The id of the asset is part of the hash
        var asset = new PrefabModelAsset { Id = new AssetId("33333333-3333-3333-3333-333333333333") };
        foreach (var screenSize in screenSizes)
            asset.Lods.Add(new ModelLod { ScreenSize = screenSize });
        var package = new Package { FullPath = Path.Combine(folder, "Game" + Package.PackageFileExtension), Meta = { Name = "Game" } };
        var item = new AssetItem("PrefabModel", asset);
        package.Assets.Add(item);
        using var context = CreateContext();
        var result = new PrefabModelAssetCompiler().Prepare(context, item);
        var command = Assert.Single(result.BuildSteps.Steps.OfType<CommandBuildStep>()).Command;
        using var stream = new MemoryStream();
        command.ComputeCommandHash(stream, new PrepareContext());
        return ObjectId.FromBytes(stream.ToArray());
    }

    private static AssetCompilerContext CreateContext()
    {
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        context.SetGameSettingsAsset(GameSettingsFactory.Create());
        return context;
    }

    // The x of the corners along the bottom of the triangles
    private static IEnumerable<float> CornersX(Mesh mesh) => Positions(mesh).Where(x => x.Y == 0).Select(x => x.X).Order();

    private sealed class PrepareContext : IPrepareContext
    {
        public Logger Logger { get; } = GlobalLogger.GetLogger(nameof(TestPrefabModelCompile));

        public ObjectId ComputeInputHash(UrlType type, string filePath) => ObjectId.Empty;
    }

    private static (string Name, (string MeshName, int Triangles)[] Meshes) Source(string name, params (string MeshName, int Triangles)[] meshes) => (name, meshes);

    private static (string Model, Entity Entity, bool CastShadows) Entity(string model, float x, float scaleX = 1, bool castShadows = true)
    {
        var entity = new Entity { Name = $"{model} {x}" };
        entity.Transform.Position = new Vector3(x, 0, 0);
        entity.Transform.Scale = new Vector3(scaleX, 1, 1);
        return (model, entity, castShadows);
    }

    // Compiles the source models with the model asset compiler, then the prefab model which places them
    private Model Compile((string Name, (string MeshName, int Triangles)[] Meshes)[] sources, float[] screenSizes, params (string Model, Entity Entity, bool CastShadows)[] entities)
    {
        var assets = Directory.CreateDirectory(Path.Combine(folder, "Assets")).FullName;
        var package = new Package { FullPath = Path.Combine(folder, "Game" + Package.PackageFileExtension), Meta = { Name = "Game" } };
        using var context = CreateContext();

        var sourceItems = new Dictionary<string, AssetItem>();
        foreach (var (name, meshes) in sources)
        {
            File.WriteAllText(Path.Combine(assets, name + ".gltf"), Gltf(meshes));
            var asset = new ModelAsset { Source = name + ".gltf" };
            asset.Materials.Add(new ModelMaterial { Name = "Stone", MaterialInstance = new MaterialInstance() });
            var item = new AssetItem(name, asset);
            package.Assets.Add(item);
            sourceItems.Add(name, item);
        }

        var prefab = new PrefabAsset();
        var order = 0;
        foreach (var (modelName, entity, castShadows) in entities)
        {
            // The parts of a prefab are sorted by id, and the order of the merged triangles follows them
            entity.Id = new Guid(++order, 0, 0, new byte[8]);
            var item = sourceItems[modelName];
            var model = AttachedReferenceManager.CreateProxyObject<Model>(item.Id, item.Location);
            entity.Add(new ModelComponent { Model = model, IsShadowCaster = castShadows });
            prefab.Hierarchy.Parts.Add(new EntityDesign(entity));
            prefab.Hierarchy.RootParts.Add(entity);
        }
        var prefabItem = new AssetItem("Prefab", prefab);
        package.Assets.Add(prefabItem);

        var prefabModel = new PrefabModelAsset { Prefab = AttachedReferenceManager.CreateProxyObject<Prefab>(prefabItem.Id, prefabItem.Location) };
        foreach (var screenSize in screenSizes)
            prefabModel.Lods.Add(new ModelLod { ScreenSize = screenSize });
        var prefabModelItem = new AssetItem("PrefabModel", prefabModel);
        package.Assets.Add(prefabModelItem);

        var sourceSteps = new ListBuildStep();
        foreach (var item in sourceItems.Values)
        {
            var result = new ModelAssetCompiler().Prepare(context, item);
            Assert.False(result.HasErrors, result.ToText());
            sourceSteps.Add(result.BuildSteps);
        }
        var prefabModelResult = new PrefabModelAssetCompiler().Prepare(context, prefabModelItem);
        Assert.False(prefabModelResult.HasErrors, prefabModelResult.ToText());

        var buildPath = Path.Combine(folder, "Build");
        Build(buildPath, sourceSteps);
        Build(buildPath, prefabModelResult.BuildSteps);

        // A builder closes the object database when it is disposed
        Builder.OpenObjectDatabase(buildPath, "index");
        try
        {
            using var index = ContentIndexMap.NewTool("index");
            index.LoadNewValues();
            var contentManager = new ContentManager(new DatabaseFileProviderService(new DatabaseFileProvider(index, Builder.ObjectDatabase)));
            return contentManager.Load<Model>("PrefabModel");
        }
        finally
        {
            Builder.CloseObjectDatabase();
        }
    }

    private static void Build(string buildPath, BuildStep step)
    {
        var logger = new LoggerResult();
        using var builder = new Builder(logger, buildPath, "index") { ThreadCount = 1 };
        builder.Root.Add(step);
        Assert.True(builder.Run(Builder.Mode.Build) == BuildResultCode.Successful, logger.ToText());
        builder.WriteIndexFile(true);
    }

    // One line for the model, then one for each mesh with the positions of its triangles in index order
    private static string Describe(Model model)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"materials {model.Materials.Count}, bounds {model.BoundingBox.Minimum} {model.BoundingBox.Maximum} radius {model.BoundingSphere.Radius}\n");
        foreach (var mesh in model.Meshes)
        {
            text.Append(CultureInfo.InvariantCulture, $"level {mesh.LodLevel}, material {mesh.MaterialIndex}, bounds {mesh.BoundingBox.Minimum} {mesh.BoundingBox.Maximum}:");
            foreach (var position in Positions(mesh))
                text.Append(CultureInfo.InvariantCulture, $" {position.X},{position.Y}");
            text.Append('\n');
        }
        return text.ToString();
    }

    internal static IEnumerable<Vector3> Positions(Mesh mesh)
    {
        var vertexBuffer = mesh.Draw.VertexBuffers[0];
        var vertices = vertexBuffer.Buffer.GetSerializationData().Content;
        var indexBuffer = mesh.Draw.IndexBuffer;
        var indices = indexBuffer.Buffer.GetSerializationData().Content;
        for (var i = 0; i < mesh.Draw.DrawCount; i++)
        {
            var index = indexBuffer.Is32Bit
                ? BitConverter.ToInt32(indices, indexBuffer.Offset + 4 * i)
                : BitConverter.ToUInt16(indices, indexBuffer.Offset + 2 * i);
            yield return MemoryMarshal.Read<Vector3>(vertices.AsSpan(vertexBuffer.Offset + index * vertexBuffer.Stride));
        }
    }

    // A glTF scene with a root node per mesh, all with the same material. Triangle i of a mesh starts at x = i.
    internal static string Gltf((string MeshName, int Triangles)[] meshes)
    {
        var buffers = new List<object>();
        var bufferViews = new List<object>();
        var accessors = new List<object>();
        for (var mesh = 0; mesh < meshes.Length; mesh++)
        {
            var triangles = meshes[mesh].Triangles;
            var positions = new float[9 * triangles];
            for (var i = 0; i < triangles; i++)
            {
                float[] triangle = [i, 0, 0, i + 0.5f, 0, 0, i, 1, 0];
                triangle.CopyTo(positions, 9 * i);
            }
            var byteLength = sizeof(float) * positions.Length;
            var data = Convert.ToBase64String(MemoryMarshal.AsBytes(positions.AsSpan()));
            buffers.Add(new { byteLength, uri = "data:application/octet-stream;base64," + data });
            bufferViews.Add(new { buffer = mesh, byteLength });
            accessors.Add(new { bufferView = mesh, componentType = 5126, count = 3 * triangles, type = "VEC3", min = new[] { 0f, 0, 0 }, max = new[] { triangles - 0.5f, 1, 0 } });
        }
        return JsonSerializer.Serialize(new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = Enumerable.Range(0, meshes.Length).ToArray() } },
            nodes = meshes.Select((_, i) => new { mesh = i }).ToArray(),
            meshes = meshes.Select((x, i) => new { name = x.MeshName, primitives = new[] { new { attributes = new { POSITION = i }, material = 0 } } }).ToArray(),
            materials = new[] { new { name = "Stone" } },
            buffers,
            bufferViews,
            accessors,
        });
    }
}
