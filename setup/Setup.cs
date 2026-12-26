using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.IO.Path;
using Forms = System.Windows.Forms;

internal sealed class Setup
{
    internal readonly Window Window;
    internal T Find<T>(string name) where T:FrameworkElement { return (T)Window.FindName(name); }
    static Stream Resource(string key) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(key); }
    internal static readonly string DefaultFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Diskly");
    const string Key = @"HKEY_CURRENT_USER\Software\Filldor2033\Diskly";
    string folder;
    bool installed, busy, finished;
    RotateTransform sweep = new RotateTransform();

    [STAThread]
    static int Main()
    {
        try
        {
            bool first;
            using (var guard = new Mutex(true,@"Local\Filldor2033.Diskly.Setup",out first))
            {
                if (!first) { MessageBox.Show("Установщик уже открыт.","Diskly"); return 1; }
                var app = new Application();
                var setup = new Setup(true);
                return app.Run(setup.Window);
            }
        }
        catch (Exception ex) { MessageBox.Show(ex.Message,"Diskly",MessageBoxButton.OK,MessageBoxImage.Warning); return 1; }
    }

    internal Setup(bool detect)
    {
        using (var xml=Resource("Window")) Window=(Window)XamlReader.Load(xml);
        var scale=Math.Min(1,Math.Min(SystemParameters.WorkArea.Width/Window.Width,SystemParameters.WorkArea.Height/Window.Height));
        if(scale<1)
        {
            var frame=(FrameworkElement)Window.Content;
            frame.LayoutTransform=new ScaleTransform(scale,scale);
            Window.Width*=scale; Window.Height*=scale;
        }
        using (var logo=Resource("Logo"))
            Window.Icon=Find<Image>("Mark").Source=new IconBitmapDecoder(logo,BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad).Frames.OrderByDescending(x=>x.PixelWidth).First();
        Find<TextBlock>("Version").Text=Build.Version;
        DrawRings();
        installed=detect && Registry.GetValue(Key,"Installed",null) is int;
        string previous=installed ? Registry.GetValue(Key,"Folder",null) as string : null;
        if(installed)
        {
            Find<TextBlock>("Heading").Text="Обновление Diskly";
            Find<TextBlock>("Intro").Text="История снимков и настройки сохранятся";
            Find<TextBlock>("Action").Text="Обновить";
            Find<Button>("Browse").Visibility=Visibility.Collapsed;
            Find<CheckBox>("Desktop").IsChecked=Registry.GetValue(Key,"Desktop",null) is int;
        }
        SetFolder(previous ?? DefaultFolder);
        Find<Grid>("Drag").MouseLeftButtonDown+=(s,e)=>{if(e.LeftButton==MouseButtonState.Pressed) Window.DragMove();};
        Find<Button>("Min").Click+=(s,e)=>Window.WindowState=WindowState.Minimized;
        Find<Button>("Quit").Click+=(s,e)=>Window.Close();
        Window.Closing+=(s,e)=>e.Cancel=busy;
        Find<Button>("Browse").Click+=(s,e)=>ChooseFolder();
        Find<Button>("License").Click+=(s,e)=>{
            using(var reader=new StreamReader(Resource("License"))) Find<TextBox>("Agreement").Text=reader.ReadToEnd();
            Find<Border>("Terms").Visibility=Visibility.Visible;
            Find<Button>("Next").IsDefault=false;
            Find<Button>("Back").Focus();
        };
        Find<Button>("Back").Click+=(s,e)=>Back();
        Window.PreviewKeyDown+=(s,e)=>{
            if(e.Key!=System.Windows.Input.Key.Escape)return;
            if(Find<Border>("Terms").IsVisible)Back(); else if(!busy)Window.Close();
        };
        Find<Button>("Next").Click+=Proceed;
    }
    void Back()
    {
        Find<Border>("Terms").Visibility=Visibility.Collapsed;
        Find<Button>("Next").IsDefault=true;
        Find<Button>("License").Focus();
    }
    void DrawRings()
    {
        var surface=Find<Canvas>("Rings");
        for(int i=0;i<5;i++)
        {
            double radius=72+18*i;
            var ring=new Ellipse{Width=2*radius,Height=2*radius,Stroke=new SolidColorBrush(Color.FromArgb((byte)(64-i*9),255,169,112)),StrokeThickness=1};
            Canvas.SetLeft(ring,-radius);Canvas.SetTop(ring,-radius);
            surface.Children.Add(ring);
        }
        for(int i=0;i<96;i++)
        {
            var line=new Line{X1=0,X2=0,Y1=-114,Y2=i%4==0?-125:-119,
                StrokeThickness=i%4==0?2:1,Stroke=new SolidColorBrush(Color.FromArgb((byte)(i%4==0?137:64),255,181,129)),
                RenderTransform=new RotateTransform(i*3.75)};
            surface.Children.Add(line);
        }
        var dial=new Canvas{RenderTransform=sweep};
        surface.Children.Add(dial);
        Arc(dial,90,-90,128,8,"#FF8D4D");
        Arc(dial,90,142,201,8,"#8A4A30");
        Arc(dial,90,215,253,8,"#FFCA79");
        var point=new Ellipse{Width=8,Height=8,Fill=Brushes.LemonChiffon};
        Canvas.SetLeft(point,-4);Canvas.SetTop(point,-94);
        dial.Children.Add(point);
    }
    static void Arc(Canvas dial,double r,double from,double to,double width,string color)
    {
        Func<double,Point> pt=t=>new Point(r*Math.Cos(t*Math.PI/180),r*Math.Sin(t*Math.PI/180));
        var geometry=new StreamGeometry();
        using(var path=geometry.Open())
        {
            path.BeginFigure(pt(from),false,false);
            path.ArcTo(pt(to),new Size(r,r),0,to-from>180,SweepDirection.Clockwise,true,false);
        }
        dial.Children.Add(new System.Windows.Shapes.Path{Data=geometry,Stroke=(Brush)new BrushConverter().ConvertFromString(color),
            StrokeThickness=width,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round});
    }

    internal void SetFolder(string path)
    {
        folder=path.TrimEnd('\\');
        var location=Find<TextBlock>("Location");
        location.Text=folder;
        location.ToolTip=folder;
        string caption="Размер программы  ·  "+Build.Size+" МБ";
        try
        {
            var drive=new DriveInfo(Path.GetPathRoot(folder));
            caption+=String.Format("     Свободно  ·  {0:0.#} ГБ",drive.AvailableFreeSpace/1073741824d);
        }
        catch(IOException){} catch(ArgumentException){} catch(UnauthorizedAccessException){}
        Find<TextBlock>("Size").Text=caption;
    }
    void ChooseFolder()
    {
        using(var picker=new Forms.FolderBrowserDialog{Description="Выберите папку. Diskly будет установлен в подпапку Diskly.",
            SelectedPath=Directory.Exists(folder)?folder:Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)})
        {
            if(picker.ShowDialog()!=Forms.DialogResult.OK)return;
            var choice=picker.SelectedPath;
            SetFolder(String.Equals(Path.GetFileName(choice),"Diskly",StringComparison.OrdinalIgnoreCase)?choice:Path.Combine(choice,"Diskly"));
        }
    }

    internal static void Validate(string path,bool managed)
    {
        if(path.Length>190 || path.Length<4 || path[1]!=':' || path[2]!='\\' || path.IndexOf('"')>=0 ||
            !String.Equals(path,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(Path.GetPathRoot(path)).DriveType!=DriveType.Fixed)
            throw new IOException("Выберите более короткий путь на локальном диске.");
        for(var dir=new DirectoryInfo(path);dir!=null;dir=dir.Parent)
            if(dir.Exists && (dir.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("В пути есть ссылка. Выберите другую папку.");
        if(File.Exists(path))throw new IOException("Указанный путь занят файлом.");
        if(!Directory.Exists(path))return;
        foreach(var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if((entry.Attributes & FileAttributes.ReparsePoint)!=0)
                throw new IOException("В папке есть ссылки. Выберите другую папку.");
            if(!managed && !(entry is DirectoryInfo && String.Equals(entry.Name,"Data",StringComparison.OrdinalIgnoreCase)))
                throw new IOException("В папке уже есть файлы. Выберите пустую папку. Для переносимой версии используйте ZIP.");
        }
    }

    internal static void Unpack(string output)
    {
        using(var source=Resource("Package"))
        using(var stream=new FileStream(output,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        using(var hash=SHA256.Create())
        {
            source.CopyTo(stream);
            stream.Position=0;
            if(BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","")!=Build.Hash)
                throw new IOException("Установщик повреждён. Скачайте его заново.");
        }
    }
    internal static int Install(string package,string path,bool desktop)
    {
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe"),
            "/i \""+package+"\" /qn /norestart INSTALLFOLDER=\""+path+"\" DESKTOPLINK="+(desktop?"1":"0"))
            {UseShellExecute=false,CreateNoWindow=true};
        using(var process=Process.Start(start)){process.WaitForExit();return process.ExitCode;}
    }

    internal void Progress(int step)
    {
        busy=step>0 && step<3;
        finished=step==3;
        Find<Button>("Quit").IsEnabled=!busy;
        Find<StackPanel>("Options").Visibility=step==0?Visibility.Visible:Visibility.Collapsed;
        Find<StackPanel>("Working").Visibility=step==0?Visibility.Collapsed:Visibility.Visible;
        Find<Button>("Next").Visibility=busy?Visibility.Collapsed:Visibility.Visible;
        Find<Button>("License").Visibility=step==0?Visibility.Visible:Visibility.Collapsed;
        Find<TextBlock>("Stage").Text=new[]{"","Проверяем файлы","Устанавливаем Diskly","Программа установлена"}[step];
        Find<TextBlock>("Detail").Text=finished?folder:"Шаг "+step+" из 3";
        Find<Border>("Bar").BeginAnimation(FrameworkElement.WidthProperty,
            new DoubleAnimation(step*134,TimeSpan.FromMilliseconds(320)));
        sweep.BeginAnimation(RotateTransform.AngleProperty,busy ?
            new DoubleAnimation(0,360,TimeSpan.FromSeconds(4)){RepeatBehavior=RepeatBehavior.Forever}:null);
        if(finished)
        {
            Find<TextBlock>("Heading").Text="Всё готово";
            Find<TextBlock>("Intro").Text="Diskly теперь доступен в меню «Пуск».";
            Find<TextBlock>("Action").Text="Закрыть";
        }
    }

    async void Proceed(object sender,RoutedEventArgs e)
    {
        if(busy||Find<Border>("Terms").IsVisible)return;
        if(finished){Window.Close();return;}
        string temp=Path.Combine(Path.GetTempPath(),"Diskly-"+Guid.NewGuid().ToString("N"));
        string package=Path.Combine(temp,"Diskly.msi");
        bool desktop=Find<CheckBox>("Desktop").IsChecked==true;
        bool launch=Find<CheckBox>("Launch").IsChecked==true;
        try
        {
            Validate(folder,installed);
            if(Process.GetProcessesByName("Diskly").Length>0)
                throw new IOException("Закройте Diskly, в том числе в трее, и повторите установку.");
            Progress(1);
            Directory.CreateDirectory(temp);
            await Task.Run(()=>Unpack(package));
            Progress(2);
            var code=await Task.Run(()=>Install(package,folder,desktop));
            if(code!=0 && code!=3010)
                throw new IOException(code==1618?"Дождитесь завершения другой установки.":
                    code==1638?"Уже установлена другая версия Diskly.":
                    "Windows не завершила установку. Проверьте права на папку и свободное место. Код "+code+".");
            if(!File.Exists(Path.Combine(folder,"Diskly.exe")))
                throw new IOException("Windows не нашла Diskly в выбранной папке. Проверьте уже установленную версию.");
            Progress(3);
            if(code==3010)
            {
                Find<TextBlock>("Intro").Text="Для завершения установки перезагрузите компьютер.";
                return;
            }
        }
        catch(Exception err)
        {
            Progress(0);
            MessageBox.Show(Window,err.Message,"Diskly",MessageBoxButton.OK,MessageBoxImage.Warning);
            return;
        }
        finally
        {
            try {File.Delete(package);Directory.Delete(temp,false);}
            catch(IOException){} catch(UnauthorizedAccessException){}
        }
        if(launch)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(folder,"Diskly.exe")){WorkingDirectory=folder,UseShellExecute=false});
                Window.Close();
            }
            catch(Exception err){MessageBox.Show(Window,err.Message,"Diskly");}
        }
    }
}
