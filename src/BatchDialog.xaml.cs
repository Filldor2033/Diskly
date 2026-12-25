using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Diskly;

internal record PlanLine(DiskFile File,string FullPath,RecycleTarget? Target,long? Allocated,string Note);
internal static class Batch
{
    internal static List<PlanLine> Check(Snapshot snap,IEnumerable<DiskFile> chosen,HashSet<string> guards,IProgress<string> progress,CancellationToken token)
    {
        List<PlanLine> plan=[];
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in chosen)
        {
            token.ThrowIfCancellationRequested();
            string path=f.Full(snap);
            if(!seen.Add(path))throw new IOException("Повторяющийся путь в снимке. Сканируйте снова.");
            try
            {
                if(Storage.Protected(guards,path))throw new IOException("Папка под защитой.");
                var target=f.Inspect(snap);
                long? actual=Inspection.Allocated(path);
                plan.Add(new(f,path,target,actual,f.Size+(actual==null?"  ·  Ссылка или объём неизвестен. Исключено из оценки.":"")));
            }
            catch(Exception e) when(Storage.AccessError(e)||e is ArgumentException or NotSupportedException)
            {plan.Add(new(f,path,null,null,"Пропуск  ·  "+e.Message));}
            if(timer.ElapsedMilliseconds>120){progress.Report($"Проверено {Display.Count(plan.Count)}");timer.Restart();}
        }
        return plan;
    }

    internal static List<(string Path,string? Error)> Run(Storage store,List<PlanLine> plan,bool permanent,IntPtr owner,
        IProgress<string> progress,CancellationToken token)
    {
        List<(string,string?)> result=[];
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var guards=store.LoadSet(store.ProtectedPath);
        foreach(var line in plan)
        {
            if(token.IsCancellationRequested)break;
            if(line.Target is not {} target)continue;
            try
            {
                if(Storage.Protected(guards,target.FullPath))throw new IOException("Папка защищена.");
                target.Recheck();
                if(permanent)File.Delete(target.FullPath);
                else RecycleBin.Send(target,owner);
                result.Add((line.File.Relative,null));
            }
            catch(Exception ex){result.Add((line.File.Relative,ex.Message));}
            if(timer.ElapsedMilliseconds>=125)
            {
                progress.Report($"Обработано {Display.Count(result.Count)}    ·    {line.File.Name}");
                timer.Restart();
            }
        }
        return result;
    }
}

public partial class BatchDialog:Window
{
    readonly bool enabled;
    internal bool Direct=>Permanent.IsChecked==true;
    internal BatchDialog(List<PlanLine> plan)
    {
        InitializeComponent();
        var valid=plan.Where(p=>p.Target!=null).ToList();
        enabled=valid.Count>0;
        Plan.ItemsSource=plan.OrderBy(p=>p.Target!=null).ToList();
        Stats.Text=$"Доступно {Display.Count(valid.Count)}   ·   {Display.Size(valid.Sum(x=>x.File.Bytes))}   ·   Пропущено {plan.Count-valid.Count}";
        Estimate.Text=$"Оценка на диске после удаления — {Display.Size(valid.Sum(x=>x.Allocated??0))}. Жёсткие ссылки исключены из оценки. Проверьте синхронизацию с облаком.";
        Permanent.IsEnabled=enabled;
        SetMode();Loaded+=(_,_)=>Reject.Focus();
    }
    void ChangeMode(object sender,RoutedEventArgs e)=>SetMode();
    void SetMode()
    {
        Word.Clear();
        Word.Visibility=Direct?Visibility.Visible:Visibility.Collapsed;
        Message.Text=Direct?"Восстановить через Корзину не получится. Введите УДАЛИТЬ, чтобы подтвердить окончательное удаление этих файлов.":
            "Место освободится после очистки Корзины. Если Windows не сможет поместить туда файл, Diskly пропустит его.";
        Accept.Content=Direct?"Удалить навсегда":"В Корзину";
        Accept.SetResourceReference(BackgroundProperty,Direct?"Danger":"Blue");
        Accept.SetResourceReference(ForegroundProperty,Direct?"Ink":"OnAccent");
        Accept.IsEnabled=enabled&&!Direct;
        if(Direct)Word.Focus();
    }
    void Typed(object sender,TextChangedEventArgs e)=>Accept.IsEnabled=enabled&&(!Direct||Word.Text=="УДАЛИТЬ");
    void Confirm(object sender,RoutedEventArgs e)
    {
        if(enabled&&(!Direct||Word.Text=="УДАЛИТЬ"))DialogResult=true;
    }
}

public partial class MainWindow
{
    async void PrepareBatch(object sender,RoutedEventArgs e)
    {
        if(batchRunning||selected is not {} snap||picked.Count==0)return;
        var chosen=catalog.Where(f=>picked.TryGetValue(f.Relative,out long size)&&size==f.Bytes).ToList();
        if(chosen.Count!=picked.Count){Error(new IOException("Выбор устарел. Обновите снимок."));return;}
        active?.Cancel();
        using var cts=active=new CancellationTokenSource();
        var token=cts.Token;
        batchRunning=true;Lock(true);
        var progress=new Progress<string>(text=>{if(active==cts)Details.Text=text;});
        Busy("Проверяем файлы на диске…",true);
        try
        {
            var plan=await Task.Run(()=>Batch.Check(snap,chosen,store.LoadSet(store.ProtectedPath),progress,token));
            token.ThrowIfCancellationRequested();
            var dialog=new BatchDialog(plan){Owner=this};
            if(dialog.ShowDialog()!=true)return;
            token.ThrowIfCancellationRequested();
            bool direct=dialog.Direct;
            Busy(direct?"Удаляем файлы…":"Перемещаем в Корзину…",true);
            var handle=new WindowInteropHelper(this).Handle;
            var completion=new TaskCompletionSource<List<(string Path,string? Error)>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker=new Thread(()=>
            {
                try {completion.SetResult(Batch.Run(store,plan,direct,handle,progress,token));}
                catch(Exception ex){completion.SetException(ex);}
            }){IsBackground=true};
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            var completed=await completion.Task;
            var success=completed.Where(r=>r.Error==null).ToList();
            foreach(var item in success){picked.Remove(item.Path);gone.Add(item.Path);}
            var done=success.Select(x=>x.Path).ToHashSet(StringComparer.Ordinal);
            var sent=plan.Where(x=>done.Contains(x.File.Relative)).ToList();
            store.LogCleanup(snap.Root,direct,sent.Count,sent.Sum(x=>x.File.Bytes),sent.Sum(x=>x.Allocated??0));
            copies=null;
            SaveMarks();
            string note=$"{(direct?"Удалено":"В Корзине")} · {success.Count} из {plan.Count}. Остальные файлы остаются отмеченными.\nСнимок хранит прежние размеры. Повторите сканирование для обновления.";
            var errors=completed.Where(r=>r.Error!=null).Take(4).Select(r=>r.Path+" — "+r.Error);
            MessageBox.Show(this,note+"\n"+string.Join("\n",errors),"Diskly · Итог очистки");
        }
        catch(OperationCanceledException){}
        catch(Exception ex){Error(ex);}
        finally
        {
            batchRunning=false;active=null;Lock(false);Empty.Visibility=Working.Visibility=Visibility.Collapsed;
            CleanupPanel.Visibility=Visibility.Visible;
            if(Tool==3&&copies==null)buckets=[];
            if(Tool==4)BuildSelection();
            FilterGroups();UpdateTotals();
        }
    }
}
