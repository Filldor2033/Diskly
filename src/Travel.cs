using Microsoft.Data.Sqlite;
using System.Windows;
using System.Windows.Controls;

namespace Diskly;

public sealed partial class Storage
{
    internal static readonly long[] Budgets=[0,256L<<20,512L<<20,1L<<30,2L<<30,5L<<30];
    string LimitFile=>Path.Combine(data,"budget.txt");
    internal long LimitBytes
    {
        get
        {
            if(!File.Exists(LimitFile))return 0;
            if(long.TryParse(File.ReadAllText(LimitFile),out var n)&&Budgets.Contains(n))return n;
            throw new IOException("Не удалось прочитать лимит. Выберите его заново в истории.");
        }
        set
        {
            if(!Budgets.Contains(value))throw new ArgumentOutOfRangeException(nameof(value));
            string tmp=LimitFile+".tmp";
            File.WriteAllText(tmp,value.ToString());
            File.Move(tmp,LimitFile,true);
        }
    }
    void ApplyLimit(SqliteConnection db)
    {
        long bytes=LimitBytes;
        if(bytes>0)SetPageLimit(db,bytes);
    }
    internal static void SetPageLimit(SqliteConnection db,long bytes)
    {
        using var size=Command(db,"PRAGMA main.page_size");
        long pages=bytes/(long)size.ExecuteScalar()!;
        if(pages<1)throw new IOException("Лимит меньше страницы SQLite.");
        using var cap=Command(db,$"PRAGMA main.max_page_count={pages}");
        if((long)cap.ExecuteScalar()!>pages)
            throw new IOException("База уже больше лимита. Увеличьте лимит или освободите место в истории и сожмите базу.");
    }
}

public partial class MainWindow
{
    bool changingTravel;
    Snapshot? travel;
    internal static Snapshot? AtDate(IEnumerable<Snapshot> items,string path,DateTime day)=>
        items.Where(s=>s.SameScope(path)&&new DateTime(s.UtcTicks,DateTimeKind.Utc).ToLocalTime().Date<=day.Date)
            .OrderByDescending(s=>s.UtcTicks).ThenByDescending(s=>s.Id).FirstOrDefault();

    void PrepareTravel()
    {
        changingTravel=true;
        try
        {
            try{Budget.SelectedIndex=Array.IndexOf(Storage.Budgets,store.LimitBytes);}
            catch(Exception e) when(Storage.AccessError(e)){Budget.SelectedIndex=-1;}
            string scope=TravelPath()??root;
            var options=history.Select(s=>s.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            TravelScope.Tag=options;
            TravelScope.ItemsSource=options.Select(x=>Display.ShortPath(x,30)).ToList();
            TravelScope.SelectedIndex=options.Count==0?-1:Math.Max(0,options.FindIndex(s=>s.Equals(scope,StringComparison.OrdinalIgnoreCase)));
            if(TravelDate.SelectedDate==null)TravelDate.SelectedDate=DateTime.Today.AddDays(-1);
        }
        finally{changingTravel=false;}
        UpdateTravel();
    }
    void BudgetChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||changingTravel||Budget.SelectedIndex<0)return;
        try
        {
            store.LimitBytes=Storage.Budgets[Budget.SelectedIndex];
            UpdateTravel();
        }
        catch(Exception ex){Error(ex);PrepareTravel();}
    }
    void TravelChanged(object sender,SelectionChangedEventArgs e)
    {
        if(ready&&!changingTravel)UpdateTravel();
    }
    string? TravelPath()=>TravelScope.Tag is List<string> options && TravelScope.SelectedIndex>=0
        && TravelScope.SelectedIndex<options.Count ? options[TravelScope.SelectedIndex]:null;
    void UpdateTravel()
    {
        string scope=TravelPath()??"";
        if(scope!="")ChartDrive.SelectedItem=Path.GetPathRoot(scope);
        var latest=history.FirstOrDefault(x=>x.SameScope(scope));
        travel=TravelDate.SelectedDate is {} day?AtDate(history,scope,day):null;
        TravelScope.ToolTip=scope;
        TravelShow.IsEnabled=travel!=null;
        TravelDiff.IsEnabled=travel!=null&&latest!=null&&travel.Id<latest.Id;
        TravelHint.Text=travel==null?"До конца выбранного дня в этой области ещё не было снимков.":
            (new DateTime(travel.UtcTicks,DateTimeKind.Utc).ToLocalTime().Date==TravelDate.SelectedDate?.Date?"Последний за день":"Ближайший ранее")+
            "   ·   "+travel.Caption+(TravelDiff.IsEnabled?"   →   №"+latest!.Id+"   ·   "+Display.Delta(latest.Bytes-travel.Bytes):"   ·   Последний снимок");
        if(Budget.SelectedIndex>0&&store.DatabaseBytes>=Storage.Budgets[Budget.SelectedIndex])
            TravelHint.Text="Достигнут лимит истории. Для новых снимков увеличьте лимит или сожмите базу.";
        TravelHint.ToolTip=TravelHint.Text;
    }
    void TravelOpen(object sender,RoutedEventArgs e)
    {
        if(travel==null)return;
        selected=travel;root=selected.Root;SyncScope();Home.IsChecked=true;
    }
    void TravelCompare(object sender,RoutedEventArgs e)
    {
        if(travel==null)return;
        long before=travel.Id;
        root=travel.Root;selected=history.First(s=>s.SameScope(root));
        configuring=true;FileView.IsChecked=true;Compare.IsChecked=true;configuring=false;
        Render();
        int i=earlierOptions.FindIndex(x=>x.Id==before);
        if(i>=0)Earlier.SelectedIndex=i;
    }
}
