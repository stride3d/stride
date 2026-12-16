// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable

using Stride.Core.Presentation.Quantum.Presenters;
using Stride.Core.Presentation.Quantum.ViewModels;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;

namespace Stride.Core.Assets.Presentation.Quantum.ViewModels;

/// <summary>
/// An implementation of <see cref="NodePresenterCommandWrapper"/> that creates transaction on the <see cref="IUndoRedoService"/> if available.
/// </summary>
public class AssetNodePresenterCommandWrapper : NodePresenterCommandWrapper
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AssetNodePresenterCommandWrapper"/> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider of the view model.</param>
    /// <param name="nodePresenters">The <see cref="INodePresenter"/> instances on which to invoke the command.</param>
    /// <param name="command">The command to invoke.</param>
    public AssetNodePresenterCommandWrapper(IViewModelServiceProvider serviceProvider, IReadOnlyCollection<INodePresenter> nodePresenters, INodePresenterCommand command)
        : base(serviceProvider, nodePresenters, command)
    {
    }

    /// <inheritdoc/>
    protected override Task ExecuteOnPresenters(object? parameter, object? preExecuteResult)
    {
        // Opened after the pre-execution (pickers, dialogs): a transaction held across an await can end while a later one is still open.
        // It holds the changes made before the first await; a command that changes the asset after an await opens its own.
        var undoRedoService = ServiceProvider.TryGet<IUndoRedoService>();
        using var transaction = undoRedoService?.CreateTransaction();
        var execution = base.ExecuteOnPresenters(parameter, preExecuteResult);
        if (transaction != null)
        {
            undoRedoService!.SetName(transaction, ActionName);
        }
        return execution;
    }
}
