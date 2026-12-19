using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using U6.Online;

if(args is ["--peer"]) {
    await PeerProcess.Run();
    return;
}

if(args is not [var serverExe,var simExe])throw new ArgumentException("U6.Tests <server exe> <sim exe>");
var folder=Path.GetFullPath(Path.Combine("target","rp-tests",Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(folder);
var invite=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var config=Path.Combine(folder,"settings.local.json");
File.WriteAllText(Path.Combine(folder,"invite.private"),invite);
using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct=deadline.Token;
var children=new List<Process>();
var log=new List<string>();
using var ada=Identity.Load(Path.Combine(folder,"identity.private"));
using var ben=Identity.Load(Path.Combine(folder,"ben.private"));
using var guest=new Identity();
Endpoint ep=new("127.0.0.1",0);

void Check(bool ok,string label)
{
    if(!ok)throw new Exception("FAIL "+label);
    Console.WriteLine("PASS "+label);
}
Process Spawn(string exe,string? argument=null,string? pipe=null)
{
    var start=new ProcessStartInfo(Path.GetFullPath(exe)){
        WorkingDirectory=folder,UseShellExecute=false,CreateNoWindow=true,
        RedirectStandardInput=true,RedirectStandardOutput=true
    };
    if(argument!=null)start.ArgumentList.Add(argument);
    if(pipe!=null)start.Environment["U6_RP_PIPE"]=pipe;
    var process=Process.Start(start)!;
    children.Add(process);
    return process;
}
async Task<string> Line(Process child)
{
    string value=await child.StandardOutput.ReadLineAsync(ct)??throw new Exception("Unexpected child exit");
    log.Add(value);
    return value;
}
async Task<Process> Start()
{
    File.WriteAllBytes(config,JsonSerializer.SerializeToUtf8Bytes(new {
        Name="Loopback RP",InviteFile="invite.private",Port=ep.Port,Limit=2,Spawn=new Pose(10,12,3,0)
    }));
    var child=Spawn(serverExe,config);
    var parts=(await Line(child)).Split(' ');
    Check(parts is ["READY",_,"127.0.0.1","local"],"standalone server on loopback");
    ep=new("127.0.0.1",int.Parse(parts[1]));
    Console.WriteLine($"Server PID {child.Id} port {ep.Port}");
    return child;
}
async Task Stop(Process child)
{
    await child.StandardInput.WriteLineAsync("stop");
    await child.WaitForExitAsync(ct);
    log.Add(await child.StandardOutput.ReadToEndAsync(ct));
    Check(child.ExitCode==0,"controlled server shutdown");
}
async Task<Packet> Next(RpClient client,string op)
{
    while(true){
        var p=await client.Events.ReadAsync(ct);
        if(p.Op==op)return p;
        if(p.Op=="error")throw new Exception("Unexpected error "+p.Text);
    }
}
async Task Refused(Identity identity,string name,string pass,string code)
{
    try {await using var unexpected=await RpClient.Connect(ep,identity,name,pass,ct);}
    catch(Rejected e){Check(e.Code==code,"rejected "+code);return;}
    throw new Exception("Unexpected acceptance "+code);
}
async Task Raw(Func<Stream,Task> write,string code)
{
    using var tcp=new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback,ep.Port,ct);
    using var io=tcp.GetStream();
    await write(io);
    var error=await Wire.Read(io,ct);
    Check(error.Op=="error" && error.Text==code,"frame "+code);
}
async Task Pair(RpClient a,RpClient b)
{
    using var pa=new EngineLink();
    using var pb=new EngineLink();
    using var quitA=CancellationTokenSource.CreateLinkedTokenSource(ct);
    using var quitB=CancellationTokenSource.CreateLinkedTokenSource(ct);
    var sa=Spawn(simExe,pipe:pa.Name);
    var sb=Spawn(simExe,pipe:pb.Name);
    Console.WriteLine($"Simulated worlds PID {sa.Id}, {sb.Id}");
    var taskA=pa.Run(a,sa.Id,quitA.Token);
    var taskB=pb.Run(b,sb.Id,quitB.Token);
    async Task Expect(Process child,string text)
    {
        var line=Line(child);
        var first=await Task.WhenAny(line,taskA,taskB);
        if(first!=line)await first;
        Check(await line==text,"bridge "+text);
    }
    await Expect(sa,"begin 1");await Expect(sb,"begin 2");
    await Expect(sa,"spawn 2");await Expect(sb,"spawn 1");
    await Expect(sa,"interpolated 2");await Expect(sb,"interpolated 1");
    var left=await Next(a,"state");var right=await Next(b,"state");
    Check(left.Id==2 && left.At!.X<10 && right.Id==1 && right.At!.X>10 && right.At.Seated,"bidirectional serialized movement and seat");
    async Task CloseSim(CancellationTokenSource quit,Task task,EngineLink pipe,Process sim)
    {
        quit.Cancel();
        try {await task;}catch(OperationCanceledException){}
        pipe.Dispose();
        await sim.WaitForExitAsync(ct);
        Check(sim.ExitCode==0,"simulator stopped");
    }
    await CloseSim(quitB,taskB,pb,sb);
    Check(await Line(sb)=="remove 1" && await Line(sb)=="end","replicas cleared at shutdown");
    Check((await Next(a,"left")).Id==2 && await Line(sa)=="remove 2","despawn on peer disconnect");
    await CloseSim(quitA,taskA,pa,sa);
    Check(await Line(sa)=="end","world end");
}

try {
    var server=await Start();
    var (info,ms)=await RpClient.Query(new("localhost",ep.Port),ct);
    Check(info is {Name:"Loopback RP",Count:0,Limit:2},"status "+ms+" ms");
    await Raw(io=>Wire.Send(io,new("status",V:9),ct),"version");
    await Raw(io=>io.WriteAsync(new byte[]{0,0,16,1},ct).AsTask(),"size");
    await Raw(io=>io.WriteAsync(new byte[]{0,0,0,2,91,93},ct).AsTask(),"version");
    await Raw(io=>io.WriteAsync(new byte[]{0,0,0,2,123,123},ct).AsTask(),"invalid");
    await Raw(async io=>{
        await Wire.Send(io,new("hello"),ct);
        await Wire.Read(io,ct);
        await Wire.Send(io,ada.Join("old nonce","Ada",invite),ct);
    },"proof");
    await Refused(ada,"Ada","wrong","invite");
    await Refused(ada,"!","bad","label");
    using(var cancelled=new CancellationTokenSource()){
        cancelled.Cancel();
        try {await RpClient.Query(ep,cancelled.Token);throw new Exception("cancel failed");}
        catch(OperationCanceledException){Check(true,"cancel query");}
    }
    var a=await RpClient.Connect(ep,ada,"Ada",invite,ct);
    Check(a.Self is {Id:1,Role:"resident"},"assigned ID and role");
    await Refused(ben,"ada",invite,"name");
    await Refused(ada,"Ada",invite,"active");
    var b=await RpClient.Connect(ep,ben,"Ben",invite,ct);
    Check((await Next(a,"player")).Who?.Id==2 && (await Next(b,"player")).Who?.Id==1,"mutual roster");
    await Refused(guest,"Guest",invite,"full");
    Check((await RpClient.Query(ep,ct)).Info.Count==2,"full status");
    await a.Send(new("chat",Text:"hello Ben"));
    Check((await Next(b,"chat")) is {Id:1,Text:"hello Ben"},"chat A to B");
    await b.Send(new("chat",Text:"hello Ada"));
    await Next(a,"chat");
    Check((await Next(a,"chat")) is {Id:2,Text:"hello Ada"},"chat B to A");
    await server.StandardInput.WriteLineAsync("role 1 moderator");
    Check((await Next(a,"player")).Who?.Role=="moderator","local admin grant");
    await a.Send(new("announce",Text:"Welcome"));
    Check((await Next(b,"announce")).Id==1,"role permission");
    await Pair(a,b);
    await using(var watching=await RpClient.Connect(ep,ben,"Ben",invite,ct)){
        await Stop(server);
        await foreach(var _ in watching.Events.ReadAllAsync(ct)){}
        Check(true,"disconnect visible on host shutdown");
    }
    server=await Start();
    using var restored=Identity.Load(Path.Combine(folder,"identity.private"));
    await using(var again=await RpClient.Connect(ep,restored,"Ada",invite,ct)){
        Check(again.Self is {Id:1,Role:"moderator"},"reconnect and persistent role after process restart");
        await Refused(guest,"Ada",invite,"name");
        async Task Bad(Packet command,string expected)
        {
            await using var bad=await RpClient.Connect(ep,ben,"Ben",invite,ct);
            await bad.Send(command);
            Check((await Next(bad,"error")).Text==expected,"server rejects "+expected);
        }
        await Bad(new("announce",Text:"fake"),"denied");
        await Bad(new("state",Id:1,Seq:1,At:new(10,12,3,0)),"identity");
        await Bad(new("state",Seq:1,At:new(3000,0,0,0)),"state");
        await Bad(new("chat",Text:"\n"),"invalid");
        await using var spam=await RpClient.Connect(ep,ben,"Ben",invite,ct);
        for(int i=0;i<5;i++)await spam.Send(new("chat",Text:"spam"));
        Check((await Next(spam,"error")).Text=="rate","chat limit");
    }
    await Stop(server);
    Check(log.All(s=>!s.Contains(invite) && !s.Contains(ada.Key)),"no invitation or key in process logs");
    try {new Endpoint("example.invalid",1234).Validate();throw new Exception("plaintext");}
    catch(Rejected e){Check(e.Code=="tls","remote plaintext rejected without DNS");}
    using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256);
    using var ephemeral=request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1),DateTimeOffset.Now.AddHours(1));
    var certificatePath=Path.Combine(folder,"loopback.pem");
    var keyPath=Path.Combine(folder,"loopback.key");
    File.WriteAllText(certificatePath,ephemeral.ExportCertificatePem());
    File.WriteAllText(keyPath,key.ExportPkcs8PrivateKeyPem());
    using var cert=RpHost.LoadCertificate(certificatePath,keyPath);
    await using(var tls=new RpHost(new("TLS Test",0,2,Path.Combine(folder,"tls"),invite,Certificate:cert),Console.WriteLine)){
        using var socket=new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback,tls.Port,ct);
        using var ssl=new System.Net.Security.SslStream(socket.GetStream(),false,
            (_,remote,_,_)=>remote!=null && remote.GetRawCertData().SequenceEqual(cert.RawData));
        await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions{TargetHost="localhost"},ct);
        await Wire.Send(ssl,new("status"),ct);
        Check(ssl.IsEncrypted && (await Wire.Read(ssl,ct)).Name=="TLS Test","TLS with test-only pinned loopback certificate");
        try {await RpClient.Query(new("127.0.0.1",tls.Port,true),ct);throw new Exception("untrusted TLS");}
        catch(AuthenticationException){Check(true,"untrusted TLS certificate refused on loopback");}
    }
    server=await Start();
    var peers=new List<Process>();
    foreach(string name in new[]{"Ada","Ben"}){
        var child=Spawn(Path.Combine(AppContext.BaseDirectory,"U6.Tests.exe"),"--peer");
        await child.StandardInput.WriteLineAsync(ep.Port.ToString());
        await child.StandardInput.WriteLineAsync(name);
        await child.StandardInput.WriteLineAsync(invite);
        await child.StandardInput.WriteLineAsync(name=="Ada"?Path.Combine(folder,"identity.private"):Path.Combine(folder,"ben.private"));
        peers.Add(child);
    }
    foreach(var peer in peers)Check(await Line(peer)=="received","independent TCP client PID "+peer.Id);
    foreach(var peer in peers){
        await peer.StandardInput.WriteLineAsync("stop");
        await peer.WaitForExitAsync(ct);
        Check(peer.ExitCode==0,"peer stopped");
    }
    await Stop(server);
    Check(children.All(c=>c.HasExited),"all child processes exited");
} finally {
    foreach(var child in children){
        if(!child.HasExited){child.Kill();await child.WaitForExitAsync();}
        child.Dispose();
    }
}
