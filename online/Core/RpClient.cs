using System.Diagnostics;
using System.Threading.Channels;

namespace U6.Online;

public sealed class RpClient : IAsyncDisposable
{
    readonly Stream stream;
    internal readonly Dictionary<int,Pose> Remotes=[];
    internal int Attached;
    internal CancellationToken Disconnected=>stop.Token;
    int disposed;
    readonly CancellationTokenSource stop=new();
    readonly SemaphoreSlim sending=new(1,1);
    readonly Channel<Packet> inbox=Channel.CreateBounded<Packet>(256);
    readonly Task pump,heartbeat;
    public Packet Welcome {get;}
    public Player Self=>Welcome.Who!;
    public ChannelReader<Packet> Events=>inbox.Reader;

    RpClient(Stream io,Packet welcome)
    {
        stream=io;Welcome=welcome;
        pump=Receive();
        heartbeat=Heartbeat();
    }

    static async Task<Packet> Expect(Stream io,string op,CancellationToken ct)
    {
        var p=await Wire.Read(io,ct);
        if(p.Op=="error")throw new Rejected(p.Text??"server");
        if(p.Op!=op)throw new Rejected("invalid");
        return p;
    }

    public static async Task<(Packet Info,long Milliseconds)> Query(Endpoint endpoint,CancellationToken cancel)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var elapsed=Stopwatch.StartNew();
        await using var io=await endpoint.Open(limit.Token);
        await Wire.Send(io,new("status"),limit.Token);
        var p=await Expect(io,"status",limit.Token);
        if(!Wire.Label(p.Name) || p.Limit is <1 or >32 || p.Count<0 || p.Count>p.Limit)throw new Rejected("invalid");
        return (p,elapsed.ElapsedMilliseconds);
    }

    public static async Task<RpClient> Connect(Endpoint endpoint,Identity identity,string name,string invitation,CancellationToken cancel)
    {
        if(!Wire.Label(name))throw new Rejected("label");
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(9));
        var ct=limit.Token;
        var io=await endpoint.Open(ct);
        try {
            await Wire.Send(io,new("hello"),ct);
            var challenge=await Expect(io,"challenge",ct);
            if(challenge.Text is not {Length:64} nonce || !nonce.All(Uri.IsHexDigit))throw new Rejected("invalid");
            await Wire.Send(io,identity.Join(nonce,name,invitation),ct);
            var welcome=await Expect(io,"welcome",ct);
            if(welcome.Who is not {Id:>0,At:not null} me || me.Name!=name || !me.At.Valid() ||
                !Wire.Label(welcome.Name) || welcome.Limit is <1 or >32)throw new Rejected("invalid");
            return new(io,welcome);
        } catch {await io.DisposeAsync();throw;}
    }

    public async Task Send(Packet packet)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        await sending.WaitAsync(limit.Token).ConfigureAwait(false);
        try {await Wire.Send(stream,packet,limit.Token).ConfigureAwait(false);}
        catch {stop.Cancel();throw;}
        finally {sending.Release();}
    }

    async Task Heartbeat()
    {
        try {
            while(!stop.IsCancellationRequested){
                await Task.Delay(TimeSpan.FromSeconds(8),stop.Token).ConfigureAwait(false);
                await Send(new("ping")).ConfigureAwait(false);
            }
        } catch(Exception){stop.Cancel();}
    }

    void Track(int id,Pose? at)
    {
        if(id<=0 || id==Self.Id || at==null || !at.Valid() || Remotes.Count>=31 && !Remotes.ContainsKey(id))
            throw new Rejected("state");
        Remotes[id]=at;
    }

    async Task Receive()
    {
        try {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            while(!stop.IsCancellationRequested){
                deadline.CancelAfter(TimeSpan.FromSeconds(24));
                var p=await Wire.Read(stream,deadline.Token).ConfigureAwait(false);
                if(p.Op=="pong")continue;
                lock(Remotes){
                    if(p.Op=="left")Remotes.Remove(p.Id);
                    if(p.Op=="player" && p.Who is {} who){
                        Remotes.Remove(who.Id);
                        if(who.InWorld)Track(who.Id,who.At);
                    }
                    if(p.Op=="state")Track(p.Id,p.At);
                }
                if(!inbox.Writer.TryWrite(p))throw new Rejected("rate");
                if(p.Op=="error")break;
            }
        } catch(Exception e) when(e is IOException or OperationCanceledException or ObjectDisposedException){}
        finally {stop.Cancel();inbox.Writer.TryComplete();}
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        if(!stop.IsCancellationRequested){
            try {await Send(new("leave")).ConfigureAwait(false);} catch(Exception){}
        }
        stop.Cancel();
        await stream.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(pump,heartbeat).ConfigureAwait(false);
        stop.Dispose();
    }
}
