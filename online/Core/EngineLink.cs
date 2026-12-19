using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace U6.Online;

// One launcher-owned child, one authenticated session. No network credentials cross this boundary.
public sealed class EngineLink : IDisposable
{
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint id);
    public string Name {get;}="u6-rp-"+Guid.NewGuid().ToString("N");
    readonly NamedPipeServerStream pipe;

    public EngineLink()
    {
        pipe=new(Name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly|PipeOptions.FirstPipeInstance);
    }

    static void Write(BinaryWriter output,Pose p)
    {
        output.Write(p.X);output.Write(p.Y);output.Write(p.Z);output.Write(p.Yaw);output.Write(p.Seated);
    }

    public async Task Run(RpClient client,int childPid,CancellationToken cancel)
    {
        if(Interlocked.Exchange(ref client.Attached,1)!=0)throw new Rejected("active");
        try {await Exchange(client,childPid,cancel).ConfigureAwait(false);}
        finally {
            pipe.Dispose();
            // The session owns this bridge. Disconnect on IPC loss to remove stale replicas.
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    async Task Exchange(RpClient client,int childPid,CancellationToken cancel)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel,client.Disconnected);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var ct=limit.Token;
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        if(!OperatingSystem.IsWindows() || !GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint pid) || pid!=childPid)
            throw new Rejected("process");
        byte[] response=new byte[17];
        await pipe.ReadExactlyAsync(response.AsMemory(0,4),ct).ConfigureAwait(false);
        if(!response.AsSpan(0,4).SequenceEqual("U6B1"u8))throw new Rejected("version");
        using var buffer=new MemoryStream(1024);
        using var output=new BinaryWriter(buffer);
        output.Write(client.Self.Id);
        Write(output,client.Self.At);
        await pipe.WriteAsync(buffer.GetBuffer().AsMemory(0,(int)buffer.Position),ct).ConfigureAwait(false);
        long seq=0;
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while(await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)){
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            buffer.Position=0;
            lock(client.Remotes){
                output.Write(client.Remotes.Count);
                foreach(var (id,pose) in client.Remotes){
                    output.Write(id);Write(output,pose);
                }
            }
            await pipe.WriteAsync(buffer.GetBuffer().AsMemory(0,(int)buffer.Position),ct).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(response,ct).ConfigureAwait(false);
            var poseNow=new Pose(BitConverter.ToSingle(response),BitConverter.ToSingle(response,4),
                BitConverter.ToSingle(response,8),BitConverter.ToSingle(response,12),response[16]!=0);
            if(!poseNow.Valid() || response[16]>1)throw new Rejected("state");
            await client.Send(new("state",Seq:++seq,At:poseNow)).ConfigureAwait(false);
        }
    }
    public void Dispose()=>pipe.Dispose();
}
