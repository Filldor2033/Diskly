using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Diskly;

internal record InstallOption(Volume Disk,string Medium,long Remaining)
{
    public string Name=>Disk.Name;
    public string Free=>Disk.Available;
    public string Result=>Remaining>=0?"Останется "+Display.Size(Remaining):"Не хватает "+Display.Size(-Remaining);
    public bool Fits=>Remaining>=0;
    internal static List<InstallOption> Rank(IEnumerable<(Volume Drive,string Media)> drives,long need)=>
        drives.Select(p=>new InstallOption(p.Drive,p.Media,p.Drive.Free-need)).OrderByDescending(x=>x.Fits)
            .ThenByDescending(x=>x.Fits&&x.Medium=="SSD").ThenByDescending(x=>x.Remaining).ToList();

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle h,uint control,byte[] query,int length,[Out] byte[] answer,int size,out int returned,IntPtr overlapped);
    internal static string MediaType(string drive)
    {
        if(drive.Length!=3||drive[1]!=':')return "—";
        using var h=CreateFileW(@"\\.\"+drive[..2],0,7,IntPtr.Zero,3,0,IntPtr.Zero);
        if(h.IsInvalid)return "—";
        byte[] query=new byte[12],answer=new byte[12];
        query[0]=7; // StorageDeviceSeekPenaltyProperty
        return DeviceIoControl(h,0x2d1400,query,query.Length,answer,answer.Length,out int n,IntPtr.Zero)&&n>=9
            ?answer[8]==0?"SSD":"HDD":"—";
    }
}

internal class GameFolder(string directory,string platform,string kind)
{
    public string Directory=>directory;
    public string Platform=>platform;
    public string Kind {get;set;}=kind;
    public string Game {get;set;}=Path.GetFileName(directory);
    public string Last {get;set;}="—";
    public long Bytes;
    public string Size=>Display.Size(Bytes);
}

internal sealed class GameIndex(Snapshot snap)
{
    static readonly (string Marker,string Platform,string Kind)[] LibraryPaths=[
        (@"\steamapps\common\","Steam","Игра"),(@"\steamapps\workshop\content\","Steam","Мастерская"),
        (@"\steamapps\shadercache\","Steam","Шейдеры"),(@"\steamapps\downloading\","Steam","Загрузки"),
        (@"\Epic Games\","Epic Games","Игра"),(@"\XboxGames\","Xbox","Игра"),
        (@"\Battle.net\Games\","Battle.net","Игра"),(@"\Blizzard Games\","Battle.net","Игра"),
        (@"\Videos\Captures\","Xbox","Записи"),(@"\Videos\NVIDIA\","NVIDIA","Записи"),
        (@"\NVIDIA\DXCache\","NVIDIA","Шейдеры"),(@"\Steam\appcache\","Steam","Кэш")];
    readonly Dictionary<(string,string),GameFolder> games=[];
    readonly Dictionary<string,(string Folder,string Last)> steam=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> battle=new(StringComparer.OrdinalIgnoreCase);
    static string Value(string s,string key)=>Regex.Match(s,"\""+key+"\"\\s*\"([^\"]*)\"",RegexOptions.IgnoreCase).Groups[1].Value;
    void Manifest(string path,DiskFile file)
    {
        if(file.Bytes is <=0 or >1048576)return;
        try
        {
            file.Inspect(snap);
            if((File.GetAttributes(path)&FileAttributes.Offline)!=0)return;
            using var input=File.OpenRead(path);
            byte[] raw=new byte[file.Bytes];
            input.ReadExactly(raw);
            var contents=System.Text.Encoding.UTF8.GetString(raw);
            string id=Value(contents,"appid"),dir=Value(contents,"installdir"),last="—";
            if(!uint.TryParse(id,out _)||dir.Length==0 || dir.IndexOfAny(Path.GetInvalidFileNameChars())>=0)return;
            if(long.TryParse(Value(contents,"LastPlayed"),out long ts)&&ts>0&&ts<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                last=DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime.ToString("dd.MM.yyyy");
            steam[Path.Combine(Path.GetDirectoryName(path)!,id)]=(dir,last);
        }
        catch(Exception ex) when(Storage.AccessError(ex)||ex is ArgumentException){}
    }
    void Add(string dir,string store,string kind,long length)
    {
        if(!games.TryGetValue((dir,kind),out var game))
            games[(dir,kind)]=game=new(dir,store,kind);
        game.Bytes+=length;
    }
    internal void Include(DiskFile file,bool second=false)
    {
        var path=file.Full(snap);
        const StringComparison ci=StringComparison.OrdinalIgnoreCase;
        if(!second && path.EndsWith(@"\.build.info",ci))
            battle.Add(Path.GetDirectoryName(path)!);
        if(!second && path.EndsWith(".acf",ci)&&path.Contains(@"\steamapps\appmanifest_",ci))Manifest(path,file);
        foreach(var (marker,platform,kind) in LibraryPaths)
        {
            int at=path.IndexOf(marker,ci);
            if(at<0)continue;
            if(second)return;
            int start=at+marker.Length,end=path.IndexOf('\\',start);
            if(end<0 && kind=="Игра")continue;
            string dir=path[..(end<0?start-1:end)];
            if(kind=="Игра" && Path.GetFileName(dir).Equals("Launcher",ci))return;
            string tag=kind;
            if(kind=="Игра"&&end>0)
            {
                var tail=path.AsSpan(end);
                if(tail.Contains(@"\Mods\",ci)||tail.Contains(@"\AddOns\",ci))tag="Моды";
                else if(tail.Contains(@"\Cache\",ci)||tail.Contains(@"\ShaderCache\",ci))tag="Кэш";
                else if(tail.Contains(@"\Recordings\",ci))tag="Записи";
            }
            Add(dir,platform,tag,file.Bytes);
            return;
        }
        if(second)
            foreach(var dir in battle)
                if(path.StartsWith(dir+"\\",ci)){Add(dir,"Battle.net",path.Contains(@"\AddOns\",ci)?"Моды":"Игра",file.Bytes);break;}
    }
    internal bool SecondPass=>battle.Count>0;
    internal List<GameFolder> Finish()
    {
        foreach(var group in games.Values.Where(g=>g.Platform=="Steam"))
        {
            int cut=group.Directory.IndexOf(@"\steamapps\",StringComparison.OrdinalIgnoreCase)+10;
            if(cut>group.Directory.Length)continue;
            string apps=group.Directory[..cut];
            if(group.Kind is "Шейдеры" or "Мастерская" or "Загрузки")
            {
                if(steam.TryGetValue(Path.Combine(apps,group.Game),out var m))
                    (group.Game,group.Last)=(m.Folder,m.Last);
                else if(snap.Missed==0&&snap.Links==0&&apps.StartsWith(snap.Root,StringComparison.OrdinalIgnoreCase)
                    &&steam.Keys.Any(p=>p.StartsWith(apps+"\\",StringComparison.OrdinalIgnoreCase)))
                    group.Kind+=" · проверить остаток";
            }
            else
                foreach(var (key,m) in steam)
                    if(key.StartsWith(apps+"\\",StringComparison.OrdinalIgnoreCase)&&m.Folder.Equals(group.Game,StringComparison.OrdinalIgnoreCase))
                    {group.Last=m.Last;break;}
        }
        return games.Values.OrderByDescending(g=>g.Bytes).ToList();
    }
}

public sealed partial class Storage
{
    internal List<GameFolder> Library(Snapshot s,CancellationToken token)
    {
        using var db=Open();
        var index=new GameIndex(s);
        void Pass(bool second)
        {
            foreach(var f in Entries(db,s,false,token))
                index.Include(new(f.Path,f.Bytes,f.Modified,f.Created,f.Written),second);
        }
        Pass(false);
        if(index.SecondPass)Pass(true);
        return index.Finish();
    }
}
