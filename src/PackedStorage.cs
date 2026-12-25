using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Text;

namespace Diskly;

public sealed partial class Storage
{
    // One scratch index per scan, never part of the permanent history.
    sealed class Scratch : IDisposable
    {
        public string FileName { get; }
        public Scratch(string folder)
        {
            FileName = Path.Combine(folder, $"sort-{Guid.NewGuid():N}.sqlite3");
            using var file = new FileStream(FileName,FileMode.CreateNew);
        }
        public void Dispose()
        {
            try { File.Delete(FileName); }
            catch (Exception e) when (AccessError(e)) { }
        }
    }

    readonly record struct Item(string Path, long Bytes, int Modified, long Created = 0, long Written = 0);
    public long DatabaseBytes => new FileInfo(Path.Combine(data,"history.sqlite3")).Length;

    static int PathOrder(string a, string b)
    {
        int compared = string.CompareOrdinal(a,b);
        if (compared == 0) return 0;
        // Supplementary characters sort after BMP in UTF-8 but before U+E000 in UTF-16.
        if (a.AsSpan().IndexOfAnyInRange('\uD800','\uDBFF') < 0 && b.AsSpan().IndexOfAnyInRange('\uD800','\uDBFF') < 0)
            return compared;
        return Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b));
    }

    static IEnumerable<Item> Unpacked(SqliteConnection db, SqliteTransaction? tx, long id, bool dirs,
        bool pending, CancellationToken token)
    {
        using var cmd = Command(db,pending
            ? "SELECT path,bytes,modified,created,written FROM scratch.pending WHERE folder=$dir ORDER BY path"
            : "SELECT path,bytes,0 FROM items WHERE scan=$id AND folder=$dir ORDER BY path",tx);
        if (!pending) cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$dir",dirs ? 1 : 0);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            yield return new(reader.GetString(0),reader.GetInt64(1),reader.GetInt32(2), pending ? reader.GetInt64(3) : 0, pending ? reader.GetInt64(4) : 0);
        }
    }

    static void Pack(SqliteConnection db, SqliteTransaction tx, long id, bool dirs, IEnumerable<Item> source, CancellationToken token)
    {
        using var cmd = Command(db, "INSERT INTO blocks VALUES($scan,$dir,$seq,$first,$last,$blob)", tx);
        cmd.Parameters.AddWithValue("$scan", id);
        cmd.Parameters.AddWithValue("$dir", dirs ? 1 : 0);
        var seq = cmd.Parameters.Add("$seq",SqliteType.Integer);
        var first = cmd.Parameters.Add("$first",SqliteType.Text);
        var last = cmd.Parameters.Add("$last",SqliteType.Text);
        var blob = cmd.Parameters.Add("$blob",SqliteType.Blob);
        using var rows = source.GetEnumerator();
        int number = 0;
        while (rows.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            seq.Value = number++;
            first.Value = rows.Current.Path;
            using var buffer = new MemoryStream();
            using (var stream = new ZLibStream(buffer, CompressionLevel.Fastest, true))
            using (var writer = new BinaryWriter(stream,Encoding.UTF8))
            {
                int chars = 0;
                do
                {
                    var item = rows.Current;
                    writer.Write(item.Path);
                    writer.Write7BitEncodedInt64(item.Bytes);
                    // Nonnegative days are 0.3 records. -1 introduces precise NTFS timestamps.
                    if (item.Created == 0) writer.Write7BitEncodedInt(item.Modified);
                    else
                    {
                        writer.Write7BitEncodedInt(-1);
                        writer.Write(item.Created);
                        writer.Write7BitEncodedInt64(item.Written ^ item.Created);
                    }
                    last.Value = item.Path;
                    chars += item.Path.Length + 12;
                    if (chars >= 384 * 1024) break;
                } while (rows.MoveNext());
                writer.Write(""); // End marker, relative paths are never empty.
            }
            blob.Value = buffer.ToArray();
            cmd.ExecuteNonQuery();
        }
    }

    static IEnumerable<Item> Packed(SqliteConnection db, SqliteTransaction? tx, long id, bool dirs, CancellationToken token, string prefix = "")
    {
        string range = prefix == "" ? "" : "AND last >= $start AND first < $end";
        using var cmd = Command(db,$"SELECT payload FROM blocks WHERE scan=$id AND folder=$dir {range} ORDER BY seq",tx);
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$dir",dirs ? 1 : 0);
        if (prefix != "")
        {
            cmd.Parameters.AddWithValue("$start",prefix);
            cmd.Parameters.AddWithValue("$end",prefix[..^1] + "]");
        }
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            using var buffer = new MemoryStream((byte[])r[0]);
            using var stream = new ZLibStream(buffer, CompressionMode.Decompress);
            using var reader = new BinaryReader(stream,Encoding.UTF8);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                string path = reader.ReadString();
                if (path.Length == 0) break;
                long bytes = reader.Read7BitEncodedInt64();
                int day = reader.Read7BitEncodedInt();
                if (day == -1)
                {
                    long created = reader.ReadInt64(), written = reader.Read7BitEncodedInt64() ^ created;
                    yield return new(path, bytes, (int)(written / TimeSpan.TicksPerDay), created, written);
                }
                else yield return new(path,bytes,day);
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException("Неверная длина блока снимка.");
        }
    }

    static IEnumerable<Item> Entries(SqliteConnection db, Snapshot scan, bool dirs, CancellationToken token, string prefix = "")
    {
        using var check = Command(db,"SELECT 1 FROM items WHERE scan=$id AND folder=$dir LIMIT 1");
        check.Parameters.AddWithValue("$id",scan.Id);
        check.Parameters.AddWithValue("$dir",dirs ? 1 : 0);
        var rows = check.ExecuteScalar() is null ? Packed(db,null,scan.Id,dirs,token,prefix)
            : Unpacked(db,null,scan.Id,dirs,false,token);
        long total = 0;
        foreach (var row in rows)
        {
            if (prefix.Length != 0 && !row.Path.StartsWith(prefix,StringComparison.Ordinal)) continue;
            total++;
            yield return row;
        }
        if (prefix.Length == 0 && total != (dirs ? scan.Folders : scan.Files))
            throw new InvalidDataException($"Снимок №{scan.Id} неполный. Проверьте копию истории.");
    }

    public void DeleteSnapshot(Snapshot scan)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var remove = Command(db,"DELETE FROM scans WHERE id=$id AND stamp=$time AND root=$root",tx);
        remove.Parameters.AddWithValue("$id",scan.Id);
        remove.Parameters.AddWithValue("$time",scan.UtcTicks);
        remove.Parameters.AddWithValue("$root",scan.Root);
        if (remove.ExecuteNonQuery() != 1) throw new IOException("Список снимков изменился. Обновите историю.");
        using var clean = Command(db,"DELETE FROM checkpoints WHERE scan=$id; DELETE FROM items WHERE scan=$id; DELETE FROM blocks WHERE scan=$id; DELETE FROM skips WHERE scan=$id",tx);
        clean.Parameters.AddWithValue("$id",scan.Id);
        clean.ExecuteNonQuery();
        tx.Commit();
        File.Delete(ChoicePath(scan));
    }

    public void Optimize(IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open();
        using (var tx = db.BeginTransaction())
        {
            List<(long Id,long Files,long Folders)> scans = [];
            using (var cmd = Command(db,"SELECT id,files,folders FROM scans WHERE EXISTS (SELECT 1 FROM items WHERE scan=scans.id)",tx))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) scans.Add((r.GetInt64(0),r.GetInt64(1),r.GetInt64(2)));
            foreach (var scan in scans)
            {
                foreach (bool dirs in new[] {false,true})
                {
                    progress.Report($"Снимок №{scan.Id}  ·  {(dirs ? "папки" : "файлы")}");
                    IEnumerable<Item> Original() => Unpacked(db,tx,scan.Id,dirs,false,token);
                    Pack(db,tx,scan.Id,dirs,Original(),token);
                    progress.Report($"Сверяем записи снимка №{scan.Id}…");
                    using var original = Original().GetEnumerator();
                    long count = 0;
                    foreach (var row in Packed(db,tx,scan.Id,dirs,token))
                    {
                        if (!original.MoveNext() || row != original.Current) throw new InvalidDataException("Данные не совпали.");
                        count++;
                    }
                    if (original.MoveNext() || count != (dirs ? scan.Folders : scan.Files))
                        throw new InvalidDataException("Количество записей не совпало.");
                }
                token.ThrowIfCancellationRequested();
                using var delete = Command(db,"DELETE FROM items WHERE scan=$id",tx);
                delete.Parameters.AddWithValue("$id",scan.Id);
                delete.ExecuteNonQuery();
            }
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        progress.Report("Освобождаем место в базе…");
        using var vacuum = Command(db,"VACUUM");
        vacuum.ExecuteNonQuery();
        using var verify = Command(db,"PRAGMA quick_check");
        if ((string?)verify.ExecuteScalar() != "ok") throw new InvalidDataException("База не прошла проверку SQLite.");
    }
}
