using System.Collections;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Stride.Assets.Presentation.AssemblyReloading;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets;
using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Reflection;
using Stride.Core.Serialization;
using Stride.Core.Presentation.Services;
using Stride.Core.Transactions;
using Stride.Updater;
using ImageLoader = System.Func<string, byte[], byte[]?, System.Reflection.Assembly?>;

namespace Stride.GameStudio.Preview;

internal sealed class CollectibleScriptLoader(Dictionary<string, Assembly> dependencies)
    : AssemblyLoadContext("Stride.ScriptRevision." + Guid.NewGuid().ToString("N"), isCollectible: true)
{
    private static readonly List<WeakReference<Assembly>> unloading = [];
    private static long lastSweep;
    private static readonly ConditionalWeakTable<SessionViewModel, HistoryState> histories = new();
    private sealed class HistoryState
    {
        internal bool Discarded;
        internal readonly Dictionary<Assembly, CollectibleScriptLoader> Revisions = [];
    }
    private static readonly FieldInfo swaps = typeof(ReloadAssembliesOperation)
        .GetField("loadedAssemblies", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private IEnumerable<Assembly> Bindings => dependencies.Values;

    protected override Assembly? Load(AssemblyName name) =>
        dependencies.GetValueOrDefault(name.Name!);

    // Only paths in the current native batch can take the custom byte-image path.
    internal sealed class Batch(SessionViewModel session)
    {
        private readonly Dictionary<string, (PackageLoadedAssembly Project, Assembly Original, Guid Module)> expected =
            new(StringComparer.OrdinalIgnoreCase);
        private ImageLoader? previous;

        internal void Expect(PackageLoadedAssembly project, string path)
        {
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            var metadata = pe.GetMetadataReader();
            expected.Add(Path.GetFullPath(path), (project, project.Assembly, metadata.GetGuid(metadata.GetModuleDefinition().Mvid)));
        }

        internal async Task RunAsync(Func<Task> reload)
        {
            // Native reload records the removal of components, the assembly swap,
            // and their restoration as nested operations. Publish them as one step
            // only after every package has installed the intended generation.
            var history = session.UndoRedoService;
            using var transaction = history.CreateTransaction();
            history.SetName(transaction, "Reload game assemblies");
            previous = session.AssemblyContainer.ManagedImageLoader;
            session.AssemblyContainer.ManagedImageLoader = LoadImage;
            try
            {
                await reload();
                if (expected.Values.Any(x => x.Project.Assembly?.ManifestModule.ModuleVersionId != x.Module ||
                    ReferenceEquals(x.Project.Assembly, x.Original)))
                    throw new InvalidOperationException("A project assembly failed to install during script reload.");
            }
            catch
            {
                history.RevertPending(transaction);
                if (expected.Values.Any(x => !ReferenceEquals(x.Project.Assembly, x.Original)))
                    throw new InvalidOperationException("The native rollback did not restore the original assembly batch.");
                throw;
            }
            finally
            {
                histories.GetOrCreateValue(session).Discarded = true;
                session.AssemblyContainer.ManagedImageLoader = previous;
            }
        }

        private Assembly? LoadImage(string path, byte[] bytes, byte[]? pdb)
        {
            if (!expected.TryGetValue(path, out var target)) return previous?.Invoke(path, bytes, pdb);
            using var image = new MemoryStream(bytes, writable: false);
            using var pe = new PEReader(image, PEStreamOptions.LeaveOpen);
            var metadata = pe.GetMetadataReader();
            if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != target.Module)
                throw new InvalidDataException($"Build output changed during reload: {path}");
            // Capture direct dependencies after their native installation. Late CLR
            // binding after Undo must use this revision's dependency identities.
            var references = metadata.AssemblyReferences.Select(handle =>
                metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bindings = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in session.AssemblyContainer.LoadedAssemblies)
                if (entry.Assembly.GetName().Name is { } name && references.Contains(name))
                    bindings.TryAdd(name, entry.Assembly);
            image.Position = 0;
            var context = new CollectibleScriptLoader(bindings);
            try
            {
                using var symbols = pdb == null ? null : new MemoryStream(pdb, writable: false);
                var assembly = context.LoadFromStream(image, symbols);
                histories.GetOrCreateValue(session).Revisions.Add(assembly, context);
                return assembly;
            }
            catch
            {
                context.Unload();
                throw;
            }
        }
    }

    internal static Batch Begin(SessionViewModel session)
    {
        histories.GetValue(session, owner =>
        {
            var state = new HistoryState();
            owner.UndoRedoService.TransactionDiscarded += (_, _) => state.Discarded = true;
            owner.UndoRedoService.Cleared += (_, _) => state.Discarded = true;
            return state;
        });
        return new Batch(session);
    }

    // Invoke on the UI thread once native reload and replay have both completed.
    internal static int Retire(SessionViewModel session)
    {
        var revisions = histories.GetOrCreateValue(session).Revisions;
        var owned = session.AssemblyContainer.LoadedAssemblies.Select(entry => entry.Assembly).ToHashSet();
        foreach (var transaction in session.UndoRedoService.RetrieveAllTransactions())
        foreach (var operation in transaction.Operations.SelectMany(DirtiableManager.GetDirtyingOperations).OfType<ReloadAssembliesOperation>())
        foreach (var pair in (IEnumerable)swaps.GetValue(operation)!)
        {
            foreach (var name in new[] { "OriginalAssembly", "NewAssembly" })
                if (pair.GetType().GetField(name)!.GetValue(pair) is Assembly assembly) owned.Add(assembly);
        }
        var queue = new Queue<Assembly>(owned);
        while (queue.TryDequeue(out var current))
            if (revisions.TryGetValue(current, out var revision))
                foreach (var dependency in revision.Bindings)
                    if (owned.Add(dependency)) queue.Enqueue(dependency);
        int count = 0;
        foreach (var assembly in revisions.Keys.Except(owned).ToArray())
        {
            var context = revisions[assembly];
            ReleaseKnownCaches(assembly);
            unloading.Add(new WeakReference<Assembly>(assembly, trackResurrection: true));
            revisions.Remove(assembly);
            context.Unload();
            count++;
        }
        return count;
    }

    // A later WPF lookup can cache an assembly name again while the native reload
    // is closing its previews. Weak observations must never extend that lifetime.
    internal static void Sweep(SessionViewModel session)
    {
        if (histories.TryGetValue(session, out var history) && history.Discarded &&
            session.UndoRedoService.TransactionCompletion.IsCompletedSuccessfully &&
            session.UndoRedoService.UndoRedoCompletion.IsCompletedSuccessfully)
        {
            history.Discarded = false;
            Retire(session);
        }
        if (unloading.Count == 0 || Environment.TickCount64 - lastSweep < 1000) return;
        lastSweep = Environment.TickCount64;
        var pending = new HashSet<Assembly>();
        unloading.RemoveAll(reference => !reference.TryGetTarget(out var assembly) || !pending.Add(assembly));
        if (pending.Count != 0) ReleaseWpfNames(pending);
    }

    private static void ReleaseWpfNames(HashSet<Assembly> retired)
    {
        const BindingFlags fields = BindingFlags.Static | BindingFlags.NonPublic;
        foreach (var framework in AssemblyLoadContext.Default.Assemblies)
        {
            var helper = framework.GetName().Name switch
            {
                "WindowsBase" => "MS.Internal.WindowsBase.SafeSecurityHelper",
                "PresentationCore" => "MS.Internal.PresentationCore.SafeSecurityHelper",
                "System.Xaml" => "System.Xaml.SafeSecurityHelper",
                _ => null
            };
            if (helper == null || framework.GetType(helper) is not { } type ||
                type.GetField("syncObject", fields)?.GetValue(null) is not { } sync) continue;
            lock (sync)
                if (type.GetField("_assemblies", fields)?.GetValue(null) is Dictionary<object, AssemblyName> names)
                    foreach (var assembly in retired) names.Remove(assembly);
        }
    }

    private static void ReleaseKnownCaches(Assembly retired)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static object Field(Type type, object? target, string name) =>
            type.GetField(name, fields)!.GetValue(target)!;
        bool Owned(Type? type) => type != null && (type.Assembly == retired ||
            type.HasElementType && Owned(type.GetElementType()) ||
            type.IsConstructedGenericType && type.GenericTypeArguments.Any(Owned));
        bool RetiredMember(MemberInfo member) => Owned(member as Type) || Owned(member.DeclaringType) || Owned(member.ReflectedType);
        static void Remove(IDictionary dictionary, Func<object, bool> matches)
        {
            foreach (var key in dictionary.Keys.Cast<object>().Where(matches).ToArray()) dictionary.Remove(key);
        }

        var serializers = typeof(DataSerializerFactory);
        lock (Field(serializers, null, "Lock"))
            ((IDictionary)Field(serializers, null, "AvailableAssemblySerializers")).Remove(retired);
        var registry = typeof(AssemblyRegistry);
        lock (Field(registry, null, "Lock"))
            ((IDictionary)Field(registry, null, "AssemblyToScanTypes")).Remove(retired);
        var updater = typeof(UpdateEngine);
        Remove((IDictionary)Field(updater, null, "UpdateKeys"), key => Owned((Type)Field(key.GetType(), key, "Owner")));
        Remove((IDictionary)Field(updater, null, "MemberResolvers"), key => Owned((Type)key));

        var factory = TypeDescriptorFactory.Default;
        var descriptors = (IDictionary)Field(typeof(TypeDescriptorFactory), factory, "registeredDescriptors");
        lock (descriptors) Remove(descriptors, key => Owned((Type)key));
        var attributes = factory.AttributeRegistry;
        lock (Field(typeof(AttributeRegistry), attributes, "lockObject"))
        {
            Remove((IDictionary)Field(typeof(AttributeRegistry), attributes, "registeredAttributes"),
                key => RetiredMember((MemberInfo)key));
            Remove((IDictionary)Field(typeof(AttributeRegistry), attributes, "cachedAttributes"), key =>
            {
                var member = (MemberInfo)Field(key.GetType(), key, "memberInfo");
                return RetiredMember(member);
            });
        }
        foreach (var (type, name) in new[]
        {
            (typeof(Stride.Core.Reflection.TypeExtensions), "AnonymousTypes"),
            (updater.Assembly.GetType("Stride.Updater.BlittableHelper", throwOnError: true)!, "blittableTypesCache"),
            (typeof(AttachedReferenceManager), "EmptyCtorCache"),
            (typeof(Stride.Engine.Entity).Assembly.GetType("Stride.Engine.EntityComponentAttributes", true)!, "ComponentAttributes")
        })
        {
            var dictionary = (IDictionary)Field(type, null, name);
            lock (dictionary) Remove(dictionary, key => Owned((Type)key));
        }
        var display = (IDictionary)Field(typeof(Stride.Core.DisplayAttribute), null, "RegisteredDisplayAttributes");
        lock (display) Remove(display, key => RetiredMember((MemberInfo)key));
        // The editor registers project graphs on its editor thread. All graph
        // removals here occur after the transaction has completed on that thread.
        var quantum = typeof(Stride.Core.Assets.Quantum.AssetQuantumRegistry);
        ((HashSet<Assembly>)Field(quantum, null, "RegisteredAssemblies")).Remove(retired);
        foreach (var field in new[] { "NodeGraphTypes", "GenericNodeGraphDefinitionTypes", "NodeGraphDefinitions" })
        {
            var graphs = (IDictionary)Field(quantum, null, field);
            Remove(graphs, key => Owned((Type)key) || Owned(graphs[key] is Type graphType ? graphType : graphs[key]?.GetType()));
        }
        ReleaseWpfNames([retired]);
    }
}
