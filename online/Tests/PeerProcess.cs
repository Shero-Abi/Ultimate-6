using U6.Online;

internal static class PeerProcess
{
    internal static async Task Run()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct=deadline.Token;
        int port=int.Parse(Console.ReadLine()!);
        string name=Console.ReadLine()!,invite=Console.ReadLine()!;
        using var identity=Identity.Load(Console.ReadLine()!);
        await using var client=await RpClient.Connect(new("127.0.0.1",port),identity,name,invite,ct);
        var other=(await client.Events.ReadAsync(ct)).Who??throw new InvalidDataException();
        if(other.Id==client.Self.Id)throw new InvalidDataException();
        await client.Send(new("chat",Text:"Hello "+other.Name));
        await client.Send(new("state",Seq:1,At:client.Self.At with{Z=4}));
        bool chat=false,state=false;
        while(!chat || !state){
            var p=await client.Events.ReadAsync(ct);
            if(p.Id!=other.Id)continue;
            chat|=p.Op=="chat" && p.Text=="Hello "+name;
            state|=p.Op=="state" && p.At?.Z==4;
        }
        Console.WriteLine("received");
        if(Console.ReadLine()!="stop")throw new InvalidDataException();
    }
}
