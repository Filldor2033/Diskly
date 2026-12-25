namespace Diskly;

// In a running session use a bounded, in-memory change list for local NTFS folders
// when the volume journal is not accessible. Never bridge a gap in notifications.
internal sealed class FolderFeed:IChanges,IDisposable
{
    readonly string scope;
    readonly FileSystemWatcher files,trees;
    readonly object gate=new();
    readonly Dictionary<string,long> touched=new(StringComparer.Ordinal);
    long generation=Random.Shared.NextInt64(1,long.MaxValue),position;
    bool broken;
    int passes;
    public string Mode=>"сеанс";
    FolderFeed(string root)
    {
        scope=root;
        files=new(root){IncludeSubdirectories=true,InternalBufferSize=65536,
            NotifyFilter=NotifyFilters.FileName|NotifyFilters.Size|NotifyFilters.LastWrite|NotifyFilters.CreationTime|NotifyFilters.Attributes};
        trees=new(root){IncludeSubdirectories=true,NotifyFilter=NotifyFilters.DirectoryName|NotifyFilters.Security};
        files.Changed+=Touch;files.Created+=Touch;files.Deleted+=Touch;
        files.Renamed+=(_,e)=>{Mark(e.OldName);Mark(e.Name);};
        files.Error+=Failed;trees.Error+=Failed;
        trees.Created+=Reset;trees.Deleted+=Reset;trees.Renamed+=Reset;trees.Changed+=Reset;
        try{trees.EnableRaisingEvents=true;files.EnableRaisingEvents=true;}
        catch{Dispose();throw;}
    }
    internal static FolderFeed? Start(string root)
    {
        try
        {
            if(root==Path.GetPathRoot(root)||new DriveInfo(root).DriveFormat!="NTFS")return null;
            return new(Storage.Normalize(root));
        }
        catch(Exception ex) when(Storage.AccessError(ex)||ex is ArgumentException or System.ComponentModel.Win32Exception){return null;}
    }
    void Failed(object sender,ErrorEventArgs e){lock(gate)broken=true;}
    void Reset(object sender,FileSystemEventArgs e){lock(gate)Restart();}
    void Restart(){touched.Clear();generation++;passes=0;position=0;}
    void Touch(object sender,FileSystemEventArgs e)=>Mark(e.Name);
    void Mark(string? name)
    {
        lock(gate)
        {
            if(string.IsNullOrEmpty(name)||touched.Count>=1024){Restart();return;}
            touched[Path.GetDirectoryName(name)??""]=++position;
        }
    }
    public JournalPoint? Current(string root)
    {
        lock(gate)
        {
            if(broken||!root.Equals(scope,StringComparison.Ordinal))return null;
            if(++passes>=8)Restart();
            return new(0,0,generation,position);
        }
    }
    public HashSet<string>? Since(string root,JournalPoint before,JournalPoint now,CancellationToken token)
    {
        lock(gate)
        {
            if(broken||generation!=before.Journal||generation!=now.Journal||scope!=root)return null;
            return touched.Where(p=>p.Value>before.Position).Select(p=>p.Key).ToHashSet(StringComparer.Ordinal);
        }
    }
    public void Dispose()
    {
        lock(gate)broken=true;
        files.Dispose();trees.Dispose();
    }
}
