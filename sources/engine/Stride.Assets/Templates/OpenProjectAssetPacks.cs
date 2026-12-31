// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.TemplateEngine.Abstractions;
using Microsoft.TemplateEngine.Edge.Template;
using Stride.Core.Assets;
using Stride.Core.Yaml;
using Stride.Core.Yaml.Serialization;

namespace Stride.Assets.Templates;

/// <summary>
/// An asset pack in a temporary folder, ready for the project it goes to. The project changes only with <see cref="Commit"/>.
/// </summary>
/// <param name="pack">The item template of the pack.</param>
/// <param name="files">The full paths of the files the pack writes.</param>
/// <param name="commit">Writes the files, and returns the full paths of the ones in the asset folder.</param>
/// <param name="staging">What to dispose with the pack: its temporary folder.</param>
/// <param name="assetIds">The identifiers of the assets of the pack, by the full path of the file each one is written to.</param>
public sealed class StagedAssetPack(ITemplateInfo pack, IReadOnlyList<string> files, Func<IReadOnlyList<string>> commit, IDisposable? staging = null, IReadOnlyDictionary<string, AssetId>? assetIds = null) : IDisposable
{
    /// <summary>The item template of the pack.</summary>
    public ITemplateInfo Pack => pack;

    /// <summary>The packages the pack requires.</summary>
    public IReadOnlyList<AssetPackRequirement> Requirements { get; } = AssetPackRequirements.Of(pack.TagsCollection);

    /// <summary>The full paths of the files the pack writes.</summary>
    public IReadOnlyList<string> Files => files;

    /// <summary>The identifiers of the assets of the pack, by the full path of the file each one is written to.</summary>
    public IReadOnlyDictionary<string, AssetId> AssetIds { get; } = assetIds ?? new Dictionary<string, AssetId>();

    /// <summary>The files of the project that the pack would replace, looked up at each call.</summary>
    public IReadOnlyList<string> GetExistingFiles() => files.Where(File.Exists).ToList();

    /// <summary>Writes the files of the pack, and returns the full paths of the ones in the asset folder.</summary>
    public IReadOnlyList<string> Commit() => commit();

    /// <inheritdoc/>
    public void Dispose() => staging?.Dispose();
}

/// <summary>
/// Asset packs added to a project that is already there, in Game Studio.
/// </summary>
public static class OpenProjectAssetPacks
{
    /// <summary>
    /// Instantiates a pack of Game Studio's template registry into a temporary folder, ready for the folders that a project lists.
    /// </summary>
    /// <param name="pack">The item template of the pack.</param>
    /// <param name="projectPath">The project file (<c>.csproj</c>) of the package that gets the pack.</param>
    /// <param name="cancellationToken">Stops before the pack is instantiated.</param>
    /// <exception cref="InvalidOperationException">The pack cannot go into this project; the message is for the user.</exception>
    public static Task<StagedAssetPack> StageAsync(ITemplateInfo pack, string projectPath, CancellationToken cancellationToken = default)
        => DotNetNewTemplateBridge.Registry is { } registry
            ? StageAsync(registry, pack, projectPath, cancellationToken)
            : throw new InvalidOperationException("The templates are not loaded.");

    /// <summary>
    /// Finds the project that gets a pack when the user names none: the package that <c>stride new</c> chooses from a folder.
    /// </summary>
    /// <param name="directory">The folder of the solution.</param>
    /// <returns>The full path of the project file, or null when there is none or several.</returns>
    public static string? FindDefaultProject(string directory)
    {
        try
        {
            return AssetPackPlacement.ChoosePackage(directory).Project.ProjectPath;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static Task<StagedAssetPack> StageAsync(DotNetNewTemplateRegistry registry, ITemplateInfo pack, string projectPath, CancellationToken cancellationToken)
        => Task.Run(async () =>
        {
            var name = pack.ShortNameList.FirstOrDefault() ?? "asset-pack";
            var folders = AssetPackPlacement.GetFolders(new AssetPackPlacement.PackageProject(projectPath, IsHead: false));
            var staged = await AssetPackPlacement.StageAsync(async staging =>
            {
                var creation = await registry.InstantiateAsync(pack, name, staging, new Dictionary<string, string>()).ConfigureAwait(false);
                if (creation.Status != CreationResultStatus.Success)
                    throw new InvalidOperationException($"{creation.Status}: {creation.ErrorMessage}");
            }, name, folders, new AssetPackPlacement.RefusalAdvice("Add the pack to another package.")).ConfigureAwait(false);
            return new StagedAssetPack(pack, staged.Files, () => staged.Commit().Assets, staged, ReadAssetIds(staged.StagedAssets, folders.Assets));
        }, cancellationToken);

    // The identifier of each asset of a staged pack, by the path of its file in the project. The types of the assets may not be
    // loaded yet: their packages are added after this.
    private static Dictionary<string, AssetId> ReadAssetIds(string stagedAssets, string assets)
    {
        var ids = new Dictionary<string, AssetId>();
        if (!Directory.Exists(stagedAssets))
            return ids;
        foreach (var file in Directory.EnumerateFiles(stagedAssets, "*", SearchOption.AllDirectories))
        {
            if (ReadAssetId(file) is { } id)
                ids[Path.Combine(assets, Path.GetRelativePath(stagedAssets, file))] = id;
        }
        return ids;
    }

    private static AssetId? ReadAssetId(string file)
    {
        using var reader = new StreamReader(file);
        // An asset starts with the tag of its type
        if (reader.Peek() != '!')
            return null;
        var yaml = new YamlStream();
        try
        {
            yaml.Load(reader);
        }
        catch (YamlException)
        {
            // The session says so when it loads the file
            return null;
        }
        var id = (yaml.Documents.FirstOrDefault()?.RootNode as YamlMappingNode)?.Children
            .FirstOrDefault(x => x.Key is YamlScalarNode { Value: nameof(Asset.Id) }).Value as YamlScalarNode;
        return AssetId.TryParse(id?.Value ?? string.Empty, out var assetId) ? assetId : null;
    }
}
