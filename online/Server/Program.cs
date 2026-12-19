using System.Net;
using System.Text.Json;
using U6.Online;

if(args is not [var file]){
    Console.Error.WriteLine("Usage: U6.Server <settings.local.json>");
    return 2;
}

try {
    var config=JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(file),new JsonSerializerOptions {
        UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties=false
    })??throw new Rejected("config");
    string Relative(string path)=>Path.GetFullPath(path,Path.GetDirectoryName(Path.GetFullPath(file))!);
    var root=Relative(config.Folder);
    if(!Path.GetFileName(root).Equals("u6-rp",StringComparison.OrdinalIgnoreCase))throw new Rejected("folder");
    using var cert=config.Certificate==null?null:RpHost.LoadCertificate(Relative(config.Certificate),
        Relative(config.PrivateKey??throw new Rejected("tls")));
    string invite=File.ReadAllText(Relative(config.InviteFile)).TrimEnd('\r','\n');
    using var quit=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;quit.Cancel();};
    await using var host=new RpHost(new(config.Name,config.Port,config.Limit,root,invite,
        IPAddress.Parse(config.Bind),cert,config.Spawn),Console.WriteLine);
    Console.WriteLine($"READY {host.Port} {config.Bind} {(cert==null?"local":"TLS")}");
    var cancelled=Task.Delay(Timeout.Infinite,quit.Token);
    while(true){
        var input=Task.Run(Console.ReadLine);
        if(await Task.WhenAny(input,cancelled,host.Completion)!=input)break;
        var line=await input;
        if(line is null or "stop")break;
        try {
            if(line.Split(' ',StringSplitOptions.RemoveEmptyEntries) is ["role",var id,var role] && int.TryParse(id,out int n))
                host.SetRole(n,role);
            else if(line=="status")Console.WriteLine($"players {host.Count}/{config.Limit}");
            else Console.WriteLine("status | role <id> resident|moderator | stop");
        } catch(Rejected){Console.WriteLine("Invalid role or player");}
    }
    return host.Completion.IsCompleted?1:0;
} catch(Exception e){
    Console.Error.WriteLine("Server stopped: "+(e is Rejected r?r.Code:e.GetType().Name));
    return 1;
}

sealed record Settings(string Name,string InviteFile,string Bind="127.0.0.1",int Port=27160,int Limit=12,
    string Folder="u6-rp",string? Certificate=null,string? PrivateKey=null,Pose? Spawn=null);
