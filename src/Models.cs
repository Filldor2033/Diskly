using System.Globalization;
using System.ComponentModel;

namespace Diskly;

public static class Display
{
    static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    static readonly string[] Units = ["Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ", "ЭБ"];
    public static string Count(long n) => n.ToString("N0", Ru);
    public static string ShortPath(string path, int length) =>
        path.Length <= length ? path : path[..3] + "…\\" + path[^(length - 5)..];
    public static string Size(long bytes)
    {
        double n = bytes;
        int i = 0;
        while (Math.Abs(n) >= 1024 && i < Units.Length - 1) { n /= 1024; i++; }
        return n.ToString("0.##", Ru) + " " + Units[i];
    }
    public static string Delta(long n) => (n > 0 ? "+" : n < 0 ? "−" : "") + Size(Math.Abs(n));
}

public record Volume(string Root, string Label, long Capacity, long Free)
{
    public string Name => $"{Label} ({Root[..2]})";
    public string Available => Display.Size(Free);
    public string Used => "Занято " + Display.Size(Capacity - Free);
    public string Total => "из " + Display.Size(Capacity);
    public double Percent => Capacity == 0 ? 0 : (Capacity - Free) * 100d / Capacity;

    public static List<Volume> Local()
    {
        List<Volume> items = [];
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Локальный диск" : drive.VolumeLabel;
                items.Add(new(drive.Name, label, drive.TotalSize, drive.TotalFreeSpace));
            }
            catch (Exception ex) when (Storage.AccessError(ex)) { }
        }
        return items;
    }
}

public record Snapshot(long Id, string Root, long UtcTicks, long Bytes, long Files, long Folders,
    long Missed, long Links, long? Free)
{
    public string Method {get;init;}="";
    public string ScanLabel=>Method==""?"Полный обход":"По изменениям · "+Method;
    public string Moment => new DateTime(UtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy  HH:mm:ss");
    public string Caption => $"#{Id}   ·   {Moment}   ·   {Display.Size(Bytes)}";
    public string Size => Display.Size(Bytes);
    public string Location => Display.ShortPath(Root, 30);
    public string Count => Display.Count(Files);
    public string Issues => Method!=""?"Быстро · "+Method:Missed > 0 ? "Пропущено: " + Display.Count(Missed) : "Без ошибок";
    public string Skips => $"{ScanLabel}   ·   Недоступно: {Display.Count(Missed)}   ·   Ссылок: {Display.Count(Links)}";
    public bool SameScope(string root) => StringComparer.OrdinalIgnoreCase.Equals(Root, root);
}

public record ScanProgress(string Path, long Files, long Folders, long Bytes, long Missed, long Links);

public enum Change { All, Grew, Shrank, Added, Removed, Moved }

public abstract record SnapshotRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Recycled { get; private set; }
    internal void MarkRecycled()
    {
        Recycled = true;
        PropertyChanged?.Invoke(this,new(nameof(Recycled)));
    }
}

public record Entry(string Relative, long? Before, long? After) : SnapshotRow
{
    public string? OldPath {get;init;}
    public string LocationText=>OldPath==null?Relative:OldPath+"  →  "+Relative;
    public string Detail=>OldPath==null?Relative:$"Возможное перемещение по размеру и датам\nБыло   {OldPath}\nСтало   {Relative}";
    public bool? Marked { get; set; }
    public bool CanPick => After.HasValue && !Recycled;
    public long Difference => (After ?? 0) - (Before ?? 0);
    public long Magnitude => OldPath!=null ? After??0 : Math.Abs(Difference);
    public Change Kind => OldPath!=null ? Change.Moved : Before is null ? Change.Added : After is null ? Change.Removed
        : Difference > 0 ? Change.Grew : Change.Shrank;
    public string Status => Kind switch
    {
        Change.Added => "Появилось", Change.Removed => "Исчезло",
        Change.Moved => Path.GetDirectoryName(OldPath)==Path.GetDirectoryName(Relative)?"Смена имени?":"Перемещение?",
        Change.Grew => "Выросло", _ => "Уменьшилось"
    };
    public string Name => Path.GetFileName(Relative);
    public string Previous => Before is long n ? Display.Size(n) : "—";
    public string Size => After is long n ? Display.Size(n) : "—";
    public string Delta => Display.Delta(Difference);
    public int Sign => Math.Sign(Difference);
    public double Percent { get; set; }
}

public sealed partial class Results
{
    public const int Limit = 200;
    readonly PriorityQueue<Entry, long>[] groups = [new(), new(), new(), new(), new(), new()];
    readonly int[] counts = new int[6];
    public int Count(Change filter) => counts[(int)filter];
    internal Action<Entry>? ReportRow { get; set; }
    internal void AddSize(string path,long bytes)
    {
        // Only materialise UI entries that could make the first 200.
        var queue=groups[(int)Change.All];
        if(ReportRow==null && queue.Count>=Limit && queue.Peek().Magnitude>=bytes)
        {
            counts[(int)Change.All]++;
            return;
        }
        Add(new(path,null,bytes),false);
    }
    public void Add(Entry entry, bool compare)
    {
        if(ReportRow!=null){ReportRow(entry);return;}
        Insert(Change.All);
        if (compare) Insert(entry.Kind);
        void Insert(Change group)
        {
            counts[(int)group]++;
            var queue = groups[(int)group];
            if (queue.Count < Limit) queue.Enqueue(entry, entry.Magnitude);
            else if (queue.Peek().Magnitude < entry.Magnitude) queue.DequeueEnqueue(entry, entry.Magnitude);
        }
    }

    public List<Entry> Rows(Change filter)
    {
        var rows = groups[(int)filter].UnorderedItems.Select(x => x.Element)
            .OrderByDescending(x => x.Magnitude).ThenBy(x => x.Relative).ToList();
        double max = Math.Max(1L, rows.FirstOrDefault()?.Magnitude ?? 0);
        foreach (var row in rows) row.Percent = row.Magnitude * 100d / max;
        return rows;
    }
}
