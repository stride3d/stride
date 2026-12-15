using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Stride.Core.Quantum;

internal static class PreviewListenerChecks
{
    public sealed class Example { public int Value { get; set; } }

    internal static void Run()
    {
        var presentation = typeof(Stride.Assets.Presentation.ViewModel.SceneViewModel).Assembly;
        var type = presentation.GetType("Stride.Assets.Presentation.AssetEditors.EntityHierarchyEditor.ViewModels.EntityHierarchyElementChangePropagator", true)!;
        var root = new NodeContainer().GetOrCreateNode(new Example());
        using var active = new GraphNodeChangeListener(root);
        active.Initialize();
        int notifications = 0;
        active.ValueChanged += (_, _) => notifications++;
        var retired = DestroyPreviewListener(type, root);
        root[nameof(Example.Value)].Update(7);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if (retired.IsAlive || notifications != 1)
            throw new InvalidOperationException($"Retired listener alive: {retired.IsAlive}. Active listener notifications: {notifications}.");
        GC.KeepAlive(root);
        Console.WriteLine("PASS destroying a scene change propagator released its node subscriptions and preserved the active listener.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DestroyPreviewListener(Type type, IGraphNode root)
    {
        // Exercise the native destruction path without starting the preview's asynchronous game loop.
        var propagator = RuntimeHelpers.GetUninitializedObject(type);
        var owner = type.BaseType!;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var links = owner.GetField("gameLinks", fields)!;
        links.SetValue(propagator, Activator.CreateInstance(links.FieldType));
        var listener = new GraphNodeChangeListener(root);
        listener.Initialize();
        owner.GetField("listener", fields)!.SetValue(propagator, listener);
        var queue = owner.GetField("propagatorQueue", fields)!;
        queue.SetValue(propagator, Activator.CreateInstance(queue.FieldType));
        var result = new WeakReference(listener);
        type.GetMethod("Destroy")!.Invoke(propagator, null);
        return result;
    }
}
