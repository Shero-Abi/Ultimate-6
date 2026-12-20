#if DEBUG
using System.IO;
using System.Windows;

namespace Coast;

public partial class Shell
{
    // Use the real package as a read-only input. All game, account and mod data here are fixtures.
    internal static int VerifyLibrary(string runtime,string output) {
        string At(params string[] parts)=>Path.Combine([output,..parts]);
        void Put(string file,string contents) {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file,contents);
        }
        void Refuse(Action action,string label) {
            try {action();}
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException){return;}
            throw new InvalidOperationException(label);
        }

        if(Directory.Exists(output))throw new IOException("New test folder required");
        string home=At("installer"),legacy=At("old"),game=At("Spiel ä – 東京"),root=Path.Combine(game,"Ultimate 6");
        string link=Path.Combine(home,"library.path");
        Directory.CreateDirectory(home);
        Put(Path.Combine(game,GameLibrary.TitleFile),"fixture");
        Directory.CreateDirectory(Path.Combine(game,"data"));
        Refuse(()=>GameLibrary.Prepare(home,game,legacy),"Incomplete game accepted");
        Check(!File.Exists(link) && !Directory.Exists(root),"No writes on invalid selection");
        Directory.CreateDirectory(Path.Combine(game,"pack"));
        Refuse(()=>GameLibrary.Prepare(home,game,legacy),"Missing engine accepted");
        Check(!File.Exists(link) && !Directory.GetDirectories(game,".u6-*").Any(),"No partial setup");
        string source=Configuration.LmbRoots(home).Single(),manifest=Path.Combine(source,"U6.sha256");
        Put(Path.Combine(source,"bin","u6.exe"),"damaged");
        foreach(var entry in new[]{"bin/u6.exe","../foreign","/outside","bin/.. /other"}){
            Put(manifest,new string('0',64)+"  "+entry);
            Refuse(()=>GameLibrary.Prepare(home,game,legacy),"Invalid package accepted");
            Check(!Directory.Exists(root) && !File.Exists(link),"Broken package committed");
        }

        foreach(var entry in File.ReadLines(Path.Combine(runtime,"U6.sha256")).Select(line=>line[66..]).Append("U6.sha256")){
            string destination=Path.Combine(source,entry);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(runtime,entry),destination,true);
        }
        Put(Path.Combine(source,"bin","foreign.dll"),"not a package file");
        Put(At("old","Ultimate6","Online","identity"),"original");
        Put(At("old","larp","mods","old.asi"),"plugin");
        Put(At("old","Ultimate6","Mods","owned.json"),"fixture");

        void CheckDefaults(Configuration config) {
            Check(Configuration.ReadPreset(GameLibrary.Hd8Plus).Values.Count==135 &&
                Configuration.ReadPreset(config.CopyPreset()).Values.All(pair=>pair.Value==config[pair.Key]) &&
                config["stream_budget"]=="6000" && config["vehicle_hd_count"]=="8" &&
                config["object_detail_distance"]=="2" && config["texture_distance_all"]=="2" &&
                config["tex_lod_scale_lod"]=="4" && config["texture_streaming_quality"]=="ultra" &&
                Warmup.SelectedTier(config.LmbRoot)=="full","HD8 Plus survives disk round trip");
        }
        var c=GameLibrary.Prepare(home,game,legacy);
        c.Load();
        CheckDefaults(c);
        Check(c.Root==root && c.InstallRoot==home && c.Game==Path.Combine(game,GameLibrary.TitleFile) &&
            c.Problem()==null && !File.Exists(Path.Combine(c.LmbRoot,"bin","foreign.dll")),"Clean setup and exact game selection");
        Check(!File.Exists(Path.Combine(c.OnlineRoot,"identity")) && !File.Exists(Path.Combine(c.LocalMods,"old.asi")) &&
            CatalogFeed.Folder==c.At("cache","Catalog"),"Fresh install does not adopt external data");
        var plan=c.PlayPlan();
        var warm=c.WarmupPlan(At("check.ps1")).Plan;
        string image=LauncherRelease.Hash(c.Engine);
        if(image=="4D9E3F699839F303203B47A276C1CCA6A221D280278249D5D1C573AC86E9E136") {
            var direct=c.Plan(six:true);
            var fast=c.WarmupPlan(At("check.ps1"),"essential").Plan;
            Put(At("check.ps1"),Warmup.Script);
            using var probe=System.Diagnostics.Process.Start(warm)??throw new IOException("Warm-up probe");
            var stdout=probe.StandardOutput.ReadToEndAsync();
            var stderr=probe.StandardError.ReadToEndAsync();
            if(!probe.WaitForExit(30000)){probe.Kill(true);throw new TimeoutException("Warm-up probe");}
            Task.WaitAll(stdout,stderr);
            Check(probe.ExitCode==0,"Warm-up check mode");
            foreach(string key in new[]{"LARP_DIRECT_CONSTANTS","LARP_USER_LIST_WORDS"}) {
                string name=Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(key));
                Check(plan.Environment["U6_PLAN_"+key]=="0" && fast.Environment["U6_PLAN_"+key]=="0" &&
                    direct.Environment[key]=="0" && stdout.Result.Split('\n').Any(line=>line.TrimEnd()=="@env "+name+" MA=="),
                    "1.0.1 shader override reaches Play, SixM and warm-up: "+key);
            }
        }
        if(image=="E2C2D18E5E80E8CE5E2FF910F24A9636A2129AEAE5AB33D426CE6EAF9463A183") {
            var direct=c.Plan(six:true);
            var fast=c.WarmupPlan(At("check.ps1"),"essential").Plan;
            foreach(string key in new[]{"LARP_DIRECT_CONSTANTS","LARP_USER_LIST_WORDS"})
                Check(!plan.Environment.ContainsKey("U6_PLAN_"+key) && !direct.Environment.ContainsKey(key) &&
                    !warm.Environment.ContainsKey("U6_PLAN_"+key) && !fast.Environment.ContainsKey("U6_PLAN_"+key),
                    "1.0.2 keeps the repaired engine defaults for Play, SixM and both warm-up tiers");
        }
        string cache=Path.Combine(c.LmbRoot,"cache-v06");
        Check(plan.Environment["LARP_CACHE_DIR"]==cache && warm.Environment["LARP_CACHE_DIR"]==cache &&
            Directory.Exists(Path.Combine(cache,"pipelines")) && plan.Environment["LOCALAPPDATA"]==c.ModProfile &&
            plan.ArgumentList.Contains(root) && c.Engines.Dir==c.At("engines"),"One library for Play, warmup and downloads");
        Check(c.CheckLmb()==0,"Installed runtime checks with Unicode path");
        string current=c.At("engines","Ultimate 6"),oldSlot=c.At("engines",Configuration.LegacyFolder);
        Check(c.LmbRoot==current && c.Engines.FolderOf(EngineStore.Default)==current &&
            c.ModProfile==c.At("Mods","Ultimate 6") && !Directory.Exists(oldSlot),"Unified product folder");
        Directory.Move(current,oldSlot);
        try {
            Check(c.LmbRoot==oldSlot && c.Engines.FolderOf(EngineStore.Default)==oldSlot &&
                c.PlayPlan().WorkingDirectory==oldSlot,"Launcher-only update can still use the previous engine folder");
        } finally {Directory.Move(oldSlot,current);}
        c["frame_rate"]="30";
        c.Save();
        GameLibrary.Prepare(home,game,legacy);
        var next=GameLibrary.Current(home);
        next.Load();
        Check(next.Game==c.Game && next.Root==root && next["frame_rate"]=="30" && !File.Exists(Path.Combine(home,"launcher.ini")),
            "Relaunch restores the same library and settings");
        Directory.CreateDirectory(At("second"));
        Refuse(()=>GameLibrary.Prepare(At("second"),game,legacy),"Occupied folder overwritten");
        Check(!File.Exists(At("second","library.path")) && File.ReadAllText(c.Game)=="fixture","No cross-install writes");

        string extra=At("new game");
        Put(Path.Combine(extra,GameLibrary.TitleFile),"fixture");
        Directory.CreateDirectory(Path.Combine(extra,"data"));
        Directory.CreateDirectory(Path.Combine(extra,"pack"));
        Put(Path.Combine(home,GameLibrary.SetupFile),"launcher");
        Put(Path.Combine(home,"BUILD.txt"),"build");
        Loc.SetLocale("fr");
        var installed=GameLibrary.Prepare(home,extra,legacy,setup:true);
        installed.Load();
        CheckDefaults(installed);
        Check(installed["launcher_language"]=="fr" && installed["language"]=="en","Setup stores launcher locale separately");
        Loc.SetLocale("en");
        Check(installed.InstallRoot==installed.Root && installed.Root==Path.Combine(extra,"Ultimate 6") &&
            File.ReadAllText(installed.At("Ultimate6.exe"))=="launcher" && File.ReadAllText(installed.At("BUILD.txt"))=="build" &&
            GameLibrary.Current(installed.Root).Game==installed.Game && File.Exists(installed.Engine) &&
            File.Exists(installed.At("launcher.ini")) && !File.Exists(Path.Combine(installed.OnlineRoot,"identity")) &&
            GameLibrary.Current(home).Root==root,"Setup installs a self-contained library without imported profiles");
        string local=At("local","Ultimate 6"),localGame=At("local","files");
        Put(Path.Combine(localGame,GameLibrary.TitleFile),"fixture");
        Directory.CreateDirectory(Path.Combine(localGame,"data"));
        Directory.CreateDirectory(Path.Combine(localGame,"pack"));
        Directory.CreateDirectory(Path.Combine(local,"engines"));
        Directory.Move(source,Configuration.LmbRoots(local).Single());
        var fresh=GameLibrary.Prepare(local,localGame,legacy);
        fresh.Load();
        CheckDefaults(fresh);
        string partial=At("partial","Ultimate 6");
        string settings=Path.Combine(partial,"data","7952987A","settings.ini");
        Put(settings,"frame_rate = 30");
        Put(Path.Combine(Configuration.LmbRoots(partial).Single(),"U6.sha256"),"fixture");
        string partialGame=At("partial","game");
        Put(Path.Combine(partialGame,GameLibrary.TitleFile),"fixture");
        Directory.CreateDirectory(Path.Combine(partialGame,"data"));
        Directory.CreateDirectory(Path.Combine(partialGame,"pack"));
        var restored=GameLibrary.Prepare(partial,partialGame,legacy);
        Check(File.ReadAllText(settings)=="frame_rate = 30" && !File.Exists(restored.At("launcher.ini")),
            "Missing link and game path do not reset existing graphics settings");
        string old=At("portable","Ultimate 6"),oldGame=At("portable","files");
        Put(Path.Combine(old,"game-dir.txt"),At("disconnected drive"));
        Put(Path.Combine(old,"launcher.ini"),"engine = lmb063");
        Put(Path.Combine(oldGame,GameLibrary.TitleFile),"fixture");
        Directory.CreateDirectory(Path.Combine(oldGame,"data"));
        Directory.CreateDirectory(Path.Combine(oldGame,"pack"));
        Put(Path.Combine(old,"data","save"),"original save");
        var portable=GameLibrary.Prepare(old,oldGame,legacy);
        Check(File.ReadAllText(portable.At("launcher.ini"))=="engine = lmb063" &&
            !File.Exists(portable.At("data","7952987A","settings.ini")),"No defaults on legacy migration");
        string identity=Path.Combine(portable.OnlineRoot,"identity");
        Check(portable.Root==old && portable.Game==Path.Combine(oldGame,GameLibrary.TitleFile) && File.ReadAllText(identity)=="original" &&
            File.ReadAllText(Path.Combine(portable.LocalMods,"old.asi"))=="plugin" &&
            File.Exists(Path.Combine(portable.ModRoot,"owned.json")) && File.ReadAllText(portable.At("data","save"))=="original save",
            "Legacy sibling keeps saves, plugins and online files");
        Put(identity,"new");
        GameLibrary.Prepare(old,oldGame,legacy);
        Check(File.ReadAllText(identity)=="new" && File.ReadAllText(At("old","Ultimate6","Online","identity"))=="original",
            "No repeat import or deletion");
        var setup=new LibrarySetup(home,null);
        setup.LanguageChoice.Visibility=Visibility.Visible;
        try {
            foreach(var (locale,choose) in new[]{("es","Elegir carpeta"),("fr","Choisir un dossier"),("de","Ordner auswählen"),("en","Choose folder")}){
                setup.LanguageChoice.SelectedIndex=Array.IndexOf(Loc.Choices.Split('|'),locale);
                Check(Loc.ActiveLocale==locale && (string)setup.Choose.Content==choose,"Setup language "+locale);
                var view=setup.Page;
                view.Measure(new Size(620,double.PositiveInfinity));
                var size=new Size(620,Math.Ceiling(view.DesiredSize.Height));
                view.Arrange(new Rect(size));
                view.UpdateLayout();
                File.WriteAllBytes(At("setup-"+locale+".png"),Png(view,620,(int)size.Height));
            }
            CheckSetupHitArea(setup,Check);
        }finally{setup.Close();}
        File.WriteAllText(At("verification.txt"),"OK | invalid, missing, corrupt, unsafe, HD8 Plus (new, setup, portable), partial profile, persisted, conflict, legacy, isolation, cache, real engine check");
        return 0;
    }
}
#endif
