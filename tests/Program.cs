using Diskly;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

class Checks
{
    static string work = "", root = "";
    static Storage db = null!;
    static MainWindow window = null!;
    const int MB = 1024 * 1024;
    sealed class Capture(Action<ScanProgress> receive) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => receive(value);
    }

    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    static void Sample(string name, int size)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        file.SetLength(size);
    }
    static void Core()
    {
        db = new Storage(Path.Combine(work, "db"));
        Check(db.History().Count == 0, "Empty database");
        Sample(@"Видео\Эпизод.mkv", 3 * MB);
        Sample(@"Загрузки\Инсталлятор.msi", 7 * MB);
        Sample(@"Projects\build.zip", 4 * MB);
        Sample("settings.ini", 80);
        Sample("пустой файл", 0);
        Sample(@"Данные\Архив\store.bin", MB);
        var capture = new Capture(_ => { });
        db.Scan(root, capture, default);
        var first = db.History().Single();
        Check(first.Files == 6 && first.Bytes == 15 * MB + 80 && first.Folders == 5, "Initial snapshot, nested directories");
        Check(first.Links == 1 && first.Missed == 0, "Junction skipped");
        bool blocked = false;
        try { db.Scan(Path.Combine(root,"junction"),capture,default); } catch (IOException) { blocked = true; }
        Check(blocked, "Reparse root rejected");
        Sample(@"Видео\Эпизод.mkv", 12 * MB);
        Sample(@"Загрузки\Инсталлятор.msi", 2 * MB);
        File.Delete(Path.Combine(root, @"Projects\build.zip"));
        File.Delete(Path.Combine(root, "пустой файл"));
        Sample(@"Игры\demo.pak", 20 * MB);
        Sample(@"Игры\empty", 0);
        using var cancel = new CancellationTokenSource();
        bool aborted = false;
        try { db.Scan(root, new Capture(_ => cancel.Cancel()), cancel.Token); }
        catch (OperationCanceledException) { aborted = true; }
        Check(aborted && db.History().Count == 1, "Cancellation from progress rolls back all rows");
        db.Scan(root, capture, default);
        var second = new Storage(Path.Combine(work, "db")).History()[0];
        Check(second.Bytes - first.Bytes == 20 * MB && second.Free > 0, "Persisted delta and volume free space");
        var diff = db.Read(second, first, false, default);
        Check(diff.Count(Change.All) == 6 && diff.Count(Change.Added) == 2 && diff.Count(Change.Removed) == 2 &&
          diff.Rows(Change.Grew).Single().Difference == 9 * MB && diff.Rows(Change.Shrank).Single().Difference == -5 * MB, "All four statuses and empty files");
        Check(diff.Rows(Change.All)[0].Name == "demo.pak", "Largest absolute change first");
        var dirs = db.Read(second, first, true, default);
        Check(dirs.Rows(Change.Shrank).Any(d => d.Name == "Projects" && d.After == 0), "Folder now empty");
        Check(db.Read(first, null, true, default).Rows(Change.All).Any(d => d.Name == "Данные" && d.After == MB), "Recursive folder size");
        var other = Path.Combine(work,"other");
        Directory.CreateDirectory(other);
        for (int i=0;i<220;i++) File.WriteAllBytes(Path.Combine(other, i.ToString()), new byte[i]);
        db.Scan(other, capture, default);
        var third = db.History()[0];
        Check(db.Read(third,null,false,default).Rows(Change.All) is { Count: Results.Limit } top && top[0].After == 219, "Bounded ranking");
        bool refused = false;
        try { db.Read(third,second,false,default); } catch (ArgumentException) { refused = true; }
        Check(refused, "Reject different roots");
        db.Scan(root, capture, default);
        Check(db.Read(db.History()[0],second,false,default).Count(Change.All) == 0,"Unchanged scan");
    }

    static T Find<T>(string name) where T: FrameworkElement => (T)window.FindName(name);
    static void Press(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    static void Wait(Func<bool> done)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            window.Dispatcher.Invoke(() => { },DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
            if (timer.Elapsed.TotalSeconds > 12) throw new Exception("Timeout " + Find<TextBlock>("EmptyText").Text);
        } while (!done());
    }

    static void Screenshot(string name)
    {
        window.UpdateLayout();
        var v = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)v.ActualWidth, (int)v.ActualHeight,96,96,PixelFormats.Pbgra32);
        bitmap.Render(v);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var f = File.Create(Path.Combine(work, name + ".png"));
        png.Save(f);
    }

    static void ExportIcon()
    {
        var image = (DrawingImage)Application.Current.FindResource("Logo");
        int[] sizes = [16, 24, 32, 48, 64, 128, 256];
        using var output = new BinaryWriter(File.Create(Path.Combine(work, "Diskly.ico")));
        output.Write((short)0);
        output.Write((short)1);
        output.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        using var images = new MemoryStream();
        foreach (var size in sizes)
        {
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen()) context.DrawImage(image, new Rect(0,0,size,size));
            var bitmap = new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var buffer = new MemoryStream();
            png.Save(buffer);
            output.Write((byte)size);
            output.Write((byte)size);
            output.Write((short)0);
            output.Write((short)1);
            output.Write((short)32);
            output.Write((int)buffer.Length);
            output.Write(offset + (int)images.Length);
            buffer.WriteTo(images);
        }
        output.Write(images.ToArray());
    }

    static void UI()
    {
        var app = new App();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        app.InitializeComponent();
        ExportIcon();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        const long GB = 1024L * MB;
        List<Volume> all = [new(@"C:\","Система",512*GB,80*GB),new(@"D:\","Игры",1024*GB,62*GB),new(@"T:\","Проекты",256*GB,144*GB),
            new(@"X:\","Фото",500*GB,422*GB), new(@"Y:\","Резерв",2*1024*GB,601*GB)];
        int volumeCount = 3;
        List<Volume> Demo() => all.Take(volumeCount).ToList();
        window = new MainWindow(db, Demo) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-4200, Top=0, ShowInTaskbar=false };
        window.Show();
        Check(window.Title=="Diskly","Window title only contains the product name");
        Wait(() => Find<Grid>("Empty").Visibility == Visibility.Collapsed && Find<DockPanel>("ResultsView").IsVisible);
        Screenshot("overview");
        Check(Find<ListBox>("Rows").Items.Count == 6,"WPF overview results");
        Find<RadioButton>("FolderView").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ListBox>("Rows").Items.Count == 6,"Folder toggle");
        Find<RadioButton>("FileView").IsChecked = true;
        Find<RadioButton>("Log").IsChecked = true;
        Wait(() => Find<DockPanel>("HistoryView").IsVisible);
        Screenshot("history");
        Find<RadioButton>("Compare").IsChecked = true;
        var chooser = Find<ComboBox>("Earlier");
        chooser.IsDropDownOpen = true;
        Wait(() => chooser.ItemContainerGenerator.ContainerFromIndex(1) != null);
        chooser.IsDropDownOpen = false;
        Find<ComboBox>("Earlier").SelectedIndex = 1;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Screenshot("compare");
        Press("Theme");
        Wait(() => db.LightTheme());
        Screenshot("compare-light");
        Press("Theme");
        Check(Find<ListBox>("Rows").Items.Count == 6,"Compare non-adjacent scans");
        Find<ComboBox>("Filter").SelectedIndex = 3;
        Check(Find<ListBox>("Rows").Items.Count == 2,"Filter additions");
        Find<ComboBox>("Scopes").SelectedIndex = 1;
        Wait(() => Find<Grid>("Empty").IsVisible);
        Check(Find<ComboBox>("Later").Items.Count == 1,"First scan guidance");
        Find<RadioButton>("Home").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Find<Button>("ScanButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<RadioButton>("Compare").IsChecked == true && Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ListBox>("Rows").Items.Count == 0,"Automatic comparison on rescan");
        Find<RadioButton>("Home").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        int count = db.History().Count;
        Find<Button>("ScanButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Find<Button>("Cancel").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<DockPanel>("ResultsView").IsVisible && Find<Button>("ScanButton").IsEnabled);
        Check(db.History().Count == count, "Cancel from WPF does not commit");
        var card = (RadioButton)Find<System.Windows.Controls.Primitives.UniformGrid>("Drives").Children[0];
        Find<RadioButton>("Home").IsChecked = true;
        card.IsChecked = true;
        card.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<Grid>("Empty").IsVisible);
        Screenshot("empty");
        Press("Theme");
        Wait(() => db.LightTheme());
        Screenshot("light");
        Check(new Storage(Path.Combine(work,"db")).LightTheme(), "Light preference saved");
        Press("NextDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"D:\","Next disk");
        Press("PrevDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"C:\","Previous disk");
        volumeCount = 5;
        Press("Refresh");
        Wait(() => Find<Button>("Refresh").IsEnabled);
        Press("PrevDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"Y:\","Five drives, wrap around");
        for (int i = 0; i < 4; i++) Press("NextDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"X:\","Rapid cycling to fourth disk");
        Screenshot("carousel");
        var viewport = Find<Grid>("Viewport");
        viewport.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice,0,-120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"Y:\","Wheel advances carousel");
        viewport.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),0,Key.Left)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"X:\","Keyboard moves back");
        Press("Theme");
        volumeCount = 1;
        Press("Refresh");
        Wait(() => Find<Button>("Refresh").IsEnabled);
        Check(!Find<StackPanel>("Pager").IsVisible && Find<TextBlock>("Scope").Text == @"C:\", "One disk after disconnect");
        Press("Theme");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Wait(() => window.ActualWidth <= window.MinWidth + 2);
        Screenshot("compact");
        window.Opacity = 0;
        Press("Maximize");
        Wait(() => window.WindowState == WindowState.Maximized);
        Check(Find<Border>("Frame").CornerRadius.TopLeft == 0,"Maximize without rounded corners");
        Console.WriteLine($"Window {window.ActualWidth} x {window.ActualHeight} vs work area {SystemParameters.WorkArea}");
        Check(Math.Abs(window.ActualHeight - SystemParameters.WorkArea.Height) < 2 &&
            Math.Abs(window.ActualWidth - SystemParameters.WorkArea.Width) < 2, "Maximized window fits working area");
        Press("Maximize");
        Wait(() => window.WindowState == WindowState.Normal);
        Check(Find<Border>("Frame").CornerRadius.TopLeft > 0,"Restore rounding");
        Press("Minimize");
        Wait(() => window.WindowState == WindowState.Minimized);
        Press("Exit");
        Check(!window.IsVisible,"Minimize and close");
        window = new MainWindow(db, Demo) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-4200, Top=0, ShowInTaskbar=false };
        window.Show();
        Wait(() => Find<Button>("Refresh").IsEnabled && Find<DockPanel>("ResultsView").IsVisible);
        Check(((SolidColorBrush)Find<Border>("Frame").Background).Color.R > 200,"Theme restored at startup");
        window.Close();
        app.Shutdown();
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            work = Path.GetFullPath(args[0]);
            root = Path.Combine(work,"scope");
            if (!Directory.Exists(Path.Combine(root,"junction")) || Directory.GetFiles(root).Length > 0) return 2;
            Core();
            UI();
            Console.WriteLine(work);
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
    }
}
