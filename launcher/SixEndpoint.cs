using System.Net;
using System.Runtime.InteropServices;
using U6.Online;

namespace Coast;

internal sealed partial class SixRuntime
{
    // Windows MIB_UDPTABLE_OWNER_PID (IPv4 only). A log line alone does not
    // show that the child actually holds the endpoint that we are sharing.
    [DllImport("iphlpapi.dll", ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetExtendedUdpTable(IntPtr buffer,ref int length,bool sort,int family,int table,uint reserved);

    internal static bool OwnsPort(string bind,int port,int pid)
    {
        const int ipv4=2, ownerPid=1, stride=12;
        int length=0;
        for(int attempt=0;attempt<4;attempt++){
            int capacity=length;
            if(capacity<0 || capacity>16*1024*1024)break;
            IntPtr buffer=capacity==0?IntPtr.Zero:Marshal.AllocHGlobal(capacity);
            try {
                uint result=GetExtendedUdpTable(buffer,ref length,false,ipv4,ownerPid,0);
                if(result==122)continue; // ERROR_INSUFFICIENT_BUFFER, including a growing table.
                if(result!=0 || capacity<4)break;
                int count=Marshal.ReadInt32(buffer);
                if(count<0 || count>(capacity-4)/stride)break;
                int address=BitConverter.ToInt32(IPAddress.Parse(bind).GetAddressBytes());
                for(int i=0;i<count;i++){
                    int row=4+i*stride;
                    if(Marshal.ReadInt32(buffer,row)==address &&
                       (Marshal.ReadByte(buffer,row+4)<<8 | Marshal.ReadByte(buffer,row+5))==port &&
                       Marshal.ReadInt32(buffer,row+8)==pid)return true;
                }
                return false;
            } finally {Marshal.FreeHGlobal(buffer);}
        }
        throw new Rejected("six-table");
    }

    internal const string Contract="U6 "+Release+"/11/191";
    internal static string GuestShare(string title,string local,string pin,string? router)
    {
        if(router==null)return Share(title,local,pin);
        var host=Invitation($"join {local} {pin}");
        if(host.Address.StartsWith("127.") || host.Address.Split(':')[1]!=router.Split(':').Last())
            throw new Rejected("six-wan");
        return Share(title,router,pin,true);
    }
    internal static string Share(string title,string address,string pin,bool internet=false)
    {
        if(!Wire.Label(title))throw new Rejected("label");
        var target=Invitation($"join {address} {pin}",internet);
        if(internet && !RouterLease.PublicIPv4(target.Address.Split(':')[0]))throw new Rejected("six-wan");
        return $"{Contract} | {title} | join {target.Address} {target.Pin}";
    }

    internal static (string Title,string Command) Unpack(string input)
    {
        if(input.Length>180 || input.Trim().Any(char.IsControl))throw new Rejected("six-invite");
        string text=input.Trim();
        if(!text.StartsWith("U6 ",StringComparison.Ordinal))return ("",text);
        var parts=text.Split(" | ",StringSplitOptions.None);
        if(parts.Length!=3 || !Wire.Label(parts[1]))throw new Rejected("six-invite");
        if(parts[0]!=Contract)throw new Rejected("six-version");
        return (parts[1],parts[2]);
    }
}
