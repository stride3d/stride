// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.TemplateEngine.Abstractions;
using Stride.Assets.Editor.Avalonia.Templates;
using Stride.Assets.Editor.Templates;
using Stride.Assets.Editor.Tests.Helpers;
using Stride.Assets.Templates;
using Stride.Core;
using Stride.Core.Presentation.Avalonia.Services;
using Stride.Core.Presentation.ViewModels;
using Stride.GameStudio.Avalonia.Tests.Helpers;

namespace Stride.GameStudio.Avalonia.Tests;

/// <summary>
/// The <em>Add asset pack</em> window, over fake packs and a session of the shell.
/// </summary>
public sealed class AddAssetPackWindowTests
{
    [AvaloniaFact]
    public async Task TheAddAssetPackWindowShowsItsSections()
    {
        using var fixture = await ShellSessionFixture.OpenAsync();
        var wheels = new FakeTemplateInfo("Acme.Wheels", "Wheels")
        {
            Description = "Four wheels",
            TagsCollection = new Dictionary<string, string> { [AssetPackRequirements.Tag] = "Acme.Spin/0.2.0" },
        };
        var viewModel = Create(fixture, [new ProjectTemplatePackage("Acme.Spin.Templates", new PackageVersion("0.2.0"), "Acme.Spin", null), new ProjectTemplatePackage("Gone.Templates", new PackageVersion("1.0.0"), "Gone", null)],
            [wheels, new FakeTemplateInfo("Stride.Particles", "Particles")]);
        var window = new AddAssetPackWindow { DataContext = viewModel };
        await window.ShowAsync();
        try
        {
            await WindowTestHelper.PumpAsync();
            Assert.Equal("Add asset pack", window.Title);
            // Nothing is listed before the packs are looked up
            Assert.False(window.FindControl<TextBlock>("NoPacks")!.IsVisible);
            await viewModel.LoadAsync();
            await WindowTestHelper.PumpAsync();

            // The sections, with a group per plugin
            var sections = window.FindControl<ItemsControl>("SectionsList")!;
            var texts = VisibleTexts(sections);
            Assert.Equal(["From this project's plugins", "Acme.Spin", "Wheels — Four wheels", "adds Acme.Spin 0.2.0", "Installed", "Particles"], texts);
            Assert.Contains(VisibleTexts(window), x => x.StartsWith("Gone.Templates 1.0.0"));

            // The target
            var target = window.FindControl<ComboBox>("TargetBox")!;
            Assert.Equal(1, target.ItemCount);
            Assert.Same(fixture.Package, target.SelectedItem);
            Assert.Contains(VisibleTexts(target), x => x == ShellSessionFixture.PackageName);

            // Add waits for a ticked pack
            var add = window.FindControl<Button>("AddButton")!;
            Assert.False(add.IsEffectivelyEnabled);
            var checks = sections.GetVisualDescendants().OfType<CheckBox>().ToList();
            Assert.Equal(2, checks.Count);
            await window.ClickAsync(checks[0]);
            await WindowTestHelper.PumpAsync();
            Assert.True(viewModel.Packs.First().IsChecked);
            Assert.True(add.IsEffectivelyEnabled);
        }
        finally
        {
            viewModel.Destroy();
            await window.CloseAsync();
        }
    }

    [AvaloniaFact]
    public async Task TheAddAssetPackWindowSaysThatThereIsNoPack()
    {
        using var fixture = await ShellSessionFixture.OpenAsync();
        var viewModel = Create(fixture, [], []);
        var window = new AddAssetPackWindow { DataContext = viewModel };
        await window.ShowAsync();
        try
        {
            await viewModel.LoadAsync();
            await WindowTestHelper.PumpAsync();
            Assert.True(window.FindControl<TextBlock>("NoPacks")!.IsVisible);
        }
        finally
        {
            viewModel.Destroy();
            await window.CloseAsync();
        }
    }

    private static List<string> VisibleTexts(Control control)
        => [.. control.GetVisualDescendants().OfType<TextBlock>().Where(x => x.IsEffectivelyVisible && !string.IsNullOrEmpty(x.Text)).Select(x => x.Text!)];

    // The first template package of the project is available, with the packs that are not Stride's
    private static AddAssetPackViewModel Create(ShellSessionFixture fixture, IReadOnlyList<ProjectTemplatePackage> projectPackages, IReadOnlyList<ITemplateInfo> packs)
    {
        var source = new AssetPackSource(
            projectPackages,
            (declared, _) => Task.FromResult<IReadOnlyList<ProjectTemplatePackageState>>([.. declared.Select((x, i) => new ProjectTemplatePackageState(x, i == 0, i == 0 ? null : "No package source has it."))]),
            () => Task.FromResult(packs),
            template => template.Identity.StartsWith("Stride.") ? null : projectPackages[0].Id);
        var services = new ViewModelServiceProvider(fixture.ServiceProvider, [DispatcherService.Create()]);
        return new AddAssetPackViewModel(services, fixture.Session, null, source, new AssetPackAdder(fixture.Session, (_, _, _) => throw new InvalidOperationException("No pack is added here.")));
    }
}
