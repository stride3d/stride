using System.IO;
using System.Windows;
using Stride.GameStudio.AutoTesting;

namespace Stride.Editor.Tests;

[UITest]
public sealed class PreviewRegressions : IUITest
{
    public async Task Run(IUITestContext ctx)
    {
        await Application.Current.Dispatcher.InvokeAsync(() => RunChecks(Console.WriteLine));
    }

    internal static void RunChecks(Action<string> report)
    {
        var failures = new List<Exception>();
        var cases = new (string Name, Action Run)[]
        {
            ("Build history retention", BuilderHistoryChecks.Run),
            ("Build step completion", BuildStepCompletionChecks.Run),
            ("Scene listener disposal", PreviewListenerChecks.Run),
            ("Script install, failed install, Undo and Redo", () => UpgradeRollbackChecks.Run(Path.GetTempPath())),
            ("Keyboard reentry and property watcher lifetime", PreviewKeyboardChecks.Run),
            ("D3D11 and XAudio2 retirement", PreviewDeviceChecks.Run),
            ("Property and hierarchy input", PropertyGridClickChecks.Run),
            ("Folder navigation", FolderNavigationChecks.Run),
            ("Asset results and tile recycling", AssetSearchChecks.Run),
            ("Window placement", EditorWindowPositionChecks.Run),
            ("Scene Sync fields", SceneSyncFieldChecks.Run),
            ("Editor accent", EditorAccentChecks.Run),
            ("Status bar", StatusBarChecks.Run),
        };
        foreach (var test in cases)
        {
            try { test.Run(); report($"PASS {test.Name}"); }
            catch (Exception ex) { failures.Add(ex); report($"FAIL {test.Name}{Environment.NewLine}{ex}"); }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
    }
}
