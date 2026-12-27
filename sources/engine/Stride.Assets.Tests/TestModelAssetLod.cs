// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Stride.Assets.Models;
using Stride.Core.Assets;
using Stride.Core.Assets.Compiler;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;
using Stride.Rendering;
using Xunit;

namespace Stride.Assets.Tests;

/// <summary>
/// A model asset stores the settings of its LOD levels, and the compiled model has them.
/// </summary>
public sealed class TestModelAssetLod : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("stride-model-lod-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void EntriesAreSaved()
    {
        var asset = CreateAsset(0.5f, 0.2f, 0.01f);

        var loaded = Load(Save(asset));

        Assert.Equal([0.5f, 0.2f, 0.01f], loaded.Lods.Select(x => x.ScreenSize));
    }

    [Fact]
    public void AModelWithoutLodSavesNothingNewAndLoads()
    {
        var yaml = Save(new ModelAsset());

        Assert.DoesNotContain("Lods", yaml);
        var loaded = Load(yaml);
        Assert.Empty(loaded.Lods);
    }

    [Fact]
    public void TheCompiledModelHasItsOwnCopyOfTheEntries()
    {
        var asset = CreateAsset(0.5f, 0.2f, 0.01f);
        using var context = CreateContext();
        var result = Prepare(context, asset);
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
            var content = new ContentManager(new DatabaseFileProviderService(new DatabaseFileProvider(index, Builder.ObjectDatabase)));
            var model = content.Load<Model>("Model");

            Assert.Equal([0.5f, 0.2f, 0.01f], model.Lods.Select(x => x.ScreenSize));
            Assert.NotSame(asset.Lods[0], model.Lods[0]);
        }
        finally
        {
            Builder.CloseObjectDatabase();
        }
    }

    [Fact]
    public void AChangedEntryChangesTheBuildHash()
    {
        var withoutLod = ComputeCommandHash(new ModelAsset());
        var withEntry = ComputeCommandHash(CreateAsset(0.5f));

        Assert.Equal(withoutLod, ComputeCommandHash(new ModelAsset()));
        Assert.Equal(withEntry, ComputeCommandHash(CreateAsset(0.5f)));
        Assert.NotEqual(withoutLod, withEntry);
        Assert.NotEqual(withoutLod, ComputeCommandHash(CreateAsset(0)));
        Assert.NotEqual(withEntry, ComputeCommandHash(CreateAsset(0.4f)));
        Assert.NotEqual(withEntry, ComputeCommandHash(CreateAsset(0.5f, 0.2f)));
    }

    private static ModelAsset CreateAsset(params float[] screenSizes)
    {
        var asset = new ModelAsset();
        foreach (var screenSize in screenSizes)
            asset.Lods.Add(new ModelLod { ScreenSize = screenSize });
        return asset;
    }

    private static string Save(ModelAsset asset)
    {
        using var stream = new MemoryStream();
        AssetFileSerializer.Save(stream, asset, null);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static ModelAsset Load(string yaml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
        return AssetFileSerializer.Load<ModelAsset>(stream, "Model.sdm3d").Asset;
    }

    private static AssetCompilerContext CreateContext()
    {
        var context = new AssetCompilerContext { CompilationContext = typeof(AssetCompilationContext) };
        context.SetGameSettingsAsset(GameSettingsFactory.Create());
        return context;
    }

    private AssetCompilerResult Prepare(AssetCompilerContext context, ModelAsset asset)
    {
        var assets = Directory.CreateDirectory(Path.Combine(folder, "Assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "model.gltf"), Triangle());
        asset.Source = "model.gltf";
        var package = new Package { FullPath = Path.Combine(folder, "Game" + Package.PackageFileExtension), Meta = { Name = "Game" } };
        var item = new AssetItem("Model", asset);
        package.Assets.Add(item);

        var result = new ModelAssetCompiler().Prepare(context, item);
        Assert.False(result.HasErrors, result.ToText());
        return result;
    }

    private ObjectId ComputeCommandHash(ModelAsset asset)
    {
        // The id of the asset is part of the hash
        asset.Id = new AssetId("22222222-2222-2222-2222-222222222222");
        using var context = CreateContext();
        var result = Prepare(context, asset);
        var command = Assert.Single(result.BuildSteps.Steps.OfType<CommandBuildStep>()).Command;
        using var stream = new MemoryStream();
        command.ComputeCommandHash(stream, new PrepareContext());
        return ObjectId.FromBytes(stream.ToArray());
    }

    private static string Triangle()
    {
        float[] positions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        var data = Convert.ToBase64String(MemoryMarshal.AsBytes(positions.AsSpan()));
        return $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [ { "nodes": [ 0 ] } ],
              "nodes": [ { "mesh": 0 } ],
              "meshes": [ { "primitives": [ { "attributes": { "POSITION": 0 } } ] } ],
              "buffers": [ { "byteLength": 36, "uri": "data:application/octet-stream;base64,{{data}}" } ],
              "bufferViews": [ { "buffer": 0, "byteLength": 36 } ],
              "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [ 0, 0, 0 ], "max": [ 1, 1, 0 ] } ]
            }
            """;
    }

    private sealed class PrepareContext : IPrepareContext
    {
        public Logger Logger { get; } = GlobalLogger.GetLogger(nameof(TestModelAssetLod));

        public ObjectId ComputeInputHash(UrlType type, string filePath) => ObjectId.Empty;
    }
}
