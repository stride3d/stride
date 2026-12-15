using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Stride.GameStudio.Preview;

// Scene and asset views import private copies of GameStudio's theme. The palette
// follows their WPF trees, including controls realized after an accent change.
internal static class EditorPanelAccent
{
    private static readonly DependencyProperty PaletteProperty = DependencyProperty.RegisterAttached(
        "Palette", typeof(ResourceDictionary), typeof(EditorPanelAccent),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    private static readonly DependencyProperty LabelSelectedProperty = DependencyProperty.RegisterAttached(
        "LabelSelected", typeof(bool), typeof(EditorPanelAccent), new PropertyMetadata(false, OnLabelSelectedChanged));
    private static readonly DependencyProperty LabelInkProperty = DependencyProperty.RegisterAttached(
        "LabelInk", typeof(Color?), typeof(EditorPanelAccent), new PropertyMetadata(null, OnLabelInkChanged));
    private static readonly ObjectAnimationUsingKeyFrames BlackInk = ConstantInk(Brushes.Black), WhiteInk = ConstantInk(Brushes.White);

    static EditorPanelAccent()
    {
        PaletteProperty.OverrideMetadata(typeof(ToggleButton), new FrameworkPropertyMetadata(OnTogglePaletteChanged));
        PaletteProperty.OverrideMetadata(typeof(Rectangle), new FrameworkPropertyMetadata(OnPartPaletteChanged));
        PaletteProperty.OverrideMetadata(typeof(DockPanel), new FrameworkPropertyMetadata(OnPartPaletteChanged));
        PaletteProperty.OverrideMetadata(typeof(TextBlock), new FrameworkPropertyMetadata(OnPartPaletteChanged));
    }

    internal static void Apply(Window window, Brush accent, Brush text) =>
        window.SetValue(PaletteProperty, new ResourceDictionary {
            ["SelectedBackgroundBrush"] = accent, ["SelectedTextBrush"] = text, ["EmphasisColorBrush"] = accent });

    internal static void Clear(Window window) => window.ClearValue(PaletteProperty);

    private static void OnTogglePaletteChanged(DependencyObject sender, DependencyPropertyChangedEventArgs change)
    {
        var button = (ToggleButton)sender;
        if (button.GetType() != typeof(ToggleButton)) return;
        // Native checked, pressed and hover triggers continue to control the background.
        var dictionaries = button.Resources.MergedDictionaries;
        if (change.OldValue is ResourceDictionary old) dictionaries.Remove(old);
        if (change.NewValue is ResourceDictionary palette) dictionaries.Add(palette);
    }

    private static void OnPartPaletteChanged(DependencyObject sender, DependencyPropertyChangedEventArgs change)
    {
        var part = (FrameworkElement)sender;
        part.Loaded -= OnPartLoaded;
        if (part.IsLoaded || change.NewValue == null) ApplyPart(part, (ResourceDictionary?)change.NewValue);
        // The XAML loader can attach the part to its parent before assigning its name.
        else part.Loaded += OnPartLoaded;
    }

    private static void OnPartLoaded(object sender, RoutedEventArgs args)
    {
        var part = (FrameworkElement)sender;
        part.Loaded -= OnPartLoaded;
        if (part.GetValue(PaletteProperty) is ResourceDictionary palette) ApplyPart(part, palette);
    }

    private static void ApplyPart(FrameworkElement part, ResourceDictionary? palette)
    {
        if (part is TextBlock label) AttachLabel(label, palette);
        else if (part is Rectangle { Name: "SelectedRectangle", TemplatedParent: ListBoxItem } selected)
            SetTemplateBrush(selected, Shape.FillProperty, palette, "SelectedBackgroundBrush");
        else if (part is DockPanel { Name: "HeaderDockPanel", Parent: Grid grid } panel)
        {
            if (grid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "PART_Name") is { } header)
                SetTemplateBrush(header, Border.BackgroundProperty, palette, "EmphasisColorBrush");
            if (StatusBarChrome.Descendants(panel).OfType<TextBlock>().FirstOrDefault(t => t.Name == "HeaderTextBlock") is { } title)
                SetTemplateBrush(title, TextBlock.ForegroundProperty, palette, "SelectedTextBrush");
        }
    }

    // The shell sets some label foregrounds directly in its XAML. Apply the same
    // contrast brush as component headers only while the label's own row or tab is active.
    private static void AttachLabel(TextBlock label, ResourceDictionary? palette)
    {
        BindingOperations.ClearBinding(label, LabelSelectedProperty);
        if (palette == null) return;
        for (var host = VisualTreeHelper.GetParent(label); host != null; host = VisualTreeHelper.GetParent(host))
        {
            string? state = host switch
            {
                ComboBoxItem => nameof(ComboBoxItem.IsHighlighted),
                ListBoxItem or TabItem or TreeViewItem or Stride.Core.Presentation.Controls.TreeViewItem => "IsSelected",
                ToggleButton toggle when toggle.GetType() == typeof(ToggleButton) => nameof(ToggleButton.IsChecked),
                _ when host.GetType().FullName == "AvalonDock.Controls.LayoutDocumentTabItem" => "LayoutItem.IsSelected",
                _ => null
            };
            if (state != null)
            {
                BindingOperations.SetBinding(label, LabelSelectedProperty, new Binding(state) { Source = host, Mode = BindingMode.OneWay });
                return;
            }
            // Text editors, independent buttons and nested item views paint their own content.
            if (host is ButtonBase or TextBoxBase or PasswordBox or ItemsControl or ToolTip or Window) return;
        }
    }

    private static void OnLabelSelectedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs change)
    {
        var label = (TextBlock)sender;
        if ((bool)change.NewValue && label.GetValue(PaletteProperty) is ResourceDictionary palette)
            label.SetBinding(LabelInkProperty, new Binding(nameof(SolidColorBrush.Color)) { Source = palette["SelectedTextBrush"] });
        else
            BindingOperations.ClearBinding(label, LabelInkProperty);
    }

    // A constant WPF animation overlays the native foreground. Bindings, theme
    // resources and template triggers continue updating underneath it while selected.
    private static ObjectAnimationUsingKeyFrames ConstantInk(Brush brush)
    {
        var animation = new ObjectAnimationUsingKeyFrames { Duration = TimeSpan.Zero };
        animation.KeyFrames.Add(new DiscreteObjectKeyFrame(brush, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.Freeze();
        return animation;
    }

    private static void OnLabelInkChanged(DependencyObject sender, DependencyPropertyChangedEventArgs change)
    {
        var ink = change.NewValue is Color colour ? (colour == Colors.Black ? BlackInk : WhiteInk) : null;
        ((TextBlock)sender).BeginAnimation(TextBlock.ForegroundProperty, ink);
    }

    // These named parts take StaticResource brushes from their native templates.
    // Clearing our local value reveals the original template brush and its triggers.
    private static void SetTemplateBrush(FrameworkElement part, DependencyProperty property, ResourceDictionary? palette, string role)
    {
        if (palette == null) part.ClearValue(property);
        else part.SetValue(property, palette[role]);
    }
}
