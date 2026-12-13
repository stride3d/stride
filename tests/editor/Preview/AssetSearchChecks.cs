using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.View;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.View;
using Stride.Core.Presentation.ViewModels;
using Stride.GameStudio.Preview;

internal static class AssetSearchChecks
{
    internal static void Run()
    {
        EditorSettings.Initialize();
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        TileRecyclingChecks.Run();
        var packagePath = Path.Combine(AppContext.BaseDirectory, $"AssetSearch-{Guid.NewGuid():N}.sdpkg");
        try
        {
            RunSession(packagePath, false, exerciseSearch: true);
            RunSession(packagePath, true, exerciseSearch: false);
            RunSession(packagePath, false, exerciseSearch: false);
        }
        finally { File.Delete(packagePath + ".user"); }
        Console.WriteLine("PASS Asset View type, tag and name search, folder navigation, preferences and history across sessions.");
    }

    private static void RunSession(string packagePath, bool expectedScope, bool exerciseSearch)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var services = new ViewModelServiceProvider([new DispatcherService(dispatcher), new UndoRedoService(16)]);
        var session = Bare<SessionViewModel>();
        typeof(ViewModelBase).GetProperty(nameof(ViewModelBase.ServiceProvider))!.SetValue(session, services);
        var packages = Bare<PackageSession>();
        SetField(packages, "dependenciesLock", new object());
        SetField(packages, "dependencies", Bare<Stride.Core.Assets.Analysis.AssetDependencyManager>());
        SetField(session, "session", packages);
        var local = new PackageCategoryViewModel("Local", session, Comparer<PackageViewModel>.Default);
        SetField(session, "packageCategories", new Dictionary<string, PackageCategoryViewModel> { [SessionViewModel.LocalPackageCategoryName] = local });
        var package = Bare<ProjectViewModel>();
        SetField<SessionObjectViewModel>(package, "<Session>k__BackingField", session);
        var model = new Package { FullPath = packagePath };
        SetField<PackageViewModel>(package, "<Package>k__BackingField", model);
        SetField<PackageViewModel>(package, "<PackageContainer>k__BackingField",
            new SolutionProject(model, Guid.NewGuid(), Path.Combine(Path.GetDirectoryName(packagePath)!, "Example.Game.csproj")));
        model.AssetFolders.Add(new AssetFolder("Assets"));
        var root = new AssetMountPointViewModel(package);
        SetField<PackageViewModel>(package, "<AssetMountPoint>k__BackingField", root);
        var code = new ProjectCodeViewModel(package);
        SetField(package, "<Code>k__BackingField", code);
        AssetViewModel script = Bare<Stride.Assets.Presentation.ViewModel.CodeAssetViewModel>();
        SetField(script, "name", "Garden Script");
        code.GetOrCreateDirectory("Assets/Source", false).AddAsset(script, false);
        const string parentPath = "Source/Editor Tools";
        const string lastPath = parentPath + "/Colliders";
        code.GetOrCreateDirectory("Assets/" + (exerciseSearch || expectedScope ? lastPath : parentPath), false);
        local.Content.Add(package);
        var selected = root.GetOrCreateDirectory("Selected", false);
        var remote = root.GetOrCreateDirectory("Elsewhere", false);
        var match = remote.GetOrCreateDirectory("Garden Artwork", false);
        AssetViewModel garden = Bare<Stride.Assets.Presentation.ViewModel.MaterialViewModel>();
        SetField(garden, "name", "Garden Sprite");
        typeof(AssetViewModel).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(DirectoryBaseViewModel)).SetValue(garden, remote);
        remote.AddAsset(garden, false);
        var view = new AssetCollectionViewModel(services, session, AssetCollectionViewModel.AllFilterCategories);
        SetField(session, "<ActiveAssetView>k__BackingField", view);
        using (var folders = new ProjectSourceFolders(session, dispatcher))
        {
            var test = root.GetOrCreateDirectory("Source/Test/Nested", false);
            var scriptFolder = folders.ResolveCreationDirectory(typeof(Stride.Assets.Scripts.ScriptSourceFileAsset), test);
            if (scriptFolder.Path.TrimEnd('/') != "Assets/Source/Test/Nested" || scriptFolder.Package != package)
                throw new Exception($"New scripts target {scriptFolder.Path}, selected {test.Path}, package {scriptFolder.Package.Name}, game {package.Name}.");
            if (folders.ResolveCreationDirectory(typeof(Stride.Assets.Materials.MaterialAsset), test) != test)
                throw new Exception("Native content creation changed its target.");
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            if (folders.ResolveCreationDirectory(typeof(Stride.Assets.Materials.MaterialAsset), scriptFolder) != test)
                throw new Exception("Content created from the mirrored Code folder lost its physical destination.");
            if (folders.ResolveCreationDirectory(typeof(Stride.Assets.Scripts.ScriptSourceFileAsset), scriptFolder) != scriptFolder)
                throw new Exception("Native Code creation changed its target.");
            var library = Bare<ProjectViewModel>();
            SetField<SessionObjectViewModel>(library, "<Session>k__BackingField", session);
            var libraryModel = new Package { FullPath = Path.Combine(AppContext.BaseDirectory, "Physics.sdpkg") };
            SetField<PackageViewModel>(library, "<Package>k__BackingField", libraryModel);
            SetField<PackageViewModel>(library, "<PackageContainer>k__BackingField",
                new SolutionProject(libraryModel, Guid.NewGuid(), Path.Combine(AppContext.BaseDirectory, "Example.Library.csproj")));
            SetField<PackageViewModel>(library, "<AssetMountPoint>k__BackingField", new AssetMountPointViewModel(library));
            var libraryCode = new ProjectCodeViewModel(library);
            SetField(library, "<Code>k__BackingField", libraryCode);
            var linked = libraryCode.GetOrCreateDirectory("Class Files/Physics/Nested", false);
            local.Content.Add(library);
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            var linkedTarget = folders.ResolveCreationDirectory(typeof(Stride.Assets.Scripts.ScriptSourceFileAsset), linked);
            if (!ReferenceEquals(linkedTarget, linked))
                throw new Exception("The selected library must retain ownership of its scripts.");
            local.Content.Remove(library);
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
        view.ClearAssetFilters();
        view.SortAssetsCommand.Execute(SortRule.Name);
        view.SelectedLocations.Add(selected);
        view.ChangeDisplayAssetModeCommand.Execute(DisplayAssetMode.AssetAndFolderInSelectedFolder);
        var filter = new AssetCollectionViewModel.AssetFilterViewModel(view, FilterCategory.AssetName, "Garden", "Garden");
        view.AddAssetFilter(filter);
        var pane = new AssetViewUserControl { AssetCollection = view, Template = new ControlTemplate(typeof(AssetViewUserControl))
            { VisualTree = new FrameworkElementFactory(typeof(Border)) } };
        var window = new Window { Content = pane, Left = -20000, Top = -20000, Width = 320, Height = 200, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        using var behavior = new PropertyGridClicks(window, view);
        var expectedFolder = exerciseSearch ? selected : root.GetDirectory(expectedScope ? lastPath : parentPath);
        var search = (FrameworkElement)pane.FindName("FilterSearchComboBox");
        var toolbar = (ToolBar)search.Parent;
        var index = toolbar.Items.IndexOf(search);
        var toggle = (ToggleButton)toolbar.Items[index - 1];
        if (!Equals(toggle.Content, "Project") || toggle.IsChecked != expectedScope) throw new Exception("Incorrect initial Project toggle state.");
        Check(expectedScope);
        if (!exerciseSearch)
        {
            if (expectedScope)
            {
                Back();
                Expect(selected, remote);
                // This search visit was serialized by the first session. Its directory
                // objects and the result tile are new instances after the project reopens.
                int steps = 0;
                while (view.AssetFilterPattern != "art" && steps < 10) { Back(); steps++; }
                Expect(remote);
                if (view.AssetFilterPattern != "art" || toggle.IsChecked != false ||
                    view.SelectedContent.Cast<object>().SingleOrDefault() != match)
                    throw new Exception("Reopening the project lost the saved search visit or its folder selection.");
                for (int i = 0; i < steps; i++) Forward();
                Expect(selected, remote);
                Forward();
                Expect(expectedFolder!);
                Forward();
                Expect(remote);
                Back();
                Visit(match); // A new branch replaces the old forward visit.
                Back();
            }
            else
            {
                Forward();
                Expect(match);
                Forward();
                Expect(match);
                Back();
            }
            Toggle(false);
            Check(false);
            window.Close();
            return;
        }
        Toggle(true);
        Check(true);
        filter.IsActive = false;
        Check(false);
        filter.IsActive = true;
        Check(true);
        Toggle(false);
        Check(false);
        Toggle(true);
        view.ClearAssetFilters();
        Check(false);
        view.AddAssetFilter(filter);
        Check(true);
        view.ClearAssetFilters();
        var presenter = (ContentPresenter)pane.FindName("AssetViewPresenter");
        var displayed = CollectionViewSource.GetDefaultView(BindingOperations.GetBinding(presenter, UIElement.VisibilityProperty)!.Source);
        var box = (Stride.Core.Presentation.Controls.SearchComboBox)search;
        var parts = new FrameworkElementFactory(typeof(Grid));
        parts.AppendChild(new FrameworkElementFactory(typeof(Stride.Core.Presentation.Controls.TextBox), "PART_EditableTextBox"));
        parts.AppendChild(new FrameworkElementFactory(typeof(ListBox), "PART_ListBox"));
        box.Template = new ControlTemplate(box.GetType()) { VisualTree = parts };
        box.ApplyTemplate();
        var input = (Stride.Core.Presentation.Controls.TextBox)box.Template.FindName("PART_EditableTextBox", box);
        input.Name = "PART_EditableTextBox";
        CheckMetadataSearch();
        void CheckMetadataSearch()
        {
            AssetViewModel scene = Bare<Stride.Assets.Presentation.ViewModel.SceneViewModel>();
            SetField(scene, "name", "Reference Map");
            void SetMetadata(AssetViewModel asset, Asset data, params string[] tags)
            {
                SetField(asset, "assetItem", new AssetItem(asset.Name, data));
                SetField(asset, "<Tags>k__BackingField", new Stride.Core.Presentation.Collections.ObservableList<string>(tags));
            }
            SetMetadata(scene, new Stride.Assets.Entities.SceneAsset(), "playable");
            SetMetadata(garden, new Stride.Assets.Materials.MaterialAsset(), "art");
            SetField(session, "assetIdMap", new System.Collections.Concurrent.ConcurrentDictionary<AssetId, AssetViewModel>(
                new[] { KeyValuePair.Create(garden.Id, garden) }));
            SetMetadata(script, new Stride.Assets.Scripts.ScriptSourceFileAsset());
            remote.AddAsset(scene, false);
            var sceneType = new AssetCollectionViewModel.AssetFilterViewModel(view, FilterCategory.AssetType, scene.AssetType.FullName!, "Scene");
            var playable = new AssetCollectionViewModel.AssetFilterViewModel(view, FilterCategory.AssetTag, "playable", "playable");
            view.AddAssetFilter(sceneType);
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            {
                ExpectResults(scene);
                Toggle(false);
                ExpectResults();
                Toggle(true);
                ExpectResults(scene);
                view.AddAssetFilter(playable);
                sceneType.IsActive = false;
                ExpectResults(scene);
                Type("Garden");
                ExpectResults();
                Type("");
                ExpectResults(scene);
                playable.IsActive = false;
                view.AddAssetFilter(filter);
                dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                if (!displayed.Contains(match)) throw new Exception("Name-only search lost its matching folder.");
                sceneType.IsActive = true;
                ExpectResults();
                view.ClearAssetFilters();
            }

            void ExpectResults(params object[] expected)
            {
                dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                if (!displayed.Cast<object>().SequenceEqual(expected))
                    throw new Exception("Unexpected Asset view tiles for the active metadata filters.");
            }
        }
        void Type(string text)
        {
            input.Text = text;
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            if (view.AssetFilterPattern != text) throw new Exception($"Search expected {text}, input {input.Text}, part {input.Name}, SearchText {box.SearchText}, model {view.AssetFilterPattern}.");
        }
        Type("gard");
        if (!displayed.Contains(garden) || !displayed.Contains(script) || !displayed.Contains(match) || view.CurrentAssetFilters.Count != 0)
            throw new Exception("Live project search missed a result or committed a partial query.");
        box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, input, pane)
            { RoutedEvent = Keyboard.PreviewLostKeyboardFocusEvent });
        box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, input, pane)
            { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
        dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        if (input.Text != "gard" || !input.HasText || view.AssetFilterPattern != "gard" || !displayed.Contains(garden))
            throw new Exception("Moving focus to a result must retain the filter and keep the watermark hidden.");
        Toggle(false);
        Check(false);
        // The empty-space click already moved keyboard focus to the pane. Only now
        // does the toolbar move its remembered logical focus from the input to Project.
        FocusManager.SetFocusedElement(toolbar, input);
        toolbar.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, pane, toggle)
            { RoutedEvent = Keyboard.PreviewGotKeyboardFocusEvent });
        FocusManager.SetFocusedElement(toolbar, toggle);
        Toggle(true);
        Check(true);
        if (input.Text != "gard" || view.AssetFilterPattern != "gard" || !input.HasText)
            throw new Exception("Returning to the Project toggle cleared the search.");
        Type("gard spr");
        if (!displayed.Contains(garden) || displayed.Contains(script) || displayed.Contains(match))
            throw new Exception("Typing a second word did not narrow Asset View.");
        int resultResets = 0, added = 0, removed = 0;
        displayed.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resultResets++;
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add) added += args.NewItems!.Count;
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove) removed += args.OldItems!.Count;
        };
        Type("sprite");
        if (resultResets != 0 || added != 0 || removed != 0 || !displayed.Contains(garden))
            throw new Exception("An equivalent set of matches rebuilt the result tiles.");
        var newMatch = remote.GetOrCreateDirectory("New Sprite", false);
        dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        if (!displayed.Contains(newMatch)) throw new Exception("New content was filtered using the previous query.");
        added = removed = 0;
        input.Text = "art";
        input.Text = "script";
        dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        if (resultResets != 0 || added != 1 || removed != 2 || !displayed.Contains(script) || displayed.Contains(garden))
            throw new Exception("Queued edits must add and remove only the rows whose membership changed.");
        Toggle(false);
        Check(false);
        Visit(remote);
        Type("art");
        if (!displayed.Contains(match) || displayed.Contains(garden)) throw new Exception("Local folder search failed.");
        Type("");
        if (input.HasText) throw new Exception("Clearing the query must restore the filter watermark.");
        if (!displayed.Contains(garden) || !displayed.Contains(match)) throw new Exception("Clearing search did not restore folder contents.");
        CheckFolderClicks();
        Visit(selected);
        Toggle(true);
        var last = root.GetDirectory(lastPath) ?? throw new Exception("Missing mapped folder.");
        Visit(selected, remote);
        Visit(root.GetOrCreateDirectory("First session only", false));
        Visit(last);
        Visit(remote);
        Back();
        if (view.SelectedLocations.Single() != last) throw new Exception("Back did not select the folder to persist.");
        CheckSelectionEditing();
        window.Close();

        void CheckFolderClicks()
        {
            var host = (Border)VisualTreeHelper.GetChild(pane, 0);
            var list = new Stride.Core.Assets.Editor.View.Controls.EditableContentListBox();
            list.ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(TextBlock)) };
            list.Items.Add(garden);
            list.Items.Add(match);
            host.Child = list;
            list.Template = new ControlTemplate(list.GetType()) { VisualTree = new FrameworkElementFactory(typeof(ItemsPresenter)) };
            window.UpdateLayout();
            Toggle(true);
            Visit(selected);
            Type("gard");
            var fileTile = (UIElement)list.ItemContainerGenerator.ContainerFromItem(garden);
            if (Click(fileTile).Handled) throw new Exception("Selecting a search result intercepted the native click.");
            Expect(selected);
            Type("");
            Expect(remote);
            if (view.SelectedContent.Cast<object>().SingleOrDefault() != garden)
                throw new Exception("Clearing the query did not retain the selected asset in its own folder.");
            Back();
            Expect(selected);
            if (input.Text != "gard") throw new Exception("Back did not restore the search before revealing its result.");
            var folderTile = (UIElement)list.ItemContainerGenerator.ContainerFromItem(match);
            Click(folderTile);
            Type("");
            ExpectEntered(remote);
            if (view.SelectedContent.Cast<object>().SingleOrDefault() != match)
                throw new Exception("Clearing the query did not select the folder tile in its parent.");
            Visit(selected);
            view.AddAssetFilter(filter);
            Click(fileTile);
            view.ClearAssetFilters();
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Expect(remote);
            Visit(selected);
            Type("gard");
            Click(fileTile);
            Type("no match for this query");
            Type("");
            Expect(selected);
            Visit(remote);
            Toggle(false);
            Type("art");
            if (Click((UIElement)list.ItemContainerGenerator.ContainerFromItem(garden)).Handled || input.Text != "art")
                throw new Exception("Selecting a file cleared the search.");
            if (Click(folderTile).Handled || input.Text != "art" || view.SelectedLocations.Single() != remote)
                throw new Exception("A single click on a folder tile must only select it.");
            view.AddAssetFilter(filter);
            if (!Click(folderTile, 2).Handled) throw new Exception("Double-clicking a matching folder tile did not navigate.");
            ExpectEntered(match);
            Toggle(true); // Back restores the scope used to find the result.
            Back();
            Expect(remote);
            if (toggle.IsChecked != false || input.Text != "art" || view.AssetFilterPattern != "art" ||
                !view.CurrentAssetFilters.Any(f => f.IsActive && f.Filter == filter.Filter) ||
                !displayed.Contains(match) || view.SelectedContent.Cast<object>().SingleOrDefault() != match)
                throw new Exception("Back did not restore the local search, filter tag and selected folder result.");
            Forward();
            ExpectEntered(match);
            host.Child = null;

            Toggle(true);
            Type("gard");
            view.AddAssetFilter(filter);
            var tree = (Stride.Core.Presentation.Controls.TreeView)System.Windows.Markup.XamlReader.Parse("""
                <s:TreeView xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:s="http://schemas.stride3d.net/xaml/presentation"
                            xmlns:i="http://schemas.microsoft.com/xaml/behaviors" Name="DirectoryTreeView">
                    <i:Interaction.Behaviors><s:TreeViewBindableSelectedItemsBehavior SelectedItems="{Binding SelectedLocations}"/></i:Interaction.Behaviors>
                </s:TreeView>
                """);
            tree.DataContext = view;
            tree.Template = new ControlTemplate(tree.GetType()) { VisualTree = new FrameworkElementFactory(typeof(ItemsPresenter)) };
            tree.Items.Add(selected);
            tree.Items.Add(match);
            tree.Items.Add(remote);
            host.Child = tree;
            window.UpdateLayout();
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            var row = (Stride.Core.Presentation.Controls.TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            if (Click(row).Handled) throw new Exception("Clicking an explorer folder intercepted native selection.");
            tree.SelectedItems.Clear();
            row.IsSelected = true;
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Expect(selected);
            if (input.Text != "gard" || view.AssetFilterPattern != "gard" || !filter.IsActive ||
                toggle.IsChecked != true || !displayed.Contains(garden))
                throw new Exception("Selecting an explorer folder lost the active project search.");
            Toggle(false);
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            if (input.Text != "gard" || displayed.Contains(garden)) throw new Exception("Local search did not follow the selected folder.");
            var remoteRow = (Stride.Core.Presentation.Controls.TreeViewItem)tree.ItemContainerGenerator.ContainerFromItem(remote);
            if (Click(remoteRow).Handled) throw new Exception("Local search intercepted an explorer folder click.");
            tree.SelectedItems.Clear();
            remoteRow.IsSelected = true;
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Expect(remote);
            if (input.Text != "gard" || !filter.IsActive || !displayed.Contains(garden))
                throw new Exception("An explorer folder click did not reapply the local search in the new folder.");
            view.ClearAssetFilters();
            Type("");
            tree.DataContext = null;
            host.Child = null;

            MouseButtonEventArgs Click(UIElement element, int count = 1)
            {
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent };
                typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.SetValue(click, count);
                element.RaiseEvent(click);
                return click;
            }
            void ExpectEntered(DirectoryBaseViewModel folder)
            {
                dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Expect(folder);
                if (input.Text != "" || box.IsDropDownOpen || view.AssetFilterPattern != "" || view.CurrentAssetFilters.Any(f => f.IsActive))
                    throw new Exception("A folder click retained some of the previous search.");
            }
        }

        void CheckSelectionEditing()
        {
            // Mount just the real search control in the offscreen pane for routed keyboard input.
            var host = (Border)VisualTreeHelper.GetChild(pane, 0);
            int searchIndex = toolbar.Items.IndexOf(box);
            toolbar.Items.RemoveAt(searchIndex);
            host.Child = box;
            box.DataContext = view;
            window.UpdateLayout();
            if (!input.Focus()) throw new Exception("Could not focus the Asset View filter.");
            foreach (bool suggestionsOpen in new[] { false, true })
            {
                CheckSelectedEdit(0, 7, () => TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, input, "x")), "x");
                CheckSelectedEdit(0, 7, () => EditingCommands.Backspace.Execute(null, input), "");
                CheckSelectedEdit(0, 7, () => EditingCommands.Delete.Execute(null, input), "");
                CheckSelectedEdit(2, 3, () => TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, input, "x")), "texin");

                void CheckSelectedEdit(int start, int length, Action edit, string expected)
                {
                    input.Text = "terrain";
                    box.IsDropDownOpen = suggestionsOpen;
                    input.Select(start, length);
                    input.ForceValidate(); // Run the same callback as delayed validation, between selection and input.
                    if (!box.IsDropDownOpen || input.SelectionStart != start || input.SelectionLength != length)
                        throw new Exception("Opening filter suggestions collapsed the text selection.");
                    edit();
                    dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    if (input.Text != expected || view.AssetFilterPattern != expected || !input.IsKeyboardFocused)
                        throw new Exception($"Expected selected filter edit '{expected}', got '{input.Text}'.");
                }
            }
            input.Text = "";
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            host.Child = null;
            box.ClearValue(FrameworkElement.DataContextProperty);
            toolbar.Items.Insert(searchIndex, box);
        }

        void Back() => pane.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.XButton1)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
        void Forward() => pane.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.XButton2)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
        void Expect(params DirectoryBaseViewModel[] folders)
        {
            if (!view.SelectedLocations.SequenceEqual(folders)) throw new Exception("Incorrect restored folder history position.");
        }
        void Visit(params DirectoryBaseViewModel[] folders)
        {
            view.SelectedLocations.Clear();
            view.SelectedLocations.AddRange(folders);
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
        void Toggle(bool value)
        {
            toggle.IsChecked = value;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        void Check(bool global)
        {
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            if (view.FilteredContent.Contains(garden) != global || view.FilteredContent.Contains(script) != global || view.FilteredContent.Contains(match) != global ||
                view.SelectedLocations.Single() != expectedFolder || view.DisplayAssetMode != DisplayAssetMode.AssetAndFolderInSelectedFolder)
                throw new Exception($"Unexpected results or folder setting for project search = {global}.");
        }
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void SetField<T>(T owner, string name, object value) =>
        typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(owner, value);
}
