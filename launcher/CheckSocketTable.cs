#if DEBUG
using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace Coast;

// Diagnostics for the private-host test only. Never retain or report endpoint data.
internal enum SocketFinding
{
    Ok, Missing, WrongTarget, Duplicate, ExtraLocal, NonLoopback, Wildcard,
    SizeQueryFailed, QueryFailed, SizeChanged, InvalidSize, InvalidRows, PidChanged, StateChanged
}

internal static class CheckSocketTable
{
    internal static bool AllowsLoopback(SocketFinding finding)=>
        finding is SocketFinding.Ok or SocketFinding.ExtraLocal;

    internal delegate uint ReadTable(IntPtr buffer,ref int length,bool sort,int family,int table,uint reserved);
    internal readonly record struct Owner(int Pid,bool Active);

    internal static SocketFinding Inspect(int port,int pid,Func<Owner> owner,ReadTable query)
    {
        SocketFinding State(){
            var now=owner();
            if(now.Pid!=pid)return SocketFinding.PidChanged;
            return now.Active?SocketFinding.Ok:SocketFinding.StateChanged;
        }
        int expected=0,local=0;
        bool wildcard=false,outside=false;
        foreach(var (family,stride) in new[]{(2,12),(23,28)}){
            var before=State();
            if(before!=SocketFinding.Ok)return before;
            int size=0;
            if(query(IntPtr.Zero,ref size,false,family,1,0)!=122)return SocketFinding.SizeQueryFailed;
            if(size is <4 or >16777216)return SocketFinding.InvalidSize;
            // Do not retry a changing snapshot into a pass. A second 122 is a distinct refusal.
            byte[] data=new byte[size+4096];
            int length=data.Length;
            var pinned=GCHandle.Alloc(data,GCHandleType.Pinned);
            uint result;
            try {result=query(pinned.AddrOfPinnedObject(),ref length,false,family,1,0);}
            finally {pinned.Free();}
            if(result==122)return SocketFinding.SizeChanged;
            if(result!=0)return SocketFinding.QueryFailed;
            if(length<4 || length>data.Length)return SocketFinding.InvalidSize;
            int count=BinaryPrimitives.ReadInt32LittleEndian(data);
            if(count<0 || count>(length-4)/stride)return SocketFinding.InvalidRows;
            for(int i=0;i<count;i++){
                var row=data.AsSpan(4+i*stride,stride);
                if(BinaryPrimitives.ReadInt32LittleEndian(row[^4..])!=pid)continue;
                int actual=BinaryPrimitives.ReadUInt16BigEndian(row[^8..]);
                if(actual==0)return SocketFinding.InvalidRows;
                var ip=new IPAddress(row[..(family==2?4:16)]);
                if(ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))wildcard=true;
                else if(!IPAddress.IsLoopback(ip))outside=true;
                else if(ip.Equals(IPAddress.Loopback) && actual==port)expected++;
                else local++;
            }
            var after=State();
            if(after!=SocketFinding.Ok)return after;
        }
        if(wildcard)return SocketFinding.Wildcard;
        if(outside)return SocketFinding.NonLoopback;
        if(expected==0)return local==0?SocketFinding.Missing:SocketFinding.WrongTarget;
        if(expected>1)return SocketFinding.Duplicate;
        return local>0?SocketFinding.ExtraLocal:SocketFinding.Ok;
    }
}
#endif
