using System.Windows.Threading;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.View;
using Stride.Core.Presentation.ViewModel;
using Stride.Core.Presentation.ViewModels;
using Stride.GameStudio.Preview;

internal static class BuilderHistoryChecks
{
    private sealed class TestView(ViewModelServiceProvider services, Logger logger) : LoggerViewModel(services, logger)
    {
        public IReadOnlyList<ILogMessage> SourceMessages => Loggers.Values.Single();
    }

    internal static void Run()
    {
        var logger = new LoggerResult("AssetBuilderService");
        var view = new TestView(new ViewModelServiceProvider([new DispatcherService(Dispatcher.CurrentDispatcher)]), logger);
        var history = new AssetBuilderDebugHistory();
        logger.Warning("early warning");
        logger.Error("early error");
        for (int i = 0; i < 10000; i++) logger.Info(i.ToString());
        view.Flush();
        view.ClearNewMessageFlagCommand.Execute();
        history.Trim(view, logger, visible: true);
        if (view.Messages.Count != 10002) throw new InvalidOperationException("Visible debug history changed.");
        history.Trim(view, logger, visible: false);
        var expected = new[] { "early warning", "early error" }.Concat(Enumerable.Range(5904, 4096).Select(i => i.ToString()));
        if (!view.Messages.Select(m => m.Text).SequenceEqual(expected) || !view.Messages.SequenceEqual(view.SourceMessages) ||
            !view.HasWarnings || !view.HasErrors || view.HasNewMessages)
            throw new InvalidOperationException("Compaction lost diagnostics, chronology or read status.");
        view.ClearMessages();
        logger.Info("next build");
        view.Flush();
        if (view.Messages.Count != 1 || view.SourceMessages.Count != 1 || view.Messages.Single().Text != "next build" ||
            view.HasWarnings || view.HasErrors || !view.HasNewMessages)
            throw new InvalidOperationException("Native Clear or subsequent logging failed.");
        view.Destroy();
        Console.WriteLine("PASS hidden build history preserved warnings, errors, recent context, source index and read status; visible history and native Clear passed.");
    }
}
