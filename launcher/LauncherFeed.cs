using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Coast;

// The feed can only select a signed version of the single Windows launcher.
// It supplies neither a command nor an installation path.
internal sealed record LauncherRelease(string Version,string Sha256,string Signature)
{
    internal const string Publisher="RUNTMSAAAAADVX00ZkAiddmfBYLYNNFWLcpZRUw07Jy/y0mYVJtr9uGDtyQtinnVFnvtFuLs//ZJX2QhHBRV0snflfSk4QXH";
    internal const int Limit=96*1024*1024;
    internal static readonly Version Installed=typeof(Shell).Assembly.GetName().Version!;
    internal static string Display=>System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Shell).Assembly)?.InformationalVersion
        ??Installed.ToString(3);

    internal static LauncherRelease Read(byte[] data,string publicKey=Publisher) {
        var release=JsonSerializer.Deserialize<LauncherRelease>(data);
        if(release is null || !System.Version.TryParse(release.Version,out var version) ||
            version.Build<0 || version.Revision>=0 || version.ToString(3)!=release.Version ||
            release.Sha256?.Length!=64 || !release.Sha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrEmpty(release.Signature))throw new InvalidDataException();
        using var key=CngKey.Import(Convert.FromBase64String(publicKey),CngKeyBlobFormat.EccPublicBlob);
        using var verifier=new ECDsaCng(key);
        var message=Encoding.UTF8.GetBytes($"{Edition.Scope}\n{release.Version}\n{release.Sha256}");
        if(!verifier.VerifyData(message,Convert.FromBase64String(release.Signature),HashAlgorithmName.SHA256))
            throw new InvalidDataException();
        return release;
    }

    internal static string Hash(string file) {
        using var input=File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    internal void Validate(string path) {
        if(new FileInfo(path).Length is 0 or >Limit || Hash(path)!=Sha256)throw new InvalidDataException();
        var v=FileVersionInfo.GetVersionInfo(path);
        if(v.ProductName!=Edition.Product || $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}"!=Version)
            throw new InvalidDataException();
    }
}

internal sealed class LauncherFeed(string root,HttpClient? transport=null)
{
    static readonly HttpClient Web=new(new HttpClientHandler {UseCookies=false,AllowAutoRedirect=false});
    internal record Mirror(Uri Index,Uri Downloads);
    internal static readonly Mirror GitHub=new(
        new("https://api.github.com/repos/Shero-Abi/Ultimate-6/releases?per_page=50"),
        new("https://github.com/Shero-Abi/Ultimate-6/releases/download/"));
    internal static readonly Mirror GtaHub=new(
        new("https://git.gtahub.st/api/v1/repos/SheroAbi/Ultimate-6/releases?limit=50"),
        new("https://git.gtahub.st/SheroAbi/Ultimate-6/releases/download/"));
    internal record Offer(LauncherRelease Release,byte[] Bytes,Uri? Source,Mirror? Host)
    {
        internal Version Number=>new(Release.Version);
    }
    record Result(Offer? Update,Exception? Error);

    internal string Folder=>Path.Combine(root,"Updates");
    internal string Stage=>Path.Combine(root,".u6-update");
    internal string Pending=>Path.Combine(Stage,"pending.bin");
    internal string Manifest=>Path.Combine(Stage,Edition.Manifest);
    internal string Failure=>Path.Combine(Stage,"failed");
    string Override=>Path.Combine(Folder,"source.txt");
#if OFFLINE
    static bool HasOverride=>false;
#else
    bool HasOverride=>File.Exists(Override);
#endif
    internal bool Remote=>HasOverride || !File.Exists(Path.Combine(Folder,Edition.Manifest));

    internal static Uri BaseUri(string address) {
        if(!Uri.TryCreate(address.Trim().TrimEnd('/')+"/",UriKind.Absolute,out var uri) ||
           uri.Scheme!=Uri.UriSchemeHttps || uri.UserInfo!="" || uri.Fragment!="" || uri.Query!="")
            throw new InvalidDataException();
        return uri;
    }

    static bool Allowed(Uri next,Mirror? mirror) {
        if(next.Scheme!=Uri.UriSchemeHttps || next.UserInfo!="" || next.Fragment!="")return false;
        if(mirror==null)return true; // Explicit HTTPS override, still requires a publisher signature.
        if(!next.IsDefaultPort)return false;
        return mirror==GitHub
            ? next.IdnHost is "api.github.com" or "github.com" or "release-assets.githubusercontent.com"
                or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"
            : next.IdnHost is "git.gtahub.st" or "lucia.st";
    }

    internal async Task Download(Uri url,Mirror? host,Stream output,int limit,CancellationToken cancel) {
        for(int hops=0;hops<=5;hops++){
            if(!Allowed(url,host))throw new InvalidDataException();
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.UserAgent.ParseAdd($"Ultimate6/{LauncherRelease.Installed.ToString(3)}");
            request.Headers.CacheControl=new(){NoCache=true};
            using var response=await (transport??Web).SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308){
                url=new Uri(url,response.Headers.Location??throw new InvalidDataException());
                continue;
            }
            response.EnsureSuccessStatusCode();
            if(response.StatusCode!=System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength>limit)
                throw new InvalidDataException();
            await using var input=await response.Content.ReadAsStreamAsync(cancel);
            await Copy(input,output,limit,cancel);
            return;
        }
        throw new InvalidDataException();
    }

    static async Task Copy(Stream input,Stream output,int limit,CancellationToken cancel) {
        var buffer=new byte[81920];
        int n;
        while((n=await input.ReadAsync(buffer,cancel))>0){
            if(output.Position+n>limit)throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0,n),cancel);
        }
    }

    async Task Read(Uri? source,Mirror? host,string name,Stream output,int limit,CancellationToken cancel) {
        if(source!=null){
            await Download(new Uri(source,name),host,output,limit,cancel);
            return;
        }
        await using var file=File.OpenRead(Path.Combine(Folder,name));
        await Copy(file,output,limit,cancel);
    }

    // Only the canonical tag and expected asset names are used. Release text,
    // arbitrary URLs and the server's sorting order never decide what runs.
    static (Version Version,string Tag)? Latest(byte[] index) {
        using var json=JsonDocument.Parse(index);
        if(json.RootElement.ValueKind!=JsonValueKind.Array)throw new InvalidDataException();
        (Version Version,string Tag)? best=null;
        foreach(var item in json.RootElement.EnumerateArray()){
            if(item.ValueKind!=JsonValueKind.Object ||
               !item.TryGetProperty("draft",out var draft) || draft.ValueKind!=JsonValueKind.False ||
               !item.TryGetProperty("prerelease",out var pre) || pre.ValueKind!=JsonValueKind.False ||
               !item.TryGetProperty("tag_name",out var tagName) || tagName.ValueKind!=JsonValueKind.String)continue;
            string tag=tagName.GetString()!;
            string value=tag.StartsWith("launcher-v",StringComparison.Ordinal)?tag[10..]:
                tag.StartsWith('v')?tag[1..]:tag;
            if(!Version.TryParse(value,out var v) || v.Build<0 || v.Revision>=0 || v.ToString(3)!=value ||
               best?.Version>=v || !item.TryGetProperty("assets",out var assets) || assets.ValueKind!=JsonValueKind.Array)continue;
            int manifest=0,payload=0;
            foreach(var asset in assets.EnumerateArray()){
                if(asset.ValueKind!=JsonValueKind.Object || !asset.TryGetProperty("name",out var name) || name.ValueKind!=JsonValueKind.String)continue;
                if(name.ValueEquals(Edition.Manifest))manifest++;
                if(name.ValueEquals($"{Edition.LauncherPrefix}{value}.exe"))payload++;
            }
            if(manifest==1 && payload==1)best=(v,tag);
        }
        return best;
    }

    async Task<Offer> ManifestAt(Uri? folder,Mirror? host,CancellationToken cancel) {
        using var metadata=new MemoryStream();
        await Read(folder,host,Edition.Manifest,metadata,16384,cancel);
        var bytes=metadata.ToArray();
        return new(LauncherRelease.Read(bytes),bytes,folder,host);
    }

    static bool Recoverable(Exception error)=>error is HttpRequestException or IOException or InvalidDataException
        or OperationCanceledException or JsonException or CryptographicException or FormatException;

    async Task<Result> Probe(Mirror host,Version installed,CancellationToken cancel) {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try{
            using var index=new MemoryStream();
            await Download(host.Index,host,index,2*1024*1024,timeout.Token);
            if(Latest(index.ToArray()) is not {} latest || latest.Version<=installed)return new(null,null);
            var offer=await ManifestAt(new Uri(host.Downloads,latest.Tag+"/"),host,timeout.Token);
            if(offer.Number!=latest.Version)throw new InvalidDataException();
            return new(offer,null);
        }catch(Exception e) when(Recoverable(e) && !cancel.IsCancellationRequested){return new(null,e);}
    }

    internal static Offer[] SelectNewest(IEnumerable<Offer> offers,Version installed) {
        var sorted=offers.Where(o=>o.Number>installed).OrderByDescending(o=>o.Number).ToArray();
        var newest=sorted.TakeWhile(o=>o.Number==sorted[0].Number).ToArray();
        if(newest.Any(o=>o.Release.Sha256!=newest[0].Release.Sha256))throw new InvalidDataException();
        return newest;
    }

    internal async Task<Offer[]> Discover(Version installed,CancellationToken cancel) {
        if(HasOverride || !Remote){
            Uri? folder=HasOverride?BaseUri(await File.ReadAllTextAsync(Override,cancel)):null;
            return SelectNewest([await ManifestAt(folder,null,cancel)],installed);
        }
        var results=await Task.WhenAll(Probe(GitHub,installed,cancel),Probe(GtaHub,installed,cancel));
        cancel.ThrowIfCancellationRequested();
        var choices=SelectNewest(results.Select(r=>r.Update).OfType<Offer>(),installed);
        if(choices.Length==0 && results.All(r=>r.Error!=null))
            throw results.FirstOrDefault(r=>r.Error is InvalidDataException or JsonException or FormatException or CryptographicException)?.Error
                ??results[0].Error!;
        return choices;
    }

    // Consume only the signed offers reviewed by the user. Never discover a replacement mid-download.
    internal async Task<LauncherRelease> StageUpdate(Offer[] choices,Version installed,CancellationToken cancel) {
        cancel.ThrowIfCancellationRequested();
        if(choices.Length==0 || choices.Any(o=>o.Number<=installed || o.Number!=choices[0].Number ||
            o.Release.Sha256!=choices[0].Release.Sha256 || LauncherRelease.Read(o.Bytes)!=o.Release))
            throw new InvalidDataException();
        Directory.CreateDirectory(Stage);
        if((File.GetAttributes(Stage)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException();
        using var gate=new FileStream(Path.Combine(Stage,"download.lock"),FileMode.OpenOrCreate,FileAccess.Write,
            FileShare.None,1,FileOptions.DeleteOnClose);
        for(int i=0;i<choices.Length;i++){
            var offer=choices[i];
            string temp=Path.Combine(Stage,Path.GetRandomFileName());
            string manifest=temp+".json";
            try{
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                try{
                    await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        await Read(offer.Source,offer.Host,$"{Edition.LauncherPrefix}{offer.Release.Version}.exe",output,LauncherRelease.Limit,timeout.Token);
                    offer.Release.Validate(temp);
                }catch(Exception e) when(i+1<choices.Length && Recoverable(e) && !cancel.IsCancellationRequested){continue;}
                await File.WriteAllBytesAsync(manifest,offer.Bytes,cancel);
                cancel.ThrowIfCancellationRequested();
                File.Move(temp,Pending,true);
                File.Move(manifest,Manifest,true);
                return offer.Release;
            }finally{File.Delete(temp);File.Delete(manifest);}
        }
        throw new InvalidDataException();
    }
}
