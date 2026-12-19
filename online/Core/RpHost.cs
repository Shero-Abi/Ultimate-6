using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace U6.Online;

public sealed record HostOptions(string Name,int Port,int Limit,string Folder,string Invite,
    IPAddress? Bind=null,X509Certificate2? Certificate=null,Pose? Spawn=null);

public sealed class RpHost : IAsyncDisposable
{
    sealed record Account(int Id,string Name,string Role);
    sealed class Peer(CancellationTokenSource stop)
    {
        public readonly Channel<Packet> Queue=Channel.CreateBounded<Packet>(128);
        public Player? Player;
        public long LastSeq;
        public long LastMove=Stopwatch.GetTimestamp();
        public void Send(Packet p) { if(!Queue.Writer.TryWrite(p))stop.Cancel(); }
    }

    readonly object gate=new();
    readonly Dictionary<int,Peer> players=[];
    readonly Dictionary<string,Account> accounts;
    readonly CancellationTokenSource stop=new();
    readonly HashSet<Task> sessions=[];
    readonly HostOptions options;
    readonly TcpListener listener;
    readonly FileStream lease;
    readonly Action<string> log;
    readonly Task accepting;
    string Database=>Path.Combine(options.Folder,"accounts.json");
    public int Port {get;}
    public int Count {get{lock(gate)return players.Count;}}
    public Task Completion=>accepting;

    // Windows Schannel cannot use an ephemeral PEM key. Import without PersistKeySet
    // and dispose with the host. This never adds a certificate to a trust store.
    public static X509Certificate2 LoadCertificate(string certificate,string privateKey)
    {
        using var pem=X509Certificate2.CreateFromPemFile(certificate,privateKey);
        var bytes=pem.Export(X509ContentType.Pkcs12);
        try {return X509CertificateLoader.LoadPkcs12(bytes,null);}
        finally {CryptographicOperations.ZeroMemory(bytes);}
    }

    public RpHost(HostOptions settings,Action<string> record)
    {
        options=settings;
        log=record;
        var bind=settings.Bind??IPAddress.Loopback;
        if(!Wire.Label(settings.Name) || settings.Port is <0 or >65535 || settings.Limit is <1 or >32 ||
            string.IsNullOrWhiteSpace(settings.Invite) || settings.Invite.Length is <12 or >128 || settings.Invite.Any(char.IsControl) ||
            settings.Spawn?.Valid()==false)throw new Rejected("config");
        if(!IPAddress.IsLoopback(bind) && settings.Certificate?.HasPrivateKey!=true)throw new Rejected("tls");
        Directory.CreateDirectory(options.Folder);
        lease=File.Open(Path.Combine(options.Folder,"host.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        listener=new(bind,settings.Port);
        try {
            accounts=File.Exists(Database)?JsonSerializer.Deserialize<Dictionary<string,Account>>(File.ReadAllBytes(Database),Wire.Json)
                ??throw new Rejected("database"):[];
            if(accounts.Values.Any(a=>a.Id<=0 || !Wire.Label(a.Name) || a.Role is not ("resident" or "moderator")) ||
                accounts.Values.Select(a=>a.Id).Distinct().Count()!=accounts.Count ||
                accounts.Values.Select(a=>a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=accounts.Count)
                throw new Rejected("database");
            listener.Start(32);
            Port=((IPEndPoint)listener.LocalEndpoint).Port;
            accepting=Accept(stop.Token);
        } catch { listener.Stop();lease.Dispose();throw; }
    }

    async Task Accept(CancellationToken ct)
    {
        try {
            while(!ct.IsCancellationRequested){
                var tcp=await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                sessions.RemoveWhere(t=>t.IsCompleted);
                if(sessions.Count>=options.Limit+12){tcp.Dispose();continue;}
                sessions.Add(Task.Run(()=>Session(tcp,ct)));
            }
        } catch(Exception e) when(ct.IsCancellationRequested && e is SocketException or OperationCanceledException or ObjectDisposedException){}
        catch(Exception e){log("listener "+e.GetType().Name);stop.Cancel();}
        finally {listener.Stop();await Task.WhenAll(sessions);}
    }

    async Task Session(TcpClient tcp,CancellationToken shutdown)
    {
        using var link=CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        using var connection=tcp;
        var peer=new Peer(link);
        var ct=link.Token;
        Task writer=Task.CompletedTask;
        Stream? io=null;
        try {
            tcp.NoDelay=true;
            io=tcp.GetStream();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            if(options.Certificate!=null){
                var tls=new SslStream(io);
                io=tls;
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=options.Certificate},timeout.Token);
            }
            writer=Drain(peer,io,link);
            var first=await Wire.Read(io,timeout.Token);
            if(first.Op=="status"){
                peer.Send(new("status",Name:options.Name,Count:Count,Limit:options.Limit));return;
            }
            if(first.Op!="hello")throw new Rejected("invalid");
            string nonce=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            peer.Send(new("challenge",Text:nonce));
            var join=await Wire.Read(io,timeout.Token);
            if(join.Op!="join" || !Wire.Label(join.Name) || join.Invite is not {Length:<=128})throw new Rejected("invalid");
            if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(join.Invite)),
                SHA256.HashData(Encoding.UTF8.GetBytes(options.Invite))))throw new Rejected("invite");
            if(!Identity.Verify(join,nonce))throw new Rejected("proof");
            Join(peer,join);
            var window=Stopwatch.StartNew();
            int messages=0,chats=0;
            while(!ct.IsCancellationRequested){
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var p=await Wire.Read(io,timeout.Token);
                if(window.ElapsedMilliseconds>=1000){window.Restart();messages=chats=0;}
                if(++messages>30 || p.Op=="chat" && ++chats>4)throw new Rejected("rate");
                if(p.Op=="leave")break;
                lock(gate) Handle(peer,p);
            }
        } catch(Rejected e){peer.Send(new("error",Text:e.Code));}
        catch(System.Security.Authentication.AuthenticationException e){
            log($"TLS failure {e.InnerException?.HResult:X8}");
        }
        catch(Exception e) when(e is IOException or OperationCanceledException or SocketException){}
        catch(Exception e){log("session "+e.GetType().Name);peer.Send(new("error",Text:"server"));}
        finally {
            lock(gate) {
                if(peer.Player is {} old && players.Remove(old.Id)){
                    Broadcast(new("left",Id:old.Id));log($"left #{old.Id}");
                }
            }
            peer.Queue.Writer.TryComplete();
            link.CancelAfter(TimeSpan.FromSeconds(2));
            await writer;
            if(io!=null)await io.DisposeAsync();
        }
    }

    static async Task Drain(Peer peer,Stream io,CancellationTokenSource link)
    {
        try {
            await foreach(var p in peer.Queue.Reader.ReadAllAsync(link.Token)){
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(link.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                await Wire.Send(io,p,timeout.Token);
            }
        } catch(Exception){link.Cancel();}
    }

    void Store(string key,Account value)
    {
        var next=new Dictionary<string,Account>(accounts){[key]=value};
        File.WriteAllBytes(Database+".new",JsonSerializer.SerializeToUtf8Bytes(next,Wire.Json));
        File.Move(Database+".new",Database,true);
        accounts[key]=value;
    }

    // Only the local process owner has this API. No network packet can assign roles.
    public void SetRole(int id,string role)
    {
        lock(gate){
            var pair=accounts.SingleOrDefault(a=>a.Value.Id==id);
            if(pair.Key==null || role is not ("resident" or "moderator"))throw new Rejected("role");
            Store(pair.Key,pair.Value with{Role=role});
            if(players.TryGetValue(id,out var peer)){
                peer.Player=peer.Player! with{Role=role};
                Broadcast(new("player",Who:peer.Player));
            }
            log($"role #{id} {role}");
        }
    }

    void Join(Peer peer,Packet p)
    {
        lock(gate){
            accounts.TryGetValue(p.Key!,out var account);
            if(account!=null && players.ContainsKey(account.Id))throw new Rejected("active");
            if(account!=null && account.Name!=p.Name || accounts.Values.Any(a=>a.Id!=account?.Id &&
                a.Name.Equals(p.Name,StringComparison.OrdinalIgnoreCase)))throw new Rejected("name");
            if(players.Count>=options.Limit)throw new Rejected("full");
            if(account==null){
                if(accounts.Count>=10000)throw new Rejected("capacity");
                account=new(checked(accounts.Values.Select(a=>a.Id).DefaultIfEmpty().Max()+1),p.Name!,"resident");
                Store(p.Key!,account);
            }
            var spawn=options.Spawn??new Pose(0,0,0,0);
            var player=new Player(account.Id,account.Name,account.Role,spawn);
            peer.Player=player;
            peer.Send(new("welcome",Who:player,Name:options.Name,Count:players.Count+1,Limit:options.Limit));
            foreach(var other in players.Values)peer.Send(new("player",Who:other.Player));
            Broadcast(new("player",Who:player));
            players.Add(account.Id,peer);
            log($"joined #{account.Id} {account.Name}");
        }
    }

    void Broadcast(Packet p,int skip=0)
    {
        foreach(var (id,remote) in players)if(id!=skip)remote.Send(p);
    }

    void Handle(Peer peer,Packet p)
    {
        var me=peer.Player!;
        if(p.Who!=null || p.Id!=0)throw new Rejected("identity");
        switch(p.Op){
            case "ping": peer.Send(new("pong"));break;
            case "announce" when me.Role!="moderator": throw new Rejected("denied");
            case "announce" or "chat":
                if(!Wire.Chat(p.Text))throw new Rejected("invalid");
                Broadcast(new(p.Op,Name:me.Name,Id:me.Id,Text:p.Text));break;
            case "state":
                double dt=Stopwatch.GetElapsedTime(peer.LastMove).TotalSeconds;
                if(p.At==null || !p.At.Valid() || p.Seq<=peer.LastSeq || me.At.Distance(p.At)>2+100*Math.Min(dt,1))
                    throw new Rejected("state");
                peer.LastMove=Stopwatch.GetTimestamp();
                peer.LastSeq=p.Seq;
                peer.Player=me with{At=p.At,InWorld=true};
                Broadcast(new("state",Id:me.Id,At:p.At,Seq:p.Seq),me.Id);break;
            default: throw new Rejected("invalid");
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try {await accepting.ConfigureAwait(false);}
        finally {lease.Dispose();stop.Dispose();}
    }
}
