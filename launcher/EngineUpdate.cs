using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

internal sealed record EngineUpdate(string Version,string Sha256,int Parts,string Signature)
{
    internal sealed record Offer(EngineUpdate Info,LauncherFeed.Mirror Mirror,Uri Folder);
    internal System.Version Number=>new(Version);
    internal string Part(int i)=>$"Ultimate6-Engine-{Version}.zip.{i:000}";

    internal static EngineUpdate Read(byte[] data){
        var info=JsonSerializer.Deserialize<EngineUpdate>(data)??throw new InvalidDataException();
        if(!System.Version.TryParse(info.Version,out var v) || v.Build<0 || v.Revision>=0 ||
            v.ToString(3)!=info.Version || info.Parts is <1 or >8 || info.Sha256?.Length!=64 ||
            !info.Sha256.All(char.IsAsciiHexDigit) || string.IsNullOrEmpty(info.Signature))throw new InvalidDataException();
        using var key=CngKey.Import(Convert.FromBase64String(LauncherRelease.Publisher),CngKeyBlobFormat.EccPublicBlob);
        using var verifier=new ECDsaCng(key);
        var message=Encoding.UTF8.GetBytes($"Ultimate6-Engine-win-x64\n{info.Version}\n{info.Sha256}\n{info.Parts}");
        if(!verifier.VerifyData(message,Convert.FromBase64String(info.Signature),HashAlgorithmName.SHA256))
            throw new InvalidDataException();
        return info;
    }

    static async Task<Offer?> Probe(LauncherFeed feed,LauncherFeed.Mirror mirror,CancellationToken cancel){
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
                if(!names.Contains("engine.json"))continue;
                var folder=new Uri(mirror.Downloads,tag+"/");
                using var buffer=new MemoryStream();
                await feed.Download(new Uri(folder,"engine.json"),mirror,buffer,16384,timeout.Token);
                var info=Read(buffer.ToArray());
                if(Enumerable.Range(1,info.Parts).All(i=>names.Contains(info.Part(i))) &&
                    (latest==null || latest.Info.Number<info.Number))latest=new(info,mirror,folder);
            }
            return latest;
        }catch(Exception) when(!cancel.IsCancellationRequested){return null;}
    }

    internal static async Task<Offer[]> Find(LauncherFeed feed,CancellationToken cancel){
        var found=await Task.WhenAll(Probe(feed,LauncherFeed.GitHub,cancel),Probe(feed,LauncherFeed.GtaHub,cancel));
        var all=found.OfType<Offer>().OrderByDescending(o=>o.Info.Number).ToArray();
        if(all.Length==0)return [];
        var newest=all.Where(o=>o.Info.Number==all[0].Info.Number).ToArray();
        if(newest.Any(o=>o.Info.Sha256!=all[0].Info.Sha256 || o.Info.Parts!=all[0].Info.Parts))
            throw new InvalidDataException("Conflicting engine releases.");
        return newest;
    }

    internal static async Task Fetch(LauncherFeed feed,Offer[] offers,string destination,Action<string> progress,CancellationToken cancel){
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
                            progress($"Ultimate 6 {info.Version} · Download {i}/{info.Parts}");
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
            Extract(archive,destination,info,cancel);
        }finally{File.Delete(archive);}
    }

    internal static void Extract(string archive,string destination,EngineUpdate info,CancellationToken cancel){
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
        File.WriteAllBytes(Path.Combine(destination,"engine.json"),JsonSerializer.SerializeToUtf8Bytes(info));
    }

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

    internal static async Task<string?> Stage(Configuration cfg,CancellationToken cancel){
        string slot=Configuration.LmbRoots(cfg.Root).Single(),marker=Path.Combine(slot,"engine.json");
        if(!File.Exists(marker) || File.Exists(Path.Combine(cfg.InstallRoot,"Updates","source.txt")) ||
            File.Exists(Path.Combine(cfg.InstallRoot,"Updates","launcher.json")))return null;
        var installed=Read(File.ReadAllBytes(marker));
        var feed=new LauncherFeed(cfg.InstallRoot);
        var offers=await Find(feed,cancel);
        if(offers.Length==0 || offers[0].Info.Number<=installed.Number)return null;
        if((File.GetAttributes(Path.GetDirectoryName(slot)!)&FileAttributes.ReparsePoint)!=0 ||
            (File.GetAttributes(slot)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        string stage=slot+".update-"+Guid.NewGuid().ToString("N");
        try{
            await Fetch(feed,offers,stage,_=>{},cancel);
            cancel.ThrowIfCancellationRequested();
            return stage;
        }catch{if(Directory.Exists(stage))Directory.Delete(stage,true);throw;}
    }

    internal static void Apply(Configuration cfg,string stage){
        string slot=Configuration.LmbRoots(cfg.Root).Single();
        string backup=slot+".backup-"+Guid.NewGuid().ToString("N");
        if(!stage.StartsWith(slot+".update-",StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(stage)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        var info=Read(File.ReadAllBytes(Path.Combine(stage,"engine.json")));
        if(info.Number<=Read(File.ReadAllBytes(Path.Combine(slot,"engine.json"))).Number)throw new InvalidDataException();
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
