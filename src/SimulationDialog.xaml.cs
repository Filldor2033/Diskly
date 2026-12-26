using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Diskly;

internal record MarkSet(string Name,string[] Paths);
internal record SpacePlan(string Name,DiskFile[] Valid,long Gain,int Skipped,int LinkPaths,int Unknown,bool Current)
{
    public Visibility Removable=>Current?Visibility.Collapsed:Visibility.Visible;
    public string Caption=>$"{Display.Count(Valid.Length)} шт.   ·   до {Display.Size(Gain)}";
    public long After(long free,long capacity,bool bin)=>bin?free:free+Math.Min(Gain,Math.Max(0,capacity-free));
    internal MarkSet Save(string name)=>new(name,Valid.Select(f=>f.Relative).ToArray());
}
internal static class Simulation
{
    internal static bool Need(string game,string reserve,out long bytes)
    {
        bytes=0;
        bool Amount(string s,out decimal value)=>decimal.TryParse(s.Trim().Replace(',','.'),
            NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out value) && value>=0 && value<=1000000000;
        if(!Amount(game,out var g)||!Amount(reserve,out var r)||g<=0)return false;
        bytes=(long)decimal.Ceiling((g+r)*(1L<<30));
        return true;
    }

    // Each distinct path is checked once per preview, even when plans overlap.
    internal static List<SpacePlan> Evaluate(Snapshot snap,List<DiskFile> catalog,List<MarkSet> sets,
        HashSet<string> guards,IProgress<string> progress,CancellationToken token)
    {
        var needed=sets.SelectMany(s=>s.Paths).ToHashSet(StringComparer.Ordinal);
        var matches=new Dictionary<string,(DiskFile File,Inspection.Footprint? Space)>(StringComparer.Ordinal);
        var timer=System.Diagnostics.Stopwatch.StartNew();
        int inspected=0;
        foreach(var file in catalog)
        {
            token.ThrowIfCancellationRequested();
            if(!needed.Contains(file.Relative))continue;
            if(timer.ElapsedMilliseconds>130)
            {
                progress.Report($"Проверено {Display.Count(inspected)} из {Display.Count(needed.Count)}");
                timer.Restart();
            }
            inspected++;
            try
            {
                if(Storage.Protected(guards,file.Full(snap)))continue;
                var target=file.Inspect(snap);
                matches.Add(file.Relative,(file,Inspection.Measure(target.FullPath)));
            }
            catch(Exception e) when(Storage.AccessError(e)||e is ArgumentException or NotSupportedException) {}
        }
        List<SpacePlan> result=[];
        foreach(var set in sets)
        {
            List<DiskFile> valid=[];
            long gain=0;
            int links=0,unknown=0;
            var grouped=new Dictionary<Inspection.Footprint,int>();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(string path in set.Paths)
            {
                token.ThrowIfCancellationRequested();
                if(!seen.Add(path)||!matches.TryGetValue(path,out var hit))continue;
                valid.Add(hit.File);
                if(hit.Space is not {} space){unknown++;continue;}
                if(space.Links==1)gain+=space.Bytes;
                else
                {
                    links++;
                    grouped[space]=grouped.GetValueOrDefault(space)+1;
                }
            }
            foreach(var pair in grouped)
                if(pair.Key.Links==pair.Value && pair.Key.Index!=0)gain+=pair.Key.Bytes;
            result.Add(new(set.Name,valid.ToArray(),gain,set.Paths.Length-valid.Count,links,unknown,result.Count==0));
        }
        return result;
    }
}

public partial class SimulationDialog:Window
{
    readonly List<MarkSet> saved;
    readonly List<SpacePlan> plans;
    readonly long free,capacity;
    internal SpacePlan? Choice=>Plans.SelectedItem as SpacePlan;
    internal SimulationDialog(List<MarkSet> saved,List<SpacePlan> plans,long free,long capacity,string scope)
    {
        this.saved=saved;this.plans=plans;this.free=free;this.capacity=capacity;
        InitializeComponent();
        ScopeLabel.Text=scope+"    ·    Предпросмотр без удаления файлов";
        BeforeSpace.Text=Display.Size(free);
        Plans.ItemsSource=plans;
        Plans.SelectedIndex=0;
        NewName();
    }
    void NewName()
    {
        int i=1;
        while(plans.Any(p=>p.Name=="Сценарий "+i))i++;
        PlanName.Text="Сценарий "+i;
        AddPlan.IsEnabled=plans[0].Valid.Length>0;
    }
    void MoveWindow(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(e.LeftButton==System.Windows.Input.MouseButtonState.Pressed && e.OriginalSource is TextBlock)DragMove();
    }
    void ChoosePlan(object sender,SelectionChangedEventArgs e)=>UpdatePreview();
    void ChangeBin(object sender,RoutedEventArgs e)=>UpdatePreview();
    void Typed(object sender,TextChangedEventArgs e)=>UpdatePreview();
    void UpdatePreview()
    {
        if(Problem==null||Choice is not {} plan)return;
        Problem.Text="";
        bool bin=BinOnly.IsChecked==true;
        long after=plan.After(free,capacity,bin);
        AfterSpace.Text=Display.Size(after);
        Gain.Text=Display.Size(after-free);
        CurrentBar.RenderTransform=new System.Windows.Media.ScaleTransform((double)free/capacity,1);
        FreedBar.RenderTransform=new System.Windows.Media.ScaleTransform((double)after/capacity,1);
        BinNote.Text=bin?"В Корзине файлы продолжают занимать место.":
            "Оценка после удаления выбранных файлов из Корзины. Другие файлы в Корзине не учитываются.";
        PlanNote.Text=$"Доступно файлов: {Display.Count(plan.Valid.Length)}   ·   Пропущено: {plan.Skipped}   ·   Объём неизвестен: {plan.Unknown}\n"+
            $"Путей с жёсткими ссылками: {plan.LinkPaths}. Место учтено один раз при выборе всех ссылок.";
        ApplyChoice.IsEnabled=plan.Valid.Length>0;
        if(!Simulation.Need(GameInput.Text,ReserveInput.Text,out long need))
        {
            GameVerdict.Text="Введите размер больше нуля и неотрицательный запас.";
            GameVerdict.SetResourceReference(TextBlock.ForegroundProperty,"Warm");
            return;
        }
        long delta=after-need;
        GameVerdict.Text=delta>=0?"Хватит. Сверх запаса останется "+Display.Size(delta):"Не хватает "+Display.Size(-delta);
        GameVerdict.SetResourceReference(TextBlock.ForegroundProperty,delta>=0?"Decrease":"Increase");
    }
    void SavePlan(object sender,RoutedEventArgs e)
    {
        string name=PlanName.Text.Trim();
        if(name.Length==0 || plans.Any(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))
        {Problem.Text="Введите новое имя сценария.";return;}
        var current=plans[0];
        if(current.Valid.Length==0)return;
        saved.Add(current.Save(name));
        plans.Add(current with {Name=name,Current=false,Skipped=0});
        Plans.Items.Refresh();
        Plans.SelectedIndex=plans.Count-1;
        Plans.ScrollIntoView(Choice);
        NewName();
    }
    void RemovePlan(object sender,RoutedEventArgs e)
    {
        if(((Button)sender).DataContext is not SpacePlan {Current:false} plan)return;
        int i=plans.IndexOf(plan);
        if(i<=0)return;
        saved.RemoveAt(i-1);plans.RemoveAt(i);
        Plans.Items.Refresh();Plans.SelectedIndex=0;
        NewName();UpdatePreview();
    }
    void Transfer(object sender,RoutedEventArgs e)
    {
        if(Choice is {Valid.Length:>0})DialogResult=true;
    }
}

public partial class MainWindow
{
    readonly Dictionary<(long Id,long Stamp),List<MarkSet>> scenarios=[];
    async void Simulate(object sender,RoutedEventArgs e)
    {
        if(!Cleaning||batchRunning||selected is not {} snap||catalogScope!=snap)return;
        var key=(snap.Id,snap.UtcTicks);
        if(!scenarios.TryGetValue(key,out var saved))scenarios[key]=saved=[];
        List<MarkSet> sets=[new("Текущие галочки",picked.Keys.ToArray()),..saved];
        var files=catalog;
        active?.Cancel();
        using var cts=active=new CancellationTokenSource();
        var token=cts.Token;
        var progress=new Progress<string>(text=>{if(active==cts)Details.Text=text;});
        Lock(true);
        Busy("Рассчитываем сценарии без удаления…",true);
        bool applied=false;
        try
        {
            var (plans,free,size)=await Task.Run(()=>{
                var checks=Simulation.Evaluate(snap,files,sets,store.LoadSet(store.ProtectedPath),progress,token);
                var disk=new DriveInfo(snap.Root);
                return (checks,disk.AvailableFreeSpace,disk.TotalSize);
            },token);
            token.ThrowIfCancellationRequested();
            var dialog=new SimulationDialog(saved,plans,free,size,Display.ShortPath(snap.Root,55)){Owner=this};
            if(dialog.ShowDialog()!=true||dialog.Choice is not {} plan)return;
            guards=new(store.LoadSet(store.ProtectedPath),StringComparer.OrdinalIgnoreCase);
            var allowed=plan.Valid.Where(f=>Blocked(f)==null).ToArray();
            if(allowed.Length==0)throw new IOException("Все файлы защищены или недоступны.");
            picked.Clear();
            foreach(var f in allowed)picked[f.Relative]=f.Bytes;
            SaveMarks();
            applied=true;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closing)Error(ex);}
        finally
        {
            if(active==cts)active=null;
            Lock(false);
            if(!closing)
            {
                Empty.Visibility=Working.Visibility=Visibility.Collapsed;
                CleanupPanel.Visibility=Visibility.Visible;
                UpdateTotals();
                if(applied)
                {
                    if(Tool==4)ResetMode();
                    else SelectedTab.IsChecked=true;
                }
            }
        }
    }
}
