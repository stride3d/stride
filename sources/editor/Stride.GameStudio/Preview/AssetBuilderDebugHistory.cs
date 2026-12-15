using System.Runtime.CompilerServices;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.View.DebugTools;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.ViewModel;
using Stride.Editor.Build;

namespace Stride.GameStudio.Preview;

internal sealed class AssetBuilderDebugHistory
{
    private const int RecentMessages = 4096;
    private int nextTrim = 2 * RecentMessages;
    private int lastCount;

    // Game Studio eagerly creates this page. Its displayed list and source list
    // each retain every build step, even if nobody has ever opened the debugger.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "assetBuilderServiceDebugPage")]
    private static extern ref IDebugPage DebugPage(GameStudioBuilderService service);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Loggers")]
    private static extern ref Dictionary<Logger, List<ILogMessage>> Sources(LoggerViewModel view);

    internal void Refresh(SessionViewModel session)
    {
        if (session.ServiceProvider.TryGet<GameStudioBuilderService>() is { } service &&
            DebugPage(service) is DebugLogUserControl page)
            Trim(page.Logger, service.Logger, page.IsVisible);
    }

    internal void Trim(LoggerViewModel view, Logger builder, bool visible)
    {
        int count = view.Messages.Count;
        if (count < lastCount) nextTrim = 2 * RecentMessages; // The user cleared the debug page.
        lastCount = count;
        if (count < nextTrim || visible || Sources(view) is not { Count: 1 } sources ||
            !sources.TryGetValue(builder, out var source) ||
            view.Messages is not ObservableList<ILogMessage> displayed)
            return;

        // This runs on the dispatcher, as does the native pending-message flush.
        // Preserve warning/error history and the most recent context in original order.
        int cutoff = displayed.Count - RecentMessages;
        var keep = displayed.Where((message, index) => index >= cutoff || message.IsAtLeast(LogMessageType.Warning)).ToArray();
        if (keep.Length < displayed.Count)
        {
            bool hadNewMessages = view.HasNewMessages;
            view.ClearMessages();
            source.AddRange(keep);
            displayed.AddRange(keep);
            if (!hadNewMessages) view.ClearNewMessageFlagCommand.Execute();
        }
        nextTrim = keep.Length + RecentMessages;
        lastCount = keep.Length;
    }
}
