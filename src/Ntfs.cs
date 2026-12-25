using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace Diskly;

internal record JournalPoint(long Serial,long Folder,long Journal,long Position);
internal interface IChanges
{
    JournalPoint? Current(string root);
    HashSet<string>? Since(string root,JournalPoint before,JournalPoint now,CancellationToken token);
    string Mode {get;}
}

internal sealed class NtfsChanges:IChanges
{
    public string Mode=>"USN";
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr tpl);
    [DllImport("kernel32.dll")]
    static extern bool DeviceIoControl(SafeFileHandle h,uint control,byte[]? input,int inputSize,[Out] byte[] output,int size,out int read,IntPtr async);
    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandle(SafeFileHandle h,[Out] byte[] info);
    [StructLayout(LayoutKind.Sequential)]
    struct Identity {public uint Size,Type;public long Id,Padding;}
    [DllImport("kernel32.dll")]
    static extern SafeFileHandle OpenFileById(SafeFileHandle vol,ref Identity id,uint access,uint share,IntPtr security,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,StringBuilder name,int length,uint flags);
    static SafeFileHandle Volume(string root)=>CreateFileW(@"\\.\"+root[..2],0x80000000,7,IntPtr.Zero,3,0,IntPtr.Zero);
    static bool Query(SafeFileHandle h,out long id,out long first,out long next)
    {
        id=first=next=0;
        var bytes=new byte[128];
        if(h.IsInvalid||!DeviceIoControl(h,0x900f4,null,0,bytes,bytes.Length,out int n,IntPtr.Zero)||n<56)return false;
        id=BitConverter.ToInt64(bytes,0);first=BitConverter.ToInt64(bytes,8);next=BitConverter.ToInt64(bytes,16);
        return true;
    }
    public JournalPoint? Current(string root)
    {
        if(!new DriveInfo(root).DriveFormat.Equals("NTFS",StringComparison.OrdinalIgnoreCase))return null;
        using var vol=Volume(root);
        if(!Query(vol,out long journal,out _,out long next))return null;
        using var dir=CreateFileW(root,0,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
        byte[] info=new byte[52];
        if(dir.IsInvalid||!GetFileInformationByHandle(dir,info))return null;
        return new(BitConverter.ToUInt32(info,28),((long)BitConverter.ToUInt32(info,44)<<32)|BitConverter.ToUInt32(info,48),journal,next);
    }
    static SafeFileHandle ById(SafeFileHandle volume,long number)
    {
        var desc=new Identity{Size=24,Id=number};
        return OpenFileById(volume,ref desc,0,7,IntPtr.Zero,0x02200000);
    }
    static string? Resolve(SafeFileHandle vol,long id)
    {
        using var folder=ById(vol,id);
        if(folder.IsInvalid)return null;
        var name=new StringBuilder(32768);
        uint count=GetFinalPathNameByHandleW(folder,name,name.Capacity,0);
        if(count==0||count>=name.Capacity)return null;
        var text=name.ToString();
        return text.StartsWith(@"\\?\",StringComparison.Ordinal)?Path.TrimEndingDirectorySeparator(text[4..]):null;
    }

    internal static bool Parse(byte[] buffer,int length,long stop,Func<long,long,uint,uint,bool> visit)
    {
        if(length<8||length>buffer.Length)return false;
        for(int p=8;p<length;)
        {
            if(length-p<60)return false;
            int bytes=BitConverter.ToInt32(buffer,p);
            if(bytes<60||bytes>length-p||BitConverter.ToUInt16(buffer,p+4)!=2)return false;
            if(BitConverter.ToInt64(buffer,p+24)>=stop)break;
            if(!visit(BitConverter.ToInt64(buffer,p+8),BitConverter.ToInt64(buffer,p+16),
                BitConverter.ToUInt32(buffer,p+40),BitConverter.ToUInt32(buffer,p+52)))return false;
            p+=bytes;
        }
        return true;
    }
    public HashSet<string>? Since(string root,JournalPoint before,JournalPoint now,CancellationToken token)
    {
        using var vol=Volume(root);
        if(!Query(vol,out var id,out var first,out var next)||now.Journal!=id||before.Position<first||now.Position>next)return null;
        var parents=new Dictionary<long,string>();
        var inspected=new HashSet<long>();
        var changed=new HashSet<string>(StringComparer.Ordinal);
        string prefix=root.TrimEnd('\\')+"\\";
        bool Visit(long file,long parent,uint reason,uint attributes)
        {
            token.ThrowIfCancellationRequested();
            // Fall back on topology/permission events that could affect more than one subtree.
            if((reason&0x00010800)!=0)return false;
            if(!parents.TryGetValue(parent,out string? folder))
            {
                if(parents.Count>=4096)return false;
                folder=Resolve(vol,parent);
                if(folder==null)return false;
                parents[parent]=folder;
            }
            if(!folder.Equals(root,StringComparison.OrdinalIgnoreCase)&&!folder.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return true;
            if((attributes&0x410)!=0)return false;
            if((reason&7)!=0&&inspected.Add(file))
            {
                if(inspected.Count>8192)return false;
                using var h=ById(vol,file);
                byte[] info=new byte[52];
                if(h.IsInvalid||!GetFileInformationByHandle(h,info)||BitConverter.ToUInt32(info,40)!=1)return false;
            }
            changed.Add(folder.Length<=root.Length?"":folder[prefix.Length..]);
            return changed.Count<=1024;
        }
        byte[] request=new byte[40],block=new byte[131072];
        BitConverter.GetBytes(uint.MaxValue).CopyTo(request,8);
        BitConverter.GetBytes(id).CopyTo(request,32);
        long position=before.Position;
        if(now.Position-position>64L<<20)return null;
        while(position<now.Position)
        {
            token.ThrowIfCancellationRequested();
            BitConverter.GetBytes(position).CopyTo(request,0);
            if(!DeviceIoControl(vol,0x900bb,request,request.Length,block,block.Length,out int n,IntPtr.Zero)
                ||!Parse(block,n,now.Position,Visit))return null;
            long advanced=BitConverter.ToInt64(block,0);
            if(advanced<=position)return null;
            position=advanced;
        }
        return changed;
    }
}
