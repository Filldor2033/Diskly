using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Diskly;

internal class ChoiceLine(DiskFile file,string scope,bool marked,string? blocked,string? version)
{
    public DiskFile File => file;
    public string Path => System.IO.Path.Combine(scope,file.Relative)+"\n"+file.ModifiedLabel;
    public bool Marked {get;set;}=marked;
    public bool Enabled => blocked==null;
    public string Description => (version??blocked??file.DateLabel)+"   ·   "+file.Relative;
}

public partial class MainWindow
{
    bool Cleaning=>Clean.IsChecked==true;
    int Tool=>BrowseTab.IsChecked==true?1:ProjectsTab.IsChecked==true?2:DupTab.IsChecked==true?3:
        SelectedTab.IsChecked==true?4:DriversTab.IsChecked==true?5:0;
    Snapshot? choiceScope, catalogScope;
    List<DiskFile> catalog=[];
    List<FileGroup> buckets=[];
    List<FileGroup>? copies;
    int skippedCopies;
    bool batchRunning, populating;
    string prefix="";
    readonly Dictionary<string,long> picked=new(StringComparer.Ordinal);
    readonly HashSet<string> gone=new(StringComparer.Ordinal);
    HashSet<string> guards=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,int> selectedFolderCounts=new(StringComparer.Ordinal);
    readonly Dictionary<string,int> knownFolderCounts=new(StringComparer.Ordinal);
    readonly DispatcherTimer debounce=new(){Interval=TimeSpan.FromMilliseconds(240)};
    bool viewPicks;

    void SetSelectionScope(Snapshot scan)
    {
        if(choiceScope==scan)return;
        choiceScope=scan;
        picked.Clear();gone.Clear();knownFolderCounts.Clear();selectedFolderCounts.Clear();
        catalog=[];catalogScope=null;copies=null;prefix="";
        try
        {
            guards=new(store.LoadSet(store.ProtectedPath),StringComparer.OrdinalIgnoreCase);
            foreach(string item in store.LoadSet(store.ChoicePath(scan)))
            {
                int i=item.IndexOf('\t');
                if(i>0&&long.TryParse(item.AsSpan(0,i),out long size)&&size>=0) picked[item[(i+1)..]]=size;
            }
        }
        catch(Exception ex){Error(ex);}
        UpdateTotals();
    }

    void SaveMarks()
    {
        if(choiceScope==null)return;
        try { store.SaveSet(store.ChoicePath(choiceScope),picked.Select(p=>p.Value+"\t"+p.Key)); }
        catch(Exception e){Error(e);}
        UpdateTotals();
    }
    void ForgetPath(string relative)
    {
        if(choiceScope!=selected)return;
        gone.Add(relative);picked.Remove(relative);copies=null;SaveMarks();
    }
    void MarkOverview(List<Entry> rows)
    {
        if(Folders)
        {
            selectedFolderCounts.Clear();
            foreach(string path in picked.Keys)
                for(string? dir=Path.GetDirectoryName(path);!string.IsNullOrEmpty(dir);dir=Path.GetDirectoryName(dir))
                    selectedFolderCounts[dir]=selectedFolderCounts.GetValueOrDefault(dir)+1;
        }
        foreach(var row in rows)
        {
            int n=selectedFolderCounts.GetValueOrDefault(row.Relative);
            row.Marked=!Folders ? picked.ContainsKey(row.Relative) : n==0 ? false :
                n==knownFolderCounts.GetValueOrDefault(row.Relative)?true:null;
        }
        QuickChoice.Content=$"Выбрано · {Display.Count(picked.Count)}";
        QuickChoice.Visibility=Show(picked.Count>0);
    }
    void UpdateTotals()
    {
        long bytes=picked.Values.Sum();
        ChosenTab.Content="Выбранные · "+Display.Count(picked.Count);
        SelectedSize.Text=Tool==5?"Драйверы · только просмотр":$"Выбрано {Display.Count(picked.Count)}   ·   {Display.Size(bytes)}";
        CleanupHint.Text=Tool==5?"Системные пакеты защищены от удаления.":(selected?.Free is long avail ?
           $"На снимке свободно {Display.Size(avail)}    ·    Оценка на диске в симуляторе" : "Итоговый объём будет проверен перед удалением.");
        if(selected is {} s && s.Missed+s.Links>0 && Tool!=5) CleanupHint.Text+="    ·    Пропуски: "+(s.Missed+s.Links);
        CleanupHint.ToolTip=CleanupHint.Text;
        ClearPicks.IsEnabled=BatchButton.IsEnabled=picked.Count>0;
        SimulationButton.Visibility=ClearPicks.Visibility=BatchButton.Visibility=Show(Tool!=5);
        SimulationButton.IsEnabled=picked.Count>0 || (selected!=null && scenarios.TryGetValue((selected.Id,selected.UtcTicks),out var plans) && plans.Count>0);
        SimulationButton.ToolTip=SimulationButton.IsEnabled?"Сравнить сценарии без удаления файлов":"Сначала отметьте файлы";
        if(Rows.ItemsSource is List<Entry> entries && !Cleaning)
        {
            MarkOverview(entries);Rows.Items.Refresh();
        }
    }

    async void PickOverview(object sender,RoutedEventArgs e)
    {
        if(sender is not CheckBox {DataContext:Entry {After:long bytes} row} box||selected is not {} snap||!row.CanPick)return;
        SetSelectionScope(snap);
        bool add=box.IsChecked==true;
        try
        {
            if(Folders)
            {
                active?.Cancel();
                using var cts=active=new CancellationTokenSource();
                Lock(true);Busy("Проверяем содержимое папки…",true);
                try
                {
                    var items=await Task.Run(()=>store.Catalog(snap,cts.Token,row.Relative+"\\"));
                    if(cts.IsCancellationRequested)return;
                    knownFolderCounts[row.Relative]=items.Count;
                    int excluded=0;
                    foreach(var f in items)
                    {
                        if(add && Blocked(f)!=null){excluded++;continue;}
                        SetMark(f.Relative,f.Bytes,add);
                    }
                    if(excluded>0)MessageBox.Show(this,$"Защищённых или недоступных файлов пропущено: {excluded}.","Diskly");
                }
                finally
                {
                    if(active==cts)active=null;
                    Lock(false); Working.Visibility=Empty.Visibility=Visibility.Collapsed;
                    ResultsView.Visibility=Visibility.Visible;
                }
            }
            else
            {
                if(add && Blocked(new(row.Relative,bytes,0,0,0)) is string reason) throw new IOException(reason);
                if(add)store.EnsureUnprotected(Path.Combine(snap.Root,row.Relative));
                SetMark(row.Relative,bytes,add);
            }
            SaveMarks();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){Error(ex);}
        finally {if(!closing)UpdateTotals();}
    }

    void SetMark(string path,long bytes,bool value)
    {
        if(value)picked[path]=bytes;else picked.Remove(path);
    }
    void OpenPicks(object sender,RoutedEventArgs e)
    {
        if(!Cleaning){viewPicks=true;Clean.IsChecked=true;}
        else SelectedTab.IsChecked=true;
    }
    void CleanShortcut(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.K||Keyboard.Modifiers!=ModifierKeys.Control||!ready||!Navigation.IsEnabled||history.Count==0)return;
        e.Handled=true;
        configuring=true;BrowseTab.IsChecked=true;Clean.IsChecked=true;configuring=false;
        prefix="";focusSearch=true;Render();
    }
    bool focusSearch;
    void OpenCleanup()
    {
        Heading.Text="Центр очистки";
        if(history.Count==0){EmptyState("Сначала создайте снимок","Выберите диск или папку в обзоре. Сканирование не изменяет файлы.");return;}
        configuring=true;
        if(viewPicks){SelectedTab.IsChecked=true;viewPicks=false;}
        selected??=history[0];
        StudySnapshot.ItemsSource=history.Select(s=>$"{Display.ShortPath(s.Root,22)}   ·   {s.Caption}").ToList();
        StudySnapshot.SelectedIndex=history.IndexOf(selected);
        StudySnapshot.Visibility=Visibility.Visible;
        configuring=false;
        ChangeCleanSnapshot();
    }
    void ChangeCleanSnapshot()
    {
        selected=history[StudySnapshot.SelectedIndex];root=selected.Root;
        StudySnapshot.ToolTip=root;SyncScope();SetSelectionScope(selected);
        ResetMode();
    }
    void ChangeTool(object sender,RoutedEventArgs e)
    {
        if(ready&&Cleaning&&!configuring)ResetMode();
    }
    void ResetMode()
    {
        debounce.Stop();prefix="";Query.Clear();debounce.Stop();
        LoadCleanup();
    }
    void QueryChanged(object sender,TextChangedEventArgs e)
    {
        if(!ready||!Cleaning)return;
        QueryHint.Visibility=Show(Query.Text.Length==0);
        debounce.Stop();debounce.Tick-=SearchNow;debounce.Tick+=SearchNow;debounce.Start();
    }
    void SearchNow(object? sender,EventArgs e)
    {
        debounce.Stop();
        if(Cleaning&&CleanupPanel.IsVisible)FilterGroups();
    }
    void ResetQuery(object sender,RoutedEventArgs e)=>Query.Clear();
    void FindCopies(object sender,RoutedEventArgs e)=>LoadCleanup(true);
    void CleanUpFolder(object sender,RoutedEventArgs e)
    {
        var up=Path.GetDirectoryName(prefix.TrimEnd('\\'));
        prefix=string.IsNullOrEmpty(up)?"":up+"\\";
        LoadCleanup();
    }
    void EnterGroup(object sender,RoutedEventArgs e)
    {
        if(CleanGroups.SelectedItem is not FileGroup {Folder:string f}||string.IsNullOrEmpty(f))return;
        prefix=f+"\\";LoadCleanup();
    }
    async void LoadCleanup(bool hash=false)
    {
        if(selected is not {} snap||closing)return;
        active?.Cancel();
        using var cts=active=new CancellationTokenSource();
        var token=cts.Token;
        int mode=Tool;
        string folderPrefix=prefix;
        Busy(mode==5?"Читаем список драйверов Windows…":hash?"Сверяем содержимое файлов…":"Готовим список файлов…",true);
        var progress=new Progress<string>(s=>{if(active==cts)Details.Text=s;});
        try
        {
            if(mode==5)
            {
                var packages=await Task.Run(()=>Drivers.Inspect(token),token);
                token.ThrowIfCancellationRequested();
                DriverRows.ItemsSource=packages;
                if(packages.Count==0)MessageBox.Show(this,"Пакетов с несколькими версиями не найдено.","Diskly");
            }
            else
            {
                if(catalogScope!=snap)
                {
                    var rows=await Task.Run(()=>store.Catalog(snap,token),token);
                    token.ThrowIfCancellationRequested();
                    catalog=rows;catalogScope=snap;
                    if(picked.Count>0)
                    {
                        var valid=rows.Where(f=>picked.TryGetValue(f.Relative,out long n)&&n==f.Bytes&&Blocked(f)==null).ToList();
                        if(valid.Count!=picked.Count){picked.Clear();foreach(var f in valid)picked[f.Relative]=f.Bytes;SaveMarks();}
                    }
                }
                var files=catalog;
                if(mode==3)
                {
                    if(hash)
                    {
                        long minimum=MinBytes.SelectedIndex switch{0=>1,2=>100L<<20,_=>1L<<20};
                        var result=await Task.Run(()=>Inspection.Duplicates(snap,files,minimum,progress,token),token);
                        token.ThrowIfCancellationRequested();
                        copies=result.Groups;skippedCopies=result.Skipped;
                    }
                    buckets=copies??[];
                }
                else if(mode==4)BuildSelection();
                else
                {
                    var result=await Task.Run(()=>CatalogView.Groups(snap,files,mode,folderPrefix,token),token);
                    token.ThrowIfCancellationRequested();
                    buckets=result;
                }
            }
            SplitPanel.Visibility=QueryBox.Visibility=Show(mode!=5);
            DriverPanel.Visibility=Show(mode==5);
            DupOptions.Visibility=Show(mode==3);
            UpFolder.Visibility=Show(prefix.Length!=0);
            ChosenTab.SetResourceReference(ForegroundProperty,mode==4?"Blue":"Muted");
            if(mode!=5)FilterGroups();
            UpdateTotals();
            Working.Visibility=Visibility.Collapsed;CleanupPanel.Visibility=Visibility.Visible;
            if(focusSearch){focusSearch=false;Query.Focus();}
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!token.IsCancellationRequested)EmptyState("Не удалось открыть раздел",ex.Message);}
        finally{if(active==cts)active=null;}
    }
    void BuildSelection()
    {
        var g=new FileGroup("Выбранные файлы","Общий список для этого снимка. Отметки сохраняются между запусками.","К проверке");
        foreach(var f in catalog)if(picked.ContainsKey(f.Relative))g.Add(f);
        g.Sort();buckets=g.Files.Count==0?[]:[g];
    }
    string SearchTerm=>Query.Text.Trim().Replace('/','\\');
    void FilterGroups()
    {
        string q=SearchTerm;
        var list=q==""?buckets:buckets.Where(g=>g.Label.Contains(q,StringComparison.OrdinalIgnoreCase)||
            g.Files.Any(f=>f.Relative.Contains(q,StringComparison.OrdinalIgnoreCase))).ToList();
        GroupHeading.Text=Tool switch {
            0=>"Что стоит проверить",1=>prefix==""?"Папки и файлы":Display.ShortPath(prefix,26),
            2=>"Сначала старые проекты",3=>copies==null?"Поиск по содержимому":$"Групп {list.Count}   ·   Пропуски {skippedCopies}",_=>"Ваш выбор"};
        GroupHeading.ToolTip=Tool==3?"Пропущены ссылки, изменившиеся и недоступные файлы с совпадающими размерами.":Path.Combine(root,prefix);
        populating=true;CleanGroups.ItemsSource=list;CleanGroups.SelectedIndex=list.Count==0?-1:0;populating=false;
        DrawGroup();
    }
    void PickGroup(object sender,SelectionChangedEventArgs e){if(!populating)DrawGroup();}
    string? Blocked(DiskFile f)
    {
        if(gone.Contains(f.Relative))return "Уже удалён";
        var full=Path.Combine(root,f.Relative);
        if(Storage.Protected(guards,full))return "Под защитой";
        if(full.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows)+"\\",StringComparison.OrdinalIgnoreCase)
            ||full.StartsWith(AppContext.BaseDirectory,StringComparison.OrdinalIgnoreCase)
            ||full.Contains(@"\$Recycle.Bin\",StringComparison.OrdinalIgnoreCase)
            ||full.Contains(@"\System Volume Information\",StringComparison.OrdinalIgnoreCase))return "Системный путь";
        return null;
    }
    List<ChoiceLine> shown=[];
    void DrawGroup()
    {
        var group=CleanGroups.SelectedItem as FileGroup;
        Tools.Visibility=Show(group!=null);
        if(group==null)
        {
            shown=[];CleanFiles.ItemsSource=null;
            GroupTitle.Text=SearchTerm!=""?"Совпадений нет":Tool switch{
                0=>"Подходящих файлов нет",3=>copies==null?"Найти одинаковые файлы":"Копий не найдено",4=>"Пока ничего не выбрано",_=>"Список пуст"};
            GroupNote.Text=SearchTerm!=""?"Измените запрос или очистите строку поиска.":Tool switch{
                3=>"Выберите минимальный размер и нажмите «Найти копии». Проверим одинаковые размеры, затем SHA-256. Ссылки и защищённые системные файлы пропускаются.",
                4=>"Отметьте файлы в обзоре или в соседних вкладках.",_=>"Откройте «Все файлы» или выберите другой снимок."};
            return;
        }
        var q=SearchTerm;
        bool all=group.Label.Contains(q,StringComparison.OrdinalIgnoreCase);
        shown=group.Files.Where(f=>all||f.Relative.Contains(q,StringComparison.OrdinalIgnoreCase))
            .Select(f=>new ChoiceLine(f,root,picked.ContainsKey(f.Relative),group.Versions!=null?"Сравнение версий":Blocked(f),group.Versions?.GetValueOrDefault(f.Relative))).ToList();
        RefreshGroupCount();
        string? scope=group.Folder;
        IntoFolder.Visibility=Show(!string.IsNullOrEmpty(scope)&&scope+"\\"!=prefix);
        ProtectButton.Visibility=Show(!string.IsNullOrEmpty(scope));
        ProtectButton.Content=scope!=null&&guards.Contains(Path.Combine(root,scope))?"Снять защиту":"Защитить";
        LeaveOldest.Visibility=LeaveNewest.Visibility=Show(Tool==3&&group.Versions==null&&group.Latest==0&&all);
        GroupTitle.Text=group.Label+"    ·    "+group.Size;
        GroupTitle.ToolTip=group.Label;
        GroupNote.Text=group.Note;
        CleanFiles.ItemsSource=shown;
    }
    void RefreshGroupCount()
    {
        int n=shown.Count(f=>f.Marked),allowed=shown.Count(f=>f.Enabled);
        AllShown.Content=$"Выбрано {Display.Count(n)} из {Display.Count(shown.Count)}";
        AllShown.IsEnabled=allowed>0;
        AllShown.IsChecked=n==0?false:n==allowed?true:null;
    }
    void RevealClean(object sender,RoutedEventArgs e)=>ShowInExplorer(((ChoiceLine)((Button)sender).DataContext).File.Relative);
    void ChangedMarks()
    {
        SaveMarks();
        if(Tool==4){BuildSelection();FilterGroups();}
        else DrawGroup();
    }
    void ToggleSingle(object sender,RoutedEventArgs e)
    {
        var box=(CheckBox)sender;
        if(box.DataContext is not ChoiceLine {Enabled:true} item)return;
        item.Marked=box.IsChecked==true;
        SetMark(item.File.Relative,item.File.Bytes,item.Marked);
        if(Tool==4)ChangedMarks();
        else { SaveMarks();RefreshGroupCount(); }
    }
    void ToggleShown(object sender,RoutedEventArgs e)
    {
        foreach(var item in shown.Where(i=>i.Enabled))SetMark(item.File.Relative,item.File.Bytes,AllShown.IsChecked==true);
        ChangedMarks();
    }
    void ClearMarks(object sender,RoutedEventArgs e){picked.Clear();ChangedMarks();}
    void ChooseCopies(object sender,RoutedEventArgs e)
    {
        int keep=sender==LeaveOldest?shown.Count-1:0;
        for(int i=0;i<shown.Count;i++)if(shown[i].Enabled)SetMark(shown[i].File.Relative,shown[i].File.Bytes,i!=keep);
        ChangedMarks();
    }
    void ProtectFolder(object sender,RoutedEventArgs e)
    {
        if(CleanGroups.SelectedItem is not FileGroup {Folder:string f}||string.IsNullOrEmpty(f))return;
        var path=Path.Combine(root,f);
        try
        {
            var next=new HashSet<string>(guards,StringComparer.OrdinalIgnoreCase);
            if(!next.Remove(path))next.Add(path);
            store.SaveSet(store.ProtectedPath,next);guards=next;
            foreach(string p in picked.Keys.Where(p=>Storage.Protected(guards,Path.Combine(root,p))).ToArray())picked.Remove(p);
            ChangedMarks();
        }
        catch(Exception ex){Error(ex);}
    }
}
