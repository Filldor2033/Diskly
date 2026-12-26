namespace Diskly;

// Match only unambiguous addition/removal pairs with two precise timestamps.
// No file contents or names are needed. Fall back to the original diff on high churn.
internal sealed class Relocations(Results results,string root)
{
    sealed class Pair
    {
        public Entry? First, Second;
        public bool Ambiguous;
    }
    readonly Dictionary<(long Size,long Created,long Written),Pair> pending=[];
    bool overflow;

    void Ordinary(Entry entry)
    {
        results.Add(entry,true);
        if(results.ReportRow!=null)return;
        results.Track(root,entry);
        results.TrackFolder(entry);
    }
    internal void Accept(Entry entry,long created,long written)
    {
        if(overflow||entry.Kind is not (Change.Added or Change.Removed)||created<=0||written<=0||entry.Magnitude==0)
        {Ordinary(entry);return;}
        var key=(entry.Magnitude,created,written);
        if(!pending.TryGetValue(key,out var pair))
        {
            if(pending.Count>=65536){overflow=true;Ordinary(entry);return;}
            pending[key]=new(){First=entry};
        }
        else if(pair.Ambiguous)Ordinary(entry);
        else if(pair.Second==null && pair.First!.Kind!=entry.Kind)pair.Second=entry;
        else
        {
            Ordinary(pair.First!);
            if(pair.Second!=null)Ordinary(pair.Second);
            pair.Ambiguous=true;
            Ordinary(entry);
        }
    }
    internal void Finish(CancellationToken token)
    {
        foreach(var p in pending.Values)
        {
            token.ThrowIfCancellationRequested();
            if(p.Ambiguous)continue;
            if(overflow||p.Second==null)
            {
                Ordinary(p.First!);
                if(p.Second!=null)Ordinary(p.Second);
                continue;
            }
            var old=p.First!.Kind==Change.Removed?p.First:p.Second;
            var fresh=p.First.Kind==Change.Added?p.First:p.Second;
            results.Add(new(fresh.Relative,old.Before,fresh.After){OldPath=old.Relative},true);
        }
    }
}

public sealed partial class Results
{
    readonly Dictionary<string,long> folderDeltas=new(StringComparer.Ordinal);
    internal void TrackFolder(Entry entry)
    {
        string folder=Path.GetDirectoryName(entry.Relative)??"";
        if(folder.Length==0)folder="В корне";
        folderDeltas[folder]=folderDeltas.GetValueOrDefault(folder)+entry.Difference;
    }
    internal List<Movement> Growth(long minimum)
    {
        var top=folderDeltas.Where(x=>x.Value>=minimum && x.Value>0)
            .OrderByDescending(x=>x.Value).ThenBy(x=>x.Key).Take(100).ToArray();
        return top.Select(x=>new Movement(x.Key,x.Value,100d*x.Value/top[0].Value)).ToList();
    }
}
