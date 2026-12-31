// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Assets.Editor.Templates;
using Stride.Assets.Templates;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;
using Stride.Core.Extensions;
using Stride.Core.Presentation.Avalonia.Services;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;

namespace Stride.Assets.Editor.Avalonia.Templates;

/// <summary>
/// The <see cref="IAssetPackService"/> of the cross-platform Game Studio: shows <see cref="AddAssetPackWindow"/> modally, over the
/// packs that <see cref="DotNetNewTemplateBridge"/> finds.
/// </summary>
/// <param name="serviceProvider">The services of the editor; its <see cref="IDialogService"/> asks.</param>
public sealed class AvaloniaAssetPackService(IViewModelServiceProvider serviceProvider) : IAssetPackService
{
    /// <inheritdoc/>
    public async Task ShowAddAssetPackAsync(SessionViewModel session, PackageViewModel? target)
    {
        var services = new ViewModelServiceProvider(serviceProvider, [DispatcherService.Create()]);
        var viewModel = new AddAssetPackViewModel(services, session, target, AssetPackSource.Of(session), new AssetPackAdder(session, OpenProjectAssetPacks.StageAsync));
        var window = new AddAssetPackWindow { DataContext = viewModel };
        viewModel.Completed += (_, _) => window.Close(true);
        try
        {
            viewModel.LoadAsync().Forget();
            await TemplateDialogs.ShowModalAsync(window);
        }
        finally
        {
            viewModel.Destroy();
        }
    }
}
