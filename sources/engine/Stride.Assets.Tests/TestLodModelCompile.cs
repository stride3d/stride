// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Stride.Assets.Entities;
using Stride.Assets.Materials;
using Stride.Assets.Models;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Engine;
using Stride.Rendering;
using Stride.Rendering.ProceduralModels;
using Xunit;
using static Stride.Assets.Tests.TestPrefabModelCompile;

namespace Stride.Assets.Tests;

/// <summary>
/// A LOD model asset combines one model for each LOD level. The tests compile it as a package build does: from the root
/// asset, through the dependencies of the assets.
/// </summary>
public sealed class TestLodModelCompile : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("stride-lod-model-").FullName;
    private readonly Package package;
    private readonly PackageSession session;
    private ResultStatus? lodModelStatus;

    public TestLodModelCompile()
    {
        Directory.CreateDirectory(Path.Combine(folder, "Assets"));
        package = new Package { FullPath = Path.Combine(folder, "Game" + Package.PackageFileExtension), Meta = { Name = "Game" } };
        session = new PackageSession(package);
    }

    public void Dispose()
    {
        session.Dispose();
        Directory.Delete(folder, true);
    }

    [Fact]
    public void EachEntryBecomesALevel()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 2)]));
        var pebble = ImportedModel("Pebble", Gltf([("Pebble", 1)]));
        var lodModel = LodModel("Lod", (rock, 0.5f), (pebble, 0.1f));

        var model = Compile(lodModel);

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel));
        Assert.Equal([6, 3], model.Meshes.Select(x => x.Draw.DrawCount));
        Assert.Equal([0, 1, 0.5f, 0, 0, 0, 1, 1, 1.5f, 0, 1, 0], Positions(model.Meshes[0]).SelectMany(x => new[] { x.X, x.Y }));
        Assert.Equal([0.5f, 0.1f], model.Lods.Select(x => x.ScreenSize));
    }

    [Fact]
    public void EachMeshKeepsItsMaterial()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 2)]), configure: x =>
        {
            x.Materials[0].MaterialInstance = new MaterialInstance { Material = Material("Granite"), IsShadowCaster = false };
            x.Materials.Add(new ModelMaterial { Name = "Unused", MaterialInstance = new MaterialInstance { Material = Material("Unused") } });
        });
        var pebble = ImportedModel("Pebble", Gltf([("Pebble", 1)]), configure: x => x.Materials[0].MaterialInstance.Material = Material("Slate"));

        var model = Compile(LodModel("Lod", (rock, 0.5f), (pebble, 0.1f)));

        Assert.Equal(["/Game/Granite", "/Game/Slate"], model.Meshes.Select(x => AttachedReferenceManager.GetUrl(model.Materials[x.MaterialIndex].Material)));
        Assert.Equal([false, true], model.Materials.Select(x => x.IsShadowCaster));
    }

    [Fact]
    public void ASourceModelGivesOnlyItsLevel0()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock_LOD0", 2), ("Rock_LOD1", 1)]));
        var pebble = ImportedModel("Pebble", Gltf([("Pebble_LOD0", 1), ("Pebble_LOD1", 3)]));

        var model = Compile(LodModel("Lod", (rock, 0.5f), (pebble, 0.1f)));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel));
        Assert.Equal([6, 3], model.Meshes.Select(x => x.Draw.DrawCount));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TheBoundsCoverTheLargestSourceModel(int largeLevel)
    {
        var small = ImportedModel("Small", Gltf([("Small", 1)]));
        var large = ImportedModel("Large", Gltf([("Large", 3)]));
        var sources = largeLevel == 0 ? new[] { large, small } : [small, large];

        var model = Compile(LodModel("Lod", (sources[0], 0.5f), (sources[1], 0.1f)));

        Assert.Equal(new Vector3(0, 0, 0), model.BoundingBox.Minimum);
        Assert.Equal(new Vector3(2.5f, 1, 0), model.BoundingBox.Maximum);
        Assert.All(model.Meshes.SelectMany(Positions), x => Assert.True(Vector3.Distance(x, model.BoundingSphere.Center) <= model.BoundingSphere.Radius + 1e-5f));
    }

    [Fact]
    public void AProceduralModelIsAnEntry()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 2)]));
        var cube = Add("Cube", new ProceduralModelAsset { Type = new CubeProceduralModel { MaterialInstance = { Material = Material("Slate") } } });
        // A procedural model without a material has no material slot for its mesh
        var sphere = Add("Sphere", new ProceduralModelAsset { Type = new SphereProceduralModel() });

        var model = Compile(LodModel("Lod", (rock, 0.5f), (cube, 0.1f), (sphere, 0.01f)));

        Assert.Equal([0, 1, 2], model.Meshes.Select(x => x.LodLevel));
        Assert.Equal(36, model.Meshes[1].Draw.DrawCount);
        Assert.Equal(36, Positions(model.Meshes[1]).Count());
        Assert.Equal("/Game/Slate", AttachedReferenceManager.GetUrl(model.Materials[model.Meshes[1].MaterialIndex].Material));
        Assert.Null(model.Materials[model.Meshes[2].MaterialIndex].Material);
    }

    [Fact]
    public void ASourceSkeletonOfOneNodeIsDropped()
    {
        // A source model which is drawn alone replaces the transform of its one node with that of the entity, so its
        // vertices are the ones which the LOD model has to keep
        var rock = ImportedModel("Rock", MeshGltf(Triangle, translation: [5, 0, 0]), configure: x => x.MergeMeshes = false);

        var nodes = 0;
        Vector3[] sourcePositions = [];
        var (succeeded, log, model) = Build(LodModel("Lod", (rock, 0.5f)), content =>
        {
            var source = content.Load<Model>(rock.Location);
            nodes = content.Load<Skeleton>(AttachedReferenceManager.GetUrl(source.Skeleton)).Nodes.Length;
            sourcePositions = Positions(source.Meshes[0]).ToArray();
        });

        Assert.True(succeeded, log);
        Assert.Equal(1, nodes);
        Assert.Null(model!.Skeleton);
        Assert.Equal(0, Assert.Single(model.Meshes).NodeIndex);
        Assert.Equal(sourcePositions, Positions(model.Meshes[0]));
        Assert.Equal(sourcePositions.Max(x => x.X), model.BoundingBox.Maximum.X);
    }

    [Fact]
    public void AnEntryCanBeALodModel()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 2)]), configure: x => x.Materials[0].MaterialInstance.Material = Material("Granite"));
        var pebble = ImportedModel("Pebble", Gltf([("Pebble", 1)]));
        var inner = LodModel("Inner", (rock, 0.5f), (pebble, 0.1f));

        var model = Compile(LodModel("Lod", (pebble, 0.5f), (inner, 0.1f)));

        Assert.Equal([0, 1], model.Meshes.Select(x => x.LodLevel));
        Assert.Equal([3, 6], model.Meshes.Select(x => x.Draw.DrawCount));
        Assert.Equal("/Game/Granite", AttachedReferenceManager.GetUrl(model.Materials[model.Meshes[1].MaterialIndex].Material));
    }

    [Fact]
    public void MorphTargetsAreKept()
    {
        var face = ImportedModel("Face", MeshGltf(Triangle, morph: [0, 0, 0, 0, 0, 0, 0, 0.5f, 0]));

        var source = default(MeshMorphData);
        var (succeeded, log, model) = Build(LodModel("Lod", (face, 0.5f)), content => source = content.Load<Model>(face.Location).Meshes[0].MorphTargets);

        Assert.True(succeeded, log);
        var morphTargets = Assert.Single(model!.Meshes).MorphTargets;
        Assert.NotNull(source);
        Assert.NotNull(morphTargets);
        Assert.NotEmpty(morphTargets.Entries);
        Assert.Equal(source.VertexCount, morphTargets.VertexCount);
        Assert.Equal(source.Entries, morphTargets.Entries);
    }

    [Fact]
    public void AnAssetWithoutEntriesCompilesToAnEmptyModel()
    {
        var model = Compile(LodModel("Lod"));

        Assert.Empty(model.Meshes);
        Assert.Empty(model.Lods);
        Assert.Equal(default, model.BoundingBox);
    }

    [Fact]
    public void AnEntryWhoseModelHasNoLevel0MeshesIsAWarning()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 1)]));

        var (succeeded, log, _) = Build(LodModel("Lod", (rock, 0.5f), (LodModel("Empty"), 0.1f)));

        Assert.True(succeeded, log);
        Assert.Contains("LOD level 1 of '/Game/Lod': the model '/Game/Empty' has no level 0 meshes, so the level draws nothing.", log);
    }

    [Fact]
    public void AnEntryWithoutAModelIsAnError()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 1)]));

        AssertError(LodModel("Lod", (rock, 0.5f), (null, 0.1f)), "LOD level 1 of '/Game/Lod' has no model.");
    }

    [Fact]
    public void AModelWhichDoesNotExistIsAnError()
    {
        var missing = new AssetItem("Missing", new ModelAsset());

        AssertError(LodModel("Lod", (missing, 0.5f)), "LOD level 0 of '/Game/Lod': the model 'Missing' was not found.");
    }

    [Fact]
    public void ASourceSkeletonOfMoreThanOneNodeIsAnError()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 1), ("Pebble", 1)]), configure: x => x.MergeMeshes = false);

        AssertError(LodModel("Lod", (rock, 0.5f)), "LOD level 0 of '/Game/Lod': the model '/Game/Rock' has a skeleton of more than one node or skinned meshes. Clear the Skeleton of that model asset (and keep Merge Meshes checked), or use a file with _LOD<n> names instead.");
    }

    [Fact]
    public void ASkinnedSourceModelIsAnError()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 1)]));
        var character = ImportedModel("Character", MeshGltf(Triangle, skinned: true));

        AssertError(LodModel("Lod", (rock, 0.5f), (character, 0.1f)), "LOD level 1 of '/Game/Lod': the model '/Game/Character' has a skeleton of more than one node or skinned meshes.");
    }

    [Theory]
    [InlineData("itself")]
    [InlineData("a LOD model")]
    [InlineData("a prefab model")]
    public async Task ACircularReferenceIsAnError(string through)
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 1)]));
        var lodModel = LodModel("Lod", (rock, 0.5f));
        var back = through switch
        {
            "itself" => lodModel,
            "a LOD model" => LodModel("Other", (rock, 0.5f), (lodModel, 0.1f)),
            _ => PrefabModel("Other", lodModel),
        };
        ((LodModelAsset)lodModel.Asset).Levels.Add(new LodModelLevel { Model = Reference(back) });

        // A build which follows the circle would not end
        var error = $"LOD level 1 of '/Game/Lod': the model '{back.Location}' refers back to a model which contains it.";
        await Task.Run(() => AssertError(lodModel, error)).WaitAsync(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void AChangedSourceModelRebuildsTheModel()
    {
        // Two corners of the triangle swap places: the counts and the bounds of the source stay the same, only its vertices change
        var rock = ImportedModel("Rock", MeshGltf(Triangle));
        var lodModel = LodModel("Lod", (rock, 0.5f));
        var before = Positions(Compile(lodModel).Meshes[0]).ToArray();

        ImportedSource("Rock", MeshGltf([0, 0, 0, 0, 1, 0, 0.5f, 0, 0]));
        var model = Compile(lodModel);

        Assert.NotEqual(before, Positions(model.Meshes[0]));
    }

    [Fact]
    public void AnUnchangedModelIsNotBuiltAgain()
    {
        var rock = ImportedModel("Rock", MeshGltf(Triangle));
        var lodModel = LodModel("Lod", (rock, 0.5f));

        Compile(lodModel);
        Assert.Equal(ResultStatus.Successful, lodModelStatus);
        Compile(lodModel);

        Assert.Equal(ResultStatus.NotTriggeredWasSuccessful, lodModelStatus);
    }

    [Fact]
    public void TheEntriesAreSaved()
    {
        var rock = ImportedModel("Rock", Gltf([("Rock", 1)]));
        var asset = (LodModelAsset)LodModel("Lod", (rock, 0.5f), (rock, 0.1f)).Asset;
        using var stream = new MemoryStream();

        AssetFileSerializer.Save(stream, asset, null);
        stream.Position = 0;
        var loaded = AssetFileSerializer.Load<LodModelAsset>(stream, "Lod" + LodModelAsset.FileExtension).Asset;

        Assert.Equal([0.5f, 0.1f], loaded.Levels.Select(x => x.ScreenSize));
        Assert.All(loaded.Levels, x => Assert.Equal(rock.Id, AttachedReferenceManager.GetAttachedReference(x.Model).Id));
    }

    // One triangle: (0, 0), (0.5, 0) and (0, 1)
    private static readonly float[] Triangle = [0, 0, 0, 0.5f, 0, 0, 0, 1, 0];

    private AssetItem PrefabModel(string name, AssetItem placed)
    {
        var prefab = new PrefabAsset();
        var entity = new Entity("Placed") { new ModelComponent { Model = Reference(placed) } };
        prefab.Hierarchy.Parts.Add(new EntityDesign(entity));
        prefab.Hierarchy.RootParts.Add(entity);
        var prefabItem = Add(name + "Prefab", prefab);
        return Add(name, new PrefabModelAsset { Prefab = AttachedReferenceManager.CreateProxyObject<Prefab>(prefabItem.Id, prefabItem.Location) });
    }

    private void AssertError(AssetItem root, string error)
    {
        var (succeeded, log, _) = Build(root);

        Assert.False(succeeded, log);
        Assert.Contains(error, log);
        Assert.DoesNotContain("Exception", log);
    }

    // A glTF scene with one mesh of separate triangles on one node, optionally skinned to a second node or with one morph target
    private static string MeshGltf(float[] positions, float[]? translation = null, float[]? morph = null, bool skinned = false)
    {
        var count = positions.Length / 3;
        var data = new List<byte>();
        var bufferViews = new List<object>();
        var accessors = new List<object>();
        int Accessor<T>(T[] values, int componentType, string type, int length, float[]? min = null, float[]? max = null) where T : unmanaged
        {
            var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
            bufferViews.Add(new { buffer = 0, byteOffset = data.Count, byteLength = bytes.Length });
            data.AddRange(bytes);
            var accessor = new Dictionary<string, object> { ["bufferView"] = accessors.Count, ["componentType"] = componentType, ["count"] = length, ["type"] = type };
            if (min != null)
                accessor["min"] = min;
            if (max != null)
                accessor["max"] = max;
            accessors.Add(accessor);
            return accessors.Count - 1;
        }

        var attributes = new Dictionary<string, object> { ["POSITION"] = Accessor(positions, 5126, "VEC3", count, Bound(positions, Math.Min), Bound(positions, Math.Max)) };
        var primitive = new Dictionary<string, object> { ["attributes"] = attributes, ["material"] = 0 };
        if (morph != null)
            primitive["targets"] = new[] { new Dictionary<string, object> { ["POSITION"] = Accessor(morph, 5126, "VEC3", count, [0f, 0, 0], [0f, 0.5f, 0]) } };

        var node = new Dictionary<string, object> { ["mesh"] = 0, ["name"] = "Mesh" };
        var nodes = new List<object> { node };
        var skins = new List<object>();
        if (translation != null)
            node["translation"] = translation;
        if (skinned)
        {
            attributes["JOINTS_0"] = Accessor(new byte[4 * count], 5121, "VEC4", count);
            attributes["WEIGHTS_0"] = Accessor(Enumerable.Range(0, 4 * count).Select(i => i % 4 == 0 ? 1f : 0).ToArray(), 5126, "VEC4", count);
            node["skin"] = 0;
            nodes.Add(new { name = "Joint" });
            float[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            skins.Add(new { joints = new[] { 1 }, inverseBindMatrices = Accessor(identity, 5126, "MAT4", 1) });
        }

        var scene = new Dictionary<string, object>
        {
            ["asset"] = new { version = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new[] { new { nodes = Enumerable.Range(0, nodes.Count).ToArray() } },
            ["nodes"] = nodes,
            ["meshes"] = new[] { new { name = "Mesh", primitives = new[] { primitive } } },
            ["materials"] = new[] { new { name = "Stone" } },
            ["buffers"] = new[] { new { byteLength = data.Count, uri = "data:application/octet-stream;base64," + Convert.ToBase64String(data.ToArray()) } },
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
        };
        if (skins.Count > 0)
            scene["skins"] = skins;
        return JsonSerializer.Serialize(scene);
    }

    private static float[] Bound(float[] positions, Func<float, float, float> pick) =>
        Enumerable.Range(0, 3).Select(axis => positions.Where((_, i) => i % 3 == axis).Aggregate(pick)).ToArray();

    private Material Material(string name)
    {
        var item = Add(name, new MaterialAsset());
        return AttachedReferenceManager.CreateProxyObject<Material>(item.Id, item.Location);
    }

    private AssetItem ImportedModel(string name, string gltf, string material = "Stone", Action<ModelAsset>? configure = null)
    {
        ImportedSource(name, gltf);
        var asset = new ModelAsset { Source = name + ".gltf" };
        asset.Materials.Add(new ModelMaterial { Name = material, MaterialInstance = new MaterialInstance() });
        configure?.Invoke(asset);
        return Add(name, asset);
    }

    private void ImportedSource(string name, string gltf) => File.WriteAllText(Path.Combine(folder, "Assets", name + ".gltf"), gltf);

    private AssetItem LodModel(string name, params (AssetItem? Model, float ScreenSize)[] levels)
    {
        var asset = new LodModelAsset();
        foreach (var (model, screenSize) in levels)
            asset.Levels.Add(new LodModelLevel { Model = model != null ? Reference(model) : null!, ScreenSize = screenSize });
        return Add(name, asset);
    }

    private static Model Reference(AssetItem item) => AttachedReferenceManager.CreateProxyObject<Model>(item.Id, item.Location);

    private AssetItem Add(string name, Asset asset)
    {
        var item = new AssetItem(name, asset);
        package.Assets.Add(item);
        return item;
    }

    private Model Compile(AssetItem root)
    {
        var (succeeded, log, model) = Build(root);
        Assert.True(succeeded, log);
        return model!;
    }

    // Prepares the package from its root asset and builds the steps, as a package build does
    private (bool Succeeded, string Log, Model? Model) Build(AssetItem root, Action<ContentManager>? inspect = null)
    {
        if (package.RootAssets.Count == 0)
            package.RootAssets.Add(new AssetReference(root.Id, root.Location));
        using var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        context.SetGameSettingsAsset(GameSettingsFactory.Create());
        var result = new PackageCompiler(new RootPackageAssetEnumerator(package)).Prepare(context);
        if (result.HasErrors)
            return (false, result.ToText(), null);

        var buildPath = Path.Combine(folder, "Build");
        var logger = new LoggerResult();
        Builder.OpenObjectDatabase(buildPath, "index");
        try
        {
            using var builder = new Builder(logger, buildPath, "index") { ThreadCount = 1 };
            builder.Root.Add(result.BuildSteps);
            var succeeded = builder.Run(Builder.Mode.Build) == BuildResultCode.Successful;
            builder.WriteIndexFile(true);
            lodModelStatus = Commands(result.BuildSteps).FirstOrDefault(x => x.Command is AssetCommand command && command.Url == root.Location)?.Status;
            if (!succeeded)
                return (false, logger.ToText(), null);

            using var index = ContentIndexMap.NewTool("index");
            index.LoadNewValues();
            var contentManager = new ContentManager(new DatabaseFileProviderService(new DatabaseFileProvider(index, Builder.ObjectDatabase)));
            var settings = new ContentManagerLoaderSettings { ContentFilter = KeepMaterialReferences };
            var model = contentManager.Load<Model>(root.Location, settings);
            inspect?.Invoke(contentManager);
            return (true, logger.ToText(), model);
        }
        finally
        {
            Builder.CloseObjectDatabase();
        }
    }

    private static IEnumerable<CommandBuildStep> Commands(BuildStep step) => step switch
    {
        CommandBuildStep command => [command],
        ListBuildStep list => list.Steps.SelectMany(Commands),
        _ => [],
    };

    private static void KeepMaterialReferences(ILoadableReference reference, ref bool shouldBeLoaded)
    {
        if (reference.Type == typeof(Material))
            shouldBeLoaded = false;
    }
}
