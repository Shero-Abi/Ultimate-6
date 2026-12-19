#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using U6.Online;

namespace Coast;

internal sealed partial class SixRuntime
{
    // This test double can only re-enter the currently running debug program.
    // It never reads a path to an executable from a fixture or from the environment.
    string? fixture;
    internal static SixRuntime TestSession(string sandbox,string scenario)
    {
        var path=Directory.CreateDirectory(Path.Combine(sandbox,"process-fixture")).FullName;
        var session=new SixRuntime(path){fixture=scenario};
        session.locks.Add(File.Open(Path.Combine(path,"test.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None));
        return session;
    }

    void ConfigureFixture(ProcessStartInfo plan)
    {
        if(fixture==null)return;
        plan.FileName=Environment.ProcessPath!;
        plan.ArgumentList.Insert(0,fixture);
        plan.ArgumentList.Insert(0,"--six-fixture");
        if(Path.GetFileNameWithoutExtension(plan.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            plan.ArgumentList.Insert(0,typeof(SixRuntime).Assembly.Location);
    }

    internal static string FixturePin=>Convert.ToHexString(SHA256.HashData("test-certificate"u8));
    internal bool FixtureBound=>server is {HasExited:false} && OwnsPort("127.0.0.1",30120,server.Id);
    internal void ReleaseReady()=>server!.StandardInput.WriteLine("ready");

    internal SocketFinding InspectTestSocket(int port)
    {
        try {
            var child=server;
            if(child==null || child.HasExited || Pin==null)return SocketFinding.StateChanged;
            if(Address!=$"127.0.0.1:{port}")return SocketFinding.WrongTarget;
            int pid=child.Id;
            string address=Address,pin=Pin;
            CheckSocketTable.Owner Owner(){
                var current=server;
                if(current==null)return new(pid,false);
                return new(current.Id,current==child && !child.HasExited && Pin==pin && Address==address);
            }
            bool bound=Bound();
            var finding=CheckSocketTable.Inspect(port,pid,Owner,GetExtendedUdpTable);
            if(!CheckSocketTable.AllowsLoopback(finding))return finding;
            return bound && Bound() && Owner()==new CheckSocketTable.Owner(pid,true)
                ?finding:SocketFinding.StateChanged;
        }catch(Rejected){return SocketFinding.QueryFailed;}
        catch(InvalidOperationException){return SocketFinding.StateChanged;}
    }

    internal static int FixtureMain(string mode,string[] flags)
    {
        if(flags is not (["--config","server.toml"] or ["--config","server.toml","init"]) ||
           Environment.GetEnvironmentVariable("SIXM_RESTART")!="exit" ||
           Environment.GetEnvironmentVariable("SIXM_SERVER_UPDATE")!="off" ||
           !File.Exists("server.toml") || !File.ReadAllText("server.toml").Contains("127.0.0.1:30120"))
            return 3;
        bool init=flags.Length==3;
        using var handle=File.Open("owned-"+Environment.ProcessId+".lock",FileMode.CreateNew,FileAccess.Write,FileShare.None);
        if(init){
            if(mode=="cancel-init")Console.ReadLine();
            if(mode=="init-fail")return 4;
            if(mode=="init-empty")return 0;
            Directory.CreateDirectory("resources/chat");
            using var manifest=File.Open("resources/chat/resource.toml",FileMode.CreateNew,FileAccess.Write);
            return 0;
        }
        if(mode=="early-exit")return 5;
        int port=mode=="wrong-port"?30121:30120;
        using var udp=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp){ExclusiveAddressUse=true};
        if(mode is not ("false-ready" or "occupied"))udp.Bind(new IPEndPoint(IPAddress.Loopback,port));
        if(mode is not ("silent" or "cancel-ready" or "close-starting")){
            bool rotate=mode is "late-cancel" or "late-stale" or "late-ready";
            byte[] cert=rotate?"rotated-certificate"u8.ToArray():"test-certificate"u8.ToArray();
            File.WriteAllBytes("sixm-server.cert",cert);
            // Hold stdout until the WPF test releases it or cancellation requests shutdown.
            if(rotate && Console.ReadLine()!=(mode=="late-cancel"?"restart now":"ready"))return 8;
            string pin=mode=="wrong-pin"?new string('b',64):
                mode=="late-stale"?FixturePin:Convert.ToHexString(SHA256.HashData(cert));
            Console.WriteLine($"00:00 sixm-server on 127.0.0.1:{port} (UDP/QUIC); certificate sha256 {pin}");
            Console.Out.Flush();
            if(mode=="late-cancel"){
                File.WriteAllText("ready-after-cancel","sent");
                return 75;
            }
        }
        if(mode=="during-game"){
            // Synchronize the unexpected exit with the real status observer.
            var time=Stopwatch.StartNew();
            while(!File.Exists("exit-now") && time.ElapsedMilliseconds<8000)Thread.Sleep(20);
            return 6;
        }
        if(Console.ReadLine()!="restart now")return 7;
        using var receipt=File.Open("stopped-"+Environment.ProcessId,FileMode.CreateNew,FileAccess.Write);
        return 75;
    }
}

internal partial class OnlineWindow
{
    string? fixtureMode;
    Action<ProcessStartInfo>? verifyPlan;

    internal static void CheckPackageFlow(string output,Configuration config,TextWriter report,Action? rotate)
    {
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame=new DispatcherFrame();
        var task=PackageFlow(output,config,report,rotate);
        _=task.ContinueWith(_=>frame.Continue=false,TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    // A real UDP forwarder on a different ephemeral port. No external traffic,
    // port mapping, directory publication or clipboard writes in this test.
    static async Task CheckForwarder(string package,string invitation,int port,TextWriter report)
    {
        using var relay=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var host=new IPEndPoint(IPAddress.Loopback,port);
        IPEndPoint? guest=null;
        async Task Forward(){
            try {
                while(true){
                    var packet=await relay.ReceiveAsync(stop.Token).ConfigureAwait(false);
                    if(packet.RemoteEndPoint.Equals(host)){
                        if(guest!=null)await relay.SendAsync(packet.Buffer,guest,stop.Token).ConfigureAwait(false);
                    }else if(packet.RemoteEndPoint.Address.Equals(IPAddress.Loopback)){
                        guest=packet.RemoteEndPoint;
                        await relay.SendAsync(packet.Buffer,host,stop.Token).ConfigureAwait(false);
                    }
                }
            }catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        }
        var forwarding=Forward();
        try {
            var pin=SixRuntime.Invitation(invitation).Pin;
            string command=$"join {relay.Client.LocalEndPoint} {pin}";
            var probe=await SixRuntime.Probe(package,command,false,stop.Token);
            Require(probe is {Received:7,Online:0},"UDP forwarded certificate check");
            report.WriteLine("PASS forwarded probe, different UDP ports, same certificate, no join");
        }finally{stop.Cancel();await forwarding;}
    }

    static async Task PackageFlow(string output,Configuration config,TextWriter report,Action? rotate)
    {
        bool originalServer=rotate!=null;
        Loc.German=true;
        var a=new OnlineWindow(Path.Combine(output,"Host"),config){testLoopback=true,fixtureMode=originalServer?null:"ready"};
        var b=new OnlineWindow(Path.Combine(output,"Guest"),config);
        async Task Click(OnlineWindow window,System.Windows.Controls.Button button){
            Require(button.IsEnabled && button.Visibility==Visibility.Visible,button.Name);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if(window.request!=null)Require(!window.Backends.IsEnabled && window.SixCancel.Visibility==Visibility.Visible,"busy and cancel");
            await window.operation;
        }
        try {
            await Click(a,a.ImportPackage);
            Require(a.verified && !a.SixHost.IsEnabled && a.ServerTitle.Text=="","no prefilled server identity");
            a.ServerTitle.Text="Sunset RP";
            Require(a.SixHost.IsEnabled,"real import available");
            a.SixName.Text="Jules";
            a.SixPort.Text="0";
            Require(!a.SixHost.IsEnabled,"invalid port");
            int port=30120;
            if(originalServer){
                using var free=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
                port=((IPEndPoint)free.Client.LocalEndPoint!).Port;
            }
            a.SixPort.Text=port.ToString();
            Require(a.hostBind=="" && !a.remote,"loopback only");
            await Click(a,a.SixHost);
            void CheckBinding(){
                var finding=a.six?.InspectTestSocket(port)??SocketFinding.StateChanged;
                report.WriteLine($"UDP.{finding} 1");
                Require(CheckSocketTable.AllowsLoopback(finding),"UDP."+finding);
            }
            if(originalServer)CheckBinding();
            Require(a.six?.Bound()==true && a.SixPlay.IsEnabled && a.SixJoin.Text.Length>0,"owned loopback host "+a.Status.Text);
            Require(!a.ProfileShortcut.IsEnabled && a.PackageState()=="Server läuft","Active host state and profile lock");
            if(!originalServer)report.WriteLine($"PASS WPF debug fixture ready, owned UDP 127.0.0.1:{port}");
            string copied="";
            a.CopyInvitation(text=>copied=text);
            Shell.DrawOnline(a,output,"host-ready",600,670,1.5);
            await Click(b,b.JoinTab);
            Require(b.verified,"automatic verification on join");
            b.SixName.Text="Alex";
            b.RemoteCommand.Text=copied;
            Require(b.verified && !b.SixPlay.IsEnabled && b.Trust.IsEnabled,"manual trust required");
            if(originalServer && b.connectPackage){
                await Click(b,b.LinkCheck);
                Require(b.LinkResult.Text.StartsWith("Ping ") && b.LinkResult.Text.Contains("7/7") &&
                    b.LinkResult.Text.Contains("0/"+a.SixLimit.Text),"probe must not take a slot: "+b.LinkResult.Text);
                Require(!b.SixPlay.IsEnabled && b.Trust.IsChecked==false,"probe cannot approve host");
                report.WriteLine("PASS verified UDP probe "+b.LinkResult.Text);
                Shell.DrawOnline(b,output,"guest-link",600,670,1.5);
                await CheckForwarder(b.Package.Text,copied,port,report);
                Require(a.TunnelPanel.Visibility==Visibility.Visible,"tunnel available on running host");
                a.UseTunnel.IsChecked=true;
                a.TunnelClick(a.UseTunnel,new RoutedEventArgs());
                a.TunnelEndpoint.Text="127.0.0.1:30120";
                await Click(a,a.VerifyTunnel);
                Require(a.TunnelStatus.Text.Contains("IPv4") && a.SixJoin.Text==copied,"reject non-public tunnel without replacing host");
                a.UseTunnel.IsChecked=false;
                a.TunnelClick(a.UseTunnel,new RoutedEventArgs());
                b.RemoteCommand.Clear();
                Require(!b.LinkCheck.IsEnabled && b.LinkResult.Text=="","no stale probe");
                b.RemoteCommand.Text=copied;
            }else if(!b.connectPackage)Require(b.LinkPanel.Visibility!=Visibility.Visible,"legacy probe hidden");
            void Approve(){
                Require(b.Trust.IsEnabled && b.Trust.IsChecked==false,"fresh approval available");
                b.Trust.IsChecked=true;
                b.Trust.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.CheckBox.ClickEvent));
            }
            Approve();
            Require(b.SixPlay.IsEnabled && b.SixHost.Visibility==Visibility.Collapsed && b.six==null,"join only, no guest server");
            Shell.DrawOnline(b,output,"guest-ready",600,710,1.5);
            string profile=Path.Combine(b.Package.Text,"larp","mods-data","sixm","last-server.txt");
            var cert=Path.Combine(a.folder,"SixM","host","sixm-server.cert");
            string? lastLog=null;
            int attempts=0;
            string expectedIp="127.0.0.1";
            b.verifyPlan=plan=>{
                var target=SixRuntime.Invitation(copied);
                string pin=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cert))).ToLowerInvariant();
                string? logPath=plan.Environment["SIXM_HOST_LOG"];
                Require(plan.FileName==config.Engine && plan.Environment["LOCALAPPDATA"]==b.Package.Text &&
                    b.Package.Text!=a.Package.Text && target.Pin==pin && target.Address==expectedIp+":"+port &&
                    File.ReadAllText(profile)==target.Address+" "+pin && !plan.ArgumentList.Any(x=>x.Contains(pin)) &&
                    logPath!=null && logPath!=lastLog,"guest pin, endpoint, profile and fresh log");
                lastLog=logPath;attempts++;
            };
            await Click(b,b.SixPlay);
            Require(attempts==1 && b.TargetHint.Text.Contains("LAN-Einladung"),"local guest plan");
            DataObjectCopyingEventArgs CopyEvent(string text)=>new(new DataObject(DataFormats.UnicodeText,text),false);
            if(rotate!=null){
                // Preserve the actual first selection and guest consent until the same endpoint returns.
                a.SixJoin.SelectAll();
                Require(a.SixJoin.SelectedText==copied,"first selection");
                CheckBinding();
                var held=CopyEvent(a.SixJoin.SelectedText);
                await Click(a,a.SixHost);
                Require(a.six==null && a.SixJoin.Text=="" && !a.SixPlay.IsEnabled,"real stop clears invitation");
                using(var released=new UdpClient(new IPEndPoint(IPAddress.Loopback,port)))report.WriteLine("PASS port released");
                string SaveRoot(){
                    var hostDir=Path.GetDirectoryName(cert)!;
                    string relative=File.ReadLines(Path.Combine(hostDir,"server.toml"))
                        .Single(line=>line.StartsWith("resources = ")).Split('"')[1];
                    return Path.Combine(hostDir,relative,"save");
                }
                string firstSave=SaveRoot();
                const string fixture="""{"player":{"x":123,"y":456,"z":789}}""";
                File.WriteAllText(Path.Combine(firstSave,"store.json"),fixture);
                File.WriteAllText(Path.Combine(firstSave,"obsolete.luau"),"-- ignored");
                rotate();
                Require(a.hostBind=="" && a.SixPort.Text==port.ToString(),"same loopback target");
                await Click(a,a.SixHost);
                CheckBinding();
                string secondSave=SaveRoot();
                Require(firstSave!=secondSave && File.ReadAllText(Path.Combine(secondSave,"store.json"))==fixture &&
                    !File.Exists(Path.Combine(secondSave,"obsolete.luau")),"restore data only after real restart");
                report.WriteLine("PASS original server restarted with saved resource data and fresh scripts");
                await CheckRotated(held,2);
                CheckBinding();
                report.WriteLine("PASS exactly one expected target and all observed UDP sockets on loopback at readiness and before each stop");
                await Click(a,a.SixHost);
                Require(a.six==null && a.SixJoin.Text=="" && !a.SixPlay.IsEnabled,"real restart stopped");
                using(new UdpClient(new IPEndPoint(IPAddress.Loopback,port))){}
                string savedFile=Path.Combine(secondSave,"store.json");
                File.WriteAllText(savedFile,"{");
                await Click(a,a.SixHost);
                Require(a.six==null && a.Status.Text.Contains("store.json") && SaveRoot()==secondSave &&
                    File.ReadAllText(savedFile)=="{" && File.ReadAllText(Path.Combine(firstSave,"store.json"))==fixture,
                    "damaged store leaves both generations intact");
                File.WriteAllText(savedFile,fixture);
                report.WriteLine("PASS corrupt save refused without replacing active profile");
                for(int index=0;index<3;index++){
                    a.Browse();
                    Require(a.ServerCards.Items.Count==0 && a.Feature.Visibility==Visibility.Collapsed,"No local entries injected");
                    await Click(a,a.HostAction);
                    using(var reserved=new UdpClient(new IPEndPoint(IPAddress.Loopback,0)))
                        port=((IPEndPoint)reserved.Client.LocalEndPoint!).Port;
                    a.ServerTitle.Text="Direct "+index;
                    a.SixLimit.Text=(index+2).ToString();
                    a.SixPort.Text=port.ToString();
                    await Click(a,a.SixHost);
                    Require(a.six?.Bound()==true && a.SixPlay.IsEnabled && a.ServerTitle.Text=="Direct "+index &&
                        a.SixLimit.Text==(index+2).ToString() && a.six.Address=="127.0.0.1:"+port,"host action "+a.Status.Text);
                    CheckBinding();
                    await Click(a,a.SixHost);
                    using var releasedCard=new UdpClient(new IPEndPoint(IPAddress.Loopback,port));
                    report.WriteLine($"PASS host action {index}, loopback UDP {port}, join ready and stopped");
                }
                report.WriteLine("PASS p11.196 restarted once, guest plan only, stopped and loopback port released");
                return;
            }
            int middle=copied.Length-32;
            b.RemoteCommand.Text=copied[..middle]+(copied[middle]=='a'?'b':'a')+copied[(middle+1)..];
            Require(!b.SixPlay.IsEnabled && b.Trust.IsChecked==false && b.TargetHint.Text.Contains("Fingerabdruck geändert") &&
                File.ReadAllText(profile)==SixRuntime.Unpack(copied).Command[5..],"changed pin cannot reuse trust");
            report.WriteLine("PASS guest button to process boundary, DER pin, changed middle digit revoked trust");
            b.RemoteCommand.Text=copied.Replace("/11/","/10/");
            Require(!b.SixPlay.IsEnabled && b.Trust.IsChecked==false && !b.Trust.IsEnabled,"revoke after change");
            b.RemoteCommand.Text=copied.Replace("127.0.0.1","203.0.113.1");
            Require(!b.Trust.IsEnabled,"no implicit public join");
            b.PublicJoin.IsChecked=true;b.ChangedTarget();
            Require(b.Trust.IsEnabled,"explicit public preview");
            b.RemoteCommand.Text=copied.Replace("127.0.0.1","203.0.113.2");
            Require(b.PublicJoin.IsChecked==false && !b.Trust.IsEnabled,"public consent bound to target");
            await Click(a,a.SixHost);
            Require(a.six==null && a.SixJoin.Text.Length==0 && !a.SixPlay.IsEnabled,"stop clears invitation");
            using(var released=new UdpClient(new IPEndPoint(IPAddress.Loopback,port)))report.WriteLine("PASS port released");
            await Click(a,a.SixHost);
            Require(a.six?.Bound()==true && a.SixJoin.Text==copied,"restart after releasing UDP, same pin");
            a.CopyInvitation(text=>b.RemoteCommand.Text=text);
            Require(!b.SixPlay.IsEnabled && b.Trust.IsChecked==false,"confirm again after editing");
            Approve();
            await Click(b,b.SixPlay);
            Require(attempts==2,"guest play after restart");
            report.WriteLine("PASS second copied guest plan after restart with same pin and new log");
            a.SixJoin.SelectAll();
            var validCopy=CopyEvent(copied);
            a.SixJoin.RaiseEvent(validCopy);
            Require(!validCopy.CommandCancelled,"valid manual copy");
            if(!originalServer){
                var pendingCopy=CopyEvent(copied);
                void ExpectCopyBlocked(){
                    try {a.CopyInvitation(_=>throw new InvalidOperationException("copy before readiness"));}
                    catch(Rejected e) when(e.Code=="six-stale"){return;}
                    throw new InvalidOperationException("missing stale invitation refusal");
                }
                await Click(a,a.SixHost);
                foreach(string mode in new[]{"late-cancel","late-stale","late-ready"}){
                    a.fixtureMode=mode;
                    var start=Click(a,a.SixHost);
                    await Until(()=>a.six?.FixtureBound==true || start.IsCompleted);
                    Require(!start.IsCompleted && a.SixJoin.Text=="" && a.InvitePanel.Visibility==Visibility.Collapsed &&
                        !a.SixPlay.IsEnabled && a.SixCancel.IsEnabled,"bound but not ready");
                    ExpectCopyBlocked();
                    if(mode=="late-cancel")await Click(a,a.SixCancel);
                    else a.six!.ReleaseReady();
                    await start;
                    if(mode=="late-ready")break;
                    Require(a.six==null && a.SixJoin.Text=="" && !a.SixPlay.IsEnabled && a.SixHost.IsEnabled &&
                        (mode=="late-cancel"?a.Status.Text=="Abgebrochen" && File.Exists(Path.Combine(a.folder,"SixM","host","ready-after-cancel")):
                            a.Status.Text.Contains("Serverzertifikat")),"unusable delayed reply "+mode);
                    ExpectCopyBlocked();
                    report.WriteLine("PASS no invitation, copy or host join after "+mode);
                }
                await CheckRotated(pendingCopy,3);
            }
            async Task CheckRotated(DataObjectCopyingEventArgs pendingCopy,int expectedAttempts){
                var previous=SixRuntime.Invitation(copied);
                Require(a.six?.Bound()==true && a.SixPlay.IsEnabled,"restart readiness");
                Require(b.RemoteCommand.Text==copied && b.approvedTarget==previous &&
                    b.Trust.IsChecked==true && b.SixPlay.IsEnabled,"no silent change of guest target");
                report.WriteLine($"Before paste, guest still has previous pin, consent={b.Trust.IsChecked}, join enabled={b.SixPlay.IsEnabled}");
                a.CopyInvitation(text=>b.RemoteCommand.Text=copied=text);
                var current=SixRuntime.Invitation(copied);
                Require(previous.Address==current.Address && previous.Pin!=current.Pin &&
                    b.Trust.IsEnabled && b.Trust.IsChecked==false && !b.SixPlay.IsEnabled &&
                    b.TargetHint.Text.Contains("Fingerabdruck geändert") && File.ReadAllText(profile)==previous.Address+" "+previous.Pin,
                    "same port, rotated pin requires new consent");
                Approve();
                await Click(b,b.SixPlay);
                Require(attempts==expectedAttempts,"guest reapproved rotated certificate");
                report.WriteLine("PASS same UDP endpoint, new certificate, trust reset, reapproval and new pinned guest plan");
                a.SixJoin.SelectAll();
                a.SixJoin.RaiseEvent(pendingCopy);
                Require(pendingCopy.CommandCancelled && a.SixJoin.Text==copied && a.SixPlay.IsEnabled &&
                    a.InviteHint.Text.Contains("erneut kopieren"),"previous session copy payload");
                var freshCopy=CopyEvent(copied);
                a.SixJoin.RaiseEvent(freshCopy);
                Require(!freshCopy.CommandCancelled,"current selection after stale copy");
                a.SixJoin.Select(copied.Length-64,64);
                var pinCopy=CopyEvent(current.Pin);
                a.SixJoin.RaiseEvent(pinCopy);
                Require(!pinCopy.CommandCancelled,"current fingerprint selection");
                a.CopyInvitation(text=>Require(text==copied,"current full invitation"));
                report.WriteLine("PASS delayed previous copy cancelled, current invitation still usable");
            }
            a.SixJoin.Text=copied[..middle]+(copied[middle]=='a'?'b':'a')+copied[(middle+1)..];
            try {a.CopyInvitation(_=>throw new InvalidOperationException("stale pin copied"));}
            catch(Rejected ex) when(ex.Code=="six-stale"){}
            Require(a.SixJoin.Text=="" && !a.SixPlay.IsEnabled && a.SixHost.IsEnabled,"expired invitation keeps stop available");
            a.SixJoin.Text=copied[..middle]+(copied[middle]=='a'?'b':'a')+copied[(middle+1)..];
            a.InvitePanel.Visibility=Visibility.Visible;
            var manual=CopyEvent(a.SixJoin.Text);
            a.SixJoin.RaiseEvent(manual);
            Require(manual.CommandCancelled,"stale manual copy rejected");
            report.WriteLine("PASS loopback restart, stale displayed pin rejected, manual copy cancelled");
            await Click(a,a.SixHost);
            // No LAN bind. Drive the same picker, invitation validator and guest
            // launch path with deterministic interface and ready snapshots.
            const string wifi="192.168.10.31",wired="10.0.0.9";
            (string Ip,string Name)[] adapters=[];
            a.interfaces=()=>adapters;
            a.testLoopback=false;
            void RejectOffline(){
                try{a.OnlineBind();throw new InvalidOperationException("offline host started");}
                catch(Rejected e) when(e.Code=="six-bind"){}
            }
            RejectOffline();
            adapters=[("127.0.0.1","Loopback"),("169.254.1.1","Link"),("203.0.113.1","Public"),("::1","IPv6")];
            RejectOffline();
            var both=adapters.Concat([(wifi,"Wi-Fi"),(wired,"Ethernet"),(wifi,"Wi-Fi")]).ToArray();
            adapters=both;
            Require(a.ReadLan().Length==2 && a.OnlineBind()==wifi,"automatic interface without loopback");
            a.Refresh();
            Require(a.NeedsProfile && a.SixHost.Content.ToString()=="Online-Profil","public lobby requires a profile");
            Shell.DrawOnline(a,output,"internet-host-de",600,730,1.5);
            adapters=[(wired,"Ethernet")];
            Require(a.OnlineBind()==wired && !a.Available(wifi),"reselect live adapter before start");
            adapters=both;
            a.testLoopback=true;
            a.hostBind=wifi;
            report.WriteLine("PASS empty, loopback-only, invalid, duplicate, automatic interface and address loss");

            string lan=wifi+":"+port,lanPin=SixRuntime.Invitation(copied).Pin;
            var ready=SixRuntime.Ready($"sixm-server on {lan} (UDP/QUIC); certificate sha256 {lanPin}",port,wifi)!.Value;
            a.ShowInvitation(ready.Address,ready.Pin);
            expectedIp=wifi;
            a.WriteInvitation(a.ValidateInvitation(ready.Address,ready.Pin),text=>b.RemoteCommand.Text=copied=text);
            Require(!b.SixPlay.IsEnabled && b.Trust.IsChecked==false && b.TargetHint.Text.Contains("LAN  "+lan),"new guest target");
            Approve();
            Shell.DrawOnline(b,output,"lan-guest-de",560,740,1.5);
            await Click(b,b.SixPlay);
            Require(attempts==4,"guest profile carries selected LAN endpoint and complete pin");
            adapters=[(wired,"Ethernet")];
            try {a.ValidateInvitation(lan,lanPin);throw new InvalidOperationException("obsolete LAN accepted");}
            catch(Rejected e) when(e.Code=="six-stale"){}
            Require(a.SixJoin.Text=="" && a.InvitePanel.Visibility==Visibility.Collapsed,"lost before copying");
            a.UpdateLan(wired+":"+port,lanPin,true);
            Require(a.SixJoin.Text=="","no invitation on an alternative interface");
            adapters=both;
            a.UpdateLan(lan,lanPin,true);
            Require(a.ValidateInvitation(lan,lanPin)==copied,"same LAN address restores original invitation");
            report.WriteLine("PASS simulated LAN ready, correct guest address, port and DER pin, obsolete LAN blocked before copy");
            report.WriteLine("PASS WPF imported profiles, owned loopback UDP child, invitation, guest preflight, trust change, stop, restart, 144 dpi");
            Loc.German=false;
            var english=new OnlineWindow(output){interfaces=()=>both};
            english.SelectRoute(false);
            Require(english.OnlineHost && english.OnlineBind()==wifi && english.ListingTitle.Text=="Public online lobby","online host English");
            Shell.DrawOnline(english,output,"online-host-en",530,650,1);
            english.Close();await Until(()=>english.finished);
            await new OnlineWindow(output).StatusCase(output);
            report.WriteLine("PASS guest replay, delayed world, certificate check, connection, loss and reconnect");
        }finally {
            await a.EndSix();
            a.Close();b.Close();
            await Until(()=>a.finished && b.finished);
        }
    }

    internal static int CheckProcesses(string output)
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode=System.Windows.Interop.RenderMode.SoftwareOnly;
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame=new DispatcherFrame();
        var task=Cases(output);
        _=task.ContinueWith(_=>frame.Continue=false,TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        return 0;
    }

    static void Require(bool ok,string label)
    {
        if(!ok)throw new InvalidOperationException("SixM process test failed · "+label);
    }

    static async Task Until(Func<bool> done)
    {
        using var deadline=new CancellationTokenSource(8000);
        while(!done())await Task.Delay(25,deadline.Token);
    }

    internal void CheckInvitation(Action<int,int,string> render,string language)
    {
        string address="192.168.10.31:30120",pin=new string('b',64);
        testLoopback=true;
        using var fixture=SixRuntime.TestSession(folder,"ready");
        six=fixture;
        Package.Text="U6-SixM-p11.196";
        ServerTitle.Text="Sunset RP";
        SixName.Text="Jules";
        Refresh();
        hostBind="192.168.10.31";
        ShowInvitation(address,pin);
        Status.Text=Loc.T("Server ready · ","Server bereit · ")+address;
        string? copied=null;
        interfaces=()=>[("192.168.10.31","Wi-Fi")];
        WriteInvitation(ValidateInvitation(address,pin),text=>copied=text);
        Require(copied!=null && SixRuntime.Unpack(copied).Command=="join "+address+" "+pin && SixRuntime.Invitation(copied)==(address,pin),"copy and parse on PC B");
        render(560,820,"sixm-invite-"+language);
        Require(SixJoin.ExtentHeight<=SixJoin.ViewportHeight,"full pin visible");
        WriteInvitation(ValidateInvitation(address,pin),_=>throw new System.Runtime.InteropServices.COMException());
        Require(SixJoin.SelectedText==copied && InviteHint.Text.Contains("C"),"manual clipboard fallback");
        ShowInvitation("127.0.0.1:30120",pin);
        Require(InviteTitle.Text==Loc.T("This PC only","Nur dieser PC"),"local address warning");
        ClearInvitation();
        try {ValidateInvitation(address,pin);throw new InvalidOperationException("stale invitation");}
        catch(Rejected ex) when(ex.Code=="six-stale"){}
        interfaces=SixRuntime.Interfaces;
        hostBind="";
        testLoopback=false;
        Package.Clear();SixName.Clear();ServerTitle.Text="U6 Local";
        six=null;
        Refresh();
        Status.Text=PackageState();
    }

    async Task StatusCase(string sandbox)
    {
        string path=Path.Combine(sandbox,"guest.log");
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string connected="2026-12-15 INFO mod: [sixm] net: connected as #4; 1 others here";
        File.WriteAllText(path,"INFO mod: [sixm] net: will join the last server once the world is up\n"+
            "INFO mods: loaded sixm (fixture)\nINFO host: installed\n");
        var track=TrackGame(done.Task,()=>0,path,null);
        await Until(()=>Status.Text=="SixM initialized · waiting for the game world");
        File.AppendAllText(path,"INFO mod: [sixm] net: joining the last server: connecting to 127.0.0.1:30120, checking its certificate\n");
        await Until(()=>Status.Text=="Connecting · checking the server certificate");
        File.AppendAllText(path,connected+"\n");
        await Until(()=>Status.Text=="SixM reports a connection");
        File.AppendAllText(path,"[sixm] net: discon");
        await Task.Delay(750);
        File.AppendAllText(path,"nected: lost\r\n");
        await Until(()=>Status.Text=="SixM disconnected");
        File.AppendAllText(path,"[sixm] net: again: reconnecting\n");
        await Until(()=>Status.Text=="SixM reconnecting …");
        File.AppendAllText(path,"[sixm] net: refused: denied\n");
        await Until(()=>Status.Text=="SixM join failed");
        File.AppendAllText(path,connected+"\n");
        await Until(()=>Status.Text=="SixM reports a connection");
        File.AppendAllText(path,"[sixm] net: discon");
        await Task.Delay(750);
        File.Move(path,path+".old");
        File.WriteAllText(path,"[sixm] net: disconnected\n");
        await Until(()=>Status.Text=="SixM disconnected");
        File.WriteAllText(path,"");
        await Until(()=>Status.Text=="SixM log unavailable. Check F9.");
        File.AppendAllText(path,connected+"\n");
        await Until(()=>Status.Text=="SixM reports a connection");
        File.Delete(path);
        await Until(()=>Status.Text=="SixM log unavailable. Check F9.");
        File.WriteAllText(path,connected+"\n");
        await Until(()=>Status.Text=="SixM reports a connection");
        done.SetResult();
        await track;
        Require(!gameActive && Status.Text=="U6 exited · code 0","game exit");
        Close();
        await Until(()=>finished);
    }

    async Task StallCase(string sandbox)
    {
        string path=Path.Combine(sandbox,"slow.log");
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string connected="[sixm] net: connected as #4; 1 others here\n";
        const string expired="No SixM confirmation yet. Check F9.";
        File.WriteAllText(path,"INFO host: installed\n");
        var watch=WatchGame(done.Task,path,null,TimeSpan.FromMilliseconds(1500));
        try {
            await Until(()=>Status.Text=="SixM initialized · waiting for the game world");
            await Until(()=>Status.Text.StartsWith("World not ready yet."));
            File.AppendAllText(path,"[sixm] net: joining the last server: connecting to 127.0.0.1:30120\n");
            await Until(()=>Status.Text=="Connecting · checking the server certificate");
            await Until(()=>Status.Text==expired);
            File.AppendAllText(path,connected);
            await Until(()=>Status.Text=="SixM reports a connection");
            await Task.Delay(1800);
            Require(Status.Text=="SixM reports a connection","no timeout after connection");
            File.AppendAllText(path,"[sixm] net: disconnected\n[sixm] net: again: reconnecting\n");
            await Until(()=>Status.Text=="SixM reconnecting …");
            await Until(()=>Status.Text==expired);
            File.Delete(path);
            await Until(()=>Status.Text=="SixM log unavailable. Check F9.");
            using(var held=File.Open(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                held.Write(System.Text.Encoding.UTF8.GetBytes(connected));
                await Task.Delay(1000);
            }
            await Until(()=>Status.Text=="SixM reports a connection");
        } finally {
            done.TrySetResult();
            await watch;
            Close();
            await Until(()=>finished);
        }
    }

    static async Task Cases(string output)
    {
        string sandbox=Directory.CreateDirectory(Path.Combine(output,"tests","process-"+Guid.NewGuid().ToString("N"))).FullName;
        using var report=new StreamWriter(Path.Combine(output,"six-process.txt")){AutoFlush=true};
        await CheckPublicLobby(Path.Combine(sandbox,"public"));
        report.WriteLine("PASS online-only publication, invalid route, rollback, late cancellation, renewal and withdrawal");
        await new OnlineWindow(sandbox).StatusCase(sandbox);
        report.WriteLine("PASS guest status transitions and offline return");
        await new OnlineWindow(sandbox).StallCase(sandbox);
        report.WriteLine("PASS loading and reconnect timeouts, late confirmation and locked log recovery");
        string host=Path.Combine(sandbox,"SixM","host");
        string[] Handles()=>Directory.GetFiles(host,"owned-*.lock",SearchOption.AllDirectories);
        foreach(var mode in new[]{"ready","restart","false-ready","occupied","wrong-pin","init-fail","init-empty","wrong-port","early-exit","cancel-init",
                                   "cancel-ready","during-game","close-ready","close-starting","silent"}){
            var window=new OnlineWindow(sandbox){testLoopback=true,hostBind="127.0.0.1"};
            window.ServerTitle.Text="Process checks";
            using var session=SixRuntime.TestSession(sandbox,mode);
            using var cancel=new CancellationTokenSource();
            var before=Directory.Exists(host)?Handles():[];
            string config=Path.Combine(host,"server.toml");
            var beforeConfig=File.Exists(config)?File.ReadAllText(config):null;
            int expected=mode=="occupied"?0:mode is "cancel-init" or "init-fail" or "init-empty"?1:2;
            using var other=mode=="occupied"?new UdpClient(new IPEndPoint(IPAddress.Loopback,30120)):null;
            if(other!=null)Require(SixRuntime.OwnsPort("127.0.0.1",30120,Environment.ProcessId),"port already owned by parent");
            window.six=session;
            try {
                var start=session.StartHost(sandbox,30120,8,"127.0.0.1",cancel.Token);
                if(mode is "cancel-init" or "cancel-ready" or "close-starting"){
                    await Until(()=>Handles().Length>=before.Length+expected);
                    if(mode=="close-starting"){
                        window.request=cancel;
                        window.operation=ObserveCancellation(start);
                        window.Close();
                        await Until(()=>window.finished);
                    }else cancel.Cancel();
                }
                await start;
                Require(mode is "ready" or "restart" or "during-game" or "close-ready",mode+" unexpectedly ready");
                Require(session.Running && session.Pin==SixRuntime.FixturePin && session.Address=="127.0.0.1:30120",mode);
                window.ShowInvitation(session.Address!,session.Pin!);
                var observer=window.ObserveSix(session);
                if(mode=="during-game"){
                    window.gameActive=true;
                    string path=Path.Combine(sandbox,"fixture.log");
                    var gameExit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    File.WriteAllText(path,"[sixm] net: connected as #1; 0 others here\n");
                    var watch=window.WatchGame(gameExit.Task,path,session);
                    await Until(()=>window.Status.Text==GameStatus("[sixm] net: connected as #1; 0 others here"));
                    File.WriteAllText(Path.Combine(host,"exit-now"),"");
                    await observer.WaitAsync(TimeSpan.FromSeconds(8));
                    File.AppendAllText(path,"[sixm] net: connected as #2; 0 others here\n");
                    await watch.WaitAsync(TimeSpan.FromSeconds(3));
                    Require(window.Status.Text=="SixM server exited." && window.SixJoin.Text.Length==0,"late log after server exit");
                    gameExit.SetResult();
                    window.gameActive=false;
                    await window.EndSix();
                }else if(mode=="close-ready"){
                    window.Close();
                    await Until(()=>window.finished);
                }else await window.EndSix();
                await observer;
            } catch(Rejected e) when(e.Code=="six-host" && mode is "early-exit" or "init-fail" or "init-empty"){}
              catch(Rejected e) when(e.Code=="six-cert" && mode=="wrong-pin"){}
              catch(Rejected e) when(e.Code=="six-port" && mode is "wrong-port" or "false-ready" or "occupied"){}
              catch(OperationCanceledException) when(mode is "cancel-init" or "cancel-ready" or "close-starting"){}
              catch(TimeoutException) when(mode=="silent"){}
            finally {
                // The fallback must never turn a cleanup failure into a passing test.
                bool leaked=session.Running;
                try {
                    if(leaked)await session.StopHost();
                    Require(!leaked,mode+" leaked process");
                    using var exclusive=File.Open(Path.Combine(host,"launcher.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                    using var assets=File.Open(Path.Combine(sandbox,"process-fixture","test.lock"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                } finally {session.Dispose();}
            }
            var children=Handles().Except(before).ToArray();
            Require(children.Length==expected,mode+" child count");
            if(expected<2)Require(File.ReadAllText(config)==beforeConfig,mode+" preserved previous resource path");
            foreach(string path in children){
                using var free=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                if(Path.GetDirectoryName(path)==host && mode is not ("early-exit" or "during-game"))
                    Require(File.Exists(Path.Combine(host,"stopped-"+Path.GetFileNameWithoutExtension(path)[6..])),mode+" clean stop");
            }
            report.WriteLine("PASS "+mode+" · "+string.Join(", ",children.Select(p=>Path.GetFileNameWithoutExtension(p)[6..]))+" · locks released");
        }
    }

    static async Task ObserveCancellation(Task start)
    {
        try {await start;}catch(OperationCanceledException){}
    }
}
#endif
