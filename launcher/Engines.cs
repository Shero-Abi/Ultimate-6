using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

// The engines the launcher can start. Ultimate 6 is built in. The list itself comes signed from the U6
// online service (CatalogFeed), else from this build. Each package is verified before extraction.
internal sealed record EngineEntry(string Id,string Name,string Kind,string Folder,string? Repo=null,string? Asset=null,
    string? Checksums=null,int Strip=0,string[]? Keep=null,string? Summary=null)
{
    internal bool Builtin=>Repo==null;
    internal string Owner=>Repo?.Split('/')[0]??"";
#if !OFFLINE
    internal ModEntry? Source=>Repo==null?null:new ModEntry(Repo,"Engine",Asset??"",Checksums,Strip,[new ModRule("/","/")]);
#endif
    // CON, NUL, COM1 … are Windows devices, with or without an extension.
    internal static bool Device(string name)=>Regex.IsMatch(name,@"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$",RegexOptions.IgnoreCase);
#if !OFFLINE
    // Every field is checked, nulls included. An engine from a list gets a plain lower-case folder name:
    // no dots (Windows drops a trailing one, so "x." would be "x"), no leading dot, nothing reserved.
    internal bool Valid=>Id is not null && Name is {Length:>=1 and <=24} && Kind is "u6" or "lmb" or "vodka" or "fidelity" && Folder is not null &&
        Regex.IsMatch(Id,"^[a-z0-9][a-z0-9-]{0,23}$") && (Summary?.Length??0)<=600 && Strip is >=0 and <=4 &&
        (Keep??[]).All(k=>k is not null && Regex.IsMatch(k,"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,63}$") && !k.EndsWith('.') && !Device(k)) && (Keep?.Length??0)<=32 &&
        (Builtin ? Kind=="u6" && Asset==null && Checksums==null && Folder==Configuration.BuiltinFolder
                 : Kind!="u6" && Regex.IsMatch(Folder,"^[a-z0-9][a-z0-9-]{0,39}$") && !Device(Folder) && !Folder.Contains("-saves-") && Repo is not null && Regex.IsMatch(Repo,@"^[A-Za-z0-9-]{1,39}/[A-Za-z0-9._-]{1,100}$") &&
                   ModEntry.Pattern(Asset) && (Kind=="fidelity"?Checksums==null:ModEntry.Pattern(Checksums)));
#endif
}

#if !OFFLINE
internal sealed record EngineRecord(string Id,string Tag,string Asset,string ArchiveSha256,long Size,DateTimeOffset Installed,string? Runtime);
internal sealed class EngineState
{
    public string Selected { get; set; }="u6";
    public Dictionary<string,EngineRecord> Installed { get; set; }=[];
}
internal sealed record EngineProgress(string Stage,long Done,long Total);
internal sealed record AgilitySpec(Uri Archive,string Sha256,(string Name,string Sha256,string Source)[] Files);

internal sealed partial class EngineStore(string root,string? installRoot=null)
{
    internal static readonly EngineEntry[] Embedded=LoadCatalog();
    static EngineEntry[]? catalog;
    internal static EngineEntry[] Catalog=>catalog??=Trusted(CatalogFeed.Cached("engines")?.Payload)??Embedded;
    internal static void ResetCatalog()=>catalog=null;
    // A signed list from the service replaces the built-in one only when it is complete and safe: valid
    // entries, unique IDs and folders, at most 16, and Ultimate 6 itself exactly as built in.
    internal static EngineEntry[]? Trusted(byte[]? payload) {
        if(payload==null)return null;
        try{
            var list=JsonSerializer.Deserialize<EngineEntry[]>(payload,new JsonSerializerOptions{PropertyNameCaseInsensitive=true});
            var own=Embedded.FirstOrDefault(e=>e.Builtin);
            if(list is not {Length:>=1 and <=16} || own==null)return null;
            // Accept the previous signed catalog without letting it choose a different install path.
            for(int i=0;i<list.Length;i++)
                if(list[i] is {Builtin:true,Id:"u6",Kind:"u6",Folder:Configuration.LegacyFolder} previous)
                    list[i]=previous with {Folder=own.Folder};
            if(!list.All(e=>e!=null && e.Valid))return null;
            if(list.Select(e=>e.Id).Distinct().Count()!=list.Length ||
               list.Select(e=>e.Folder.TrimEnd('.',' ').ToUpperInvariant()).Distinct().Count()!=list.Length)return null;
            var builtin=list.Where(e=>e.Builtin).ToArray();
            if(builtin is not [var u6] || u6.Id!=own.Id || u6.Kind!=own.Kind || u6.Folder!=own.Folder)return null;
            // Older signed feeds predate Fidelity. Keep its reviewed package and data paths local.
            var fidelity=Embedded.Single(e=>e.Kind=="fidelity");
            int slot=Array.FindIndex(list,e=>e.Kind=="fidelity" || e.Id==fidelity.Id || e.Folder==fidelity.Folder);
            if(slot<0)return list.Length<16?[..list,fidelity]:null;
            if(list[slot].Id!=fidelity.Id || list[slot].Kind!=fidelity.Kind || list[slot].Folder!=fidelity.Folder ||
                list[slot].Repo!=fidelity.Repo || list.Count(e=>e.Kind=="fidelity")!=1)return null;
            list[slot]=fidelity;
            return list;
        }catch(Exception ex) when(ex is not OutOfMemoryException){ return null; }
    }
    internal static bool Use(byte[]? payload) {
        if(Trusted(payload) is not {} list)return false;
        catalog=list;
        return true;
    }
    const long MaxEngine=2L<<30, MaxRuntime=64L<<20, MaxUnpacked=16L<<30;

    static EngineEntry[] LoadCatalog() {
        using var stream=typeof(EngineStore).Assembly.GetManifestResourceStream("U6.Engines.catalog.json");
        if(stream==null)return [];
        var all=JsonSerializer.Deserialize<EngineEntry[]>(stream,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??[];
        return all.Where(e=>e.Valid).ToArray();
    }
    internal static EngineEntry Default=>Catalog.First(e=>e.Builtin);
    internal static EngineEntry? Find(string? id)=>Catalog.FirstOrDefault(e=>e.Id==id);

    string PackageRoot=>installRoot??Root;
    internal string Root=>Path.GetFullPath(root);
    internal string Dir=>Path.Combine(Root,"engines");
    string StateFile=>Path.Combine(Dir,"U6-ENGINES.json");
    internal string FolderOf(EngineEntry e)=>Path.Combine(Dir,e.Builtin?Configuration.InstalledFolder(Root):e.Folder);
    internal string Exe(EngineEntry e)=>e.Kind switch{
        "u6"=>Path.Combine(FolderOf(e),"bin","u6.exe"),
        "vodka"=>Path.Combine(FolderOf(e),"vodka.exe"),
        _=>Path.Combine(FolderOf(e),"bin","larp.exe")};
    // The engine's own settings window, where it has one.
    internal string? OwnLauncher(EngineEntry e)=>e.Kind switch{
        "lmb"=>Path.Combine(FolderOf(e),"larp-launcher.exe"),
        "vodka"=>Path.Combine(FolderOf(e),"vodka-launcher.exe"),
        _=>null};

    internal EngineState Load() {
        try{
            if(File.Exists(StateFile))return JsonSerializer.Deserialize<EngineState>(File.ReadAllText(StateFile))??new();
        }catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){ }
        return new();
    }
    void Save(EngineState state) {
        Directory.CreateDirectory(Dir);
        string temp=StateFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(state,new JsonSerializerOptions{WriteIndented=true}));
        File.Move(temp,StateFile,true);
    }

    internal EngineEntry Selected {
        get=>Find(Load().Selected) is {} e && (e.Builtin || Record(e)!=null)?e:Default;
        set{ var state=Load(); state.Selected=value.Id; Save(state); }
    }
    // The saved choice even when that engine is not installed yet.
    internal EngineEntry Chosen=>Find(Load().Selected)??Default;
    internal void Choose(EngineEntry e){ var state=Load(); state.Selected=e.Id; Save(state); }

    internal EngineRecord? Record(EngineEntry e)=>e.Builtin?null:Load().Installed.GetValueOrDefault(e.Id);
    // LMB up to 0.6 starts through bin\launch.ps1; from 0.7 its own launcher starts the game (larp-launcher.exe --play)
    // and keeps every setting in lmb.toml.
    internal bool LauncherStarts(EngineEntry e)=>e.Kind=="lmb" && File.Exists(Path.Combine(FolderOf(e),"larp-launcher.exe")) &&
        !File.Exists(Path.Combine(FolderOf(e),"bin","launch.ps1"));
    internal bool IsInstalled(EngineEntry e)=>File.Exists(Exe(e)) && (e.Builtin || Record(e)!=null) && (e.Kind!="fidelity" || Missing(e)==null);

    // A short reason when an installed engine is missing a file it needs to start.
    internal string? Missing(EngineEntry e) {
        string folder=FolderOf(e);
        foreach(var rel in e.Kind switch{
            "lmb"=>new[]{@"bin\larp.exe",@"bin\D3D12\D3D12Core.dll",LauncherStarts(e)?"larp-launcher.exe":@"bin\launch.ps1"},
            "fidelity"=>FidelityRelease.Required,
            "vodka"=>new[]{"vodka.exe","vodka-launcher.exe",@"D3D12\D3D12Core.dll"},
            _=>Array.Empty<string>()})
            if(!File.Exists(Path.Combine(folder,rel)))return rel;
        return null;
    }

    // A game started from this engine's folder blocks install, update and removal.
    internal bool Running(EngineEntry e,bool gameOnly=false) {
        string folder=FolderOf(e)+Path.DirectorySeparatorChar;
        foreach(var name in gameOnly?new[]{"u6","larp","larp-znver5","vodka"}:new[]{"u6","larp","larp-znver5","vodka","vodka-launcher","larp-launcher"})
            foreach(var p in Process.GetProcessesByName(name))
                using(p){
                    try{ if(!p.HasExited && p.MainModule?.FileName is {} file && file.StartsWith(folder,StringComparison.OrdinalIgnoreCase))return true; }
                    catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException){ }
                }
        return false;
    }

    internal static ModAsset? Pick(EngineEntry e,ModInfo info)=>info.Assets.FirstOrDefault(a=>
        !a.Name.EndsWith("-dropin.zip",StringComparison.OrdinalIgnoreCase) && ModEntry.Matches(a.Name,e.Asset));
    internal static ModAsset? Sums(EngineEntry e,ModInfo info)=>info.Assets.FirstOrDefault(a=>ModEntry.Matches(a.Name,e.Checksums));

    // Leftovers of an install the launcher could not finish (closed or crashed) are removed at start.
    internal void CleanUp() {
        try{
            if(!Directory.Exists(Dir))return;
            foreach(var stale in Directory.EnumerateDirectories(Dir,".u6-install-*"))
                try{ Directory.Delete(stale,true); }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
    }

    static string Hash(string path){ using var f=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant(); }

    // Reads the Direct3D 12 Agility package VODKA pins in its own scripts\get-runtimes.ps1. The script
    // comes from the engine's release, so it may only name Microsoft's D3D12 package on nuget.org and
    // plain .dll/.txt file names: nothing can be written outside the D3D12 folder. Patterns run linearly.
    static readonly Regex AgilityBlock=new(@"(?ms)^\s*D3D12\s*=\s*@\{(.*?)^\s*\}\s*$",RegexOptions.NonBacktracking);
    static readonly Regex AgilityArchive=new(@"Archive\s*=\s*'(https://[^']+)'",RegexOptions.NonBacktracking);
    static readonly Regex AgilitySha=new(@"ArchiveSha256\s*=\s*'([0-9A-Fa-f]{64})'",RegexOptions.NonBacktracking);
    static readonly Regex AgilityFile=new(@"New-RuntimeFile\s+'([^'/\\]+)'\s+'([0-9A-Fa-f]{64})'(?:\s+'([^']+)')?",RegexOptions.NonBacktracking);
    static readonly Regex AgilityPackage=new(@"^/v3-flatcontainer/microsoft\.direct3d\.d3d12/([0-9][0-9.]{0,30})/microsoft\.direct3d\.d3d12\.\1\.nupkg$",RegexOptions.IgnoreCase);
    internal static AgilitySpec? Agility(string script) {
        if(script.Length>256*1024)return null;
        var block=AgilityBlock.Match(script);
        if(!block.Success)return null;
        string body=block.Groups[1].Value;
        var archive=AgilityArchive.Match(body);
        var sha=AgilitySha.Match(body);
        if(!archive.Success || !sha.Success || !Uri.TryCreate(archive.Groups[1].Value,UriKind.Absolute,out var uri))return null;
        var files=AgilityFile.Matches(body)
            .Select(m=>(m.Groups[1].Value,m.Groups[2].Value.ToLowerInvariant(),m.Groups[3].Success?m.Groups[3].Value:m.Groups[1].Value)).ToArray();
        if(!ModSource.AllowedRuntime(uri) || uri.Query!="" || !AgilityPackage.IsMatch(uri.AbsolutePath) || files.Length is 0 or >8 ||
           !files.All(f=>Regex.IsMatch(f.Item1,@"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,63}\.(dll|txt)$",RegexOptions.IgnoreCase) && !f.Item1.Contains("..")) ||
           !files.Any(f=>f.Item1.Equals("D3D12Core.dll",StringComparison.OrdinalIgnoreCase)))return null;
        return new AgilitySpec(uri,sha.Groups[1].Value.ToLowerInvariant(),files);
    }

    internal static void Unpack(ZipArchiveEntry entry,string path,CancellationToken cancel) {
        using var input=entry.Open();
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        var buffer=new byte[1<<16];
        long left=entry.Length;
        for(int n;(n=input.Read(buffer,0,buffer.Length))>0;){
            cancel.ThrowIfCancellationRequested();
            if((left-=n)<0)throw new ModException(Loc.Translate("Archive entry larger than declared: ")+entry.FullName);
            output.Write(buffer,0,n);
        }
    }

    // Unpacks the archive below the configured number of leading folders, refusing any path
    // that could leave the target.
    internal static void Extract(string archive,string target,int strip,IProgress<EngineProgress>? progress,CancellationToken cancel) {
        using var zip=ZipFile.OpenRead(archive);
        string root=Path.GetFullPath(target)+Path.DirectorySeparatorChar;
        int done=0,total=zip.Entries.Count;
        // A compression bomb cannot fill the drive: the declared total is capped and Unpack stops an
        // entry that grows past its declared size.
        if(zip.Entries.Sum(e=>e.Length)>MaxUnpacked)throw new ModException(Loc.Translate("The archive unpacks to more than 16 GB"));
        foreach(var entry in zip.Entries){
            cancel.ThrowIfCancellationRequested();
            done++;
            var parts=entry.FullName.Replace('\\','/').Split('/',StringSplitOptions.RemoveEmptyEntries);
            if(parts.Any(p=>p is ".." or "." || p.Contains(':')) || entry.FullName.StartsWith('/') || entry.FullName.StartsWith('\\'))
                throw new ModException(Loc.Translate("Unsafe path in archive: ")+entry.FullName);
            if(parts.Length<=strip)continue;
            string path=Path.GetFullPath(Path.Combine(root,string.Join(Path.DirectorySeparatorChar,parts[strip..])));
            if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new ModException(Loc.Translate("Unsafe path in archive: ")+entry.FullName);
            if(entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')){ Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Unpack(entry,path,cancel);
            if(done%16==0 || done==total)progress?.Report(new("extract",done,total));
        }
    }

    async Task<string> InstallAgility(string staging,ModSource source,string work,IProgress<EngineProgress>? progress,CancellationToken cancel) {
        string script=Path.Combine(staging,"scripts","get-runtimes.ps1");
        var spec=File.Exists(script)?Agility(await File.ReadAllTextAsync(script,cancel)):null;
        if(spec==null)throw new ModException("The release does not name its Direct3D 12 runtime (scripts\\get-runtimes.ps1)");
        progress?.Report(new("runtime",0,0));
        string package=Path.Combine(work,"agility.nupkg");
        await source.DownloadFile(spec.Archive,package,MaxRuntime,null,cancel,runtime:true);
        if(Hash(package)!=spec.Sha256)throw new ModException(Loc.Translate("Checksum mismatch for the Direct3D 12 runtime"));
        string folder=Path.Combine(staging,"D3D12");
        Directory.CreateDirectory(folder);
        using var zip=ZipFile.OpenRead(package);
        foreach(var (name,sha,from) in spec.Files){
            var entry=zip.GetEntry(from)??zip.Entries.FirstOrDefault(z=>z.FullName.Equals(from,StringComparison.OrdinalIgnoreCase))
                ??throw new ModException(Loc.Translate("The Direct3D 12 package has no ")+from);
            string path=Path.GetFullPath(Path.Combine(folder,name));
            if(!path.StartsWith(Path.GetFullPath(folder)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new ModException(Loc.Translate("Runtime file outside its folder: ")+name);
            entry.ExtractToFile(path,true);
            if(Hash(path)!=sha)throw new ModException(Loc.Translate("Checksum mismatch for ")+name);
        }
        return spec.Archive.Segments[^2].TrimEnd('/');
    }

    // Downloads, checks and unpacks the latest release into a private folder, then swaps it in.
    // An update carries the player's data, cache and settings over from the old folder.
    internal async Task<EngineRecord> Install(EngineEntry e,ModInfo info,ModSource source,IProgress<EngineProgress>? progress,CancellationToken cancel) {
        if(e.Builtin)throw new ModException(Loc.Translate("Ultimate 6 is installed with the launcher"));
        if(Running(e))throw new ModException(T("Quit the game first.","Bitte zuerst das Spiel beenden."));
        var asset=Pick(e,info)??throw new ModException(T("No Windows download in release ","Kein Windows-Download im Release ")+info.Tag);
        Directory.CreateDirectory(Dir);
        string work=Path.Combine(Dir,".u6-install-"+e.Id+"-"+Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try{
            string staging=Path.Combine(work,"engine");
            if(e.Kind=="fidelity"){
                if(info.Tag!=FidelityRelease.Tag || asset!=FidelityRelease.Update)throw new ModException(Loc.Translate("Fidelity · unknown release"));
                await StageFidelity(work,staging,source,progress,cancel);
                return Publish(e,new(e.Id,FidelityRelease.Tag,asset.Name,FidelityRelease.UpdateHash,FidelityRelease.Size,
                    DateTimeOffset.Now,"LarpCity 1.3.0"),staging,progress,cancel);
            }
            var sumsAsset=Sums(e,info)??throw new ModException(T("The release has no checksum file","Das Release hat keine Prüfsummendatei"));
            progress?.Report(new("checksums",0,0));
            var sums=ModInstaller.Sums(Encoding.UTF8.GetString(await source.Download(sumsAsset.Url,cancel)));
            if(!sums.TryGetValue(asset.Name,out var expected))throw new ModException(T("No published checksum for ","Keine veröffentlichte Prüfsumme für ")+asset.Name);
            string archive=Path.Combine(work,"download.zip");
            var reports=progress==null?null:new Progress<(long Done,long Total)>(p=>progress.Report(new("download",p.Done,p.Total>0?p.Total:asset.Size)));
            await source.DownloadFile(new Uri(asset.Url),archive,MaxEngine,reports,cancel);
            progress?.Report(new("verify",0,0));
            string sha=await Task.Run(()=>Hash(archive),cancel);
            if(sha!=expected)throw new ModException(T("Checksum mismatch for ","Prüfsumme stimmt nicht für ")+asset.Name);
            await Task.Run(()=>Extract(archive,staging,e.Strip,progress,cancel),cancel);
            File.Delete(archive);
            if(!File.Exists(Path.Combine(staging,Path.GetRelativePath(FolderOf(e),Exe(e)))))
                throw new ModException(T("The release does not contain ","Das Release enthält nicht ")+Path.GetFileName(Exe(e)));
            if(e.Kind=="vodka" && !File.Exists(Path.Combine(staging,"vodka-launcher.exe")))
                throw new ModException(Loc.Translate("Missing vodka-launcher.exe"));
            if(e.Kind=="lmb" && info.Tag=="v0.7.0-hotfix2"){
                using var version=JsonDocument.Parse(File.ReadAllText(Path.Combine(staging,"bin","version.json")));
                if(version.RootElement.GetProperty("version").GetString()!="0.7.0-hotfix2" ||
                    !File.Exists(Path.Combine(staging,"larp-launcher.exe")) || !File.Exists(Path.Combine(staging,"bin","larp-znver5.exe")))
                    throw new ModException("LMB Hotfix 2 · "+T("Incomplete package","Unvollständiges Paket"));
            }
            string? runtime=null;
            if(e.Kind=="vodka"){
                runtime=await InstallAgility(staging,source,work,progress,cancel);
                // Portable: settings, saves and shader cache stay inside the engine folder.
                File.WriteAllText(Path.Combine(staging,"vodka-portable.txt"),"");
                Directory.CreateDirectory(Path.Combine(staging,"data"));
                Directory.CreateDirectory(Path.Combine(staging,"cache"));
            }
            return Publish(e,new(e.Id,info.Tag??"",asset.Name,sha,asset.Size,DateTimeOffset.Now,runtime),staging,progress,cancel);
        }finally{
            try{ if(Directory.Exists(work))Directory.Delete(work,true); }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
        }
    }

    EngineRecord Publish(EngineEntry e,EngineRecord record,string staging,IProgress<EngineProgress>? progress,CancellationToken cancel) {
        cancel.ThrowIfCancellationRequested();
        if(Running(e))throw new ModException(T("Quit the game first.","Bitte zuerst das Spiel beenden."));
        var state=Load();
        if(e.Kind=="fidelity" && Directory.Exists(FolderOf(e)) && !state.Installed.ContainsKey(e.Id) &&
            Directory.EnumerateFileSystemEntries(FolderOf(e)).Any())
            throw new ModException(T("Fidelity folder already in use.","Der Fidelity-Ordner ist bereits belegt."));
        state.Installed[e.Id]=record;
        progress?.Report(new("swap",0,0));
        Swap(e,staging,()=>Save(state));
        return record;
    }

    // Puts the staged folder in place. The old folder only goes once the new one is live; the
    // player's files move across and move back if anything fails.
    void Swap(EngineEntry e,string staging,Action register) {
        string target=FolderOf(e);
        if(!Directory.Exists(target)){
            Directory.Move(staging,target);
            try{register();}catch{Directory.Move(target,staging);throw;}
            return;
        }
        string old=target+".u6-old-"+DateTime.Now.ToString("yyyyMMddHHmmss");
        Directory.Move(target,old);
        var moved=new List<string>();
        try{
            foreach(var keep in (e.Keep??[]).Concat(e.Kind=="fidelity"?new[]{@"bin\controls.ini"}:e.Kind=="lmb"?new[]{"cache","cache-v07","cache-v070","mods"}:Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase)){
                string from=Path.Combine(old,keep),to=Path.Combine(staging,keep);
                if(File.Exists(from)){ if(File.Exists(to))File.Delete(to); File.Move(from,to); moved.Add(keep); }
                else if(Directory.Exists(from)){ if(Directory.Exists(to))Directory.Delete(to,true); Directory.Move(from,to); moved.Add(keep); }
            }
            Directory.Move(staging,target);
            try{register();}catch{Directory.Move(target,staging);throw;}
        }catch{
            foreach(var keep in moved){
                string from=Path.Combine(staging,keep),to=Path.Combine(old,keep);
                try{ if(File.Exists(from))File.Move(from,to); else if(Directory.Exists(from))Directory.Move(from,to); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
            }
            if(!Directory.Exists(target))Directory.Move(old,target);
            throw;
        }
        try{ Directory.Delete(old,true); }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
    }

    // Removes an engine the launcher installed. Saves are never deleted: a non-empty data folder
    // moves next to the engines as "<folder>-saves-<date>". Returns that folder, if any.
    internal string? Remove(EngineEntry e) {
        if(e.Builtin)throw new ModException(Loc.Translate("Ultimate 6 cannot be removed here"));
        var state=Load();
        if(!state.Installed.ContainsKey(e.Id))return null;
        if(Running(e))throw new ModException(T("Quit the game first.","Bitte zuerst das Spiel beenden."));
        string folder=FolderOf(e);
        string? saves=null;
        if(Directory.Exists(folder)){
            string data=Path.Combine(folder,"data");
            if(Directory.Exists(data) && Directory.EnumerateFiles(data,"*",SearchOption.AllDirectories).Any()){
                saves=Path.Combine(Dir,e.Folder+"-saves-"+DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.Move(data,saves);
            }
            Directory.Delete(folder,true);
        }
        state.Installed.Remove(e.Id);
        if(state.Selected==e.Id)state.Selected=Default.Id;
        Save(state);
        return saves;
    }
}

#else
// This build cannot select or install a third-party runtime.
internal sealed class EngineStore(string root)
{
    internal static readonly EngineEntry Default=new("u6","Ultimate 6","u6",Configuration.BuiltinFolder);
    internal static readonly EngineEntry[] Catalog=[Default];
    internal static EngineEntry? Find(string? id)=>id==Default.Id?Default:null;
    internal EngineEntry Chosen=>Default;
    internal void Choose(EngineEntry entry){
        if(entry!=Default)throw new InvalidOperationException();
    }
    internal string FolderOf(EngineEntry entry)=>Configuration.LmbRoots(root).Single();
    internal string Exe(EngineEntry entry)=>Path.Combine(FolderOf(entry),"bin","u6.exe");
    internal bool IsInstalled(EngineEntry entry)=>entry==Default && File.Exists(Exe(entry));
    internal bool LauncherStarts(EngineEntry entry)=>false;
    internal string? Missing(EngineEntry entry)=>IsInstalled(entry)?null:"u6.exe";
}

#endif
sealed partial class Configuration
{
    // The engine single player starts. Null or Ultimate 6 keeps the U6 path; SixM always uses U6.
    internal EngineEntry? Runtime;
    EngineStore? engines;
#if OFFLINE
    internal EngineStore Engines=>engines??=new EngineStore(Root);
#else
    internal EngineStore Engines=>engines??=new EngineStore(Root,InstallRoot);
#endif
    internal bool External=>Runtime is {Builtin:false};
    string GameFolder=>File.ReadLines(At("game-dir.txt")).FirstOrDefault()?.Trim()??"";

    string? RuntimeProblem() {
        var e=Runtime!;
        if(!Engines.IsInstalled(e))return e.Name+T(" is not installed."," ist nicht installiert.");
        if(Engines.Missing(e) is string missing)return e.Name+T(" is incomplete · "," ist unvollständig · ")+missing;
        try{
            if(!Path.IsPathFullyQualified(Game) || !File.Exists(Game))return T("Check the game folder · game-dir.txt","Spielordner prüfen · game-dir.txt");
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
            return T("Check the game folder · game-dir.txt","Spielordner prüfen · game-dir.txt");
        }
        return null;
    }

    internal static ProcessStartInfo EngineProcess(string file,string folder) {
        var plan=new ProcessStartInfo(file){UseShellExecute=false,WorkingDirectory=folder};
        CleanEnvironment(plan);
        return plan;
    }

    static void CleanEnvironment(ProcessStartInfo plan) {
        plan.Environment["LOCALAPPDATA"]=Path.Combine(plan.WorkingDirectory,"data","Local");
        foreach(var k in plan.Environment.Keys.Where(k=>new[]{"LARP_","LMB_","VODKA_","U6_","SIXM_"}.Any(prefix=>k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))).ToArray())
            plan.Environment.Remove(k);
    }

#if !OFFLINE
    // Each engine starts the way its own documentation describes.
    ProcessStartInfo RuntimePlan() {
        var e=Runtime!;
        string folder=Engines.FolderOf(e);
        if(e.Kind=="fidelity")return Native!.FidelityPlan(Game);
        if(e.Kind=="lmb"){
            // LMB reads the game folder from game-dir.txt beside its bin folder: keep it on the launcher's.
            string gameFile=Path.Combine(folder,"game-dir.txt");
            string wanted=GameFolder;
            if(!File.Exists(gameFile) || File.ReadLines(gameFile).FirstOrDefault()?.Trim()!=wanted)File.WriteAllText(gameFile,wanted+Environment.NewLine,System.Text.Encoding.UTF8);
            if(Engines.LauncherStarts(e)){
                // LMB 0.7: its launcher starts the game itself with the settings from lmb.toml (README "CLI shortcuts").
                var own=new ProcessStartInfo(Path.Combine(folder,"larp-launcher.exe")){WorkingDirectory=folder,UseShellExecute=false,
                    RedirectStandardOutput=true,RedirectStandardError=true};
                CleanEnvironment(own);
                if(this["@graphics.frame_generation"]=="off")DisableExternalGeneration(own);
                own.ArgumentList.Add("--play");
                return own;
            }
            var plan=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe")){
                WorkingDirectory=folder,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            CleanEnvironment(plan);
            foreach(var arg in new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",Path.Combine(folder,"bin","launch.ps1")})
                plan.ArgumentList.Add(arg);
            if(this["lmb_official_profile"]!="auto"){ plan.ArgumentList.Add("-Profile"); plan.ArgumentList.Add(this["lmb_official_profile"]); }
            if(this["lmb_official_intro"]=="1")plan.ArgumentList.Add("-Intro");
            return plan;
        }
        var run=EngineProcess(Engines.OwnLauncher(e)!,folder);
        if(e.Kind=="vodka" && this["@ini.frame_generation"]=="off")DisableExternalGeneration(run);
        run.RedirectStandardOutput=run.RedirectStandardError=true;
        run.ArgumentList.Add("--play");
        return run;
    }

    // External launchers own their TOML or INI. Also set the shared runtime switches,
    // without injecting U6-specific generator names into a third-party engine.
    static void DisableExternalGeneration(ProcessStartInfo plan){
        // Frame Warp is independent camera reprojection. Leave it to the native settings.
        foreach(var name in new[]{"FRAME_GENERATION","XESS_FG"})
            plan.Environment["LARP_"+name]="off";
        plan.Environment["LARP_MFG_UNLOCKER"]="0";
    }
#endif

}
