using Microsoft.Data.Sqlite;

namespace Diskly;

public sealed partial class Storage
{
    internal IChanges? Journal {get;init;}
    internal IChanges? SessionFeed {get;set;}

    // The watermark is taken before enumeration. Concurrent changes will be revisited.
    sealed record Reuse(long Id,long Files,long Folders,long Bytes,HashSet<string> Dirty);
    (JournalPoint? Cursor,Reuse? Plan,string Method) PrepareReuse(SqliteConnection db,SqliteTransaction tx,
        string root,long id,bool forceFull,CancellationToken token)
    {
        IChanges? source=Journal;
        JournalPoint? point=null;
        try
        {
            point=source?.Current(root);
            if(point==null&&SessionFeed is {} fallback){source=fallback;point=source.Current(root);}
            if(source==null||point==null||forceFull)return(point,null,"");
            using var cmd=Command(db,"""
                SELECT s.id,s.files,s.folders,s.bytes,s.missed,s.links,c.serial,c.dir,c.journal,c.position
                FROM scans s LEFT JOIN checkpoints c ON s.id=c.scan WHERE s.id<$id AND s.root=$root ORDER BY s.id DESC LIMIT 1
                """,tx);
            cmd.Parameters.AddWithValue("$root",root);
            cmd.Parameters.AddWithValue("$id",id);
            using var r=cmd.ExecuteReader();
            if(!r.Read()||r.IsDBNull(6)||r.GetInt64(4)>0||r.GetInt64(5)>0)return(point,null,"");
            JournalPoint prev=new(r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9));
            if(prev.Serial!=point.Serial||prev.Folder!=point.Folder||prev.Journal!=point.Journal||prev.Position>point.Position)
                return(point,null,"");
            var dirty=source.Since(root,prev,point,token);
            if(dirty==null)return(point,null,"");
            return(point,new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),dirty),source.Mode);
        }
        catch(Exception ex) when(AccessError(ex)||ex is ArgumentException or NotSupportedException)
        {return(point,null,"");}
    }
    static void Checkpoint(SqliteConnection db,SqliteTransaction tx,long id,JournalPoint p,string method)
    {
        using var cmd=Command(db,"INSERT INTO checkpoints VALUES($id,$vol,$dir,$journal,$point,$method)",tx);
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$vol",p.Serial);
        cmd.Parameters.AddWithValue("$dir",p.Folder);cmd.Parameters.AddWithValue("$journal",p.Journal);
        cmd.Parameters.AddWithValue("$point",p.Position);cmd.Parameters.AddWithValue("$method",method);
        cmd.ExecuteNonQuery();
    }
    bool Increment(SqliteConnection db,SqliteTransaction tx,string root,Reuse old,long id,
        IProgress<ScanProgress> progress,CancellationToken token,out (long Bytes,long Files,long Folders) totals)
    {
        totals=default;
        token.ThrowIfCancellationRequested();
        progress.Report(new("Сверяем изменённые папки…",0,0,0,0,0));
        if(old.Dirty.Count==0)
        {
            using var cancel=token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle!));
            using var copy=Command(db,"INSERT INTO blocks SELECT $id,folder,seq,first,last,payload FROM blocks WHERE scan=$old",tx);
            copy.Parameters.AddWithValue("$id",id);copy.Parameters.AddWithValue("$old",old.Id);
            try { if(copy.ExecuteNonQuery()==0&&old.Files+old.Folders>0)return false; }
            catch(SqliteException) when(token.IsCancellationRequested){throw new OperationCanceledException(token);}
            totals=(old.Bytes,old.Files,old.Folders);
            return true;
        }
        if(old.Folders>750000)return false;
        var dirs=Packed(db,tx,old.Id,true,token).ToList();
        if(dirs.Count!=old.Folders)return false;
        var known=dirs.Select(d=>d.Path).ToHashSet(StringComparer.Ordinal);
        var children=known.Where(k=>old.Dirty.Contains(Path.GetDirectoryName(k)??"")).ToHashSet(StringComparer.Ordinal);
        var incoming=new List<Item>();
        try
        {
            foreach(string parent in old.Dirty)
            {
                if(parent!=""&&!known.Contains(parent))return false;
                string path=Normalize(Path.Combine(root,parent));
                if(!Paths.Equals(path,root)&&!path.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))return false;
                foreach(var f in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if(Paths.Equals(data,f.FullName))continue;
                    if((f.Attributes&FileAttributes.ReparsePoint)!=0)return false;
                    string relative=Path.Combine(parent,f.Name);
                    if(f is DirectoryInfo)
                    {
                        if(!children.Remove(relative))return false;
                        continue;
                    }
                    if(incoming.Count>=100000)return false;
                    long w=f.LastWriteTimeUtc.Ticks;
                    incoming.Add(new(relative,((FileInfo)f).Length,(int)(w/TimeSpan.TicksPerDay),f.CreationTimeUtc.Ticks,w));
                }
            }
        }
        catch(Exception e) when(AccessError(e)){return false;}
        if(children.Count!=0)return false;
        incoming.Sort((a,b)=>PathOrder(a.Path,b.Path));
        long count=0,total=0;
        var corrections=new Dictionary<string,long>(StringComparer.Ordinal);
        void Adjust(Item file,long amount)
        {
            for(string? dir=Path.GetDirectoryName(file.Path);!string.IsNullOrEmpty(dir);dir=Path.GetDirectoryName(dir))
                corrections[dir]=corrections.GetValueOrDefault(dir)+amount;
        }
        foreach(var f in incoming)Adjust(f,f.Bytes);
        IEnumerable<Item> Merged()
        {
            int i=0;
            long seen=0;
            foreach(var f in Packed(db,tx,old.Id,false,token))
            {
                seen++;
                if(old.Dirty.Contains(Path.GetDirectoryName(f.Path)??"")){Adjust(f,-f.Bytes);continue;}
                while(i<incoming.Count&&PathOrder(incoming[i].Path,f.Path)<0)yield return incoming[i++];
                yield return f;
            }
            if(seen!=old.Files)throw new InvalidDataException("Снимок неполный. Выполните полный обход.");
            while(i<incoming.Count)yield return incoming[i++];
        }
        IEnumerable<Item> Counted()
        {
            foreach(var row in Merged())
            {
                count++;total+=row.Bytes;
                if(count%50000==0)progress.Report(new("Обновляем снимок…",count,dirs.Count,total,0,0));
                yield return row;
            }
        }
        Pack(db,tx,id,false,Counted(),token);
        Pack(db,tx,id,true,dirs.Select(d=>d with{Bytes=d.Bytes+corrections.GetValueOrDefault(d.Path)}),token);
        totals=(total,count,dirs.Count);
        return true;
    }
}
