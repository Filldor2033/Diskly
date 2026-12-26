using Microsoft.Win32;
using System.IO.Enumeration;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Diskly;

internal record Preferences(int Accent=0,int Cards=3,bool Compact=false,bool Circular=false,
    string[]? Folders=null,string[]? Masks=null,bool CompareOnScan=true,bool StartOnLatest=true,
    bool LowMemory=false,bool CheckAtStart=false,bool ToTray=false)
{
    internal static Preferences Load(string directory)
    {
        try
        {
            var value=JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(directory,"preferences.json")));
            if(value is {Accent:>=0 and <=3,Cards:>=1 and <=3} &&
                value.Folders?.Any(x=>string.IsNullOrWhiteSpace(x)||!Path.IsPathFullyQualified(x))!=true &&
                value.Masks?.Any(string.IsNullOrWhiteSpace)!=true) return value;
        }
        catch(Exception ex) when(Storage.AccessError(ex)||ex is JsonException or ArgumentException) {}
        return new();
    }
    internal void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        string file=Path.Combine(directory,"preferences.json");
        File.WriteAllText(file+".tmp",JsonSerializer.Serialize(this));
        File.Move(file+".tmp",file,true);
    }
    internal bool Filtered=>Folders is {Length:>0} || Masks is {Length:>0};
    internal bool Excluded(string path,bool directory)
    {
        if(Folders!=null)
            foreach(string parent in Folders)
                if(path.Equals(parent,StringComparison.OrdinalIgnoreCase) ||
                    (path.StartsWith(parent,StringComparison.OrdinalIgnoreCase) && path.Length>parent.Length &&
                    (parent.EndsWith('\\') || path[parent.Length]=='\\'))) return true;
        if(!directory && Masks!=null)
            foreach(string mask in Masks)
                if(FileSystemName.MatchesSimpleExpression(mask,Path.GetFileName(path),true))return true;
        return false;
    }
}

internal static class ExplorerMenu
{
    static string[] Paths=>[@"Software\Classes\Directory\shell\Diskly.Open",@"Software\Classes\Drive\shell\Diskly.Open"];
    static string Executable=>Environment.ProcessPath!;
    // The final dot also preserves a drive root such as C:\ when parsed as a quoted argument.
    static string Command=>$"\"{Executable}\" --folder \"%1\\.\"";
    internal static bool Installed()=>Paths.All(path=>{
        using var key=Registry.CurrentUser.OpenSubKey(path+@"\command");
        return key?.GetValue(null) as string==Command;
    });
    internal static void Change(bool enable)
    {
        foreach(var path in Paths)
        {
            using var key=Registry.CurrentUser.OpenSubKey(path);
            if(key!=null && key.GetValue("DisklyOwner") as string!=Executable)
                throw new IOException("Команда уже принадлежит другой копии Diskly. Отключите её в той копии.");
        }
        foreach(var path in Paths)
        {
            if(enable)
            {
                using var key=Registry.CurrentUser.CreateSubKey(path);
                key.SetValue("DisklyOwner",Executable);
                key.SetValue("","Открыть в Diskly");
                key.SetValue("Icon","\""+Executable+"\",0");
                using var cmd=key.CreateSubKey("command");
                cmd.SetValue("",Command);
            }
            else
            {
                using var key=Registry.CurrentUser.OpenSubKey(path,true);
                if(key?.GetValue("DisklyOwner") as string!=Executable)continue;
                key.DeleteSubKey("command",false);
                Registry.CurrentUser.DeleteSubKey(path,false);
            }
        }
    }
}

public partial class MainWindow
{
    internal record Accent(string Name,string Key,string Dark,string Light,string DarkFill,string LightFill)
    {
        public DrawingImage Logo=>(DrawingImage)Application.Current.FindResource(Key);
        public SolidColorBrush Border=>new((Color)ColorConverter.ConvertFromString(Dark));
    }
    static readonly Accent[] accents=[
        new("Мандарин","Logo","#FF985E","#B7440B","#392B24","#FFF0E6"),
        new("Мята","LogoMint","#59D8B1","#006D58","#173930","#DCF7EF"),
        new("Лазурь","LogoAzure","#83BAFF","#215DB0","#203550","#DEECFF"),
        new("Янтарь","LogoAmber","#FFCF62","#915700","#413620","#FFF0CB")
    ];
    Preferences prefs=new();
    readonly List<string> exclusions=[];
    void InitPreferences()
    {
        prefs=Preferences.Load(store.DataFolder);
        ApplyScale(prefs.Compact);
        if(Environment.GetCommandLineArgs() is [_, "--folder",var path])
        {
            try { root=Storage.Normalize(path); }
            catch(Exception ex) when(Storage.AccessError(ex)||ex is ArgumentException or NotSupportedException)
            { Loaded+=(_,_)=>Error(ex); }
        }
    }

    void ApplyScale(bool compact)
    {
        double factor=compact?.85:1;
        ScreenRoot.LayoutTransform=new ScaleTransform(factor,factor);
        MinWidth=compact?822:960;
        MinHeight=compact?558:650;
        if(WindowState==WindowState.Normal)
        {
            Width=compact?880:1120;
            Height=compact?600:790;
        }
    }
    void Tint()
    {
        var accent=accents[prefs.Accent];
        var logo=accent.Logo;
        if(!ReferenceEquals(Icon,logo))
        {
            Icon=BrandMark.Source=logo;
            if(tray!=null)
            {
                var old=trayIcon;
                tray.Icon=trayIcon=BrandIcon.Small(logo);
                old?.Dispose();
            }
        }
        if(prefs.Accent==0)return;
        var palette=Application.Current.Resources.MergedDictionaries[0];
        void Replace(string key,string color)=>palette[key]=new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        Replace("Blue",light?accent.Light:accent.Dark);
        Replace("Selected",light?accent.LightFill:accent.DarkFill);
        Replace("OnAccent",light?"#FFFFFF":"#131820");
    }
    void OpenOptions()
    {
        Heading.Text="Настройки";
        OptionsPanel.Visibility=Visibility.Visible;
        AccentChoice.SelectedIndex=prefs.Accent;
        CountChoice.SelectedIndex=prefs.Cards-1;
        Slim.IsChecked=prefs.Compact;
        CircleChoice.IsChecked=prefs.Circular;
        CompareAfterScan.IsChecked=prefs.CompareOnScan;
        LatestScope.IsChecked=prefs.StartOnLatest;
        Economy.IsChecked=prefs.LowMemory;
        CheckOnStart.IsChecked=prefs.CheckAtStart;
        MinimizeToTray.IsChecked=prefs.ToTray;
        VersionText.Text="Diskly "+Updates.Current.ToString(3);
        exclusions.Clear();
        exclusions.AddRange(prefs.Folders??[]);
        IgnorePaths.ItemsSource=exclusions;
        IgnorePaths.Items.Refresh();
        IgnoreMasks.Text=string.Join("; ",prefs.Masks??[]);
        OptionStatus.Text="";
        try { Integration.IsChecked=ExplorerMenu.Installed(); }
        catch(Exception ex) {Integration.IsEnabled=false;OptionStatus.Text=ex.Message;}
    }
    void OpenData(object sender,RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(store.DataFolder){UseShellExecute=true});
        }
        catch(Exception ex){Error(ex);}
    }
    void AddIgnore(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFolderDialog{Title="Исключить папку при сканировании"};
        if(dialog.ShowDialog(this)!=true)return;
        try
        {
            string path=Storage.Normalize(dialog.FolderName);
            if(!exclusions.Contains(path,StringComparer.OrdinalIgnoreCase))exclusions.Add(path);
            IgnorePaths.Items.Refresh();
        }
        catch(Exception ex){Error(ex);}
    }
    void RemoveIgnore(object sender,RoutedEventArgs e)
    {
        if(IgnorePaths.SelectedItem is string path) exclusions.Remove(path);
        IgnorePaths.Items.Refresh();
    }
    void SaveOptions(object sender,RoutedEventArgs e)
    {
        try
        {
            string[] patterns=IgnoreMasks.Text.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(patterns.Any(m=>m.IndexOfAny(['\\','/',':','"','<','>','|'])>=0 || m.All(c=>c=='*') || m=="*.*"))
                throw new IOException("Введите имена или маски файлов через точку с запятой. Для папок используйте кнопку «Добавить».");
            var value=new Preferences(AccentChoice.SelectedIndex<0?prefs.Accent:AccentChoice.SelectedIndex,CountChoice.SelectedIndex+1,Slim.IsChecked==true,
                CircleChoice.IsChecked==true,exclusions.ToArray(),patterns,CompareAfterScan.IsChecked==true,
                LatestScope.IsChecked==true,Economy.IsChecked==true,CheckOnStart.IsChecked==true,MinimizeToTray.IsChecked==true);
            if(Integration.IsEnabled && Integration.IsChecked!=ExplorerMenu.Installed()) ExplorerMenu.Change(Integration.IsChecked==true);
            value.Save(store.DataFolder);
            if(prefs.Compact!=value.Compact)ApplyScale(value.Compact);
            prefs=value;
            SetTheme(light);
            PopulateDrives();
            SyncScope();
            OptionStatus.Text="Настройки сохранены";
        }
        catch(Exception ex){OptionStatus.Text=ex.Message;}
    }
    void FlipMap(object sender,RoutedEventArgs e)
    {
        var value=prefs with {Circular=!prefs.Circular};
        try { value.Save(store.DataFolder);prefs=value; PaintMap(); }
        catch(Exception ex){Error(ex);}
    }
}
