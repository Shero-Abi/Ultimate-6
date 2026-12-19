#if DEBUG
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Coast;
internal static class CheckEngineSetup
{
    sealed class Handler(string folder,EngineUpdate info):HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel){
            var url=request.RequestUri!;
            if(url.Host.Contains("github.com"))throw new HttpRequestException();
            var name=url.Segments.Last();
            if(name=="releases"){
                var files=Enumerable.Range(1,info.Parts).Select(info.Part).Append("engine.json").Select(n=>new{name=n});
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
                    Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new[]{
                        new{draft=false,prerelease=false,tag_name="launcher-v1.8.14",assets=files}}))});
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
                Content=new StreamContent(File.OpenRead(Path.Combine(folder,name)))});
        }
    }
    internal static async Task<int> Run(string folder,string root,bool live){
        var info=EngineUpdate.Read(File.ReadAllBytes(Path.Combine(folder,"engine.json")));
        try{
            EngineUpdate.Read(JsonSerializer.SerializeToUtf8Bytes(info with{Parts=7}));
            throw new Exception("Invalid signature accepted");
        }catch(InvalidDataException){}
        using var http=new HttpClient(new Handler(folder,info));
        var feed=new LauncherFeed(root,live?null:http);
        var offers=await EngineUpdate.Find(feed,CancellationToken.None);
        if(offers.Length==0 || offers[0].Info!=info)throw new Exception("Discovery");
        await EngineUpdate.Fetch(feed,offers,Path.Combine(root,"engine"),s=>File.AppendAllText(
            Path.Combine(folder,"test.log"),s+Environment.NewLine),CancellationToken.None);
        string expected=info.Version switch {
            "1.0.1"=>"77C7E3DFF224B05B83C1D6F3F9EE8AB7722DDD1A108024E4F04DCB6552AA6692",
            "1.0.2"=>"A99E6E61DE8ECEF04B4458B4442ED383B7ACC826D020F7D4732558A2C3B1A403",
            "1.0.3"=>"10DF7F102ACD07642D7B35495449CC1654BD21138DCF31997E6F5A78028E743C",
            _=>throw new Exception("Missing fixture for engine "+info.Version)
        };
        if(LauncherRelease.Hash(Path.Combine(root,"engine","U6.sha256"))!=expected)throw new Exception("Manifest");
        File.AppendAllText(Path.Combine(folder,"test.log"),"PASS "+root+Environment.NewLine);
        return 0;
    }
}
#endif
