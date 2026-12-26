using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;

internal static class SetupChecks
{
    static void Picture(Setup setup,string path)
    {
        var root=(FrameworkElement)setup.Window.Content;
        var size=new Size(750,462);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var bitmap=new RenderTargetBitmap(750,462,96,96,PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using(var file=File.Create(path))encoder.Save(file);
    }

    [STAThread]
    static int Main()
    {
        var dir=Path.Combine("test-data","setup-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            new Application();
            var setup=new Setup(false);
            setup.SetFolder(@"C:\Users\Alex\AppData\Local\Programs\Diskly");
            setup.Find<TextBlock>("Size").Text="Размер программы  ·  "+Build.Size+" МБ     Свободно  ·  56 ГБ";
            Picture(setup,Path.Combine(dir,"setup.png"));
            setup.Find<Button>("License").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!setup.Find<TextBox>("Agreement").Text.Contains("GNU GENERAL PUBLIC LICENSE"))throw new Exception("License missing");
            setup.Find<Button>("Back").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            setup.Progress(2);
            if(setup.Find<Button>("Quit").IsEnabled)throw new Exception("Premature close");
            setup.Progress(3);
            if(!setup.Find<Button>("Next").IsEnabled)throw new Exception("No finish");
            string folder=Path.GetFullPath(Path.Combine(dir,"Diskly"));
            Directory.CreateDirectory(Path.Combine(folder,"Data"));
            Setup.Validate(folder,false);
            var user=Path.Combine(folder,"personal.txt");
            File.WriteAllText(user,"keep");
            bool blocked=false;
            try {Setup.Validate(folder,false);}catch(IOException){blocked=true;}
            if(!blocked||File.ReadAllText(user)!="keep")throw new Exception("Non-empty target");
            string payload=Path.Combine(dir,"payload.msi");
            Setup.Unpack(payload);
            File.WriteAllText(Path.Combine(dir,"passed.txt"),"OK");
            return 0;
        }
        catch(Exception ex){File.WriteAllText(Path.Combine(dir,"error.txt"),ex.ToString());return 1;}
    }
}
