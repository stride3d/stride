// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.Tests.Helpers;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.Core.Assets.Editor.Tests;

/// <summary>
/// The session's <em>Add asset pack</em> command: when it is enabled, and the package it proposes to the window.
/// </summary>
public sealed class AddAssetPackCommandTests
{
    [Fact]
    public async Task ItIsEnabledWhenTheEditorHasTheWindow()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        fixture.OnUiThread(fixture.Session.UpdateSessionState);
        Assert.False(fixture.OnUiThread(() => fixture.Session.AddAssetPackCommand.IsEnabled));

        fixture.ServiceProvider.RegisterService(new RecordingService());
        fixture.OnUiThread(fixture.Session.UpdateSessionState);
        Assert.True(fixture.OnUiThread(() => fixture.Session.AddAssetPackCommand.IsEnabled));
    }

    [Fact]
    public async Task ItIsDisabledWithoutAPackageThatHasAProject()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(readOnly: true);
        fixture.ServiceProvider.RegisterService(new RecordingService());
        fixture.OnUiThread(fixture.Session.UpdateSessionState);

        Assert.False(fixture.OnUiThread(() => fixture.Session.AddAssetPackCommand.IsEnabled));
    }

    [Fact]
    public async Task TheWindowGetsThePackageOfTheItemsItStartsOn()
    {
        await using var fixture = await EditorSessionFixture.OpenAsync(("Wood", "wood"));
        var service = new RecordingService();
        fixture.ServiceProvider.RegisterService(service);

        fixture.OnUiThread(() =>
        {
            fixture.Session.UpdateSessionState();
            var command = fixture.Session.AddAssetPackCommand;
            // The Project menu
            command.Execute(null);
            // The solution explorer: the package, its dependencies
            command.Execute(new object[] { fixture.Package });
            command.Execute(new object[] { fixture.Package.Dependencies });
            // Something that is not in a package
            command.Execute(new object[] { "other" });
        });

        Assert.All(service.Shown, x => Assert.Same(fixture.Session, x.Session));
        Assert.Equal([null, fixture.Package, fixture.Package, null], service.Shown.Select(x => x.Target));
    }

    private sealed class RecordingService : IAssetPackService
    {
        public List<(SessionViewModel Session, PackageViewModel? Target)> Shown { get; } = [];

        public Task ShowAddAssetPackAsync(SessionViewModel session, PackageViewModel? target)
        {
            Shown.Add((session, target));
            return Task.CompletedTask;
        }
    }
}
