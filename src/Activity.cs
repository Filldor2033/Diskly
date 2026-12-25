using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Diskly;

internal record Counter(int Id,string Name,long Started,ulong Written);
internal record WriterRate(int Id,string Name,long Speed,long Total,double Share)
{
    public string Rate=>Display.Size(Speed)+"/с";
    public string Sum=>Display.Size(Total);
    public string Caption=>Name+"   ·   "+Id;
}
internal sealed class IoMeter
{
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounts { public ulong Reads,Writes,Other,ReadBytes,WriteBytes,OtherBytes; }
    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint rights,bool inherit,int id);
    [DllImport("kernel32.dll")]
    static extern bool GetProcessIoCounters(SafeProcessHandle handle,out IoCounts counters);
    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(SafeProcessHandle handle,out long creation,out long exit,out long kernel,out long user);
    internal static List<Counter> Sample()=>Read(Process.GetProcesses());
    internal static List<Counter> Read(IEnumerable<Process> processes)
    {
        List<Counter> list=[];
        foreach(var p in processes)
        {
            using(p)
            {
                try
                {
                    using var h=OpenProcess(0x1000,false,p.Id);
                    if(!h.IsInvalid&&GetProcessTimes(h,out long start,out _,out _,out _)&&GetProcessIoCounters(h,out var io))
                        list.Add(new(p.Id,p.ProcessName,start,io.WriteBytes));
                }
                catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException){}
            }
        }
        return list;
    }
    readonly Dictionary<(int,long),(ulong Last,long Total)> previous=[];
    double? at;
    internal List<WriterRate> Update(List<Counter> samples,double seconds)
    {
        double elapsed=seconds-(at??seconds);
        at=seconds;
        List<WriterRate> rows=[];
        var live=new HashSet<(int,long)>();
        foreach(var sample in samples)
        {
            var key=(sample.Id,sample.Started);
            if(!live.Add(key))continue;
            if(elapsed>0&&previous.TryGetValue(key,out var old)&&sample.Written>=old.Last)
            {
                var delta=(long)(sample.Written-old.Last);
                previous[key]=(sample.Written,old.Total+delta);
                if(delta>0)rows.Add(new(sample.Id,sample.Name,(long)Math.Round(delta/elapsed),old.Total+delta,0));
            }
            else previous[key]=(sample.Written,0);
        }
        foreach(var key in previous.Keys.Where(k=>!live.Contains(k)).ToArray())previous.Remove(key);
        long peak=Math.Max(1,rows.Select(x=>x.Speed).DefaultIfEmpty().Max());
        return rows.OrderByDescending(r=>r.Speed).Select(r=>r with{Share=r.Speed*100d/peak}).ToList();
    }
}

public partial class MainWindow
{
    readonly DispatcherTimer meterClock=new(){Interval=TimeSpan.FromSeconds(2)};
    IoMeter? meter;
    bool sampling;
    internal Func<List<Counter>> SampleIo {get;init;}=IoMeter.Sample;
    internal long GrowthLimit=>GrowthThreshold.SelectedIndex switch{0=>100L<<20,1=>500L<<20,3=>5L<<30,4=>10L<<30,_=>1L<<30};
    void InitMeter()
    {
        meterClock.Tick+=(_,_)=>TickMeter();
        ActivityPanel.IsVisibleChanged+=(_,_)=>SyncMeter();
        StateChanged+=(_,_)=>SyncMeter();
        Closed+=(_,_)=>meterClock.Stop();
    }
    void SyncMeter()
    {
        if(!ActivityPanel.IsVisible||WindowState==WindowState.Minimized||closing)
        {meterClock.Stop();meter=null;Writers.ItemsSource=null;return;}
        if(meter!=null)return;
        meter=new();
        MeterSummary.Text="Собираем первое измерение…";
        meterClock.Start();
        TickMeter();
    }
    async void TickMeter()
    {
        if(meter is not {} current||sampling)return;
        sampling=true;
        try
        {
            var snapshot=await Task.Run(SampleIo);
            if(current!=meter||closing)return;
            var rows=current.Update(snapshot,Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency);
            Writers.ItemsSource=rows;
            MeterSummary.Text=rows.Count==0?"Пока нет данных о записи   ·   Обновление каждые 2 с":
                Display.Size(rows.Sum(x=>x.Speed))+"/с   ·   Активных процессов "+rows.Count;
        }
        catch(Exception ex){if(current==meter)MeterSummary.Text=ex.Message;}
        finally{sampling=false;}
    }
    async Task LoadGrowth(Snapshot s,CancellationToken token)
    {
        GrowthRows.ItemsSource=null;
        var prev=history.FirstOrDefault(x=>x.Id<s.Id&&x.SameScope(s.Root));
        if(prev==null){GrowthLabel.Text="Для этой области нужен второй снимок.";return;}
        GrowthLabel.Text="Сравниваем снимки…";
        var changes=await Task.Run(()=>store.Read(s,prev,false,token).Growth(1),token);
        token.ThrowIfCancellationRequested();
        GrowthRows.ItemsSource=changes;
        GrowthLabel.Text=changes.Count==0?"Рост не обнаружен":$"Снимки #{prev.Id} → #{s.Id}   ·   Без вложенных папок";
    }
}
