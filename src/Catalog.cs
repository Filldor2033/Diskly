using System.Text.Json;

namespace Diskly;

internal sealed record DiskFile(string Relative,long Bytes,int Modified,long Created,long Written)
{
    internal string Full(Snapshot snap) => Path.Combine(snap.Root,Relative);
    public string Name => Path.GetFileName(Relative);
    public string ModifiedLabel=>Written>0?$"Изменён {new DateTime(Written,DateTimeKind.Utc).ToLocalTime():dd.MM.yyyy HH:mm}":Modified>0?$"Изменён {new DateTime(Modified*TimeSpan.TicksPerDay):dd.MM.yyyy}":"Изменение неизвестно";
    public string Size => Display.Size(Bytes);
    internal RecycleTarget Inspect(Snapshot snap)
    {
        var t = RecycleTarget.Inspect(snap,Relative,Bytes);
        if (Created!=0 && (Created!=t.Created || Written!=t.Written))
            throw new IOException("Изменились даты файла. Обновите снимок.");
        if (Modified>0 && Modified!=t.Written/TimeSpan.TicksPerDay)
            throw new IOException("Дата изменения отличается от снимка.");
        return t;
    }
    public string DateLabel => Created>0 ? $"Добавлен {new DateTime(Created,DateTimeKind.Utc).ToLocalTime():dd.MM.yyyy}" :
        Modified>0 ? $"Изменён {new DateTime(Modified*TimeSpan.TicksPerDay):dd.MM.yyyy}" : "Дата неизвестна";
    internal bool IsEdit => Path.GetExtension(Name).ToLowerInvariant() is
        ".prproj" or ".aep" or ".veg" or ".drp" or ".drt" or ".aepx" or ".fcpxml" or ".ccut" or ".dra" ||
        Name.Equals("Project.db",StringComparison.OrdinalIgnoreCase) || Name.Equals("draft_content.json",StringComparison.OrdinalIgnoreCase);
    internal long Activity => IsEdit ? Math.Max(Created,Written!=0 ? Written : Modified*TimeSpan.TicksPerDay) : Created;
}

public sealed partial class Storage
{
    internal List<DiskFile> Catalog(Snapshot s,CancellationToken token,string prefix="")
    {
        using var db=Open();
        var rows=new List<DiskFile>(prefix.Length==0?(int)Math.Clamp(s.Files,0,500000):0);
        foreach(var f in Entries(db,s,false,token,prefix))
            rows.Add(new(f.Path,f.Bytes,f.Modified,f.Created,f.Written));
        return rows;
    }
    internal string DataFolder => data;
    internal string ChoicePath(Snapshot s) => Path.Combine(data,$"choice-{s.Id}-{s.UtcTicks}.json");
    internal void SaveSet(string path,IEnumerable<string> values)
    {
        Directory.CreateDirectory(data);
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var output=File.Create(tmp)) JsonSerializer.Serialize(output,values);
            File.Move(tmp,path,true);
        }
        finally { if(File.Exists(tmp)) File.Delete(tmp); }
    }
    internal HashSet<string> LoadSet(string path)
    {
        if(!File.Exists(path))return new(StringComparer.Ordinal);
        using var input=File.OpenRead(path);
        return new(JsonSerializer.Deserialize<string[]>(input) ?? [],StringComparer.Ordinal);
    }
    internal string ProtectedPath => Path.Combine(data,"protected.json");
    internal static bool Protected(IEnumerable<string> paths,string full) =>
        paths.Any(p=>full.Equals(p,StringComparison.OrdinalIgnoreCase) ||
          full.StartsWith(p.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase));
    internal void EnsureUnprotected(string full)
    {
        if(Protected(LoadSet(ProtectedPath),full))throw new IOException("Папка защищена в разделе «Очистка».");
    }
}

internal sealed record Advice(string Title,string Risk,string Detail);
internal static class Suggestions
{
    public static Advice? For(string path,int? age)
    {
        bool Has(string part)=>path.Contains(part,StringComparison.OrdinalIgnoreCase);
        var ext=Path.GetExtension(path).ToLowerInvariant();
        if (Has(@"\Windows\")||Has(@"\.git\")||Has(@"\System Volume Information\")||Has(@"\$Recycle.Bin\"))return null;
        if(age>=7 && Has(@"\NVIDIA\DXCache\") && ext==".nvph")
            return new("Шейдеры NVIDIA","Кэш","Кэш DirectX. Игры могут временно подтормаживать при повторной компиляции.");
        if(age>=30 && Has(@"\NVIDIA\MessageBus_") && path.EndsWith(".log.0",StringComparison.OrdinalIgnoreCase))
            return new("Журналы NVIDIA","Журналы","Старые диагностические записи. Сохраните, если разбираете сбой.");
        if(age>=7 && (Has(@"\Adobe\Common\Media Cache Files\") || Has(@"\Adobe Premiere Pro Audio Previews\") ||
           Has(@"\Adobe Premiere Pro Video Previews\") && Path.GetFileName(path).StartsWith("Rendered - ")))
            return new("Adobe Premiere Pro","Проверить","Медиакэш и предпросмотры. Убедитесь, что исходники доступны. Может потребоваться повторный рендер.");
        if(age>=7 && Has(@"\CapCut\User Data\Cache\"))
            return new("CapCut","Проверить","Временные материалы редактора. Закройте CapCut и проверьте черновики.");
        if(age>=7 && (Has(@"\NuGet\v3-cache\")||Has(@"\pip\Cache\")||Has(@"\npm-cache\")||Has(@"\.gradle\caches\")||Has(@"\Code\CachedExtensionVSIXs\")))
            return new(Has(@"\.gradle\")?"Gradle":Has(@"\NuGet\")?"NuGet · HTTP":Has(@"\Code\")?"VS Code":Has(@"\pip\")?"Python · pip":"npm",
                "Кэш","Кэш инструментов разработки. Завершите сборку. Для восстановления пакетов может потребоваться интернет.");
        if(age>=14 && Has(@"\Saved\Logs\") && ext==".log")
            return new("Журналы игр","Журналы","Записи об ошибках и сеансах игры. Могут понадобиться поддержке.");
        if(age>=30 && (Has(@"\Downloads\")||Has(@"\Загрузки\")) && ext is ".exe" or ".msi" or ".apk" or ".msix")
            return new("Программы в загрузках","Проверить","Возможный установщик или переносная программа. Проверьте назначение.");
        if (FileRules.Review(path,FileRules.Category(path),age) is {} a)
            return new(a.Rebuilt?"Обновляемый кэш":"Временные файлы",a.Rebuilt?"Кэш":"Проверить",a.Reason);
        return null;
    }
}

internal sealed class FileGroup(string label,string note,string tag,string? folder=null)
{
    public string Label {get;}=label;
    public string Note {get;set;}=note;
    public string Tag {get;set;}=tag;
    public string? Folder {get;}=folder;
    public List<DiskFile> Files {get;}=[];
    public long Bytes {get;private set;}
    public string Size => Display.Size(Bytes);
    public Dictionary<string,string>? Versions {get;init;}
    public string Info => $"{Display.Count(Files.Count)} шт.   ·   {Tag}";
    public long Latest {get;set;}
    public void Add(DiskFile f) { Files.Add(f);Bytes+=f.Bytes; }
    public void Sort()=>Files.Sort((a,b)=>b.Bytes.CompareTo(a.Bytes));
}

internal static class CatalogView
{
    const string Marker=@"\resources\app\ServiceHub\Services\Microsoft.VisualStudio.Setup.Service\VsixInstaller\Microsoft.VisualStudio.ProjectSystem.dll";
    static string? InstallerRoot(string full)
    {
        int p=full.IndexOf(@"\Temp\",StringComparison.OrdinalIgnoreCase);
        if(p<0)return null;
        int end=full.IndexOf('\\',p+6);
        if(end!=p+18||full[p+14]!='.')return null;
        return full[..end];
    }
    // A package can contain years-old DLLs downloaded today. Use the newest
    // creation/write timestamp across the entire recognised temporary copy.
    static HashSet<string> OldInstallers(Snapshot s,List<DiskFile> files,CancellationToken token)
    {
        var found=new Dictionary<string,(int Signature,long Latest)>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in files)
        {
            token.ThrowIfCancellationRequested();
            if(f.Created==0||(!f.Relative.Contains("Temp",StringComparison.OrdinalIgnoreCase)&&!s.Root.Contains("Temp",StringComparison.OrdinalIgnoreCase)))continue;
            var path=f.Full(s);
            var key=InstallerRoot(path);
            if(key==null)continue;
            var info=found.GetValueOrDefault(key);
            var tail=path.AsSpan(key.Length);
            if(tail.Equals(Marker,StringComparison.OrdinalIgnoreCase))info.Signature|=1;
            if(tail.Equals(@"\InstallCleanup.exe",StringComparison.OrdinalIgnoreCase))info.Signature|=2;
            info.Latest=Math.Max(info.Latest,Math.Max(f.Written,f.Created));
            found[key]=info;
        }
        return found.Where(p=>p.Value.Signature==3 && s.UtcTicks-p.Value.Latest>=14*TimeSpan.TicksPerDay)
            .Select(p=>p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    internal static List<FileGroup> Groups(Snapshot snap,List<DiskFile> files,int mode,string prefix,CancellationToken token)
    {
        var buckets=new Dictionary<string,FileGroup>(StringComparer.Ordinal);
        int day=(int)(snap.UtcTicks/TimeSpan.TicksPerDay);
        var old=mode==0?OldInstallers(snap,files,token):null;
        foreach(var file in files)
        {
            token.ThrowIfCancellationRequested();
            FileGroup group;
            if(mode==0)
            {
                if(file.Bytes==0)continue;
                int? age=file.Modified==0?null:Math.Max(0,day-file.Modified);
                var full=file.Full(snap);
                var hint=old!.Count>0&&InstallerRoot(full) is string temporary&&old.Contains(temporary)?
                    new Advice("Visual Studio · Temp","Проверить","Копии временного установщика старше 14 дней. Закройте установщик и проверьте, что обновление завершено."):
                    Suggestions.For(full,age);
                if(hint==null)continue;
                if(!buckets.TryGetValue(hint.Title,out group!))
                    buckets[hint.Title]=group=new(hint.Title,hint.Detail,hint.Risk);
            }
            else
            {
                if(!file.Relative.StartsWith(prefix,StringComparison.Ordinal))continue;
                var slash=file.Relative.IndexOf('\\',prefix.Length);
                var key=slash<0?"":file.Relative[prefix.Length..slash];
                if(!buckets.TryGetValue(key,out group!))
                {
                    string location=key.Length==0?prefix.TrimEnd('\\'):prefix+key;
                    buckets[key]=group=new(key==""?"Файлы здесь":key,"Включены файлы из вложенных папок. Галочка отмечает только показанные строки.",
                        key==""?"В папке":"Папка",location);
                }
                if(mode==2)
                {
                    group.Latest=Math.Max(group.Latest,file.Activity);
                    if(file.IsEdit)group.Tag="Монтаж";
                }
            }
            group.Add(file);
        }
        foreach(var group in buckets.Values)
        {
            token.ThrowIfCancellationRequested();
            group.Sort();
            if(mode!=2)continue;
            var types=group.Files.Where(f=>f.IsEdit).Select(f=>Path.GetExtension(f.Name).ToUpperInvariant()).Distinct().Take(5).ToArray();
            string tag=types.Length==0?"Папка":string.Join(", ",types);
            group.Tag=group.Latest==0?"Нет даты":new DateTime(group.Latest,DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy");
            group.Note=tag+"  ·  "+(group.Latest==0?"Для оценки активности нужен новый снимок.":
               "Последнее добавление или правка монтажа — "+group.Tag+". Дата съёмки исключена. Связи с проектами вне папки неизвестны.");
        }
        return mode==2?buckets.Values.OrderBy(x=>x.Latest==0?long.MaxValue:x.Latest).ThenByDescending(x=>x.Bytes).ToList()
            :buckets.Values.OrderByDescending(x=>x.Bytes).ToList();
    }
}
