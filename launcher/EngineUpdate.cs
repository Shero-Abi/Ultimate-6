using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

internal sealed record EngineUpdate(string Version,string Sha256,int Parts,string Signature,string? ManifestSha256=null)
{
    internal sealed record Offer(EngineUpdate Info,LauncherFeed.Mirror Mirror,Uri Folder);
    internal System.Version Number=>new(Version);
    internal string Part(int i)=>$"{Edition.EnginePrefix}{Version}.zip.{i:000}";

    internal static EngineUpdate Read(byte[] data){
        var info=JsonSerializer.Deserialize<EngineUpdate>(data)??throw new InvalidDataException();
        if(!System.Version.TryParse(info.Version,out var v) || v.Build<0 || v.Revision>=0 ||
            v.ToString(3)!=info.Version || info.Parts is <1 or >8 || info.Sha256?.Length!=64 ||
            !info.Sha256.All(char.IsAsciiHexDigit) || string.IsNullOrEmpty(info.Signature))throw new InvalidDataException();
        using var key=CngKey.Import(Convert.FromBase64String(LauncherRelease.Publisher),CngKeyBlobFormat.EccPublicBlob);
        using var verifier=new ECDsaCng(key);
        string body=$"{Edition.EngineScope}\n{info.Version}\n{info.Sha256}\n{info.Parts}";
#if OFFLINE
        if(info.ManifestSha256?.Length!=64 || !info.ManifestSha256.All(char.IsAsciiHexDigit))throw new InvalidDataException();
        body+="\n"+info.ManifestSha256;
#endif
        var message=Encoding.UTF8.GetBytes(body);
        if(!verifier.VerifyData(message,Convert.FromBase64String(info.Signature),HashAlgorithmName.SHA256))
            throw new InvalidDataException();
        return info;
    }

    static async Task<(Offer? Update,Exception? Error)> Probe(LauncherFeed feed,LauncherFeed.Mirror mirror,CancellationToken cancel){
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        try{
            using var index=new MemoryStream();
            await feed.Download(mirror.Index,mirror,index,2*1024*1024,timeout.Token);
            using var releases=JsonDocument.Parse(index.ToArray());
            Offer? latest=null;
            foreach(var release in releases.RootElement.EnumerateArray()){
                if(release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())continue;
                string tag=release.GetProperty("tag_name").GetString()??"";
                if(!Regex.IsMatch(tag,@"\A(?:launcher-|engine-)?v[0-9]+\.[0-9]+\.[0-9]+\z"))continue;
                var names=release.GetProperty("assets").EnumerateArray().Select(e=>e.GetProperty("name").GetString()).ToHashSet();
                if(!names.Contains(Edition.EngineManifest))continue;
                var folder=new Uri(mirror.Downloads,tag+"/");
                using var buffer=new MemoryStream();
                await feed.Download(new Uri(folder,Edition.EngineManifest),mirror,buffer,16384,timeout.Token);
                var info=Read(buffer.ToArray());
                if(Enumerable.Range(1,info.Parts).All(i=>names.Contains(info.Part(i))) &&
                    (latest==null || latest.Info.Number<info.Number))latest=new(info,mirror,folder);
            }
            return (latest,null);
        }catch(Exception ex) when(!cancel.IsCancellationRequested){return (null,ex);}
    }

    internal static async Task<Offer[]> Find(LauncherFeed feed,CancellationToken cancel){
        var found=await Task.WhenAll(Probe(feed,LauncherFeed.GitHub,cancel),Probe(feed,LauncherFeed.GtaHub,cancel));
        cancel.ThrowIfCancellationRequested();
        var all=found.Select(r=>r.Update).OfType<Offer>().OrderByDescending(o=>o.Info.Number).ToArray();
        if(all.Length==0){
            if(found.FirstOrDefault(r=>r.Error!=null).Error is {} error)throw error;
            return [];
        }
        var newest=all.Where(o=>o.Info.Number==all[0].Info.Number).ToArray();
        if(newest.Any(o=>o.Info.Sha256!=all[0].Info.Sha256 || o.Info.Parts!=all[0].Info.Parts))
            throw new InvalidDataException(Loc.Translate("Conflicting engine releases."));
        return newest;
    }

    internal static async Task<string> Fetch(LauncherFeed feed,Offer[] offers,string destination,Action<string> progress,CancellationToken cancel){
        if(offers.Length==0)throw new IOException(T("No verified engine available. Check your connection and retry.",
            "Keine geprüfte Engine verfügbar. Prüfe deine Verbindung und versuche es erneut."));
        var info=offers[0].Info;
        string archive=destination+"-"+Guid.NewGuid().ToString("N")+".zip";
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try{
            for(int attempt=0;attempt<offers.Length;attempt++){
                var offer=offers[attempt];
                try{
                    await using(var output=new FileStream(archive,FileMode.Create,FileAccess.Write,FileShare.None)){
                        for(int i=1;i<=info.Parts;i++){
                            progress($"Ultimate 6 {info.Version} · "+Loc.Translate("Download")+$" {i}/{info.Parts}");
                            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                            timeout.CancelAfter(TimeSpan.FromMinutes(6));
                            await feed.Download(new Uri(offer.Folder,info.Part(i)),offer.Mirror,output,i*60000000,timeout.Token);
                        }
                    }
                    if(LauncherRelease.Hash(archive)!=info.Sha256)throw new InvalidDataException("Engine SHA-256");
                    break;
                }catch(Exception) when(!cancel.IsCancellationRequested && attempt+1<offers.Length){}
            }
            cancel.ThrowIfCancellationRequested();
            progress(T("Verifying engine files…","Engine-Dateien werden geprüft…"));
            return Extract(archive,destination,info,cancel);
        }finally{File.Delete(archive);}
    }

    static string Extract(string archive,string destination,EngineUpdate info,CancellationToken cancel){
        if(Directory.Exists(destination))throw new IOException(destination);
        using var zip=ZipFile.OpenRead(archive);
        var manifest=zip.GetEntry("U6.sha256")??throw new InvalidDataException();
        if(manifest.Length>1024*1024 || zip.Entries.Count>4096)throw new InvalidDataException();
        using var reader=new StreamReader(manifest.Open());
        var rows=reader.ReadToEnd();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total=0;
        Directory.CreateDirectory(destination);
        foreach(var line in rows.Split('\n',StringSplitOptions.RemoveEmptyEntries)){
            cancel.ThrowIfCancellationRequested();
            if(line.Length<=66 || line[64..66]!="  ")throw new InvalidDataException();
            var name=line[66..].TrimEnd('\r');
            if(!names.Add(name) || name.Split('/').Any(p=>p.Length==0 || p.TrimEnd(' ','.')!=p ||
                p.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || EngineEntry.Device(p)))throw new InvalidDataException();
            var entry=zip.GetEntry(name)??throw new InvalidDataException(name);
            if((total+=entry.Length)>1500000000)throw new InvalidDataException();
            var file=Path.Combine(destination,name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            entry.ExtractToFile(file);
            if(!LauncherRelease.Hash(file).Equals(line[..64],StringComparison.OrdinalIgnoreCase))throw new InvalidDataException(name);
        }
        if(names.Count+1!=zip.Entries.Count || !names.Contains("bin/u6.exe") || !names.Contains("bin/launch.ps1"))
            throw new InvalidDataException();
        File.WriteAllText(Path.Combine(destination,"U6.sha256"),rows);
#if OFFLINE
        if(LauncherRelease.Hash(Path.Combine(destination,"U6.sha256"))!=info.ManifestSha256)throw new InvalidDataException();
#endif
        File.WriteAllBytes(Path.Combine(destination,Edition.EngineManifest),JsonSerializer.SerializeToUtf8Bytes(info));
        return rows;
    }

#if !OFFLINE
    internal static async Task<Configuration> Setup(string home,string game,string legacy,Action<string> progress,CancellationToken cancel){
        if(!GameLibrary.Valid(game) || Directory.Exists(Path.Combine(game,"Ultimate 6")))throw new IOException(
            T("Check the game folder. For an existing installation open Ultimate6.exe.","Prüfe den Spielordner. Bei vorhandener Installation öffne Ultimate6.exe."));
        var feed=new LauncherFeed(home);
        var offers=await Find(feed,cancel);
        return GameLibrary.Prepare(home,game,legacy,true,staging=>{
            Fetch(feed,offers,Configuration.LmbRoots(staging).Single(),progress,cancel).GetAwaiter().GetResult();
            var exe=Path.Combine(staging,"Ultimate6.exe");
            File.Copy(Environment.ProcessPath!,exe);
            var build=$"Ultimate 6 | {offers[0].Info.Version} (Launcher {LauncherRelease.Installed.ToString(3)})\r\n"+
                $"Launcher    Ultimate6.exe\r\nSHA-256     {LauncherRelease.Hash(exe).ToLowerInvariant()}\r\n";
            File.WriteAllText(Path.Combine(staging,"BUILD.txt"),build,Encoding.UTF8);
        });
    }

#endif
    static System.Version? Managed(Configuration cfg){
        string slot=Configuration.LmbRoots(cfg.Root).Single();
        string marker=Path.Combine(slot,Edition.EngineManifest);
        if(File.Exists(Path.Combine(cfg.InstallRoot,"Updates",Edition.Manifest)))return null;
#if OFFLINE
        if(!File.Exists(marker)){
            // Only the pinned, bundled engine is eligible without an update marker.
            if(!File.Exists(Path.Combine(slot,"U6.sha256")) ||
                LauncherRelease.Hash(Path.Combine(slot,"U6.sha256"))!=Edition.BundledManifest)return null;
            return new System.Version(1,0,3);
        }
        var update=Read(File.ReadAllBytes(marker));
        if(LauncherRelease.Hash(Path.Combine(slot,"U6.sha256"))!=update.ManifestSha256)throw new InvalidDataException();
        return update.Number;
#else
        if(!File.Exists(marker) || File.Exists(Path.Combine(cfg.InstallRoot,"Updates","source.txt")))return null;
        return Read(File.ReadAllBytes(marker)).Number;
#endif
    }

    internal static async Task<Offer[]> Discover(Configuration cfg,LauncherFeed feed,CancellationToken cancel){
        if(Managed(cfg) is not {} installed)return [];
        var offers=await Find(feed,cancel);
        return offers.Length>0 && offers[0].Info.Number>installed?offers:[];
    }

    internal sealed record Staged(string Folder,EngineUpdate Info,string Manifest);

    internal static async Task<Staged> Stage(Configuration cfg,LauncherFeed feed,Offer[] offers,CancellationToken cancel){
        cancel.ThrowIfCancellationRequested();
        if(offers.Length==0 || Managed(cfg) is not {} installed || offers[0].Info.Number<=installed)
            throw new InvalidDataException();
        string slot=Configuration.LmbRoots(cfg.Root).Single();
        if((File.GetAttributes(Path.GetDirectoryName(slot)!)&FileAttributes.ReparsePoint)!=0 ||
            (File.GetAttributes(slot)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        string stage=slot+".update-"+Guid.NewGuid().ToString("N");
        try{
            var manifest=await Fetch(feed,offers,stage,_=>{},cancel);
            cancel.ThrowIfCancellationRequested();
            return new(stage,offers[0].Info,manifest);
        }catch{Discard(cfg,stage);throw;}
    }

    internal static void Discard(Configuration cfg,string stage){
        string prefix=Configuration.LmbRoots(cfg.Root).Single()+".update-";
        if(!stage.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(stage[prefix.Length..],"N",out _))
            throw new InvalidDataException();
        if(!Directory.Exists(stage))return;
        if((File.GetAttributes(Path.GetDirectoryName(stage)!)&FileAttributes.ReparsePoint)!=0 ||
            (File.GetAttributes(stage)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        Directory.Delete(stage,true);
    }

    // Installation may be requested much later. Compare against the manifest
    // held in memory from the verified archive before touching the active engine.
    static void VerifyStaged(Staged package){
        var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders=new Stack<string>();
        folders.Push(package.Folder);
        while(folders.TryPop(out var folder)){
            foreach(var path in Directory.EnumerateFileSystemEntries(folder)){
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException();
                if((attributes&FileAttributes.Directory)!=0)folders.Push(path);
                else files.Add(Path.GetRelativePath(package.Folder,path).Replace('\\','/'));
            }
        }
        if(!files.Remove(Edition.EngineManifest) || !files.Remove("U6.sha256") ||
            File.ReadAllText(Path.Combine(package.Folder,"U6.sha256"))!=package.Manifest)throw new InvalidDataException();
        foreach(var row in package.Manifest.Split('\n',StringSplitOptions.RemoveEmptyEntries)){
            string name=row[66..].TrimEnd('\r');
            if(!files.Remove(name) || !LauncherRelease.Hash(Path.Combine(package.Folder,name)).Equals(row[..64],StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(name);
        }
        if(files.Count!=0)throw new InvalidDataException();
    }

    internal static void Apply(Configuration cfg,Staged package){
        string stage=package.Folder;
        string slot=Configuration.LmbRoots(cfg.Root).Single();
        string backup=slot+".backup-"+Guid.NewGuid().ToString("N");
        if(!stage.StartsWith(slot+".update-",StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(stage)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        VerifyStaged(package);
        var info=Read(File.ReadAllBytes(Path.Combine(stage,Edition.EngineManifest)));
        if(info!=package.Info || Managed(cfg) is not {} installed || info.Number<=installed)throw new InvalidDataException();
        string build=Path.Combine(cfg.InstallRoot,"BUILD.txt");
        string text=File.ReadAllText(build);
        string updated=Regex.Replace(text,@"\AUltimate 6 \| [0-9.]+","Ultimate 6 | "+info.Version);
        string temp=build+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(temp,updated,Encoding.UTF8);
        try{
            Directory.Move(slot,backup);
            try{
                Directory.Move(stage,slot);
                File.Move(temp,build,true);
            }catch{
                if(Directory.Exists(slot))Directory.Move(slot,stage);
                Directory.Move(backup,slot);
                throw;
            }
        }finally{File.Delete(temp);}
    }
}
