using System.Reflection;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Stride.Core.Assets.Editor.View;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Presentation.Collections;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.View;
using Stride.Core.Presentation.ViewModels;
using Stride.GameStudio.Preview;
using ExplorerTree = Stride.Core.Presentation.Controls.TreeView;

internal static class FolderNavigationChecks
{
    internal static void Run()
    {
        // Use native location types without starting a game project or its asset compiler.
        var session = Bare<SessionViewModel>();
        var services = new ViewModelServiceProvider([new DispatcherService(Application.Current.Dispatcher), new UndoRedoService(16)]);
        typeof(ViewModelBase).GetProperty(nameof(ViewModelBase.ServiceProvider))!.SetValue(session, services);
        var package = Bare<PackageViewModel>();
        Field(typeof(SessionObjectViewModel), typeof(SessionViewModel)).SetValue(package, session);
        Field(typeof(PackageViewModel), typeof(Package)).SetValue(package,
            new Package { FullPath = Path.Combine(AppContext.BaseDirectory, "BrowserCheck.sdpkg") });
        var assets = new AssetMountPointViewModel(package);
        var project = assets.GetOrCreateDirectory("_Project", false);
        var scenes = project.GetOrCreateDirectory("Scenes", false);
        var art = project.GetOrCreateDirectory("Graphics", false);
        var locations = new ObservableList<object> { package };
        var view = Bare<AssetCollectionViewModel>();
        var selected = new ObservableList<object>();
        typeof(AssetCollectionViewModel).GetField("filteredContent", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, new ObservableList<object>());
        typeof(AssetCollectionViewModel).GetField("selectedContent", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, selected);
        typeof(AssetCollectionViewModel).GetField("<SelectedLocations>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(view, locations);
        var toolbar = new Button();
        var explorer = new DockPanel();
        explorer.Children.Add(toolbar);
        explorer.Children.Add(new ExplorerTree { Name = "DirectoryTreeView" });
        var outside = new Button();
        var panes = new StackPanel();
        panes.Children.Add(explorer);
        panes.Children.Add(outside);
        // Exercise the actual pane and event route without loading GameStudio's toolbar theme.
        var assetPane = new AssetViewUserControl { AssetCollection = view, Template = new ControlTemplate(typeof(AssetViewUserControl))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
        } };
        panes.Children.Add(assetPane);
        var presenter = (ContentPresenter)assetPane.FindName("AssetViewPresenter");
        var results = (Grid)presenter.Parent;
        ((Panel)results.Parent).Children.Remove(results);
        results.Children.Clear();
        var tile = new ListBoxItem { Content = "Asset" };
        var scroll = new ScrollBar();
        var search = new TextBox();
        results.Children.Add(tile);
        results.Children.Add(scroll);
        var browser = new StackPanel();
        browser.Children.Add(search);
        browser.Children.Add(results);
        results.Children.Add(presenter);
        presenter.Visibility = Visibility.Collapsed;
        assetPane.Content = browser;
        var window = new Window { Content = panes, Left = -20000, Top = -20000, Width = 320, Height = 200, ShowInTaskbar = false };
        using var behavior = new PropertyGridClicks(window, view);
        window.Show();
        try
        {
            outside.Focus();
            Visit(assets);
            Visit(project);
            Visit(scenes);
            Visit(art);
            var file = Bare<Stride.Assets.Presentation.ViewModel.MaterialViewModel>();
            selected.AddRange([scenes, file]);
            Click(tile, MouseButton.Left, false);
            Click(scroll, MouseButton.Left, false);
            Escape(search);
            if (selected.Count != 2) throw new Exception("Asset View cleared selection on a tile, scrollbar or text input.");
            var escape = Escape(tile);
            if (!escape.Handled || selected.Count != 0) throw new Exception("Escape did not clear the Asset View selection.");
            Expect(art);
            var filter = (Stride.Core.Presentation.Controls.SearchComboBox)assetPane.FindName("FilterSearchComboBox");
            filter.SearchText = "test";
            filter.IsDropDownOpen = true;
            Click(results, MouseButton.Left, false);
            if (filter.IsDropDownOpen || filter.SearchText != "test")
                throw new Exception("An empty-space click with no selection must dismiss suggestions and retain the search.");
            selected.AddRange([scenes, file]);
            Click(results, MouseButton.Left, false);
            if (selected.Count != 0) throw new Exception("An empty-space click did not clear the Asset View selection.");
            Expect(art);
            outside.Focus();
            Click(outside, MouseButton.XButton1, false);
            Expect(art);
            Click(assetPane, MouseButton.XButton1);
            Expect(scenes);
            toolbar.Focus();
            Click(outside, MouseButton.XButton1);
            Expect(project);
            Click(outside, MouseButton.XButton1);
            Expect(assets);
            Click(outside, MouseButton.XButton1);
            Expect(package);
            Click(outside, MouseButton.XButton1);
            Expect(package);
            Click(outside, MouseButton.XButton2);
            Expect(assets);
            Click(outside, MouseButton.XButton2);
            Expect(project);
            Click(outside, MouseButton.XButton2);
            Expect(scenes);
            Visit(assets, art);
            Click(toolbar, MouseButton.XButton2);
            Expect(assets, art);
            Click(toolbar, MouseButton.XButton1);
            Expect(scenes);
            Click(toolbar, MouseButton.XButton2);
            Expect(assets, art);
            // Non-folder explorer selections are skipped. A removed folder cannot be restored.
            Visit(new object());
            Click(toolbar, MouseButton.XButton1);
            Expect(assets, art);
            scenes.Parent = null;
            Click(toolbar, MouseButton.XButton1);
            Expect(project);
        }
        finally { window.Close(); }
        Console.WriteLine("PASS Asset View Escape and empty-space deselection, browser mouse buttons, focus scope and folder history.");

        void Visit(params object[] selection)
        {
            locations.Clear();
            locations.AddRange(selection);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }

        void Expect(params object[] selection)
        {
            if (!locations.SequenceEqual(selection)) throw new InvalidOperationException("Unexpected folder selection.");
        }
    }

    private static FieldInfo Field(Type declaringType, Type fieldType) => declaringType
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
        .Single(field => field.FieldType == fieldType);

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void Click(UIElement source, MouseButton button, bool handled = true)
    {
        var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        source.RaiseEvent(e);
        if (e.Handled != handled) throw new InvalidOperationException($"Unexpected routing for {button}.");
    }

    private static KeyEventArgs Escape(UIElement source)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source), Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        source.RaiseEvent(e);
        return e;
    }
}
