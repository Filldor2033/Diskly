namespace Diskly;

public static class FileRules
{
    public const string Cache = "Кэши", Builds = "Сборки", Games = "Игры", Other = "Прочее";
    static bool Has(string path, string segment) => path.Contains(segment,StringComparison.OrdinalIgnoreCase);
    static bool BrowserCache(string path) =>
        Has(path,@"\Cache\Cache_Data\") || Has(path,@"\cache2\entries\") ||
        Has(path,@"\Code Cache\js\") || Has(path,@"\GPUCache\");
    public static string Category(string path)
    {
        if (BrowserCache(path) || Has(path,@"\Cache\") || Has(path,@"\.cache\") || Has(path,@"\__pycache__\")) return Cache;
        if (Has(path,@"\steamapps\common\") || Has(path,@"\Epic Games\") || Has(path,@"\XboxGames\") ||
            Has(path,@"\Games\") || Has(path,@"\Игры\") || Has(path,@"\GOG Galaxy\Games\")) return Games;
        if (Has(path,@"\obj\Debug\") || Has(path,@"\obj\Release\") || Has(path,@"\bin\Debug\") ||
            Has(path,@"\bin\Release\") || Has(path,@"\target\debug\") || Has(path,@"\target\release\") ||
            Has(path,@"\build\intermediates\") || Has(path,@"\.gradle\caches\")) return Builds;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp4" or ".mkv" or ".webm" or ".avi" or ".mov" or ".m4v" or ".wmv" or ".flv" => "Видео",
            ".zip" or ".rar" or ".gz" or ".7z" or ".tar" or ".iso" or ".xz" or ".bz2" => "Архивы",
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tiff" or ".gif" or ".heic" or ".svg" or ".raw" => "Изображения",
            ".doc" or ".docx" or ".pdf" or ".ppt" or ".pptx" or ".txt" or ".xlsx" or ".xls" or ".md" or ".odt" or ".csv" => "Документы",
            ".wav" or ".mp3" or ".flac" or ".ogg" or ".m4a" or ".aac" => "Аудио",
            ".msi" or ".msix" or ".appx" => "Установщики",
            ".exe" or ".dll" or ".sys" => "Программы",
            ".tmp" or ".part" or ".crdownload" => "Временные",
            _ => Other
        };
    }

    // Snapshot evidence only. Never open files or classify based on age alone.
    public static (bool Rebuilt,string Reason)? Review(string path, string category,int? days)
    {
        if (Has(path,@"\Windows\") || Has(path,@"\System Volume Information\") || Has(path,@"\$Recycle.Bin\") ||
            Has(path,@"\Program Files\") || Has(path,@"\Program Files (x86)\") || Has(path,@"\.git\")) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (category == Cache && days is >= 7 && BrowserCache(path) &&
            (Has(path,@"\Google\Chrome\User Data\") || Has(path,@"\Microsoft\Edge\User Data\") ||
             Has(path,@"\Mozilla\Firefox\Profiles\")) &&
            (ext == "" || ext is ".cache" or ".bin"))
            return (true,"Кэш браузера. Браузер обычно создаёт его заново. Управляйте через настройки браузера.");
        if (days is >= 14 && ext == ".pyc" && Has(path,@"\__pycache__\"))
            return (true,"Кэш Python. Обычно создаётся заново при наличии исходного .py.");
        if (category == Builds && days is >= 30 && (Has(path,@"\obj\Debug\") || Has(path,@"\obj\Release\")) &&
            ext == ".cache")
            return (true,"Промежуточный кэш MSBuild. Обычно обновляется при повторной сборке.");
        if (days is < 7) return null;
        if (ext is ".crdownload" or ".part" && (Has(path,@"\Downloads\") || Has(path,@"\Загрузки\")))
            return (false,"Похоже на незавершённую загрузку. Проверьте очередь загрузок.");
        if (ext == ".tmp" && (Has(path,@"\Temp\") || Has(path,@"\tmp\")))
            return (false,"Временный файл. Может понадобиться работающей программе или для восстановления.");
        if (days is >= 30 && (Has(path,@"\Downloads\") || Has(path,@"\Загрузки\")) && ext is ".msi" or ".msix")
            return (false,"Установщик из загрузок. Проверьте, нужна ли копия для переустановки.");
        if (days is >= 30 && category == Builds && ext is ".pdb" or ".obj" or ".tlog")
            return (false,"Результат сборки. Может понадобиться для отладки старой версии.");
        if (days is null && ((category == Cache && BrowserCache(path) && ext == "") ||
            (ext == ".pyc" && Has(path,@"\__pycache__\")) ||
            (ext == ".cache" && category == Builds)))
            return (false,"Путь похож на кэш. Для оценки возраста нужен новый снимок.");
        return null;
    }
}

public record Finding(string Relative, long Bytes, string Reason = "", int? Age = null, bool Folder = false) : SnapshotRow
{
    public string Name => Path.GetFileName(Relative);
    public string Size => Display.Size(Bytes);
    public string AgeLabel => Age.HasValue ? $"Без изменений {Age} дн." : "Возраст неизвестен";
}

public sealed class Bucket(string label)
{
    public string Label { get; } = label;
    public long Bytes { get; private set; }
    public int Count { get; private set; }
    public string Size => Display.Size(Bytes);
    public string Total => Display.Count(Count);
    public double Percent { get; set; }
    readonly PriorityQueue<Finding,long> top = new();
    public void Add(string path,long bytes,string reason = "", int? age = null,bool folder = false)
    {
        Bytes += bytes;
        Count++;
        if (top.Count == Results.Limit && top.Peek().Bytes >= bytes) return;
        top.Enqueue(new(path,bytes,reason,age,folder),bytes);
        if (top.Count > Results.Limit) top.Dequeue();
    }
    public List<Finding> Rows => top.UnorderedItems.Select(x => x.Element).OrderByDescending(x => x.Bytes).ThenBy(x => x.Name).ToList();
}

public sealed class Insights
{
    internal Dictionary<string,Bucket> Groups = [];
    public List<Bucket> Categories => Groups.Values.OrderByDescending(x => x.Bytes).ToList();
    public Bucket Rebuilt { get; } = new("Восстановимый кэш");
    public Bucket Review { get; } = new("Стоит проверить");
    public long Bytes => Groups.Values.Sum(b => b.Bytes);
}

public sealed partial class Storage
{
    public Insights Analyze(Snapshot snapshot,CancellationToken token)
    {
        using var db = Open();
        var insights = new Insights();
        int date = (int)(snapshot.UtcTicks / TimeSpan.TicksPerDay);
        foreach (var item in Entries(db,snapshot,false,token))
        {
            string path = Path.Combine(snapshot.Root,item.Path);
            string key = FileRules.Category(path);
            if (!insights.Groups.TryGetValue(key,out var bucket)) insights.Groups[key] = bucket = new(key);
            bucket.Add(item.Path,item.Bytes);
            if (item.Bytes == 0) continue;
            int? days = item.Modified == 0 ? null : Math.Max(0,date - item.Modified);
            if (FileRules.Review(path,key,days) is { } info)
                (info.Rebuilt ? insights.Rebuilt : insights.Review).Add(item.Path,item.Bytes,info.Reason,days);
        }
        foreach (var category in insights.Groups.Values)
            category.Percent = category.Bytes * 100d / Math.Max(1L,snapshot.Bytes);
        return insights;
    }

    public Bucket Children(Snapshot snapshot,string relative,CancellationToken token)
    {
        using var db = Open();
        var bucket = new Bucket(relative);
        var prefix = relative.Length == 0 ? "" : relative + "\\";
        foreach (bool folder in new[]{true,false})
            foreach (var item in Entries(db,snapshot,folder,token,prefix))
                if (item.Path.IndexOf('\\',prefix.Length) < 0)
                    bucket.Add(item.Path,item.Bytes,folder:folder);
        return bucket;
    }
}

public sealed partial class Results
{
    readonly Dictionary<string,long> deltas = [];
    long added, freed;
    public void Track(string root,Entry entry)
    {
        var key = FileRules.Category(Path.Combine(root,entry.Relative));
        AttributeChange(Path.Combine(root,entry.Relative),entry.Difference);
        deltas[key] = deltas.GetValueOrDefault(key) + entry.Difference;
        if (entry.Difference > 0) added += entry.Difference;
        else freed -= entry.Difference;
    }
    public string Insight
    {
        get
        {
            string moves=Count(Change.Moved)>0?$"Возможных перемещений: {Count(Change.Moved)}   ·   ":"";
            if (added == 0 && freed == 0) return moves+"Размеры доступных файлов не изменились.";
            var leaders = deltas.Where(x => x.Value != 0).OrderByDescending(x => Math.Abs(x.Value)).Take(3)
                .Select(x => $"{x.Key}  {Display.Delta(x.Value)}");
            return moves+$"Прирост {Display.Size(added)}   ·   Освобождено {Display.Size(freed)}      " + string.Join("    /    ",leaders);
        }
    }
}
