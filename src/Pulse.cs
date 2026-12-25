using System.Windows;
using System.Windows.Controls;

namespace Diskly;

public partial class MainWindow
{
    internal Func<string,string> DiskKind {get;init;}=InstallOption.MediaType;
    List<Snapshot> trend=[];
    List<(Volume Drive,string Media)> media=[];
    CancellationTokenSource? pulseLoad;
    void OpenPulse()
    {
        Heading.Text="Мониторинг";
        if(history.Count==0)
        {
            EmptyState("Нужен первый снимок","Выберите диск или папку в обзоре. Сканирование создаст начальную точку для наблюдения.");
            return;
        }
        configuring=true;
        selected??=history[0];
        StudySnapshot.ItemsSource=history.Select(s=>$"{Display.ShortPath(s.Root,25)}   ·   {s.Caption}").ToList();
        StudySnapshot.Tag=history;
        StudySnapshot.SelectedIndex=history.IndexOf(selected);
        StudySnapshot.Visibility=Visibility.Visible;
        PulsePanel.Visibility=Visibility.Visible;
        configuring=false;
        PickPulse();
    }
    void PickPulse()
    {
        selected=((List<Snapshot>)StudySnapshot.Tag)[StudySnapshot.SelectedIndex];
        root=selected.Root;
        StudySnapshot.ToolTip=root;
        SyncScope();
        ShowPulseTab();
    }
    void PulseTabChanged(object sender,RoutedEventArgs e)
    {
        if(ready&&Pulse.IsChecked==true)ShowPulseTab();
    }
    void RangeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(ready&&Pulse.IsChecked==true)PaintPulse();
    }
    void ChartSize(object sender,SizeChangedEventArgs e)
    {
        if(ready&&Pulse.IsChecked==true)DrawTrend(PulseChart,PulseNote,trend);
    }

    void PaintPulse()
    {
        if(selected is not {} s)return;
        var end=new DateTime(s.UtcTicks,DateTimeKind.Utc);
        long start=(Horizon.SelectedIndex switch{0=>end.AddDays(-7),2=>end.AddYears(-1),_=>end.AddMonths(-1)}).Ticks;
        string drive=Path.GetPathRoot(s.Root)!;
        trend=history.Where(p=>p.Free!=null && p.UtcTicks>=start && p.UtcTicks<=s.UtcTicks && p.Id<=s.Id &&
            drive.Equals(Path.GetPathRoot(p.Root),StringComparison.OrdinalIgnoreCase)).OrderBy(p=>p.UtcTicks).ToList();
        var rate=SpaceTrend.Estimate(trend);
        NowFree.Text=drive[..2]+"   ·   "+(s.Free is long free?"Свободно "+Display.Size(free):"Свободное место неизвестно");
        Daily.Text=rate.Daily is long n ? n<0?"Возврат "+Display.Size(-n):Display.Size(n):"—";
        Forecast.Text=rate.Days is int days ? days>3650?"> 10 лет":$"≈ {days} дн." : rate.Daily!=null?"Не убывает":"—";
        PredictNote.Text=rate.Daily==null?"Нужны замеры в три разных часа за период от суток.":"Оценка от даты снимка, если расход останется прежним.";
        DrawTrend(PulseChart,PulseNote,trend);
    }

    async void ShowPulseTab()
    {
        pulseLoad?.Cancel();
        if(selected is not {} s)return;
        using var cts=pulseLoad=new CancellationTokenSource();
        var token=cts.Token;
        Horizon.Visibility=Flow.Visibility=Show(FlowTab.IsChecked==true);
        ActivityPanel.Visibility=Show(ActivityTab.IsChecked==true);
        LibraryPanel.Visibility=Show(LibraryTab.IsChecked==true);
        Journal.Visibility=Show(JournalTab.IsChecked==true);
        UpdateWatch();
        try
        {
            if(FlowTab.IsChecked==true)
            {
                PaintPulse();
                SourcesList.ItemsSource=null;
                var prev=history.FirstOrDefault(x=>x.Id<s.Id&&x.SameScope(s.Root));
                GoCompare.Visibility=Show(prev!=null);
                if(prev==null){Compared.Text="Первый снимок этой области. Отсканируйте её ещё раз для сравнения.";return;}
                Compared.Text="Сравниваем с предыдущим снимком…";
                var changes=await Task.Run(()=>store.Read(s,prev,false,token).SourcesBySize(),token);
                if(token.IsCancellationRequested)return;
                SourcesList.ItemsSource=changes;
                Compared.Text=$"Снимки #{prev.Id} → #{s.Id}   ·   "+(changes.Count==0?"Нет изменения по группам":"По путям файлов")+
                    (prev.Missed+prev.Links+s.Missed+s.Links>0?"   ·   Есть пропуски":"");
                Compared.ToolTip=prev.Moment+" → "+s.Moment+"\nЭто оценка по папкам, процесс записи не отслеживается.";
            }
            else if(ActivityTab.IsChecked==true)await LoadGrowth(s,token);
            else if(LibraryTab.IsChecked==true)
            {
                Games.ItemsSource=null;
                GameSummary.Text="Ищем игры в снимке…";
                LibraryHint.Text="Steam, Epic Games, Xbox, Battle.net";
                var available=volumes;
                media=available.Select(d=>(d,"—")).ToList();
                CalculateGame();
                var disks=await Task.Run(()=>available.Select(d=>(d,DiskKind(d.Root))).ToList(),token);
                if(token.IsCancellationRequested)return;
                media=disks;
                CalculateGame();
                var games=await Task.Run(()=>store.Library(s,token),token);
                if(token.IsCancellationRequested)return;
                Games.ItemsSource=games;
                GameSummary.Text=games.Count==0?"Игровые папки не найдены":$"Игры и дополнения   ·   {Display.Size(games.Sum(g=>g.Bytes))}";
                LibraryHint.Text=games.Count==0?"Выберите снимок диска или папки с библиотекой Steam, Epic Games, Xbox или Battle.net.":
                    "Размеры по папкам без повторного учёта. Последний запуск — из доступных манифестов Steam."+
                    (s.Missed+s.Links>0?" Есть пропуски.":"");
            }
            else
            {
                string disk=Path.GetPathRoot(s.Root)!;
                var ledger=store.LedgerFor(disk);
                LedgerList.ItemsSource=ledger;
                CleanStats.Text=disk[..2]+"   ·   "+(ledger.Count==0?"Пока нет операций":
                    "Освобождено ≈ "+Display.Size(ledger.Sum(x=>x.Allocated))+"   ·   Отправлено в Корзину "+Display.Size(ledger.Where(x=>!x.Direct).Sum(x=>x.Bytes)));
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!token.IsCancellationRequested)EmptyState("Не удалось загрузить данные",ex.Message);}
        finally{if(pulseLoad==cts)pulseLoad=null;}
    }
    void PulseDetails(object sender,RoutedEventArgs e)
    {
        configuring=true;
        FileView.IsChecked=true;
        Filter.SelectedIndex=0;
        configuring=false;
        Compare.IsChecked=true;
    }
    void ResizeGame(object sender,TextChangedEventArgs e)
    {
        if(ready)CalculateGame();
    }
    static bool Gigabytes(string text,out long value)
    {
        value=0;
        if(!decimal.TryParse(text.Trim().Replace(',','.'),System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture,out var gb)||gb>10000000)return false;
        value=(long)Math.Ceiling(gb*(1L<<30));
        return true;
    }
    void CalculateGame()
    {
        if(!Gigabytes(GameSize.Text,out long size)||size==0||!Gigabytes(Reserve.Text,out long reserve))
        {Best.Text="Проверьте размер и запас в ГБ.";Options.ItemsSource=null;return;}
        var options=InstallOption.Rank(media,size);
        Options.ItemsSource=options;
        var pick=options.FirstOrDefault(x=>x.Remaining>=reserve);
        Best.Text=pick==null?"С таким запасом места нет.":"Подходит "+pick.Disk.Root[..2]+"   ·   "+pick.Result;
    }
}
