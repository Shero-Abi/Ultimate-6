using System.Net;
using System.Runtime.InteropServices;
using U6.Online;

namespace Coast;

// UPnP IGD v1. Never replace another application's mapping. Request short
// leases so the router can reclaim the port even after a launcher crash.
internal sealed class RouterLease
{
    const uint Seconds=300;
    // Some IGD v1 routers use their own 24-hour lease even for a shorter request.
    const uint MaximumSeconds=86400;
    readonly Func<string,object[],object[]> invoke;
    readonly string ip,tag="U6-"+Guid.NewGuid().ToString("N")[..12];
    readonly ushort port;
    bool created;
    internal string Endpoint {get; private set;}="";

    internal RouterLease(string address,int number,Func<string,object[],object[]> actions)
    {
        if(!SixRuntime.Private(address) || address=="127.0.0.1" || number is <1024 or >65535)
            throw new Rejected("six-bind");
        ip=address;port=(ushort)number;invoke=actions;
    }

    internal static RouterLease Discover(string ip,int port)
    {
        var type=Type.GetTypeFromProgID("UPnP.UPnPDeviceFinder")??throw new Rejected("six-router");
        dynamic finder=Activator.CreateInstance(type)!;
        dynamic devices=finder.FindByType("urn:schemas-upnp-org:device:InternetGatewayDevice:1",0);
        if(devices.Count!=1)throw new Rejected("six-router");
        foreach(dynamic gateway in devices)
            foreach(dynamic wan in gateway.Children)
                foreach(dynamic connection in wan.Children)
                    foreach(dynamic service in connection.Services){
                        string name=service.ServiceTypeIdentifier;
                        if(!name.StartsWith("urn:schemas-upnp-org:service:WANIPConnection:",StringComparison.Ordinal) &&
                           !name.StartsWith("urn:schemas-upnp-org:service:WANPPPConnection:",StringComparison.Ordinal))continue;
                        return new RouterLease(ip,port,(action,args)=>{
                            object result=null!;
                            service.InvokeAction(action,args,ref result);
                            return result as object[]??[];
                        });
                    }
        throw new Rejected("six-router");
    }

    internal static bool PublicIPv4(string value)
    {
        if(!IPAddress.TryParse(value,out var addr) || addr.ToString()!=value || SixRuntime.Private(value))return false;
        return addr.GetAddressBytes() is [>0 and <224 and not 127,_,_,_]
            and not [100,>=64 and <=127,_,_] and not [169,254,_,_]
            and not [192,0,0 or 2,_] and not [198,18 or 19,_,_]
            and not [198,51,100,_] and not [203,0,113,_];
    }

    object[]? Lookup()
    {
        try {return invoke("GetSpecificPortMappingEntry",["",port,"UDP"]);}
        // Windows UPnP maps error 714 (NoSuchEntryInArray) to this HRESULT.
        catch(COMException e) when(e.HResult==unchecked((int)0x80040372)){return null;}
    }

    bool Owns(object[]? row)=>row is {Length:>=5} && Convert.ToInt32(row[0])==port &&
        row[1] as string==ip && row[3] as string==tag;

    internal void Refresh()
    {
        var wan=invoke("GetExternalIPAddress",[]);
        if(wan.Length!=1 || wan[0] is not string address || !PublicIPv4(address))
            throw new Rejected("six-wan");
        if(Endpoint!="" && Endpoint!=$"{address}:{port}")throw new Rejected("six-wan");
        var existing=Lookup();
        if(existing!=null && !Owns(existing))throw new Rejected("six-port");
        // Respect a rule removed by the router owner during play.
        if(created && existing==null)throw new Rejected("six-router");
        created=true;
        invoke("AddPortMapping",["",port,"UDP",port,ip,true,tag,Seconds]);
        var current=Lookup();
        if(!Owns(current) || !Convert.ToBoolean(current![2]) || Convert.ToUInt32(current[4]) is <120 or >MaximumSeconds)
            throw new Rejected("six-router");
        Endpoint=$"{address}:{port}";
    }

    internal bool Close()
    {
        if(!created)return true;
        try {
            if(Owns(Lookup())){
                invoke("DeletePortMapping",["",port,"UDP"]);
                if(Owns(Lookup()))return false;
            }
            created=false;
            return true;
        }catch(Exception){return false;}
    }
}
