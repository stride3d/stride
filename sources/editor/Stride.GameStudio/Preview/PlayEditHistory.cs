using System.Runtime.CompilerServices;
using Stride.Core.Assets.Editor.Components.Transactions;
using Stride.Core.Presentation.Services;
using Stride.Core.Transactions;

namespace Stride.GameStudio.Preview;

// GameStudio caches the same undo service in its session, view models and graph listeners.
// Scope its backing stack, leaving the authored stack, dirty manager and redo branch intact.
internal sealed class PlayEditHistory : IDisposable
{
    private readonly UndoRedoService service;
    private readonly ITransactionStack authored, temporary;
    private readonly Dictionary<Guid, string> originalNames;
    private readonly ActionHistoryViewModel? view;
    private readonly TransactionViewModel[] authoredRows;
    private readonly Stack<Action> restoreDraft = new();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "stack")]
    private static extern ref ITransactionStack Stack(UndoRedoService service);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "operationNames")]
    private static extern ref Dictionary<Guid,string> Names(UndoRedoService service);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TransactionCompleted")]
    private static extern void Complete(UndoRedoService service, object? sender, TransactionEventArgs args);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_UndoRedoInProgress")]
    private static extern void SetReplaying(UndoRedoService service, bool value);

    internal PlayEditHistory(IUndoRedoService service, ActionHistoryViewModel? view = null)
    {
        this.service = (UndoRedoService)service;
        if (service.TransactionInProgress || service.UndoRedoInProgress)
            throw new InvalidOperationException("Finish the current edit before starting Scene Sync.");
        authored = Stack(this.service);
        this.view = view;
        authoredRows = view?.Transactions.ToArray() ?? [];
        originalNames = Names(this.service);
        temporary = TransactionStackFactory.Create(int.MaxValue);
        temporary.TransactionCompleted += Completed;
        Names(this.service) = new();
        Stack(this.service) = temporary;
        if (view != null)
        {
            ((IList<TransactionViewModel>)view.Transactions).Clear();
            // Service events subscribe directly to the currently installed stack.
            view.Initialize();
        }
    }

    private void Completed(object? sender, TransactionEventArgs args) => Complete(service, sender, args);

    // Gameplay still notifies the property grid and preview. It must never open an
    // editor transaction, because even one new transaction discards the Redo branch.
    internal void UpdateFromRuntime(Action update, Action? restoreOnStop = null)
    {
        if (restoreOnStop != null) restoreDraft.Push(restoreOnStop);
        SetReplaying(service, true);
        try { update(); }
        finally { SetReplaying(service, false); }
    }

    public void Dispose()
    {
        if (!ReferenceEquals(Stack(service), temporary)) return;
        try
        {
            while (service.CanUndo) service.Undo();
            UpdateFromRuntime(() => { while (restoreDraft.TryPop(out var restore)) restore(); });
        }
        finally
        {
            temporary.TransactionCompleted -= Completed;
            Stack(service) = authored;
            Names(service) = originalNames;
            if (view != null)
            {
                var rows = (IList<TransactionViewModel>)view.Transactions;
                rows.Clear();
                foreach (var row in authoredRows) rows.Add(row);
            }
        }
    }
}
