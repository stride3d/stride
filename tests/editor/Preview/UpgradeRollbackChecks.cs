using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Stride.Assets.Presentation.AssemblyReloading;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.View;
using Stride.Core.Presentation.ViewModels;
using Stride.GameStudio.Preview;

internal static class UpgradeRollbackChecks
{
    private sealed class Draft(Action undo, Action redo) : DirtyingOperation([])
    {
        protected override void Undo() => undo();
        protected override void Redo() => redo();
    }
    internal static void Run(string directory)
    {
        directory = Path.Combine(Path.GetFullPath(directory), Guid.NewGuid().ToString("N"));
        for (int revision = 1; revision <= 3; revision++)
        {
            string initializer = revision == 3
                ? "[System.Runtime.CompilerServices.ModuleInitializer] public static void Init() => throw new System.InvalidOperationException();"
                : string.Empty;
            var source = CSharpSyntaxTree.ParseText($"public static class Marker {{ public static int Read() => {revision}; {initializer} }}");
            var compilation = CSharpCompilation.Create("UpgradeProbe", [source],
                [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            string path = FileFor(revision);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var emitted = compilation.Emit(path);
            if (!emitted.Success)
                throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics));
        }

        var packages = new PackageSession();
        var history = new UndoRedoService(2);
        var view = (SessionViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SessionViewModel));
        var type = typeof(SessionViewModel);
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        type.GetField("session", fields)!.SetValue(view, packages);
        type.GetField("undoRedoService", fields)!.SetValue(view, history);
        typeof(ViewModelBase).GetProperty(nameof(ViewModelBase.ServiceProvider))!.SetValue(view,
            new ViewModelServiceProvider([new DispatcherService(Application.Current.Dispatcher), history]));
        var log = new LoggerResult();
        string FileFor(int n) => Path.GetFullPath(Path.Combine(directory, $"v{n}", "UpgradeProbe.dll"));
        var container = packages.AssemblyContainer;
        var original = container.LoadAssemblyFromPath(FileFor(1), log)
            ?? throw new InvalidOperationException("Could not load the baseline fixture: " + log);
        var project = new PackageLoadedAssembly(new Stride.Core.Assets.ProjectReference(), FileFor(1)) { Assembly = original };
        Assembly CurrentAssembly() => project.Assembly ?? throw new InvalidOperationException("No fixture assembly is active.");
        int draft = 0;
        using (var transaction = history.CreateTransaction())
        {
            draft = 9;
            history.PushOperation(new Draft(() => draft = 0, () => draft = 9));
        }
        int Marker() => (int)CurrentAssembly().GetType("Marker", true)!.GetMethod("Read")!.Invoke(null, null)!;
        void Install(int n)
        {
            var batch = CollectibleScriptLoader.Begin(view);
            batch.Expect(project, FileFor(n));
            batch.RunAsync(() =>
            {
                var operation = new ReloadAssembliesOperation(container, new() { [project] = FileFor(n) }, []);
                operation.Execute(log);
                history.PushOperation(operation);
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        }
        void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
        Install(2);
        var good = CurrentAssembly();
        Assert(good.IsCollectible && Marker() == 2, "New script was not installed");
        history.Undo();
        Assert(project.Assembly == original && Marker() == 1 && history.CanRedo && draft == 9, "Undo lost revision or draft");
        var before = history.RetrieveAllTransactions().Select(t => t.Id).ToArray();
        var empty = CollectibleScriptLoader.Begin(view);
        empty.RunAsync(() => Task.CompletedTask).GetAwaiter().GetResult();
        Assert(history.CanRedo && history.RetrieveAllTransactions().Select(t => t.Id).SequenceEqual(before),
            "An empty reload created a tab-only history entry");
        try { Install(3); throw new Exception("Accepted a broken module"); }
        catch (InvalidOperationException) when (log.HasErrors) {}
        Assert(history.RetrieveAllTransactions().Select(t => t.Id).SequenceEqual(before) && draft == 9 && history.CanRedo
            && Marker() == 1 && project.Assembly == original && container.LoadedAssemblies.Single().Assembly == original,
            "Failed reload damaged history, draft, or installed module");
        history.Redo();
        Assert(project.Assembly == good && Marker() == 2 && draft == 9, "Redo failed to restore exact revision");
        history.Undo(); history.Undo();
        Assert(draft == 0 && Marker() == 1, "Authored edit was lost");
        bool unloading = false;
        System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(good)!.Unloading += _ => unloading = true;
        using (history.CreateTransaction()) history.PushOperation(new Draft(() => { }, () => { }));
        CollectibleScriptLoader.Retire(view);
        Assert(unloading, "The unused revision did not unload after its Redo entry was discarded.");
        Console.WriteLine("PASS 4.4.3 native assembly swap 1 -> 2, Undo -> 1, failing module initializer -> 1, Redo -> exact revision 2, then Undo of the original draft. Both history IDs survived at capacity.");
    }
}
