#if DEBUG
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Coast;

internal partial class OnlineWindow
{
    internal void CheckLobbyPreview(Action capture)
    {
        bool old=verified;
        string previous=Status.Text;
        try {
            verified=true;
            Status.Text=PackageState();
            Refresh();
            capture();
            if(!Connected || !SixHost.IsEnabled || PackageDetails.Visibility!=Visibility.Visible || SixHelp.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("Public lobby controls");
        } finally {verified=old;Status.Text=previous;Refresh();}
    }

    internal void CheckProgress(Action capture)
    {
        var test=Run(ct=>{
            LaunchProgress(1);
            Status.Text=Loc.T("Checking game and invitation …","Spiel und Einladung werden geprüft …");
            return Task.Delay(Timeout.Infinite,ct);
        });
        capture();
        SixCancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var deadline=DateTime.UtcNow.AddSeconds(3);
        while(!test.IsCompleted && DateTime.UtcNow<deadline)Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.Background);
        if(Connecting.Visibility!=Visibility.Collapsed || !Pages.IsEnabled)
            throw new InvalidOperationException("Cancel failed to restore page");
    }
}

public partial class Shell
{
    static string FixtureEngine(Configuration config) {
        var root=config.At("engines",Configuration.LmbFolder("lmb063"));
        Directory.CreateDirectory(Path.Combine(root,"bin"));
        File.WriteAllText(Path.Combine(root,"bin","launch.ps1"),"fixture");
        File.WriteAllText(Path.Combine(root,"U6.sha256"),"fixture");
        return Path.Combine(root,"bin","u6.exe");
    }
    internal static int VerifyLmbQuick(string runtime,string output) {
        // Only use fresh fixtures. The real engine path is an input for the six INIs.
        var c=new Configuration(Path.Combine(output,"quick-"+Guid.NewGuid().ToString("N")));
        var slot=Path.Combine(c.Root,"engines",Configuration.LmbFolder("lmb063"));
        var dest=Path.Combine(slot,"bin","presets","launcher");
        Directory.CreateDirectory(dest);
        foreach(var file in Directory.GetFiles(Path.Combine(runtime,"bin","presets","launcher"),"*.ini"))
            File.Copy(file,Path.Combine(dest,Path.GetFileName(file)));
        File.Copy(Path.Combine(runtime,"bin","settings-template.ini"),Path.Combine(slot,"bin","settings-template.ini"));
        Directory.CreateDirectory(c.At("data","7952987A"));
        File.WriteAllText(c.At("launcher.ini"),"engine = lmb063\nlmb_hud = compact\n");
        var settings=c.At("data","7952987A","settings.ini");
        File.WriteAllText(settings,"[picture]\nframe_generator = fsr\nframe_generation = 2x\nlanguage = de\n; preserve this\n[untested]\n[layer]\n");
        File.WriteAllText(c.At("game-dir.txt"),c.Root);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        File.WriteAllText(Path.Combine(slot,"bin","u6.exe"),"fixture");
        File.WriteAllText(Path.Combine(slot,"bin","launch.ps1"),"fixture");
        File.WriteAllText(Path.Combine(slot,"U6.sha256"),"fixture");
        var sh=new Shell(c);
        void Pick(string key,string value) {
            var i=sh.rows.FindIndex(r=>r.Setting.Key==key);
            Check(i>=0,"Missing Quick Start row "+key);
            sh.Select(i);
            sh.Choose(Array.FindIndex(sh.rows[i].Options,o=>o.Value==value));
            Check(c[key]==value,"Selection "+key+" "+value);
        }
        Pick("lmb_profile","PS5 Pro");
        Check(c["upscaler"]=="off" && c["bvh_quality"]=="ultra" && c["frame_generation"]=="off","PS5 Pro values");
        Check(!sh.rows.Any(r=>r.Setting.Key=="frame_generator"),"Generator hidden after profile disables FG");
        Pick("frame_generation","2x");
        Pick("frame_generator","skodar");
        Check(!File.ReadAllText(settings).Contains("skodar"),"No early writes");
        Pick("frame_generation","off");
        Check(!sh.rows.Any(r=>r.Setting.Key=="frame_generator") &&
            c.PlayPlan().Environment["U6_PLAN_LARP_FRAME_GENERATION"]=="off","Skodar stopped and hidden");
        sh.ResetPage(sh,new RoutedEventArgs());
        Check(c["frame_generator"]==Catalog.Keys["frame_generator"].Initial,"Quick reset clears hidden generator");
        Pick("frame_generation","2x");
        Pick("frame_generator","u6-hybrid");
        Check(c["frame_generation"]=="2x" && c["upscaler"]=="dlss-rr","Hybrid restores RR and generated frames");
        Check(!File.ReadAllText(settings).Contains("u6-hybrid"),"No early hybrid writes");
        sh.Undo(sh,new RoutedEventArgs());
        Check(c.Count==0 && c["frame_generator"]=="fsr","Undo draft profile");
        sh.CheckXboxProfiles(output);
        sh.CheckInternalResolution(output);
        foreach(var name in new[]{"High End PC","XSX","Default","Series S","Low-End (6 GB)","PS5 Pro"}) {
            Pick("lmb_profile",name);
            Check(c["console"]==(name is "Series S" or "Low-End (6 GB)"?"series-s":"series-x"),"Console "+name);
            if(name=="High End PC")Check(c["bvh_quality"]=="ultra+" && c["resolution"]=="3840x2160","High End PC values");
            if(name=="Low-End (6 GB)")Check(c["frame_generation"]=="off" && c["frame_rate"]=="30","Low end values");
            Pick("frame_generation","2x");
            Pick("frame_generator",name=="High End PC"?"fsr":"skodar");
            Check(c["frame_generation"]=="2x","Generator respects 2x");
            c.Save();
            var plan=c.PlayPlan();
            if(Configuration.IsConsoleProfile(name)) {
                Check(!plan.ArgumentList.Contains("-Profile") && plan.ArgumentList.Contains("-SeriesS")==(name=="Series S"),
                    "Use the selected Xbox model without the PC preset");
            } else Check(plan.ArgumentList.Contains(name) && plan.ArgumentList.Contains("-Profile"),"Preset passed to LMB");
            var ini=new Ini(settings);ini.Read();
            Check(ini.Get("frame_generator")==(name=="High End PC"?"fsr":"skodar") && ini.Get("frame_generation")=="2x","Override persisted "+name);
            Check(ini.Get("rr_mode")== (name=="High End PC"?"balanced":"default"),"Profile cleanup "+name);
            Check(ini.Get("language")=="de" && ini.Content.Contains("; preserve this"),"Preserved user settings");
            sh.LoadConfig();
        }
        foreach(var (w,h) in new[]{(480,360),(640,480),(960,540),(1280,720),(1366,768),(1920,1080),(2560,1440),(1080,1920)})sh.Fit(w,h);
        sh.GameActivity(true);
        Check(!sh.Play.IsEnabled && sh.Modes.IsEnabled && sh.MainPanel.IsEnabled && sh.Tools.IsEnabled,"Browse while running");
        sh.AdvancedSwitch.IsChecked=true;
        Click(sh.nav[OverlayPage]);
        Check(sh.advanced && sh.page==OverlayPage,"Open overlay through the visible advanced tabs");
        sh.Fit(1280,720);
        sh.Find(sh,new RoutedEventArgs());
        sh.Search.Text="panel_scale";
        Check(sh.rows.Count==1 && sh.rows[0].Setting.Key=="panel_scale","Search while running");
        sh.Step(0,1);
        Check(sh.UndoButton.IsEnabled && !sh.SaveButton.IsEnabled && !sh.TrySave(),"Draft only while running");
        var scale=c["panel_scale"];
        sh.SetMode(false);
        Pick("lmb_profile","High End PC");
        Pick("frame_generation","2x");
        Pick("frame_generator","skodar");
        sh.OpenOnline(sh,new RoutedEventArgs());
        sh.CheckOnlineLayers();
        var online=(OnlineWindow)sh.OnlinePage.Content;
        Check(sh.OnlineVisible && online.OtherGameRunning && !online.SixPlay.IsEnabled,"Browse online without launching twice");
        online.OnExit!();
        File.AppendAllText(c.At("data","7952987A","menu_style.ini"),"\npanel_opacity = 50\n");
        sh.GameActivity(false);
        Check(sh.Play.IsEnabled && sh.SaveButton.IsEnabled && c["panel_scale"]==scale &&
            c["panel_opacity"]=="50" && c["lmb_profile"]=="High End PC" && c["frame_generator"]=="skodar","Keep draft and F10 changes");
        sh.Undo(sh,new RoutedEventArgs());
        Check(c["lmb_profile"]=="PS5 Pro" && c["panel_opacity"]=="50","Undo to latest game settings");
        Pick("profile","gta5");
        Check(Catalog.Keys["frame_generator"].Label("skodar")=="Skodar" &&
              Catalog.Keys["frame_generator"].Label("u6-hybrid")=="U6 Skodar","Distinct generator labels");
        sh.Select(3);
        sh.Fit(1600,900);
        sh.Render(Path.Combine(output,"quick.png"),1600,900);
        Check(Catalog.Keys["engine"].Values.SequenceEqual(new[]{"lmb063"}),"Only the installed engine");
        File.AppendAllText(settings,"\nframe_generator = fsr\n");
        c.Load();c.Save();
        Check(c["frame_generator"]=="fsr","Same preset preserves F10 changes");
        File.WriteAllText(Path.Combine(output,"quick.txt"),c.Root);
        return 0;
    }

    static IEnumerable<System.Windows.Controls.Primitives.ButtonBase> FindButtons(DependencyObject root) {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++) {
            var child=VisualTreeHelper.GetChild(root,i);
            if(child is System.Windows.Controls.Primitives.ButtonBase b)yield return b;
            else foreach(var inner in FindButtons(child))yield return inner;
        }
    }
    static void Check(bool success,string label){
        if(!success)throw new InvalidOperationException(label);
    }
    static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static byte[] Png(Visual visual,int width,int height) {
        var bitmap=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer=new MemoryStream();encoder.Save(buffer);return buffer.ToArray();
    }
    static void MakeIcon(string path){
        int[] sizes=[16,24,32,48,64,96,128,256];
        var icons=sizes.Select(n=>Png(Cover.IconArt(n),n,n)).ToArray();
        using var stream=new BinaryWriter(File.Create(path));
        stream.Write(new byte[]{0,0,1,0,(byte)sizes.Length,0});
        int offset=6+16*sizes.Length;
        for(int i=0;i<sizes.Length;i++){
            // ICO stores the 256-pixel size as zero.
            byte n=(byte)(sizes[i]%256);
            stream.Write(new byte[]{n,n,0,0,1,0,32,0});
            stream.Write(icons[i].Length);stream.Write(offset);
            offset+=icons[i].Length;
        }
        foreach(var icon in icons)stream.Write(icon);
    }
    // Only a published Debug fixture is allowed to exercise the actual helper.
    internal static int VerifyLauncherUpdate() {
        var config=new Configuration(AppContext.BaseDirectory);
        Check(File.Exists(config.At("update-fixture.txt")),"Expected an isolated launcher fixture");
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var shell=new Shell(config);
        shell.EnableUpdates();
        shell.RaiseEvent(new RoutedEventArgs(LoadedEvent));
        var feed=new LauncherFeed(config.Root);
        Check(shell.updateState==UpdateState.Local && !File.Exists(feed.Pending),"No launcher download on load");
        Await(shell.RunUpdate(false),65);
        Check(!File.Exists(feed.Pending),"No launcher download during discovery");
        if(shell.updateState==UpdateState.Available){
            bool asked=false;
            shell.testUpdateConsent=question=>{asked=question.Contains("SHA-256");return false;};
            Click(shell.UpdateButton);
            Check(asked && shell.updateState==UpdateState.Available && !File.Exists(feed.Pending),"Declined launcher download");
            shell.testUpdateConsent=_=>true;
            Click(shell.UpdateButton);
            AwaitUpdate(shell);
        }
        File.WriteAllText(config.At("update-result.txt"),shell.updateState.ToString());
        if(shell.pending==null)return shell.updateState is UpdateState.Current or UpdateState.Local?0:2;
        LauncherInstall.HandOff(config.Root,false);
        return 0;
    }

    static void AwaitUpdate(Shell shell){
        var deadline=DateTime.UtcNow.AddSeconds(35);
        while(shell.updateState is UpdateState.Checking or UpdateState.Downloading && DateTime.UtcNow<deadline)
            Await(Task.Delay(15));
    }

    internal static int VerifyManualUpdate(string oldMarker,string payload,string output) {
        if(Directory.Exists(output))throw new IOException("Use a new fixture folder.");
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        var cfg=new Configuration(output);
        string slot=Configuration.LmbRoots(output).Single(),marker=Path.Combine(slot,"engine.json");
        var before=EngineUpdate.Read(File.ReadAllBytes(oldMarker));
        var target=EngineUpdate.Read(File.ReadAllBytes(Path.Combine(payload,"engine.json")));
        Check(before.Number<target.Number,"Expected a newer engine fixture");
        Directory.CreateDirectory(slot);
        File.Copy(oldMarker,marker);
        File.WriteAllText(cfg.At("BUILD.txt"),$"Ultimate 6 | {before.Version} (Launcher {LauncherRelease.Installed.ToString(3)})\r\n");
        var server=new CheckEngineSetup.Handler(payload,target);
        using var http=new System.Net.Http.HttpClient(server);
        int catalogs=0,questions=0;
        CatalogFeed.Source=(_,_)=>{Interlocked.Increment(ref catalogs);return Task.FromResult<byte[]?>(null);};
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var shell=new Shell(cfg){updateFeed=new LauncherFeed(output,http)};
        bool accept=false;
        shell.testUpdateConsent=question=>{
            questions++;
            Check(question.Contains(target.Version) && question.Contains("git.gtahub.st") && question.Contains("SHA-256"),
                "Show version, source and verification before download");
            return accept;
        };
        shell.EnableUpdates();
        shell.RaiseEvent(new RoutedEventArgs(LoadedEvent));
        shell.Render(cfg.At("idle.png"),1280,800);
        Await(Task.Delay(120));
        Check(catalogs==0 && server.Requests==0 && shell.updateState==UpdateState.Local,"Startup stays local");
        void Press(){
            Click(shell.UpdateButton);
            AwaitUpdate(shell);
        }
        Press();
        Check(shell.updateState==UpdateState.Available && server.Requests>0 && server.Packages==0 &&
            questions==0 && shell.engineStage==null,"Manual check reads metadata only");
        int requests=server.Requests;
        shell.Render(cfg.At("available.png"),1280,800);
        Press();
        Check(questions==1 && server.Requests==requests && shell.updateState==UpdateState.Available,"Decline leaves files untouched");
        accept=true;
        Press();
        Check(questions==2 && server.Packages==target.Parts && server.Requests==requests+target.Parts &&
            shell.updateState==UpdateState.Ready && Directory.Exists(shell.engineStage?.Folder) && !shell.installRequested,
            "Confirmed download uses reviewed metadata and waits for install");
        shell.Render(cfg.At("ready.png"),1280,800);
        string staged=shell.engineStage!.Folder;
        File.WriteAllText(Path.Combine(staged,"unexpected.txt"),"fixture");
        try{
            EngineUpdate.Apply(cfg,shell.engineStage);
            throw new InvalidOperationException("Staged file changes accepted");
        }catch(InvalidDataException){}
        shell.InstallOnExit();
        Check(!Directory.Exists(staged) && EngineUpdate.Read(File.ReadAllBytes(marker))==before,"Ordinary exit discards staged data");
        shell.Close();
        server.PausePackage=true;
        shell=new Shell(cfg){updateFeed=new LauncherFeed(output,http),testUpdateConsent=_=>true};
        shell.EnableUpdates();
        Press();
        Click(shell.UpdateButton);
        var deadline=DateTime.UtcNow.AddSeconds(5);
        while(server.Packages==target.Parts && DateTime.UtcNow<deadline)Await(Task.Delay(15));
        Check(server.Packages==target.Parts+1 && !shell.UpdateButton.IsEnabled,"Only one transfer at a time");
        shell.Close();
        AwaitUpdate(shell);
        Check(shell.updateLifetime.IsCancellationRequested && !shell.installRequested && shell.engineStage==null &&
            !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(slot)!,"*.update-*").Any(),"Close cancels and cleans partial download");
        server.PausePackage=false;
        shell=new Shell(cfg){updateFeed=new LauncherFeed(output,http),testUpdateConsent=_=>true};
        shell.EnableUpdates();
        Press();
        Press();
        Check(shell.updateState==UpdateState.Ready,$"Can download again after normal close ({shell.updateState}, {server.Requests}, {server.Packages})");
        Press();
        Check(shell.installRequested && shell.updateLifetime.IsCancellationRequested,"Install button closes launcher");
        shell.InstallOnExit();
        Check(EngineUpdate.Read(File.ReadAllBytes(marker))==target && File.ReadAllText(cfg.At("BUILD.txt")).Contains(target.Version) &&
            Directory.GetDirectories(Path.GetDirectoryName(slot)!,"*.backup-*").Length==1,"Explicit install and backup");
        File.WriteAllText(cfg.At("passed.txt"),"PASS startup, metadata only, decline, download, tamper rejection, discard, cancellation, explicit install, backup");
        return 0;
    }

    static void CheckUpdateFeed() {
        var address=LauncherFeed.BaseUri("https://example.org/releases/latest/download");
        Check(new Uri(address,"launcher.json").AbsolutePath=="/releases/latest/download/launcher.json","Feed path");
        foreach(var value in new[]{"http://example.org","file:///update","https://name@example.org","https://example.org/?x"}){
            try{LauncherFeed.BaseUri(value);throw new InvalidOperationException("Unsafe source accepted");}
            catch(InvalidDataException){}
        }
        using var signer=new ECDsaCng(256);
        string key=Convert.ToBase64String(signer.Key.Export(CngKeyBlobFormat.EccPublicBlob));
        string hash=new string('A',64);
        var bytes=Encoding.UTF8.GetBytes($"Ultimate6-Launcher-win-x64\n1.2.3\n{hash}");
        var release=new LauncherRelease("1.2.3",hash,Convert.ToBase64String(signer.SignData(bytes,HashAlgorithmName.SHA256)));
        Check(LauncherRelease.Read(JsonSerializer.SerializeToUtf8Bytes(release),key)==release,"Signed manifest");
        foreach(var wrong in new[]{release,release with{Version="1.2.4"},release with{Sha256=new string('B',64)}}){
            try{
                LauncherRelease.Read(JsonSerializer.SerializeToUtf8Bytes(wrong),wrong==release?LauncherRelease.Publisher:key);
                throw new InvalidOperationException("Untrusted update accepted");
            }catch(InvalidDataException){}
        }
    }

    void CheckOnlineLayers() {
        Check(OnlineVisible,"Online page hidden");
        var online=(OnlineWindow)OnlinePage.Content;
        var pages=new FrameworkElement[]{online.DirectoryView,online.Social,online.ProfileView,online.Services};
        Check(pages.Count(page=>page.Visibility==Visibility.Visible)==1,"Expected one active Online view");
        foreach(var layer in new FrameworkElement[]{Modes,MainPanel,InfoPanel,Tools,Actions})
            Check(layer.Visibility==Visibility.Collapsed,$"Launcher layer {layer.Name} visible in Online");
    }

    // Live check against GitHub: reads each library entry, downloads its release, verifies it,
    // installs it into a scratch engine folder, removes it again and writes a proof file.
    // Real GitHub and nuget.org: installs LMB and VODKA into a scratch launcher folder, checks the
    // files and start plans, asks each program for its version or paths (no game), then removes both.
    // Startup before Application.Run, unlike the main verification suite. Only metadata, never downloads an engine.
    internal static int VerifyEngineCards(string output,bool live) {
        Directory.CreateDirectory(output);
        var fixture=new FixtureEngines();
        EngineSourceOverride=live?new ModSource(Path.Combine(output,"cache")):fixture;
        if(live)CatalogFeed.Source=null;
        else CatalogFeed.Source=async (_,ct)=>{await Task.Delay(30,ct).ConfigureAwait(false);return null;};
        var config=new Configuration(Path.Combine(output,"root"));
        Directory.CreateDirectory(config.Root);
        SynchronizationContext.SetSynchronizationContext(null);
        var window=new Shell(config);
        try {
            Check(window.loaded,"Engine cards available at startup");
            Check(window.EngineLoading.IsCompleted && window.engineInfo.Count==0,"No engine queries at startup");
            Check(window.DescribeEnginesNow()==window.DescribeEnginesNow(),"Share an explicit engine request");
            Await(window.EngineLoading,25);
            foreach(var e in EngineStore.Catalog.Where(e=>!e.Builtin)){
                var status=window.engineStates[e.Id].Text;
                var versions=window.EngineVersionsNow(e);
                File.AppendAllText(Path.Combine(output,"cards.txt"),e.Id+" "+status+" | "+string.Join(", ",versions)+"\n");
                Check(window.engineInfo.TryGetValue(e.Id,out var info) && info.Tag!=null && status.Contains(info.Tag) &&
                    versions.Any(v=>v.StartsWith(info.Tag,StringComparison.Ordinal)),e.Id+" painted release and versions");
            }
            window.Render(Path.Combine(output,"cards.png"),1280,800);
            Check(window.firstEngine==0 && window.EngineNext.Visibility==Visibility.Visible &&
                window.EnginePrevious.Visibility==Visibility.Collapsed && !window.engineCards["fidelity"].IsEnabled,
                "The first three engines have a right arrow");
            Click(window.EngineNext);
            window.Render(Path.Combine(output,"cards-next.png"),1280,800);
            Check(window.firstEngine==1 && window.EngineNext.Visibility==Visibility.Collapsed &&
                window.EnginePrevious.Visibility==Visibility.Visible && window.engineCards["fidelity"].IsEnabled &&
                !window.engineCards["u6"].IsEnabled && config.Engines.Chosen.Builtin && config.Runtime!.Builtin,
                "Browse Fidelity without selecting it");
            window.BuildEngineCards(keepPage:true);
            Check(window.firstEngine==1,"Stay on the current page during catalog refresh");
            Click(window.EnginePrevious);
            window.Fit(800,600);
            Check(window.firstEngine==0 && window.engineCards["u6"].IsEnabled,"Browse back to U6");
            if(!live){
                var lmb=EngineStore.Find("lmb")!;
                var vodka=EngineStore.Find("vodka")!;
                fixture.StallLmb=true;
                fixture.EmptyVodka=true;
                window.engineInfo.Clear();
                window.engineReleases.Clear();
                window.BuildEngineCards();
                var pending=window.DescribeEnginesNow();
                Await(fixture.VodkaAnswered.Task,5);
                Check(!pending.IsCompleted && window.engineStates[vodka.Id].Text.Contains("v0.7.7"),
                    "Slow LMB cannot delay VODKA");
                Await(pending,20);
                Check(window.engineStates[lmb.Id].Text=="Offline" &&
                    window.EngineVersionsNow(lmb) is ["Versions unavailable"],"Timed out engine leaves Checking and Loading");
                Check(window.EngineVersionsNow(vodka) is ["No release with a Windows download"],"Empty release list finishes");
                fixture.StallLmb=fixture.EmptyVodka=false;
                var retry=FindButtons(window.EngineMenu(lmb)).OfType<Button>().Single(b=>b.Content as string=="Refresh versions");
                Click(retry);
                Await(window.EngineLoading);
                Check(window.engineStates[lmb.Id].Text.Contains("v0.6.3") && window.EngineVersionsNow(vodka).Length>0 &&
                    window.EngineRelease(lmb,"v0.7.0-experimental")!=null,"Menu refresh recovers both engines");
                File.AppendAllText(Path.Combine(output,"cards.txt"),"PASS delayed reply, timeout, empty list and retry\n");
            }
            return 0;
        } finally { window.Close(); }
    }

    internal static int VerifyEnginesLive(string output) {
        Directory.CreateDirectory(output);
        using var log=new StreamWriter(Path.Combine(output,"engines-proof.txt")){AutoFlush=true};
        string root=Path.Combine(output,"Ultimate 6");
        Directory.CreateDirectory(Path.Combine(root,"engines","Ultimate 6","bin"));
        // Start plans need a real game folder; it is only read here, never started.
        string? gameDir=Environment.GetEnvironmentVariable("U6_CHECK_GAME_DIR");
        Check(gameDir!=null && File.Exists(Path.Combine(gameDir,"game_scarlett_master.exe")),"U6_CHECK_GAME_DIR names the game folder");
        File.WriteAllText(Path.Combine(root,"game-dir.txt"),gameDir+Environment.NewLine);
        var store=new EngineStore(root);
        var source=new ModSource(Path.Combine(output,"cache"));
        var c=new Configuration(root);
        Directory.CreateDirectory(c.At("data","7952987A"));
        File.WriteAllText(c.At("data","7952987A","settings.ini"),"[picture]\r\nresolution = default\r\n",Encoding.Unicode);
        File.WriteAllText(c.At("options.ini"),"frame_rate = 60\n");
        c.Load();
        foreach(var e in EngineStore.Catalog.Where(e=>!e.Builtin)){
            var info=e.Kind=="fidelity"?FidelityRelease.Info:Task.Run(()=>source.Describe(e.Source!,true,CancellationToken.None)).GetAwaiter().GetResult();
            var asset=EngineStore.Pick(e,info);
            var sums=e.Kind=="fidelity"?null:EngineStore.Sums(e,info);
            Check(asset!=null && (sums!=null || e.Kind=="fidelity"),"Release assets for "+e.Name);
            log.WriteLine($"PASS {e.Repo} · {info.Tag} · {info.Published:yyyy-MM-dd} · {info.License} · ★ {info.Stars} · {asset!.Name} {asset.Size} bytes · {sums?.Name??"pinned SHA-256"}");
            var stages=new List<string>();
            var progress=new Progress<EngineProgress>(p=>{ if(!stages.Contains(p.Stage))stages.Add(p.Stage); });
            var started=DateTime.UtcNow;
            var record=Task.Run(()=>store.Install(e,info,source,progress,CancellationToken.None)).GetAwaiter().GetResult();
            string folder=store.FolderOf(e);
            log.WriteLine($"PASS installed {record.Tag} sha256 {record.ArchiveSha256} in {(DateTime.UtcNow-started).TotalSeconds:0} s · runtime {record.Runtime??"-"} · files {Directory.EnumerateFiles(folder,"*",SearchOption.AllDirectories).Count()} · stages {string.Join(",",stages)}");
            Check(store.IsInstalled(e) && store.Missing(e)==null,"Installed and complete: "+e.Name);
            if(e.Kind=="vodka"){
                string core=Path.Combine(folder,"D3D12","D3D12Core.dll");
                // The same Authenticode check VODKA's own script makes.
                var sig=new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe")){
                    UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
                foreach(var arg in new[]{"-NoProfile","-NonInteractive","-Command","$s=Get-AuthenticodeSignature -LiteralPath '"+core.Replace("'","''")+"'; \"$($s.Status)|$($s.SignerCertificate.Subject)\""})
                    sig.ArgumentList.Add(arg);
                using var check=System.Diagnostics.Process.Start(sig)!;
                string signature=check.StandardOutput.ReadToEnd().Trim();
                check.WaitForExit();
                log.WriteLine($"PASS D3D12Core.dll {new FileInfo(core).Length} bytes · Authenticode {signature}");
                Check(signature.StartsWith("Valid|CN=Microsoft Corporation"),"Direct3D runtime signed by Microsoft");
            }
            c.Runtime=e;
            c.Save(true);
            var plan=c.Plan(false);
            log.WriteLine($"PASS plan {plan.FileName} {string.Join(" ",plan.ArgumentList.Select(a=>a.Contains(' ')?"\""+a+"\"":a))}");
            if(e.Kind=="lmb")log.WriteLine($"PASS game-dir.txt {File.ReadAllText(Path.Combine(folder,"game-dir.txt")).Trim()}");
            // Ask the program itself, without a game: VODKA prints its paths, larp its usage.
            var probe=new System.Diagnostics.ProcessStartInfo(store.Exe(e)){WorkingDirectory=Path.GetDirectoryName(store.Exe(e)),UseShellExecute=false,
                CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var (k,v) in plan.Environment.Where(kv=>kv.Key.StartsWith("LARP_DATA_DIR") || kv.Key.StartsWith("LARP_CACHE_DIR")))probe.Environment[k]=v;
            probe.ArgumentList.Add(e.Kind=="vodka"?"config":"--help");
            using(var p=System.Diagnostics.Process.Start(probe)!){
                var outText=p.StandardOutput.ReadToEndAsync(); var errText=p.StandardError.ReadToEndAsync();
                if(!p.WaitForExit(30000)){ p.Kill(true); Check(false,"Program probe hung: "+e.Name); }
                string text=(outText.Result+errText.Result).Replace("\r","").Trim();
                log.WriteLine($"PASS probe {Path.GetFileName(store.Exe(e))} {probe.ArgumentList[0]} exit {p.ExitCode}: "+string.Join(" | ",text.Split('\n').Take(6)));
            }
        }
        foreach(var e in EngineStore.Catalog.Where(e=>!e.Builtin))store.Remove(e);
        Check(EngineStore.Catalog.Where(e=>!e.Builtin).All(e=>!Directory.Exists(store.FolderOf(e))) && !Directory.EnumerateDirectories(store.Dir,".u6-*").Any(),"Engines removed");
        log.WriteLine("PASS removed, engines folder clean");
        return 0;
    }

    internal static int VerifyModsLive(string output) {
        if(Directory.Exists(output))throw new IOException("Use a fresh output directory");
        string engine=Path.Combine(output,"engine");
        Directory.CreateDirectory(Path.Combine(engine,"bin"));
        var source=new ModSource(Path.Combine(output,"cache"));
        var installer=new ModInstaller(engine,Path.Combine(output,"records"),Path.Combine(output,"localappdata","larp","mods"));
        using var log=new StreamWriter(Path.Combine(output,"mods-proof.txt")){AutoFlush=true};
        var catalog=ModsWindow.LoadCatalog();
        Check(catalog.Length==14,"Current library");
        foreach(var mod in catalog.OrderBy(m=>m.Repo=="0x000NULL/vicehook"?2:m.Requires==null?0:m.Requires=="letilav0/VISE"?1:3)){
            foreach(var installed in installer.Load().Values.Where(r=>r.Exclusive==mod.Exclusive && mod.Exclusive!=null).ToArray()){
                Check(installer.Blocked(mod,installer.Load())!=null,"Exclusive mod conflict");
                var other=catalog.Single(m=>m.Repo==installed.Repo);
                foreach(var user in catalog.Where(m=>m.Requires==other.Repo)){
                    if(installer.Load().ContainsKey(user.Repo))Check(installer.Blocked(other,installer.Load(),true)!=null,"Required loader protected");
                    installer.Uninstall(user);
                }
                installer.Uninstall(other);
            }
            var info=Task.Run(()=>source.Describe(mod,true,CancellationToken.None)).GetAwaiter().GetResult();
            Check(info.Description.Length>0 && info.Tag!=null && (info.Readme.Length>0 || mod.Package!=null),"Live data "+mod.Repo);
            log.WriteLine($"PASS {mod.Repo} · {mod.Title} · by {info.Creator} · {info.Tag} · ★ {info.Stars} · {info.License} · {info.Description}");
            var asset=ModInstaller.Pick(mod,info)??throw new InvalidOperationException("No asset "+mod.Repo);
            var record=Task.Run(()=>installer.Install(mod,info,source,null,CancellationToken.None)).GetAwaiter().GetResult();
            foreach(var f in record.Files)Check(File.Exists(installer.Resolve(f.Path)),"Installed "+f.Path);
            log.WriteLine($"PASS {mod.Repo} installed {asset.Name} sha256 {record.ArchiveSha256} · {record.Files.Length} files");
            foreach(var f in record.Files.Where(f=>Path.GetExtension(f.Path) is ".dll" or ".asi").OrderBy(f=>f.Path))log.WriteLine($"     {f.Sha256}  {f.Path}");
            if(ModMarkdown.Picture(info.Readme,mod.Repo,info.Branch) is {} picture)log.WriteLine("     picture "+picture);
            log.WriteLine($"     readme blocks {ModMarkdown.Parse(info.Readme).Count}");
        }
        foreach(var mod in catalog.OrderByDescending(m=>m.Requires!=null))Check(installer.Uninstall(mod).Length==0,"Removed "+mod.Repo);
        Check(installer.Load().Count==0 && !Directory.EnumerateFiles(installer.Base("tools"),"*",SearchOption.AllDirectories).Any(),"Tracker removed");
        Check(!Directory.EnumerateFiles(engine,"*",SearchOption.AllDirectories).Any() &&
            !Directory.EnumerateFiles(installer.LocalMods,"*",SearchOption.AllDirectories).Any(),"Engine and local mods folders clean after removal");
        log.WriteLine("PASS all removed, engine folder empty");
        // Still frames of the live library and a mod page, for the visual check.
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var page=new ModsWindow(null,mods:source,data:Path.Combine(output,"page"));
        page.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Night.xaml")});
        page.Pages.Margin=new Thickness(28,0,28,24);
        var host=new Grid{Background=new SolidColorBrush(Color.FromRgb(0x19,0x10,0x22))};
        host.Children.Add(page);
        void Pump(int ms){
            var until=DateTime.UtcNow.AddMilliseconds(ms);
            while(DateTime.UtcNow<until)page.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.Background);
        }
        var deadline=DateTime.UtcNow.AddSeconds(60);
        while(!page.Loading.IsCompleted && DateTime.UtcNow<deadline)Pump(50);
        Pump(4000);
        void Shot(string name,int w,int h){
            host.Measure(new Size(w,h));host.Arrange(new Rect(0,0,w,h));host.UpdateLayout();
            File.WriteAllBytes(Path.Combine(output,name),Png(host,w,h));
        }
        Shot("live-library.png",1280,720);
        foreach(var mod in page.Catalog){
            page.ShowDetail(mod);
            Pump(300);
            Shot($"live-{mod.Name}.png",1280,720);
            page.ReadmeScroll.ScrollToVerticalOffset(560);
            Pump(200);
            Shot($"live-{mod.Name}-more.png",1280,720);
        }
        log.WriteLine($"PASS live renders, pictures {page.Pictures}");
        return 0;
    }

    // Waits for UI-bound async work while the dispatcher keeps running.
    static void Await(Task task,int seconds=60) {
        var dispatcher=System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var frame=new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(_=>dispatcher.BeginInvoke(()=>frame.Continue=false),TaskScheduler.Default);
        var timer=new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(seconds),System.Windows.Threading.DispatcherPriority.Normal,(_,_)=>frame.Continue=false,dispatcher);
        if(!task.IsCompleted)System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
        dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.Background);
        Check(task.IsCompleted,"Async work finished in time");
        task.GetAwaiter().GetResult();
    }

    static void CheckEngines(Shell sh,Configuration c,string output) {
        var fixture=(FixtureEngines)Shell.EngineSourceOverride!;
        Check(sh.EngineLoading.IsCompleted && sh.engineInfo.Count==0,"Engine catalog starts offline");
        var store=c.Engines;
        var u6=EngineStore.Find("u6")!; var lmb=EngineStore.Find("lmb")!; var vodka=EngineStore.Find("vodka")!;
        Check(EngineStore.Catalog.Select(e=>e.Id).SequenceEqual(new[]{"u6","lmb","vodka","fidelity"}) && lmb.Repo=="larp-more-better/larp-more-better" &&
            vodka.Repo=="skuza-oss/vodka" && store.Exe(u6).EndsWith(Path.Combine("bin","u6.exe")) &&
            store.Exe(lmb).EndsWith(Path.Combine("bin","larp.exe")) && store.Exe(vodka).EndsWith("vodka.exe"),"Engine catalog and executables");
        Check(sh.EnginePanel.Visibility==Visibility.Visible && sh.EngineCards.Children.Count==4 && (string)sh.engineCards["u6"].Tag=="active" &&
            c.Runtime?.Id=="u6" && sh.PlayText.Text=="Play","Engine row in Quick start, Ultimate 6 chosen");
        Check(sh.CategoryStrip.Visibility==Visibility.Collapsed && sh.TitleText.Text=="QUICK START","Quick start stands alone without the tabs");
        sh.Render(Path.Combine(output,"engines.png"),1440,900);
        // Light theme: the chosen card turns white, its name must turn dark with it.
        sh.NightSwitch.IsChecked=false;
        var u6card=sh.engineCards["u6"];
        var u6name=(TextBlock)((DockPanel)((StackPanel)u6card.Content).Children[0]).Children[1];
        Check(!sh.NightMode && u6name.Foreground is SolidColorBrush ink && u6card.Foreground is SolidColorBrush cardInk &&
            ink.Color==cardInk.Color && ink.Color.R<0x80,"Light theme: the chosen engine's name is dark on its white card");
        Check(u6name.Text=="Ultimate 6" && sh.EngineStatusText(u6)=="Installed","Our engine is called Ultimate 6");
        sh.Render(Path.Combine(output,"engines-light.png"),1440,900);
        sh.NightSwitch.IsChecked=true;
        Check(sh.EngineVersionsNow(u6) is [var u6version] && u6version.EndsWith("Installed"),"Ultimate 6 lists its installed version");
        Click(sh.EngineNext);
        Check(c.Runtime?.Id=="u6" && sh.engineCards["fidelity"].IsEnabled,"Arrow reveals Fidelity without switching engines");
        Click(sh.engineCards["fidelity"]);
        Check(c.Runtime?.Id=="fidelity" && sh.rows.Count==7 && c["@menu.console"]=="series-x" &&
            c["@menu.perf_overlay"]=="0" && sh.PlayText.Text=="Install","Fidelity quick start and installation");
        c["@ini.frame_generator"]="skodar";
        c["@ini.frame_generation"]="off";
        var noFg=c.Native!.FidelityPlan(c.Game).Environment;
        Check(noFg["LARP_FRAME_GENERATION"]=="off" && !noFg.ContainsKey("LARP_FRAME_WARP") &&
            noFg["LARP_XESS_FG"]=="off" && !noFg.ContainsKey("LARP_STREAMLINE_DIR"),"Fidelity skips dormant Skodar");
        c.Undo();
        sh.Render(Path.Combine(output,"fidelity-quick.png"),1280,800);
        Click(sh.EnginePrevious);
        Check(sh.firstEngine==0 && store.Chosen.Id=="fidelity","Browsing leaves Fidelity selected");
        sh.BuildEngineCards();
        Check(sh.firstEngine==1 && sh.engineCards["fidelity"].IsEnabled,"Selected engine is revealed on reload");
        string? confirmation=null;
        sh.ConfirmEngine=q=>{confirmation=q;return false;};
        Await(sh.InstallEngine(c.Runtime!));
        Check(confirmation!=null && confirmation.Contains("git.gtahub.st/808squigg/Fidelity") &&
            confirmation.Contains("git.larpcity.xyz/larpcity/larp") && confirmation.Contains("SHA-256") &&
            !Directory.Exists(store.FolderOf(c.Runtime!)),"Fidelity consent covers both sources and cancel creates no engine");
        sh.AdvancedSwitch.IsChecked=true;
        foreach(int index in Enumerable.Range(0,7)){
            sh.OpenCategory(index);
            Check(sh.rows.Count>0 && sh.rows.All(r=>r.Setting.Key.StartsWith('@') || index==Gear && r.Setting.Key=="launcher_language"),"Fidelity settings on "+index);
            if(index==1)sh.Render(Path.Combine(output,"fidelity-graphics.png"),1440,900);
        }
        sh.AdvancedSwitch.IsChecked=false;
        // VODKA: choose, install from the release, start plan.
        c["launcher_language"]="es";
        Check(c.Count==1 && c.VisibleSettings.Any(s=>s.Key=="launcher_language"),"launcher choice while engine is missing");
        c.Save();
        Check(c.Count==0 && !Directory.Exists(store.FolderOf(c.Runtime!)) &&
            File.ReadAllText(c.At("launcher.ini")).Contains("launcher_language = es"),"language without installing an engine");
        c["launcher_language"]="en";
        c.Save();
        Click(sh.engineCards["vodka"]);
        Check(c.Runtime?.Id=="vodka" && store.Chosen.Id=="vodka" && sh.rows.Count==7 &&
            c["@launch.console"]=="series-s" && c["@launch.resolution"]=="default" && c["@launch.skipIntro"]=="true","VODKA quick defaults");
        Check(sh.Play.IsEnabled && sh.PlayText.Text=="Install" && c.Problem()!=null,"Play turns into Install");
        sh.Render(Path.Combine(output,"engines-install.png"),1440,900);
        Check(!sh.engineInfo.ContainsKey(vodka.Id) && sh.Play.IsEnabled,"First install needs no background check");
        string? asked=null;
        sh.ConfirmEngine=q=>{ asked=q; return true; };
        Await(sh.InstallEngine(vodka));
        string vf=store.FolderOf(vodka);
        Check(asked!=null && asked.Contains("github.com/skuza-oss/vodka") && asked.Contains("vodka-win64.zip") && asked.Contains("nuget.org"),"Install asks with source, file and runtime");
        Check(File.Exists(Path.Combine(vf,"vodka.exe")) && File.ReadAllText(Path.Combine(vf,"D3D12","D3D12Core.dll"))=="fixture D3D12Core" &&
            File.Exists(Path.Combine(vf,"vodka-portable.txt")) && Directory.Exists(Path.Combine(vf,"data")) && Directory.Exists(Path.Combine(vf,"cache")) &&
            store.Record(vodka)?.Tag=="v0.7.7" && store.Record(vodka)?.Runtime=="1.620.2","VODKA installed with its D3D12 runtime");
        Check(!Directory.EnumerateDirectories(store.Dir,".u6-install-*").Any(),"No staging folder left");
        Check(sh.Play.IsEnabled && sh.PlayText.Text=="Play" && c.Problem()==null,"Installed engine is ready to play");
        var plan=c.PlayPlan();
        var args=plan.ArgumentList.ToArray();
        var venv=plan.Environment;
        Check(plan.FileName==Path.Combine(vf,"vodka-launcher.exe") && plan.WorkingDirectory==vf &&
            args.SequenceEqual(new[]{"--play"}) && venv["LOCALAPPDATA"]==Path.Combine(vf,"data","Local") &&
            !venv.Keys.Any(k=>new[]{"U6_","LARP_","LMB_","VODKA_","SIXM_"}.Any(k.StartsWith)),"VODKA native launch");
        c["@ini.frame_generation"]="off";
        c["@ini.frame_warp"]="on";
        var vodkaOff=c.PlayPlan().Environment;
        Check(vodkaOff["LARP_FRAME_GENERATION"]=="off" && !vodkaOff.ContainsKey("LARP_FRAME_WARP") &&
            c["@ini.frame_warp"]=="on","VODKA FG disabled independently of Frame Warp");
        c.Undo();
        var original=File.ReadAllBytes(c.At("options.ini"));
        c["@launch.resolution"]="1920x1080";c["@launch.perfOverlay"]="true";c["@ini.upscaler"]="dlss";
        c["@ini.upscaler_mode"]="ultra quality";c["@launch.mipBias"]="-0.5";
        var vodkaCode=c.CopyPreset();
        Check(vodkaCode.StartsWith("VODKA-P1-") && c.Native!.All.Length>=150,"VODKA share format");
        c.Save();
        using(var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(vf,"launcher-config.json")))){
            var launch=doc.RootElement.GetProperty("launch");
            Check(launch.GetProperty("perfOverlay").GetBoolean() && launch.GetProperty("resolution").GetString()=="1920x1080" &&
                launch.GetProperty("mipBias").GetDouble()==-0.5 && doc.RootElement.GetProperty("paths").GetProperty("dataDir").GetString()==Path.Combine(vf,"data"),"Native JSON types and paths");
        }
        Check(File.ReadAllText(Path.Combine(vf,"data","7952987A","settings.ini")).Contains("upscaler_mode = ultra quality") &&
            c.CopyPreset()==vodkaCode && original.SequenceEqual(File.ReadAllBytes(c.At("options.ini"))),"VODKA round trip");
        sh.AdvancedSwitch.IsChecked=true;
        foreach(var index in Enumerable.Range(0,7)){
            sh.OpenCategory(index);
            Check(sh.rows.Count>0 && sh.rows.All(r=>r.Setting.Key.StartsWith('@') || index==Gear && r.Setting.Key=="launcher_language"),"VODKA settings on "+index);
        }
        sh.AdvancedSwitch.IsChecked=false;
        File.WriteAllText(Path.Combine(vf,"data","slot1.sav"),"save");
        Directory.CreateDirectory(Path.Combine(vf,"data","Local"));
        File.WriteAllText(Path.Combine(vf,"data","Local","settings"),"local");
        fixture.Vodka("v0.7.8");
        Await(sh.DescribeEnginesNow());
        Check(sh.EngineStatusText(vodka)=="Update v0.7.8","Newer release offered as update");
        Await(sh.InstallEngine(vodka));
        Check(File.ReadAllText(Path.Combine(vf,"data","Local","settings"))=="local" &&
            store.Record(vodka)?.Tag=="v0.7.8" && File.ReadAllText(Path.Combine(vf,"data","slot1.sav"))=="save" &&
            File.ReadAllText(Path.Combine(vf,"vodka.exe"))=="vodka v0.7.8" && !Directory.EnumerateDirectories(store.Dir,"vodka.u6-old-*").Any(),"Update keeps saves");
        // The card menu lists the versions; an older one installs on request and keeps the saves.
        Check(sh.EngineVersionsNow(vodka).SequenceEqual(new[]{"v0.7.8 · Installed","v0.7.7"}),"VODKA menu lists its versions");
        asked=null;
        Await(sh.InstallEngine(vodka,sh.EngineRelease(vodka,"v0.7.7")));
        Check(asked!=null && asked.Contains("v0.7.7") && store.Record(vodka)?.Tag=="v0.7.7" && File.ReadAllText(Path.Combine(vf,"vodka.exe"))=="vodka v0.7.7" &&
            File.ReadAllText(Path.Combine(vf,"data","slot1.sav"))=="save","Chosen older version installs and keeps saves");
        Check(sh.EngineVersionsNow(vodka).SequenceEqual(new[]{"v0.7.8 · Latest","v0.7.7 · Installed"}),"Menu marks the installed and the latest version");
        // The menu draws in the launcher's own font, never the icon font of the "…" button it opens from.
        var menu=sh.EngineMenu(vodka);
        Check(System.Windows.Documents.TextElement.GetFontFamily(menu).Source.Contains("Outfit"),"Engine menu uses the launcher's font");
        menu.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        File.WriteAllBytes(Path.Combine(output,"engine-menu.png"),Png(menu,(int)Math.Ceiling(menu.ActualWidth),(int)Math.Ceiling(menu.ActualHeight)));
        Await(sh.InstallEngine(vodka));
        Check(store.Record(vodka)?.Tag=="v0.7.8","Back on the latest release");
        // LMB: a wrong checksum leaves nothing behind, the right one installs.
        Click(sh.engineCards["lmb"]);
        Check(sh.rows.Count==6 && sh.rows[0].Setting.Key=="@meta.profile" &&
            sh.rows.All(r=>r.Setting.Key!="@graphics.frame_generator"),"LMB 0.7 preview with FG off");
        fixture.BreakLmbSums=true;
        Await(sh.InstallEngine(lmb));
        Check(!Directory.Exists(store.FolderOf(lmb)) && store.Record(lmb)==null && !Directory.EnumerateDirectories(store.Dir,".u6-install-*").Any() &&
            sh.Message.Text.Contains("Checksum mismatch"),"Wrong checksum refused, nothing installed");
        fixture.BreakLmbSums=false;
        Await(sh.InstallEngine(lmb));
        string lf=store.FolderOf(lmb);
        Check(File.Exists(Path.Combine(lf,"bin","larp.exe")) && File.Exists(Path.Combine(lf,"bin","launch.ps1")) && store.Record(lmb)?.Tag=="v0.6.3","LMB unpacked below its top folder");
        plan=c.PlayPlan();
        args=plan.ArgumentList.ToArray();
        Check(plan.FileName.EndsWith("powershell.exe",StringComparison.OrdinalIgnoreCase) && plan.WorkingDirectory==lf &&
            args.SequenceEqual(new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",Path.Combine(lf,"bin","launch.ps1")}) &&
            File.ReadAllText(Path.Combine(lf,"game-dir.txt")).Trim()==File.ReadAllText(c.At("game-dir.txt")).Trim(),"LMB starts through its own launch script");
        c["intro"]="1";
        Check(!c.PlayPlan().ArgumentList.Contains("-Intro"),"U6 intro setting does not reach LMB");
        c["lmb_official_profile"]="XSX";c["lmb_official_intro"]="1";
        args=c.PlayPlan().ArgumentList.ToArray();
        Check(args.Skip(6).SequenceEqual(new[]{"-Profile","XSX","-Intro"}),"LMB profile and intro reach the script");
        // LMB 0.7 (a preview with other file names and no launch script) is listed and installs; its launcher starts it.
        Check(sh.EngineVersionsNow(lmb).SequenceEqual(new[]{"v0.7.0-experimental · Preview","v0.6.3 · Installed"}),"LMB menu lists 0.7 experimental");
        Directory.CreateDirectory(Path.Combine(lf,"data"));
        File.WriteAllText(Path.Combine(lf,"data","slot1.sav"),"lmb save");
        Await(sh.InstallEngine(lmb,sh.EngineRelease(lmb,"v0.7.0-experimental")));
        args=c.PlayPlan().ArgumentList.ToArray();
        Check(store.Record(lmb)?.Tag=="v0.7.0-experimental" && File.ReadAllText(Path.Combine(lf,"bin","larp.exe"))=="lmb 0.7" &&
            !File.Exists(Path.Combine(lf,"bin","launch.ps1")) && store.Missing(lmb)==null && File.ReadAllText(Path.Combine(lf,"data","slot1.sav"))=="lmb save","LMB 0.7 installs and keeps saves");
        plan=c.PlayPlan();
        Check(plan.FileName==Path.Combine(lf,"larp-launcher.exe") && plan.WorkingDirectory==lf && plan.ArgumentList.SequenceEqual(new[]{"--play"}) &&
            File.ReadAllText(Path.Combine(lf,"game-dir.txt")).Trim()==File.ReadAllText(c.At("game-dir.txt")).Trim(),"LMB 0.7 starts through its own launcher");
        Check(sh.rows.Count==6 && sh.rows.First().Setting.Key=="@meta.profile" && c.Native!.All.Length>=190 &&
            c["@graphics.frame_generation"]=="off" && sh.rows.All(r=>r.Setting.Key!="@graphics.frame_generator"),"LMB native settings");
        Check(plan.Environment["LARP_FRAME_GENERATION"]=="off" && plan.Environment["LARP_XESS_FG"]=="off","LMB FG disabled");
        c["@graphics.frame_warp"]="on";
        var lmbOff=c.PlayPlan().Environment;
        Check(lmbOff["LARP_FRAME_GENERATION"]=="off" && !lmbOff.ContainsKey("LARP_FRAME_WARP") &&
            c["@graphics.frame_warp"]=="on","LMB FG disabled independently of Frame Warp");
        c.Undo();
        var configPath=Path.Combine(lf,"lmb.toml");
        var beforeOff=c.CopyPreset();
        c.Save(true);
        string offFile=File.ReadAllText(configPath);
        Check(offFile.Contains("frame_generation = \"off\"") && c.CopyPreset()==beforeOff,
            "LMB persists implicit FG off even when the external launcher clears its environment");
        var offStamp=File.GetLastWriteTimeUtc(configPath);
        c.Save(true);
        Check(offFile==File.ReadAllText(configPath) && File.GetLastWriteTimeUtc(configPath)==offStamp,
            "unchanged LMB off does not rewrite the profile");
        File.WriteAllText(configPath,"[controls.bindings]\nY = \"G\"\n[graphics]\nupscaler = \"fsr\"\n[overrides]\nCUSTOM = \"local\"\n");
        c.InvalidateEngine(lmb);
        c["@meta.profile"]="high-end";c["@ui.perf_overlay"]="medium";c["@graphics.prewarm_tier"]="fast";
        var lmbCode=c.CopyPreset();
        Check(lmbCode.StartsWith("LMB-P1-") && c["@graphics.frame_generation"]=="2x","LMB profile materialized");
        sh.RedrawHere();
        Check(sh.rows.Any(r=>r.Setting.Key=="@graphics.frame_generator"),"LMB generator visible when enabled");
        c.Save();
        var toml=File.ReadAllText(configPath);
        Check(toml.Contains("perf_overlay = \"medium\"") && toml.Contains("prewarm_tier = \"fast\"") && toml.Contains("Y = \"G\"") &&
            toml.Contains("CUSTOM = \"local\"") && c.CopyPreset()==lmbCode,"LMB TOML round trip");
        c.InjectPreset(Configuration.ReadPreset(vodkaCode));
        Check(c.Runtime?.Id=="vodka" && c.CopyPreset()==vodkaCode,"Import switches to VODKA");
        c.InjectPreset(Configuration.ReadPreset(lmbCode));
        Check(c.Runtime?.Id=="lmb" && c.CopyPreset()==lmbCode && original.SequenceEqual(File.ReadAllBytes(c.At("options.ini"))),"Import switches to LMB only");
        try{Configuration.ReadPreset(lmbCode[..13]+"!"+lmbCode[14..]);throw new Exception("Invalid preset");}catch(InvalidDataException){}
        File.AppendAllText(configPath,"\n# F10\n");
        try{c.Save();throw new Exception("Missed F10 conflict");}catch(IOException){}
        c.InvalidateEngine(lmb);
        var full="LarpMoreBetter-0.7.0-hotfix2.zip";
        var release=new ModInfo("","","","",0,null,null,"","v0.7.0-hotfix2",null,null,null,[new(full.Replace(".zip","-dropin.zip"),1,""),new(full,2,"")],"");
        Check(EngineStore.Pick(lmb,release)?.Name==full,"LMB selects complete cumulative hotfix");
        sh.AdvancedSwitch.IsChecked=true;
        foreach(var index in Enumerable.Range(0,7)){
            sh.OpenCategory(index);
            if(index==1)sh.Render(Path.Combine(output,"lmb-graphics.png"),1440,900);
            Check(sh.rows.Count>0 && sh.rows.All(r=>r.Setting.Key.StartsWith('@') || index==Gear && r.Setting.Key=="launcher_language"),"LMB settings on "+index);
        }
        sh.AdvancedSwitch.IsChecked=false;
        Check(sh.EngineVersionsNow(lmb).SequenceEqual(new[]{"v0.7.0-experimental · Installed","v0.6.3 · Latest"}),"LMB menu marks 0.7 installed");
        Await(sh.InstallEngine(lmb,sh.EngineRelease(lmb,"v0.6.3")));
        Check(store.Record(lmb)?.Tag=="v0.6.3" && File.Exists(Path.Combine(lf,"bin","launch.ps1")) && c.PlayPlan().FileName.EndsWith("powershell.exe",StringComparison.OrdinalIgnoreCase),"Back to LMB 0.6.3");
        c.Undo();
        Check(c.Count==0,"Engine draft undone");
        // SixM and the LMB check stay on Ultimate 6 whatever is chosen.
        Check(c.Plan(true).FileName==c.Engine && c.Engine.Contains("Ultimate 6"),"SixM keeps the U6 engine");
        // Safety of the pieces.
        string bad=Path.Combine(output,"engine-unsafe.zip");
        using(var zip=ZipFile.Open(bad,ZipArchiveMode.Create)){ using var w=new StreamWriter(zip.CreateEntry("top/../../evil.exe").Open()); w.Write("x"); }
        bool refused=false;
        try{ EngineStore.Extract(bad,Path.Combine(output,"engine-unsafe"),1,null,CancellationToken.None); }catch(ModException){ refused=true; }
        Check(refused && !File.Exists(Path.Combine(output,"evil.exe")),"Unsafe archive path refused");
        const string d3d12="https://api.nuget.org/v3-flatcontainer/microsoft.direct3d.d3d12/1.620.2/microsoft.direct3d.d3d12.1.620.2.nupkg";
        Check(EngineStore.Agility(FixtureEngines.Script(d3d12,new string('a',64),new string('b',64))) is {} spec &&
            spec.Files.Any(f=>f.Name=="D3D12Core.dll" && f.Source=="build/native/bin/x64/D3D12Core.dll"),"D3D12 runtime read from VODKA's script");
        // A release's script cannot pick another package or write outside the D3D12 folder.
        foreach(var (label,script) in new[]{
            ("other package",FixtureEngines.Script("https://api.nuget.org/v3-flatcontainer/evil.pkg/1.0.0/evil.pkg.1.0.0.nupkg",new string('a',64),new string('b',64))),
            ("version mismatch",FixtureEngines.Script("https://api.nuget.org/v3-flatcontainer/microsoft.direct3d.d3d12/1.620.2/microsoft.direct3d.d3d12.1.0.0.nupkg",new string('a',64),new string('b',64))),
            ("query",FixtureEngines.Script(d3d12+"?x=1",new string('a',64),new string('b',64))),
            ("drive-relative name",FixtureEngines.Script(d3d12,new string('a',64),new string('b',64)).Replace("'LICENSE.txt'","'E:evil.dll'")),
            ("parent name",FixtureEngines.Script(d3d12,new string('a',64),new string('b',64)).Replace("'LICENSE.txt'","'..dll'")),
            ("executable",FixtureEngines.Script(d3d12,new string('a',64),new string('b',64)).Replace("'LICENSE.txt'","'run.exe'"))})
            Check(EngineStore.Agility(script)==null,"D3D12 runtime refused: "+label);
        Check(EngineStore.Agility(FixtureEngines.Script("https://example.com/x.nupkg",new string('a',64),new string('b',64)))==null &&
            EngineStore.Agility(FixtureEngines.Script("http://api.nuget.org/x.nupkg",new string('a',64),new string('b',64)))==null,"D3D12 runtime only from nuget.org over HTTPS");
        Check(!ModSource.AllowedRuntime(new Uri("https://api.nuget.org.example.com/x")) && ModSource.AllowedRuntime(new Uri("https://api.nuget.org/x")),"Runtime host allowlist");
        // Info panel and the advanced pages.
        sh.ShowEngineFor(vodka);
        sh.Render(Path.Combine(output,"engines-info.png"),1440,900);
        Check(sh.InfoBody.Children.OfType<TextBlock>().Any(t=>t.Text=="VODKA"),"Engine details on the right");
        sh.AdvancedSwitch.IsChecked=true;
        Check(sh.showAdvanced && sh.CategoryStrip.Visibility==Visibility.Visible && sh.TitleText.Text=="SETTINGS" && File.ReadAllText(c.At("launcher-view.txt"))=="advanced","Advanced switch shows the tabs");
        sh.Render(Path.Combine(output,"engines-advanced.png"),1440,900);
        Check(new Shell(c).showAdvanced,"Advanced switch remembered");
        sh.AdvancedSwitch.IsChecked=false;
        Check(!sh.showAdvanced && sh.CategoryStrip.Visibility==Visibility.Collapsed && !sh.advanced,"Advanced switch hides the tabs again");
        sh.Render(Path.Combine(output,"engines-small.png"),800,600);
        // Removing keeps the saves.
        string? savesAt=null;
        Click(sh.engineCards["vodka"]);
        sh.RemoveEngineNow(vodka);
        savesAt=Directory.EnumerateDirectories(store.Dir,"vodka-saves-*").FirstOrDefault();
        Check(!Directory.Exists(vf) && store.Record(vodka)==null && savesAt!=null && File.ReadAllText(Path.Combine(savesAt,"slot1.sav"))=="save" &&
            File.ReadAllText(Path.Combine(savesAt,"Local","settings"))=="local" && c.Runtime?.Id=="u6","Remove keeps saves and local settings");
        sh.RemoveEngineNow(lmb);
        sh.ChooseEngine(u6);
        sh.ConfirmEngine=null;
        Check(c.Runtime?.Id=="u6" && store.Chosen.Id=="u6" && sh.rows.Count==sh.Quick.Length && sh.PlayText.Text=="Play","Back on Ultimate 6");
    }

    static void CheckMods(Shell browser,Configuration c,string output) {
        Rect Place(FrameworkElement e)=>e.TransformToAncestor(browser.Layout).TransformBounds(new Rect(e.RenderSize));
        browser.AnimateCoffee();
        var light=browser.coffeeLight;
        Check(light!=null && browser.CoffeeGlint.Stroke==light && browser.CoffeeHalo.Stroke==light && light.RadiusX<=20,"Ko-fi light");
        // Freeze the light on the top edge for a still frame of the glow.
        light!.BeginAnimation(RadialGradientBrush.CenterProperty,null);
        light.BeginAnimation(RadialGradientBrush.GradientOriginProperty,null);
        light.Center=light.GradientOrigin=new Point(64,1);
        browser.Render(Path.Combine(output,"kofi-top.png"),1280,800);
        light.Center=light.GradientOrigin=new Point(156,25);
        browser.Render(Path.Combine(output,"kofi-corner.png"),1280,800);
        browser.AnimateCoffee();
        // The library reads GitHub through a fixture source here; the live check is --verify-mods-live.
        var fixture=new FixtureMods();
        browser.ModsTestSource=fixture;
        browser.ModsTestFolder=Path.Combine(c.Root,"mods-data");
        browser.ModsTestLocal=Path.Combine(c.Root,"localappdata","larp","mods");
        bool shown=browser.showAdvanced;
        browser.SetAdvancedView(true);
        browser.Fit(1280,800);
        var launcherTab=Place(browser.Simple);
        var launcherTitle=Place(browser.TitleBand);
        browser.SetAdvancedView(shown);
        browser.Fit(1280,800);
        Click(browser.ModsTab);
        Check(browser.ModsVisible && !browser.OnlineVisible && browser.ModsPage.Content is ModsWindow && (string)browser.ModsTab.Tag=="active","Mods page opens");
        var mods=(ModsWindow)browser.ModsPage.Content;
        browser.Fit(1280,800);
        var tab=Place(mods.LibraryTab);
        Check(Math.Abs(tab.Top-launcherTab.Top)<.6 && Math.Abs(tab.Height-launcherTab.Height)<.6 && Math.Abs(tab.Left-launcherTab.Left)<.6,
            $"Mods tabs on the Launcher tab line {tab} {launcherTab}");
        var title=Place(mods.TitleBand);
        Check(Math.Abs(title.Top-launcherTitle.Top)<.6 && Math.Abs(title.Height-launcherTitle.Height)<.6,$"Mods title in the Launcher title band {title} {launcherTitle}");
        Check(mods.Loading.IsCompletedSuccessfully,"Library loaded from the fixture source");
        Check(mods.Catalog.Select(m=>m.Repo).SequenceEqual(new[]{"Villain-GH/Villain-Wear","AntiDajjal/m0-mod-menu","letilav0/VISE"}) &&
            mods.Catalog.All(m=>m.Valid) && mods.Catalog.Select(m=>m.Title).SequenceEqual(new[]{"Villain Wear","M0 Mod Menu","VISE"}),"Shipped library entries");
        Check(mods.Cards.Children.Count==3 && mods.Catalog.All(m=>mods.Info(m)?.Description.StartsWith("Fixture")==true) &&
            mods.Catalog.All(m=>mods.State(m) is {Enabled:true} st && st.Label==Loc.T("Install","Installieren")),"Cards show live description and install");
        foreach(var m in mods.Catalog){ Hit(m,mods.InstallButtons[m.Repo]); }
        mods.Search.Text="trainer";
        Check(mods.Cards.Children.Count==1,"Library search uses the live description");
        mods.Search.Text="";
        foreach(var (w,h) in new[]{(580,420),(1280,800),(2560,1440)})browser.Render(Path.Combine(output,$"mods-{w}.png"),w,h);
        var vise=mods.Catalog[2];
        Click(mods.EntryButtons[vise.Repo]);
        browser.Fit(1280,800);
        Check(mods.DetailVisible && mods.HeroTitle.Text=="VISE" && mods.ReadmeBody.Children.Count>3 && mods.Facts.Children.Count>=6 && mods.Facts.Children.OfType<StackPanel>().Count(p=>p.Children.OfType<Button>().Any())==1 &&
            (string)mods.HeroGitHub.Tag=="https://github.com/letilav0/VISE" &&
            !mods.ReadmeBody.Children.OfType<Button>().Any(),"Mod page with hero strip, details and README, repository link only in the hero");
        Hit(vise,mods.HeroInstall);
        browser.Render(Path.Combine(output,"mods-detail.png"),1280,800);
        browser.Render(Path.Combine(output,"mods-detail-2560.png"),2560,1440);

        // Install, update and remove against the sandbox engine with the real recipes.
        var installer=mods.Installer!;
        string root=installer.EngineRoot, bin=Path.Combine(root,"bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin,"xinput1_4.dll"),"foreign proxy");
        File.WriteAllText(Path.Combine(bin,"vise.ini"),"[vise]\nuser = kept\n");
        void Install(ModEntry m)=>Task.Run(()=>installer.Install(m,mods.Info(m)!,fixture,null,CancellationToken.None)).GetAwaiter().GetResult();
        foreach(var m in mods.Catalog)Install(m);
        Check(mods.Catalog.Select(installer.Package).Distinct(StringComparer.OrdinalIgnoreCase).Count()==mods.Catalog.Count &&
            mods.Catalog.All(m=>File.Exists(installer.Package(m)) && Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(installer.Package(m))))==installer.Load()[m.Repo].ArchiveSha256),
            "Each mod has a separate verified archive");
        string At(string rel)=>installer.Resolve(rel);
        foreach(var rel in new[]{"local/villain-wear.dll","local/villain-wear-meshpatch-fur/index.tsv","local/villain-wear-render.txt","local/villain-wear-licenses/NOTICE.md",
            "local/M0ModMenu.dll","local/trainer/rvas.json","local/trainer/names.json","bin/xinput1_4.dll","bin/vise_core.dll","bin/ViceHook.dll",
            "bin/plugins/vise-menu.asi","bin/profiles/1.0.2.1.json","bin/scripts/hello.luau","bin/vise-licenses/VISE.txt"})
            Check(File.Exists(At(rel)),"Installed "+rel);
        Check(File.ReadAllText(At("bin/xinput1_4.dll"))=="vise proxy" && File.ReadAllText(At("bin/vise.ini")).Contains("user = kept") &&
            !File.Exists(At("bin/Install-VISE.cmd")) && !File.Exists(At("local/install.bat")) &&
            !Directory.Exists(Path.Combine(root,"mods")) && installer.LocalMods.StartsWith(c.Root,StringComparison.OrdinalIgnoreCase) && !File.Exists(At("bin/sdk/x.h")),"Only listed files, user settings kept");
        Check(installer.Load().Count==3 && mods.Catalog.All(m=>mods.State(m).Label==Loc.T("Remove","Entfernen")),"Install records");
        mods.ApplyTexts();
        browser.Render(Path.Combine(output,"mods-detail-installed.png"),1280,800);
        Click(mods.InstalledTab);
        browser.Fit(1280,800);
        Check(mods.InstalledVisible && mods.InstalledList.Children.Count>=3,"Installed tab lists library mods");
        browser.Render(Path.Combine(output,"mods-installed.png"),1280,800);
        // A newer release replaces the files and drops what it no longer ships.
        var m0=mods.Catalog[1];
        fixture.Release(m0,"v9.0.0",names:false);
        mods.Load(true).GetAwaiter().GetResult();
        Check(mods.State(m0).Label==Loc.T("Update","Aktualisieren"),"Update offered");
        Install(m0);
        Check(!File.Exists(At("local/trainer/names.json")) && installer.Load()[m0.Repo].Tag=="v9.0.0","Update replaces files");
        // Refusals: wrong checksum, unsafe path, unsigned code, foreign hosts.
        string Refused(Action act){ try{act();}catch(Exception e) when(e is ModException or AggregateException){ return e.GetBaseException().Message; } throw new InvalidOperationException("Accepted unsafe mod"); }
        fixture.Release(m0,"v9.1.0",names:true,corrupt:true);
        mods.Load(true).GetAwaiter().GetResult();
        Check(Refused(()=>Install(m0)).Contains("Checksum") && installer.Load()[m0.Repo].Tag=="v9.0.0","Checksum mismatch refused");
        fixture.Release(m0,"v9.2.0",names:true,escape:true);
        mods.Load(true).GetAwaiter().GetResult();
        Check(Refused(()=>Install(m0)).Contains("Unsafe path") && !File.Exists(Path.Combine(root,"..","evil.dll")),"Path outside the archive refused");
        var villain=mods.Catalog[0];
        fixture.Release(villain,"v0.3.0",unlisted:true);
        mods.Load(true).GetAwaiter().GetResult();
        Check(Refused(()=>Install(villain)).Contains("No published checksum"),"Unlisted code refused");
        Check(!ModSource.Allowed(new Uri("http://github.com/a")) && !ModSource.Allowed(new Uri("https://example.org/a")) &&
            !ModSource.Allowed(new Uri("https://u@github.com/a")) && !ModSource.Allowed(new Uri("https://github.com:8443/a")) &&
            ModSource.Allowed(new Uri("https://objects.githubusercontent.com/a")) && ModSource.Allowed(new Uri("https://api.github.com/repos")),"Only GitHub over HTTPS");
        // A hostile README (quadratic for these patterns) ends within the time limit instead of freezing.
        var clock=System.Diagnostics.Stopwatch.StartNew();
        ModMarkdown.Parse(string.Concat(Enumerable.Repeat("<!--[[<h1 <img ",40000)));
        ModMarkdown.Picture(string.Concat(Enumerable.Repeat("<img ![x](",40000)),"o/r","main");
        Check(clock.Elapsed<TimeSpan.FromSeconds(10),$"Hostile README handled in {clock.ElapsedMilliseconds} ms");
        // A saved list stays valid when the PC clock is turned back; a fresh one may not be dated ahead.
        long ahead=long.Parse(DateTime.UtcNow.AddDays(30).ToString("yyyyMMdd")+"01");
        Check(!CatalogFeed.Plausible(ahead) && CatalogFeed.Plausible(ahead,fresh:false) && !CatalogFeed.Plausible(20261218011,fresh:false),"Catalog sequence rules");
        var blocks=ModMarkdown.Parse("<p align=\"center\"><img src=\"x.png\"></p>\n# Title\nSome **bold** [link](https://x) text.\n- one\n| a | b |\n|---|---|\n| c | d |\n```\ncode\n```");
        Check(blocks.Select(b=>b.Kind).SequenceEqual(new[]{ModMarkdown.Kind.Heading1,ModMarkdown.Kind.Paragraph,ModMarkdown.Kind.Bullet,ModMarkdown.Kind.Bullet,ModMarkdown.Kind.Bullet,ModMarkdown.Kind.Code}) &&
            blocks[1].Text=="Some **bold** link text." && blocks.All(b=>!b.Text.Contains('<')),"README reading view");
        var noisy=ModMarkdown.Parse("[Install](#a) · [Controls](#b) · [Discord](https://d)\n\n**English** | [Русский](r.md) | [Türkçe](t.md)\n\nReal text stays.\n\n> [!TIP]\n> Join our Discord\n\n## Building from Source\nmake all\n\n## Controls\n- F4 opens the menu");
        Check(noisy.Select(b=>b.Text).SequenceEqual(new[]{"Real text stays.","Controls","F4 opens the menu"}),"README noise, callouts and developer sections removed");
        Check(ModMarkdown.Picture("[![b](https://img.shields.io/x.svg)](y) <img src=\"docs/banner.jpg\">","o/r","main")?.AbsoluteUri=="https://raw.githubusercontent.com/o/r/main/docs/banner.jpg" &&
            ModMarkdown.Picture("![a](https://example.org/a.png)","o/r","main")==null,"README picture from GitHub only");
        // Removing restores what the mods replaced and keeps user files.
        foreach(var m in mods.Catalog)installer.Uninstall(m);
        Check(mods.Catalog.All(m=>!File.Exists(installer.Package(m))),"Owned packages cleaned on uninstall");
        Check(installer.Load().Count==0 && File.ReadAllText(At("bin/xinput1_4.dll"))=="foreign proxy" && File.ReadAllText(At("bin/vise.ini")).Contains("user = kept") &&
            !File.Exists(At("local/villain-wear.dll")) && !Directory.Exists(At("local/trainer")) && !Directory.Exists(At("bin/plugins")) &&
            !Directory.Exists(At("local/villain-wear-meshpatch-fur")),"Remove restores the engine");
        File.Delete(At("bin/xinput1_4.dll"));File.Delete(At("bin/vise.ini"));
        // A dependency installed for a bad payload must be rolled back, including a replaced proxy.
        var recipes=ModsWindow.Embedded();
        var script=recipes.Single(m=>m.Repo=="Agnaren/agiis-euphoria");
        var bad=script with{Package=script.Package! with{Sha256=new string('0',64)}};
        File.WriteAllText(At("bin/xinput1_4.dll"),"original");
        var scriptInfo=fixture.Script(script);
        void WithLoader(ModEntry m)=>Task.Run(()=>installer.InstallWithDependency(m,scriptInfo,vise,mods.Info(vise),fixture,null,CancellationToken.None)).GetAwaiter().GetResult();
        var pinned=script with{Package=script.Package! with{Bytes=scriptInfo.Assets[0].Size,Sha256=fixture.ScriptHash}};
        Check(Refused(()=>WithLoader(bad with{Package=bad.Package! with{Bytes=scriptInfo.Assets[0].Size}})).Contains("Checksum mismatch") &&
            installer.Load().Count==0 && File.ReadAllText(At("bin/xinput1_4.dll"))=="original","Bad package restores pre-install state");
        WithLoader(pinned);
        Check(File.Exists(At("bin/scripts/agiis_euphoria.luau")) && installer.Load().Count==2,"Automatic VISE installation");
        Check(Refused(()=>installer.Uninstall(vise)).Length>0 && installer.Load().Count==2,"Cannot remove a required loader");
        installer.Uninstall(script);
        installer.Uninstall(vise);
        File.Delete(At("bin/xinput1_4.dll"));
        Check(!ModSource.PackageAddress(new Uri("https://gitlab.com.evil.example/a")) &&
            !ModSource.PackageAddress(new Uri("https://lucia.st/a")) &&
            !ModSource.PackageAddress(new Uri("https://u@git.gtahub.st/a")) &&
            !ModSource.PackageAddress(new Uri("http://gitlab.com/a")),"Package host limits");
        // Plugins placed by hand appear in the Installed tab.
        string folder=mods.Folders[0];
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder,"FixturePlugin.asi"),"test fixture, never loaded");
        File.WriteAllText(Path.Combine(folder,"notes.txt"),"not a plugin");
        mods.ApplyTexts();
        Check(ModsWindow.Plugins([folder]).Select(f=>f.Name).SequenceEqual(new[]{"FixturePlugin.asi"}) && mods.InstalledList.Children.Count==1,"Installed plugin list");
        Click(browser.LauncherTab);
        browser.Fit(1280,800);
        Check(!browser.ModsVisible && browser.Modes.Visibility==Visibility.Visible && browser.MainPanel.Visibility==Visibility.Visible &&
            (string)browser.LauncherTab.Tag=="active" && (string)browser.ModsTab.Tag!="active","Return from Mods");
        File.Delete(Path.Combine(folder,"FixturePlugin.asi"));
        File.Delete(Path.Combine(folder,"notes.txt"));

        // Offscreen windows report IsVisible=false; check enabled, laid out and inside the page instead.
        void Hit(ModEntry m,Button b){
            var r=Place(b);
            Check(b.IsEnabled && b.ActualWidth>0 && Place(mods.Pages).Contains(r),$"Button for {m.Title} {r}");
        }
    }

    void Fit(int w,int h){
        ResizeContent(w,h); Layout.Measure(new Size(w,h));Layout.Arrange(new Rect(0,0,w,h)); Layout.UpdateLayout();
        string size=$"{w}×{h}";
        Check(Layout.ActualWidth<=w+1 && Layout.ActualHeight<=h+1,"Window overflow "+size);

        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(Layout).TransformBounds(new Rect(element.RenderSize));
        var viewport=new Rect(-1,-1,w+2,h+2);
        if(previewMode!=0) {
            Check(viewport.Contains(Bounds(PreviewPanel)) && viewport.Contains(Bounds(PreviewBar)),"F9 overflow "+size);
            Check(!Bounds(PreviewPanel).IntersectsWith(Bounds(PreviewBar)),"F9 controls overlap "+size);
            return;
        }
        void Hit(System.Windows.Controls.Primitives.ButtonBase button) {
            var p=button.TranslatePoint(new Point(button.ActualWidth/2,button.ActualHeight/2),Layout);
            DependencyObject? target=null;
            // The low-level visual API also returns collapsed visuals. Match WPF input routing.
            VisualTreeHelper.HitTest(Layout,element=>element is UIElement ui &&
                (ui.Visibility!=Visibility.Visible || !ui.IsHitTestVisible)
                ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
                hit=>{target=hit.VisualHit;return HitTestResultBehavior.Stop;},new PointHitTestParameters(p));
            string chain="";
            while(target!=null && target!=button) {
                chain+=target.GetType().Name+"."+(target as FrameworkElement)?.Name+" ";
                target=VisualTreeHelper.GetParent(target);
            }
            Check(target==button,"Hit target failed "+button.Content+" at "+size+" "+p+" " +chain+" stage "+Stage.Visibility+" "+PreviewLayer.Visibility);
        }
        Hit(Zoom);
        // The bug report is modal: the window buttons stay usable, its card holds everything else.
        if(ReportLayer.Visibility==Visibility.Visible){
            Hit(CloseButton);
            var card=(FrameworkElement)ReportLayer.Children[0];
            Check(viewport.Contains(Bounds(card)),"Report card overflow "+size);
            var buttons=FindButtons(card).Where(b=>b is Button or System.Windows.Controls.Primitives.ToggleButton).ToList();
            var tabs=buttons.Where(b=>b.Style==FindResource("Tab")).ToList();
            if(tabs.Count>0) {
                var scroll=((DockPanel)((Border)card).Child).Children.OfType<ScrollViewer>().Single();
                var area=Bounds(scroll);
                Check(tabs.Count==BugReport.Categories.Length && scroll.ScrollableWidth==0 &&
                    tabs.All(b=>Bounds(b).Left>area.Left && Bounds(b).Right<area.Right &&
                        b.DesiredSize.Width<=b.ActualWidth+b.Margin.Left+b.Margin.Right+.1),
                    "Clipped report category "+size);
                Check(buttons.OfType<Button>().Except(tabs).All(b=>Bounds(b).Top>=area.Bottom-.1),"Report actions overlap form "+size);
            }
            foreach(var b in buttons)if(b.Visibility==Visibility.Visible)Hit(b);
            return;
        }
        if(OnlineVisible && OnlinePage.Content is OnlineWindow overlay && overlay.Connecting.Visibility==Visibility.Visible){
            Hit(overlay.SixCancel);
            Check(Bounds(overlay.Connecting).Contains(Bounds(Sidebar)),"Connection dialog coverage");
            return;
        }
        Hit(LauncherTab);Hit(Multiplayer);Hit(ModsTab);Hit(ReportButton);Hit(NightSwitch);Hit(UpdateButton);Hit(FluxerButton);
        var selectedMode=OnlineVisible?Multiplayer:ModsVisible?ModsTab:LauncherTab;
        Check(new[]{LauncherTab,Multiplayer,ModsTab}.Count(b=>(string)b.Tag=="active")==1,"One active sidebar section "+size);
        Check(selectedMode.Background is SolidColorBrush fill && fill.Color==Colors.White &&
            selectedMode.BorderThickness==new Thickness(0),"Current section must be white without a border "+size);
        var panel=Bounds(Sidebar);
        var pageBounds=Bounds(OnlineVisible && OnlinePage.Content is OnlineWindow pageView?pageView.Pages:
            ModsVisible && ModsPage.Content is ModsWindow modsView?modsView.Pages:MainPanel);
        Check(panel.Left>0 && panel.Top>0 && panel.Bottom<h && panel.Right<pageBounds.Left,"Floating sidebar bounds "+size);
        Check(panel.Contains(Bounds(LauncherTab)) && panel.Contains(Bounds(Multiplayer)) && panel.Contains(Bounds(ModsTab)) &&
            Bounds(LauncherTab).Bottom<=Bounds(Multiplayer).Top+.01 && Bounds(Multiplayer).Bottom<=Bounds(ModsTab).Top+.01,"Sidebar choices overlap "+size);
        foreach(var choice in new[]{LauncherTab,Multiplayer,ModsTab}){
            var label=(FrameworkElement)choice.Content;
            Check(label.DesiredSize.Width<=choice.ActualWidth && panel.Contains(Bounds(label)),"Clipped navigation label "+size);
        }
        var update=Bounds(UpdateButton);
        var theme=Bounds(NightSwitch);
        Check(Bounds(ModsTab).Bottom<=theme.Top && theme.Bottom<=update.Top+.01 &&
            Rect.Inflate(panel,.01,.01).Contains(theme) && NightLabel.DesiredSize.Width<=NightLabel.ActualWidth+.01,
            "Theme switch overlaps or clips "+size);
        var report=Bounds(ReportButton);
        Check(Math.Abs(Bounds(ReportDivider).Bottom-report.Bottom)<.1 && Bounds(ReportLabel).Bottom<Bounds(ReportDivider).Top &&
            ReportLabel.DesiredSize.Width<=ReportButton.ActualWidth+.01 && Math.Abs(report.Bottom-theme.Top)<.1,
            $"Report label or separator misaligned {size} {report} {Bounds(ReportDivider)} {Bounds(ReportLabel)} {theme}");
        Check(Bounds(ArtPanel).Bottom<=report.Top+.01 && Bounds(ArtPanel).Top>=Bounds(ModsTab).Bottom-.01,
            "Sidebar artwork under controls "+size);
        var footer=Bounds(Coffee);
        var fluxer=Bounds(FluxerButton);
        Check(update.Bottom<=fluxer.Top+.01 && fluxer.Bottom<footer.Top &&
            Math.Abs(fluxer.Left-footer.Left)<.1 && Math.Abs(fluxer.Width-footer.Width)<.1 &&
            FluxerContent.DesiredSize.Width<=140 && FluxerLabel.ActualWidth>0 &&
            Rect.Inflate(fluxer,.01,.01).Contains(Bounds(FluxerContent)),"Fluxer button clipped or out of order "+size);
        Check(update.Top>Bounds(ModsTab).Bottom && update.Bottom<=footer.Top+.01 &&
            Rect.Inflate(panel,.01,.01).Contains(update),"Updater outside sidebar "+size);
        Check(UpdateTitle.ActualWidth>0 && (UpdateStatus.Visibility==Visibility.Collapsed || UpdateStatus.ActualWidth>0),"Updater labels missing "+size);
        Check(!UpdateStatus.Text.Contains("Local updates",StringComparison.OrdinalIgnoreCase) &&
            !UpdateStatus.Text.Contains("Lokale Updates",StringComparison.OrdinalIgnoreCase),"Legacy local updates label must stay removed "+size);
        Check(Math.Abs(h-panel.Bottom-panel.Top)<.1,"Uneven sidebar margins "+size);
        Check(Bounds(Brand).Bottom<Bounds(LauncherTab).Top,"Logo overlaps navigation "+size);
        Check(Rect.Inflate(panel,.01,.01).Contains(footer) && footer.Top>Bounds(ModsTab).Bottom &&
            Math.Abs(footer.Bottom-panel.Bottom)<.1,$"Coffee footer position {size} {footer} in {panel}");
        if(OnlineVisible && OnlinePage.Content is OnlineWindow online){
            if(online.Backends.IsEnabled && online.Backends.Visibility==Visibility.Visible){
                Hit(online.DirectoryTab);
                Hit(online.ProfileShortcut);Hit(online.LobbyTab);
                if(online.DirectoryView.Visibility==Visibility.Visible){Hit(online.JoinTab);Hit(online.FilterButton);}
            }
            CheckOnlineLayers();
            return;
        }
        if(ModsVisible && ModsPage.Content is ModsWindow mods){
            Hit(mods.LibraryTab);Hit(mods.InstalledTab);
            if(mods.InstalledVisible){Hit(mods.OpenFolder);Hit(mods.Refresh);}
            foreach(var layer in new FrameworkElement[]{Modes,MainPanel,InfoPanel,Tools,Actions,OnlinePage})
                Check(layer.Visibility==Visibility.Collapsed,$"Launcher layer {layer.Name} visible in Mods");
            Check(viewport.Contains(Bounds(mods.Pages)),"Mods page overflow "+size);
            return;
        }
        Hit(AdvancedSwitch);
        var launcher=Bounds(LauncherTab);
        if(showAdvanced){
            Hit(Simple);Hit(Advanced);
            var category=Bounds(Simple);
            Check(Math.Abs(category.Top+category.Height/2-launcher.Top-launcher.Height/2)<.1,"Navigation alignment "+size);
            Check(launcher.Height>category.Height && Bounds(Multiplayer).Height>category.Height,"Sidebar hit areas "+size);
        }else Check(CategoryStrip.Visibility==Visibility.Collapsed && Bounds(TitleBand).Bottom<launcher.Bottom,"Quick start without tabs "+size);
        if(EnginePanel.Visibility==Visibility.Visible){
            var engines=Bounds(EnginePanel);
            Check(viewport.Contains(engines) && engines.Bottom<=Bounds(Scroller).Top+.5 && engines.Top>=Bounds(Modes).Bottom-.5,$"Engine row placement {size} {engines}");
            var shown=engineCards.Values.Where(card=>card.IsEnabled).ToArray();
            Check(shown.Length==Math.Min(CardsPerView,engineCards.Count),"Three wide engine cards "+size);
            foreach(var arrow in new[]{EnginePrevious,EngineNext}.Where(a=>a.Visibility==Visibility.Visible)){
                Hit(arrow);
                Check(!Bounds(arrow).IntersectsWith(Bounds(EngineCards)),"Arrow outside engine cards "+size);
            }
            foreach(var card in shown){
                Hit(card);
                Check(card.ActualWidth>=175 && Rect.Inflate(Bounds(EngineCards),.5,.5).Contains(Bounds(card)),
                    $"Engine card size {size} {card.ActualWidth}");
            }
        }
        if(!running)Hit(Play);
        if(!advanced && cfg.IsLmb) {
            Check(loaded && rows.Count==Quick.Length && Rect.Inflate(Bounds(Scroller),.01,.01).Contains(Bounds(rows[^1].Field)),
                $"Quick rows clipped {size} loaded={loaded} quick={Quick.Length} row={rowHeight} actual={rows[^1].Box.ActualHeight} target={rows[^1].Box.Height} scroller={Bounds(Scroller)} last={Bounds(rows[^1].Field)}");
            Hit(rows[^1].Field);
        }
        if(advanced)foreach(var tab in nav)Hit(tab);
        if(BetaTab.Visibility==Visibility.Visible && showAdvanced)Hit(BetaTab);
        if(rows.Count>0 && Scroller.VerticalOffset<1 && selected==0){
            Hit(rows[0].Field);
            if(rows[0].Scale==null && rows[0].Options.Length>1){Hit(rows[0].Previous);Hit(rows[0].Next);}
        }
        foreach(var part in new FrameworkElement[]{Modes,WindowButtons,MainPanel,Tools,Actions,Scroller}) {
            Check(viewport.Contains(Bounds(part)),$"{part.Name} overflow at {size} {Bounds(part)}");
        }
        Check(Bounds(Actions).Left>Bounds(Tools).Right,"Action overlap "+size);
        if(InfoPanel.Visibility==Visibility.Visible){
            var info=Bounds(InfoPanel);
            Check(viewport.Contains(info),"Info panel overflow "+size+" "+info);
            Check(info.Left>=Bounds(Scroller).Right+20 && info.Bottom<=Bounds(Actions).Top+1 && info.Top>=Bounds(Modes).Bottom,"Info panel overlap "+size+" "+info);
        }
        Check(Bounds(Modes).Right<Bounds(WindowButtons).Left,
            $"Caption overlap {size} modes={Bounds(Modes)} buttons={Bounds(WindowButtons)}");
        Check(Bounds(Scroller).Bottom<=Bounds(Actions).Top && Bounds(Scroller).Top>=Bounds(Modes).Bottom,"Controls overlap "+size);
        foreach(var r in rows) {
            Check(r.Field.ActualWidth<=Rows.Width+1 && r.Name.ActualWidth>0 && r.Value.ActualWidth>0,"Row overflow "+r.Setting.Key);
        }
        if(!advanced)Check(Scroller.ScrollableHeight<.1,"Simple not fully visible "+size);
        if(advanced) {
            for(int i=1;i<nav.Count;i++)Check(Bounds(nav[i-1]).Right<=Bounds(nav[i]).Left+.1,"Tab overlap "+size);
            Check(Bounds(nav[^1]).Right<=Bounds(WindowButtons).Left,"Tabs cut off "+size);
        }
    }
    void SimulateWheel(int delta) {
        var e=new MouseWheelEventArgs(Mouse.PrimaryDevice,0,delta){RoutedEvent=Mouse.PreviewMouseWheelEvent};
        Layout.RaiseEvent(e);
        Check(e.Handled,"Wheel not handled");
    }
    void Render(string path,int w,int h,bool checkBlend=false) {
        Fit(w,h);
        var png=Png(Layout,w,h);
        File.WriteAllBytes(path,png);
        if(!checkBlend)return;

        // Check the rendered transition, including WPF rounding at fractional scales.
        using var stream=new MemoryStream(png);
        var frame=BitmapFrame.Create(stream,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);
        var pixels=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
        var art=ArtPanel.TransformToAncestor(Layout).TransformBounds(new Rect(ArtPanel.RenderSize));
        int left=(int)art.Left+4, stride=((int)art.Width-8)*4;
        void CheckEdge(double edge,int direction,int depth) {
            var outside=new byte[stride];
            var inside=new byte[stride];
            int y=(int)Math.Floor(edge)-direction;
            void Read(int row,byte[] line)=>pixels.CopyPixels(new Int32Rect(left,row,stride/4,1),line,stride,0);
            Read(y,outside);
            for(int i=1;i<=depth+1;i++){
                Read(y+direction*i,inside);
                int delta=0;
                for(int j=0;j<stride;j++)delta+=Math.Abs(inside[j]-outside[j]);
                Check(delta<stride/4*3*12,$"Sidebar seam at y={y}, step {i} in {Path.GetFileName(path)}");
            }
        }
        CheckEdge(art.Top,1,(int)(art.Height*.04));
        CheckEdge(art.Bottom,-1,(int)(art.Height*.02));
    }

    // Debug: render both views at the given device-independent sizes.
    internal static int RenderSizes(string output,string[] sizes){
        var sandbox=Path.Combine(output,"tests","U6 render "+Guid.NewGuid().ToString("N"));
        var c=new Configuration(sandbox);
        Directory.CreateDirectory(c.At("data","7952987A"));Directory.CreateDirectory(c.At("bin"));
        File.WriteAllText(c.At("options.ini"),"frame_rate = 60\n");
        File.WriteAllText(c.At("game-dir.txt"),sandbox);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        File.WriteAllText(FixtureEngine(c),"fixture");
        c.Load();
        var sh=new Shell(c);
        foreach(var size in sizes){
            var parts=size.Split('x');int w=int.Parse(parts[0]),h=int.Parse(parts[1]);
            Click(sh.Simple);sh.Render(Path.Combine(output,$"render-simple-{w}x{h}.png"),w,h);
            Click(sh.Advanced);sh.Render(Path.Combine(output,$"render-advanced-{w}x{h}.png"),w,h);
        }
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h,out WINRECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h,out WINRECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,IntPtr pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AttachThreadInput(uint a,uint b,bool attach);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    // Debug only: release the foreground lock the way a user's click would.
    static void TakeForeground(Window w){
        var h=new System.Windows.Interop.WindowInteropHelper(w).Handle;
        uint fgThread=GetWindowThreadProcessId(GetForegroundWindow(),IntPtr.Zero), me=GetCurrentThreadId();
        AttachThreadInput(fgThread,me,true);
        BringWindowToTop(h);SetForegroundWindow(h);
        AttachThreadInput(fgThread,me,false);
    }
    struct WINRECT{public int L,T,R,B; public override string ToString()=>$"{L},{T} {R-L}x{B-T}";}
    // Debug: open the real window maximized, log geometry and capture the screen.
    internal static int Live(string output,int monitor){
        var sandbox=Path.Combine(output,"tests","U6 live "+Guid.NewGuid().ToString("N"));
        var c=new Configuration(sandbox);
        Directory.CreateDirectory(c.At("data","7952987A"));Directory.CreateDirectory(c.At("bin"));
        File.WriteAllText(c.At("options.ini"),"frame_rate = 60\n");
        File.WriteAllText(c.At("game-dir.txt"),sandbox);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        File.WriteAllText(FixtureEngine(c),"fixture");
        c.Load();
        var sh=new Shell(c);
        var log=new StringBuilder();
        var screens=System.Windows.Forms.Screen.AllScreens;
        var scr=screens[Math.Min(monitor,screens.Length-1)];
        sh.WindowStartupLocation=WindowStartupLocation.Manual;
        sh.Left=scr.WorkingArea.Left+100;sh.Top=scr.WorkingArea.Top+100;
        sh.ContentRendered+=async (_,_)=>{
            void Snap(string tag){
                var h=new System.Windows.Interop.WindowInteropHelper(sh).Handle;
                GetWindowRect(h,out var wr);GetClientRect(h,out var cr);
                var dpi=VisualTreeHelper.GetDpi(sh);
                log.AppendLine($"{tag}: full={sh.fullscreen} fg={GetForegroundWindow()==h} active={sh.IsActive} topmost={sh.Topmost} state={sh.WindowState} win={wr} client={cr} dpi={dpi.DpiScaleX} actual={sh.ActualWidth}x{sh.ActualHeight} layout={sh.Layout.ActualWidth}x{sh.Layout.ActualHeight} margin={sh.Layout.Margin} scale={sh.UiScale.ScaleX:F3} screen={scr.Bounds} work={scr.WorkingArea}");
                using var bmp=new System.Drawing.Bitmap(scr.Bounds.Width,scr.Bounds.Height);
                using(var g=System.Drawing.Graphics.FromImage(bmp))g.CopyFromScreen(scr.Bounds.Left,scr.Bounds.Top,0,0,bmp.Size);
                bmp.Save(Path.Combine(output,$"live-{tag}.png"));
            }
            await Task.Delay(700);Snap("normal");
            TakeForeground(sh);await Task.Delay(300);sh.Maximize(sh,new RoutedEventArgs());await Task.Delay(1200);Snap("max");
            Click(sh.Advanced);await Task.Delay(500);Snap("max-adv");
            sh.Maximize(sh,new RoutedEventArgs());await Task.Delay(500);Snap("restored");
            sh.WindowState=WindowState.Maximized;await Task.Delay(900);Snap("system-max");
            sh.ToggleFullscreen();await Task.Delay(500);Snap("restored2");
            File.WriteAllText(Path.Combine(output,"live.txt"),log.ToString());
            sh.Close();
        };
        sh.Closing-=sh.ClosingApp;
        Application.Current.Run(sh);
        return 0;
    }

    // Debug: the info panel for each of `keys`, at 1920 × 1080.
    internal static int RenderPanels(string output,string[] keys){
        var sandbox=Path.Combine(output,"tests","U6 panels "+Guid.NewGuid().ToString("N"));
        var c=new Configuration(sandbox);
        Directory.CreateDirectory(c.At("data","7952987A"));Directory.CreateDirectory(c.At("bin"));
        File.WriteAllText(c.At("options.ini"),"frame_rate = 60\n");
        File.WriteAllText(c.At("game-dir.txt"),sandbox);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        File.WriteAllText(FixtureEngine(c),"fixture");
        c.Load();
        var sh=new Shell(c);
        Click(sh.Advanced);
        foreach(var item in keys){
            var parts=item.Split('=');
            var s=Catalog.Keys[parts[0]];
            if(parts.Length>1)c[parts[0]]=parts[1];
            sh.Navigate(s.Page);
            sh.Fit(1920,1080);
            sh.FocusRow(sh.rows.FindIndex(r=>r.Setting.Key==parts[0]));
            sh.Refresh();
            sh.Render(Path.Combine(output,$"panel-{item.Replace('=','-').Replace(' ','_')}.png"),1920,1080);
        }
        return 0;
    }

    internal static void DrawOnline(OnlineWindow window,string output,string name,int w,int h,double scale=1)
    {
        var root=window.PanelRoot;
        root.Measure(new Size(w,h));root.Arrange(new Rect(0,0,w,h));root.UpdateLayout();
        Check(root.ActualWidth<=w && root.ActualHeight<=h,"Online overflow");
        var backdrop=new DrawingVisual();
        using(var dc=backdrop.RenderOpen())dc.DrawRectangle(window.Background,null,new Rect(0,0,w,h));
        var bitmap=new RenderTargetBitmap((int)(w*scale),(int)(h*scale),96*scale,96*scale,PixelFormats.Pbgra32);
        bitmap.Render(backdrop);bitmap.Render(root);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var outputFile=File.Create(Path.Combine(output,name+".png"));
        encoder.Save(outputFile);
    }

    internal static IEnumerable<Button> Buttons(DependencyObject node){
            if(node is Button b)yield return b;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
                foreach(var child in Buttons(VisualTreeHelper.GetChild(node,i)))yield return child;
        }

    static void CheckOnline(string output,string sandbox) {
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var folder=Path.Combine(sandbox,"online");
        var window=new OnlineWindow(folder);
        void Draw(int w,int h,string name){
            DrawOnline(window,output,name,w,h);
        }
        void WaitFor(Func<bool> done){
            var frame=new System.Windows.Threading.DispatcherFrame();
            var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};
            var time=System.Diagnostics.Stopwatch.StartNew();
            timer.Tick+=(_,_)=>{if(done() || time.ElapsedMilliseconds>10000)frame.Continue=false;};
            timer.Start();System.Windows.Threading.Dispatcher.PushFrame(frame);timer.Stop();
            Check(done(),"Online timeout "+window.Status.Text);
        }
        void Act(Button button){
            Check(button.IsEnabled && button.Visibility==Visibility.Visible,"Online action unavailable "+button.Name);
            Click(button);
            WaitFor(()=>window.Cancel.Visibility==Visibility.Collapsed);
        }
        Act(window.DirectoryTab);
        Draw(1040,680,"directory-en");
        Check(window.Feature.Visibility==Visibility.Collapsed && window.ServerCards.Items.Count==0 &&
            window.StartPanel.Visibility==Visibility.Visible,"No test servers or invented counts on first run");
        window.ServerTitle.Text="Custom";
        window.Description.Text="Local draft";
        Act(window.JoinTab);
        Act(window.DirectoryTab);
        Check(window.ServerTitle.Text=="Custom" && window.Description.Text=="Local draft","Host draft survives navigation");
        var setupTest=new OnlineWindow(Path.Combine(sandbox,"host-setups"));
        setupTest.CheckHostProfiles();
        var damaged=Directory.CreateDirectory(Path.Combine(sandbox,"damaged-chat")).FullName;
        var favoritesPath=Path.Combine(damaged,"favorites.json");
        File.WriteAllText(favoritesPath,"[{");
        var protectedChat=new OnlineWindow(damaged);
        Act(protectedChat.LobbyTab);
        Check(!protectedChat.Remember.IsEnabled && protectedChat.FavoriteError.Visibility==Visibility.Visible &&
            File.ReadAllText(favoritesPath)=="[{","Unreadable chat favorites protected");
        var vpn=new OnlineWindow(Path.Combine(sandbox,"vpn"));
        Act(vpn.JoinTab);
        vpn.RemoteCommand.Text="join 100.64.5.6:30000 "+new string('a',64);
        Check(!vpn.Trust.IsEnabled && vpn.TargetHint.Text.Contains("LAN"),"Shared VPN address requires explicit permission");
        window=new OnlineWindow(folder);
        Draw(710,700,"sixm");
        window.CheckInvitation(Draw,"en");
        Check(!window.SixHost.IsEnabled && !window.SixPlay.IsEnabled && window.Status.Text.Contains("No verified"),"No SixM runtime");
        Act(window.LobbyTab);
        window.Hosting.IsExpanded=true;
        Draw(710,760,"online");
        using(var free=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0)){
            free.Start();
            window.HostPort.Text=((System.Net.IPEndPoint)free.LocalEndpoint).Port.ToString();
        }
        window.HostName.Text="Local test";
        window.Secret.Password=Guid.NewGuid().ToString("N");
        Act(window.HostToggle);
        Check(window.HostStatus.Text.Contains(window.HostPort.Text),"Host start "+window.Status.Text);
        Act(window.Remember);
        Check(window.Favorites.Items.Count==1 && !File.ReadAllText(Path.Combine(folder,"favorites.json")).Contains(window.Invitation.Password),"Private favorite");
        Act(window.Ping);
        Check(window.Status.Text.Contains("0 / 12"),"Server query "+window.Status.Text);
        window.Nickname.Text="UI Test";
        Act(window.Join);
        Check(window.Roster.Text.Contains("UI Test"),"Lobby join "+window.Status.Text);
        window.Message.Text="Hello lobby";
        Act(window.Send);
        WaitFor(()=>window.History.Text.Contains("Hello lobby"));
        Draw(510,346,"online-room");
        foreach(var element in new FrameworkElement[]{window.Message,window.Send,window.History}){
            var bounds=element.TransformToAncestor(window.PanelRoot).TransformBounds(new Rect(element.RenderSize));
            Check(bounds.Height>=36 && new Rect(window.PanelRoot.RenderSize).Contains(bounds),"Chat target at minimum height "+element.Name);
        }
        Act(window.Leave);
        Check((string)window.Join.Content=="Reconnect","Reconnect offered");
        Act(window.Join);
        Check(window.Status.Text.EndsWith("#1"),"Reconnect retained identity");
        Act(window.Leave);
        Act(window.HostToggle);
        Check(window.HostStatus.Visibility==Visibility.Collapsed,"Host stop");
        string anotherPort=window.HostPort.Text=="27161"?"27160":"27161";
        window.Port.Text=anotherPort;
        Act(window.Remember);
        Check(window.MoveFavorite(Key.Home) && window.Port.Text==window.HostPort.Text,"Favorite Home");
        Check(window.MoveFavorite(Key.Down) && window.Port.Text==anotherPort,"Favorite Down");
        Draw(710,760,"online-saved");
        Act(window.Forget);
        window.MoveFavorite(Key.Up);
        Act(window.Forget);
        Check(window.Favorites.Items.Count==0,"Remove favorite");
        Loc.German=true;
        window=new OnlineWindow(folder);
        Draw(560,640,"sixm-de");
        window.CheckInvitation(Draw,"de");
        Act(window.JoinTab);
        window.RemoteCommand.Text="bad invitation";
        Check(!window.Trust.IsEnabled && !window.SixPlay.IsEnabled,"Invalid invitation");
        string invite=SixRuntime.Share("Sunset RP","192.168.10.31:30120",new string('b',64));
        window.RemoteCommand.Text=invite.Replace("/11/","/10/");
        Check(!window.Trust.IsEnabled && window.TargetHint.Text.Contains("inkompatibel"),"Protocol mismatch");
        window.RemoteCommand.Text=invite;
        Check(window.Trust.IsEnabled && window.TargetHint.Text.Contains("LAN"),"LAN target");
        window.Trust.IsChecked=true;
        window.RemoteCommand.Text=invite.Replace(".31:",".32:");
        Check(window.Trust.IsChecked==false && window.TargetHint.Text.Contains(".32:"),"Address change revokes trust");
        window.RemoteCommand.Text=invite;
        window.SixName.Text="Jules";
        Draw(560,680,"sixm-join-de");
        Check(!window.SixPlay.IsEnabled && window.SixHost.Visibility==Visibility.Collapsed,"No local host on peer");
        Check(window.RemoteCommand.ExtentHeight<=window.RemoteCommand.ViewportHeight,"Full invitation visible");
        var playBounds=window.SixPlay.TransformToAncestor(window.PanelRoot).TransformBounds(new Rect(window.SixPlay.RenderSize));
        Check(new Rect(window.PanelRoot.RenderSize).Contains(playBounds),"Join action below initial viewport");
        Draw(480,360,"sixm-join-small-de");
        var boundsSmall=window.SixPlay.TransformToAncestor(window.PanelRoot).TransformBounds(new Rect(window.SixPlay.RenderSize));
        Check(window.SixView.ScrollableHeight>0 && new Rect(window.PanelRoot.RenderSize).Contains(boundsSmall),"Small join scroll and action");
        Act(window.SixTab);
        Check(window.OnlineHost && window.hostBind=="" && window.Trust.IsChecked==false,"Return to online hosting without a stale bind");
        Draw(480,360,"sixm-small-de");
        Act(window.LobbyTab);
        Check((string)window.Join.Content=="Lobby beitreten","German lobby");
        Draw(560,640,"online-de");
        Loc.German=false;
    }

    internal static int Verify(string output){
        System.Windows.Media.RenderOptions.ProcessRenderMode=System.Windows.Interop.RenderMode.SoftwareOnly;
        var sandbox=Path.Combine(output,"tests","U6 test "+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        var gpu=new GpuWindow(sandbox,()=>true,_=>throw new InvalidOperationException("unexpected launch"));
        var panel=(FrameworkElement)gpu.Content;
        panel.Measure(new Size(1000,720));panel.Arrange(new Rect(0,0,1000,720));panel.UpdateLayout();
        Check(gpu.Start.IsEnabled && !gpu.Export.IsEnabled && !gpu.Apply.IsEnabled && !gpu.Compare.IsEnabled,"No shader actions outside session");
        File.WriteAllBytes(Path.Combine(output,"gpu-window.png"),Png(panel,1000,720));
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        gpu.Close();
        var c=new Configuration(sandbox);
        var settings=c.At("data","7952987A","settings.ini");
        var menu=c.At("data","7952987A","menu_style.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        Directory.CreateDirectory(c.At("bin"));
        File.WriteAllText(settings,"[picture]\r\n; keep me\r\nresolution = default   ; old\r\nother = yes\r\n[untested]\r\nlod_scale = 1\r\n",Encoding.Unicode);
        File.WriteAllText(c.At("options.ini"),"frame_rate = 60\nstream_budget = default\n");
        File.WriteAllText(c.At("game-dir.txt"),sandbox);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"test fixture, never executed");
        File.WriteAllText(FixtureEngine(c),"test fixture, never executed: LARP_SUBRENDER_WORKERS LARP_SUBRENDER_LPT");
        c.Load();
        Check(c.Count==0 && c["graphics_preset"]=="console" && c["console"]=="series-x","Defaults");
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        Shell.EngineSourceOverride=new FixtureEngines();
        var sh=new Shell(c);
        Check(sh.loaded && sh.Play.IsEnabled && !sh.SaveButton.IsEnabled,"First opening");
        Check(!Loc.German && (string)sh.Simple.Content=="Quick start" && sh.TitleText.Text=="QUICK START" &&
            sh.CategoryStrip.Visibility==Visibility.Collapsed && sh.AdvancedSwitch.IsChecked==false && sh.PlayText.Text=="Play","English by default");
        Check(c["language"]=="en" && c["launcher_language"]=="en","English languages by default");
        Check(!Catalog.Keys["panel_scale"].Values.Contains("160"),"Overlay sizes the engine ignores");
        CheckUpdateFeed();
        SixRuntime.CheckImport(sandbox);
        CheckSix(c,sandbox);
        CheckOnline(output,sandbox);
        CheckPresetSharing(output);
        CheckTools(sh,c,output);
        Check(sh.NightMode && sh.SidebarArt.Source==null,"Default night theme and missing artwork fallback");
        File.WriteAllText(c.At("xbs_splash.png"),"unreadable artwork");
        Check(LoadSidebarArt(c)==null,"Invalid artwork must not block launch");
        var before=File.ReadAllText(settings);
        sh.NightSwitch.IsChecked=false;
        sh.Render(Path.Combine(output,"sunset-fallback.png"),1280,720,checkBlend:true);
        Check(!new Shell(c).NightMode && c.Count==0 && File.ReadAllText(settings)==before,"Appearance persists independently of game profiles");
        sh.NightSwitch.IsChecked=true;
        var browser=new Shell(c){OnlineTestFolder=Path.Combine(sandbox,"browser")};
        Check(browser.NightMode,"Night mode restored");
        if(Environment.GetEnvironmentVariable("U6_CHECK_GAME_ART") is {Length:>0} installation){
            var artwork=LoadSidebarArt(new Configuration(installation));
            Check(artwork is {IsFrozen:true,PixelWidth:398,PixelHeight:422},"Local splash artwork");
            browser.SidebarArt.Source=sh.SidebarArt.Source=artwork;
        }
        browser.Render(Path.Combine(output,"sidebar-small-en.png"),580,420,checkBlend:true);
        browser.Render(Path.Combine(output,"sidebar-short.png"),1280,420,checkBlend:true);
        Loc.German=true;
        browser.ApplyTexts();
        browser.Render(Path.Combine(output,"sidebar-fluxer-de.png"),1280,800,checkBlend:true);
        Check(browser.FluxerLabel.Text=="Fluxer beitreten" && browser.FluxerContent.DesiredSize.Width<=140,"German community label fits");
        // A second Fit after switching would resize the page and hide a stale launcher layer.
        browser.Fit(1280,800);
        Check(browser.InfoPanel.Visibility==Visibility.Visible,"Launcher help visible before opening Online");
        Rect Place(FrameworkElement e)=>e.TransformToAncestor(browser.Layout).TransformBounds(new Rect(e.RenderSize));
        // The tab line is measured with the advanced tabs shown; Online keeps that line either way.
        browser.SetAdvancedView(true);
        browser.Fit(1280,800);
        var launcherTab=Place(browser.Simple);
        var launcherTitle=Place(browser.TitleBand);
        browser.SetAdvancedView(false);
        browser.Fit(1280,800);
        Click(browser.Multiplayer);
        browser.Layout.UpdateLayout();
        File.WriteAllBytes(Path.Combine(output,"online-first-frame.png"),Png(browser.Layout,1280,800));
        browser.CheckOnlineLayers();
        var directory=(OnlineWindow)browser.OnlinePage.Content;
        string entered=directory.SixName.Text;
        foreach(var locale in new[]{"es","fr","de"}){
            Loc.SetLocale(locale);
            browser.ApplyTexts();
            Check(directory.SixName.Text==entered && directory.PortCaption.Content as string==
                (locale=="es"?"Puerto UDP":locale=="fr"?"Port UDP":"UDP-Port"),"online locale preserves edits "+locale);
        }
        browser.Fit(1280,800);
        var onlineTab=Place(directory.DirectoryTab);
        var onlineTitle=Place(directory.SixTitleBand);
        Check(Math.Abs(onlineTab.Top-launcherTab.Top)<.6 && Math.Abs(onlineTab.Height-launcherTab.Height)<.6 &&
            Math.Abs(onlineTab.Left-launcherTab.Left)<.6,$"Online tabs on the Launcher tab line {onlineTab} {launcherTab}");
        Check(Math.Abs(onlineTitle.Top-launcherTitle.Top)<.6 && Math.Abs(onlineTitle.Height-launcherTitle.Height)<.6 &&
            directory.SixLogo.ActualWidth>directory.SixLogo.ActualHeight*4,$"SixM title in the Launcher title band {onlineTitle} {launcherTitle}");
        foreach(var (w,h) in new[]{(580,420),(1280,800),(1920,1080),(2560,1440)})
            browser.Render(Path.Combine(output,$"directory-{w}.png"),w,h);
        var panelBrush=directory.Form.Background;
        directory.Filter.Text="night";
        browser.NightSwitch.IsChecked=false;
        browser.Render(Path.Combine(output,"sunset-directory.png"),1280,800,checkBlend:true);
        Check(!ReferenceEquals(panelBrush,directory.Form.Background),"Online panels follow sunset live");
        browser.NightSwitch.IsChecked=true;
        browser.Fit(1280,800);
        Check(ReferenceEquals(panelBrush,directory.Form.Background) && browser.OnlinePage.Content==directory &&
            directory.Filter.Text=="night","Theme change must keep the online page, search and palette");
        directory.Filter.Clear();
        Check(directory.StartAction.IsEnabled && directory.Feature.Visibility==Visibility.Collapsed,"Ready to set up a real profile");
        Click(directory.StartAction);
        Check(directory.ProfileView.Visibility==Visibility.Visible,"First-run account setup");
        Click(directory.DirectoryTab);
        directory.CheckListings();
        browser.Render(Path.Combine(output,"servers.png"),1280,800);
        Check(directory.ServerCards.Items.Count==2,"Connected listing and two additional sessions");
        directory.Filter.Text="unknown-server";
        Check(directory.NoServers.Visibility==Visibility.Visible,"Directory empty state");
        directory.Filter.Text="Leuchtturm";
        Check(directory.ServerCards.Items.Count==0 && directory.Feature.Visibility==Visibility.Visible,"Description search");
        directory.Filter.Clear();
        browser.Fit(1280,800);
        Click(Buttons(directory.ServerCards).ElementAt(1));
        browser.Render(Path.Combine(output,"details.png"),1280,800);
        browser.Render(Path.Combine(output,"details-small.png"),580,420);
        Click(directory.DirectoryTab);
        Check(directory.DirectoryView.Visibility==Visibility.Visible,"Back to directory");
        Click(directory.FriendsTab);
        Check(directory.OnlineContacts.Children.Count==2 && directory.Contacts.Children.Count==0,"Only real contacts in directory mode");
        directory.ContactQuery.Text="SAM";
        Check(directory.OnlineContacts.Children.Count==1,"Search contacts");
        directory.ContactQuery.Clear();
        browser.Render(Path.Combine(output,"friends.png"),1280,800);
        Click(directory.ProfileShortcut);
        directory.PlayerName.Text="Player One";
        Click(directory.SavePlayer);
        var reloaded=new OnlineWindow(browser.OnlineTestFolder);
        Check(reloaded.SixName.Text=="Player One" && reloaded.Contacts.Children.Count==0,"Local profile persistence");
        browser.Render(Path.Combine(output,"settings.png"),1280,800);
        Click(directory.DirectoryTab);
        browser.Render(Path.Combine(output,"local-contacts.png"),1280,800);
        Click(directory.FilterButton);
        browser.Render(Path.Combine(output,"filters.png"),1280,800);
        Click(directory.AllTab);
        Click(directory.JoinTab);
        browser.Render(Path.Combine(output,"connect.png"),1280,800);
        directory.CheckProgress(()=>browser.Render(Path.Combine(output,"connecting.png"),1280,800));
        Click(directory.SixTab);
        browser.Fit(1280,800);
        directory.ServerTitle.Text="Leuchtturm";
        browser.Render(Path.Combine(output,"host-small.png"),580,420);
        Check(directory.PresetArea.Parent==directory.CompactPresets && directory.PresetArea.Visibility==Visibility.Visible,"Host presets reachable at minimum size");
        browser.Fit(1280,800);
        Check(directory.PresetArea.Parent==directory.PreviewContent,"Host presets restored beside form");
        Check(directory.OnlineHost && directory.hostBind=="" && directory.ListingTitle.Text.Contains("Online",StringComparison.OrdinalIgnoreCase) &&
            directory.SixBeta.Text=="(Beta)" && directory.SixBeta.ActualWidth>0 && Place(directory.SixBeta).Left>=Place(directory.SixLogo).Right,
            "Online-only host setup and SixM beta title");
        directory.Description.Clear();
        directory.Capacity.Value=28;
        Check(directory.SixLimit.Text=="28","Capacity slider");
        directory.SixLimit.Text="12";
        Check(directory.Capacity.Value==12,"Capacity text");
        browser.Render(Path.Combine(output,"host.png"),1280,800);
        directory.CheckLobbyPreview(()=>browser.Render(Path.Combine(output,"host-public.png"),1440,900));
        static TextBlock Part(Control field,string name)=>(TextBlock)field.Template.FindName(name,field);
        Check(Part(directory.Description,"Hint") is {Visibility:Visibility.Visible,ActualWidth:>20,Text.Length:>0},"Empty description input hint");
        directory.Description.Text="Treffpunkt am Leuchtturm";
        directory.SixName.Text="!";
        directory.SixPort.Text="99999";
        browser.Render(Path.Combine(output,"feedback.png"),1280,800);
        Check(Part(directory.Description,"Hint").Visibility==Visibility.Collapsed &&
            directory.ServiceCopy.Text==directory.Description.Text,"Preview updates and hint clears");
        Check(Part(directory.SixName,"Issue") is {Visibility:Visibility.Visible,ActualHeight:>0} &&
            Part(directory.SixPort,"Issue").Visibility==Visibility.Visible,"Inline feedback");
        directory.SixName.Text="Kira";
        directory.SixPort.Text="30120";
        browser.Render(Path.Combine(output,"preview.png"),1280,800);
        Check(Part(directory.SixName,"Issue").Visibility==Visibility.Collapsed,"Correction clears issue");
        Click(directory.LobbyTab);
        browser.Render(Path.Combine(output,"lobby.png"),1280,800);
        Check(Part(directory.Invitation,"Hint").Visibility==Visibility.Visible,"Empty code hint");
        directory.Invitation.Password="example-code";
        browser.Fit(1280,800);
        Check(Part(directory.Invitation,"Hint").Visibility==Visibility.Collapsed,"Code hides hint");

        Click(browser.LauncherTab);
        browser.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.Background);
        Check(!browser.OnlineVisible && browser.InfoPanel.Visibility==Visibility.Visible,"Return to launcher help");
        CheckMods(browser,c,output);
        Click(browser.Advanced);
        browser.Fit(1920,1080);
        Click(browser.Multiplayer);
        browser.CheckOnlineLayers();
        Loc.German=false;
        MakeIcon(Path.Combine(output,"launcher.ico"));
        Check(!sh.advanced && c["frame_generation"]=="off" && sh.rows.Select(r=>r.Setting.Key).SequenceEqual(new[]{"lmb_profile","resolution","frame_generation","upscaler","ray_tracing","profile"}),"Quick start hides the inactive generator");
        Check(sh.rows[0].Setting.Name=="Profile" && sh.rows[0].Name.Text.StartsWith("Profile") && Catalog.Keys["lmb_profile"].Label("Default")=="U6 Default","Quick Start profile without engine name");
        sh.Render(Path.Combine(output,"simple.png"),1440,900);
        CheckEngines(sh,c,output);
        CheckCatalogs(sh,output);
        var rt=new Configuration(Path.Combine(sandbox,"rt"));
        Directory.CreateDirectory(rt.At("bin"));
        Directory.CreateDirectory(rt.At("data","7952987A"));
        File.WriteAllText(rt.At("game-dir.txt"),sandbox);
        File.WriteAllText(FixtureEngine(rt),"old engine");
        rt.Load();rt["ray_tracing"]="off";rt.Save();rt.Load();
        bool rejected=false;
        try{rt.Plan();}catch(InvalidOperationException){rejected=true;}
        Check(rejected,"Old U6 cannot silently ignore RT off");
        File.WriteAllText(FixtureEngine(rt),"fixture LARP_RT_OFF");
        Check(rt.Plan().Environment["U6_PLAN_LARP_RT_OFF"]=="1","Saved RT off reaches U6");
        foreach(var level in new[]{"low","medium","high","ultra","on"}){
            rt["ray_tracing"]=level;rt.Save();rt.Load();
            Check(rt["ray_tracing"]==level && !rt.Plan().Environment.ContainsKey("U6_PLAN_LARP_RT_OFF"),"RT enable "+level);
            var expected=level=="on"?"default":level;
            Check(rt["bvh_quality"]==expected && rt["rt_directional_shadows"]==(level=="on"?"default":level=="ultra"?"medium":"low") && rt["rt_local_shadows"]==(level=="on"?"default":level=="ultra"?"medium":"low"),"RT quality "+level);
            Check(rt["rt_dynamic_shadows"]==(level=="on"?"default":level=="low"?"off":"on") &&
                  rt["rt_lod_light_shadows"]==(level=="on"?"default":level is "high" or "ultra"?"on":"off"),"RT shadows "+level);
        }
        rt["ray_tracing"]="high";rt.Export(rt.At("profile.json"));
        rt["bvh_quality"]="low";Check(rt["ray_tracing"]=="on","Custom quality unlinks preset");
        rt.Import(rt.At("profile.json"));Check(rt["ray_tracing"]=="high" && rt["bvh_quality"]=="high","RT profile round trip");
        sh.Select(sh.rows.FindIndex(r=>r.Setting.Key=="ray_tracing"));sh.Choose(0);
        Check(c["ray_tracing"]=="off" && sh.Play.IsEnabled,"RT off selection");
        Check(c["engine"]=="lmb063" && sh.rows.All(r=>r.Options.Length>1),"Only editable choices in Quick Start");
        sh.Select(sh.rows.FindIndex(r=>r.Setting.Key=="ray_tracing"));sh.Choose(1);
        Check(c.Count==0 && sh.Play.IsEnabled && sh.Notice.Visibility!=Visibility.Visible,"RT on and engine restored");
        sh.Select(0);
        sh.Select(1);sh.Choose(4);sh.Step(2,1);
        sh.Select(4);sh.Choose(Array.FindIndex(sh.rows[4].Options,o=>o.Value=="dlss" && o.Mode=="quality"));
        Check(c["console"]=="series-x" && c["resolution"]=="2560x1440" && c["frame_generation"]=="2x" && c["upscaler"]=="dlss" && c["upscaler_mode"]=="quality","Simple options");
        var rrQuick=sh.rows.Single(r=>r.Setting.Key=="upscaler");
        c["rr_mode"]="balanced";
        sh.Apply(rrQuick,Array.FindIndex(rrQuick.Options,x=>x.Value=="dlss-rr" && x.Mode=="quality"));
        Check(c["upscaler"]=="dlss-rr" && c["rr_mode"]=="quality" &&
            rrQuick.Options[sh.Current(rrQuick)].Mode=="quality","Quick Start replaces a saved RR scale");
        sh.Apply(rrQuick,Array.FindIndex(rrQuick.Options,x=>x.Value=="dlss" && x.Mode=="quality"));
        c["rr_mode"]="default";
        (int w,int h)[] sizes=[(480,360),(640,480),(800,600),(960,540),(1024,768),(1280,720),(1366,768),(1440,900),(1536,864),(1920,1080),(2560,1440),(3440,1440),(3840,2160),(5120,1440),(1080,1920),(2560,1392),(1920,1032),(1536,816),(1280,672),(3840,2112),(3440,1392)];
        double uiScale=0;
        for(int width=480;width<=5120;width+=16){
            double next=Cover.Scale(width,width*9/16d);
            Check(next>=uiScale,"Interface scale grows with the window "+width);
            uiScale=next;
        }
        Check(Math.Abs(Cover.Scale(1550,890)-.965)<1e-9 && Cover.Scale(2560,1440)<1.47 && Cover.Scale(1280,800)<.8,"Compact interface scale");
        foreach(var (w,h) in sizes)sh.Fit(w,h);
        sh.Render(Path.Combine(output,"simple-2560.png"),2560,1440);
        sh.Render(Path.Combine(output,"simple-small.png"),800,600);
        sh.Select(sh.rows.Count-1);sh.Fit(800,600);sh.Render(Path.Combine(output,"quick-last.png"),800,600);
        Click(sh.Advanced);
        Check(sh.advanced && c.Count==4 && sh.rows[1].Value.Text=="2560 × 1440","Advanced keeps draft");
        foreach(var (w,h) in sizes)sh.Fit(w,h);
        sh.Render(Path.Combine(output,"advanced-small.png"),800,600);
        Click(sh.nav[4]);sh.Fit(1280,720);
        Check(sh.page==4 && (string)sh.nav[4].Tag=="active" && sh.nav[4].Background is SolidColorBrush activeBrush && activeBrush.Color==Colors.White &&
            sh.nav[4].BorderThickness==new Thickness(0) && sh.nav[4].FocusVisualStyle!=null,"Borderless white tab and keyboard focus");
        sh.Render(Path.Combine(output,"controls.png"),1440,900);
        var sensitivity=sh.rows.Single(r=>r.Setting.Key=="sensitivity");
        var original=c["sensitivity"];
        sensitivity.Scale!.Value=5;
        Check(c["sensitivity"]=="1.5" && sensitivity.Value.Text=="1.5","Slider updates the draft and label");
        sh.Render(Path.Combine(output,"sensitivity.png"),1600,900);
        sensitivity.Scale.Value=Array.FindIndex(sensitivity.Options,o=>o.Value==original);
        Check(c["sensitivity"]==original,"Slider restores the original value");
        Click(sh.nav[1]);sh.Fit(1440,900);
        Check(sh.Scroller.ScrollableHeight>0 && sh.Scroller.VerticalOffset==0,"Graphics scroll range");
        sh.SimulateWheel(-120);sh.Fit(1440,900);
        Check(Math.Abs(sh.Scroller.VerticalOffset-sh.rowHeight)<.1,"Wheel should move one row, actual "+sh.Scroller.VerticalOffset);
        sh.SimulateWheel(-30);sh.SimulateWheel(-30);sh.Fit(1440,900);
        Check(Math.Abs(sh.Scroller.VerticalOffset-sh.rowHeight*1.5)<.1,"Precision scroll");
        sh.SimulateWheel(240);sh.Fit(1440,900);
        Check(sh.Scroller.VerticalOffset==0,"Wheel at top");
        sh.SimulateWheel(-12000);sh.Fit(1440,900);
        Check(sh.Scroller.VerticalOffset==sh.Scroller.ScrollableHeight,"Scroll to end");
        sh.FocusRow(0);sh.Fit(1440,900);
        Check(sh.Scroller.VerticalOffset==0,"Keyboard scroll to first");
        sh.MoveRow(sh.rows.Count);sh.Fit(1440,900);
        Check(sh.Scroller.VerticalOffset==sh.Scroller.ScrollableHeight && sh.selected==sh.rows.Count-1,"Keyboard scroll to last");
        Check(!c.Supported(Catalog.Keys["graphics_preset"]) && !c.Supported(Catalog.Keys["texture_quality"]) &&
              !c.Choices(Catalog.Keys["alpha_transmission"]).Contains("ultra") &&
              !c.Choices(Catalog.Keys["language"]).Contains("it") &&
              c.Choices(Catalog.Keys["water_quality"]).Contains("ultra"),"Offer only backed choices");
        c["reflection_quality"]="ultra";
        Check(c["reflection_quality"]=="ultra","Changed advanced setting");
        Click(sh.Simple);sh.Fit(1280,720);
        Check(sh.rows.Count==sh.Quick.Length && sh.Scroller.VerticalOffset==0 && sh.rows[4].Value.Text=="DLSS · Quality","Switch back to Simple");
        Click(sh.ResetTool);Check(c.Count==1 && c["reflection_quality"]=="ultra","Simple reset leaves advanced values alone");
        Click(sh.UndoButton);Click(sh.Advanced);
        c["frame_generation"]="2x"; // make the conditional method reachable for enumeration
        var keys=new HashSet<string>();
        for(int i=0;i<Catalog.Pages.Length;i++){
            Click(sh.nav[i]);
            sh.Render(Path.Combine(output,$"page{i}.png"),1440,900);
            sh.Render(Path.Combine(output,$"small{i}.png"),940,608);
            foreach(var r in sh.rows){
                Check(keys.Add(r.Setting.Key),"Duplicate option "+r.Setting.Key);
                Check(sh.Current(r)>=0,"Value missing");
            }
        }
        c["engine"]="lmb063";
        sh.Navigate(OverlayPage);
        Check(sh.rows[0].Setting.Key=="perf_overlay" && sh.rows[1].Setting.Key=="panel_corner" &&
            !sh.rows.Any(r=>r.Setting.Key=="lmb_hud"),"U6 overlay first, old LMB HUD removed");
        sh.Fit(1280,720);
        Check(sh.rows[0].Name.Text.Contains("F1") && sh.rows[1].Value.Text=="Top left" &&
            !sh.Help(sh.rows[0].Setting).Contains("F9"),"U6 overlay defaults to top-left without F9");
        sh.Render(Path.Combine(output,"lmb-overlay.png"),1280,720);
        keys.UnionWith(sh.rows.Select(r=>r.Setting.Key));
        sh.Navigate(1);
        keys.UnionWith(sh.rows.Select(r=>r.Setting.Key));
        sh.Navigate(0);
        keys.UnionWith(sh.rows.Select(r=>r.Setting.Key));
        var supported=Catalog.Keys.Values.Where(c.Supported).Select(s=>s.Key).ToHashSet();
        Check(keys.SetEquals(supported),"Option mismatch · "+string.Join(", ",supported.Except(keys).Concat(keys.Except(supported))));
        c.Undo();sh.Navigate(Gear);
        sh.Step(sh.rows.FindIndex(r=>r.Setting.Key=="engine"),1);
        Check(c["engine"]=="lmb063" && sh.rows.Count(r=>r.Setting.Key.StartsWith("subrender_"))==2,"Installed engine render settings");
        sh.Find(sh,new RoutedEventArgs());
        sh.Search.Text="Reflex";Check(sh.rows.Any(x=>x.Setting.Key=="reflex"),"Search");
        sh.Search.Text="nonsense1234";Check(sh.rows.Count==0,"No hits");
        sh.Navigate(0);Check(sh.Search.Text=="" && sh.rows[1].Setting.Key=="resolution","Navigate from search");
        sh.Select(1);sh.Choose(4);
        Check(c.Count==2 && c.Pinned && sh.SaveButton.IsEnabled && c["resolution"]=="2560x1440","Change output and hold render target");
        Click(sh.UndoButton);Check(c.Count==0 && !sh.SaveButton.IsEnabled,"Undo");
        sh.Navigate(OverlayPage);
        int scale=sh.rows.FindIndex(r=>r.Setting.Key=="panel_scale");sh.Step(scale,1);sh.Step(scale,1);sh.Step(scale,1);
        Check(c["panel_scale"]=="130","Increment");
        sh.Navigate(0);
        sh.Preview(sh,new RoutedEventArgs());
        Check(sh.PreviewPanel.HorizontalAlignment==HorizontalAlignment.Left && sh.PreviewPanel.VerticalAlignment==VerticalAlignment.Top,"Default top-left preview corner");
        sh.Render(Path.Combine(output,"mini.png"),1440,900);
        var overlayBefore=(c["upscaler"],c["frame_generation"],c["frame_generator"],c["panel_small_detail"]);
        Check(c["panel_small_detail"]=="0" && sh.PreviewImage.Tag as string=="minimal","Default mini tiles");
        c["upscaler"]="off";c["frame_generation"]="off";sh.UpdatePreview();
        var native=sh.PreviewImage.Source.Width;
        c["upscaler"]="dlss-rr";sh.UpdatePreview();
        var rr=sh.PreviewImage.Source.Width;
        c["frame_generation"]="2x";c["frame_generator"]="skodar";sh.UpdatePreview();
        var all=sh.PreviewImage.Source.Width;
        Check(all>rr && rr>native,"FG and upscaling use space only when selected");
        Check(sh.PreviewImage.Source.Height<=35 && all>=10*sh.PreviewImage.Source.Height,"One slim row with all modes");
        // A clipped corner goes vertical in the middle. Both tab edges must
        // keep moving left at the same rate through the middle half.
        var bar=new DrawingVisual();
        using(var dc=bar.RenderOpen())dc.DrawImage(sh.PreviewImage.Source,new Rect(0,0,all,34));
        var barPixels=new RenderTargetBitmap((int)Math.Round(all*2),68,192,192,PixelFormats.Pbgra32);
        barPixels.Render(bar);
        var barData=new byte[barPixels.PixelWidth*4*68];
        barPixels.CopyPixels(barData,barPixels.PixelWidth*4,0);
        int Inset(int y,bool fromRight){
            for(int x=0;x<barPixels.PixelWidth;x++){
                int col=fromRight?barPixels.PixelWidth-1-x:x;
                if(barData[(y*barPixels.PixelWidth+col)*4+3]>0)return x;
            }
            throw new InvalidDataException("Missing preview bar");
        }
        Check(Math.Abs(Inset(17,false)-Inset(51,false)-6)<=1 &&
              Math.Abs(Inset(51,true)-Inset(17,true)-6)<=1,"Full-height tab edges on both ends");
        sh.Render(Path.Combine(output,"mini-rr-fg.png"),1440,900);
        c["frame_generator"]="mvfg";sh.UpdatePreview();
        sh.Render(Path.Combine(output,"mini-mvfg.png"),1440,900);
        c["upscaler"]="off";sh.UpdatePreview();
        Check(sh.PreviewImage.Source.Width==all-(rr-native),"FG without an upscaling tile");
        c["panel_small_detail"]="1";sh.UpdatePreview();
        Check(sh.PreviewImage.Tag as string=="compact","Compact with graph");
        sh.Render(Path.Combine(output,"compact-fg.png"),1440,900);
        sh.Preview(sh,new RoutedEventArgs());sh.Render(Path.Combine(output,"full.png"),1440,900);
        sh.Preview(sh,new RoutedEventArgs());
        Check(sh.Stage.Visibility==Visibility.Visible && sh.previewMode==0,"Preview cycle");
        (c["upscaler"],c["frame_generation"],c["frame_generator"],c["panel_small_detail"])=overlayBefore;
        c["resolution"]="2560x1440";c["frame_rate"]="40";c["stream_budget"]="3000";c["console"]="series-s";
        c["object_detail_distance"]="0.75";c["upscaler_mode"]="quality";c["invert_y"]="1";
        c["perf_overlay"]="1";c["hdr"]="1";c["paper_white"]="180";
        var profile=c.At("profile.json"); c.Export(profile);c.Undo();c.Import(profile);
        Check(c["frame_rate"]=="40","Profile");
        File.WriteAllText(c.At("broken.json"),"{\"frame_rate\":\"123\"}");
        try { c.Import(c.At("broken.json"));throw new Exception("Invalid profile accepted"); } catch(InvalidDataException){}
        c.Save(true);
        var text=File.ReadAllText(settings);
        Check(File.ReadAllBytes(settings)[0]==255 && text.Contains("resolution = 2560x1440   ; old\r\nother = yes") && text.Contains("lod_scale = 0.75"),"UTF-16, comments & aliases");
        Check(File.ReadAllText(menu).Contains("perf_overlay = 1") && File.ReadAllText(menu).Contains("panel_scale = 130"),"Menu settings");
        Check(Directory.GetFiles(Path.GetDirectoryName(settings)!,"settings*.bak").Length==1,"Backup");
        var p=c.Plan();
        Check(p.ArgumentList.Contains("-SeriesS") && p.ArgumentList.Contains("-DataRoot") && p.ArgumentList.Contains(c.Root) && p.Environment["U6_STREAM_BUDGET"]=="3000","CLI");
        Check(p.Environment["U6_PLAN_LARP_HDR_PAPER_WHITE"]=="180" && p.Environment["U6_PLAN_LARP_FRAME_RATE"]=="40" && p.Environment["LARP_CACHE_DIR"]==Path.Combine(c.LmbRoot,"cache-v06"),"Environment");
        Check(c["hdr"]=="1" && c["panel_scale"]=="130" && c.Count==0 && c["invert_y"]=="1" && c["upscaler_mode"]=="quality","Persistence");
        sh.Navigate(0);sh.Render(Path.Combine(output,"changed.png"),1190,888);
        c["display_mode"]="borderless";c["frame_rate"]="60";c["console"]="series-x";c["upscaler"]="dlss";
        c.Save();
        sh.Navigate(0);sh.Render(Path.Combine(output,"boulevard.png"),1440,900);
        sh.Render(Path.Combine(output,"wide.png"),1600,790);
        sh.Render(Path.Combine(output,"laptop.png"),1280,720,checkBlend:true);
        int prior=sh.selected, pending=c.Count;
        sh.NightSwitch.IsChecked=false;
        sh.Render(Path.Combine(output,"sunset-laptop.png"),1280,720,checkBlend:true);
        sh.NightSwitch.IsChecked=true;
        Check(sh.selected==prior && pending==c.Count,"Appearance must keep drafts and selection");
        sh.Render(Path.Combine(output,"ultrawide.png"),1920,810);
        c["panel_corner"]="bottom-right";c["panel_small_detail"]="0";
        sh.Preview(sh,new RoutedEventArgs());
        Check(sh.PreviewImage.Tag as string=="minimal" && sh.PreviewPanel.HorizontalAlignment==HorizontalAlignment.Right &&
            sh.PreviewPanel.VerticalAlignment==VerticalAlignment.Bottom,"Minimal preview corner");
        c["panel_scale"]="150";
        sh.Preview(sh,new RoutedEventArgs());
        foreach(var (w,h) in sizes)sh.Fit(w,h);
        sh.ClosePreview(sh,new RoutedEventArgs());
        Click(sh.Simple);
        sh.Render(Path.Combine(output,"simple-dlss.png"),1440,900);
        sh.Render(Path.Combine(output,"simple-laptop.png"),1280,720);
        sh.Render(Path.Combine(output,"portrait.png"),720,1280);
        // Every save writes what differs from the engine's own defaults, for either engine.
        Check(File.ReadAllText(settings).Contains("language = en") && File.ReadAllText(menu).Contains("panel_color = ") && File.ReadAllText(menu).Contains("panel_small_detail = 0"),"Seeded defaults");
        // A launcher language switch is a draft that applies at once and can be undone.
        Click(sh.Advanced);sh.Navigate(Gear);
        sh.Select(sh.rows.FindIndex(r=>r.Setting.Key=="launcher_language"));
        sh.Step(sh.selected,1);
        Check(Loc.German && (string)sh.Simple.Content=="Schnellstart" && Catalog.Pages[0]=="Anzeige","German on choice");
        sh.Step(sh.selected,1);
        Check(Loc.ActiveLocale=="es" && (string)sh.Simple.Content=="Inicio rápido" && Catalog.Pages[0]=="Pantalla" &&
            Catalog.Keys["frame_generation"].Label("off")=="Desactivado","Spanish on choice");
        sh.Step(sh.selected,1);
        Check(Loc.ActiveLocale=="fr" && (string)sh.Simple.Content=="Démarrage rapide" && Catalog.Pages[0]=="Affichage" &&
            Catalog.Keys["frame_generation"].Label("off")=="Désactivé","French on choice");
        Click(sh.UndoButton);
        Check(Loc.ActiveLocale=="en" && sh.Title=="Ultimate 6 Launcher" &&
            (string)sh.Simple.Content=="Quick start","English after undo");
        // A key layout switch clears the bindings so the engine applies the layout.
        File.WriteAllText(c.At("controls.ini"),"; mine\r\nsensitivity = 1.5\r\nmove_up = UP\r\nMoveDown = DOWN\r\njump = B\r\nprofile = custom\r\n");
        c.Load();
        Check(c["profile"]=="custom" && c["sensitivity"]=="1.5","Controls read");
        c["profile"]="modern";c.Save();
        var controlsText=File.ReadAllText(c.At("controls.ini"));
        Check(controlsText.Contains("; mine") && controlsText.Contains("sensitivity = 1.5") && controlsText.Contains("profile = modern")
            && !controlsText.Contains("move_up") && !controlsText.Contains("MoveDown") && !controlsText.Contains("jump"),"Profile switch clears bindings: "+controlsText);
        c.Reset(Catalog.All);c.Save(true);
        Check(c["stream_budget"]=="default" && c["frame_rate"]=="60" && c["console"]=="series-x","Reset");
        File.AppendAllText(menu,"external = yes\n");
        c["resolution"]="1920x1080";
        try{c.Save();throw new Exception("External file overwritten");}catch(IOException){}
        Check(File.ReadAllText(menu).Contains("external = yes") && !File.ReadAllText(settings).Contains("1920x1080"),"Concurrent change");
        File.WriteAllText(Path.Combine(output,"verification.txt"),$"OK | {Catalog.All.Length} settings | {Catalog.Pages.Length} categories | simple and advanced at {sizes.Length} sizes, tab and button hit tests, keyboard and precision scroll, search, selection, undo, F9, profile, invalid input, comments, encoding, backups, reset, concurrent write, CLI, env, online DE/EN, verified local import fixtures, invitation copy and fallback, SixM isolated host, LAN and explicit remote plans, persistent profile fixtures, package and mod conflicts, minimum chat bounds, loopback host, favorites, query, join, chat, reconnect, stop");
        return 0;
    }
}

// Offline stand-in for GitHub: repository facts, README and release archives laid out like the real releases.
sealed class FixtureMods:ModSource
{
    readonly Dictionary<string,ModInfo> infos=[];
    readonly Dictionary<string,byte[]> files=[];
    internal FixtureMods():base(Path.GetTempPath()){
        foreach(var mod in ModsWindow.LoadCatalog().Where(m=>m.Package==null))Release(mod,mod.Name switch{"Villain-Wear"=>"v0.2.1","m0-mod-menu"=>"v2.0.11",_=>"v0.8.0"});
    }
    static byte[] Zip(IEnumerable<(string Name,string Text)> entries){
        using var buffer=new MemoryStream();
        using(var zip=new ZipArchive(buffer,ZipArchiveMode.Create,true))
            foreach(var (name,text) in entries){
                using var w=new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(text);
            }
        return buffer.ToArray();
    }
    static string Sha(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    static string Sha(byte[] data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    internal string ScriptHash="";
    internal ModInfo Script(ModEntry mod){
        var bytes=Zip([("scripts/agiis_euphoria.luau","-- test script")]);
        var p=mod.Package!;
        files[p.Url]=bytes;
        ScriptHash=Sha(bytes);
        return new ModInfo(p.Description,mod.Owner,mod.Page,mod.Page,0,null,null,p.Tag,p.Tag,p.Title,mod.Page,null,
            [new ModAsset(mod.Asset,bytes.Length,p.Url)],"");
    }

    internal void Release(ModEntry mod,string tag,bool names=true,bool corrupt=false,bool escape=false,bool unlisted=false){
        string ver=tag.TrimStart('v');
        (string,string)[] entries;string asset;string description;bool perFile=false;
        switch(mod.Name){
            case "Villain-Wear":
                asset=$"Villain-Wear-v{ver}.zip";description="Fixture character studio for clothing, hair and fursuits.";perFile=true;
                entries=[("villain-wear.dll","vw dll "+ver),("install.bat","rem installer"),("download-assets.bat","rem assets"),("diagnose.bat","rem diagnose"),
                    ("villain-wear-render.txt","render"),("villain-wear-meshpatch-fur/index.tsv","index"),("villain-wear-meshpatch-fur/a-fr1.bin","bin"),
                    ("NOTICE.md","notice"),("SOURCES.md","sources"),("NOTICE-Z-ROX.md","zrox")];
                break;
            case "m0-mod-menu":
                asset=$"M0-Mod-Menu-v{ver}-Manual-Windows-x64.zip";description="Fixture trainer and mod menu with a performance booster.";
                entries=[("dxgi.dll","m0 "+ver),("assets/trainer/rvas.json","{}"),("README.md","readme")];
                if(names)entries=[..entries,("assets/trainer/names.json","{}")];
                if(escape)entries=[..entries,("../evil.dll","escape")];
                break;
            default:
                string p=$"VISE-Runner-Bundle-{ver}-windows-x64/";
                asset=$"VISE-Runner-Bundle-{ver}-windows-x64.zip";description="Fixture script extender for C++ and Luau mods.";
                entries=[(p+"xinput1_4.dll","vise proxy"),(p+"vise_core.dll","core"),(p+"ViceHook.dll","compat"),(p+"vise.ini","[vise]"),
                    (p+"profiles/1.0.2.1.json","{}"),(p+"plugins/vise-menu.asi","menu"),(p+"scripts/hello.luau","print()"),
                    (p+"licenses/VISE.txt","MIT"),(p+"Install-VISE.cmd","rem"),(p+"sdk/x.h","//")];
                break;
        }
        var archive=Zip(entries);
        var sums=new StringBuilder();
        if(perFile){
            foreach(var (name,text) in entries)
                if(!name.EndsWith(".bin") && !name.EndsWith(".md") && !(unlisted && name=="villain-wear.dll"))sums.AppendLine($"{Sha(text)}  {name}");
        }else sums.AppendLine($"{(corrupt?new string('0',64):Sha(archive))}  {asset}");
        string url=$"https://github.com/{mod.Repo}/releases/download/{tag}/";
        files[url+asset]=archive;
        files[url+"SHA256SUMS.txt"]=Encoding.UTF8.GetBytes(sums.ToString());
        string readme="<p align=\"center\"><img src=\"docs/banner.jpg\"></p>\n# "+mod.Title+"\n\n"+description+"\n\n## Install\n- Download the release\n- Press Install\n\n## Controls\n| Key | Action |\n|---|---|\n| F4 | Menu |\n";
        infos[mod.Repo]=new ModInfo(description,mod.Owner,"https://github.com/"+mod.Owner,"https://github.com/"+mod.Repo,42,"MIT",
            DateTimeOffset.Now,"main",tag,tag,"https://github.com/"+mod.Repo+"/releases/tag/"+tag,DateTimeOffset.Now,
            [new ModAsset(asset,archive.Length,url+asset),new ModAsset("SHA256SUMS.txt",sums.Length,url+"SHA256SUMS.txt")],readme);
    }
    internal override Task<ModInfo> Describe(ModEntry mod,bool refresh,CancellationToken cancel)=>Task.FromResult(infos[mod.Repo]);
    internal override Task<byte[]> Download(string url,CancellationToken cancel)=>
        files.TryGetValue(url,out var data)?Task.FromResult(data):Task.FromException<byte[]>(new FileNotFoundException(url));
    internal override Task<byte[]> Image(Uri uri,CancellationToken cancel)=>Task.FromException<byte[]>(new FileNotFoundException(uri.AbsoluteUri));
}

// GitHub and nuget.org for the engine tests: two releases built in memory, nothing downloaded.
sealed class FixtureEngines:ModSource
{
    internal bool StallLmb,EmptyVodka;
    internal readonly TaskCompletionSource VodkaAnswered=new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Dictionary<string,byte[]> files=[];
    readonly Dictionary<string,ModInfo> infos=[];
    readonly Dictionary<string,List<ModRelease>> releases=[];
    internal bool BreakLmbSums;
    const string Nuget="https://api.nuget.org/v3-flatcontainer/microsoft.direct3d.d3d12/1.620.2/microsoft.direct3d.d3d12.1.620.2.nupkg";
    internal FixtureEngines():base(Path.GetTempPath()){ Lmb(); Vodka("v0.7.7"); }

    static string Sha(byte[] data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    static byte[] Zip(params (string Name,string Text)[] entries) {
        using var buffer=new MemoryStream();
        using(var zip=new ZipArchive(buffer,ZipArchiveMode.Create,true))
            foreach(var (name,text) in entries){ using var w=new StreamWriter(zip.CreateEntry(name).Open()); w.Write(text); }
        return buffer.ToArray();
    }
    internal static string Script(string archive,string archiveSha,string coreSha)=>
        "$runtimes = @{\n    D3D12 = @{\n        Label = 'Microsoft Direct3D 12 Agility SDK 1.620.2'\n        Folder = 'D3D12'\n        Signer = 'Microsoft Corporation'\n"+
        $"        Archive = '{archive}'\n        ArchiveSha256 = '{archiveSha.ToUpperInvariant()}'\n        Files = @(\n"+
        $"            (New-RuntimeFile 'D3D12Core.dll' '{coreSha.ToUpperInvariant()}' 'build/native/bin/x64/D3D12Core.dll')\n"+
        $"            (New-RuntimeFile 'LICENSE.txt' '{Sha(Encoding.UTF8.GetBytes("license"))}')\n        )\n    }}\n    DLSS = @{{\n        Label = 'x'\n    }}\n}}\n";

    void Release(string repo,string tag,params (string Name,byte[] Data)[] assets)=>Publish(repo,tag,false,assets);
    // A preview (prerelease) is listed but never GitHub's "latest".
    void Publish(string repo,string tag,bool preview,(string Name,byte[] Data)[] assets) {
        var list=new List<ModAsset>();
        foreach(var (name,data) in assets){
            string url=$"https://github.com/{repo}/releases/download/{tag}/{name}";
            files[url]=data;
            list.Add(new ModAsset(name,data.Length,url));
        }
        if(!releases.TryGetValue(repo,out var known))releases[repo]=known=[];
        known.Insert(0,new ModRelease(tag,tag,DateTimeOffset.Now,preview,$"https://github.com/{repo}/releases/tag/{tag}",list.ToArray()));
        if(!preview)infos[repo]=new ModInfo("Fixture "+repo,repo.Split('/')[0],"https://github.com/"+repo.Split('/')[0],"https://github.com/"+repo,42,"GPL-3.0",
            DateTimeOffset.Now,"main",tag,tag,$"https://github.com/{repo}/releases/tag/{tag}",DateTimeOffset.Now,list.ToArray(),"# Fixture");
    }
    void Lmb() {
        var zip=Zip(("larp-more-better-v0.6.3-universal/bin/larp.exe","lmb"),("larp-more-better-v0.6.3-universal/bin/launch.ps1","# fixture"),
            ("larp-more-better-v0.6.3-universal/bin/D3D12/D3D12Core.dll","core"),("larp-more-better-v0.6.3-universal/options.ini","frame_rate = 60"),
            ("larp-more-better-v0.6.3-universal/larp-launcher.exe","launcher"));
        string sums=Sha(zip)+" *larp-more-better-v0.6.3-universal.zip\n";
        Release("larp-more-better/larp-more-better","v0.6.3",("larp-more-better-v0.6.3-SHA256SUMS.txt",Encoding.UTF8.GetBytes(sums)),("larp-more-better-v0.6.3-universal.zip",zip));
        // 0.7 as published: other file names, no launch.ps1, its launcher starts the game.
        const string next="LarpMoreBetter-0.7.0-experimental";
        var zip7=Zip((next+"/bin/larp.exe","lmb 0.7"),(next+"/bin/D3D12/D3D12Core.dll","core"),(next+"/larp-launcher.exe","launcher 0.7"),(next+"/README.txt","readme"));
        Publish("larp-more-better/larp-more-better","v0.7.0-experimental",true,
            [(next+".SHA256SUMS.txt",Encoding.UTF8.GetBytes(Sha(zip7)+"  "+next+".zip\n")),(next+".zip",zip7)]);
    }
    internal void Vodka(string tag) {
        var core=Encoding.UTF8.GetBytes("fixture D3D12Core");
        // One runtime package for every release, as nuget.org serves one file per version.
        if(!files.TryGetValue(Nuget,out var nupkg))files[Nuget]=nupkg=Zip(("build/native/bin/x64/D3D12Core.dll","fixture D3D12Core"),("LICENSE.txt","license"));
        var zip=Zip(("vodka.exe","vodka "+tag),("vodka-launcher.exe","launcher"),("scripts/get-runtimes.ps1",Script(Nuget,Sha(nupkg),Sha(core))),("shader-replace/a.dxil","x"));
        Release("skuza-oss/vodka",tag,("SHA256SUMS.txt",Encoding.UTF8.GetBytes(Sha(zip)+"  vodka-win64.zip\n")),("vodka-win64.zip",zip),("VODKA-Setup.exe",[1,2,3]));
    }

    internal override async Task<ModInfo> Describe(ModEntry mod,bool refresh,CancellationToken cancel){
        if(StallLmb && mod.Repo==EngineStore.Find("lmb")!.Repo)await Task.Delay(Timeout.Infinite,cancel);
        return infos.TryGetValue(mod.Repo,out var info)?info:throw new FileNotFoundException(mod.Repo);
    }
    internal override Task<ModRelease[]> Releases(ModEntry mod,bool refresh,CancellationToken cancel){
        cancel.ThrowIfCancellationRequested();
        if(EmptyVodka && mod.Repo==EngineStore.Find("vodka")!.Repo){
            VodkaAnswered.TrySetResult();
            return Task.FromResult(Array.Empty<ModRelease>());
        }
        return releases.TryGetValue(mod.Repo,out var list)?Task.FromResult(list.ToArray()):Task.FromException<ModRelease[]>(new FileNotFoundException(mod.Repo));
    }
    internal override Task<byte[]> Download(string url,CancellationToken cancel) {
        if(!files.TryGetValue(url,out var data))return Task.FromException<byte[]>(new FileNotFoundException(url));
        if(BreakLmbSums && url.EndsWith("SHA256SUMS.txt") && url.Contains("larp-more-better"))data=Encoding.UTF8.GetBytes(new string('0',64)+" *larp-more-better-v0.6.3-universal.zip\n");
        return Task.FromResult(data);
    }
    internal override Task DownloadFile(Uri uri,string path,long limit,IProgress<(long Done,long Total)>? progress,CancellationToken cancel,bool runtime=false) {
        if(!Allowed(uri) && !(runtime && AllowedRuntime(uri)))return Task.FromException(new ModException("Blocked address: "+uri.Host));
        if(!files.TryGetValue(uri.ToString(),out var data))return Task.FromException(new FileNotFoundException(uri.ToString()));
        File.WriteAllBytes(path,data);
        progress?.Report((data.Length,data.Length));
        return Task.CompletedTask;
    }
}
#endif
