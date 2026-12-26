// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml.Linq;
using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Tests.Helpers;

namespace Stride.Assets.Editor.Tests.Helpers;

/// <summary>
/// An asset pack of a test, which writes <see cref="TestEditorAsset"/> files at the given locations.
/// </summary>
internal sealed record FakePack(IReadOnlyList<string> Locations)
{
    /// <summary>The package the pack requires (<c>id/version</c>), or null.</summary>
    public string? Requires { get; init; }

    /// <summary>The location whose file cannot be read, or null.</summary>
    public string? Broken { get; init; }

    /// <summary>A file of the pack that is no asset, relative to the asset folder, or null.</summary>
    public string? OtherFile { get; init; }

    /// <summary>Why the pack cannot go in the package, or null.</summary>
    public string? StageError { get; init; }

    public ITemplateInfo Template(string identity) => new FakeTemplateInfo(identity, identity)
    {
        TagsCollection = Requires is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [AssetPackRequirements.Tag] = Requires },
    };
}

/// <summary>
/// Makes <see cref="FakePack"/>s ready for the package of an <see cref="EditorSessionFixture"/>.
/// </summary>
internal static class FakeAssetPacks
{
    public static string ProjectFile(EditorSessionFixture fixture) => Path.Combine(fixture.Directory, EditorSessionFixture.PackageName, EditorSessionFixture.PackageName + ".csproj");

    /// <summary>The identifier of the asset that every pack has at the given location: a pack's assets keep theirs in each project.</summary>
    public static AssetId IdOf(string location) => new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(location))));

    public static string AssetFile(string projectPath, string location) => Path.Combine([Path.GetDirectoryName(projectPath)!, "Assets", .. (location + ".sdtesteditor").Split('/')]);

    // The packages of the restores of the session. Their folder is the one of the fixture, which deletes it
    public static void CreateFeed(EditorSessionFixture fixture, bool withPackages)
    {
        var feed = new LocalPackageFeed(fixture.Directory);
        if (!withPackages)
            return;
        feed.AddPackage("Acme.Plugin", "0.1.0", PackageKind.Runtime);
        // Its companion, with the asset types, is on no source
        feed.AddPackage("Acme.NoTypes", "0.1.0", PackageKind.Runtime, companions: [new CompanionPackage { Name = "Acme.NoTypes.Assets", Version = new PackageVersion("0.1.0"), Kind = PackageKind.Assets }]);
        feed.AddPackage("Acme.Other", "1.0.0", PackageKind.Runtime, dependencies: [("Acme.Plugin", "0.1.0")]);
        var path = Path.Combine(feed.Root, "nuget.config");
        var config = XDocument.Load(path);
        config.Root!.Element("packageSources")!.Add(new XElement("add", new XAttribute("key", "feed"), new XAttribute("value", feed.FeedDirectory)));
        config.Save(path);
    }

    // Records in the list what happens to the packs, in order: "commit <name>" and "dispose <name>"
    public static Func<ITemplateInfo, string, CancellationToken, Task<StagedAssetPack>> Stage(IReadOnlyDictionary<string, FakePack> packs, List<string> events, Action? onCommit = null)
        => (template, projectPath, _) =>
        {
            var pack = packs[template.Identity];
            if (pack.StageError is { } error)
                throw new InvalidOperationException(error);
            var files = pack.Locations.Select(x => AssetFile(projectPath, x)).ToList();
            var ids = pack.Locations.ToDictionary(x => AssetFile(projectPath, x), IdOf);
            if (pack.OtherFile is { } otherFile)
                files.Add(Path.Combine(Path.GetDirectoryName(projectPath)!, "Assets", otherFile));
            return Task.FromResult(new StagedAssetPack(template, files, () =>
            {
                onCommit?.Invoke();
                events.Add("commit " + template.Identity);
                foreach (var (location, file) in pack.Locations.Zip(files))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    if (location == pack.Broken)
                        File.WriteAllText(file, "this is not: [an asset");
                    else
                        AssetFileSerializer.Save(file, new TestEditorAsset { Id = IdOf(location), Value = location }, null);
                }
                if (pack.OtherFile is not null)
                    File.WriteAllText(files[^1], "This is a licence.");
                return files;
            }, new Disposal(() => events.Add("dispose " + template.Identity)), ids));
        };

    private sealed class Disposal(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
