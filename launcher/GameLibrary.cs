using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Windows;
using static Coast.Loc;

namespace Coast;

// The updater stays next to the executable. Every mutable game path comes from one library.
// An existing portable build can be its own library, including the legacy sibling layout.
internal static class GameLibrary
{
    internal const string TitleFile="game_scarlett_master.exe";
    internal const string SetupFile="Ultimate6-Setup.exe";
    internal static bool IsSetup=>SetupFile.Equals(Path.GetFileName(Environment.ProcessPath),StringComparison.OrdinalIgnoreCase);
    internal const string Single=@"Local\Ultimate6-Coast-Launcher";
#if OFFLINE
    internal const string Name="Ultimate 6 Offline";
#else
    internal const string Name="Ultimate 6";
#endif
    const string Link="library.path",GameFile="game-dir.txt";
    static string Full(string path)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    static bool Same(string a,string b)=>Full(a).Equals(Full(b),StringComparison.OrdinalIgnoreCase);
    static string Read(string path)=>File.ReadLines(path).FirstOrDefault()?.Trim()??"";
    internal static bool Local(string path)=>Path.IsPathFullyQualified(path) && !Path.GetFullPath(path).StartsWith(@"\\") &&
        new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Network;
    internal static bool Valid(string game)=>Local(game) && File.Exists(Path.Combine(game,TitleFile)) &&
        Directory.Exists(Path.Combine(game,"data")) && Directory.Exists(Path.Combine(game,"pack"));

    // Windows PowerShell reads unmarked files in the system code page. Keep Unicode paths intact.
    static void Write(string file,string path) {
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            File.WriteAllText(temp,path+Environment.NewLine,Encoding.UTF8);
            File.Move(temp,file,true);
        } finally {File.Delete(temp);}
    }

    static Configuration Bind(string home,string root) {
#if !OFFLINE
        CatalogFeed.Folder=Path.Combine(root,"cache","Catalog");
#endif
        return new Configuration(root,home);
    }

    // --check and --launch do not show setup, provision files or import another user's data.
    internal static Configuration Current(string install) {
        string home=Full(install),link=Path.Combine(home,Link);
        string root=File.Exists(link)?Read(link):".";
        if(root==".")root=home;
        else if(!Local(root) || !Path.GetFileName(root).Equals(Name,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(T("Invalid Ultimate 6 library path.","Ungültiger Ultimate 6-Ordner."));
#if OFFLINE
        if(!Local(root))throw new InvalidDataException(T("Choose a local folder.","Bitte einen lokalen Ordner wählen."));
#endif
        if(!Directory.Exists(root))throw new DirectoryNotFoundException(
            T("Reconnect the drive containing your Ultimate 6 library.","Bitte das Laufwerk mit deinem Ultimate 6-Ordner wieder verbinden.")+"\n"+root);
        Regular(root);
        return Bind(home,Full(root));
    }

    internal static Configuration? Open(string install) {
        SetLocale("en");
        var config=IsSetup?new Configuration(Full(install)):Current(install);
        if(!IsSetup){
            try{
                var ini=new Ini(config.At("launcher.ini"));
                ini.Read();
                SetLocale(ini.Get("launcher_language"));
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException or DecoderFallbackException){
                // The normal configuration loader reports malformed settings and offers a reload.
            }
        }
        string game=!IsSetup && File.Exists(config.At(GameFile))?Read(config.At(GameFile)):"";
        if(Valid(game) && File.Exists(Path.Combine(config.InstallRoot,Link)))return config;
        var app=Application.Current;
        var mode=app.ShutdownMode;
        app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        try {
            var dialog=new LibrarySetup(config.InstallRoot,Valid(game)?game:null);
            return dialog.ShowDialog()==true?dialog.Result:null;
        }finally {app.ShutdownMode=mode;}
    }

    // HD8 Plus, 1440p. Use the same versioned schema and validation as Presets > Inject.
    internal const string Hd8Plus="U6-P1-DYcMub2DS9MBAwABAAMAAAAABAEEAQMDAAsAAAACAAABAAEDAwMAAwAAAwEAAgAAAAEABAIDBAIDAgAAAQYAAAQEAAMDBAQBBAAAAQMCBAAAAQIBAQEDAwICAgEDAAIGAAAABAAAAwYGBgYFBQUFAAAGBAQFBAAAAgMAAQcDBAECAgEBAwMDAwIDAwMEAAACP-RKzSxU8cs";

    static void InitializeProfile(Configuration config) {
        config.Load();
        if(!config.HasSavedProfile)config.InjectPreset(Configuration.ReadPreset(Hd8Plus));
    }

    internal static Configuration Prepare(string install,string selected,string legacy,bool setup=false,Action<string>? provision=null) {
        if(!Valid(selected))throw new InvalidDataException(TitleFile);
        var config=setup?new Configuration(Full(install)):Current(install);
        string game=Full(selected),home=config.InstallRoot,link=Path.Combine(home,Link);
        string location=config.At(GameFile);
        bool assigned=!setup && File.Exists(link);
        bool existing=!setup && !assigned && File.Exists(location) &&
            (Valid(Read(location)) || File.Exists(config.At("launcher.ini")));
        string child=Path.Combine(game,Name);
        if(setup || !assigned && !existing && !Same(home,child) && !Same(home,Path.Combine(game,"..",Name))){
            // Do not turn another build, a junction or any pre-existing game content into an install target.
            if(Directory.Exists(child) || File.Exists(child))
                throw new IOException(T("This folder already exists. Open its launcher or choose a different game folder.",
                    "Dieser Ordner existiert bereits. Öffne den zugehörigen Launcher oder wähle einen anderen Spielordner.")+"\n"+child);
            string staging=Path.Combine(game,".u6-setup-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try {
                var ready=new Configuration(staging);
                if(provision==null)CopyEngine(home,staging);
                else provision(staging);
                Layout(ready,null);
                InitializeProfile(ready);
                // A pre-existing launcher.ini would suppress the first graphics preset.
                // Persist the language only after applying it, still in private staging.
                if(setup && ActiveLocale!="en"){
                    var language=new Ini(ready.At("launcher.ini"));
                    language.Read();
                    language.Set("launcher_language",ActiveLocale);
                    Write(language.Path,language.Content.TrimEnd('\r','\n'));
                }
                Write(ready.At(GameFile),game);
                if(setup){
                    // The distribution contains no profiles, tokens, game paths or downloaded mods.
                    if(provision==null){
#if !OFFLINE
                        string marker=Path.Combine(Configuration.LmbRoots(home).Single(),"engine.json");
                        if(File.Exists(marker)){
                            Regular(marker);
                            var data=File.ReadAllBytes(marker);
                            EngineUpdate.Read(data);
                            File.WriteAllBytes(Path.Combine(Configuration.LmbRoots(staging).Single(),"engine.json"),data);
                        }
#endif
                        File.Copy(Path.Combine(home,SetupFile),ready.At("Ultimate6.exe"));
                        File.Copy(Path.Combine(home,"BUILD.txt"),ready.At("BUILD.txt"));
                    }
                    Write(ready.At(Link),".");
                    Directory.Move(staging,child);
                    return Bind(child,child);
                }
                Directory.Move(staging,child);
                try {Write(link,child);}
                catch {Directory.Move(child,staging);throw;}
                return Bind(home,child);
            } finally {if(Directory.Exists(staging))Directory.Delete(staging,true);}
        }

        // Re-selecting moved game files keeps this library's saves, mods and online identity.
        if(!assigned){
            if(!existing && !File.Exists(Path.Combine(Configuration.LmbRoots(home).Single(),"U6.sha256")))
                throw new FileNotFoundException(T("Extract the complete build with its engine folder.",
                    "Entpacke den vollständigen Build mit dem Engine-Ordner."));
            Layout(config,existing?legacy:null);
            // An unlinked portable installation can already contain user settings.
            if(!existing && !File.Exists(location))InitializeProfile(config);
            Write(link,".");
        }
        if(!File.Exists(location) || Read(location)!=game)Write(location,game);
        return config;
    }

    static void Regular(string path) {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(T("Linked folder or file found","Verknüpfter Ordner oder Datei gefunden")+"\n"+path);
    }

    // Copy only the files of the shipped runtime. Neither the game nor the launcher's profiles,
    // extra DLLs, logs, caches or saved credentials are ever copied into a fresh library.
    static void CopyEngine(string home,string target) {
        string from=Configuration.LmbRoots(home).Single(),to=Configuration.LmbRoots(target).Single();
        string manifest=Path.Combine(from,"U6.sha256");
        if(!File.Exists(manifest))throw new FileNotFoundException(T("The U6 engine is missing. Extract the complete build.",
            "Die U6-Engine fehlt. Entpacke den vollständigen Build."));
        Regular(Path.Combine(home,"engines"));
        Regular(from);
        Regular(manifest);
        Directory.CreateDirectory(to);
        string copy=Path.Combine(to,"U6.sha256");
        File.Copy(manifest,copy);
#if OFFLINE
        OfflineManifest(to);
#endif
        foreach(string line in File.ReadLines(copy)){
            if(line.Length<=66 || line[64..66]!="  " || !line[..64].All(Uri.IsHexDigit))
                throw new InvalidDataException("U6.sha256");
            string relative=line[66..];
            string source=from;
            foreach(string part in relative.Split('/')){
                if(part.Length==0 || part.TrimEnd(' ','.')!=part || part.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || EngineEntry.Device(part))
                    throw new InvalidDataException("U6.sha256");
                source=Path.Combine(source,part);
                Regular(source);
            }
            string destination=Path.Combine(to,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source,destination);
            using var stream=File.OpenRead(destination);
            if(!Convert.ToHexString(SHA256.HashData(stream)).Equals(line[..64],StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(T("Engine checksum mismatch","Prüfsumme der Engine stimmt nicht")+"\n"+relative);
        }
        foreach(string file in new[]{"u6.exe","launch.ps1"})
            if(!File.Exists(Path.Combine(to,"bin",file)))throw new InvalidDataException("U6.sha256 · "+file);
    }

    static void Layout(Configuration config,string? legacy) {
#if !OFFLINE
        string? From(params string[] parts)=>string.IsNullOrEmpty(legacy)?null:Path.Combine([legacy,..parts]);
#endif
        foreach(string path in new[]{config.At("cache"),config.ModRoot,config.ModProfile,Path.Combine(config.ModProfile,"larp"),
            config.OnlineRoot,config.At("engines"),Configuration.LmbRoots(config.Root).Single()})
            if(Directory.Exists(path))Regular(path);
        Directory.CreateDirectory(config.At("cache"));
        Directory.CreateDirectory(config.At("logs"));
        Directory.CreateDirectory(config.At("data"));
        Directory.CreateDirectory(config.ProfileDir);
#if !OFFLINE
        CopyOnce(From("Ultimate6","Catalog"),config.At("cache","Catalog"));
        CopyOnce(From("Ultimate6","Engines","cache"),config.At("cache","Engines"));
        CopyOnce(From("Ultimate6","Mods"),config.ModRoot);
        CopyOnce(From("larp","mods"),config.LocalMods);
        CopyOnce(From("larp","mods-data"),Path.Combine(config.ModProfile,"larp","mods-data"));
        CopyOnce(From("Ultimate6","Online"),config.OnlineRoot);
        Directory.CreateDirectory(config.At("Mods","packages"));
#else
        Directory.CreateDirectory(config.ModProfile);
#endif
        Directory.CreateDirectory(Path.Combine(Configuration.LmbRoots(config.Root).Single(),"cache-v06","pipelines"));
    }

#if OFFLINE
    // Trust the initial offline manifest or a publisher-signed offline engine update.
    static string[] OfflineManifest(string folder) {
        string path=Path.Combine(folder,"U6.sha256");
        Regular(path);
        var data=File.ReadAllBytes(path);
        var expected=typeof(GameLibrary).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute),false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(x=>x.Key=="OfflineManifestSha256").Value;
        string marker=Path.Combine(folder,Edition.EngineManifest);
        if(File.Exists(marker)){
            Regular(marker);
            expected=EngineUpdate.Read(File.ReadAllBytes(marker)).ManifestSha256;
        }
        if(!Convert.ToHexString(SHA256.HashData(data)).Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(T("Use the matching Ultimate 6 Offline engine.","Bitte die passende Ultimate 6 Offline-Engine verwenden."));
        return Encoding.ASCII.GetString(data).Split('\n',StringSplitOptions.RemoveEmptyEntries);
    }

    // Recheck the executable and every startup script before Play and warm-up.
    internal static void VerifyOfflineEngine(string folder){
        Regular(Path.GetDirectoryName(folder)!);
        Regular(folder);
        Regular(Path.Combine(folder,"bin"));
        foreach(var line in OfflineManifest(folder)){
            string relative=line[66..];
            if(relative!="bin/u6.exe" && !relative.EndsWith(".ps1",StringComparison.OrdinalIgnoreCase))continue;
            string file=Path.Combine(folder,relative);
            Regular(file);
            using var input=File.OpenRead(file);
            if(!Convert.ToHexString(SHA256.HashData(input)).Equals(line[..64],StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(T("Offline engine checksum mismatch","Prüfsumme der Offline-Engine stimmt nicht")+" · "+relative);
        }
    }
#else
    // Migrate an existing installation once, without merging, consuming or deleting originals.
    // Stage under a private ACL before writing any host keys or account data.
    static void CopyOnce(string? source,string target) {
        if(Directory.Exists(target)){Regular(target);return;}
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string staging=target+".import-"+Guid.NewGuid().ToString("N");
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        using var identity=WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        new DirectoryInfo(staging).Create(acl);
        try {
            if(Directory.Exists(source))CopyTree(source,staging);
            Directory.Move(staging,target);
        } finally {if(Directory.Exists(staging))Directory.Delete(staging,true);}
    }

    static void CopyTree(string source,string target) {
        Regular(source);
        foreach(string path in Directory.EnumerateFileSystemEntries(source)){
            Regular(path);
            string copy=Path.Combine(target,Path.GetFileName(path));
            if(Directory.Exists(path)){
                Directory.CreateDirectory(copy);
                CopyTree(path,copy);
            }else{
                using var input=File.OpenRead(path);
                using var output=new FileStream(copy,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                input.CopyTo(output);
            }
        }
    }
#endif
}
