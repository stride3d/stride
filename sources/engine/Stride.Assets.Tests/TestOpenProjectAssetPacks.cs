// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable
using Stride.Assets.Templates;
using Stride.Core.Assets;
using Xunit;
using static Stride.Assets.Tests.TemplatePackageFolder;

namespace Stride.Assets.Tests;

public sealed class TestOpenProjectAssetPacks : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("stride-open-project-tests").FullName;
    private readonly DotNetNewTemplateRegistry registry;

    public TestOpenProjectAssetPacks() => registry = new DotNetNewTemplateRegistry("4.5.6", Path.Combine(root, "profile"));

    public void Dispose()
    {
        registry.Dispose();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task APackIsStagedForTheFoldersOfTheProject()
    {
        var package = Write(Path.Combine(root, "packages"), "Acme.Templates", "1.0.0", new Template("spin-pack", "Acme.SpinPack", Item: true, Requires: "Acme.Spin/0.1.0"));
        Assert.True((await registry.InstallPackageAsync(package)).Success);
        var pack = Assert.Single(await registry.GetTemplatesAsync());
        var project = Path.Combine(root, "MyGame", "MyGame.Game", "MyGame.Game.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        File.WriteAllText(Path.ChangeExtension(project, ".sdpkg"), """
            !Package
            SerializedVersion: {Assets: 3.1.0.0}
            Meta:
                Name: MyGame.Game
            AssetFolders:
                -   Path: !dir Content
            ResourceFolders:
                - !dir ../Art
            """);
        var file = Path.Combine(root, "MyGame", "MyGame.Game", "Content", "spin-pack.sdmat");

        using var staged = await OpenProjectAssetPacks.StageAsync(registry, pack, project, CancellationToken.None);

        Assert.Same(pack, staged.Pack);
        Assert.Equal([new AssetPackRequirement("Acme.Spin", "0.1.0")], staged.Requirements);
        Assert.Equal([file], staged.Files);
        Assert.Empty(staged.GetExistingFiles());
        Assert.False(File.Exists(file));
        Assert.Equal([KeyValuePair.Create(file, AssetId.Parse(PackAssetId))], staged.AssetIds);

        Assert.Equal([file], staged.Commit());
        Assert.True(File.Exists(file));
        Assert.Equal([file], staged.GetExistingFiles());
    }
}
