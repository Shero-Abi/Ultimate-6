using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Coast;

// Signed metadata pins even archives without upstream checksum files.
internal sealed record ModPackage(string Title,string Tag,string Url,long Bytes,string Sha256,string Description,string German,string? Image=null)
{
    internal bool Valid=>Title is {Length:>0 and <=80} && Tag is {Length:>0 and <=64} &&
        Bytes is >0 and <=268435456 && Sha256!=null && Regex.IsMatch(Sha256,@"\A[a-f0-9]{64}\z") &&
        Description is {Length:>0 and <=600} && German is {Length:>0 and <=600} &&
        Uri.TryCreate(Url,UriKind.Absolute,out var uri) && ModSource.PackageAddress(uri) &&
        (Image==null || Uri.TryCreate(Image,UriKind.Absolute,out var image) && ModSource.PackageAddress(image));
    internal string Site=>new Uri(Url).Host switch{"gitlab.com"=>"gitlab.com","git.gtahub.st"=>"git.gtahub.st",_=>"github.com"};
}

internal sealed record ModRule(string From,string To,bool Keep=false);
internal sealed record ModEntry(string Repo,string? Category,string Asset,string? Checksums,int Strip,ModRule[] Copy,
    ModPackage? Package=null,string? Requires=null,string? Exclusive=null)
{
    internal string Site=>Package?.Site??"github.com";
    internal string Page=>"https://"+Site+"/"+Repo;
    internal bool Tool=>Copy.All(r=>r.To.StartsWith("tools/",StringComparison.Ordinal));
    internal string Owner=>Repo.Split('/')[0];
    internal string Name=>Repo.Split('/')[1];
    internal string Key=>Repo.Replace('/','_');
    internal bool Valid=>Repo is not null && Regex.IsMatch(Repo,@"^[A-Za-z0-9-]{1,39}/[A-Za-z0-9._-]{1,100}$") && Copy is {Length:>0 and <=64} &&
        (Package==null?Pattern(Asset):Package.Valid && Asset!=null && Relative(Asset) && !Asset.Contains('/') && Asset.EndsWith(".zip")) &&
        Name is not "." and not ".." && (Checksums==null || Pattern(Checksums)) && Strip is >=0 and <=4 && (Category?.Length??0)<=40 &&
        Copy.All(r=>r!=null && Relative(r.From) && Relative(r.To) && r.To.Split('/')[0] is "bin" or "local" or "mods" or "tools" && r.To.Contains('/'));
    // Catalog paths stay relative: no drive, root, parent folder or backslash ("/" alone means everything).
    static bool Relative(string? path)=>path=="/" || path is {Length:>=1 and <=200} && Regex.IsMatch(path,@"^[A-Za-z0-9._ +()\[\]-]+(/[A-Za-z0-9._ +()\[\]-]+)*/?$") &&
        !path.Split('/').Any(part=>part.Trim('.').Length==0 && part.Length>0 || EngineEntry.Device(part.TrimEnd('.',' ')));
    // A file-name pattern from a catalog: short and valid as a regular expression.
    internal static bool Pattern(string? text) {
        if(text is not {Length:>=1 and <=200} || string.IsNullOrWhiteSpace(text))return false;
        try{ _=new Regex(text,RegexOptions.None,TimeSpan.FromMilliseconds(200)); return true; }
        catch(ArgumentException){ return false; }
    }
    // Matching a catalog pattern against a release file name never hangs: 200 ms, then no match.
    internal static bool Matches(string name,string? pattern) {
        if(pattern==null)return false;
        try{ return Regex.IsMatch(name,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200)); }
        catch(Exception ex) when(ex is RegexMatchTimeoutException or ArgumentException){ return false; }
    }
    // "m0-mod-menu" reads "M0 Mod Menu", "Villain-Wear" reads "Villain Wear", "VISE" stays.
    internal string Title=>Package?.Title??string.Join(' ',Name.Split('-','_',' ').Where(w=>w.Length>0)
        .Select(w=>w.Any(char.IsUpper)?w:char.ToUpperInvariant(w[0])+w[1..]));
}

internal sealed record ModAsset(string Name,long Size,string Url);
// What GitHub reports about the repository and its latest release.
internal sealed record ModInfo(string Description,string Creator,string CreatorPage,string Page,int Stars,string? License,
    DateTimeOffset? Updated,string Branch,string? Tag,string? ReleaseName,string? ReleasePage,DateTimeOffset? Published,
    ModAsset[] Assets,string Readme);

// One published release of a repository, newest first in Releases().
internal sealed record ModRelease(string Tag,string? Name,DateTimeOffset? Published,bool Prerelease,string? Page,ModAsset[] Assets);

internal sealed record ModFile(string Path,string Sha256);
internal sealed record ModBackup(string Path,string Copy);
internal sealed record ModRecord(string Repo,string Tag,string Asset,string ArchiveSha256,ModFile[] Files,ModBackup[] Backups,
    string[] Folders,DateTimeOffset Installed,string? Requires=null,string? Exclusive=null);

internal sealed class ModException(string message):Exception(message);

// Live GitHub metadata and signed package downloads. Responses are cached with ETags so the
// library still opens offline and stays well inside the anonymous API limit.
internal class ModSource
{
    const long MaxDownload=256L<<20, MaxPage=4L<<20;
    static readonly HttpClient Http=CreateClient();
    readonly string cache;
    internal ModSource(string cacheFolder){ cache=cacheFolder; }

    static HttpClient CreateClient() {
        var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All}){
            Timeout=TimeSpan.FromSeconds(60)};
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Ultimate6-Launcher",LauncherRelease.Installed.ToString(3)));
        return client;
    }

    internal static bool Allowed(Uri uri)=>uri.Scheme==Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && uri.IsDefaultPort &&
        (uri.Host is "github.com" or "api.github.com" || uri.Host.EndsWith(".githubusercontent.com",StringComparison.OrdinalIgnoreCase));

    internal static bool PackageAddress(Uri uri)=>Allowed(uri) ||
        uri.Scheme=="https" && uri.UserInfo.Length==0 && uri.IsDefaultPort &&
        uri.Host is "codeload.github.com" or "gitlab.com" or "git.gtahub.st";

    // Keep engine and GitHub API clients on their original allowlist.
    // GTAHub redirects its release attachments to lucia.st.
    static bool PackageHop(Uri start,Uri uri)=>PackageAddress(uri) ||
        start.Host=="git.gtahub.st" && uri.Scheme=="https" && uri.UserInfo.Length==0 && uri.IsDefaultPort && uri.Host=="lucia.st";

    internal virtual async Task<byte[]> Fetch(Uri uri,string accept,long limit,CancellationToken cancel,Dictionary<string,string>? cacheEntry=null) {
        var start=uri;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        cancel=timeout.Token;
        for(int hop=0;hop<6;hop++){
            if(!(Allowed(start)?Allowed(uri):PackageAddress(start) && PackageHop(start,uri)))throw new ModException(Loc.Translate("Blocked address: ")+uri.Host);
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            request.Headers.Accept.ParseAdd(accept);
            if(uri.Host=="api.github.com")request.Headers.Add("X-GitHub-Api-Version","2022-11-28");
            if(cacheEntry!=null && cacheEntry.TryGetValue("etag",out var etag))request.Headers.TryAddWithoutValidation("If-None-Match",etag);
            using var response=await Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);
            if((int)response.StatusCode is >=300 and <400 && response.StatusCode!=HttpStatusCode.NotModified){
                uri=response.Headers.Location is {} next?(next.IsAbsoluteUri?next:new Uri(uri,next)):throw new ModException(Loc.Translate("Redirect without target"));
                continue;
            }
            if(response.StatusCode==HttpStatusCode.NotModified && cacheEntry!=null)return [];
            if(response.StatusCode==HttpStatusCode.NotFound)throw new FileNotFoundException(uri.AbsolutePath);
            if(response.StatusCode==HttpStatusCode.Forbidden)throw new ModException(Loc.Translate("GitHub rate limit reached, try again later"));
            response.EnsureSuccessStatusCode();
            if(response.Content.Headers.ContentLength>limit)throw new ModException(Loc.Translate("Download too large"));
            await using var stream=await response.Content.ReadAsStreamAsync(cancel);
            using var buffer=new MemoryStream();
            var chunk=new byte[81920];
            int read;
            while((read=await stream.ReadAsync(chunk,cancel))>0){
                buffer.Write(chunk,0,read);
                if(buffer.Length>limit)throw new ModException(Loc.Translate("Download too large"));
            }
            if(cacheEntry!=null && response.Headers.ETag is {} tag)cacheEntry["etag"]=tag.ToString();
            return buffer.ToArray();
        }
        throw new ModException(Loc.Translate("Too many redirects"));
    }

    // Returns a GitHub API document, from the network or, when unchanged or offline, from the cache.
    internal async Task<string> Api(ModEntry mod,string part,string path,string accept,bool refresh,CancellationToken cancel) {
        string file=Path.Combine(cache,mod.Key,part+".json");
        Dictionary<string,string>? saved=null;
        try{ if(File.Exists(file))saved=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(file)); }
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){ saved=null; }
        if(saved!=null && !refresh && saved.TryGetValue("time",out var time) && DateTimeOffset.TryParse(time,out var at) &&
           DateTimeOffset.UtcNow-at<TimeSpan.FromMinutes(30) && saved.ContainsKey("body"))return saved["body"];
        var entry=saved!=null?new Dictionary<string,string>(saved):new Dictionary<string,string>();
        try{
            if(!entry.ContainsKey("body"))entry.Remove("etag");
            var bytes=await Fetch(new Uri("https://api.github.com/repos/"+mod.Repo+path),accept,MaxPage,cancel,entry);
            if(bytes.Length>0 || !entry.ContainsKey("body"))entry["body"]=Encoding.UTF8.GetString(bytes);
        }catch(Exception e) when(saved!=null && saved.ContainsKey("body") && e is HttpRequestException or TaskCanceledException or ModException or IOException){
            return saved["body"];
        }
        entry["time"]=DateTimeOffset.UtcNow.ToString("O");
        try{
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            File.WriteAllText(temp,JsonSerializer.Serialize(entry));
            File.Move(temp,file,true);
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){ }
        return entry["body"];
    }

    internal virtual async Task<ModInfo> Describe(ModEntry mod,bool refresh,CancellationToken cancel) {
        if(mod.Package is {} p)
            return new ModInfo(Loc.T(p.Description,p.German),mod.Owner,"https://"+mod.Site+"/"+mod.Owner,mod.Page,
                0,null,null,p.Tag,p.Tag,p.Title,mod.Page,null,[new ModAsset(mod.Asset,p.Bytes,p.Url)],"");
        using var repo=JsonDocument.Parse(await Api(mod,"repo","","application/vnd.github+json",refresh,cancel));
        var r=repo.RootElement;
        string? tag=null,releaseName=null,releasePage=null; DateTimeOffset? published=null; var assets=new List<ModAsset>();
        try{
            using var release=JsonDocument.Parse(await Api(mod,"release","/releases/latest","application/vnd.github+json",refresh,cancel));
            var l=release.RootElement;
            // GitHub excludes preview builds from /latest. This complete, cumulative package
            // supersedes the experimental release and both standalone hotfix downloads.
            using var cumulative=mod.Repo=="larp-more-better/larp-more-better" &&
                Text(l,"tag_name") is "v0.6.3" or "v0.7.0-experimental" or "v0.7.0-hotfix1"
                ?JsonDocument.Parse(await Api(mod,"hotfix2","/releases/tags/v0.7.0-hotfix2","application/vnd.github+json",refresh,cancel)):null;
            if(cumulative!=null && Text(cumulative.RootElement,"tag_name")=="v0.7.0-hotfix2")l=cumulative.RootElement;
            tag=Text(l,"tag_name"); releaseName=Text(l,"name"); releasePage=Text(l,"html_url");
            published=Date(l,"published_at");
            if(l.TryGetProperty("assets",out var list))
                foreach(var a in list.EnumerateArray())
                    assets.Add(new ModAsset(Text(a,"name")??"",a.TryGetProperty("size",out var s)?s.GetInt64():0,Text(a,"browser_download_url")??""));
        }catch(FileNotFoundException){ /* No release yet. */ }
        string readme="";
        try{ readme=await Api(mod,"readme","/readme","application/vnd.github.raw",refresh,cancel); }
        catch(FileNotFoundException){ }
        var owner=r.GetProperty("owner");
        string? license=r.TryGetProperty("license",out var lic) && lic.ValueKind==JsonValueKind.Object?Text(lic,"spdx_id"):null;
        return new ModInfo(Text(r,"description")??"",Text(owner,"login")??mod.Owner,Text(owner,"html_url")??"https://github.com/"+mod.Owner,
            Text(r,"html_url")??"https://github.com/"+mod.Repo,r.TryGetProperty("stargazers_count",out var st)?st.GetInt32():0,
            license is "NOASSERTION"?null:license,Date(r,"pushed_at"),Text(r,"default_branch")??"main",
            tag,releaseName,releasePage,published,assets.ToArray(),readme);
    }

    // The repository's latest published releases (drafts left out), newest first.
    internal virtual async Task<ModRelease[]> Releases(ModEntry mod,bool refresh,CancellationToken cancel) {
        using var doc=JsonDocument.Parse(await Api(mod,"releases","/releases?per_page=10","application/vnd.github+json",refresh,cancel));
        var list=new List<ModRelease>();
        foreach(var r in doc.RootElement.EnumerateArray()){
            if(r.TryGetProperty("draft",out var draft) && draft.ValueKind==JsonValueKind.True)continue;
            string? tag=Text(r,"tag_name");
            if(string.IsNullOrEmpty(tag))continue;
            var assets=new List<ModAsset>();
            if(r.TryGetProperty("assets",out var items))
                foreach(var a in items.EnumerateArray())
                    assets.Add(new ModAsset(Text(a,"name")??"",a.TryGetProperty("size",out var s)?s.GetInt64():0,Text(a,"browser_download_url")??""));
            list.Add(new ModRelease(tag,Text(r,"name"),Date(r,"published_at"),
                r.TryGetProperty("prerelease",out var pre) && pre.ValueKind==JsonValueKind.True,Text(r,"html_url"),assets.ToArray()));
        }
        return list.ToArray();
    }

    internal virtual Task<byte[]> Download(string url,CancellationToken cancel)=>Fetch(new Uri(url),"application/octet-stream",MaxDownload,cancel);

    // Engine runtimes ship Microsoft's Direct3D 12 Agility package, which only nuget.org hosts.
    internal static bool AllowedRuntime(Uri uri)=>uri.Scheme==Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && uri.IsDefaultPort &&
        uri.Host is "api.nuget.org" or "globalcdn.nuget.org";

    static readonly HttpClient Bulk=CreateBulk();
    static HttpClient CreateBulk() {
        var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=Timeout.InfiniteTimeSpan};
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Ultimate6-Launcher",LauncherRelease.Installed.ToString(3)));
        return client;
    }

    // Streams a large download to a new file. A minute without data counts as a failure.
    internal virtual async Task DownloadFile(Uri uri,string path,long limit,IProgress<(long Done,long Total)>? progress,CancellationToken cancel,bool runtime=false) {
        var origin=uri;
        for(int hop=0;hop<6;hop++){
            bool allow=FidelityRelease.IsArchive(origin)?FidelityRelease.AllowedHop(origin,uri):Allowed(uri) || runtime && AllowedRuntime(uri);
            if(!allow)throw new ModException(Loc.Translate("Blocked address: ")+uri.Host);
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            request.Headers.Accept.ParseAdd("application/octet-stream");
            using var stall=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stall.CancelAfter(TimeSpan.FromSeconds(60));
            HttpResponseMessage response;
            try{ response=await Bulk.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,stall.Token); }
            catch(OperationCanceledException) when(!cancel.IsCancellationRequested){ throw new ModException(Loc.Translate("The server did not answer")); }
            using(response){
                if((int)response.StatusCode is >=300 and <400){
                    uri=response.Headers.Location is {} next?(next.IsAbsoluteUri?next:new Uri(uri,next)):throw new ModException(Loc.Translate("Redirect without target"));
                    continue;
                }
                if(response.StatusCode==HttpStatusCode.NotFound)throw new FileNotFoundException(uri.AbsolutePath);
                if(response.StatusCode==HttpStatusCode.Forbidden)throw new ModException(Loc.Translate("GitHub rate limit reached, try again later"));
                response.EnsureSuccessStatusCode();
                long total=response.Content.Headers.ContentLength??-1;
                if(total>limit)throw new ModException(Loc.Translate("Download too large"));
                await using var stream=await response.Content.ReadAsStreamAsync(cancel);
                await using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,1<<20,FileOptions.Asynchronous);
                var chunk=new byte[1<<20];
                long done=0,shown=-1;
                while(true){
                    stall.CancelAfter(TimeSpan.FromSeconds(60));
                    int read;
                    try{ read=await stream.ReadAsync(chunk,stall.Token); }
                    catch(OperationCanceledException) when(!cancel.IsCancellationRequested){ throw new ModException(Loc.Translate("The download stalled")); }
                    if(read==0)break;
                    await file.WriteAsync(chunk.AsMemory(0,read),cancel);
                    done+=read;
                    if(done>limit)throw new ModException(Loc.Translate("Download too large"));
                    if(progress!=null && (total<=0 || done*100/total!=shown)){ shown=total>0?done*100/total:done; progress.Report((done,total)); }
                }
                if(total>=0 && done!=total)throw new ModException(Loc.Translate("The download is incomplete"));
                return;
            }
        }
        throw new ModException(Loc.Translate("Too many redirects"));
    }
    internal virtual Task<byte[]> Image(Uri uri,CancellationToken cancel)=>Fetch(uri,"image/*",8L<<20,cancel);

    static string? Text(JsonElement e,string name)=>e.TryGetProperty(name,out var v) && v.ValueKind==JsonValueKind.String?v.GetString():null;
    static DateTimeOffset? Date(JsonElement e,string name)=>Text(e,name) is {} s && DateTimeOffset.TryParse(s,out var d)?d:null;
}

// Downloads a release asset, checks it against the release's SHA256SUMS and copies the listed
// files to their loader targets. "local/" is the private U6 mod profile the engine loads for
// single player, and SixM points LOCALAPPDATA elsewhere, so those mods never reach multiplayer.
// "bin/" is beside u6.exe and "mods/" the engine's own mods folder. Every installed file is
// recorded so it can be removed again.
internal sealed class ModInstaller(string engineRoot,string records,string localMods,Func<bool>? running=null)
{
    static readonly string[] Code=[".dll",".asi",".exe",".bat",".cmd",".ps1",".sys",".com"];
    internal string EngineRoot=>engineRoot;
    internal string LocalMods=>Path.GetFullPath(localMods);
    internal string Package(ModEntry mod)=>Path.Combine(records,"packages",mod.Key,"release.zip");
    // Before the shared library, records stored absolute AppData backup paths. Resolve both
    // formats inside this mod's own backup folder, even after the library has moved.
    string BackupPath(ModEntry mod,string copy) {
        if(Path.IsPathFullyQualified(copy)){
            int start=copy.LastIndexOf(@"\backup\",StringComparison.OrdinalIgnoreCase);
            if(start<0)throw new ModException(Loc.Translate("Unknown backup"));
            copy=copy[(start+1)..];
        }
        string folder=Path.GetFullPath(Path.Combine(records,"backup",mod.Key))+Path.DirectorySeparatorChar;
        string path=Path.GetFullPath(copy,Path.GetFullPath(records));
        if(!path.StartsWith(folder,StringComparison.OrdinalIgnoreCase))throw new ModException(Loc.Translate("Invalid backup"));
        return path;
    }
    internal string Base(string key)=>key switch{
        "bin"=>Path.Combine(Path.GetFullPath(engineRoot),"bin"),
        "mods"=>Path.Combine(Path.GetFullPath(engineRoot),"mods"),
        "local"=>LocalMods,
        "tools"=>Path.Combine(records,"tools",Path.GetFileNameWithoutExtension(RecordFile)),
        _=>throw new ModException(Loc.Translate("Unknown install target: ")+key)};
    // Recorded paths are "<target>/<relative path>".
    internal string Resolve(string rel) {
        int cut=rel.IndexOf('/');
        if(cut<=0)throw new ModException(Loc.Translate("Invalid record path: ")+rel);
        string root=Base(rel[..cut]);
        string full=Path.GetFullPath(Path.Combine(root,rel[(cut+1)..].Replace('/',Path.DirectorySeparatorChar)));
        if(!full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new ModException(Loc.Translate("Target outside its folder: ")+rel);
        return full;
    }
    string RecordFile=>Path.Combine(records,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.GetFullPath(engineRoot).ToUpperInvariant())))[..16]+".json");

    internal Dictionary<string,ModRecord> Load() {
        try{
            if(File.Exists(RecordFile))
                return JsonSerializer.Deserialize<Dictionary<string,ModRecord>>(File.ReadAllText(RecordFile))??[];
        }catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){ }
        return [];
    }
    void Save(Dictionary<string,ModRecord> all) {
        Directory.CreateDirectory(records);
        string temp=RecordFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(all,new JsonSerializerOptions{WriteIndented=true}));
        File.Move(temp,RecordFile,true);
    }

    internal static ModAsset? Pick(ModEntry mod,ModInfo info)=>info.Assets.FirstOrDefault(a=>
        mod.Package is {} pin?a.Name==mod.Asset && a.Url==pin.Url && info.Tag==pin.Tag:ModEntry.Matches(a.Name,mod.Asset));

    internal static Dictionary<string,string> Sums(string text) {
        var sums=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var line in text.Split('\n')){
            var m=Regex.Match(line.Trim(),@"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if(m.Success)sums[m.Groups[2].Value.Trim().Replace('\\','/').TrimStart('.','/')]=m.Groups[1].Value.ToLowerInvariant();
        }
        return sums;
    }

    static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    static string Hash(string path){ using var f=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant(); }

    // Archive paths after the configured number of leading folders, rejecting anything that could leave the target.
    internal static Dictionary<string,ZipArchiveEntry> Entries(ZipArchive zip,int strip) {
        var map=new Dictionary<string,ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach(var e in zip.Entries){
            if(e.FullName.EndsWith('/') || e.FullName.EndsWith('\\'))continue;
            var parts=e.FullName.Replace('\\','/').Split('/');
            if(parts.Any(p=>p.Length==0 || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || EngineEntry.Device(p)))throw new ModException(Loc.Translate("Unsafe path in archive: ")+e.FullName);
            if(parts.Length<=strip)continue;
            if(!map.TryAdd(string.Join('/',parts[strip..]),e))throw new ModException(Loc.Translate("Duplicate archive path: ")+e.FullName);
        }
        return map;
    }

    // Plans source → "<target>/<path>" pairs, each inside its target folder.
    internal List<(string Source,string Target,bool Keep)> Plan(ModEntry mod,IReadOnlyDictionary<string,ZipArchiveEntry> files) {
        var plan=new List<(string,string,bool)>();
        var targets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var rule in mod.Copy){
            var matches=rule.From.EndsWith('/')
                ?files.Keys.Where(k=>k.StartsWith(rule.From,StringComparison.OrdinalIgnoreCase)).Select(k=>(k,rule.To.TrimEnd('/')+"/"+k[rule.From.Length..]))
                :files.Keys.Where(k=>k.Equals(rule.From,StringComparison.OrdinalIgnoreCase)).Select(k=>(k,rule.To.EndsWith('/')?rule.To+Path.GetFileName(k):rule.To));
            var list=matches.ToList();
            if(list.Count==0)throw new ModException(Loc.Translate("Release no longer contains ")+rule.From);
            foreach(var (source,to) in list){
                if(!targets.Add(Resolve(to)))throw new ModException(Loc.Translate("Duplicate target: ")+to);
                plan.Add((source,to,rule.Keep));
            }
        }
        return plan;
    }

    internal string? Blocked(ModEntry mod,IReadOnlyDictionary<string,ModRecord> all,bool removing=false) {
        if(removing){
            var users=all.Values.Where(r=>r.Requires==mod.Repo).Select(r=>r.Repo.Split('/').Last()).ToArray();
            return users.Length>0?Loc.T("Remove first: ","Zuerst entfernen: ")+string.Join(", ",users):null;
        }
        if(mod.Exclusive!=null){
            foreach(var r in all.Values)
                if(r.Repo!=mod.Repo && (r.Exclusive==mod.Exclusive || mod.Exclusive=="loader" && r.Repo=="letilav0/VISE"))
                    return Loc.T("Remove first: ","Zuerst entfernen: ")+r.Repo.Split('/').Last();
            // Includes manual installations and pre-1.7.0 records.
            string[] incompatible=mod.Exclusive switch {
                "loader" when mod.Repo=="letilav0/VISE"=>["local/ViceHook.dll","mods/ViceHook.dll","bin/mods/ViceHook.dll"],
                "loader"=>["bin/vise_core.dll","bin/vise/vise_core.dll","bin/ViceHook.dll","mods/ViceHook.dll","bin/mods/ViceHook.dll"],
                "protagonist"=>[mod.Name.StartsWith("Mandy")?"bin/plugins/vicky-love.asi":"bin/plugins/mandy-love.asi"],
                _=>[]};
            foreach(var path in incompatible)
                if(File.Exists(Resolve(path)))return Loc.T("Conflict: ","Konflikt: ")+path;
        }
        if(mod.Requires is {} id && (!all.TryGetValue(id,out var dep) || dep.Files.Length==0 ||
            dep.Files.Any(f=>!File.Exists(Resolve(f.Path)))))
            return Loc.T("Requires ","Benötigt ")+id.Split('/').Last();
        return null;
    }

    void Ready(){
        if(running?.Invoke()==true)throw new ModException(Loc.T("Quit the game before changing mods.","Bitte zuerst das Spiel beenden."));
    }

    internal async Task<ModRecord> InstallWithDependency(ModEntry mod,ModInfo info,ModEntry? dependency,ModInfo? depInfo,
        ModSource source,IProgress<string>? progress,CancellationToken cancel) {
        if(dependency==null)return await Install(mod,info,source,progress,cancel);
        if(dependency.Repo!=mod.Requires || depInfo==null || Load().ContainsKey(dependency.Repo))
            throw new ModException(Loc.Translate("Dependency changed. Refresh the library."));
        await Install(dependency,depInfo,source,progress,cancel);
        try{return await Install(mod,info,source,progress,cancel);}
        catch{
            Uninstall(dependency);
            throw;
        }
    }

    internal async Task<ModRecord> Install(ModEntry mod,ModInfo info,ModSource source,IProgress<string>? progress,CancellationToken cancel) {
        Ready();
        var current=Load();
        if(Blocked(mod,current) is {} reason)throw new ModException(reason);
        if(mod.Requires is {} id){
            var loader=current[id];
            if(loader.Files.Any(f=>Code.Contains(Path.GetExtension(f.Path).ToLowerInvariant()) && Hash(Resolve(f.Path))!=f.Sha256))
                throw new ModException(Loc.T("Loader files changed. Reinstall ","Loader-Dateien geändert. Bitte neu installieren: ")+id.Split('/').Last());
        }
        var asset=Pick(mod,info)??throw new ModException(Loc.Translate("No matching Windows download in release ")+info.Tag);
        progress?.Report("checksums");
        Dictionary<string,string> sums;
        if(mod.Package is {} pin)sums=new(){[asset.Name]=pin.Sha256};
        else {
            var sumAsset=info.Assets.FirstOrDefault(a=>a.Name.Equals(mod.Checksums??"SHA256SUMS.txt",StringComparison.OrdinalIgnoreCase))
                ??throw new ModException(Loc.Translate("The release has no ")+(mod.Checksums??"SHA256SUMS.txt"));
            sums=Sums(Encoding.UTF8.GetString(await source.Download(sumAsset.Url,cancel)));
        }
        progress?.Report("download");
        var archive=await source.Download(asset.Url,cancel);
        if(mod.Package is {} package && package.Bytes!=archive.LongLength)throw new ModException(Loc.Translate("Size mismatch for ")+asset.Name);
        string archiveSha=Hash(archive);
        bool archiveChecked=false;
        if(sums.TryGetValue(asset.Name,out var expected)){
            if(expected!=archiveSha)throw new ModException(Loc.Translate("Checksum mismatch for ")+asset.Name);
            archiveChecked=true;
        }
        progress?.Report("install");
        using var zip=new ZipArchive(new MemoryStream(archive),ZipArchiveMode.Read);
        var files=Entries(zip,mod.Strip);
        var plan=Plan(mod,files);
        // Unpack and verify everything before the first file in the engine changes.
        var staged=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
        // Everything is held in memory until it is verified: at most 1 GB, and no entry past its declared size.
        if(plan.Sum(p=>files[p.Item1].Length)>1L<<30)throw new ModException(Loc.Translate("The mod unpacks to more than 1 GB"));
        foreach(var (src,_,_) in plan){
            using var stream=files[src].Open();
            using var copy=new MemoryStream();
            var buffer=new byte[1<<16];
            long left=files[src].Length;
            for(int n;(n=await stream.ReadAsync(buffer,cancel))>0;){
                if((left-=n)<0)throw new ModException(Loc.Translate("Archive entry larger than declared: ")+src);
                copy.Write(buffer,0,n);
            }
            if(left!=0)throw new ModException(Loc.Translate("Incomplete archive entry: ")+src);
            var data=copy.ToArray();
            string sha=Hash(data);
            if(sums.TryGetValue(src,out var fileSum) && fileSum!=sha)throw new ModException(Loc.Translate("Checksum mismatch for ")+src);
            if(!archiveChecked && !sums.ContainsKey(src) && Code.Contains(Path.GetExtension(src).ToLowerInvariant()))
                throw new ModException(Loc.Translate("No published checksum for ")+src);
            staged[src]=data;
        }
        if(!archiveChecked && !plan.Any(p=>sums.ContainsKey(p.Source)))throw new ModException(Loc.Translate("No published checksum covers this download"));

        var all=Load();
        Ready();
        if(Blocked(mod,all) is {} conflict)throw new ModException(conflict);
        all.TryGetValue(mod.Repo,out var previous);
        var owned=new HashSet<string>(previous?.Files.Select(f=>f.Path)??[],StringComparer.OrdinalIgnoreCase);
        var backups=new List<ModBackup>(previous?.Backups??[]);
        var folders=new HashSet<string>(previous?.Folders??[],StringComparer.OrdinalIgnoreCase);
        var installed=new List<ModFile>();
        var other=new HashSet<string>(all.Values.Where(r=>r.Repo!=mod.Repo).SelectMany(r=>r.Files).Select(f=>f.Path),StringComparer.OrdinalIgnoreCase);
        foreach(var (_,rel,_) in plan)
            if(other.Contains(rel))throw new ModException(Loc.Translate("Another mod owns ")+rel);
        string stamp=Guid.NewGuid().ToString("N");
        // Preserve the pre-install state until both files and record are committed.
        var undo=new Stack<Action>();
        var discard=new List<string>();
        void Preserve(string path){
            if(File.Exists(path)){
                string rollback=path+".u6-"+stamp+".bak";
                File.Move(path,rollback);
                undo.Push(()=>File.Move(rollback,path,true));
                discard.Add(rollback);
            }else undo.Push(()=>File.Delete(path));
        }
        try{
            // The verified download stays isolated per mod. Deploy only the files the loader needs.
            // Swap the archive and the active files in the same rollback scope.
            string packagePath=Package(mod);
            if(File.Exists(packagePath) && (previous==null || Hash(packagePath)!=previous.ArchiveSha256))
                throw new ModException(Loc.T("Move the modified archive before installing.","Bitte das geänderte Archiv vor der Installation verschieben."));
            Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
            string pending=packagePath+"."+stamp+".tmp";
            discard.Add(pending);
            await File.WriteAllBytesAsync(pending,archive,cancel);
            Preserve(packagePath);
            File.Move(pending,packagePath);
            foreach(var (src,rel,keep) in plan){
                string target=Resolve(rel);
                string root=Base(rel[..rel.IndexOf('/')]);
                if(keep && File.Exists(target)){
                    // User settings stay; an earlier copy from this launcher stays recorded.
                    if(previous?.Files.FirstOrDefault(f=>f.Path.Equals(rel,StringComparison.OrdinalIgnoreCase)) is {} prior)installed.Add(prior);
                    continue;
                }
                if(File.Exists(target) && !owned.Contains(rel)){
                    string copy=Path.Combine(records,"backup",mod.Key,stamp,rel.Replace('/',Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(target,copy,true);
                    backups.Add(new ModBackup(rel,Path.GetRelativePath(records,copy)));
                }
                for(var dir=Path.GetDirectoryName(target);dir!=null && dir.Length>root.Length && !Directory.Exists(dir);dir=Path.GetDirectoryName(dir))
                    folders.Add(rel[..rel.IndexOf('/')]+"/"+Path.GetRelativePath(root,dir).Replace(Path.DirectorySeparatorChar,'/'));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string temp=target+".u6-"+Guid.NewGuid().ToString("N")+".tmp";
                discard.Add(temp);
                await File.WriteAllBytesAsync(temp,staged[src],cancel);
                Ready();
                Preserve(target);
                File.Move(temp,target);
                installed.Add(new ModFile(rel,Hash(staged[src])));
            }
            // Files of the previous version that the new one no longer ships.
            foreach(var old in previous?.Files??[])
                if(!installed.Any(f=>f.Path.Equals(old.Path,StringComparison.OrdinalIgnoreCase))){
                    string path=Resolve(old.Path);
                    if(File.Exists(path) && Hash(path)==old.Sha256)Preserve(path);
                }
            var record=new ModRecord(mod.Repo,info.Tag??"",asset.Name,archiveSha,installed.ToArray(),backups.ToArray(),folders.ToArray(),DateTimeOffset.Now,mod.Requires,mod.Exclusive);
            all[mod.Repo]=record;
            Save(all);
            return record;
        }catch{
            discard.RemoveAll(p=>p.EndsWith(".bak"));
            while(undo.TryPop(out var restore))restore();
            throw;
        }finally{
            foreach(string path in discard)
                try{ File.Delete(path); }catch(Exception e) when(e is IOException or UnauthorizedAccessException){ }
        }
    }

    // Removes only unchanged files this launcher installed and restores what they replaced.
    internal string[] Uninstall(ModEntry mod) {
        var all=Load();
        Ready();
        if(!all.TryGetValue(mod.Repo,out var record))return [];
        if(Blocked(mod,all,true) is {} reason)throw new ModException(reason);
        var kept=new List<string>();
        foreach(var file in record.Files){
            string path=Resolve(file.Path);
            if(!File.Exists(path))continue;
            if(Hash(path)==file.Sha256)File.Delete(path); else kept.Add(file.Path);
        }
        foreach(var backup in record.Backups){
            string path=Resolve(backup.Path);
            string copy=BackupPath(mod,backup.Copy);
            if(File.Exists(copy) && !File.Exists(path)){
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(copy,path);
            }
        }
        foreach(var dir in record.Folders.OrderByDescending(d=>d.Length)){
            string path=Resolve(dir);
            try{ if(Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())Directory.Delete(path); }
            catch(IOException){ }
        }
        string package=Package(mod);
        if(File.Exists(package) && Hash(package)==record.ArchiveSha256)File.Delete(package);
        all.Remove(mod.Repo);
        Save(all);
        return kept.ToArray();
    }
}
