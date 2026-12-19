#if DEBUG
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Coast;

internal static class CheckLauncherMirrors
{
    sealed class Replies(Func<Uri,HttpResponseMessage> respond):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel) {
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    static void Expect(bool value,string label) {
        if(!value)throw new InvalidOperationException(label);
    }

    static HttpResponseMessage Ok(byte[] data)=>new(HttpStatusCode.OK){Content=new ByteArrayContent(data)};
    static HttpResponseMessage Redirect(string target)=>new(HttpStatusCode.Found){Headers={Location=new Uri(target)}};

    internal static async Task<int> Run(string signed,string output) {
        if(Directory.Exists(output))throw new IOException("Use a new fixture folder.");
        Directory.CreateDirectory(output);
        var bytes=File.ReadAllBytes(Path.Combine(signed,Edition.Manifest));
        var release=LauncherRelease.Read(bytes);
        var number=new Version(release.Version);
        string name=$"{Edition.LauncherPrefix}{number}.exe";
        byte[] binary=File.ReadAllBytes(Path.Combine(signed,name));
        var old=new Version(0,0,1);
        var a=new LauncherFeed.Offer(release,bytes,null,null);
        var b=a with{Release=release with{Version="0.0.2"}};
        Expect(LauncherFeed.SelectNewest([b,a],old).Single()==a,"numeric version selection");
        Expect(LauncherFeed.SelectNewest([a,b],number).Length==0,"no downgrade");
        try{
            LauncherFeed.SelectNewest([a,a with{Release=release with{Sha256=new string('0',64)}}],old);
            throw new InvalidOperationException("Accepted conflicting releases");
        }catch(InvalidDataException){}

        foreach(string mode in new[]{"normal","missing","current","partial","offline","both-offline","no-assets","redirect",
            "unsafe","corrupt","bad-both","unsigned","bad-manifest","bad-tag","oversized","local","custom","cancel"}){
            int downloads=0,probes=0;
            string root=Path.Combine(output,mode);
            using var cancel=new CancellationTokenSource();
            using var client=new HttpClient(new Replies(url=>{
                bool github=url.Host.EndsWith("github.com",StringComparison.Ordinal);
                if(url==LauncherFeed.GitHub.Index || url==LauncherFeed.GtaHub.Index){
                    Interlocked.Increment(ref probes);
                    if(mode=="both-offline" || (mode=="offline" && github))throw new HttpRequestException();
                    if(mode=="missing" && github)return new(HttpStatusCode.NotFound);
                    if(mode=="no-assets")return Ok("[]"u8.ToArray());
                    object Row(string v,bool draft=false,bool pre=false,bool partial=false)=>new{
                        tag_name="launcher-v"+v,draft,prerelease=pre,
                        assets=new[]{new{name=Edition.Manifest},new{name=partial?"Other.zip":$"{Edition.LauncherPrefix}{v}.exe"}}};
                    return Ok(JsonSerializer.SerializeToUtf8Bytes(new[]{
                        Row("99.0.1",true),Row("99.0.2",false,true),Row("99.0.3",partial:true),
                        Row(mode=="bad-tag"?"98.2.1":release.Version,partial:mode=="partial"),Row("0.0.1")}));
                }
                if(url.AbsolutePath.EndsWith("/"+Edition.Manifest,StringComparison.Ordinal)){
                    if(mode=="oversized")return Ok(new byte[16385]);
                    if(mode=="unsigned" || mode=="bad-manifest" && github)
                        return Ok(JsonSerializer.SerializeToUtf8Bytes(release with{Sha256=new string('B',64)}));
                    return Ok(bytes);
                }
                if(url.Host=="release-assets.githubusercontent.com")return Ok(binary);
                Expect(url.AbsolutePath.EndsWith("/"+name,StringComparison.Ordinal),"unexpected request");
                downloads++;
                if(mode=="unsafe")return Redirect("https://example.org/payload");
                if(mode=="redirect" && github)return Redirect("https://release-assets.githubusercontent.com/blob?download=1");
                if(mode=="cancel")cancel.Cancel();
                if(mode=="bad-both" || mode=="corrupt" && github)return Ok([1,2,3]);
                return Ok(binary);
            }));
            var feed=new LauncherFeed(root,client);
            if(mode is "local" or "custom"){
                Directory.CreateDirectory(feed.Folder);
                if(mode=="local"){
                    File.WriteAllBytes(Path.Combine(feed.Folder,Edition.Manifest),bytes);
                    File.WriteAllBytes(Path.Combine(feed.Folder,name),binary);
                }else File.WriteAllText(Path.Combine(feed.Folder,"source.txt"),"https://custom.example.org/updates/");
            }
            bool empty=mode is "partial" or "current" or "no-assets";
            try{
                var installed=mode=="current"?number:old;
                var offers=await feed.Discover(installed,cancel.Token);
                Expect(downloads==0 && !Directory.Exists(feed.Stage),mode+" discovery has no payload or staging");
                var result=offers.Length==0?null:await feed.StageUpdate(offers,installed,cancel.Token);
                Expect(mode is not ("both-offline" or "unsafe" or "bad-both" or "unsigned" or "bad-tag" or "oversized" or "cancel"),mode);
                if(empty)Expect(result==null && downloads==0,mode);
                else{
                    Expect(result==release && File.ReadAllBytes(feed.Manifest).SequenceEqual(bytes),mode);
                    release.Validate(feed.Pending);
                    if(mode=="normal" && number>LauncherRelease.Installed){
                        string exe=Path.Combine(root,"Ultimate6.exe"),build=Path.Combine(root,"BUILD.txt");
                        File.WriteAllText(exe,"previous launcher fixture");
                        var before=LauncherRelease.Hash(exe);
                        string original=$"Ultimate 6 | 1.0.1 (Launcher {LauncherRelease.Installed.ToString(3)})\r\n"+
                            $"Launcher    Ultimate6.exe\r\nSHA-256     {before}\r\nEngine    unchanged\r\n";
                        File.WriteAllText(build,original);
                        try{
                            LauncherInstall.Swap(root,_=>throw new IOException("validation failed"));
                            throw new InvalidOperationException("Failed validation ignored");
                        }catch(IOException ex) when(ex.Message=="validation failed"){}
                        Expect(File.ReadAllText(build)==original && LauncherRelease.Hash(exe)==before,"rollback");
                        File.WriteAllBytes(feed.Pending,binary);
                        LauncherInstall.Swap(root,release.Validate);
                        var updated=File.ReadAllText(build);
                        Expect(updated.Contains("Launcher "+release.Version+")") &&
                            updated.Contains(release.Sha256.ToLowerInvariant()) && updated.EndsWith("Engine    unchanged\r\n") &&
                            LauncherRelease.Hash(Path.Combine(feed.Stage,"previous.bin"))==before,"verified replacement");
                        File.AppendAllText(Path.Combine(output,"passed.txt"),"rollback\nswap\n");
                    }
                    Expect(downloads==(mode=="corrupt"?2:mode=="local"?0:1),mode);
                }
            }catch(InvalidDataException) when(mode is "unsafe" or "bad-both" or "unsigned" or "bad-tag" or "oversized"){}
            catch(HttpRequestException) when(mode=="both-offline"){}
            catch(OperationCanceledException) when(mode=="cancel"){}
#if OFFLINE
            Expect(probes==(mode=="local"?0:2),mode+" probes");
#else
            Expect(probes==(mode is "custom" or "local"?0:2),mode+" probes");
#endif
            if(empty || mode is "both-offline" or "unsafe" or "bad-both" or "unsigned" or "bad-tag" or "oversized" or "cancel")
                Expect(!Directory.Exists(feed.Stage) || !Directory.EnumerateFiles(feed.Stage).Any(),mode+" temporary files");
            File.AppendAllText(Path.Combine(output,"passed.txt"),mode+Environment.NewLine);
        }
        return 0;
    }
}
#endif
