using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Diskly;

// Query properties supported by the Windows storage driver. No raw device reads or writes.
internal static class DeviceSensors
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint sharing,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle h,uint control,byte[] input,int length,
        [Out] byte[] output,int capacity,out int written,IntPtr asyncState);

    static byte[]? Query(SafeFileHandle handle,int property,bool nvme)
    {
        byte[] request=new byte[nvme?560:12],reply=new byte[4096];
        void Put(int pos,int value)=>BitConverter.TryWriteBytes(request.AsSpan(pos),value);
        Put(0,property);
        if(nvme)
        {
            // STORAGE_PROTOCOL_SPECIFIC_DATA, NVMe SMART / Health Information log (02h).
            Put(8,3); Put(12,2); Put(16,2); Put(24,40); Put(28,512);
        }
        if(!DeviceIoControl(handle,0x002D1400,request,request.Length,reply,reply.Length,out int n,IntPtr.Zero)
            || n<8 || n>reply.Length)return null;
        return reply[..n];
    }

    internal static DiskVitals Decode(DiskVitals d,byte[] data)
    {
        if(data.Length<560 || BitConverter.ToInt32(data,8)!=3 || BitConverter.ToInt32(data,12)!=2 ||
            BitConverter.ToInt32(data,28)<512)return d;
        int offset=BitConverter.ToInt32(data,24);
        if(offset<40 || offset>data.Length-520)return d;
        int start=offset+8;
        int temp=BitConverter.ToUInt16(data,start+1)-273;
        if(temp is <=0 or >150)return d;
        long? Counter(int index)
        {
            long value=BitConverter.ToInt64(data,start+index);
            return value>=0 && BitConverter.ToUInt64(data,start+index+8)==0 ? value : null;
        }
        return d with {Temp=temp,Wear=data[start+5],Hours=Counter(128)??d.Hours,
            MediaErrors=Counter(160),Critical=data[start],Kind=d.Kind is "HDD"?"HDD":"SSD"};
    }

    // STORAGE_PREDICT_FAILURE wraps a vendor-specific 512-byte block. Only decode the
    // common ATA layout on mechanical SATA/ATA devices, after checking its checksum.
    internal static DiskVitals DecodeAta(DiskVitals disk,byte[] reply)
    {
        if(reply.Length!=516)return disk;
        disk=disk with {PredictFailure=BitConverter.ToUInt32(reply,0)!=0};
        if(BitConverter.ToUInt16(reply,4) is 0 or 65535 || reply.AsSpan(4).ToArray().Sum(x=>(int)x)%256!=0)return disk;
        Dictionary<int,long> raw=[];
        for(int p=6;p<366;p+=12)
        {
            int id=reply[p];
            if(id==0)continue;
            if(!raw.TryAdd(id,BitConverter.ToUInt32(reply,p+5)))return disk;
        }
        long? Value(int id)=>raw.TryGetValue(id,out long value) && value<uint.MaxValue ? value : null;
        long? temp=Value(194)&255;
        return disk with {
            Temp=disk.Temp is >0 and <151 ? disk.Temp : temp is >0 and <151 ? (int)temp : null,
            Hours=disk.Hours??(Value(9) is long hours && hours<500000 ? hours : null),
            Starts=disk.Starts??Value(4),Parks=disk.Parks??Value(193),
            Reallocated=Value(5),Pending=Value(197),Uncorrectable=Value(198)
        };
    }

    internal static DiskVitals Read(DiskVitals disk)
    {
        if(disk.Number<0)return disk;
        using var handle=CreateFileW(@"\\.\PhysicalDrive"+disk.Number,0,3,IntPtr.Zero,3,0,IntPtr.Zero);
        if(handle.IsInvalid)return disk;
        if(disk.Bus.Equals("NVMe",StringComparison.OrdinalIgnoreCase))
        {
            foreach(int id in new[]{50,49})
            {
                if(Query(handle,id,true) is not {} bytes)continue;
                var result=Decode(disk,bytes);
                if(result!=disk)return result;
            }
        }
        if(disk.Mechanical && disk.Bus is "ATA" or "SATA")
        {
            byte[] result=new byte[516];
            if(DeviceIoControl(handle,0x002D1100,[],0,result,result.Length,out int n,IntPtr.Zero) && n==result.Length)
                disk=DecodeAta(disk,result);
        }
        if(disk.Temp is null or 0)
        {
            if(Query(handle,52,false) is {Length:>=40} info && BitConverter.ToUInt16(info,12)>0)
            {
                int t=BitConverter.ToInt16(info,26),max=BitConverter.ToInt16(info,10);
                if(t is >0 and <151)return disk with {Temp=t,MaxTemp=max is >0 and <151?max:disk.MaxTemp};
            }
        }
        return disk;
    }
}
