using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Stride.Assets.Presentation.AssetEditors;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Services;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.GameStudio.Preview;

namespace Stride.GameStudio.ViewModels;

public partial class DebuggingViewModel
{
    // Loaded CLR references determine which consumers can retain an old type identity,
    // even when a source edit leaves their compiler reference assemblies byte-identical.
    internal static List<string> InDependencyOrder(Dictionary<string, string[]> references, IEnumerable<string> changed)
    {
        var affected = changed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (references.Any(pair => !affected.Contains(pair.Key) && pair.Value.Any(affected.Contains)))
            foreach (var (name, dependencies) in references)
                if (dependencies.Any(affected.Contains)) affected.Add(name);

        var order = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string name)
        {
            if (!affected.Contains(name) || !visited.Add(name)) return;
            foreach (var dependency in references[name]) Visit(dependency);
            order.Add(name);
        }
        foreach (var name in affected) Visit(name);
        return order;
    }

    internal async Task<bool> PrepareReloadBatch(SessionViewModel session, LoggerResult log, Func<long> inputRevision, CollectibleScriptLoader.Batch? images = null)
    {
        long revision = inputRevision();
        bool StillCurrent() => session == SessionViewModel.Instance && revision == inputRevision();
        // The native watcher only posts a reload request when the pending list goes
        // from empty to nonempty. Entries arriving during a build share that request.
        while (StillCurrent())
        {
            var ready = await PrepareSnapshotAsync(session, log, StillCurrent, images);
            if (ready.HasValue) return ready.Value;
        }
        return false;
    }

    // A null result means the watcher replaced this snapshot during the build.
    private async Task<bool?> PrepareSnapshotAsync(SessionViewModel session, LoggerResult log,
        Func<bool> stillCurrent, CollectibleScriptLoader.Batch? images)
    {
        var pending = modifiedAssemblies;
        var original = pending.Keys.Cast<PackageLoadedAssembly>().ToArray();
        if (original.Length == 0)
        {
            UpdateCommands();
            return ReloadAssembliesCommand.IsEnabled;
        }
        RestoreProjectPaths(session);
        var projects = session.LocalPackages.SelectMany(p => p.Package.LoadedAssemblies)
            .Where(p => p.ProjectReference != null && p.Assembly != null)
            .Distinct().ToDictionary(p => p.Assembly.GetName().Name!, StringComparer.OrdinalIgnoreCase);
        if (original.Any(p => p.Assembly == null || projects.GetValueOrDefault(p.Assembly.GetName().Name!) != p))
            throw new InvalidOperationException("A pending project assembly no longer belongs to the session.");

        var oldReferences = projects.ToDictionary(pair => pair.Key, pair =>
            pair.Value.Assembly.GetReferencedAssemblies().Select(r => r.Name!).ToArray(), StringComparer.OrdinalIgnoreCase);
        var buildRoots = original.Select(p => p.Assembly.GetName().Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var originals = original.ToDictionary(p => p, p => pending[p]);
        var paths = projects.ToDictionary(pair => pair.Key, pair => pair.Value.Path, StringComparer.OrdinalIgnoreCase);
        var built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> order;
        while (true)
        {
            // Linked source files under the project asset directory can arrive as a Game
            // notification alone. Build first, then compare actual module generations.
            order = InDependencyOrder(oldReferences, buildRoots);
            var dependencies = order.SelectMany(n => oldReferences[n]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in order.Where(n => !dependencies.Contains(n) && built.Add(n)))
            {
                var result = await BuildProject(projects[name].ProjectReference.Location);
                if (!result.IsSuccessful) return false;
                if (result.AssemblyPath is string { Length: > 0 } output)
                    paths[name] = output;
            }
            if (!stillCurrent()) return false;
            if (original.Length != pending.Count || original.Any(p => !pending.TryGetValue(p, out var current) || !Equals(originals[p], current))) return null;

            var diskReferences = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, project) in projects)
            {
                using var stream = File.OpenRead(paths[name]);
                using var image = new PEReader(stream);
                var metadata = image.GetMetadataReader();
                if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != project.Assembly.ManifestModule.ModuleVersionId)
                    changed.Add(name);
                diskReferences[name] = metadata.AssemblyReferences.Select(handle =>
                    metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
            }
            if (!changed.IsSubsetOf(buildRoots))
            {
                buildRoots.UnionWith(changed);
                continue;
            }
            // Keep consumers of removed references in the swap, but install each new
            // binary after the dependencies its new metadata actually references.
            order = InDependencyOrder(diskReferences, InDependencyOrder(oldReferences, changed));
            break;
        }
        if (order.Count == 0)
        {
            // A late source notification can describe the generation already running.
            // Acknowledge it without touching Undo/Redo. Preserve native loadability work.
            pending.Clear();
            UpdateCommands();
            return ReloadAssembliesCommand.IsEnabled;
        }
        var watcher = projectWatcher;
        var tracked = watcher.SnapshotTrackedAssemblies().Where(t => t.LoadedAssembly != null)
            .ToDictionary(t => t.LoadedAssembly);
        var batch = new List<(PackageLoadedAssembly Project, ModifiedAssembly Entry)>();
        foreach (var name in order)
        {
            var project = projects[name];
            // Include indirectly reloaded projects in native source/component discovery.
            // Retain the original Roslyn project for Stride's source analysis.
            var entry = originals.GetValueOrDefault(project);
            if (tracked.TryGetValue(project, out var tracking)) entry.Project = tracking.Project;
            entry.LoadedAssembly = project;
            entry.ChangeType = AssemblyChangeType.Binary;
            entry.LoadedAssemblyPath = paths[name];
            images?.Expect(project, paths[name]);
            batch.Add((project, entry));
        }
        pending.Clear();
        foreach (var (project, entry) in batch) pending.Add(project, entry);
        foreach (var project in original)
            session.ServiceProvider.Get<UserDocumentationService>().ClearCachedAssemblyDocumentation(project.Assembly);
        log.Info($"Reloading dependent assemblies together: {string.Join(", ", order)}.");
        return true;
    }

    internal static void RestoreProjectPaths(SessionViewModel session)
    {
        foreach (var project in session.LocalPackages.SelectMany(p => p.Package.LoadedAssemblies))
        {
            if (project.ProjectReference == null || project.Assembly == null || !string.IsNullOrEmpty(project.Path)) continue;
            // A dependency resolved before its package was registered has an assembly
            // but no package path. Undo also needs the path of the image actually loaded.
            project.Path = session.AssemblyContainer.LoadedAssemblies.FirstOrDefault(
                entry => ReferenceEquals(entry.Assembly, project.Assembly))?.Path
                ?? throw new InvalidOperationException($"Cannot locate the loaded image for {project.Assembly.GetName().Name}.");
        }
    }
}
