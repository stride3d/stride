// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Presentation.Quantum.Presenters;

public interface INodePresenterCommand
{
    string Name { get; }

    CombineMode CombineMode { get; }

    bool CanAttach(INodePresenter nodePresenter);

    bool CanExecute(IReadOnlyCollection<INodePresenter> nodePresenters, object? parameter);

    /// <summary>
    /// Gets what the execution needs before it changes anything, such as the answer of a picker or a dialog.
    /// </summary>
    Task<object?> PreExecute(IReadOnlyCollection<INodePresenter> nodePresenters, object? parameter);

    /// <summary>
    /// Executes the command on one node presenter.
    /// </summary>
    /// <remarks>
    /// In the asset editors, the undo transaction of the command holds the changes made before the first await of <see cref="Execute"/>
    /// and <see cref="PostExecute"/>. Wait for dialogs in <see cref="PreExecute"/>.
    /// </remarks>
    Task Execute(INodePresenter nodePresenter, object? parameter, object? preExecuteResult);

    Task PostExecute(IReadOnlyCollection<INodePresenter> nodePresenters, object? parameter);
}
