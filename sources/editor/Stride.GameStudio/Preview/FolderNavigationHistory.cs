using System.Collections.Specialized;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Collections;
using Stride.Core.Settings;

namespace Stride.GameStudio.Preview;

/// <summary>Folder visits shared by the asset browser and its directory tree, saved per project.</summary>
internal sealed class FolderNavigationHistory : IDisposable
{
    private const int VisitLimit = 128;
    internal sealed record Filter(FilterCategory Category, string DisplayName, string Value, bool Active);
    internal sealed record Search(string Query, bool Project, Filter[] Filters, Guid? AssetId, string? Folder);
    private sealed record Visit(object[] Locations, Search? Search);
    private sealed record SavedHistory(int Current, string[][] Visits, Search?[]? Searches = null);
    private static readonly SettingsKey<string> HistoryKey = new("Preview/AssetView/FolderHistory", PackageUserSettings.SettingsContainer, "")
    {
        DisplayName = "Asset View folder history",
        Description = "The most recent 128 folder visits, including searches left by opening a result's location or folder, and the current Back and Forward position for this project."
    };
    private static readonly SettingsKey<string> LastFolderKey = new("Preview/AssetView/LastFolder", PackageUserSettings.SettingsContainer, "")
    {
        DisplayName = "Last Asset View folder",
        Description = "The last folder opened in Asset View, stored as a path in the project tree. On reopen, a missing folder resolves to its nearest existing parent."
    };
    private readonly ProjectSourceFolders? project;
    private readonly ObservableList<object> locations;
    private readonly Dispatcher dispatcher;
    private readonly List<Visit> visits = [];
    private readonly Action<Search?> restoreSearch;
    private int current = -1;
    private bool restoring;
    private DispatcherOperation? pending;

    internal FolderNavigationHistory(ObservableList<object> locations, Dispatcher dispatcher, ProjectSourceFolders? project, Action<Search?> restoreSearch)
    {
        this.locations = locations;
        this.dispatcher = dispatcher;
        this.project = project;
        this.restoreSearch = restoreSearch;
        if (project?.UserSettings is { } settings) Restore(settings, project);
        locations.CollectionChanged += OnLocationsChanged;
        RecordVisit();
    }

    private void Restore(PackageUserSettings settings, ProjectSourceFolders folders)
    {
        var last = folders.ResolveFolder(settings.GetValue(LastFolderKey), nearestParent: true);
        var json = settings.GetValue(HistoryKey);
        SavedHistory? saved = null;
        if (!string.IsNullOrEmpty(json))
        {
            try { saved = JsonSerializer.Deserialize<SavedHistory>(json); }
            catch (JsonException) { /* The independent last-folder preference is still usable. */ }
        }
        if (saved?.Visits is { Length: > 0 and <= VisitLimit } entries && saved.Current >= 0 && saved.Current < entries.Length)
        {
            for (var i = 0; i < entries.Length; i++)
            {
                var paths = entries[i];
                var visit = paths?.Select(path => folders.ResolveFolder(path)).OfType<object>().Distinct().ToArray() ?? [];
                if (visit.Length != paths?.Length || visit.Length == 0)
                {
                    if (i != saved.Current || last == null) continue;
                    visit = [last];
                }
                var search = saved.Searches is { } searches && i < searches.Length ? searches[i] : null;
                if (visits.Count == 0 || search != null || visits[^1].Search != null || !visit.SequenceEqual(visits[^1].Locations))
                    visits.Add(new(visit, search));
                if (i <= saved.Current) current = visits.Count - 1;
            }
        }
        if (visits.Count != 0)
        {
            current = Math.Max(0, current);
            SelectVisit(visits[current].Locations);
            if (visits[current].Search is { } search) restoreSearch(search);
        }
        else if (last != null) SelectVisit([last]);
    }

    private void Save()
    {
        if (current < 0 || project?.UserSettings is not { } settings) return;
        var paths = visits.Select(visit => visit.Locations.All(IsAvailableFolder)
            ? visit.Locations.Select(FolderPath).ToArray() : Array.Empty<string>()).ToArray();
        var json = JsonSerializer.Serialize(new SavedHistory(current, paths, visits.Select(visit => visit.Search).ToArray()));
        var last = paths[current].LastOrDefault() ?? settings.GetValue(LastFolderKey);
        if (json == settings.GetValue(HistoryKey) && last == settings.GetValue(LastFolderKey)) return;
        settings.SetValue(HistoryKey, json);
        settings.SetValue(LastFolderKey, last);
        if (!settings.Save())
            GlobalLogger.GetLogger("Asset View").Warning("Could not save Asset View folder history.");
    }

    internal static string FolderPath(object location) => location is DirectoryBaseViewModel folder
        ? $"{folder.Package.Name}/{folder.Root.Name}/{folder.Path}".TrimEnd('/')
        : ((PackageViewModel)location).Name;

    private void SelectVisit(object[] visit)
    {
        if (locations.SequenceEqual(visit)) return;
        locations.Clear();
        locations.AddRange(visit);
    }

    private void OnLocationsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // A single navigation can clear the selection and add several locations.
        if (!restoring && pending == null)
            pending = dispatcher.InvokeAsync(() => RecordVisit(), DispatcherPriority.DataBind);
    }

    internal void RememberSearch(Search search)
    {
        pending?.Abort();
        RecordVisit();
        if (current >= 0 && locations.SequenceEqual(visits[current].Locations))
            visits[current] = visits[current] with { Search = search };
    }

    internal void RecordDestination()
    {
        pending?.Abort();
        RecordVisit(leftSearch: true);
    }

    private void RecordVisit(bool leftSearch = false)
    {
        pending = null;
        if (locations.Count == 0 || !locations.All(IsAvailableFolder)) return;
        if (current >= 0 && locations.SequenceEqual(visits[current].Locations) && !(leftSearch && visits[current].Search != null)) return;
        visits.RemoveRange(current + 1, visits.Count - current - 1);
        visits.Add(new(locations.ToArray(), null));
        if (visits.Count > VisitLimit) visits.RemoveAt(0);
        current = visits.Count - 1;
        Save();
    }

    internal static bool IsAvailableFolder(object location)
    {
        // Stride removes a folder by detaching its parent. Only packages track removal via IsDeleted.
        while (location is DirectoryViewModel directory)
        {
            if (directory.Parent is not { } parent) return false;
            location = parent;
        }
        if (location is MountPointViewModel mount) location = mount.Package;
        return location is PackageViewModel { IsDeleted: false };
    }

    internal void Navigate(MouseButton button)
    {
        if (button is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        if (pending != null)
        {
            pending.Abort();
            RecordVisit();
        }
        int direction = button == MouseButton.XButton1 ? -1 : 1;
        int next = current + direction;
        // Back from a non-folder explorer row returns to the most recent folder.
        if (direction < 0 && current >= 0 && !locations.SequenceEqual(visits[current].Locations)) next = current;
        for (; next >= 0 && next < visits.Count; next += direction)
        {
            var target = visits[next];
            if (!target.Locations.All(IsAvailableFolder)) continue;
            restoring = true;
            try
            {
                SelectVisit(target.Locations);
                if (target.Search != null || visits[current].Search != null) restoreSearch(target.Search);
                current = next;
            }
            finally { restoring = false; }
            Save();
            return;
        }
    }

    public void Dispose()
    {
        locations.CollectionChanged -= OnLocationsChanged;
        if (pending != null)
        {
            pending.Abort();
            RecordVisit();
        }
        Save(); // Capture folder renames that did not change the selection.
    }
}
