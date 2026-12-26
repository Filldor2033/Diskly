using Diskly;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

class Checks
{
    static string work = "", root = "";
    static Storage db = null!;
    static MainWindow window = null!;
    const int MB = 1024 * 1024;
    static readonly HashSet<string> temporarySamples=new(StringComparer.OrdinalIgnoreCase);
    sealed class Capture(Action<ScanProgress> receive) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => receive(value);
    }

    static void Check(bool success, string label)
    {
        if (!success) throw new Exception(label);
        Console.WriteLine("OK  " + label);
    }

    static void Sample(string name, int size)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        file.SetLength(size);
        if(size>=MB)temporarySamples.Add(path);
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
    static extern bool CreateHardLinkW(string newName,string existingName,IntPtr security);

    static void SimulationChecks()
    {
        var dir=Directory.CreateDirectory(Path.Combine(work,"simulated")).FullName;
        var lab=new Storage(Path.Combine(work,"sim-data"));
        var source=Path.Combine(dir,"a.bin");
        File.WriteAllBytes(source,new byte[65536]);
        bool linked=CreateHardLinkW(Path.Combine(dir,"b.bin"),source,IntPtr.Zero);
        File.WriteAllText(Path.Combine(dir,"change.txt"),"before");
        File.WriteAllText(Path.Combine(dir,"protected.txt"),"safe");
        lab.Scan(dir,new Capture(_=>{}),default);
        var snap=lab.History().Single();
        var rows=lab.Catalog(snap,default);
        File.AppendAllText(Path.Combine(dir,"change.txt"),"!");
        List<MarkSet> sets=[new("A",["a.bin"]),new("B",rows.Select(f=>f.Relative).ToArray())];
        var plans=Simulation.Evaluate(snap,rows,sets,[Path.Combine(dir,"protected.txt")],new Progress<string>(),default);
        Check(plans[1].Skipped==2 && File.Exists(source),"Simulation excludes changed and protected files");
        if(linked)Check(plans[0].Gain==0 && plans[1].LinkPaths==2 &&
            plans[1].Gain==Inspection.Measure(source)!.Value.Bytes,"Partial and complete hard-link selections counted once");
        Check(plans[1].After(100,300,true)==100 && plans[1].After(100,300,false)<=300,"Recycle bin and capacity limit");
        Check(Simulation.Need("10,25","0.5",out var bytes)&&bytes==11008L*MB&&!Simulation.Need("-4","0",out _),"Game budget and decimal inputs");
        try {Simulation.Evaluate(snap,rows,sets,[],new Progress<string>(),new CancellationToken(true));throw new Exception("Simulation not cancelled");}
        catch(OperationCanceledException){Check(true,"Simulation cancellation");}
    }

    static void ReportChecks(Snapshot current,Snapshot previous,Snapshot many)
    {
        var progress=new Progress<string>();
        var report=Path.Combine(work,"report.html");
        var csv=Path.Combine(work,"report.csv");
        Check(Reports.Write(db,current,previous,false,Change.Grew,report,true,progress,default)==1
            && File.ReadAllText(report).Contains("Эпизод.mkv"),"HTML comparison uses selected filter");
        Check(Reports.Write(db,many,null,false,Change.All,csv,false,progress,default)==220 &&
            File.ReadLines(csv).Count()==221,"CSV includes rows beyond first 200");
        Check(Reports.Csv("=1+1").Contains("'=1+1") && Reports.Csv("a;b").StartsWith('"'),"Spreadsheet formula protection and quoting");
        var folderReport=Path.Combine(work,"folders.csv");
        Check(Reports.Write(db,current,previous,true,Change.All,folderReport,false,progress,default)==
            db.Read(current,previous,true,default).Count(Change.All),"Folder report matches comparison");
        var original=File.ReadAllText(csv);
        try{Reports.Write(db,current,null,true,Change.All,csv,false,progress,default);throw new Exception("Overwrote report");}
        catch(IOException){Check(original==File.ReadAllText(csv),"Export preserves existing files");}
        try{Reports.Write(db,current,null,true,Change.All,csv+"2",false,progress,new CancellationToken(true));}
        catch(OperationCanceledException){}
        Check(!File.Exists(csv+"2")&&!Directory.EnumerateFiles(work,"report*.tmp").Any(),"Cancelled report cleanup");
    }

    static async Task UpdateChecks()
    {
        byte[] source=[1,2,3,4,5];
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source));
        var release=new {tag_name="v1.2.0",draft=false,prerelease=false,assets=new[]{
            new {name="Diskly-1.2.0-win-x64.exe",size=source.Length,digest="sha256:"+hash,
                browser_download_url="https://github.com/Filldor2033/Diskly/releases/download/v1.2.0/Diskly-1.2.0-win-x64.exe"}}};
        string json=System.Text.Json.JsonSerializer.Serialize(release);
        var latest=Updates.Parse(json);
        Check(latest.Number>Updates.Current && latest.Files.Count==1 && Updates.Parse(json.Replace("github.com","example.org")).Files.Count==0,
            "Update version, trusted release, foreign URL rejected");
        Check(Updates.Parse(json.Replace(".exe",".msi")).Files.Count==0 &&
            Updates.Parse(json.Replace(".exe",".zip")).Files.Count==1,"Setup EXE and portable ZIP only");
        var file=latest.Files[0];
        string target=Path.Combine(work,"update.test");
        var progress=new Progress<int>();
        await Updates.SaveChecked(new MemoryStream(source),file,target,progress,default);
        Check(File.ReadAllBytes(target).SequenceEqual(source),"Verified download contents");
        try{await Updates.SaveChecked(new MemoryStream([1,2,3,4,6]),file,target+"-bad",progress,default);throw new Exception("Mismatch ignored");}
        catch(InvalidDataException){Check(!File.Exists(target+"-bad"),"Corrupt update rejected");}
        try{await Updates.SaveChecked(new MemoryStream(source),file,target+"-cancel",progress,new CancellationToken(true));}
        catch(OperationCanceledException){}
        Check(!File.Exists(target+"-cancel")&&!Directory.EnumerateFiles(work,"*.part").Any(),"Cancelled download cleanup");
    }

    static void AllocationSample()
    {
        string directory=Path.GetFullPath(Path.Combine("test-data",Guid.NewGuid().ToString("N")));
        var storage=new Storage(directory);
        storage.History();
        using(var sql=new SqliteConnection($"Data Source={directory}\\history.sqlite3;Pooling=False"))
        {
            sql.Open();
            using var command=sql.CreateCommand();
            command.CommandText="""
                INSERT INTO scans VALUES(1,'T:\',638990000000000000,600000000,100000,0,0,0,85899345920);
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<100000)
                INSERT INTO items SELECT 1,0,'Fixture/'||i||'.bin',6000 FROM seq;
                """;
            command.ExecuteNonQuery();
        }
        var snap=storage.History().Single();
        storage.Optimize(new Progress<string>(),default);
        storage.Read(snap,null,false,default);
        long start=GC.GetAllocatedBytesForCurrentThread();
        var rows=storage.Read(snap,null,false,default);
        long overview=GC.GetAllocatedBytesForCurrentThread()-start;
        start=GC.GetAllocatedBytesForCurrentThread();
        var all=storage.Catalog(snap,default);
        long catalog=GC.GetAllocatedBytesForCurrentThread()-start;
        Check(rows.Count(Change.All)==100000 && rows.Rows(Change.All).Count==200 && all.Count==100000,"100k snapshot results");
        Console.WriteLine($"Overview allocations: {overview} bytes, catalog allocations: {catalog} bytes");
    }

    static void Core()
    {
        db = new Storage(Path.Combine(work, "db"));
        Check(db.History().Count == 0, "Empty database");
        Sample(@"Видео\Эпизод.mkv", 3 * MB);
        Sample(@"Загрузки\Инсталлятор.msi", 7 * MB);
        Sample(@"Projects\build.zip", 4 * MB);
        Sample("settings.ini", 80);
        Sample("пустой файл", 0);
        Sample(@"Данные\Архив\store.bin", MB);
        var capture = new Capture(_ => { });
        db.Scan(root, capture, default);
        var first = db.History().Single();
        Check(first.Files == 6 && first.Bytes == 15 * MB + 80 && first.Folders == 5, "Initial snapshot, nested directories");
        Check(first.Links == 1 && first.Missed == 0, "Junction skipped");
        bool blocked = false;
        try { db.Scan(Path.Combine(root,"junction"),capture,default); } catch (IOException) { blocked = true; }
        Check(blocked, "Reparse root rejected");
        Sample(@"Видео\Эпизод.mkv", 12 * MB);
        Sample(@"Загрузки\Инсталлятор.msi", 2 * MB);
        File.Delete(Path.Combine(root, @"Projects\build.zip"));
        File.Delete(Path.Combine(root, "пустой файл"));
        Sample(@"Игры\demo.pak", 20 * MB);
        Sample(@"Игры\empty", 0);
        using var cancel = new CancellationTokenSource();
        bool aborted = false;
        try { db.Scan(root, new Capture(_ => cancel.Cancel()), cancel.Token); }
        catch (OperationCanceledException) { aborted = true; }
        Check(aborted && db.History().Count == 1, "Cancellation from progress rolls back all rows");
        db.Scan(root, capture, default);
        var second = new Storage(Path.Combine(work, "db")).History()[0];
        Check(second.Bytes - first.Bytes == 20 * MB && second.Free > 0, "Persisted delta and volume free space");
        var diff = db.Read(second, first, false, default);
        Check(diff.Count(Change.All) == 6 && diff.Count(Change.Added) == 2 && diff.Count(Change.Removed) == 2 &&
          diff.Rows(Change.Grew).Single().Difference == 9 * MB && diff.Rows(Change.Shrank).Single().Difference == -5 * MB, "All four statuses and empty files");
        Check(diff.Rows(Change.All)[0].Name == "demo.pak", "Largest absolute change first");
        var dirs = db.Read(second, first, true, default);
        Check(dirs.Rows(Change.Shrank).Any(d => d.Name == "Projects" && d.After == 0), "Folder now empty");
        Check(db.Read(first, null, true, default).Rows(Change.All).Any(d => d.Name == "Данные" && d.After == MB), "Recursive folder size");
        var other = Path.Combine(work,"other");
        Directory.CreateDirectory(other);
        for (int i=0;i<220;i++) File.WriteAllBytes(Path.Combine(other, i.ToString()), new byte[i]);
        db.Scan(other, capture, default);
        var third = db.History()[0];
        Check(db.Read(third,null,false,default).Rows(Change.All) is { Count: Results.Limit } top && top[0].After == 219, "Bounded ranking");
        bool refused = false;
        try { db.Read(third,second,false,default); } catch (ArgumentException) { refused = true; }
        Check(refused, "Reject different roots");
        db.Scan(root, capture, default);
        Check(db.Read(db.History()[0],second,false,default).Count(Change.All) == 0,"Unchanged scan");
        Check(diff.Insight.Contains("Игры") && diff.Insight.Contains("+20 МБ"),"Category change summary");
        var catalog = db.Analyze(second,default);
        Check(catalog.Bytes == second.Bytes && catalog.Categories.First().Label == "Игры","Categories account for all files");
        Check(db.Children(second,"",default).Bytes == second.Bytes &&
            db.Children(second,@"Данные\Архив",default).Bytes == MB,"Tree without double counting");
        var prefsDir=Path.Combine(work,"prefs");
        var prefsStore=new Storage(prefsDir);
        var excluded=Path.Combine(work,"exclusion-test");
        Directory.CreateDirectory(Path.Combine(excluded,"ignore"));
        Directory.CreateDirectory(Path.Combine(excluded,"ignore2"));
        File.WriteAllText(Path.Combine(excluded,"ignore","data"),"hidden");
        File.WriteAllText(Path.Combine(excluded,"ignore2","data"),"visible");
        File.WriteAllText(Path.Combine(excluded,"test.TMP"),"text");
        prefsStore.Scan(excluded,capture,default);
        File.WriteAllText(Path.Combine(prefsDir,"preferences.json"),"""{"Accent":2,"Cards":2,"Compact":true,"Circular":true}""");
        var legacy=Preferences.Load(prefsDir);
        Check(legacy==new Preferences(2,2,true,true),"0.9 preferences retain appearance and offline defaults");
        var prefs=new Preferences(2,2,true,true,[Path.Combine(excluded,"ignore")],["*.tmp"]);
        prefs.Save(prefsDir);
        prefsStore.Scan(excluded,capture,default);
        var scans=prefsStore.History();
        Check(scans[0].Files==1 && scans[0].Missed==2 && Preferences.Load(prefsDir).Compact,"Scoped exclusion and case insensitive wildcard");
        Check(prefsStore.Read(scans[0],scans[1],false,default).Count(Change.All)==0,"Exclusions do not fabricate losses");
        ReportChecks(second,first,third);
        UpdateChecks().GetAwaiter().GetResult();
        SimulationChecks();
        StorageTest();
        RecycleTest(work,false);
    }

    static void RecycleTest(string area,bool real)
    {
        string dir = Directory.CreateDirectory(Path.Combine(area,"recycle-" + Guid.NewGuid().ToString("N"))).FullName;
        const string name = "Diskly тест корзины.txt";
        string file = Path.Combine(dir,name);
        File.WriteAllText(file,"Diskly");
        var scan = new Snapshot(1,dir,DateTime.UtcNow.AddSeconds(1).Ticks,6,1,0,0,0,null);
        var target = RecycleTarget.Inspect(scan,name,6);
        if (real)
        {
            RecycleBin.Send(target,IntPtr.Zero);
            Check(!File.Exists(file) && Directory.Exists(dir),"Windows returned a Recycle Bin item for the disposable test file");
            return;
        }
        bool Refused(string relative,long bytes,Snapshot source)
        {
            try { RecycleTarget.Inspect(source,relative,bytes); return false; }
            catch(IOException) { return true; }
        }
        Check(Refused(@"..\file",0,scan) && Refused(file,6,scan) && Refused("*.txt",6,scan) &&
              Refused("test:stream",6,scan),"Path escape and invalid names refused");
        Directory.CreateDirectory(Path.Combine(dir,"folder"));
        Check(Refused("folder",0,scan) && Refused("absent",0,scan),"Folder and missing file refused");
        Check(Refused(name,10,scan) && Refused(name,6,scan with {UtcTicks=0}),"Old snapshot and changed size refused");
        var guard = new RecycleGuard(target);
        Check(guard.PreDeleteItem(0,IntPtr.Zero)<0 && File.Exists(file),"Permanent delete request refused");
        File.AppendAllText(file,"!");
        Check(guard.PreDeleteItem(0x80,IntPtr.Zero)<0 && File.Exists(file),"Change during confirmation refused");
    }

    static void StorageTest()
    {
        string location = Path.Combine(work,"archive");
        var store = new Storage(location);
        store.History();
        using (var sql = new SqliteConnection($"Data Source={location}\\history.sqlite3;Pooling=False"))
        {
            sql.Open();
            using var cmd = sql.CreateCommand();
            cmd.CommandText = """
                INSERT INTO scans VALUES(1,'T:\',638990000000000000,12956913984,12000,0,0,0,85899345920);
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<12000)
                INSERT INTO items SELECT 1,0,'Архив проектов и документов '||i||'.zip',
                    CASE WHEN i=1 THEN 12884901888 ELSE 6000 END FROM seq;
                """;
            cmd.ExecuteNonQuery();
        }
        var legacy = store.History().Single();
        long before = store.DatabaseBytes;
        var output = new Progress<string>();
        var old = store.Read(legacy,null,false,default);
        bool stopped = false;
        try { store.Optimize(output,new CancellationToken(true)); } catch (OperationCanceledException) { stopped = true; }
        Check(stopped && store.Read(legacy,null,false,default).Count(Change.All) == 12000,"Cancelled migration retains every row");
        store.Optimize(output,default);
        var packed = store.Read(legacy,null,false,default);
        Check(store.DatabaseBytes < before / 2 && packed.Count(Change.All) == 12000 &&
            packed.Rows(Change.All)[0].Size == "12 ГБ" && old.Rows(Change.All)[0].Name == packed.Rows(Change.All)[0].Name,"Legacy migration, many blocks and compaction");
        store.DeleteSnapshot(legacy);
        store.Optimize(output,default);
        Check(store.History().Count == 0,"Delete only selected snapshot");
        var sample = Path.Combine(work,"rules");
        foreach (var name in new[]{@"src\__pycache__\file.pyc",@"src\obj\Release\x.cache",@"Temp\a.tmp",@"Downloads\unfinished.crdownload",
            @"Windows\Temp\system.tmp",@"Downloads\document.pdf",@"Temp\recent.tmp",@"Downloads\setup.msi"})
        {
            string path = Path.Combine(sample,name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,"sample");
            if (!name.Contains("recent")) File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-50));
        }
        store.Scan(sample,new Capture(_=>{}),default);
        var info = store.Analyze(store.History().Single(),default);
        Check(info.Rebuilt.Count == 2 && info.Review.Count == 3 && info.Review.Rows.All(x=>x.Age >= 30 && x.Reason != ""),"Review separates generated caches from uncertain candidates");
        Check(Directory.GetFiles(sample,"*",SearchOption.AllDirectories).Length == 8,"Analysis leaves every file untouched");
    }

    static IEnumerable<TextBlock> Labels(DependencyObject parent)
    {
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child = VisualTreeHelper.GetChild(parent,i);
            if (child is TextBlock label) yield return label;
            foreach (var nested in Labels(child)) yield return nested;
        }
    }

    static IEnumerable<Button> TrashButtons(DependencyObject parent)
    {
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child = VisualTreeHelper.GetChild(parent,i);
            if (child is Button {ToolTip: "Удалить файл в Корзину"} button) yield return button;
            foreach (var nested in TrashButtons(child)) yield return nested;
        }
    }

    static T Find<T>(string name) where T: FrameworkElement => (T)window.FindName(name);
    static void Press(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    static void Wait(Func<bool> done)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            window.Dispatcher.Invoke(() => { },DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
            if (timer.Elapsed.TotalSeconds > 12) throw new Exception("Timeout " + Find<TextBlock>("EmptyText").Text);
        } while (!done());
    }

    static void Screenshot(string name,Window? source=null)
    {
        var host=source ?? window;
        host.UpdateLayout();
        var v = (FrameworkElement)host.Content;
        var bitmap = new RenderTargetBitmap((int)v.ActualWidth, (int)v.ActualHeight,96,96,PixelFormats.Pbgra32);
        bitmap.Render(v);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var f = File.Create(Path.Combine(work, name + ".png"));
        png.Save(f);
    }

    static void ExportIcon()
    {
        using var output=File.Create(Path.Combine(work,"Diskly.ico"));
        BrandIcon.Write((DrawingImage)Application.Current.FindResource("Logo"),output,[16,24,32,48,64,128,256]);
    }

    static Storage lab=null!;
    static void CleanupTests()
    {
        lab=new Storage(Path.Combine(work,"cleanup-db"));
        lab.History();
        string dir=Directory.CreateDirectory(Path.Combine(work,"session")).FullName;
        void Make(string path,int n,byte value=0)
        {
            string full=Path.Combine(dir,path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using(var file=File.Create(full))
            {
                file.SetLength(n); if(n!=0)file.WriteByte(value);
                if(n>=MB)temporarySamples.Add(full);
            }
            File.SetLastWriteTimeUtc(full,DateTime.UtcNow.AddDays(-55));
        }
        Make(@"NVIDIA\DXCache\a412.nvph",31*MB);
        Make(@"NVIDIA\DXCache\b942.nvph",23*MB);
        Make(@"NVIDIA\DXCache\c542.nvph",17*MB);
        Make(@"NVIDIA\DXCache\d552.nvph",9*MB);
        Make(@"Downloads\setup.exe",2*MB);
        Make(@"Downloads\setup (1).exe",2*MB);
        Make(@"Downloads\setup (2).exe",2*MB,1);
        Make(@"Downloads\setup (3).exe",2*MB);
        Make(@"Проект\Исходники\Камера 1.mp4",6*MB);
        Make(@"Проект\Сцена.prproj",456);
        Make(@"CapCut\User Data\Cache\preview.tmp",12*MB);
        Make(@"Saved\Logs\session.log",3*MB);
        Make(@"NuGet\v3-cache\source.dat",4*MB);
        Make(@"Adobe\Common\Media Cache Files\preview.cfa",10*MB);
        for(int i=0;i<230;i++)Make(@"Папка\файл"+i+".txt",100+i);
        var progress=new Capture(_=>{});
        lab.Scan(dir,progress,default);
        var snap=lab.History()[0];
        var files=lab.Catalog(snap,default);
        Check(files.Count==244 && files.All(f=>f.Created>0 && f.Written>0),"0.4 precise timestamps, full list beyond 200");
        var fallback=new Storage(Path.Combine(work,"cleanup-db")){BufferLimit=1};
        fallback.Scan(dir,progress,default);
        snap=lab.History()[0];
        Check(files.SequenceEqual(lab.Catalog(snap,default)) && lab.Read(snap,lab.History()[1],false,default).Count(Change.All)==0,"SQLite spill and RAM snapshot agree");
        var advice=CatalogView.Groups(snap,files,0,"",default);
        Check(advice.Any(g=>g.Label=="Шейдеры NVIDIA"&&g.Files.Count==4)&&advice.Any(g=>g.Label=="NuGet · HTTP"),"Cleanup groups");
        var project=CatalogView.Groups(snap,files,2,"",default).Single(g=>g.Label=="Проект");
        Check(project.Tag==DateTime.Now.ToString("dd.MM.yyyy") && project.Files.Count==2,"Project activity ignores camera dates");
        var p=new Progress<string>();
        var cats=Inspection.Duplicates(snap,files,MB,p,default);
        Check(cats.Groups.Count==1 && cats.Groups.Single().Files.Count==3,"Hash excludes same-size nonduplicate");
        var cancel=new CancellationToken(true);
        try{ Inspection.Duplicates(snap,files,1,p,cancel); throw new Exception("Hash not cancelled"); }
        catch(OperationCanceledException){Check(true,"Cancel hashing");}
        var sample=Drivers.Parse("Published Name: oem7.inf\nOriginal Name: nv.inf\nProvider Name: NVIDIA\nClass GUID: {4d36e968-e325-11ce-bfc1-08002be10318}\nVersion: 32.0.15.4567\n\nPublished Name: oem6.inf\nOriginal Name: nv.inf\nProvider Name: NVIDIA\nClass GUID: {4d36e968-e325-11ce-bfc1-08002be10318}\nVersion: 32.0.15.4566","Driver: oem7.inf");
        Check(sample.Count==2&&sample[0].State=="Назначен устройству"&&sample[1].State=="Резервная версия","Driver association and reserve");
        var targets=files.Where(f=>f.Relative.StartsWith("Папка\\")).Take(3).ToArray();
        var plan=Batch.Check(snap,targets,[],p,default);
        Check(plan.All(l=>l.Target!=null),"Live batch preflight");
        var locked=new HashSet<string>{Path.Combine(dir,"Папка")};
        Check(Batch.Check(snap,targets,locked,p,default).All(l=>l.Target==null),"Folder guard");
        Check(Batch.Run(lab,plan,true,IntPtr.Zero,p,cancel).Count==0,"Cancel before deletion");
        File.AppendAllText(targets[2].Full(snap),"changed");
        var result=Batch.Run(lab,plan,true,IntPtr.Zero,p,default);
        Check(result.Count(t=>t.Error==null)==2 && File.Exists(targets[2].Full(snap)) && !File.Exists(targets[0].Full(snap)),"Batch deletes only unchanged selected fixtures");
        lab.Scan(dir,progress,default);
    }

    sealed class FakeJournal:IChanges
    {
        public long Id=55;
        public HashSet<string>? Changes=[];
        public string Mode=>"USN";
        public JournalPoint? Current(string scope)=>new(12,13,Id,10);
        public HashSet<string>? Since(string scope,JournalPoint before,JournalPoint now,CancellationToken token)=>Changes;
    }
    static void FastChecks()
    {
        var meter=new IoMeter();
        Check(IoMeter.Read([System.Diagnostics.Process.GetCurrentProcess()]).Single().Id==Environment.ProcessId,"Windows IO counters for test process");
        Check(meter.Update([new(1,"a",1,1000)],1).Count==0&&
            meter.Update([new(1,"a",1,3000)],3).Single().Speed==1000&&
            meter.Update([new(1,"b",2,5500)],5).Count==0,"Process rate and PID reuse");
        var data=Path.Combine(work,"fast-db");
        var feed=new FakeJournal();
        var store=new Storage(data){Journal=feed};
        root=Path.Combine(work,"fast-scope");
        store.History();
        Sample(@"A\alpha.dat",100);Sample(@"B\sub\beta.bin",201);Sample("untouched",12);
        var capture=new Capture(_=>{});
        Snapshot Go(bool full=false)
        {
            store.Scan(root,capture,default,full);
            return store.History()[0];
        }
        var a=Go();
        var b=Go();
        Check(a.Method==""&&b.Method=="USN"&&store.Read(b,a,false,default).Count(Change.All)==0,"Unchanged blocks reused");
        File.Move(Path.Combine(root,@"A\alpha.dat"),Path.Combine(root,@"B\sub\renamed.dat"));
        Sample(@"B\sub\beta.bin",440);Sample(@"A\new",77);
        feed.Changes=["A",@"B\sub"];
        var c=Go();
        var diff=store.Read(c,b,false,default);
        Check(c.Method=="USN"&&c.Bytes==629&&c.Files==4&&c.Folders==3,"Incremental file merge");
        Check(diff.Count(Change.Moved)==1&&diff.Rows(Change.Moved)[0].OldPath==@"A\alpha.dat"&&diff.Count(Change.Added)==1&&
            diff.Count(Change.Removed)==0,"Move with size and precise dates");
        Check(diff.Growth(100).Single().Bytes==239&&diff.Growth(250).Count==0,"Folder spike threshold excludes moves");
        var d=Go(true);
        Check(d.Method==""&&store.Catalog(c,default).SequenceEqual(store.Catalog(d,default))&&
            store.Read(d,c,true,default).Count(Change.All)==0,"Incremental files and ancestor sizes match full scan");
        feed.Id++;
        Check(Go().Method=="","Changed journal forces full scan");
        feed.Changes=["A"];
        Sample(@"A\newdir\add",100);
        Check(Go().Method=="","Directory topology fallback");
        feed.Changes=null;
        Check(Go().Method=="","Unavailable journal fallback");
        feed.Changes=[];
        using var cancel=new CancellationTokenSource();
        int n=store.History().Count;
        try{store.Scan(root,new Capture(_=>cancel.Cancel()),cancel.Token);}catch(OperationCanceledException){}
        Check(store.History().Count==n,"Cancelled incremental scan rolls back");
        var ambiguous=new Results();
        var matcher=new Relocations(ambiguous,root);
        matcher.Accept(new("a",10,null),50,60);
        matcher.Accept(new("b",null,10),50,60);
        matcher.Accept(new("c",null,10),50,60);
        matcher.Finish(default);
        Check(ambiguous.Count(Change.Moved)==0&&ambiguous.Count(Change.All)==3,"Ambiguous matches not paired");
        var bytes=new byte[72];
        BitConverter.GetBytes(64).CopyTo(bytes,8);bytes[12]=2;bytes[16]=10;bytes[24]=11;
        bool visited=false;
        Check(NtfsChanges.Parse(bytes,72,100,(file,parent,_,_)=>visited=file==10&&parent==11)&&visited
            &&!NtfsChanges.Parse(bytes,68,100,(_,_,_,_)=>true),"USN v2 layout and truncation");
        Console.WriteLine("Journal cursor available for test root: "+(new NtfsChanges().Current(root)!=null));
        using(var actual=FolderFeed.Start(root))
        {
            if(actual!=null)
            {
                var store2=new Storage(data){SessionFeed=actual};
                store2.Scan(root,capture,default);
                var start=actual.Current(root)!;
                File.AppendAllText(Path.Combine(root,@"B\sub\beta.bin"),"extended");
                bool eventSeen=SpinWait.SpinUntil(()=>actual.Since(root,start,start,default)?.Count>0,3000);
                store2.Scan(root,capture,default);
                var snap=store2.History()[0];
                Console.WriteLine($"Notification {eventSeen}, bytes {snap.Bytes}, method {snap.Method}");
                Check(eventSeen&&snap.Bytes==737&&snap.Method=="сеанс","Live NTFS directory notifications");
            }
        }
        using var db=new SqliteConnection("Data Source="+Path.Combine(data,"history.sqlite3")+";Pooling=False");
        db.Open();
        Storage.SetPageLimit(db,store.DatabaseBytes);
        bool refused=false;
        try{using var fill=db.CreateCommand();fill.CommandText="INSERT INTO blocks VALUES(900,1,1,'a','z',zeroblob(1048576))";fill.ExecuteNonQuery();}
        catch(SqliteException ex) when(ex.SqliteErrorCode==13){refused=true;}
        Check(refused&&store.Read(c,b,false,default).Count(Change.Moved)==1,"Page budget rejects growth and preserves history");
    }
    static void WatchUI()
    {
        root=Path.Combine(work,"gaming");
        var generated=new HashSet<string>();
        void Fixture(string name,int size)
        {
            string path=Path.Combine(root,name);
            if(!generated.Contains(path)&&File.Exists(path))throw new IOException("Unexpected existing fixture");
            generated.Add(path);
            Sample(name,size);
        }
        try { WatchScenarios(Fixture); }
        finally
        {
            foreach(var path in generated)File.Delete(path);
        }
        Check(!generated.Any(File.Exists),"Temporary game files removed");
    }

    static void WatchScenarios(Action<string,int> fixture)
    {
        // Only relative sizes matter here. Simulated drive capacities still use GiB.
        const int KB=1024;
        const long GB=1024L*MB;
        var data=Path.Combine(work,"watch-data");
        var monitor=new Storage(data);
        monitor.History();
        fixture(@"Steam\steamapps\common\Orbital\engine.pak",120*KB);
        fixture(@"Steam\steamapps\common\Orbital\Mods\a.bin",24*KB);
        fixture(@"Steam\steamapps\workshop\content\421\asset.pak",42*KB);
        fixture(@"Steam\steamapps\shadercache\110\shader",8*KB);
        var acf=Path.Combine(root,@"Steam\steamapps\appmanifest_421.acf");
        File.WriteAllText(acf,"\"appid\" \"421\" \"installdir\" \"Orbital\" \"LastPlayed\" \"1704067200\"");
        fixture(@"Epic Games\Speedway\map.bin",79*KB);
        fixture(@"XboxGames\Skylines\game.dat",88*KB);
        fixture(@"Titles\Overdrive\.build.info",400);
        fixture(@"Titles\Overdrive\data.pak",61*KB);
        fixture(@"Adobe\cache.bin",260*KB);
        for(int i=0;i<6;i++)monitor.Scan(root,new Capture(_=>{}),default);
        fixture(@"NVIDIA\DXCache\game.bin",110*KB);
        fixture(@"Google\Chrome\data.bin",41*KB);
        fixture(@"Telegram Desktop\tdata\cache",95*KB);
        fixture(@"Adobe\cache.bin",192*KB);
        fixture(@"Steam\steamapps\common\Orbital\extra.pak",51*KB);
        monitor.Scan(root,new Capture(_=>{}),default);
        using(var sql=new SqliteConnection("Data Source="+Path.Combine(data,"history.sqlite3")+";Pooling=False"))
        {
            sql.Open();
            using var cmd=sql.CreateCommand();
            cmd.CommandText="UPDATE scans SET stamp=(SELECT MAX(stamp) FROM scans)-(7-id)*"+TimeSpan.TicksPerDay+", free=(155-id*5)*"+GB;
            cmd.ExecuteNonQuery();
        }
        var snapshots=monitor.History();
        var latest=snapshots[0];
        var trend=SpaceTrend.Estimate(snapshots.AsEnumerable().Reverse().ToList());
        Check(trend.Days==24 && trend.Daily==5*GB && SpaceTrend.Estimate([latest]).Days==null,"Forecast and insufficient history");
        var games=monitor.Library(latest,default);
        Check(games.Any(x=>x.Kind=="Мастерская"&&x.Game=="Orbital"&&x.Last!="—")&&games.Any(x=>x.Kind.Contains("остаток"))&&
            games.Any(x=>x.Platform=="Battle.net"&&x.Game=="Overdrive")&&games.Any(x=>x.Kind=="Моды")&&games.Any(x=>x.Platform=="Xbox")&&games.Any(x=>x.Platform=="Epic Games"),"Four libraries, manifest, orphan hint and mods");
        Check(games.Where(x=>x.Game=="Orbital").Sum(x=>x.Bytes)==237*KB,"No double counting");
        var drive=Path.GetPathRoot(root)!;
        List<Volume> Demo()=>[new(drive,"Проекты",500*GB,120*GB),new(@"C:\","Система",512*GB,40*GB),new(@"S:\","Архив",1800*GB,630*GB)];
        monitor.LogCleanup(root,true,2,12*MB,10*MB);
        monitor.LogCleanup(root,false,3,7*MB,0);
        List<string> alerts=[];
        int turn=0;
        List<Counter> ReadCounters()
        {
            ulong i=(ulong)Interlocked.Increment(ref turn);
            return [new(41,"Premiere Pro",1,i*36*MB),new(245,"Steam",2,i*20*MB),
                new(720,"Telegram",3,i*8*MB),new(818,"OneDrive",4,i*MB),new(914,"Diskly",5,i*97154)];
        }
        window=new MainWindow(monitor,Demo){WindowStartupLocation=WindowStartupLocation.Manual,Left=-4300,Top=0,ShowInTaskbar=false,
            SampleIo=ReadCounters,DiskKind=x=>x==@"S:\"?"HDD":"SSD",Notify=(t,m)=>alerts.Add(t)};
        window.Show();
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Find<RadioButton>("Pulse").IsChecked=true;
        Wait(()=>Find<ListBox>("SourcesList").Items.Count>=5);
        Check(Find<TextBlock>("Forecast").Text.Contains("24"),"Trend dashboard");
        Screenshot("monitor");
        Find<RadioButton>("ActivityTab").IsChecked=true;
        Wait(()=>Find<ListBox>("Writers").Items.Count==5&&Find<ListBox>("GrowthRows").Items.Count==4);
        Screenshot("activity");
        Check(Find<ListBox>("Writers").Items[0] is WriterRate {Name:"Premiere Pro"},"Process ranking and growing folders");
        Find<RadioButton>("Log").IsChecked=true;
        Find<DatePicker>("TravelDate").SelectedDate=DateTime.Today.AddDays(-4);
        Find<ComboBox>("Budget").SelectedIndex=3;
        Check(monitor.LimitBytes==GB && Find<TextBlock>("TravelHint").Text.Contains("#3 "),"Date picker and history limit");
        Screenshot("travel");
        var datePicker=Find<DatePicker>("TravelDate");
        datePicker.IsDropDownOpen=true;
        Wait(()=>datePicker.IsDropDownOpen);
        datePicker.IsDropDownOpen=false;
        Check(MainWindow.AtDate(snapshots,root,DateTime.Today.AddDays(-12))==null,"Travel never substitutes a future snapshot");
        Press("TravelDiff");
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ComboBox>("Earlier").SelectedItem!.ToString()!.StartsWith("#3 ")&&Find<ComboBox>("Later").SelectedItem!.ToString()!.StartsWith("#7 "),"Travel compares selected date to latest");
        Find<RadioButton>("Pulse").IsChecked=true;
        Find<RadioButton>("FlowTab").IsChecked=true;
        Wait(()=>Find<ListBox>("SourcesList").Items.Count>=5);
        Press("GoCompare");
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ListBox>("Rows").Items.Count==5,"Jump to compared files");
        Find<RadioButton>("Pulse").IsChecked=true;
        Find<RadioButton>("LibraryTab").IsChecked=true;
        Wait(()=>Find<ListBox>("Games").Items.Count>=7);
        Check(Find<TextBlock>("Best").Text.Contains(drive[..2]),"Prefer SSD respecting reserve");
        Screenshot("games");
        window.Width=960;window.Height=650;
        Press("Theme");Screenshot("games-small");Press("Theme");
        Find<TextBox>("Reserve").Text="30";
        Check(Find<TextBlock>("Best").Text.Contains("S:"),"Reserve changes recommendation");
        Find<RadioButton>("JournalTab").IsChecked=true;
        Check(Find<ListBox>("LedgerList").Items.Count==2&&Find<TextBlock>("CleanStats").Text.Contains("10 МБ"),"Ledger excludes recycled bytes");
        window.Width=960;window.Height=650;
        Find<RadioButton>("FlowTab").IsChecked=true;
        Wait(()=>Find<ListBox>("SourcesList").Items.Count>=5);
        Find<TextBox>("LimitGB").Text="130";
        Press("ToggleWatch");
        Check(window.Monitoring&&alerts.Count==1,"Threshold notification");
        Screenshot("monitor-small");
        Check(Find<RadioButton>("Clean").IsVisible && Find<StackPanel>("Navigation").ActualWidth>=Find<StackPanel>("Navigation").DesiredSize.Width-1,"Navigation fits compact window");
        Find<RadioButton>("ActivityTab").IsChecked=true;
        Wait(()=>Find<ListBox>("Writers").Items.Count==5);
        Screenshot("activity-small");
        Press("Theme");Screenshot("activity-light");Press("Theme");
        Find<RadioButton>("FlowTab").IsChecked=true;
        var task=window.WatchTick(true);
        Wait(()=>task.IsCompleted);
        task.GetAwaiter().GetResult();
        Check(monitor.History().Count==8&&alerts.Count==2,"Background snapshot and notification, no threshold spam");
        Press("ToggleWatch");
        Check(!window.Monitoring,"Stop monitoring");
        Press("ToggleWatch");
        var cancel=window.WatchTick(true);
        Press("ToggleWatch");
        Wait(()=>cancel.IsCompleted);
        Check(!window.Monitoring&&monitor.History().Count==8,"Cancel pending automatic snapshot");
        window.Close();
    }
    static void CleanUI(Func<List<Volume>> demo)
    {
        window = new MainWindow(lab,demo) { WindowStartupLocation=WindowStartupLocation.Manual,Left=-4200,Top=0,ShowInTaskbar=false };
        window.Show();
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Find<RadioButton>("Clean").IsChecked=true;
        Wait(()=>Find<Grid>("CleanupPanel").IsVisible);
        Check(Find<ListBox>("CleanFiles").Items.Count==4,"Recommendation UI");
        var all=Find<CheckBox>("AllShown");
        all.IsChecked=true;all.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(()=>Find<Button>("ChosenTab").Content.ToString()!.EndsWith("4"));
        var first=Find<ListBox>("CleanFiles");
        first.UpdateLayout();
        var box=GetChecks(first).First();
        box.IsChecked=false;box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(all.IsChecked==null && Find<Button>("ChosenTab").Content.ToString()!.EndsWith("3"),"Partial group and correct selected count");
        Screenshot("cleanup");
        Press("ChosenTab");
        Wait(()=>Find<Grid>("CleanupPanel").IsVisible && first.Items.Count==3);
        Find<RadioButton>("DupTab").IsChecked=true;
        Wait(()=>Find<Button>("HashButton").IsVisible);
        Press("HashButton");
        Wait(()=>Find<Grid>("CleanupPanel").IsVisible && first.Items.Count==3);
        Screenshot("duplicates");
        Press("LeaveOldest");
        Check(Find<Button>("ChosenTab").Content.ToString()!.EndsWith("5"),"Keep oldest copy");
        Press("LeaveNewest");
        Check(Find<Button>("ChosenTab").Content.ToString()!.EndsWith("5"),"Keep one of three duplicates");
        Find<RadioButton>("BrowseTab").IsChecked=true;
        Wait(()=>Find<Grid>("CleanupPanel").IsVisible);
        Find<TextBox>("Query").Text="файл";
        Wait(()=>first.Items.Count==228);
        Check(first.Items.Count>200,"Full search without overview limit");
        window.Close();
        window = new MainWindow(lab,demo) { WindowStartupLocation=WindowStartupLocation.Manual,Left=-4200,Top=0,Width=960,Height=650,ShowInTaskbar=false };
        window.Show();
        Wait(()=>Find<Button>("QuickChoice").IsVisible);
        Press("QuickChoice");
        Wait(()=>Find<Grid>("CleanupPanel").IsVisible && Find<ListBox>("CleanFiles").Items.Count==5);
        Check(true,"Selection persisted across restart");
        Screenshot("selected-small");
        bool simulated=false;
        var waitDialog=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(30)};
        waitDialog.Tick+=(_,_)=>{
            if(Application.Current.Windows.OfType<SimulationDialog>().FirstOrDefault() is not {} preview)return;
            waitDialog.Stop();
            preview.PlanName.Text="Без рабочих проектов";
            preview.AddPlan.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            simulated=preview.Plans.Items.Count==2 && preview.Choice?.Name=="Без рабочих проектов";
            preview.ApplyChoice.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        };
        waitDialog.Start();
        Press("SimulationButton");
        Wait(()=>simulated && Find<Grid>("CleanupPanel").IsVisible);
        Check(Find<ListBox>("CleanFiles").Items.Count==5 && !Application.Current.Windows.OfType<BatchDialog>().Any(),"Transfer scenario to marks without deleting");
        var demoFiles=lab.Catalog(lab.History()[0],default).Take(5).ToArray();
        const long gib=1L<<30;
        List<SpacePlan> examples=[new("Текущие галочки",demoFiles,16*gib,1,2,0,true),
            new("Кэш и загрузки",demoFiles,9*gib,0,0,0,false),new("Добавить старые сборки",demoFiles,30*gib,0,2,0,false)];
        var previewWindow=new SimulationDialog(examples.Skip(1).Select(a=>a.Save(a.Name)).ToList(),examples,98*gib,256*gib,@"D:\   ·   Тестовые данные"){Owner=window,ShowInTaskbar=false};
        previewWindow.Show();
        previewWindow.Plans.SelectedIndex=2;
        Check(previewWindow.AfterSpace.Text=="128 ГБ" && previewWindow.GameVerdict.Text.Contains("8 ГБ"),"Scenario comparison and game headroom");
        Screenshot("simulation",previewWindow);
        previewWindow.BinOnly.IsChecked=true;
        previewWindow.BinOnly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(previewWindow.AfterSpace.Text=="98 ГБ" && previewWindow.GameVerdict.Text.Contains("22 ГБ"),"Recycle bin changes game forecast");
        previewWindow.Close();
        var snap=lab.History().First();
        var dlg=new BatchDialog(Batch.Check(snap,lab.Catalog(snap,default).Take(4),[],new Progress<string>(),default)){Owner=window,ShowInTaskbar=false};
        dlg.Show();Screenshot("batch",dlg);
        dlg.Permanent.IsChecked=true;dlg.Permanent.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(!dlg.Accept.IsEnabled,"Permanent mode requires typed confirmation");
        dlg.Close();window.Close();
    }
    static IEnumerable<CheckBox> GetChecks(DependencyObject o)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(o);i++)
        {
            var c=VisualTreeHelper.GetChild(o,i);
            if(c is CheckBox b)yield return b;
            foreach(var child in GetChecks(c))yield return child;
        }
    }

    // Two virtual snapshots for the README. No files are created on the illustrated drive.
    static void ReadmeExample()
    {
        const long GB=1L<<30;
        work=Path.GetFullPath(Path.Combine("test-data",Guid.NewGuid().ToString("N")));
        Console.WriteLine(work);
        var demo=new Storage(work);
        demo.History();
        using(var sql=new SqliteConnection("Data Source="+Path.Combine(work,"history.sqlite3")+";Pooling=False"))
        {
            sql.Open();
            for(int i=1;i<=2;i++)
            {
                var files=new Dictionary<string,long>
                {
                    [@"Видео\Экспорт\Фильм.mkv"]=i==1?2:13,
                    [@"Загрузки\Редактор.msi"]=i==1?4:3,
                    [@"Библиотека\Материалы.vhdx"]=424
                };
                if(i==1)files[@"Архивы\Старый проект.zip"]=2;
                else files[@"Steam\steamapps\common\Orbital\world.pak"]=16;
                var folders=new Dictionary<string,long>();
                foreach(var (name,amount) in files)
                    for(var dir=Path.GetDirectoryName(name);!string.IsNullOrEmpty(dir);dir=Path.GetDirectoryName(dir))
                        folders[dir]=folders.GetValueOrDefault(dir)+amount;
                using var cr=sql.CreateCommand();
                cr.CommandText=@"INSERT INTO scans VALUES($id,'D:\',$stamp,$size,4,$folders,0,0,$free)";
                cr.Parameters.AddWithValue("$id",i);
                cr.Parameters.AddWithValue("$stamp",new DateTime(2026,12,23+i,18,0,0,DateTimeKind.Local).ToUniversalTime().Ticks);
                cr.Parameters.AddWithValue("$size",files.Values.Sum()*GB);
                cr.Parameters.AddWithValue("$folders",folders.Count);
                cr.Parameters.AddWithValue("$free",(512-files.Values.Sum())*GB);
                cr.ExecuteNonQuery();
                foreach(var (folder,rows) in new[]{(0,files),(1,folders)})
                    foreach(var (name,amount) in rows)
                    {
                        using var cmd=sql.CreateCommand();
                        cmd.CommandText="INSERT INTO items VALUES($id,$dir,$path,$size)";
                        cmd.Parameters.AddWithValue("$id",i);
                        cmd.Parameters.AddWithValue("$dir",folder);
                        cmd.Parameters.AddWithValue("$path",name);
                        cmd.Parameters.AddWithValue("$size",amount*GB);
                        cmd.ExecuteNonQuery();
                    }
            }
        }
        var app=new App();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        app.InitializeComponent();
        app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        window=new MainWindow(demo,()=>[new Volume(@"D:\","Проекты",512*GB,56*GB)])
        {WindowStartupLocation=WindowStartupLocation.Manual,Left=-4200,Top=0,ShowInTaskbar=false,Height=820};
        window.Show();
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Find<RadioButton>("Compare").IsChecked=true;
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ListBox>("Rows").Items.Cast<Entry>().Sum(e=>e.Difference)==24*GB,"README example matches the total");
        Screenshot("compare");
        window.Close();
        app.Shutdown();
    }

    static void UI(bool watchOnly=false)
    {
        var app = new App();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if(watchOnly){WatchUI();app.Shutdown();return;}
        ExportIcon();
        const long GB = 1024L * MB;
        List<Volume> all = [new(@"C:\","Система",512*GB,80*GB),new(@"D:\","Игры",1024*GB,62*GB),new(@"T:\","Проекты",256*GB,144*GB),
            new(@"X:\","Фото",500*GB,422*GB), new(@"Y:\","Резерв",2*1024*GB,601*GB)];
        int volumeCount = 3;
        List<Volume> Demo() => all.Take(volumeCount).ToList();
        window = new MainWindow(db, Demo) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-4200, Top=0, ShowInTaskbar=false };
        window.Show();
        Wait(() => Find<Grid>("Empty").Visibility == Visibility.Collapsed && Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<Button>("Export").IsVisible && Find<Button>("Export").IsEnabled,"Overview report action");
        Screenshot("overview");
        var disk=new DiskVitals(0,"North 970","C: D:","NVMe",1024*GB,0,42,8,1520,0,0,"SSD");
        var hdd=disk with {Number=1,Name="Archive",Volumes="S:",Bus="SATA",Kind="HDD",Wear=null,Starts=2500,StartsMax=50000,Parks=26000,ParksMax=300000};
        Check(hdd.Grade=="Отлично" && (hdd with {State=2}).Grade=="Плохо" && (hdd with{Parks=280000}).Grade=="Внимание" &&
            (disk with{State=5,Temp=null, Wear=null}).Grade=="Мало данных" && (disk with{ReadErrors=null}).Grade=="Хорошо","Disk health scale including mechanical cycles");
        Check(disk.Alert(null)==null && (disk with {Wear=9,ReadErrors=1}).Alert(disk)!=null,"Health deterioration");
        byte[] ata=new byte[516];
        ata[4]=16;ata[6]=5;ata[18]=194;ata[23]=39;ata[30]=197;ata[42]=198;ata[54]=9;ata[59]=85;
        ata[515]=unchecked((byte)-ata.Sum(x=>(int)x));
        var sata=DeviceSensors.DecodeAta(hdd with{Temp=null,Hours=null},ata);
        Check(sata is {Temp:39,Hours:85,Reallocated:0,Pending:0,Uncorrectable:0} &&
            (sata with{Pending=1}).Grade=="Внимание" && (sata with{PredictFailure=true}).Grade=="Плохо","SATA SMART sectors and failure prediction");
        ata[23]++;
        Check(DeviceSensors.DecodeAta(hdd,ata).Reallocated==null,"Invalid ATA checksum ignored");
        byte[] raw=new byte[560];
        raw[8]=3;raw[12]=2;raw[24]=40;raw[29]=2;raw[49]=59;raw[50]=1;raw[53]=14;raw[176]=44;
        var measured=DeviceSensors.Decode(disk,raw);
        Check(measured is {Temp:42,Wear:14,Hours:44,MediaErrors:0} && DeviceSensors.Decode(disk,raw[..80])==disk,"NVMe telemetry and truncated descriptor");
        Check((disk with{Temp=null,Hours=null,Wear=null,ReadErrors=null,WriteErrors=null,Denied=true}).Grade=="Мало данных","Missing sensor access is not good health");
        bool stopped=false;
        window.ReadVitals=async (line,token)=>{
            line("D"+System.Text.Json.JsonSerializer.Serialize(new[]{disk,sata with{State=1}}));
            for(int i=0;i<36;i++) line("R"+System.Text.Json.JsonSerializer.Serialize(new[]{new DiskRate(0,MB*(5+i%13),MB*(3+i%7))}));
            try{await Task.Delay(Timeout.Infinite,token);} finally {stopped=true;}
        };
        Find<RadioButton>("Health").IsChecked=true;
        Wait(()=>Find<Canvas>("SpeedCanvas").Children.Count==7);
        Check(Find<TextBlock>("SensorTemp").Text=="42 °C" && Find<TextBlock>("SensorWear").Text=="8 %","Health dashboard and throughput");
        Check(Find<TextBlock>("OverallGrade").Text=="Отлично","SSD health summary");
        Screenshot("health");
        Find<ComboBox>("DiskSelect").SelectedIndex=1;
        Check(Find<TextBlock>("OverallGrade").Text=="Внимание" && Find<TextBlock>("ParksText").Text.Contains("300"),"HDD counters");
        Screenshot("hdd");
        Check(Find<TextBlock>("SensorWear").Text=="0" && Find<TextBlock>("HealthWarning").IsVisible && Find<Canvas>("SpeedCanvas").Children.Count==0,"Mechanical sector counts and per-disk rates");
        Find<RadioButton>("Home").IsChecked=true;
        Wait(()=>stopped && Find<DockPanel>("ResultsView").IsVisible);

        Find<RadioButton>("PrefsTab").IsChecked=true;
        var choices=Find<ListBox>("AccentChoice");
        var samples=new HashSet<string>();
        foreach(int i in new[]{0,2,3,1})
        {
            choices.SelectedIndex=i;
            Press("ApplyOptions");
            var current=(MainWindow.Accent)choices.SelectedItem;
            using var small=BrandIcon.Small(current.Logo);
            using var buffer=new MemoryStream();
            small.Save(buffer);
            samples.Add(Convert.ToBase64String(buffer.ToArray()));
            Check(ReferenceEquals(window.Icon,current.Logo) && ReferenceEquals(Find<Image>("BrandMark").Source,current.Logo)
                && Preferences.Load(db.DataFolder).Accent==i,"Matching logo for "+current.Name);
        }
        Check(samples.Count==4,"Four distinct notification area icons");
        Press("Theme");
        Check(ReferenceEquals(window.Icon,Application.Current.FindResource("LogoMint")),"Logo survives theme change");
        Screenshot("accent-light");
        Press("Theme");
        Find<ComboBox>("CountChoice").SelectedIndex=1;
        Find<CheckBox>("Slim").IsChecked=true;
        Press("ApplyOptions");
        Wait(()=>Find<UniformGrid>("Drives").Columns==2);
        Check(window.Width==880 && Preferences.Load(db.DataFolder).Accent==1,"Personalization persistence and compact layout");
        Screenshot("options");
        Find<RadioButton>("GeneralTab").IsChecked=true;
        Find<CheckBox>("Economy").IsChecked=true;
        Press("ApplyOptions");
        Wait(()=>Find<Button>("CheckUpdate").IsVisible);
        Check(Preferences.Load(db.DataFolder) is {LowMemory:true,CheckAtStart:false,CompareOnScan:true} &&
            Find<TextBlock>("VersionText").Text=="Diskly 1.0.0","General settings, offline by default");
        Screenshot("general");
        Find<CheckBox>("Economy").IsChecked=false;
        Find<RadioButton>("LookTab").IsChecked=true;
        choices.SelectedIndex=0;
        Find<ComboBox>("CountChoice").SelectedIndex=2;
        Find<CheckBox>("Slim").IsChecked=false;
        Press("ApplyOptions");
        Find<RadioButton>("Home").IsChecked=true;
        Wait(()=>Find<DockPanel>("ResultsView").IsVisible);
        Check(window.Title=="Diskly","Window title only contains the product name");
        Check(Find<ListBox>("Rows").Items.Count == 6,"WPF overview results");
        var table = Find<ListBox>("Rows");
        void ToggleTop(bool on) {
            table.UpdateLayout();
            var select=GetChecks(table).First(b=>b.IsVisible);
            select.IsChecked=on;select.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Wait(()=>Find<Button>("QuickChoice").IsVisible==on && Find<DockPanel>("ResultsView").IsVisible);
        }
        ToggleTop(true); ToggleTop(false);
        Check(true,"Overview file check and uncheck");
        var trash = TrashButtons(table).First(b => b.IsVisible);
        bool confirmedPath = false;
        var entry = (Entry)trash.DataContext;
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(() =>
        {
            var dialog = app.Windows.OfType<ConfirmRecycle>().FirstOrDefault();
            if (dialog == null) return;
            confirmedPath = ((TextBlock)dialog.FindName("FullNameLabel")).Text == Path.Combine(root,entry.Relative);
            Screenshot("confirm",dialog);
            dialog.DialogResult = false;
        }));
        trash.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(confirmedPath && File.Exists(Path.Combine(root,entry.Relative)) && !entry.Recycled,"Recycle dialog shows exact path and cancel keeps file");
        var original = table.ItemsSource;
        table.ItemsSource = new[] {new Entry("video.mkv",null,123*GB)};
        window.Opacity = 0;
        Press("Maximize");
        Wait(() => window.WindowState == WindowState.Maximized);
        Press("Maximize");
        Wait(() => window.WindowState == WindowState.Normal && table.ActualWidth <= 1100);
        window.UpdateLayout();
        var size = Labels(table).First(t => t.Name == "SizeValue" && t.IsVisible);
        double x = size.TranslatePoint(new Point(),table).X;
        Check(size.Text == "123 ГБ" && x > 0 && x + size.ActualWidth <= table.ActualWidth && size.ActualWidth > 75,
            "Full size remains visible after maximize and restore");
        table.ItemsSource = original;
        window.Opacity = 1;
        Find<RadioButton>("Study").IsChecked = true;
        Wait(() => Find<Grid>("AnalysisPanel").IsVisible && Find<Canvas>("Mosaic").Children.Count > 0);
        Screenshot("map");
        Check(Find<Button>("ChangeMap").Content.ToString()=="Круговая","Circular map button label");
        Press("ChangeMap");
        Check(Find<Canvas>("Mosaic").Children.OfType<System.Windows.Shapes.Path>().Any(),"Circular map");
        Screenshot("ring");
        Press("ChangeMap");
        Check(TrashButtons(Find<ListBox>("Findings")).All(b=>!b.IsVisible || b.DataContext is Finding {Folder:false}),"No trash action on map folders");
        ((Button)Find<Canvas>("Mosaic").Children[0]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<Grid>("AnalysisPanel").IsVisible && Find<Button>("MapUp").IsEnabled);
        Check(Find<ListBox>("Findings").Items.Count == 2,"Interactive drill down");
        Press("MapUp");
        Wait(() => Find<Grid>("AnalysisPanel").IsVisible && !Find<Button>("MapUp").IsEnabled);
        Find<RadioButton>("CategoryMode").IsChecked = true;
        Wait(() => Find<ListBox>("Groups").IsVisible);
        Screenshot("categories");
        Check(Find<ListBox>("Groups").Items.Count >= 3,"Category browser");
        Find<RadioButton>("ReviewMode").IsChecked = true;
        Wait(() => Find<ListBox>("Groups").Items.Count == 2);
        Check(Find<ListBox>("Findings").Items.Count == 0,"No false warnings for fresh samples");
        Find<RadioButton>("Home").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Find<RadioButton>("FolderView").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ListBox>("Rows").Items.Count == 6,"Folder toggle");
        window.UpdateLayout();
        ToggleTop(true); ToggleTop(false);
        Check(true,"Overview folder check and uncheck");
        Check(!TrashButtons(table).Any(b => b.IsVisible),"Folder rows do not offer recycling");
        Find<RadioButton>("FileView").IsChecked = true;
        Find<RadioButton>("Log").IsChecked = true;
        Wait(() => Find<DockPanel>("HistoryView").IsVisible);
        Screenshot("history");
        Check(Find<Canvas>("Chart").Children.OfType<System.Windows.Shapes.Ellipse>().Count() == 4,"Drive history graph");
        Find<RadioButton>("Compare").IsChecked = true;
        var chooser = Find<ComboBox>("Earlier");
        chooser.IsDropDownOpen = true;
        Wait(() => chooser.ItemContainerGenerator.ContainerFromIndex(1) != null);
        chooser.IsDropDownOpen = false;
        Find<ComboBox>("Earlier").SelectedIndex = 1;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<Button>("Export").IsVisible && Find<Button>("Export").IsEnabled,"Comparison report action");
        Screenshot("compare");
        Check(TrashButtons(table).Any(b => b.IsVisible) && TrashButtons(table).All(b => !b.IsVisible || b.DataContext is Entry {After:not null}),"No recycle action on removed files");
        Press("Theme");
        Wait(() => db.LightTheme());
        Screenshot("compare-light");
        Press("Theme");
        Check(Find<ListBox>("Rows").Items.Count == 6,"Compare non-adjacent scans");
        Find<ComboBox>("Filter").SelectedIndex = 3;
        Check(Find<ListBox>("Rows").Items.Count == 2,"Filter additions");
        Find<ComboBox>("Scopes").SelectedIndex = 1;
        Wait(() => Find<Grid>("Empty").IsVisible);
        Check(Find<ComboBox>("Later").Items.Count == 1,"First scan guidance");
        Find<RadioButton>("Home").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Find<Button>("ScanButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<RadioButton>("Compare").IsChecked == true && Find<DockPanel>("ResultsView").IsVisible);
        Check(Find<ListBox>("Rows").Items.Count == 0,"Automatic comparison on rescan");
        Find<RadioButton>("Home").IsChecked = true;
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        int count = db.History().Count;
        Find<Button>("ScanButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Find<Button>("Cancel").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<DockPanel>("ResultsView").IsVisible && Find<Button>("ScanButton").IsEnabled);
        Check(db.History().Count == count, "Cancel from WPF does not commit");
        var card = (RadioButton)Find<System.Windows.Controls.Primitives.UniformGrid>("Drives").Children[0];
        Find<RadioButton>("Home").IsChecked = true;
        card.IsChecked = true;
        card.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Wait(() => Find<Grid>("Empty").IsVisible);
        Screenshot("empty");
        Press("Theme");
        Wait(() => db.LightTheme());
        Screenshot("light");
        Check(new Storage(Path.Combine(work,"db")).LightTheme(), "Light preference saved");
        Press("NextDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"D:\","Next disk");
        Press("PrevDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"C:\","Previous disk");
        volumeCount = 5;
        Press("Refresh");
        Wait(() => Find<Button>("Refresh").IsEnabled);
        Press("PrevDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"Y:\","Five drives, wrap around");
        for (int i = 0; i < 4; i++) Press("NextDrive");
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"X:\","Rapid cycling to fourth disk");
        Screenshot("carousel");
        var viewport = Find<Grid>("Viewport");
        viewport.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice,0,-120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"Y:\","Wheel advances carousel");
        viewport.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),0,Key.Left)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Wait(() => Find<UniformGrid>("Drives").Children.Count == 3);
        Check(Find<TextBlock>("Scope").Text == @"X:\","Keyboard moves back");
        Press("Theme");
        volumeCount = 1;
        Press("Refresh");
        Wait(() => Find<Button>("Refresh").IsEnabled);
        Check(!Find<StackPanel>("Pager").IsVisible && Find<TextBlock>("Scope").Text == @"C:\", "One disk after disconnect");
        Press("Theme");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Wait(() => window.ActualWidth <= window.MinWidth + 2);
        Screenshot("compact");
        window.Opacity = 0;
        Press("Maximize");
        Wait(() => window.WindowState == WindowState.Maximized);
        Check(Find<Border>("Frame").CornerRadius.TopLeft == 0,"Maximize without rounded corners");
        Console.WriteLine($"Window {window.ActualWidth} x {window.ActualHeight} vs work area {SystemParameters.WorkArea}");
        Check(Math.Abs(window.ActualHeight - SystemParameters.WorkArea.Height) < 2 &&
            Math.Abs(window.ActualWidth - SystemParameters.WorkArea.Width) < 2, "Maximized window fits working area");
        Press("Maximize");
        Wait(() => window.WindowState == WindowState.Normal);
        Check(Find<Border>("Frame").CornerRadius.TopLeft > 0,"Restore rounding");
        Press("Minimize");
        Wait(() => window.WindowState == WindowState.Minimized);
        Press("Exit");
        Check(!window.IsVisible,"Minimize and close");
        window = new MainWindow(db, Demo) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-4200, Top=0, ShowInTaskbar=false };
        window.Show();
        Wait(() => Find<Button>("Refresh").IsEnabled && Find<DockPanel>("ResultsView").IsVisible);
        Check(((SolidColorBrush)Find<Border>("Frame").Background).Color.R > 200,"Theme restored at startup");
        window.Close();
        window = new MainWindow(new Storage(Path.Combine(work,"archive")), Demo) { WindowStartupLocation=WindowStartupLocation.Manual, Left=-4200, Top=0, ShowInTaskbar=false };
        window.Show();
        Wait(() => Find<DockPanel>("ResultsView").IsVisible);
        Find<RadioButton>("Study").IsChecked = true;
        Wait(() => Find<Grid>("AnalysisPanel").IsVisible);
        Find<RadioButton>("ReviewMode").IsChecked = true;
        Wait(() => Find<ListBox>("Groups").Items.Count == 2);
        Find<ListBox>("Groups").SelectedIndex = 1;
        Screenshot("review");
        window.Close();
        CleanUI(Demo);
        FastChecks();
        WatchUI();
        app.Shutdown();
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if(args is ["--check-release"])
            {
                var latest=Updates.Check(default).GetAwaiter().GetResult();
                Console.WriteLine($"Stable release {latest.Number}, supported assets {latest.Files.Count}");
                return 0;
            }
            if(args is ["--memory"]){AllocationSample();return 0;}
            if(args is ["--sensors"])
            {
                foreach(bool helper in new[]{false,true})
                {
                    using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    bool received=false;
                    void Report(string line)
                    {
                        if(line[0]!='D')return;
                        foreach(var d in System.Text.Json.JsonSerializer.Deserialize<DiskVitals[]>(line[1..])!)
                            Console.WriteLine($"Helper={helper} {d.Media} {d.Bus} denied={d.Denied} temp={d.Temp} wear={d.Wear} hours={d.Hours} realloc={d.Reallocated} pending={d.Pending} failed={d.Uncorrectable} health={d.Grade}");
                        received=true;
                        stop.Cancel();
                    }
                    try { (helper?DriveProbe.Helper(Report,stop.Token,false):DriveProbe.Stream(Report,stop.Token)).GetAwaiter().GetResult(); }
                    catch(OperationCanceledException) when(received){}
                    Check(received,"Read-only drive sensor query");
                }
                return 0;
            }
            if (args is ["--readme"]){ReadmeExample();return 0;}
            if (args is ["--watch-only"])
            {
                work=Path.GetFullPath(Path.Combine("test-data",Guid.NewGuid().ToString("N")));
                Console.WriteLine(work);
                FastChecks();
                UI(watchOnly:true);
                return 0;
            }
            if (args is ["--recycle-fixture"])
            {
                RecycleTest(Path.GetFullPath("test-data"),true);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--compact-copy")
            {
                var location = Path.GetFullPath(args[1]);
                if (!File.Exists(Path.Combine(location,"history.sqlite3")) || Path.GetFileName(location) != "migration-copy")
                    throw new ArgumentException("Expected a separate migration-copy directory.");
                var storage = new Storage(location);
                var original = storage.History();
                Console.WriteLine($"Before {storage.DatabaseBytes}, scans {original.Count}");
                storage.Optimize(new Progress<string>(Console.WriteLine),default);
                Check(storage.History().SequenceEqual(original),"All scan headers retained");
                Console.WriteLine($"After {storage.DatabaseBytes}");
                return 0;
            }
            work = Path.GetFullPath(args[0]);
            root = Path.Combine(work,"scope");
            if (!Directory.Exists(Path.Combine(root,"junction")) || Directory.GetFiles(root).Length > 0) return 2;
            try
            {
                Core();
                CleanupTests();
                UI();
            }
            finally
            {
                foreach(string file in temporarySamples)File.Delete(file);
            }
            Check(!temporarySamples.Any(File.Exists),"Large temporary samples removed");
            Console.WriteLine(work);
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
    }
}
