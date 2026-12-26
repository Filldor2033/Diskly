using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Runtime.InteropServices;

namespace Diskly;

public sealed class SpaceBar : FrameworkElement
{
    static DependencyProperty VisualProperty<T>(string name) =>
        DependencyProperty.Register(name, typeof(T), typeof(SpaceBar),
            new FrameworkPropertyMetadata(default(T), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UsageProperty = VisualProperty<double>(nameof(Usage));
    public static readonly DependencyProperty FillProperty = VisualProperty<Brush>("Fill");
    public static readonly DependencyProperty TrackProperty = VisualProperty<Brush>("Track");
    public double Usage { get => (double)GetValue(UsageProperty); set => SetValue(UsageProperty,value); }
    public SpaceBar()
    {
        SetResourceReference(TrackProperty, "Track");
        SetResourceReference(FillProperty, "Blue");
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == UsageProperty)
            SetResourceReference(FillProperty, Usage >= 90 ? "Warm" : "Blue");
    }
    protected override void OnRender(DrawingContext dc)
    {
        // Make the last segment a partial fill, even for very small volumes.
        int count = Math.Max(1, (int)Math.Round(ActualWidth / 8));
        double step = (ActualWidth + 2) / count, width = Math.Max(0,step - 2);
        for (int i = 0; i < count; i++)
        {
            var rect = new Rect(i * step, 0, width, ActualHeight);
            dc.DrawRoundedRectangle((Brush)GetValue(TrackProperty),null,rect,1.8,1.8);
            double fill = Math.Clamp(Usage * count / 100 - i,0,1);
            if (fill <= 0) continue;
            rect.Width *= fill;
            dc.DrawRoundedRectangle((Brush)GetValue(FillProperty),null,rect,1.8,1.8);
        }
    }
}

public sealed class EntryIcon : Viewbox
{
    static DependencyProperty Register<T>(string name) =>
        DependencyProperty.Register(name,typeof(T),typeof(EntryIcon),new PropertyMetadata(default(T), (d,_) => ((EntryIcon)d).DrawIcon()));
    public static readonly DependencyProperty IsFolderProperty = Register<bool>(nameof(IsFolder));
    public static readonly DependencyProperty FileNameProperty = Register<string>(nameof(FileName));
    public bool IsFolder { get => (bool)GetValue(IsFolderProperty); set => SetValue(IsFolderProperty,value); }
    public string? FileName { get => (string?)GetValue(FileNameProperty); set => SetValue(FileNameProperty,value); }

    void DrawIcon()
    {
        var (key, color) = IsFolder ? ("Folder","Warm") : System.IO.Path.GetExtension(FileName)?.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp" or ".gif" => ("Picture","Decrease"),
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => ("Archive","Warm"),
            ".cs" or ".py" or ".exe" or ".dll" or ".msi" or ".js" or ".json" => ("Code","Sky"),
            ".mp4" or ".avi" or ".mov" or ".mkv" or ".webm" => ("Video","Increase"),
            _ => ("File","Blue")
        };
        var shape = new System.Windows.Shapes.Path();
        shape.SetResourceReference(StyleProperty,"Icon");
        shape.SetResourceReference(System.Windows.Shapes.Path.DataProperty,"i" + key);
        shape.SetResourceReference(Shape.StrokeProperty,color);
        Child = shape;
    }
}

public partial class MainWindow
{
    bool light;
    int startIndex;
    int visibleCards => Math.Min(prefs.Cards,volumes.Count);
    double CardWidth => Viewport.ActualWidth / Math.Max(1, visibleCards);
    int SelectedDisk => volumes.FindIndex(v => string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase));
    int Wrap(int i) => (i % volumes.Count + volumes.Count) % volumes.Count;

    void SetTheme(bool useLight)
    {
        light = useLight;
        var source = new Uri("pack://application:,,,/Diskly;component/" + (light ? "Light" : "Dark") + ".xaml");
        Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary {Source = source};
        Tint();
        ThemeIcon.Data = (Geometry)FindResource(light ? "iMoon" : "iSun");
        Theme.ToolTip = light ? "Светлая тема · включить тёмную" : "Тёмная тема · включить светлую";
        AutomationProperties.SetName(Theme, light ? "Включить тёмную тему" : "Включить светлую тему");
    }
    void ThemeClick(object sender, RoutedEventArgs e)
    {
        SetTheme(!light);
        try { store.SaveTheme(light); }
        catch (Exception ex) when (Storage.AccessError(ex))
        {
            MessageBox.Show(this, "Не удалось запомнить тему.\n" + ex.Message, "Diskly");
        }
    }
    void MinClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void MaxClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }
    void ExitClick(object sender, RoutedEventArgs e) => Close();

    [StructLayout(LayoutKind.Sequential)]
    struct RectPixels { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public RectPixels Bounds, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct MinMaxInfo
    {
        public int ReservedX, ReservedY, MaxWidth, MaxHeight, MaxLeft, MaxTop;
        public int MinTrackWidth, MinTrackHeight, MaxTrackWidth, MaxTrackHeight;
    }

    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // The transparent WPF frame otherwise maximizes past the taskbar on Windows 10.
    IntPtr WindowMessage(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x24, WmNcLButtonDblClk = 0xA3, HtCaption = 2;
        if (msg == WmNcLButtonDblClk && wp.ToInt64() == HtCaption)
        {
            handled = true;
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        if (msg != WmGetMinMaxInfo) return IntPtr.Zero;
        var m = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2),ref m)) return IntPtr.Zero;
        var limits = Marshal.PtrToStructure<MinMaxInfo>(lp);
        limits.MaxLeft = m.Work.Left - m.Bounds.Left;
        limits.MaxTop = m.Work.Top - m.Bounds.Top;
        limits.MaxWidth = m.Work.Right - m.Work.Left;
        limits.MaxHeight = m.Work.Bottom - m.Work.Top;
        var scale = VisualTreeHelper.GetDpi(this);
        limits.MinTrackWidth = Math.Min(limits.MaxWidth,(int)Math.Ceiling(MinWidth * scale.DpiScaleX));
        limits.MinTrackHeight = Math.Min(limits.MaxHeight,(int)Math.Ceiling(MinHeight * scale.DpiScaleY));
        Marshal.StructureToPtr(limits,lp,false);
        handled = true;
        return IntPtr.Zero;
    }

    void WindowChanged(object sender, EventArgs e)
    {
        if (Frame is null) return;
        if(WindowState==WindowState.Minimized)
        {
            if(ready && prefs.ToTray && !closing)HideToTray(this,new RoutedEventArgs());
            return;
        }
        bool max = WindowState == WindowState.Maximized;
        Frame.CornerRadius = new CornerRadius(max ? 0 : 18);
        Frame.BorderThickness = new Thickness(max ? 0 : 1);
        TopBar.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(17,17,0,0);
        MaxIcon.Data = (Geometry)FindResource(max ? "iRestore" : "iMax");
        Maximize.ToolTip = max ? "Восстановить" : "Развернуть";
        AutomationProperties.SetName(Maximize,(string)Maximize.ToolTip);
    }

    void PopulateDrives(int direction = 0)
    {
        Slide.BeginAnimation(TranslateTransform.XProperty,null);
        Slide.X = 0;
        Drives.Children.Clear();
        Pager.Visibility = Show(volumes.Count > 1 && Home.IsChecked == true);
        Viewport.Visibility = Show(volumes.Count > 0);
        if (volumes.Count == 0) return;
        int extra = direction != 0 && SystemParameters.ClientAreaAnimation ? 1 : 0;
        int preceding = direction > 0 ? extra : 0;
        Drives.Columns = visibleCards + extra;
        for (int i = 0; i < Drives.Columns; i++)
        {
            var v = volumes[Wrap(startIndex + i - preceding)];
            bool outside = i < preceding || i >= visibleCards + preceding;
            var card = new RadioButton
            {
                DataContext = v, Style = (Style)FindResource("Drive"), Cursor = Cursors.Hand,
                GroupName = outside ? "Outgoing" : "Volume", ToolTip = v.Root,
                IsHitTestVisible = !outside, Focusable = !outside, IsTabStop = !outside,
                IsChecked = !outside && StringComparer.OrdinalIgnoreCase.Equals(root, v.Root)
            };
            AutomationProperties.SetName(card, v.Name + ", свободно " + v.Available);
            card.Click += PickDisk;
            Drives.Children.Add(card);
        }
        Drives.Width = CardWidth * Drives.Columns;
        if (extra == 0) return;
        double target = -preceding * CardWidth;
        Slide.X = target;
        var movement = new DoubleAnimation(target + direction * CardWidth,target,TimeSpan.FromMilliseconds(245))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        };
        movement.Completed += (_,_) =>
        {
            if (!Slide.HasAnimatedProperties || Drives.Columns == visibleCards) return;
            bool keepFocus = Drives.IsKeyboardFocusWithin;
            PopulateDrives();
            if (keepFocus) FocusSelected();
        };
        Slide.BeginAnimation(TranslateTransform.XProperty,movement);
    }

    void ViewportChanged(object sender, SizeChangedEventArgs e)
    {
        if (volumes.Count > 0 && e.WidthChanged) PopulateDrives();
    }

    void Step(int direction)
    {
        if (!ready || !Overview.IsEnabled || volumes.Count < 2) return;
        bool keepFocus = Drives.IsKeyboardFocusWithin;
        int index = SelectedDisk;
        int next = Wrap((index < 0 ? startIndex : index) + direction);
        startIndex = Wrap(startIndex + direction);
        if (Wrap(next - startIndex) >= visibleCards) startIndex = next;
        root = volumes[next].Root;
        selected = history.FirstOrDefault(s => s.SameScope(root));
        PopulateDrives(direction);
        SyncScope();
        if (keepFocus) FocusSelected();
        Render();
    }
    void FocusSelected()
    {
        foreach (RadioButton card in Drives.Children)
            if (card.IsChecked == true) { card.Focus(); break; }
    }
    void PreviousDisk(object sender, RoutedEventArgs e) => Step(-1);
    void NextDisk(object sender, RoutedEventArgs e) => Step(1);
    void DriveWheel(object sender, MouseWheelEventArgs e)
    {
        Step(e.Delta < 0 ? 1 : -1);
        e.Handled = true;
    }
    void DriveKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right)
        {
            Step(e.Key == Key.Left ? -1 : 1);
            e.Handled = true;
        }
    }
}
