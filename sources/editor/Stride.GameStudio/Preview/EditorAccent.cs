using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Mathematics;
using Stride.Core.Presentation.Extensions;
using Stride.Core.Presentation.Themes;
using Stride.Core.Settings;
using MediaColor = System.Windows.Media.Color;
using TreeItem = Stride.Core.Presentation.Controls.TreeViewItem;

namespace Stride.GameStudio.Preview;

internal sealed class EditorAccent(Window owner) : IDisposable
{
    internal Window Owner => owner;
    internal static readonly object TreeTemplateKey = new();
    private static readonly MediaColor NativeThemeAccent = MediaColor.FromRgb(0, 122, 204);

    /// <userdoc>Pick an RGB colour for selections, active tabs and focus highlights. Highlighted labels use black or white for contrast. The default is #D3253B. Select #007ACC to use the current theme's original accents.</userdoc>
    internal static readonly SettingsKey<Color3> Colour = new("Preview/Appearance/AccentColour", EditorSettings.SettingsContainer, new Color3(0xD3 / 255f, 0x25 / 255f, 0x3B / 255f))
    {
        DisplayName = $"{ThemesSettings.Themes}/Accent colour",
        Description = "Choose the RGB colour used for editor selections, active tabs and focus highlights. Highlighted labels use black or white for contrast. The default accent is #D3253B. Selecting #007ACC uses the current GameStudio theme's original colours."
    };

    // Named accent roles from the GameStudio theme. Axis colours, status messages and asset colours have separate brushes.
    private static readonly string[] AccentBrushes = ["SelectedBackgroundBrush", "ComboBoxItemHoverBackground",
        "DropInsertLineBrush", "MainWindowActiveDefaultBorderBrush", "MainWindowButtonDownBrush",
        "MainWindowButtonDownBorderBrush", "MenuBlueGlyphs", "EmphasisColorBrush", "StatusBarBackgroundBrush"];
    private readonly List<(ResourceDictionary Parent, ResourceDictionary Original, ResourceDictionary Custom)> replacements = [];
    private readonly SolidColorBrush accentSource = new(), textSource = new();
    private (MediaColor Colour, ThemeType Theme)? applied;
    internal bool IsCustom => replacements.Count != 0;

    internal void Apply(Color3 colour)
    {
        var rgb = colour.ToSystemColor();
        var selection = (Colour: rgb, Theme: ThemeController.CurrentTheme);
        if (applied == selection) return;
        bool customColour = rgb != NativeThemeAccent;
        if (customColour)
        {
            accentSource.Color = rgb;
            double luminance = .2126 * rgb.ScR + .7152 * rgb.ScG + .0722 * rgb.ScB;
            textSource.Color = luminance > .179 ? Colors.Black : Colors.White;
            if (IsCustom && applied?.Theme == selection.Theme)
            {
                applied = selection;
                return;
            }
        }
        Dispose();
        applied = selection;
        if (customColour)
        {
            var accent = LiveBrush(accentSource);
            var text = LiveBrush(textSource);
            ApplyTo(Application.Current.Resources, accent, text);
            ApplyTo(owner.Resources, accent, text);
            EditorPanelAccent.Apply(owner, accent, text);
        }
        // Hierarchy and Solution Explorer keep explicit row styles based on the
        // startup theme. Switch only their native template so their bindings survive.
        for (var style = owner.TryFindResource(typeof(TreeItem)) as Style; style != null; style = style.BasedOn)
            if (style.Setters.OfType<Setter>().FirstOrDefault(s => s.Property == Control.TemplateProperty)?.Value is ControlTemplate template)
            {
                Application.Current.Resources[TreeTemplateKey] = template;
                break;
            }

    }

    // A binding keeps static template brushes (and WPF's per-control clones) live.
    // Choosing a second colour then updates the open controls in place.
    private static SolidColorBrush LiveBrush(SolidColorBrush source)
    {
        var brush = new SolidColorBrush();
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new Binding(nameof(source.Color)) { Source = source });
        return brush;
    }

    private void ApplyTo(ResourceDictionary parent, Brush accent, Brush text)
    {
        var dictionaries = parent.MergedDictionaries;
        for (int i = 0; i < dictionaries.Count; i++)
        {
            var original = dictionaries[i];
            // StaticResource references in Stride templates retain their first brush.
            // Load a fresh native dictionary and tint its palette before WPF realizes the styles.
            ResourceDictionary custom;
            if (original is ThemeSelector) custom = new ThemeSelector();
            else if (original.Source?.OriginalString is { } uri &&
                (uri.EndsWith("/Stride.GameStudio;component/Theme.AvalonDock.xaml", StringComparison.OrdinalIgnoreCase) ||
                 uri.EndsWith("/Stride.Core.Assets.Editor;component/View/CommonResources.xaml", StringComparison.OrdinalIgnoreCase)))
                custom = new ResourceDictionary { Source = original.Source };
            else continue;
            Tint(custom);
            replacements.Add((parent, original, custom));
            dictionaries[i] = custom;
        }

        void Tint(ResourceDictionary dictionary)
        {
            if (dictionary is ThemeResourceDictionary && dictionary.Contains("SelectedBackgroundBrush"))
            {
                foreach (var key in AccentBrushes)
                    if (dictionary.Contains(key)) dictionary[key] = accent;
                dictionary["SelectedTextBrush"] = text;
            }
            foreach (var child in dictionary.MergedDictionaries) Tint(child);
        }
    }

    public void Dispose()
    {
        EditorPanelAccent.Clear(owner);
        foreach (var (parent, original, custom) in replacements)
        {
            int index = parent.MergedDictionaries.IndexOf(custom);
            if (index >= 0) parent.MergedDictionaries[index] = original;
        }
        replacements.Clear();
        Application.Current.Resources.Remove(TreeTemplateKey);
        applied = null;
    }
}
