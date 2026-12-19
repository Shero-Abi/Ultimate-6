#if DEBUG
using System.IO;
using U6.Online;

namespace Coast;

public partial class Shell
{
    static void CheckSix(Configuration config,string sandbox)
    {
        void Deny(string code,Action action){
            try {action();}
            catch(Rejected e) when(e.Code==code){return;}
            throw new InvalidOperationException("Expected refusal "+code);
        }
        var original=Environment.GetEnvironmentVariable("LOCALAPPDATA");
        string package=Path.Combine(sandbox,"U6-SixM-p11.196");
        string Fixture(string folder,string file){
            string dir=Directory.CreateDirectory(Path.Combine(package,folder)).FullName;
            string path=Path.Combine(dir,file);
            File.WriteAllText(path,"Fixture, never executable");
            return path;
        }
        Deny("six-missing",()=>SixRuntime.Verify(package));
        Fixture("server","sixm-server.exe");
        Fixture(@"larp\mods","sixm_host.dll");
        Deny("six-missing",()=>SixRuntime.Verify(package));
        Fixture(@"larp\mods\sixm","sixm.dll");
        Deny("six-hash",()=>SixRuntime.Verify(package));
        Fixture(@"larp\mods","other.asi");
        Deny("six-extra",()=>SixRuntime.Verify(package));
        Deny("six-disabled",()=>SixRuntime.RunnerFolders(config.Engine,"1"));
        foreach(var target in new[]{("root","sixm_host.dll","u6.exe"),("bin","alien.ASI","larp.exe")}){
            string root=Path.Combine(sandbox,"collide-"+target.Item1);
            string bin=Directory.CreateDirectory(Path.Combine(root,"bin")).FullName;
            string exe=Path.Combine(bin,target.Item3);
            File.WriteAllText(exe,"Fixture only");
            var mods=Directory.CreateDirectory(Path.Combine(target.Item1=="root"?root:bin,"mods"));
            File.WriteAllText(Path.Combine(mods.FullName,target.Item2),"Fixture only");
            Deny("six-collision",()=>SixRuntime.RunnerFolders(exe,null));
        }
        var host=SixRuntime.PrepareHost(package,Path.Combine(sandbox,"host-only"),30120,8);
        var toml=File.ReadAllText(Path.Combine(host.WorkingDirectory,"server.toml"));
        Check(host.ArgumentList.SequenceEqual(new[]{"--config","server.toml"}) &&
            host.Environment["SIXM_SERVER_UPDATE"]=="off" && host.Environment["SIXM_RESTART"]=="exit" &&
            toml.Contains("127.0.0.1:30120") && toml.Contains("open_port = false") &&
            toml.Contains("who = \"home\"") && toml.Contains("enabled = false") &&
            toml.Contains("update_resources = false"),"SixM private host plan");
        var pin=new string('a',64);
        string line=$"00:20 sixm-server on 127.0.0.1:30120 (UDP/QUIC); certificate sha256 {pin}";
        var match=SixRuntime.Ready(line,30120);
        Check(match?.Pin==pin && SixRuntime.Ready(line[..^1],30120)==null,"SixM fingerprint parser");
        Deny("six-port",()=>SixRuntime.Ready(line,30122));
        var plan=config.Plan(six:true);
        var work=Path.Combine(sandbox,"client-only");
        SixRuntime.PrepareClient(plan,package,work,match!.Value.Address,pin,"Sim User");
        string data=Path.Combine(package,"larp","mods-data","sixm");
        Check(plan.FileName==config.Engine && plan.FileName.EndsWith(Path.Combine("bin","u6.exe")) &&
            plan.Environment["LARP_U6_OVERLAY"]==config["perf_overlay"] &&
            plan.Environment["LARP_U6_LMB_HUD"]=="off" && plan.Environment["LARP_PERF_OVERLAY"]=="0" &&
            plan.Environment["LARP_PANEL_CORNER"]=="top-left" &&
            plan.Environment["LOCALAPPDATA"]==package && File.Exists(Path.Combine(data,"no-update.txt")) &&
            File.Exists(Path.Combine(package,"larp","logs",".sixm-reports-off")) &&
            File.ReadAllText(Path.Combine(data,"last-server.txt"))=="127.0.0.1:30120 "+pin &&
            plan.Environment["LARP_DATA_DIR"]==Path.Combine(work,"data") &&
            plan.Environment["LARP_CACHE_DIR"]==Path.Combine(work,"cache"),"SixM isolated profile, u6.exe, U6 overlay and pinned autojoin");
        string lan="192.168.10.31";
        var lanHost=SixRuntime.PrepareHost(package,Path.Combine(sandbox,"plan-only-lan"),30120,8,lan);
        Check(File.ReadAllText(Path.Combine(lanHost.WorkingDirectory,"server.toml")).Contains("192.168.10.31:30120"),"LAN plan only");
        var lanLine=line.Replace("127.0.0.1",lan);
        var ready=SixRuntime.Ready(lanLine,30120,lan);
        Check(ready?.Address==lan+":30120","LAN address and pin");
        string invite=$"join {ready!.Value.Address} {ready.Value.Pin}";
        var peer=SixRuntime.Invitation(invite);
        var share=SixRuntime.Share("Night RP",peer.Address,peer.Pin);
        Check(SixRuntime.Invitation(share)==peer && SixRuntime.Unpack(share)==("Night RP",invite),"Named invitation");
        // All WAN operations in this suite use an in-memory IGD.
        const string wan="8.8.8.8";
        var routed=SixRuntime.TunnelShare(share,wan+":45200");
        Check(!routed.Contains(lan) && SixRuntime.Invitation(routed,true)==(wan+":45200",peer.Pin),"tunnel uses guest port with the host certificate");
        Deny("six-invite",()=>SixRuntime.Invitation(routed));
        Deny("six-invite",()=>SixRuntime.TunnelShare(share,wan+":53"));
        Deny("six-wan",()=>SixRuntime.TunnelShare(share,lan+":45200"));
        object[]? mapping=null;
        int deletes=0;
        object[] Router(string action,object[] args){
            if(action=="GetExternalIPAddress")return [wan];
            if(action=="GetSpecificPortMappingEntry")
                return mapping??throw new System.Runtime.InteropServices.COMException("Absent",unchecked((int)0x80040372));
            if(action=="AddPortMapping"){
                Check(args[2] as string=="UDP" && (ushort)args[1]==30120 && (ushort)args[3]==30120 &&
                    (string)args[4]==lan && (uint)args[7]==300,"router endpoint");
                mapping=[args[3],lan,true,args[6],86400u];
            }else if(action=="DeletePortMapping"){deletes++;mapping=null;}
            else throw new InvalidOperationException(action);
            return [];
        }
        var lease=new RouterLease(lan,30120,Router);
        lease.Refresh();lease.Refresh();
        string guest=SixRuntime.GuestShare("Night RP",peer.Address,peer.Pin,lease.Endpoint);
        Deny("six-invite",()=>SixRuntime.Invitation(guest));
        Check(SixRuntime.Invitation(guest,true)==(wan+":30120",peer.Pin) &&
            SixRuntime.Invitation(share)==peer,"public guest, private host, same certificate");
        Deny("six-wan",()=>SixRuntime.GuestShare("Night RP",peer.Address,peer.Pin,wan+":30121"));
        foreach(string ip in new[]{lan,"100.64.0.1","127.0.0.1","0.0.0.0","224.0.0.1","169.254.1.1","::1"})
            Deny("six-wan",()=>new RouterLease(lan,30120,(_,_)=>[ip]).Refresh());
        Check(lease.Close() && lease.Close() && deletes==1 && mapping==null,"remove only once");
        lease.Refresh();
        mapping![3]="different owner";
        Deny("six-port",lease.Refresh);
        Check(lease.Close() && deletes==1 && mapping!=null,"preserve replacement rule");
        Deny("six-port",()=>new RouterLease(lan,30120,Router).Refresh());
        mapping=null;
        lease.Refresh();
        mapping=null;
        Deny("six-router",lease.Refresh);
        Check(lease.Close() && mapping==null,"manual removal is respected");
        Deny("six-version",()=>SixRuntime.Invitation(share.Replace("p11.196","p11.197")));
        Deny("six-invite",()=>SixRuntime.Invitation(share.Replace("Night RP","Bad\nname")));
        Deny("label",()=>SixRuntime.PrepareHost(package,work,30120,8,title:"Bad\"name"));
        Check(OnlineWindow.LoaderResult("Mod sixm_host loaded (path).")==true &&
            OnlineWindow.LoaderResult("Mod sixm_host did not load (Windows error 126): running without it.")==false &&
            OnlineWindow.LoaderResult("Mod example loaded (path).")==null,"SixM loader evidence");
        Check(OnlineWindow.GameStatus("[sixm] net: connected as #not-a-real-id")==null,"Reject partial handshake");
        var named=SixRuntime.PrepareHost(package,Path.Combine(sandbox,"named"),30120,8,title:"Night RP");
        Check(File.ReadAllText(Path.Combine(named.WorkingDirectory,"server.toml")).Contains("name = \"Night RP\""),"Server name");
        foreach(var invalid in new[]{invite[..^1],invite.Replace(lan,"0.0.0.0"),invite.Replace(lan,"8.8.8.8"),invite+"\nother"})
            Deny("six-invite",()=>SixRuntime.Invitation(invalid));
        Deny("six-port",()=>SixRuntime.Ready(lanLine,30120));
        Deny("six-bind",()=>SixRuntime.PrepareHost(package,work,30120,8,"0.0.0.0"));
        var clientB=config.Plan(six:true);
        var packageB=Path.Combine(sandbox,"PC-B","U6-SixM-p11.196");
        var workB=Path.Combine(sandbox,"PC-B","game");
        SixRuntime.PrepareClient(clientB,packageB,workB,peer.Address,peer.Pin,"Peer B");
        Check(File.ReadAllText(Path.Combine(packageB,"larp","mods-data","sixm","last-server.txt"))==invite[5..] &&
            clientB.Environment["SIXM_CLIENT_DLL"]==Path.Combine(packageB,"larp","mods","sixm","sixm.dll") &&
            clientB.Environment["LARP_DATA_DIR"]!=plan.Environment["LARP_DATA_DIR"] &&
            !File.Exists(Path.Combine(workB,"server.toml")) &&
            File.ReadAllText(Path.Combine(data,"name.txt"))=="Sim User","independent PC B without local host");
        Check(OnlineWindow.GameStatus("host: installed")!=OnlineWindow.GameStatus("[sixm] net: connected as #1; 0 others here") &&
            OnlineWindow.GameStatus("host: not installed: failed")!=null &&
            OnlineWindow.GameStatus("player connected as #1")==null,"server and client status separation");
        var distant=invite.Replace(lan,"203.0.113.26");
        Deny("six-invite",()=>SixRuntime.Invitation(distant));
        Deny("six-invite",()=>SixRuntime.Invitation(distant+" && invalid",true));
        Deny("six-invite",()=>SixRuntime.Invitation(distant.Replace("203.0.113.26","224.1.1.1"),true));
        Deny("six-bind",()=>SixRuntime.PrepareHost(package,work,30120,8,"203.0.113.26"));
        var outside=SixRuntime.Invitation(distant,true);
        var planC=config.Plan(six:true);
        var packageC=Path.Combine(sandbox,"PC-C","U6-SixM-p11.196");
        SixRuntime.PrepareClient(planC,packageC,Path.Combine(sandbox,"PC-C","game"),outside.Address,outside.Pin,"Peer C",true);
        Check(File.ReadAllText(Path.Combine(packageC,"larp","mods-data","sixm","last-server.txt"))==distant[5..] &&
            !planC.ArgumentList.Any(a=>a.Contains("203.0.113.26") || a.Contains(pin)),"explicit public join data, never a command");
        var stable=Path.Combine(sandbox,"persistent");
        var h1=SixRuntime.PrepareHost(package,stable,30120,8,lan,"first");
        string[] retained={"sixm-server.key","sixm-server.cert","sixm-server.cert.key","admins.txt","bans.json","data/player.db"};
        Directory.CreateDirectory(Path.Combine(stable,"data"));
        foreach(var file in retained)File.WriteAllText(Path.Combine(stable,file),"fixture-"+file);
        var h2=SixRuntime.PrepareHost(package,stable,30125,10,lan,"second");
        Check(h1.WorkingDirectory==h2.WorkingDirectory && retained.All(file=>File.ReadAllText(Path.Combine(stable,file))=="fixture-"+file) &&
            File.ReadAllText(Path.Combine(stable,"server.toml")).Contains("bundles/second/resources"),"same server store, fresh bundled resources");
        File.WriteAllText(Path.Combine(stable,"server.toml"),"# private owner config");
        Deny("six-profile",()=>SixRuntime.PrepareHost(package,stable,30125,10,lan,"third"));
        var offline=config.Plan();
        Check(Environment.GetEnvironmentVariable("LOCALAPPDATA")==original &&
            offline.Environment["LOCALAPPDATA"]==config.ModProfile && offline.ArgumentList.Contains("-DataRoot") &&
            offline.ArgumentList.Contains(config.Root) &&
            offline.Environment["LARP_CACHE_DIR"]==Path.Combine(config.LmbRoot,"cache-v06") &&
            !offline.Environment.ContainsKey("SIXM_CLIENT_DLL") && offline.FileName!=plan.FileName,"SixM offline isolation");
    }
}
#endif
