using System.Windows;
using System.Windows.Threading;
using Forms=System.Windows.Forms;

namespace Diskly;

public partial class MainWindow
{
    readonly DispatcherTimer watchTimer=new(){Interval=TimeSpan.FromSeconds(30)};
    string? watchRoot;
    long limit;
    TimeSpan interval;
    DateTime due;
    bool warned;
    CancellationTokenSource? watchScan;
    Forms.NotifyIcon? tray;
    System.Drawing.Icon? trayIcon;
    string watchMessage="";
    bool growthAlert;
    List<Snapshot>? incoming;
    internal bool Monitoring=>watchRoot!=null;

    void StopFeed()
    {
        var old=store.SessionFeed;
        store.SessionFeed=null;
        (old as IDisposable)?.Dispose();
    }
    void InitializeWatch()
    {
        watchTimer.Tick+=async (_,_)=>await WatchTick();
        Closed+=(_,_)=>{StopFeed();watchTimer.Stop();tray?.Dispose();trayIcon?.Dispose();};
    }
    void UpdateWatch()
    {
        ToggleWatch.Content=Monitoring?"Остановить":"Начать мониторинг";
        WatchSettings.IsEnabled=!Monitoring;
        ToggleWatch.IsEnabled=Monitoring||watchScan==null;
        WatchInfo.Text=Monitoring ?
            $"{Display.ShortPath(watchRoot!,33)}    ·    "+(watchScan!=null?"Идёт сканирование…":$"Следующий снимок {due.ToLocalTime():dd.MM в HH:mm}")+
            (watchMessage==""?"":"    ·    "+watchMessage)
            : watchScan!=null?"Останавливаем…":watchMessage!=""?watchMessage:
              "Мониторинг выключен. Снимки по расписанию создаются, пока Diskly открыт, в том числе в трее.";
    }
    void WatchClick(object sender,RoutedEventArgs e)
    {
        if(Monitoring)
        {
            watchTimer.Stop();StopFeed();watchRoot=null;watchMessage="";watchScan?.Cancel();UpdateWatch();return;
        }
        if(selected==null||watchScan!=null)return;
        if(!Gigabytes(LimitGB.Text,out limit)||limit==0)
        {WatchInfo.Text="Введите положительный порог в ГБ.";return;}
        interval=TimeSpan.FromMinutes(Frequency.SelectedIndex switch{0=>15,1=>60,2=>360,_=>1440});
        watchRoot=selected.Root;
        if(store.Journal!=null)store.SessionFeed=FolderFeed.Start(watchRoot);
        warned=false;
        due=DateTime.UtcNow+interval;
        watchMessage="";
        UpdateWatch();
        watchTimer.Start();
        CheckSpace(volumes);
    }
    void CheckSpace(List<Volume> current)
    {
        if(watchRoot==null)return;
        var disk=current.FirstOrDefault(d=>d.Root.Equals(Path.GetPathRoot(watchRoot),StringComparison.OrdinalIgnoreCase));
        if(disk==null){watchMessage="Диск недоступен";UpdateWatch();return;}
        if(watchMessage=="Диск недоступен")watchMessage="";
        if(!warned&&disk.Free<=limit)
        {
            watchMessage="Свободно "+disk.Available;
            Alert("Мало места на "+disk.Root[..2],watchMessage+". Порог "+Display.Size(limit));
        }
        if(warned&&disk.Free>limit)watchMessage="";
        warned=disk.Free<=limit;
        UpdateWatch();
    }
    void AcceptIncoming()
    {
        if(incoming==null)return;
        history=incoming;
        incoming=null;
        HistoryList.ItemsSource=history;
    }
    internal async Task WatchTick(bool force=false)
    {
        if(watchRoot is not {} path || closing||watchScan!=null || !Navigation.IsEnabled||!IsEnabled)return;
        using var cts=watchScan=new();
        var token=cts.Token;
        try
        {
            var current=await Task.Run(getDrives,token);
            token.ThrowIfCancellationRequested();
            CheckSpace(current);
            if(!force&&DateTime.UtcNow<due)return;
            if(!Navigation.IsEnabled||!IsEnabled||scanning||maintaining||batchRunning)return;
            due=DateTime.UtcNow+interval;
            Budget.IsEnabled=Refresh.IsEnabled=Optimize.IsEnabled=ScanButton.IsEnabled=false;
            UpdateWatch();
            var progress=new Progress<ScanProgress>(p=>{
                if(watchScan==cts&&Monitoring)WatchInfo.Text=$"{Display.ShortPath(path,32)}   ·   Сканирование   ·   {Display.Count(p.Files)} файлов   ·   {Display.Size(p.Bytes)}";
            });
            long threshold=GrowthLimit;
            var (rows,summary,spike)=await Task.Run(()=>
            {
                var id=store.Scan(path,progress,token);
                var list=store.History();
                var latest=list.Single(s=>s.Id==id);
                var old=list.FirstOrDefault(s=>s.Id<id&&s.SameScope(path));
                if(old==null)return(list,"Сохранён первый снимок.",false);
                var comparison=store.Read(latest,old,false,token);
                var growth=comparison.Growth(threshold);
                var movements=comparison.SourcesBySize();
                var leaders=movements.Where(m=>m.Bytes>0).Take(3).Select(m=>m.App+" "+m.Delta);
                string delta=latest.Free-old.Free is long n?"Свободное место на диске "+Display.Delta(n):"Файлы "+Display.Delta(latest.Bytes-old.Bytes);
                string detail=growth.Count==0?string.Join("   ·   ",leaders):
                    string.Join("\n",growth.Take(3).Select(g=>Display.ShortPath(g.App,46)+" "+g.Delta));
                return(list,delta+"\n"+detail,growth.Count>0);
            },token);
            token.ThrowIfCancellationRequested();
            due=DateTime.UtcNow+interval;
            incoming=rows;
            watchMessage=(spike?"Резкий рост папок   ·   ":"")+summary.Split('\n')[0];
            volumes=current;
            startIndex=Math.Max(0,SelectedDisk);PopulateDrives();
            if(Pulse.IsChecked==true&&Navigation.IsEnabled)
            {
                AcceptIncoming();
                if(selected?.SameScope(path)==true)selected=history.First(s=>s.SameScope(path));
                OpenPulse();
            }
            else if(Log.IsChecked==true&&Navigation.IsEnabled){AcceptIncoming();PrepareHistory();}
            Alert((spike?"Резкий рост папок · ":"Новый снимок · ")+Display.ShortPath(path,32),summary);
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!closing&&Monitoring)
            {
                watchMessage="Ошибка мониторинга. "+ex.Message;
                due=DateTime.UtcNow+interval;
                Alert("Снимок не завершён",ex.Message);
            }
        }
        finally
        {
            watchScan=null;
            if(closing){if(!scanning&&!maintaining&&!batchRunning)Close();}
            else
            {
                Budget.IsEnabled=true;
                if(Navigation.IsEnabled){Refresh.IsEnabled=Optimize.IsEnabled=true;SyncScope();}
                UpdateWatch();
            }
        }
    }

    void EnsureTray()
    {
        if(tray!=null)return;
        trayIcon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)??System.Drawing.SystemIcons.Application;
        tray=new Forms.NotifyIcon{Icon=trayIcon,Text="Diskly · открыть окно",Visible=true};
        tray.MouseClick+=(_,e)=>{if(e.Button==Forms.MouseButtons.Left)RestoreWindow();};
        tray.BalloonTipClicked+=(_,_)=>
        {
            RestoreWindow();
            if(!Navigation.IsEnabled)return;
            AcceptIncoming();
            selected=history.FirstOrDefault(s=>s.SameScope(watchRoot??root))??selected;
            if(growthAlert)ActivityTab.IsChecked=true;else FlowTab.IsChecked=true;
            if(Pulse.IsChecked==true)OpenPulse();else Pulse.IsChecked=true;
        };
    }
    void RestoreWindow()
    {
        Show();
        if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
        Activate();
    }
    internal Action<string,string>? Notify {get;init;}
    void Alert(string title,string text)
    {
        growthAlert=title.StartsWith("Резкий рост",StringComparison.Ordinal);
        if(Notify!=null){Notify(title,text);return;}
        try
        {
            EnsureTray();
            tray!.ShowBalloonTip(7000,title.Length>60?title[..60]:title,text.Length>240?text[..240]:text,Forms.ToolTipIcon.Info);
        }
        catch(Exception){if(!IsVisible)RestoreWindow();}
    }
    void HideToTray(object sender,RoutedEventArgs e)
    {
        try{EnsureTray();Hide();}
        catch(Exception ex){Error(ex);}
    }
}
