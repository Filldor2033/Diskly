using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Security;

namespace Diskly;

public sealed partial class Storage(string folder)
{
    internal int BufferLimit { get; init; } = 24 * 1024 * 1024;
    readonly string data = Path.GetFullPath(folder);
    public bool LightTheme()
    {
        try { return File.ReadAllText(Path.Combine(data, "theme.txt")).Trim() == "light"; }
        catch (Exception ex) when (AccessError(ex)) { return false; }
    }

    public void SaveTheme(bool light)
    {
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "theme.txt"), light ? "light" : "dark");
    }
    static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    public static bool AccessError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;

    static SqliteCommand Command(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    SqliteConnection Open()
    {
        Directory.CreateDirectory(data);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(data, "history.sqlite3"), Pooling = false
        }.ToString());
        db.Open();
        return db;
    }

    static void EnsureSchema(SqliteConnection db)
    {
        using var cmd = Command(db, """
            CREATE TABLE IF NOT EXISTS scans (
                id INTEGER PRIMARY KEY, root TEXT NOT NULL, stamp INTEGER NOT NULL,
                bytes INTEGER, files INTEGER, folders INTEGER, missed INTEGER, links INTEGER, free INTEGER);
            CREATE TABLE IF NOT EXISTS items (
                scan INTEGER, folder INTEGER, path TEXT, bytes INTEGER NOT NULL,
                PRIMARY KEY(scan,folder,path)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS skips (
                scan INTEGER, path TEXT, reason TEXT, PRIMARY KEY(scan,path)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS blocks (
                scan INTEGER, folder INTEGER, seq INTEGER, first TEXT, last TEXT, payload BLOB NOT NULL,
                PRIMARY KEY(scan,folder,seq)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS checkpoints (
                scan INTEGER PRIMARY KEY, serial INTEGER,dir INTEGER,journal INTEGER,position INTEGER,method TEXT);
            """);
        cmd.ExecuteNonQuery();
    }

    public List<Snapshot> History()
    {
        using var db = Open();
        EnsureSchema(db);
        using var cmd = Command(db, """
            SELECT scans.*,coalesce(checkpoints.method,'') FROM scans LEFT JOIN checkpoints ON checkpoints.scan=scans.id ORDER BY scans.id DESC;
            """);
        using var r = cmd.ExecuteReader();
        List<Snapshot> rows = [];
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
            r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8)){Method=r.GetString(9)});
        return rows;
    }

    public static string Normalize(string target)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (path.StartsWith(@"\\") || new DriveInfo(path).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Выберите папку на локальном диске.");
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (File.GetAttributes(dir.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Путь проходит через ссылку. Выберите исходную папку.");
        return path;
    }

    sealed class Frame(DirectoryInfo dir) : IDisposable
    {
        public readonly DirectoryInfo Directory = dir;
        public readonly IEnumerator<FileSystemInfo> Children = dir.EnumerateFileSystemInfos().GetEnumerator();
        public long Bytes;
        public void Dispose() => Children.Dispose();
    }

    public long Scan(string target, IProgress<ScanProgress> progress, CancellationToken token,bool forceFull=false)
    {
        try { return Capture(target,progress,token,forceFull); }
        catch(SqliteException ex) when(ex.SqliteErrorCode==13 && LimitBytes>0)
        { throw new IOException("Недостаточно места или достигнут лимит истории. Проверьте диск и лимит на вкладке «История».",ex); }
    }

    long Capture(string target,IProgress<ScanProgress> progress,CancellationToken token,bool forceFull)
    {
        token.ThrowIfCancellationRequested();
        string root = Normalize(target);
        var preferences=Preferences.Load(data);
        if(preferences.Excluded(root,true)) throw new IOException("Эта папка исключена из сканирования. Проверьте настройки.");
        forceFull |= preferences.Filtered;
        int workingLimit=preferences.LowMemory?Math.Min(BufferLimit,6*1024*1024):BufferLimit;
        if (Paths.Equals(root, data) || root.StartsWith(data + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("В этой папке Diskly хранит снимки. Выберите другую область.");
        long? free = null;
        try { free = new DriveInfo(root).TotalFreeSpace; }
        catch (Exception ex) when (AccessError(ex)) { }
        using var db = Open();
        EnsureSchema(db);
        using var scratch = new Scratch(data);
        ApplyLimit(db);
        using (var setup = Command(db, """
            ATTACH DATABASE $file AS scratch;
            CREATE TABLE scratch.pending (folder INTEGER, path TEXT, bytes INTEGER, modified INTEGER, created INTEGER, written INTEGER,
                PRIMARY KEY(folder,path)) WITHOUT ROWID;
            """))
        {
            setup.Parameters.AddWithValue("$file",scratch.FileName);
            setup.ExecuteNonQuery();
        }
        using var tx = db.BeginTransaction();
        using var begin = Command(db, "INSERT INTO scans(root,stamp) VALUES($root,$time); SELECT last_insert_rowid();", tx);
        begin.Parameters.AddWithValue("$root", root);
        begin.Parameters.AddWithValue("$time", DateTime.UtcNow.Ticks);
        long id = (long)begin.ExecuteScalar()!;
        using var write = Command(db, "INSERT INTO scratch.pending VALUES($dir,$path,$size,$day,$created,$written)", tx);
        var day = write.Parameters.Add("$day", SqliteType.Integer);
        var type = write.Parameters.Add("$dir", SqliteType.Integer);
        var path = write.Parameters.Add("$path", SqliteType.Text);
        var size = write.Parameters.Add("$size", SqliteType.Integer);
        var creation = write.Parameters.Add("$created", SqliteType.Integer);
        var lastWrite = write.Parameters.Add("$written", SqliteType.Integer);
        write.Prepare();
        long bytes = 0, files = 0, folders = 0, missed = 0, links = 0;
        var timer = Stopwatch.StartNew();
        int prefix = root.Length + (Path.EndsInDirectorySeparator(root) ? 0 : 1);
        // Avoid a temporary SQLite index for short scans. Spill both lists at a
        // bounded memory threshold; both paths use the same UTF-8 ordering.
        List<Item>[] buffer = [new(),new()];
        long footprint = 0;
        bool spilled = false;
        void Insert(int kind, Item item)
        {
            token.ThrowIfCancellationRequested();
            type.Value = kind;
            path.Value = item.Path;
            size.Value = item.Bytes;
            day.Value = item.Modified;
            creation.Value = item.Created;
            lastWrite.Value = item.Written;
            write.ExecuteNonQuery();
        }
        void Record(string full, bool directory, long length, long created=0, long written=0)
        {
            int kind = directory ? 1 : 0;
            var row = new Item(full[prefix..],length,(int)(written / TimeSpan.TicksPerDay), created,written);
            if (spilled) { Insert(kind,row); return; }
            buffer[kind].Add(row);
            footprint += row.Path.Length*2 + 96;
            if (footprint < workingLimit) return;
            spilled=true;
            for(int i=0;i<2;i++)
            {
                foreach(var pending in buffer[i]) Insert(i,pending);
                buffer[i]=new();
            }
        }
        void Skip(string full, string reason, bool link = false)
        {
            if (link) links++; else missed++;
            using var skip = Command(db, "INSERT OR REPLACE INTO skips VALUES($id,$path,$reason)", tx);
            skip.Parameters.AddWithValue("$id", id);
            skip.Parameters.AddWithValue("$path", full[prefix..]);
            skip.Parameters.AddWithValue("$reason", reason);
            skip.ExecuteNonQuery();
        }

        var (cursor,plan,method)=PrepareReuse(db,tx,root,id,forceFull,token);
        if(plan!=null&&Increment(db,tx,root,plan,id,progress,token,out var updated))
        {
            (bytes,files,folders)=updated;
            progress.Report(new("Изменения применены · "+method,files,folders,bytes,0,0));
        }
        else
        {
            method="";
            // Post-order traversal aggregates sizes without holding the entire tree in memory.
            Stack<Frame> stack = new();
            stack.Push(new(new DirectoryInfo(root)));
            try
            {
                while (stack.TryPeek(out var frame))
                {
                    token.ThrowIfCancellationRequested();
                    if (timer.ElapsedMilliseconds >= 125)
                    {
                        progress.Report(new(frame.Directory.FullName, files, folders, bytes, missed, links));
                        timer.Restart();
                    }
                    bool more;
                    try { more = frame.Children.MoveNext(); }
                    catch (Exception ex) when (AccessError(ex) && stack.Count > 1)
                    {
                        Skip(frame.Directory.FullName, ex.Message);
                        more = false;
                    }
                    if (!more)
                    {
                        stack.Pop().Dispose();
                        if (stack.TryPeek(out var parent))
                        {
                            parent.Bytes += frame.Bytes;
                            Record(frame.Directory.FullName, true, frame.Bytes);
                            folders++;
                        }
                        continue;
                    }
                    var item = frame.Children.Current;
                    if (Paths.Equals(item.FullName, data)) continue;
                    try
                    {
                        if(preferences.Filtered && preferences.Excluded(item.FullName,item is DirectoryInfo))
                            Skip(item.FullName,"Исключено в настройках");
                        else if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            Skip(item.FullName, "Ссылка или точка повторного анализа", true);
                        else if (item is DirectoryInfo sub)
                            stack.Push(new(sub));
                        else
                        {
                            long length = ((FileInfo)item).Length;
                            Record(item.FullName, false, length, item.CreationTimeUtc.Ticks, item.LastWriteTimeUtc.Ticks);
                            frame.Bytes += length;
                            bytes += length;
                            files++;
                        }
                    }
                    catch (Exception ex) when (AccessError(ex)) { Skip(item.FullName, ex.Message); }
                }
            }
            finally { foreach (var frame in stack) frame.Dispose(); }

            progress.Report(new(root, files, folders, bytes, missed, links));
            token.ThrowIfCancellationRequested();
            foreach (bool dirs in new[] { false, true })
            {
                progress.Report(new(dirs ? "Сохраняем папки…" : "Сжимаем список файлов…", files, folders, bytes, missed, links));
                var list = buffer[dirs ? 1 : 0];
                if (!spilled) list.Sort((a,b) => PathOrder(a.Path,b.Path));
                Pack(db, tx, id, dirs, spilled ? Unpacked(db, tx, id, dirs, true, token) : list,token);
            }
        }
        if(cursor!=null && !preferences.Filtered)Checkpoint(db,tx,id,cursor,method);
        using var end = Command(db, """
            UPDATE scans SET bytes=$bytes,files=$files,folders=$folders,missed=$missed,links=$links,free=$free
            WHERE id=$id
            """, tx);
        end.Parameters.AddWithValue("$bytes", bytes);
        end.Parameters.AddWithValue("$files", files);
        end.Parameters.AddWithValue("$folders", folders);
        end.Parameters.AddWithValue("$missed", missed);
        end.Parameters.AddWithValue("$links", links);
        end.Parameters.AddWithValue("$free", (object?)free ?? DBNull.Value);
        end.Parameters.AddWithValue("$id", id);
        end.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return id;
    }

    public List<string> Issues(Snapshot scan)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT path,reason FROM skips WHERE scan=$id LIMIT 100");
        cmd.Parameters.AddWithValue("$id", scan.Id);
        using var r = cmd.ExecuteReader();
        List<string> list = [];
        while (r.Read()) list.Add(Path.Combine(scan.Root, r.GetString(0)) + "  —  " + r.GetString(1));
        return list;
    }

    // Exclude inaccessible subtrees in both snapshots and their incomplete parent totals.
    sealed class Excluded
    {
        readonly HashSet<string> skipped = new(Paths), parents = new(Paths);
        public void Add(string path)
        {
            skipped.Add(path);
            for (var p = Path.GetDirectoryName(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                if (!parents.Add(p)) break;
        }
        public bool Contains(string path, bool directory)
        {
            if (skipped.Count == 0) return false;
            if (directory && parents.Contains(path)) return true;
            for (var p = path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                if (skipped.Contains(p)) return true;
            return false;
        }
    }

    public Results Read(Snapshot current, Snapshot? previous, bool folders, CancellationToken token)
        => ReadRows(current,previous,folders,token,null);

    internal Results ReadRows(Snapshot current, Snapshot? previous, bool folders, CancellationToken token,Action<Entry>? report)
    {
        if (previous != null && (!previous.SameScope(current.Root) || previous.Id >= current.Id))
            throw new ArgumentException("Выберите два снимка одной области от более раннего к более позднему.");
        using var db = Open();
        var excluded = new Excluded();
        if (previous != null)
        {
            using var skips = Command(db, "SELECT path FROM skips WHERE scan IN ($a,$b)");
            skips.Parameters.AddWithValue("$a", previous.Id);
            skips.Parameters.AddWithValue("$b", current.Id);
            using var sr = skips.ExecuteReader();
            while (sr.Read()) { token.ThrowIfCancellationRequested(); excluded.Add(sr.GetString(0)); }
        }
        var results = new Results {ReportRow=report};
        var rows = Entries(db, current, folders, token);
        if (previous == null)
        {
            foreach (var item in rows) results.AddSize(item.Path,item.Bytes);
            return results;
        }

        // Both readers follow SQLite's UTF-8 binary ordering. Merge with bounded memory.
        using var a = Entries(db, previous, folders, token).GetEnumerator();
        using var b = rows.GetEnumerator();
        var matcher=new Relocations(results,current.Root);
        bool left = a.MoveNext(), right = b.MoveNext();
        while (left || right)
        {
            int order = !left ? 1 : !right ? -1 : PathOrder(a.Current.Path,b.Current.Path);
            if (order != 0 || a.Current.Bytes != b.Current.Bytes)
            {
                string key = order > 0 ? b.Current.Path : a.Current.Path;
                if (!excluded.Contains(key, folders))
                {
                    Entry entry = new(key, order > 0 ? null : a.Current.Bytes, order < 0 ? null : b.Current.Bytes);
                    if(folders)results.Add(entry,true);
                    else
                    {
                        var item=order>0?b.Current:a.Current;
                        matcher.Accept(entry,item.Created,item.Written);
                    }
                }
            }
            if (order <= 0) left = a.MoveNext();
            if (order >= 0) right = b.MoveNext();
        }
        matcher.Finish(token);
        return results;
    }
}
