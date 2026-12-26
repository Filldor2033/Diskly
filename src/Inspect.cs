using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Diskly;

internal static class Inspection
{
    [StructLayout(LayoutKind.Sequential)]
    struct FileIdentity
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Access, Write;
        public uint Volume, High, Low, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle h,out FileIdentity result);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetCompressedFileSizeW(string path,out uint high);

    static bool SingleLink(SafeFileHandle h) => GetFileInformationByHandle(h,out var info)&&info.Links==1;
    internal readonly record struct Footprint(uint Volume,ulong Index,uint Links,long Bytes);
    internal static Footprint? Measure(string path)
    {
        using var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(!GetFileInformationByHandle(handle,out var info)||info.Links==0)return null;
        var low=GetCompressedFileSizeW(path,out uint high);
        if(low==uint.MaxValue && Marshal.GetLastPInvokeError()!=0)return null;
        return new(info.Volume,((ulong)info.IndexHigh<<32)|info.IndexLow,info.Links,((long)high<<32)|low);
    }
    internal static long? Allocated(string path)=>Measure(path) is {Links:1} space?space.Bytes:null;

    internal static (List<FileGroup> Groups,int Skipped) Duplicates(Snapshot snap,List<DiskFile> files,long minimum,
        IProgress<string> progress,CancellationToken token)
    {
        // Only repeated lengths require content reads. Never open reparse points or hydrate offline files.
        var counts=new Dictionary<long,int>();
        foreach(var f in files)
        {
            token.ThrowIfCancellationRequested();
            if(f.Bytes>0 && f.Bytes>=minimum) counts[f.Bytes]=counts.GetValueOrDefault(f.Bytes)+1;
        }
        var groups=new Dictionary<string,FileGroup>();
        byte[] buffer=new byte[512*1024];
        int skipped=0,done=0,total=counts.Values.Where(n=>n>1).Sum();
        var clock=Stopwatch.StartNew();
        foreach(var f in files)
        {
            token.ThrowIfCancellationRequested();
            if(counts.GetValueOrDefault(f.Bytes)<2)continue;
            done++;
            try
            {
                var t=f.Inspect(snap);
                if((File.GetAttributes(t.FullPath)&FileAttributes.Offline)!=0) { skipped++;continue; }
                using var input=new FileStream(t.FullPath,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
                if(!SingleLink(input.SafeFileHandle)) { skipped++;continue; }
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int n;
                while((n=input.Read(buffer))>0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer,0,n);
                    if(clock.ElapsedMilliseconds>130)
                    {
                        progress.Report($"SHA-256    {done} / {total}    ·    {Display.Size(input.Position)} из {f.Size}    ·    {f.Name}");
                        clock.Restart();
                    }
                }
                t.Recheck();
                string key=Convert.ToHexString(hash.GetHashAndReset());
                if(!groups.TryGetValue(key,out var g))groups[key]=g=new(f.Name,"","SHA-256");
                g.Add(f);
                if(f.Created==0) g.Latest=1;
            }
            catch(Exception e) when (Storage.AccessError(e) || e is ArgumentException or NotSupportedException) {skipped++;}
        }
        var results=groups.Values.Where(g=>g.Files.Count>1).OrderByDescending(g=>g.Bytes-g.Files[0].Bytes).ToList();
        foreach(var g in results)
        {
            g.Files.Sort((a,b)=>b.Created.CompareTo(a.Created));
            g.Tag="Лишние "+Display.Size(g.Bytes-g.Files[0].Bytes);
            g.Note="Содержимое совпадает по SHA-256. "+(g.Latest==1?"Для выбора последней копии нужен новый снимок.":
               "Сверху последняя добавленная копия. Проверьте, где она нужна.");
        }
        // A product with several releases is a read-only comparison, never a set of duplicates.
        var products=new Dictionary<string,FileGroup>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in files)
        {
            token.ThrowIfCancellationRequested();
            if(file.Bytes<minimum||!file.Relative.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))continue;
            var path=file.Full(snap);
            if(!path.Contains(@"\Downloads\",StringComparison.OrdinalIgnoreCase)&&!path.Contains(@"\Загрузки\",StringComparison.OrdinalIgnoreCase))continue;
            try
            {
                var target=file.Inspect(snap);
                if((File.GetAttributes(path)&FileAttributes.Offline)!=0)continue;
                var meta=FileVersionInfo.GetVersionInfo(path);
                target.Recheck();
                string? product=meta.ProductName?.Trim(),version=meta.ProductVersion?.Trim();
                if(string.IsNullOrEmpty(product)||string.IsNullOrEmpty(version))continue;
                string key=meta.CompanyName+"\n"+product;
                if(!products.TryGetValue(key,out var productGroup))
                    products[key]=productGroup=new(product,"Разные версии по свойствам EXE в загрузках. Только просмотр. Это не группа одинаковых файлов.","Версии"){Versions=[]};
                productGroup.Add(file);
                productGroup.Versions![file.Relative]=version;
            }
            catch(Exception e) when(Storage.AccessError(e)||e is ArgumentException or System.ComponentModel.Win32Exception or BadImageFormatException){}
        }
        results.AddRange(products.Values.Where(p=>p.Versions!.Values.Distinct().Skip(1).Any()));
        return (results,skipped);
    }
}

internal record DriverPackage(string Id,string Source,string Provider,string Version,string State,string Location,long Bytes)
{
    public string Size=>Bytes<0?"—":Display.Size(Bytes);
    public string Caption=>$"{Provider}   ·   {Source}   ·   {Id}";
}

// Inventory only. PnPUtil device enumeration includes disconnected hardware.
// No destructive verbs, automatic elevation or direct changes to the Driver Store.
internal static class Drivers
{
    static async Task<string> Read(string verb,CancellationToken token)
    {
        using var p=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"pnputil.exe"),verb)
        {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true})??throw new IOException("PnPUtil недоступен.");
        try
        {
            string s=await p.StandardOutput.ReadToEndAsync(token);
            await p.WaitForExitAsync(token);
            if(p.ExitCode!=0) throw new IOException("Windows не вернула список драйверов.");
            return s;
        }
        finally { if(!p.HasExited) p.Kill(); }
    }
    internal static List<DriverPackage> Parse(string listing,string devices)
    {
        var ids=Regex.Matches(devices,@"(?i)\boem\d+\.inf\b").Select(m=>m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var packages=new List<DriverPackage>();
        foreach(var block in Regex.Split(listing,@"\r?\n\s*\r?\n"))
        {
            var infs=Regex.Matches(block,@"(?im)^\s*[^:\r\n]+:\s*([^\s:\\/]+\.inf)\s*$");
            var version=Regex.Match(block,@"\b\d+\.\d+\.\d+\.\d+\b");
            var guid=Regex.Match(block,@"\{[\da-fA-F-]{36}\}");
            if(infs.Count<2||!version.Success||!guid.Success||!Version.TryParse(version.Value,out _))continue;
            var id=infs[0].Groups[1].Value;
            if(!Regex.IsMatch(id,@"^oem\d+\.inf$",RegexOptions.IgnoreCase))continue;
            var provider=block.Split('\n').Where(l=>l.Contains(':')).Skip(2).FirstOrDefault()?.Split(':',2).Last().Trim();
            packages.Add(new(id,infs[1].Groups[1].Value,provider??"Windows",version.Value,"",guid.Value,-1));
        }
        List<DriverPackage> rows=[];
        foreach(var group in packages.GroupBy(p=>(p.Source,p.Provider,p.Location)))
        {
            var sorted=group.OrderByDescending(x=>Version.Parse(x.Version)).ToList();
            if(sorted.Count<2)continue;
            for(int i=0;i<sorted.Count;i++)
            {
                var p=sorted[i];
                string state=ids.Contains(p.Id)?"Назначен устройству":i==0?"Новейший пакет":i==1?"Резервная версия":
                   ids.Count==0?"Статус неизвестен":"Проверить привязку";
                rows.Add(p with {State=state,Location=""});
            }
        }
        if(packages.Count==0)throw new IOException("Не удалось распознать вывод PnPUtil. Проверьте версию Windows.");
        return rows;
    }
    public static async Task<List<DriverPackage>> Inspect(CancellationToken token)
    {
        var rows=Parse(await Read("/enum-drivers",token),await Read("/enum-devices",token));
        var index=rows.Select((r,i)=>(r,i)).ToLookup(t=>(t.r.Source.ToLowerInvariant(),t.r.Version));
        var root=Path.Combine(Environment.SystemDirectory,@"DriverStore\FileRepository");
        var names=rows.Select(r=>r.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var d in new DirectoryInfo(root).EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            int end=d.Name.IndexOf(".inf_",StringComparison.OrdinalIgnoreCase);
            if(end<0||!names.Contains(d.Name[..(end+4)])||d.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            try
            {
                string name=d.Name[..(end+4)];
                var inf=Path.Combine(d.FullName,name);
                if(File.GetAttributes(inf).HasFlag(FileAttributes.ReparsePoint))continue;
                string? line=File.ReadLines(inf).Take(200).FirstOrDefault(l=>Regex.IsMatch(l,@"(?i)^\s*DriverVer\s*="));
                if(line==null) continue;
                var match=index[(name.ToLowerInvariant(),Regex.Match(line,@"\b\d+\.\d+\.\d+\.\d+\b").Value)].ToList();
                if(match.Count!=1)continue;
                int i=match[0].i;
                long bytes=0;
                foreach(var f in d.EnumerateFiles("*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=false}))
                {token.ThrowIfCancellationRequested();bytes+=f.Length;}
                rows[i]=rows[i] with {Location=d.FullName,Bytes=bytes};
            }
            catch(Exception e) when(Storage.AccessError(e)){}
        }
        return rows.OrderByDescending(r=>rows.Where(x=>x.Source==r.Source).Sum(x=>x.Bytes)).ToList();
    }
}
