using System.Text.Json;

namespace Diskly;

internal sealed record CleanupEvent(long Time,string Drive,bool Direct,int Count,long Bytes,long Allocated)
{
    public string When=>new DateTime(Time,DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy   HH:mm");
    public string Method=>Direct?"Без Корзины":"В Корзину";
    public string Size=>Display.Size(Bytes);
    public string Recovered=>Direct?"≈ "+Display.Size(Allocated):"—";
}

public sealed partial class Storage
{
    string Ledger=>Path.Combine(data,"cleanup.jsonl");
    internal void LogCleanup(string scope,bool direct,int count,long bytes,long allocated)
    {
        if(count==0)return;
        var item=new CleanupEvent(DateTime.UtcNow.Ticks,Path.GetPathRoot(scope)!,direct,count,bytes,allocated);
        try { File.AppendAllText(Ledger,JsonSerializer.Serialize(item)+"\n"); }
        catch(Exception ex) when(AccessError(ex))
        { System.Windows.MessageBox.Show("Операция завершена, но журнал недоступен. "+ex.Message,"Diskly"); }
    }
    internal List<CleanupEvent> LedgerFor(string drive)
    {
        List<CleanupEvent> list=[];
        if(File.Exists(Ledger))
            foreach(var line in File.ReadLines(Ledger))
            {
                try
                {
                    if(JsonSerializer.Deserialize<CleanupEvent>(line) is {} e && string.Equals(e.Drive,drive,StringComparison.OrdinalIgnoreCase)
                        && e.Time>=0 && e.Time<=DateTime.MaxValue.Ticks && e.Allocated>=0 && e.Bytes>=0)list.Add(e);
                }
                catch(JsonException){}
            }
        list.Reverse();
        return list;
    }
}

internal record SpaceTrend(long? Daily,int? Days)
{
    internal static SpaceTrend Estimate(List<Snapshot> points)
    {
        if(points.Count<3 || points[^1].UtcTicks-points[0].UtcTicks<TimeSpan.TicksPerDay)
            return new(null,null);
        // Fit free bytes against elapsed days. Grouped bursts of scans get one vote per hour.
        var samples=points.GroupBy(p=>p.UtcTicks/TimeSpan.TicksPerHour).Select(g=>g.Last())
            .Select(p=>(X:(p.UtcTicks-points[0].UtcTicks)/(double)TimeSpan.TicksPerDay,Y:(double)p.Free!.Value)).ToArray();
        if(samples.Length<3)return new(null,null);
        var x=samples.Average(p=>p.X);
        var y=samples.Average(p=>p.Y);
        var rate=(long)Math.Round(-samples.Sum(p=>(p.X-x)*(p.Y-y))/samples.Sum(p=>(p.X-x)*(p.X-x)));
        return new(rate,rate<=0?null:(int)Math.Min(int.MaxValue,Math.Ceiling(points[^1].Free!.Value/(double)rate)));
    }
}

internal record Movement(string App,long Bytes,double Share)
{
    public string Delta=>Display.Delta(Bytes);
    public bool Growth=>Bytes>0;
}

public sealed partial class Results
{
    readonly Dictionary<string,long> bySource=new(StringComparer.OrdinalIgnoreCase);
    static readonly (string Key,string Name)[] Sources=[
        (@"\NVIDIA","NVIDIA"),(@"\Visual Studio","Visual Studio"),(@"\Microsoft Visual Studio","Visual Studio"),
        (@"\.nuget\","NuGet"),(@"\NuGet\","NuGet"),(@"\Telegram Desktop\","Telegram"),
        (@"\CapCut\","CapCut"),(@"\Google\Chrome\","Google Chrome"),(@"\Adobe\","Adobe"),
        (@"\SteamApps\","Steam"),(@"\Epic Games\","Epic Games"),(@"\XboxGames\","Xbox"),
        (@"\Discord\","Discord"),(@"\Microsoft\Edge\","Microsoft Edge"),(@"\Windows\","Windows"),
        (@"\DaVinci Resolve\","DaVinci Resolve"),(@"\$Recycle.Bin\","Корзина")];

    internal void AttributeChange(string full,long delta)
    {
        string? name=null;
        foreach(var (key,label) in Sources)
            if(full.Contains(key,StringComparison.OrdinalIgnoreCase)){name=label;break;}
        if(name==null)
        {
            foreach(var part in new[]{@"\AppData\Local\",@"\AppData\Roaming\",@"\Program Files\",@"\Program Files (x86)\",@"\ProgramData\"})
            {
                var i=full.IndexOf(part,StringComparison.OrdinalIgnoreCase);
                if(i<0)continue;
                int start=i+part.Length,end=full.IndexOf('\\',start);
                if(end>start){name=full[start..end]; break;}
            }
        }
        name??=FileRules.Category(full);
        bySource[name]=bySource.GetValueOrDefault(name)+delta;
    }
    internal List<Movement> SourcesBySize()
    {
        var items=bySource.Where(p=>p.Value!=0).OrderByDescending(p=>Math.Abs(p.Value)).ToList();
        double max=items.Count==0?1:Math.Abs(items[0].Value);
        return items.Select(p=>new Movement(p.Key,p.Value,Math.Abs(p.Value)*100/max)).ToList();
    }
}
