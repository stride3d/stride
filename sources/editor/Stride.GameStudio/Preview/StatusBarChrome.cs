using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Stride.Core;

namespace Stride.GameStudio.Preview;

public enum EditorStatusBarMode
{
    [Display("Theme")]
    Compact,
    Hidden,
    [Display("Accent")]
    Original,
}

/// <summary>Scoped, reversible presentation of the main editor status bar. Native items and jobs remain owned by Stride.</summary>
internal sealed class StatusBarChrome : IDisposable
{
    private readonly StatusBar bar;
    private readonly RowDefinition row;
    private readonly List<SavedValue> values = new();
    private readonly object? textStyle;
    private readonly bool hadTextStyle;
    private EditorStatusBarMode? applied;
    private bool tintedOriginal;
    public Window Owner { get; }
    private sealed record SavedValue(DependencyObject Target,DependencyProperty Property,object Local,BindingBase? Binding)
    {
        public void Restore()
        {
            if(Binding!=null)BindingOperations.SetBinding(Target,Property,Binding);
            else if(Local==DependencyProperty.UnsetValue)Target.ClearValue(Property);
            else Target.SetValue(Property,Local);
        }
    }
    private StatusBarChrome(Window owner,StatusBar bar,RowDefinition row)
    {
        Owner=owner;this.bar=bar;this.row=row;
        foreach(var property in new[]{Control.BackgroundProperty,Control.BorderBrushProperty,Control.BorderThicknessProperty,
            Control.PaddingProperty,Control.FontSizeProperty,FrameworkElement.MinHeightProperty,FrameworkElement.MarginProperty,
            UIElement.ClipToBoundsProperty,UIElement.VisibilityProperty,Grid.RowSpanProperty})Save(bar,property);
        Save(row,RowDefinition.HeightProperty);
        hadTextStyle=bar.Resources.Keys.Cast<object>().Contains(typeof(TextBlock));
        if(hadTextStyle)textStyle=bar.Resources[typeof(TextBlock)];
    }
    private void Save(DependencyObject target,DependencyProperty property)
        =>values.Add(new(target,property,target.ReadLocalValue(property),BindingOperations.GetBindingBase(target,property)));

    internal static StatusBarChrome? Find(Window owner)
    {
        // Match the native shell layout, not status bars embedded in asset editors.
        foreach(var candidate in Descendants(owner).OfType<StatusBar>())
            if(candidate.Parent is Grid parent && parent.RowDefinitions.Count==3 && Grid.GetRow(candidate)==2
                && parent.Children.OfType<FrameworkElement>().Any(child=>child.Name=="Docking"&&Grid.GetRow(child)==1))
                return new(owner,candidate,parent.RowDefinitions[2]);
        return null;
    }
    internal static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);yield return child;
            foreach(var nested in Descendants(child))yield return nested;
        }
    }
    internal void Apply(EditorStatusBarMode mode, bool customAccent = false)
    {
        bool tint = customAccent && mode == EditorStatusBarMode.Original;
        if(applied==mode && tintedOriginal==tint)return;
        Restore();applied=mode;
        tintedOriginal=tint;
        if (tint)
        {
            bar.SetResourceReference(Control.BackgroundProperty, "StatusBarBackgroundBrush");
            var text = new Style(typeof(TextBlock), textStyle as Style);
            text.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("SelectedTextBrush")));
            bar.Resources[typeof(TextBlock)] = text;
        }
        if(mode==EditorStatusBarMode.Original)return;
        // An Auto row reserves space (or becomes zero when collapsed). Never put
        // the bar on top of the docking area or change a saved docking layout.
        row.Height=GridLength.Auto;Grid.SetRowSpan(bar,1);
        bar.Margin=new Thickness(0);bar.ClipToBounds=true;
        if(mode==EditorStatusBarMode.Hidden){bar.Visibility=Visibility.Collapsed;return;}
        bar.SetResourceReference(Control.BackgroundProperty,"ToolBarBackgroundBrush");
        bar.SetResourceReference(Control.BorderBrushProperty,"ToolBarBackgroundBrush");
        bar.BorderThickness=new Thickness(0,1,0,0);bar.Padding=new Thickness(0);
        bar.FontSize=12;bar.MinHeight=22;
        // Replace only the status bar's selected-text implicit style with the
        // normal shell text style, so both light/dark themes stay readable.
        if(Owner.TryFindResource(typeof(TextBlock)) is Style normal)
            bar.Resources[typeof(TextBlock)]=new Style(typeof(TextBlock),normal);
    }
    private void Restore()
    {
        foreach(var value in values)value.Restore();
        if(hadTextStyle)bar.Resources[typeof(TextBlock)]=textStyle;
        else bar.Resources.Remove(typeof(TextBlock));
    }
    public void Dispose(){Restore();applied=null;}
}
