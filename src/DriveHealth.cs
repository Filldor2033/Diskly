using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Diskly;

internal record DiskVitals(int Number,string Name,string Volumes,string Bus,long Size,int State,
    int? Temp,int? Wear,long? Hours,long? ReadErrors,long? WriteErrors,string? Kind=null,
    long? Starts=null,long? StartsMax=null,long? Parks=null,long? ParksMax=null,int? MaxTemp=null,
    bool Denied=false,long? MediaErrors=null,int Critical=0,
    bool? PredictFailure=null,long? Reallocated=null,long? Pending=null,long? Uncorrectable=null)
{
    public string Label => $"Диск {Number}   ·   {Name}   {Volumes}";
    public override string ToString()=>Label;
    public string Media=>Kind is "HDD" or "SSD" ? Kind : "Диск";
    public bool Mechanical=>Kind=="HDD" || (Kind!="SSD" && (Parks>0 || Starts>0));
    public int? Used=>Wear is >=0 and <255 ? Wear : null;
    static double? Ratio(long? n,long? max)=>max is >0 and <uint.MaxValue && n is >=0 and <uint.MaxValue ? 100d*n/max : null;
    public static string Cycles(long? n,long? max)=>Ratio(n,max) is double ratio ?
        $"{n:N0} из {max:N0}  ({ratio:0.#} %)" : n is >=0 and <uint.MaxValue ? $"{n:N0}" : "—";
    double? StartUse=>Ratio(Starts,StartsMax);
    double? ParkUse=>Ratio(Parks,ParksMax);
    public string Grade
    {
        get
        {
            if(State==2 || PredictFailure==true)return "Плохо";
            if(Alert(null)!=null)return "Внимание";
            if(State!=0 || !HasValues)return "Мало данных";
            bool known=Mechanical ? StartUse<50 && ParkUse<50 : Used<50;
            return known && (MediaErrors==0 || (ReadErrors==0 && WriteErrors==0)) && Temp is >0 and <255 ? "Отлично" : "Хорошо";
        }
    }
    public bool HasValues=>PredictFailure!=null || Used!=null || Hours!=null || Parks!=null || Starts!=null ||
        ReadErrors!=null || WriteErrors!=null || MediaErrors!=null;
    public string? Alert(DiskVitals? last)
    {
        List<string> messages=[];
        if(State is 1 or 2) messages.Add("Драйвер сообщает о проблеме с накопителем");
        if(PredictFailure==true)messages.Add("SMART предупреждает о возможном отказе");
        if(Pending>0 || Uncorrectable>0)messages.Add("Есть нестабильные или неисправимые секторы");
        if(Reallocated>0)messages.Add("Обнаружены переназначенные секторы");
        if(Critical!=0)messages.Add("Критическое предупреждение NVMe");
        if(MediaErrors>0)messages.Add("Ошибки целостности данных NVMe");
        if(Temp is >0 and <255 && MaxTemp is >0 and <255 && Temp>=MaxTemp)messages.Add("Достигнут предел температуры");
        if(Mechanical && StartUse>=90)messages.Add("Использовано ≥ 90 % циклов запуска");
        if(Mechanical && ParkUse>=90)messages.Add("Использовано ≥ 90 % циклов парковки");
        if(Used>=90) messages.Add("Износ достиг 90 % или выше");
        if(ReadErrors>0 || WriteErrors>0) messages.Add("Есть неисправленные ошибки");
        if(last!=null && last.Number==Number && last.Name==Name && last.Size==Size)
        {
            if(ReadErrors>last.ReadErrors || WriteErrors>last.WriteErrors) messages.Add("Число ошибок выросло");
            if(Used>last.Used) messages.Add("Износ увеличился");
        }
        return messages.Count==0?null:string.Join("  ·  ",messages);
    }
}
internal record DiskRate(int Number,long Read,long Write);

internal static class DriveProbe
{
    // One read-only process per visible view. The script never receives a user path.
    internal const string Command = """
        $ErrorActionPreference='Stop'
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        $next=[DateTime]::MinValue
        while ($true) {
          if ([DateTime]::UtcNow -ge $next) {
            $physical=@(Get-PhysicalDisk -ErrorAction SilentlyContinue)
            $disks=@(foreach($d in (Get-Disk | Sort-Object Number)) {
              $matchDisk=@($physical | Where-Object {($_.UniqueId -and $_.UniqueId -eq $d.UniqueId) -or ($_.DeviceId -eq [string]$d.Number -and $_.Size -eq $d.Size -and $_.FriendlyName -eq $d.FriendlyName)})
              $kind=if ($matchDisk.Count -eq 1) {[string]$matchDisk[0].MediaType} else {''}
              $r=$null
              $denied=$false
              try {$r=Get-StorageReliabilityCounter -Disk $d -ErrorAction Stop}
              catch {$denied=$_.FullyQualifiedErrorId -like 'MI RESULT 2,*' -or $_.Exception -is [UnauthorizedAccessException]}
              if (!$r -and !$denied -and $matchDisk.Count -eq 1) {
                try {$r=Get-StorageReliabilityCounter -PhysicalDisk $matchDisk[0] -ErrorAction Stop}
                catch {$denied=$_.FullyQualifiedErrorId -like 'MI RESULT 2,*'}
              }
              $letters=@(Get-Partition -DiskNumber $d.Number -ErrorAction SilentlyContinue | Where-Object DriveLetter | ForEach-Object {"$($_.DriveLetter):"})
              $state=switch ([string]$d.HealthStatus) { 'Healthy' {0} 'Warning' {1} 'Unhealthy' {2} '0' {0} '1' {1} '2' {2} default {5} }
              [pscustomobject]@{Number=$d.Number; Name=$d.FriendlyName; Volumes=($letters -join ' '); Bus=[string]$d.BusType;
                Size=$d.Size; Denied=$denied; State=$state; Kind=$kind; MaxTemp=$r.TemperatureMax
                Starts=$r.StartStopCycleCount; StartsMax=$r.StartStopCycleCountMax; Parks=$r.LoadUnloadCycleCount; ParksMax=$r.LoadUnloadCycleCountMax
                Temp=$r.Temperature; Wear=$r.Wear; Hours=$r.PowerOnHours;
                ReadErrors=$r.ReadErrorsUncorrected; WriteErrors=$r.WriteErrorsUncorrected}
            })
            'D'+(ConvertTo-Json -InputObject $disks -Compress)
            $next=[DateTime]::UtcNow.AddSeconds(60)
          }
          $rates=@(foreach($p in (Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk -ErrorAction SilentlyContinue)) {
            if($p.Name -match '^(\d+)(\s|$)') {
              [pscustomobject]@{Number=[int]$Matches[1]; Read=$p.DiskReadBytesPersec; Write=$p.DiskWriteBytesPersec}
            }
          })
          'R'+(ConvertTo-Json -InputObject $rates -Compress)
          Start-Sleep -Seconds 2
        }
        """;
    static async Task Dispatch(string line,Action<string> update,CancellationToken token)
    {
        if(line.Length<=1 || line[1]!='[')return;
        if(line[0]=='D')
        {
            var disks=JsonSerializer.Deserialize<DiskVitals[]>(line[1..])??[];
            var enriched=await Task.Run(()=>disks.Select(DeviceSensors.Read).ToArray(),token);
            token.ThrowIfCancellationRequested();
            line="D"+JsonSerializer.Serialize(enriched);
        }
        update(line);
    }

    // Only the fixed sensor query runs under UAC. Diskly, its SQLite store and cleanup stay unelevated.
    internal static Task WithPermission(Action<string> update,CancellationToken token)=>Helper(update,token,true);
    internal static async Task Helper(Action<string> update,CancellationToken token,bool requestAdmin)
    {
        string name="DisklySensors"+Guid.NewGuid().ToString("N");
        using var pipe=new NamedPipeServerStream(name,PipeDirection.In,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var exe=System.IO.Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
        var start=new ProcessStartInfo(exe) {UseShellExecute=requestAdmin,CreateNoWindow=!requestAdmin,Verb=requestAdmin?"runas":"",WindowStyle=ProcessWindowStyle.Hidden,
            WorkingDirectory=Environment.SystemDirectory};
        string script="""
            $ErrorActionPreference='Stop'
            $env:PSModulePath="$PSHOME\Modules"
            $p=[IO.Pipes.NamedPipeClientStream]::new('.', 'PIPE_NAME', [IO.Pipes.PipeDirection]::Out)
            $p.Connect(8000)
            $w=[IO.StreamWriter]::new($p, [Text.UTF8Encoding]::new($false))
            $w.AutoFlush=$true
            try {
              & {
            """ .Replace("PIPE_NAME",name)+"\n"+Command+"\n"+"""
              } | ForEach-Object {$w.WriteLine([string]$_)}
            } finally {$w.Dispose(); $p.Dispose()}
            """;
        foreach(string arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-Command",script})start.ArgumentList.Add(arg);
        using var process=await Task.Run(()=>Process.Start(start),token)??throw new IOException();
        await pipe.WaitForConnectionAsync(token).WaitAsync(TimeSpan.FromSeconds(15),token);
        using var input=new StreamReader(pipe,Encoding.UTF8);
        while(!token.IsCancellationRequested)
        {
            var line=await input.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(35),token);
            if(line==null)throw new IOException();
            await Dispatch(line,update,token);
        }
    }

    internal static async Task Stream(Action<string> update,CancellationToken token)
    {
        var exe=System.IO.Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
        var start=new ProcessStartInfo(exe) {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,
            StandardOutputEncoding=Encoding.UTF8,RedirectStandardError=true,WorkingDirectory=Environment.SystemDirectory};
        foreach(string arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-Command",Command}) start.ArgumentList.Add(arg);
        using var process=Process.Start(start) ?? throw new IOException();
        _=process.StandardError.ReadToEndAsync();
        try
        {
            while(!token.IsCancellationRequested)
            {
                string? line=await process.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(35),token);
                if(line==null) throw new IOException();
                await Dispatch(line,update,token);
            }
        }
        finally
        {
            try { if(!process.HasExited) process.Kill(); } catch(InvalidOperationException) {}
        }
    }
}

public partial class MainWindow
{
    internal Func<Action<string>,CancellationToken,Task> ReadVitals=DriveProbe.Stream;
    CancellationTokenSource? probing;
    readonly Dictionary<int,DiskVitals> previousDisks=[];
    readonly Queue<DiskRate> graphRates=[];
    bool switchingDisks;
    int? healthNumber;

    void StopHealth()
    {
        probing?.Cancel();
        HealthPanel.Visibility=Visibility.Collapsed;
    }

    bool elevatedSensors;
    void MoreSensors(object sender,RoutedEventArgs e)
    {
        if(!HealthPanel.IsVisible)return;
        StopHealth();
        OpenHealth(true);
    }

    async void OpenHealth(bool elevated=false,string? note=null)
    {
        elevatedSensors=elevated;
        SensorAccess.Visibility=Visibility.Collapsed;
        Heading.Text="Состояние накопителей";
        HealthPanel.Visibility=Visibility.Visible;
        VitalsBody.Visibility=Visibility.Collapsed;
        HealthStatus.Text="Запрашиваем показатели Windows…";
        DiskSelect.ItemsSource=null;
        using var cts=probing=new CancellationTokenSource();
        try
        {
            Func<Action<string>,CancellationToken,Task> read=elevated ? DriveProbe.WithPermission : ReadVitals;
            await read(line=>{
                if(cts.IsCancellationRequested)return;
                ReceiveReading(line);
                if(note!=null && line.StartsWith('D')) {SensorMessage.Text=note;note=null;}
            },cts.Token);
        }
        catch(OperationCanceledException) when(cts.IsCancellationRequested) {}
        catch(Exception) when(!cts.IsCancellationRequested)
        {
            if(elevated)
            {
                OpenHealth(false,"Расширенный доступ не получен. Показаны доступные данные. Для повторной попытки нажмите «Подробнее SMART».");
                return;
            }
            VitalsBody.Visibility=Visibility.Collapsed;
            HealthStatus.Text="Windows не вернула показатели. Проверьте доступ к службам хранения и нажмите «Обновить».";
        }
        catch(Exception) when(cts.IsCancellationRequested) {}
        finally { if(probing==cts) probing=null; }
    }

    void ReceiveReading(string line)
    {
        if(line[0]=='D')
        {
            DiskVitals[] items=JsonSerializer.Deserialize<DiskVitals[]>(line[1..]) ?? [];
            var old=DiskSelect.SelectedItem as DiskVitals;
            switchingDisks=true;
            DiskSelect.ItemsSource=items;
            DiskSelect.SelectedItem=items.FirstOrDefault(x=>x.Number==healthNumber)??items.FirstOrDefault();
            switchingDisks=false;
            if(items.Length==0)
            {
                HealthStatus.Text="Доступных накопителей нет.";
                VitalsBody.Visibility=Visibility.Collapsed;
                return;
            }
            var disk=(DiskVitals)DiskSelect.SelectedItem!;
            ShowVitals(disk,old==null || old.Name!=disk.Name || old.Number!=disk.Number || old.Size!=disk.Size);
            foreach(var item in items) previousDisks[item.Number]=item;
        }
        else if(line[0]=='R' && DiskSelect.SelectedItem is DiskVitals disk)
        {
            var rate=JsonSerializer.Deserialize<DiskRate[]>(line[1..])?.FirstOrDefault(r=>r.Number==disk.Number);
            if(rate==null) { ResetRates("Счётчики недоступны");return; }
            graphRates.Enqueue(rate);
            if(graphRates.Count>30) graphRates.Dequeue();
            ReadRate.Text=Display.Size(rate.Read)+"/с";
            WriteRate.Text=Display.Size(rate.Write)+"/с";
            PaintRates();
        }
    }

    void ChooseHealth(object sender,SelectionChangedEventArgs e)
    {
        if(!switchingDisks && DiskSelect.SelectedItem is DiskVitals disk) ShowVitals(disk,true);
    }
    void ShowVitals(DiskVitals disk,bool reset)
    {
        healthNumber=disk.Number;
        if(reset) ResetRates("Ожидание данных…");
        VitalsBody.Visibility=Visibility.Visible;
        HealthStatus.Text=$"{disk.Media}   ·   {disk.Bus}   ·   {Display.Size(disk.Size)}   ·   Показатели на {DateTime.Now:HH:mm:ss}";
        bool ata=disk.Reallocated!=null || disk.Pending!=null || disk.Uncorrectable!=null;
        bool direct=ata||disk.MediaErrors!=null;
        SensorAccess.Visibility=Show(!elevatedSensors && !direct && (disk.Denied||!disk.HasValues));
        SensorMessage.Text=ata ? "SMART · Счётчики секторов зависят от модели HDD. Общий процент износа по ним не вычисляется." :
            disk.MediaErrors!=null ? "SMART · NVMe   ·   Износ показывает использованную долю ресурса. Показания обновляются каждую минуту." :
            disk.Denied ? "Нет доступа к части датчиков. Кнопка запросит права только для чтения SMART, пока открыта вкладка." :
            disk.HasValues ? "Показания обновляются раз в минуту. Прочерк означает, что драйвер не передал значение." :
            "Устройство или драйвер не предоставили показатели SMART. Срок службы оценить нельзя.";
        SensorTemp.Text=disk.Temp is >0 and <255 ? $"{disk.Temp} °C":"—";
        WearTitle.Text=ata ? "Переназначено секторов" : disk.Kind is "HDD" or "SSD" ? "Износ "+disk.Media : "Износ";
        SensorWear.Text=ata ? disk.Reallocated?.ToString()??"—" : disk.Used is int wear ? $"{wear} %":"—";
        CyclesPanel.Visibility=Show(disk.Mechanical);
        StartsText.Text="Пуски и остановки    "+DiskVitals.Cycles(disk.Starts,disk.StartsMax);
        ParksText.Text="Парковки головок    "+DiskVitals.Cycles(disk.Parks,disk.ParksMax);
        SensorHours.Text=disk.Hours is >=0 ? $"{disk.Hours:N0} ч":"—";
        ErrorLabel.Text=ata ? "Ожидают / неисправимы" : disk.MediaErrors!=null?"Ошибки носителя":"Ошибки чт. / зап.";
        ErrorLabel.ToolTip=ata?"Секторы, ожидающие переназначения / неисправимые секторы":"Неисправленные ошибки";
        SensorErrors.Text=ata ? $"{disk.Pending?.ToString()??"—"}  /  {disk.Uncorrectable?.ToString()??"—"}" : disk.MediaErrors?.ToString()??$"{disk.ReadErrors?.ToString()??"—"}  /  {disk.WriteErrors?.ToString()??"—"}";
        var warning=disk.Alert(previousDisks.GetValueOrDefault(disk.Number));
        var grade=disk.Grade;
        if(warning!=null && grade!="Плохо") grade="Внимание";
        OverallGrade.Text=grade;
        string color=grade switch { "Плохо"=>"Increase","Внимание"=>"Warm","Мало данных"=>"Muted",_=>"Decrease" };
        OverallGrade.SetResourceReference(TextBlock.ForegroundProperty,color);
        GradeStripe.SetResourceReference(Border.BackgroundProperty,color);
        HealthWarning.Text=warning??(grade=="Мало данных" ? "Недостаточно данных для оценки накопителя" :
            grade=="Отлично" ? "Ошибок нет, доступные показатели в норме" : "По доступным показателям нет предупреждений");

    }
    void ResetRates(string message)
    {
        graphRates.Clear();SpeedCanvas.Children.Clear();
        RateScale.Text=message;
        ReadRate.Text=WriteRate.Text="—";
    }
    void PaintRates()
    {
        double w=SpeedCanvas.ActualWidth,h=SpeedCanvas.ActualHeight;
        if(w<=0 || h<=0 || graphRates.Count==0)return;
        SpeedCanvas.Children.Clear();
        long max=Math.Max(1024,graphRates.Max(x=>Math.Max(x.Read,x.Write)));
        RateScale.Text="Шкала до "+Display.Size(max)+"/с";
        for(int i=0;i<5;i++)
        {
            var tick=new Line {X2=w,Y1=h*i/4,Y2=h*i/4};
            tick.SetResourceReference(Shape.StrokeProperty,"Edge");
            SpeedCanvas.Children.Add(tick);
        }
        foreach(bool read in new[]{true,false})
        {
            var line=new Polyline{StrokeThickness=2.5,StrokeLineJoin=PenLineJoin.Round};
            line.SetResourceReference(Shape.StrokeProperty,read?"Sky":"Blue");
            int index=30-graphRates.Count;
            foreach(var r in graphRates)
                line.Points.Add(new Point(w*index++/29,3+(h-6)*(1-(double)(read?r.Read:r.Write)/max)));
            SpeedCanvas.Children.Add(line);
        }
    }
}
