using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Mathematics;
using Stride.Core.Presentation.Extensions;
using Stride.Core.Presentation.Themes;
using Stride.GameStudio.Preview;
using Tree = Stride.Core.Presentation.Controls.TreeView;
using TreeItem = Stride.Core.Presentation.Controls.TreeViewItem;

internal static class EditorAccentChecks
{
    internal static void Run()
    {
        EditorSettings.Initialize();
        var key = EditorAccent.Colour;
        if (!key.Container.GetAllSettingsKeys().Contains(key) || key.DisplayName.ToString() != $"{ThemesSettings.Themes}/Accent colour" ||
            key.Name.ToString() != "Preview/Appearance/AccentColour")
            throw new Exception("The native Appearance preference is missing.");
        var previewRed = System.Windows.Media.Color.FromRgb(0xD3, 0x25, 0x3B);
        if (key.DefaultValue.ToSystemColor() != previewRed) throw new Exception("Incorrect default accent.");
        var nativeBlue = new Color3(0, 122f / 255, 204f / 255);
        var chosen = new Color3(1, 0, 1);
        string file = Path.Combine(Path.GetTempPath(), $"stride-accent-{Guid.NewGuid():N}.yaml");
        try
        {
            var profile = key.Container.CreateSettingsProfile(false);
            key.SetValue(chosen, profile);
            if (!key.Container.SaveSettingsProfile(profile, file)) throw new Exception("Could not save accent.");
            key.Container.UnloadSettingsProfile(profile);
            var loaded = key.Container.LoadSettingsProfile(file, false);
            if (loaded == null || key.GetValue(loaded, true) != chosen) throw new Exception("Colour did not survive native settings reload.");
            key.Container.UnloadSettingsProfile(loaded);
        }
        finally { File.Delete(file); }

        ThemeController.CurrentTheme = ThemeType.ExpressionDark;
        var app = Application.Current;
        ResourceDictionary DockTheme() => new() { Source = new Uri("/Stride.GameStudio;component/Theme.AvalonDock.xaml", UriKind.Relative) };
        app.Resources.MergedDictionaries.Add(DockTheme());
        var tree = new Tree { Width = 240, Height = 60, Name = "DirectoryTreeView" };
        tree.Items.Add("Main Scene");
        var dock = (FrameworkElement)XamlReader.Parse("""
            <ad:DockingManager xmlns:ad="clr-namespace:AvalonDock;assembly=AvalonDock"
                xmlns:m="clr-namespace:AvalonDock.Layout;assembly=AvalonDock" Width="240" Height="120">
                <m:LayoutRoot><m:LayoutPanel><m:LayoutDocumentPane>
                    <m:LayoutDocument Title="Main Scene" IsSelected="True" IsActive="True"/>
                    <m:LayoutDocument Title="MainScene"/>
                </m:LayoutDocumentPane></m:LayoutPanel></m:LayoutRoot>
            </ad:DockingManager>
            """);
        var content = new StackPanel();
        content.Children.Add(tree);
        content.Children.Add(dock);
        var window = new Window { Content = content, Width = 260, Height = 410, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        window.Resources.MergedDictionaries.Add(DockTheme());
        var editors = (ResourceDictionary)Application.LoadComponent(new Uri(
            "/Stride.Core.Assets.Editor;component/View/DefaultPropertyTemplateProviders.xaml", UriKind.Relative));
        if (!editors.Contains("Color3PropertyTemplateProvider"))
            throw new Exception("The native RGB colour picker template is unavailable.");
        // The scene and asset views each import CommonResources beneath the window.
        var panel = new StackPanel();
        panel.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(
            "/Stride.Core.Assets.Editor;component/View/CommonResources.xaml", UriKind.Relative) });
        content.Children.Add(panel);
        var sceneTools = new ListBox { Width = 100, Height = 64, SelectedIndex = 0,
            ItemContainerStyle = new Style(typeof(ListBoxItem), (Style)panel.FindResource(typeof(ListBoxItem))) };
        sceneTools.Items.Add("Move");
        panel.Children.Add(sceneTools);
        var references = new ToggleButton { Width = 100, Height = 28, IsChecked = true, Content = "References" };
        var toolbar = new ToolBar();
        toolbar.Items.Add(references);
        var sync = new ToggleButton { IsChecked = true, Content = "Scene Sync" };
        panel.Children.Add(sync);
        panel.Children.Add(toolbar);
        var header = new ContentPresenter { Width = 200, Height = 40, ContentTemplate = (DataTemplate)editors["HeaderReadOnlyProperty"],
            Content = new { DisplayName = "Transform", IsVisible = true, Level = 2, VisibleChildrenCount = 1 } };
        panel.Children.Add(header);
        var buildLabel = new TextBlock { Foreground = Brushes.WhiteSmoke, Text = "Build *" };
        var projectLabel = new TextBlock { Text = "Project" };
        var projectInk = new Border { Background = Brushes.WhiteSmoke };
        projectLabel.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Border.Background)) { Source = projectInk });
        var warning = new TextBlock { Foreground = Brushes.Gold, Text = "Warning" };
        var logs = new TabControl { Items = { new TabItem { Header = buildLabel, Content = warning }, new TabItem { Header = projectLabel } } };
        panel.Children.Add(logs);
        tree.ItemContainerStyle = new Style(typeof(TreeItem), (Style)window.FindResource(typeof(TreeItem)));
        using var accent = new EditorAccent(window);
        accent.Apply(nativeBlue);
        window.Show();
        using var clicks = new PropertyGridClicks(window);
        var original = window.FindResource("SelectedBackgroundBrush");
        var blueChannel = window.FindResource("BlueBrush");
        tree.Measure(new Size(240,60));
        tree.Arrange(new Rect(0,0,240,60));
        tree.UpdateLayout();
        var item = (TreeItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        item.IsSelected = true;
        int CountPixels(System.Windows.Media.Color colour, FrameworkElement? control = null)
        {
            control ??= tree;
            control.UpdateLayout();
            int width = (int)control.Width, height = (int)control.Height;
            var bitmap = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
                context.DrawRectangle(new VisualBrush(control), null, new Rect(0, 0, width, height));
            bitmap.Render(drawing);
            var pixels = new byte[width*height*4];
            bitmap.CopyPixels(pixels,width*4,0);
            return Enumerable.Range(0,width*height).Count(i => pixels[i*4] == colour.B && pixels[i*4+1] == colour.G &&
                pixels[i*4+2] == colour.R && pixels[i*4+3] == 255);
        }
        if (CountPixels(((SolidColorBrush)original).Color) < 100) throw new Exception("Native tree selection did not render.");
        if (CountPixels(((SolidColorBrush)original).Color, dock) < 100) throw new Exception("Active document tab did not render.");
        Border HeaderBorder() => (Border)header.ContentTemplate.FindName("PART_Name", header);
        var nativeHeader = ((SolidColorBrush)HeaderBorder().Background).Color;
        void CheckPanelBrushes(System.Windows.Media.Color selected, System.Windows.Media.Color emphasis)
        {
            window.UpdateLayout();
            if (CountPixels(selected, sceneTools) < 100)
            {
                var parts = StatusBarChrome.Descendants(sceneTools).OfType<System.Windows.Shapes.Rectangle>().Where(r => r.Name == "SelectedRectangle");
                throw new Exception($"Scene tool {sceneTools.SelectedIndex} did not render {selected}: " +
                    string.Join(", ", parts.Select(r => $"{r.Fill} at opacity {r.Opacity}, {r.ActualWidth}x{r.ActualHeight}, loaded={r.IsLoaded}")));
            }
            if (CountPixels(selected, references) < 100) throw new Exception($"References toggle did not render {selected}.");
            var border = HeaderBorder();
            if (((SolidColorBrush)border.Background).Color != emphasis || Math.Abs(border.Opacity - .6) > .001)
                throw new Exception($"Transform header colour or depth shading is incorrect: {border.Background}, opacity {border.Opacity}.");
        }
        CheckPanelBrushes(((SolidColorBrush)original).Color, nativeHeader);
        accent.Apply(key.DefaultValue);
        window.Dispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (CountPixels(previewRed) < 100 || CountPixels(previewRed, dock) < 100 ||
            ((SolidColorBrush)window.FindResource("SelectedTextBrush")).Color != Colors.White)
            throw new Exception("Default accent or its selection text did not render.");
        CheckPanelBrushes(previewRed, previewRed);
        accent.Apply(chosen);
        tree.Dispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (CountPixels(chosen.ToSystemColor()) < 100) throw new Exception($"Selected native tree row did not take the accent. Key {tree.TryFindResource("SelectedBackgroundBrush")}, row template matches {item.Template == window.TryFindResource(EditorAccent.TreeTemplateKey)}.");
        if (((SolidColorBrush)window.FindResource("BlueBrush")).Color != ((SolidColorBrush)blueChannel).Color) throw new Exception("RGB channel brush was changed.");
        if (CountPixels(chosen.ToSystemColor(), dock) < 100) throw new Exception("Active docked document tab did not take the accent.");
        CheckPanelBrushes(chosen.ToSystemColor(), chosen.ToSystemColor());
        // Reopening a scene or selecting another entity builds fresh controls under an existing palette.
        var sceneMask = new ToggleButton { Width = 28, Height = 28, Background = Brushes.Transparent, IsChecked = true,
            Content = new Border { Width = 16, Height = 16, Background = Brushes.Gray } };
        panel.Children.Add(sceneMask);
        sceneTools.Items.Add("Rotate");
        sceneTools.SelectedIndex = 1;
        header.ContentTemplate = null;
        window.UpdateLayout();
        header.ContentTemplate = (DataTemplate)editors["HeaderReadOnlyProperty"];
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        CheckPanelBrushes(chosen.ToSystemColor(), chosen.ToSystemColor());
        if (CountPixels(chosen.ToSystemColor(), sceneMask) < 100)
            throw new Exception($"New scene toggle failed: resource {sceneMask.TryFindResource("SelectedBackgroundBrush")}, " +
                string.Join(", ", StatusBarChrome.Descendants(sceneMask).OfType<Border>().Select(b => $"{b.Name}={b.Background}/{b.Opacity}, {b.RenderSize}")));
        var selectedTemplate = window.FindResource(EditorAccent.TreeTemplateKey);
        accent.Apply(new Color3(1,1,0));
        if (window.FindResource(EditorAccent.TreeTemplateKey) != selectedTemplate ||
            ((SolidColorBrush)window.FindResource("SelectedTextBrush")).Color != Colors.Black || CountPixels(Colors.Yellow) < 100)
            throw new Exception("Light accent or its contrasting selection text did not update.");
        var label = StatusBarChrome.Descendants(tree).OfType<TextBlock>().Single(t => t.Text == "Main Scene");
        if (label.Foreground is not SolidColorBrush fg || fg.Color != Colors.Black)
            throw new Exception($"The selected row text has insufficient contrast on yellow ({label.Foreground}).");
        CheckPanelBrushes(Colors.Yellow, Colors.Yellow);
        TextBlock Label(FrameworkElement host, string caption) => StatusBarChrome.Descendants(host)
            .OfType<TextBlock>().First(t => t.Text == caption);
        void ExpectInk(TextBlock text, System.Windows.Media.Color expected)
        {
            window.Dispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (text.Foreground is not SolidColorBrush ink || ink.Color != expected)
                throw new Exception($"'{text.Text}' expected {expected}, got {text.Foreground}.");
        }
        void CheckInk(System.Windows.Media.Color ink)
        {
            window.UpdateLayout();
            ExpectInk(Label(tree, "Main Scene"), ink);
            ExpectInk(Label(dock, "Main Scene"), ink);
            ExpectInk(Label(references, "References"), ink);
            ExpectInk(Label(sync, "Scene Sync"), ink);
            ExpectInk(Label(sceneTools, "Rotate"), ink);
            ExpectInk(buildLabel, ink);
            ExpectInk(Label(header, "Transform"), ink);
            ExpectInk(projectLabel, Colors.WhiteSmoke);
            ExpectInk(warning, Colors.Gold);
        }
        CheckInk(Colors.Black);
        accent.Apply(new Color3(.12f,.12f,.12f));
        CheckInk(Colors.White);
        accent.Apply(new Color3(1,1,0));
        logs.SelectedIndex = 1;
        ExpectInk(buildLabel, Colors.WhiteSmoke);
        ExpectInk(projectLabel, Colors.Black);
        projectInk.Background = Brushes.Silver;
        ExpectInk(projectLabel, Colors.Black);
        references.IsChecked = false;
        sceneTools.SelectedIndex = -1;
        if (CountPixels(Colors.Yellow, sceneTools) > 0 || CountPixels(Colors.Yellow, references) > 0)
            throw new Exception("An unselected tool retained the selection background.");
        references.IsChecked = true;
        sceneTools.SelectedIndex = 0;
        accent.Apply(key.DefaultValue);
        CheckPanelBrushes(previewRed, previewRed);
        accent.Apply(nativeBlue);
        if (window.FindResource("SelectedBackgroundBrush") != original || CountPixels(((SolidColorBrush)original).Color) < 100)
            throw new Exception("Reset lost the original theme.");
        CheckPanelBrushes(((SolidColorBrush)original).Color, nativeHeader);
        ExpectInk(projectLabel, Colors.Silver);
        Console.WriteLine("PASS native accent persistence and rendering, light and dark text contrast across selections, tabs and toggles, bound foreground restoration and theme reset.");
        window.Close();
    }
}
