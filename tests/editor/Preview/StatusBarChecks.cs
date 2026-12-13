using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Stride.Core.Presentation.Themes;
using Stride.Core.Presentation.ValueConverters;
using Stride.GameStudio.Preview;

internal static class StatusBarChecks
{
    private sealed class State : INotifyPropertyChanged
    {
        public string Status {get;set;}="Ready";
        public Visibility SessionVisibility {get;set;}=Visibility.Visible;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh()=>PropertyChanged?.Invoke(this,new(null));
    }
    public static void Run()
    {
        var key=PreviewAppearance.StatusBarMode;
        if(!key.Container.GetAllSettingsKeys().Contains(key)||string.IsNullOrWhiteSpace(key.Description))throw new Exception("Status-bar setting/help missing.");
        if (key.DisplayName.ToString() != $"{ThemesSettings.Themes}/Status bar" || key.Name.ToString() != "Preview/Appearance/StatusBar")
            throw new Exception("Status bar preference moved out of Themes or changed its saved key.");
        var savedCompact = Enum.Parse<EditorStatusBarMode>("Compact");
        var savedOriginal = Enum.Parse<EditorStatusBarMode>("Original");
        static object Label(EditorStatusBarMode mode) => new EnumToDisplayName().Convert(mode, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
        if (!Equals(Label(savedCompact), "Theme") || !Equals(Label(savedOriginal), "Accent") || key.DefaultValue != savedCompact)
            throw new Exception("Saved status modes must display as Theme and Accent, with Theme as the default.");
        var previous=key.GetValue();
        foreach(var mode in Enum.GetValues<EditorStatusBarMode>()){key.SetValue(mode);if(key.GetValue()!=mode)throw new Exception("Native appearance setting did not update.");}
        key.SetValue(previous);
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        var state=new State();
        var window=new Window {Width=1000,Height=600,ShowActivated=false,ShowInTaskbar=false,Left=-20000,Top=-20000,DataContext=state,WindowStyle=WindowStyle.None};
        var neutral=new SolidColorBrush(Color.FromRgb(45,45,48));
        window.Resources["ToolBarBackgroundBrush"]=neutral;
        window.Resources["ShellTextBrush"]=Brushes.Gainsboro;
        var normal=new Style(typeof(TextBlock));normal.Setters.Add(new Setter(TextBlock.ForegroundProperty,new DynamicResourceExtension("ShellTextBrush")));
        window.Resources[typeof(TextBlock)]=normal;
        var grid=new Grid {Background=new SolidColorBrush(Color.FromRgb(24,26,31))};
        grid.RowDefinitions.Add(new(){Height=GridLength.Auto});grid.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var toolbar=new TextBlock{Text="Sample project  /  editor layout check",Margin=new Thickness(12),Foreground=Brushes.Gainsboro};grid.Children.Add(toolbar);
        var docking=new Border{Name="Docking",BorderBrush=Brushes.DimGray,BorderThickness=new Thickness(1),Margin=new Thickness(6),Child=new TextBlock{Text="Bottom viewport controls remain visible",VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(10),Foreground=Brushes.Gainsboro}};
        Grid.SetRow(docking,1);grid.Children.Add(docking);
        var bar=new StatusBar{Background=new SolidColorBrush(Color.FromRgb(0,122,204))};Grid.SetRow(bar,2);grid.Children.Add(bar);
        var originalStyle=new Style(typeof(TextBlock),normal);originalStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty,Brushes.White));bar.Resources[typeof(TextBlock)]=originalStyle;
        bar.SetBinding(UIElement.VisibilityProperty,new Binding(nameof(State.SessionVisibility)));
        var status=new TextBlock();status.SetBinding(TextBlock.TextProperty,new Binding(nameof(State.Status)));
        bar.Items.Add(new StatusBarItem{Content=status});bar.Items.Add(new Separator());
        bar.Items.Add(new StatusBarItem{Content=new TextBlock{Text="4 items (1 selected)"}});
        bar.Items.Add(new StatusBarItem{Content=new TextBlock{Text="Preparing runtime..."}});
        bar.Items.Add(new StatusBarItem{Content=new ProgressBar{Value=60,Width=100,Height=12}});
        window.Content=grid;window.Show();window.Hide();
        Layout(grid,1000,600);
        var visibilityBinding=BindingOperations.GetBindingBase(bar,UIElement.VisibilityProperty);
        var originalBackground=bar.Background;
        using(var chrome=StatusBarChrome.Find(window)??throw new Exception("Native-shaped status layout not found."))
        {
            chrome.Apply(EditorStatusBarMode.Compact);
            foreach(double scale in new[]{1d,1.25,1.5,2})
            foreach(var size in new[]{new Size(1000,600),new Size(640,360)})
            {
                Layout(grid,size.Width,size.Height);
                var top=bar.TransformToAncestor(grid).Transform(new Point()).Y;
                var bottom=docking.TransformToAncestor(grid).Transform(new Point(0,docking.ActualHeight)).Y;
                if(bottom>top+.01||grid.RowDefinitions[2].ActualHeight<22||bar.Background!=neutral||!bar.ClipToBounds)
                    throw new Exception("Compact status bar overlapped or lost its reserved/themed row.");
                Render(grid,$"compact-{size.Width}-{scale}",scale);
            }
            if(BindingOperations.GetBindingBase(bar,UIElement.VisibilityProperty)!=visibilityBinding||status.Text!="Ready")throw new Exception("Compact mode changed native bindings.");
            state.Status="Build completed";state.Refresh();window.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.DataBind);
            if(status.Text!="Build completed")throw new Exception("Status updates stopped.");
            chrome.Apply(EditorStatusBarMode.Hidden);Layout(grid,1000,600);
            if(bar.Visibility!=Visibility.Collapsed||grid.RowDefinitions[2].ActualHeight!=0)throw new Exception("Hidden status row still consumes space.");
            Render(grid,"hidden",1);
            var accent = new SolidColorBrush(Color.FromRgb(0xD3, 0x25, 0x3B));
            window.Resources["StatusBarBackgroundBrush"] = accent;
            chrome.Apply(savedOriginal, customAccent: true);
            Layout(grid,1000,600);
            if (bar.Background != accent) throw new Exception("Accent mode did not use the editor accent colour.");
            chrome.Apply(EditorStatusBarMode.Original);Layout(grid,1000,600);
            if(bar.Background!=originalBackground||BindingOperations.GetBindingBase(bar,UIElement.VisibilityProperty)!=visibilityBinding||bar.Resources[typeof(TextBlock)]!=originalStyle)
                throw new Exception("Original native values/styles/bindings were not restored.");
            chrome.Apply(EditorStatusBarMode.Compact);
            window.Resources["ToolBarBackgroundBrush"]=Brushes.LightGray;window.Resources["ShellTextBrush"]=Brushes.Black;
            Layout(grid,1000,600);
            if(bar.Background!=Brushes.LightGray)throw new Exception("Compact mode did not follow theme resources.");
            Render(grid,"compact-light",1);
            chrome.Apply(EditorStatusBarMode.Hidden);
        }
        if(bar.Visibility!=Visibility.Visible||bar.Background!=originalBackground)throw new Exception("Disposal did not restore original chrome.");
        window.Close();
        Console.WriteLine("PASS native appearance setting, reserved/hidden rows, live status binding, reversible styles, theme changes and 100-200% rendered DPI at two sizes.");
    }
    private static void Layout(Grid grid,double width,double height){grid.Measure(new(width,height));grid.Arrange(new Rect(0,0,width,height));grid.UpdateLayout();}
    private static void Render(Grid grid,string name,double scale)
    {
        var image=new RenderTargetBitmap((int)(grid.ActualWidth*scale),(int)(grid.ActualHeight*scale),96*scale,96*scale,PixelFormats.Pbgra32);image.Render(grid);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
        Directory.CreateDirectory("artifacts/editor-status");using var output=File.Create(Path.Combine("artifacts/editor-status",name+".png"));encoder.Save(output);
    }
}
