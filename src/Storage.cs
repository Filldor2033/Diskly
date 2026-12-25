using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Security;

namespace Diskly;

public sealed class Storage(string folder)
{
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

    public List<Snapshot> History()
    {
        using var db = Open();
        using var cmd = Command(db, """
            CREATE TABLE IF NOT EXISTS scans (
                id INTEGER PRIMARY KEY, root TEXT NOT NULL, stamp INTEGER NOT NULL,
                bytes INTEGER, files INTEGER, folders INTEGER, missed INTEGER, links INTEGER, free INTEGER);
            CREATE TABLE IF NOT EXISTS items (
                scan INTEGER, folder INTEGER, path TEXT, bytes INTEGER NOT NULL,
                PRIMARY KEY(scan,folder,path)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS skips (
                scan INTEGER, path TEXT, reason TEXT, PRIMARY KEY(scan,path)) WITHOUT ROWID;
            SELECT * FROM scans ORDER BY id DESC;
            """);
        using var r = cmd.ExecuteReader();
        List<Snapshot> rows = [];
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
            r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8)));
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

    public long Scan(string target, IProgress<ScanProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = Normalize(target);
        if (Paths.Equals(root, data) || root.StartsWith(data + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("В этой папке Diskly хранит снимки. Выберите другую область.");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var begin = Command(db, "INSERT INTO scans(root,stamp) VALUES($root,$time); SELECT last_insert_rowid();", tx);
        begin.Parameters.AddWithValue("$root", root);
        begin.Parameters.AddWithValue("$time", DateTime.UtcNow.Ticks);
        long id = (long)begin.ExecuteScalar()!;
        using var write = Command(db, "INSERT INTO items VALUES($id,$dir,$path,$size)", tx);
        write.Parameters.AddWithValue("$id", id);
        var type = write.Parameters.Add("$dir", SqliteType.Integer);
        var path = write.Parameters.Add("$path", SqliteType.Text);
        var size = write.Parameters.Add("$size", SqliteType.Integer);
        write.Prepare();
        long bytes = 0, files = 0, folders = 0, missed = 0, links = 0;
        var timer = Stopwatch.StartNew();
        int prefix = root.Length + (Path.EndsInDirectorySeparator(root) ? 0 : 1);
        void Record(string full, bool directory, long length)
        {
            type.Value = directory ? 1 : 0;
            path.Value = full[prefix..];
            size.Value = length;
            write.ExecuteNonQuery();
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
                    if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        Skip(item.FullName, "Ссылка или точка повторного анализа", true);
                    else if (item is DirectoryInfo sub)
                        stack.Push(new(sub));
                    else
                    {
                        long length = ((FileInfo)item).Length;
                        Record(item.FullName, false, length);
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
        long? free = null;
        try { free = new DriveInfo(root).TotalFreeSpace; }
        catch (Exception ex) when (AccessError(ex)) { }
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
        const string diff = """
            SELECT b.path,a.bytes,b.bytes FROM items b LEFT JOIN items a
                ON a.scan=$a AND a.folder=$folder AND a.path=b.path
            WHERE b.scan=$b AND b.folder=$folder AND (a.bytes IS NULL OR a.bytes<>b.bytes)
            UNION ALL
            SELECT a.path,a.bytes,NULL FROM items a
            WHERE a.scan=$a AND a.folder=$folder AND NOT EXISTS
                (SELECT 1 FROM items b WHERE b.scan=$b AND b.folder=$folder AND b.path=a.path)
            """;
        const string top = "SELECT path,NULL,bytes FROM items WHERE scan=$b AND folder=$folder";
        using var cmd = Command(db, previous == null ? top : diff);
        if (previous != null) cmd.Parameters.AddWithValue("$a", previous.Id);
        cmd.Parameters.AddWithValue("$b", current.Id);
        cmd.Parameters.AddWithValue("$folder", folders ? 1 : 0);
        Results results = new();
        token.ThrowIfCancellationRequested();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
        try
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                token.ThrowIfCancellationRequested();
                string path = r.GetString(0);
                if (excluded.Contains(path, folders)) continue;
                results.Add(new(path, r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2)), previous != null);
            }
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        return results;
    }
}
