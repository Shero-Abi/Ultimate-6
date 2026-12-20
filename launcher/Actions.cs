using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using static Coast.Loc;

namespace Coast;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) {
        try {
#if !OFFLINE
#if DEBUG
            if(args is ["--verify-gpu-report",var file])return CheckGpu.VerifyReport(file);
            // Checks never read or write this user's catalog copies and never ask the online service.
            if(args.Length>0 && (args[0].StartsWith("--verify",StringComparison.Ordinal) || args[0]=="--six-fixture")){
                CatalogFeed.Folder=Path.Combine(Path.GetTempPath(),"U6-catalog-check-"+Guid.NewGuid().ToString("N"));
                CatalogFeed.Source=(_,_)=>Task.FromResult<byte[]?>(null);
            }
            if(args is ["--verify-rendering",var root])return CheckRendering.Run(Path.GetFullPath(root));
            if(args is ["--six-fixture",var mode,..var flags])return SixRuntime.FixtureMain(mode,flags);
#endif
#endif
#if DEBUG
            if(args is ["--verify-engine-setup",var engineInput,var engineTest,var networkMode])
                return CheckEngineSetup.Run(engineInput,engineTest,networkMode=="live").GetAwaiter().GetResult();
            if(args is ["--verify-mirrors",var signed,var outputDir])
                return CheckLauncherMirrors.Run(signed,outputDir).GetAwaiter().GetResult();
#endif
            if(args is ["--finish-update",var owner,var action])return LauncherInstall.Finish(owner,action);
            var app=new Application();
            // Measurement runs start the game here, as "Play" does, with the saved settings
            // (`werkzeuge/messen/titelmessung.py --launcher`).
            if(args is ["--launch"]){
                var config=GameLibrary.Current(AppContext.BaseDirectory);
                config.Load();
                return config.LaunchHere();
            }
            if(args is ["--check-lmb"] or ["--check-dlss-beta"]){
                var config=GameLibrary.Current(AppContext.BaseDirectory);
                config.CoreCheck=args[0]=="--check-lmb";
                config.Load();
                if(!config.CoreCheck && config.RequireBeta()==null)return 2;
                return config.CheckLmb();
            }
            if(args is ["--check"]){
                var config=GameLibrary.Current(AppContext.BaseDirectory);
                config.CoreCheck=true;
                var shell=new Shell(config);
                if(!shell.ReadyForLaunch())return 2;
                config.PlayPlan();
                return 0;
            }
#if !OFFLINE
#if DEBUG
            if(args is ["--verify-directory",var checks,var endpoint])return OnlineWindow.CheckDirectory(checks,endpoint);
            if(args is ["--verify-runner",var runnerOutput,var chosenEngine]){
                OnlineWindow.CheckPortableRunner(runnerOutput,chosenEngine);
                return 0;
            }
            if(args is ["--verify-manual-update",var oldMarker,var payload,var scratchUpdate])
                return Shell.VerifyManualUpdate(Path.GetFullPath(oldMarker),Path.GetFullPath(payload),Path.GetFullPath(scratchUpdate));
            if(args is ["--verify-launcher-update"])return Shell.VerifyLauncherUpdate();
            if(args is ["--verify-private-host",var releaseFolder,var guestRunner,var testRoot])
                return SixRuntime.CheckPackage(releaseFolder,guestRunner,testRoot,true);
            if(args is ["--verify-package",var source,var runner,var destination])
                return SixRuntime.CheckPackage(source,runner,destination);
            if(args is ["--verify-six",var output])return OnlineWindow.CheckProcesses(Path.GetFullPath(output));
            if(args is ["--verify-library",var libraryEngine,var libraryOutput])return Shell.VerifyLibrary(Path.GetFullPath(libraryEngine),Path.GetFullPath(libraryOutput));
            if(args is ["--verify-lmb-quick",var runtime,var quickRoot])return Shell.VerifyLmbQuick(Path.GetFullPath(runtime),Path.GetFullPath(quickRoot));
            if(args is ["--verify",var folder])return Shell.Verify(Path.GetFullPath(folder));
            if(args is ["--verify-dlss-beta",var engineFolder,var packages,var betaTests])
                return Shell.VerifyDlss(Path.GetFullPath(engineFolder),Path.GetFullPath(packages),Path.GetFullPath(betaTests));
            if(args is ["--verify-catalog-live",var catalogOutput])return Shell.VerifyCatalogsLive(Path.GetFullPath(catalogOutput));
            if(args is ["--verify-warmup-live",var warmRoot,var warmOutput])return Shell.VerifyWarmupLive(Path.GetFullPath(warmRoot),Path.GetFullPath(warmOutput));
            if(args is ["--verify-warmup-stop",var stopRoot,var stopOutput])return Shell.VerifyWarmupStop(Path.GetFullPath(stopRoot),Path.GetFullPath(stopOutput));
            if(args is ["--verify-report-live",var reportOutput])return Shell.VerifyReportLive(Path.GetFullPath(reportOutput));
            if(args is ["--verify-heap-live",var heapEngine,var heapOutput])return Shell.VerifyHeapLive(Path.GetFullPath(heapEngine),Path.GetFullPath(heapOutput));
            if(args is ["--verify-fidelity",var archives,var installDir,var scratch])
                return Shell.VerifyFidelity(Path.GetFullPath(archives),Path.GetFullPath(installDir),Path.GetFullPath(scratch));
            if(args is ["--verify-fidelity-live",var liveRoot,var liveOutput])
                return Shell.VerifyFidelity(null,Path.GetFullPath(liveRoot),Path.GetFullPath(liveOutput));
            if(args is ["--verify-engines-live",var engineOut])return Shell.VerifyEnginesLive(Path.GetFullPath(engineOut));
            if(args is ["--verify-engine-cards",var cardsOut])return Shell.VerifyEngineCards(Path.GetFullPath(cardsOut),false);
            if(args is ["--verify-engine-cards-live",var liveCards])return Shell.VerifyEngineCards(Path.GetFullPath(liveCards),true);
            if(args is ["--verify-mods-live",var modsOutput])return Shell.VerifyModsLive(Path.GetFullPath(modsOutput));
            if(args is ["--live",var liveDir,var mon])return Shell.Live(Path.GetFullPath(liveDir),int.Parse(mon));
            if(args is ["--logolab",var lab])return LogoLab.Run(Path.GetFullPath(lab));
            if(args is ["--panels",var panelDir,..var panelKeys])return Shell.RenderPanels(Path.GetFullPath(panelDir),panelKeys);
            if(args is ["--render",var target,..var list])return Shell.RenderSizes(Path.GetFullPath(target),list);
#endif
#endif
#if DEBUG
            if(args is ["--verify-bundle",var bundlePath,var bundleScratch])
                return Shell.VerifyBundle(Path.GetFullPath(bundlePath),Path.GetFullPath(bundleScratch));
#endif
            using var show=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\Ultimate6-Show",out var created);
            using var single=new Mutex(true,GameLibrary.Single,out var first);
            if(!first) {
                if(GameLibrary.IsSetup)MessageBox.Show(T(
                    "Close the running Ultimate 6 launcher before setting up another edition.",
                    "Schließe den laufenden Ultimate 6 Launcher, bevor du eine weitere Ausgabe einrichtest."),"Ultimate 6");
                else if(!created)show.Set();
                else MessageBox.Show(T("Ultimate 6 is already open.","Ultimate 6 ist bereits geöffnet."),"Ultimate 6");
                return 0;
            }
            var library=GameLibrary.Open(AppContext.BaseDirectory);
            if(library==null)return 0;
            if(GameLibrary.IsSetup){
                // Only hand off to the copy just installed. Never launch from an existing target.
                using var original=File.OpenRead(Environment.ProcessPath!);
                using var installed=File.OpenRead(library.At("Ultimate6.exe"));
                if(!System.Security.Cryptography.SHA256.HashData(original).SequenceEqual(System.Security.Cryptography.SHA256.HashData(installed)))
                    throw new InvalidDataException("Ultimate6.exe");
                // The next process checks whether it created the named mutex. Release alone
                // leaves this instance's handle alive until Main returns.
                single.ReleaseMutex();
                single.Dispose();
                using var launcher=Process.Start(new ProcessStartInfo(installed.Name){UseShellExecute=false,WorkingDirectory=library.Root});
                return launcher==null?1:0;
            }
            var window=new Shell(library);
            app.MainWindow=window;
            var listener=ThreadPool.RegisterWaitForSingleObject(show,(_,_)=>app.Dispatcher.BeginInvoke(()=>{
                if(window.WindowState==WindowState.Minimized)window.WindowState=WindowState.Normal;
                window.Activate();
            }),null,Timeout.Infinite,false);
            window.EnableUpdates();
            try {
                int result=app.Run(window);
                if(result==0)window.InstallOnExit();
                return result;
            }
            finally { listener.Unregister(null); }
        } catch(Exception ex) {
            if(args is ["--check"] or ["--check-lmb"] or ["--check-dlss-beta"])return 1;
#if DEBUG
            if(args.Length>0){File.WriteAllText("verification-error.txt",ex.ToString()); return 1;}
#endif
            MessageBox.Show(ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Error);
            return 1;
        }
    }
}

public partial class Shell
{
    void Minimize(object s,RoutedEventArgs e)=>WindowState=WindowState.Minimized;
    void Maximize(object s,RoutedEventArgs e)=>ToggleFullscreen();
    void Exit(object s,RoutedEventArgs e)=>Close();
    void Clear(object s,RoutedEventArgs e)=>Navigate(page);
    void ResetPage(object s,RoutedEventArgs e) {
        if(matches.Length==0)return;
        if(NativeQuick && matches.Any(s=>s.Key=="upscaler"))cfg.Reset([Catalog.Keys["scaling_mode"]]);
        cfg.Reset(matches.Where(setting=>setting.Page!=DlssBeta.Page || setting.Key!="frame_generation"));
        // A deliberate page reset also clears its hidden method. Simply switching FG off
        // keeps the preference for next time. The beta tab shares only the multiplier.
        if(!Finding && matches.FirstOrDefault(s=>s.Key is "frame_generation" or "@ini.frame_generation" or "@graphics.frame_generation") is {} motion){
            string key=motion.Page==DlssBeta.Page?"dlss5_fg":motion.Key.Replace("frame_generation","frame_generator");
            if((advanced || U6Lmb || motion.Key.StartsWith('@')) && !matches.Any(s=>s.Key==key))
                cfg.Reset(cfg.VisibleSettings.Where(s=>s.Key==key));
        }
        if(!advanced && !cfg.External)cfg.Reset([Catalog.Keys["upscaler_mode"]]);
        RedrawHere();
        Tell(T("Defaults selected. Save with “Apply” or discard with the arrow.","Vorgaben ausgewählt. Mit „Übernehmen“ speichern oder mit dem Pfeil verwerfen."));
    }
    void Dismiss(object s,RoutedEventArgs e){
        Notice.Visibility=Visibility.Collapsed;SyncHint();
    }
    void Tell(string text,bool reload=false) {
        Notice.Visibility=Visibility.Visible;SyncHint();Message.Text=text;
        ReloadButton.Visibility=reload?Visibility.Visible:Visibility.Collapsed;
    }
    void Error(Exception ex)=>Tell(ex.Message,true);
    void Guard(Action action) {
        try {action();}catch(Exception ex){Error(ex);}
    }
    void Reload(object s,RoutedEventArgs e) {
        if(loaded && cfg.Count>0 && MessageBox.Show(this,T("Discard local changes and read the files again?","Lokale Änderungen verwerfen und Dateien neu einlesen?"),"Ultimate 6",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
        LoadConfig();
    }
    void Undo(object s,RoutedEventArgs e){
        cfg.Undo();RedrawHere();Dismiss(s,e);
    }
    void ResetAll(object s,RoutedEventArgs e){
        Flyout.IsOpen=false;cfg.Reset(cfg.VisibleSettings);RedrawHere();
        Tell(T("Defaults selected. Save with “Apply” or discard with the arrow.","Vorgaben ausgewählt. Mit „Übernehmen“ speichern oder mit dem Pfeil verwerfen."));
    }
    void ProfileMenu(object s,RoutedEventArgs e)=>Flyout.IsOpen=!Flyout.IsOpen;
    void Import(object s,RoutedEventArgs e) {
        Flyout.IsOpen=false;
        Guard(()=>{
            var dialog=new OpenFileDialog{Title=T("Load profile","Profil laden"),InitialDirectory=Directory.Exists(cfg.ProfileDir)?cfg.ProfileDir:cfg.Root,Filter="Ultimate 6 (*.json)|*.json"};
            if(dialog.ShowDialog(this)!=true)return;
            cfg.Import(dialog.FileName);RedrawHere();Tell(T("Profile loaded. Save with “Apply”.","Profil geladen. Mit „Übernehmen“ speichern."));
        });
    }
    void Export(object s,RoutedEventArgs e) {
        Flyout.IsOpen=false;
        Guard(()=>{
            Directory.CreateDirectory(cfg.ProfileDir);
            var dialog=new SaveFileDialog{Title=T("Save profile","Profil speichern"),FileName=T("My profile.json","Mein Profil.json"),InitialDirectory=cfg.ProfileDir,DefaultExt=".json",Filter="Ultimate 6 (*.json)|*.json"};
            if(dialog.ShowDialog(this)!=true)return;
            cfg.Export(dialog.FileName);Tell(T("Profile saved · ","Profil gespeichert · ")+Path.GetFileName(dialog.FileName));
        });
    }
#if !OFFLINE
    bool ModsBusy(){
        if(ModsPage.Content is not ModsWindow {Installing:true})return false;
        Tell(T("Wait for the mod installation to finish.","Bitte warte, bis die Mod installiert ist."));
        return true;
    }
#else
    static bool ModsBusy()=>false;
#endif
    void ClosingApp(object? s,CancelEventArgs e) {
        if(ModsBusy()){e.Cancel=true;return;}
        if(preparingBeta){e.Cancel=true;closeAfterBeta=true;return;}
        if(running){e.Cancel=true;WindowState=WindowState.Minimized;return;}
        if(activeDownload!=null){
            // Finish cleaning up our temporary files before shutting down the dispatcher.
            e.Cancel=true;
            closeAfterCancel=true;
            activeDownload.Cancel();
            return;
        }
        if(WarmingUp && !warmupCloseConfirmed) {
            var progress=warmupShown is {Total:>0} w?$" ({Math.Floor(w.Fraction*100):0} %)":"";
            if(MessageBox.Show(this,T("The pipeline warm-up is still running","Das Vorwärmen der Pipelines läuft noch")+progress+".\n\n"+
                T("Closing pauses it. Finished pipelines are kept; the rest is built at the next game start.",
                  "Beim Schließen wird es angehalten. Fertige Pipelines bleiben erhalten, der Rest entsteht beim nächsten Spielstart."),
                "Ultimate 6",MessageBoxButton.OKCancel,MessageBoxImage.Question)!=MessageBoxResult.OK){ e.Cancel=true; return; }
            // Asked once: Online's own exit closes again through here.
            warmupCloseConfirmed=true;
        }
#if !OFFLINE
        if(OnlinePage.Content is OnlineWindow online){e.Cancel=true;online.ExitPage(Close);return;}
#endif
        if(loaded && cfg.Count>0) {
            var choice=MessageBox.Show(this,T("Apply changes before closing?","Änderungen vor dem Schließen übernehmen?"),"Ultimate 6",MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
            if(choice==MessageBoxResult.Cancel)e.Cancel=true;
            if(choice==MessageBoxResult.Yes)e.Cancel=!TrySave();
        }
        // Only a close that really happens ends the warm-up.
        if(!e.Cancel){ closingApp=true; StopWarmupForGame(); }
        else warmupCloseConfirmed=false;
    }
    void CheckGame() {
        // A game from any engine folder locks the start: two games must never share the title at once.
#if !OFFLINE
        foreach(var engine in EngineStore.Catalog.Where(e=>!e.Builtin))
            if(Engines.IsInstalled(engine) && Engines.Running(engine,gameOnly:true))
                throw new IOException(string.Format(T("{0} is already running. Please quit the game first.","{0} läuft bereits. Bitte zuerst das Spiel beenden."),engine.Name));
#endif
        // A game from either combined slot locks the start, not just the selected one.
        foreach(string name in new[]{"u6","larp"}) {
            foreach(var p in Process.GetProcessesByName(name)) {
                using(p) {
                    try {
                        if(p.HasExited || warmup?.Owns(p)==true)continue;
                        if(Configuration.LmbBinDirs(cfg.Root).Append(cfg.At("bin"))
                            .Append(Path.Combine(DlssSession.PathFor(cfg.BetaFolder),"bin"))
                            .Contains(Path.GetDirectoryName(p.MainModule?.FileName),StringComparer.OrdinalIgnoreCase))
                            throw new IOException(T("Ultimate 6 is already running. Please quit the game first.","Ultimate 6 läuft bereits. Bitte zuerst das Spiel beenden."));
                    } catch(Exception e) when(e is Win32Exception or InvalidOperationException) { }
                }
            }
        }
    }
    bool TrySave(){
        if(!loaded || running || prelaunchWarmup)return false;
        try{
            CheckGame();cfg.Save();RedrawHere();Tell(T("Settings saved.","Einstellungen gespeichert."));return true;
        }catch(Exception ex){ Error(ex);return false;}
    }
    void Save(object s,RoutedEventArgs e)=>TrySave();
    void GameActivity(bool active) {
        running=active;
#if !OFFLINE
        AnimateCoffee();
#endif
        if(!active)CheckWarmupNeed();
        SyncWarmup();
        UpdateLabels();
#if !OFFLINE
        if(OnlinePage.Content is OnlineWindow online)online.SetOtherGame(active && !online.Playing);
#endif
        if(!loaded)return;
        if(active){Refresh();return;}
        try {
            cfg.ReloadAfterGame();
            RedrawHere();
            if(cfg.Count>0)Tell(T("Your changes are ready to apply.","Du kannst deine Änderungen jetzt übernehmen."));
        } catch(Exception ex) { Refresh();Error(ex); }
    }

    bool closingApp,preparingBeta,closeAfterBeta;
    void SetBetaBusy(bool busy){
        if(busy==preparingBeta)return;
        preparingBeta=busy;
        MainPanel.IsEnabled=Modes.IsEnabled=Tools.IsEnabled=!busy;
        UndoButton.IsEnabled=!busy && cfg.Count>0;
        if(busy)Picker.IsOpen=Flyout.IsOpen=false;
    }
    void PlayNow(object s,RoutedEventArgs e)=>StartGame(null);
    async void StartGame(string? session)=>await StartGameAsync(session);
    internal async Task StartGameAsync(string? session){
        if(!loaded || running || prelaunchWarmup || checkingPackages || !Play.IsEnabled || ModsBusy())return;
        WarmupMenu.IsOpen=false;
#if !OFFLINE
        if(NeedsInstall){ await InstallEngine(cfg.Runtime!); return; }
#endif
        bool started=false;
        var restoreState=WindowState;
        try{
            bool prebuild=cfg.IsLmb && !cfg.External && session==null;
            if(prebuild){
                if(cfg.Problem() is string issue)throw new IOException(issue);
                cfg.RequireBeta();
                CheckGame();
                cfg.Save(true);
                RedrawHere();
                string? wanted=WarmupApplies?cfg.WarmupPlan(WarmupScript).Settings:null;
                if(WarmingUp || WarmupNeededNow){
                    prelaunchWarmup=true;
                    Refresh();
                    UpdateLabels();
                    Warmup.State? result;
                    if(WarmingUp){
                        if(WarmupApplies && wanted!=null && warmupSettings==wanted && warmupTask!=null){
                            result=await warmupTask;
                        } else {
                            await StopWarmupAsync();
                            if(closingApp || Dispatcher.HasShutdownStarted)return;
                            result=WarmupNeededNow?await StartWarmup():new("done",0,0,0,1,null);
                        }
                    } else {
                        result=await StartWarmup();
                    }
                    if(closingApp || Dispatcher.HasShutdownStarted)return;
                    if(result?.Stage!="done"){
                        if(result?.Stage=="cancelled")
                            Tell(T("Launch cancelled because pipeline warm-up was stopped.","Spielstart abgebrochen, da das Vorwärmen der Pipelines angehalten wurde."));
                        return;
                    }
                    if(cfg.External || !cfg.IsLmb)return;
                }
                CheckGame();
            } else {
                // The game must not start while the warm-up holds its cache: it ends first, nothing finished is lost.
                await StopWarmupAsync();
                CheckGame();
            }
            if(cfg.CurrentBeta is {Staged:true}){
                SetBetaBusy(true);
                prelaunchWarmup=true;
                Refresh();
                PlayText.Text=T("Checking beta files …","Prüfe Beta-Dateien …");
            }
            Action onStarted=()=>{
                SetBetaBusy(false);
                prelaunchWarmup=false;
                started=true;
                GameActivity(true);
                if(session==null)WindowState=WindowState.Minimized;
            };
            int exit=
#if DEBUG && !OFFLINE
                LaunchTestRun!=null?await LaunchTestRun(onStarted,session):
#endif
                await cfg.Launch(onStarted,session,()=>closeAfterBeta || closingApp || Dispatcher.HasShutdownStarted);
            GameActivity(false);
            if(exit!=0)Tell(T("Game ended · code ","Spiel beendet · Code ")+$"0x{exit:X8}. "+T("Logs under System.","Protokolle unter System."));
        }catch(Exception ex){Error(ex);}
        finally{
            bool wasPrelaunch=prelaunchWarmup;
            SetBetaBusy(false);
            prelaunchWarmup=false;
            if(started && running)GameActivity(false);
            else if(wasPrelaunch && loaded){ Refresh(); UpdateLabels(); }
            if(started && WindowState==WindowState.Minimized)WindowState=restoreState;
            if(closeAfterBeta){closeAfterBeta=false;Close();}
        }
    }
    void HideOnline() {
        OnlinePage.Visibility=Visibility.Collapsed;
        UpdateLabels();
        ShowLauncherLayers();
    }
    void ShowLauncherLayers() {
        MainPanel.Visibility=Tools.Visibility=Actions.Visibility=Visibility.Visible;
        SyncWarmup();
        Modes.Visibility=Visibility.Visible;
        MarkTab(LauncherTab,true);
        MarkTab(Multiplayer,false);
        MarkTab(ModsTab,false);
    }
    void HideLauncherLayers() {
        Picker.IsOpen=Flyout.IsOpen=false;
        MainPanel.Visibility=Tools.Visibility=Actions.Visibility=Visibility.Collapsed;
        MarkTab(Simple,false);
        MarkTab(Advanced,false);
        Modes.Visibility=Visibility.Collapsed;
        MarkTab(LauncherTab,false);
        SyncWarmup();
    }
    void OpenLauncher(object sender,RoutedEventArgs e) {
        if(ModsVisible){
            ModsPage.Visibility=Visibility.Collapsed;
            ShowLauncherLayers();
            Navigate(page);
            ResizeContent(Layout.ActualWidth>0?Layout.ActualWidth:Width,Layout.ActualHeight>0?Layout.ActualHeight:Height);
            return;
        }
        if(OnlineVisible)SetMode(advanced);
    }
#if !OFFLINE
    void OpenMods(object sender,RoutedEventArgs e) {
        if(ModsVisible || !loaded)return;
        if(OnlineVisible && OnlinePage.Content is OnlineWindow online) {
            // Leaving Online ends a browsing session the same way the Launcher button does.
            if(!online.Playing){online.ExitPage(()=>OpenMods(sender,e));return;}
            OnlinePage.Visibility=Visibility.Collapsed;
            UpdateLabels();
        }
        var mods=ModsPage.Content as ModsWindow ?? CreateMods();
        SetPalette(mods);
        HideLauncherLayers();
        MarkTab(Multiplayer,false);
        MarkTab(ModsTab,true);
        ModsPage.Content=mods;
        ModsPage.Visibility=Visibility.Visible;
        ResizeContent(Layout.ActualWidth>0?Layout.ActualWidth:Width,Layout.ActualHeight>0?Layout.ActualHeight:Height);
    }
#if DEBUG
    internal string? OnlineTestFolder;
    internal ModSource? ModsTestSource;
    internal string? ModsTestFolder;
    internal string? ModsTestLocal;
    ModsWindow CreateMods()=>new(cfg,entries:ModsTestSource==null?null:ModsWindow.Embedded().Where(m=>m.Package==null).ToArray(),mods:ModsTestSource,data:ModsTestFolder,running:()=>running || prelaunchWarmup,localMods:ModsTestLocal);
#else
    ModsWindow CreateMods()=>new(cfg,running:()=>running || prelaunchWarmup);
#endif
    void OpenOnline(object sender,RoutedEventArgs e) {
        if(OnlineVisible || ModsBusy())return;
        ModsPage.Visibility=Visibility.Collapsed;
        MarkTab(ModsTab,false);
        Picker.IsOpen=Flyout.IsOpen=false;
        var folder=cfg.OnlineRoot;
#if DEBUG
        folder=OnlineTestFolder??folder;
#endif
        bool resume=OnlinePage.Content is OnlineWindow;
        var online=OnlinePage.Content as OnlineWindow ?? new OnlineWindow(folder,cfg,()=>{ StopWarmupForGame(); CheckGame(); });
        SetPalette(online);
        online.SetOtherGame(running && !online.Playing);
        online.GameActivity=GameActivity;
        online.OnExit=()=>{
            OnlinePage.Content=null;
            HideOnline();
            Navigate(page);
            Multiplayer.Focus();
        };
        MainPanel.Visibility=Tools.Visibility=Actions.Visibility=Visibility.Collapsed;
        MarkTab(Simple,false);
        MarkTab(Advanced,false);
        Modes.Visibility=Visibility.Collapsed;
        MarkTab(LauncherTab,false);
        MarkTab(Multiplayer,true);
        OnlinePage.Content=online;
        // ResizeContent uses the active page to decide whether to show the launcher help.
        OnlinePage.Visibility=Visibility.Visible;
        SyncWarmup();
        UpdateLabels();
        ResizeContent(Layout.ActualWidth>0?Layout.ActualWidth:Width,Layout.ActualHeight>0?Layout.ActualHeight:Height);
        if(!resume)online.Home();
    }
#endif
    void KeyPress(object s,KeyEventArgs e) {
        if(preparingBeta)return;
#if !OFFLINE
        // The bug report card keeps its keys: Escape closes it, everything else goes to its fields.
        if(ReportLayer.Visibility==Visibility.Visible){
            if(e.Key==Key.Escape && !reportSending){ CloseReport(); e.Handled=true; }
            return;
        }
#endif
        if(!loaded)return;
        if(Sidebar.IsKeyboardFocusWithin && e.Key is Key.Up or Key.Down){
            Control[] items=[LauncherTab,Multiplayer,ModsTab,ReportButton,NightSwitch,UpdateButton];
            int i=Array.FindIndex(items,item=>item.IsKeyboardFocusWithin);
            int step=e.Key==Key.Up?-1:1;
            for(int next=i+step;next>=0 && next<items.Length;next+=step){
                if(items[next].Visibility==Visibility.Visible && items[next].IsEnabled && items[next].Focus())break;
            }
            e.Handled=true;
            return;
        }
        if(NightSwitch.IsKeyboardFocusWithin && e.Key is Key.Enter or Key.Space or Key.Left or Key.Right)return;
        if(AdvancedSwitch.IsKeyboardFocusWithin && e.Key is Key.Enter or Key.Space or Key.Left or Key.Right)return;
        if(OnlineVisible || ModsVisible){
            if(e.Key==Key.F11){if(!e.IsRepeat)ToggleFullscreen();e.Handled=true;}
            return;
        }
        if(previewMode!=0) {
            if(e.Key==Key.F1){ if(!e.IsRepeat)Preview(s,e); }
            else if(e.Key==Key.Escape)ClosePreview(s,e);
            else return;
            e.Handled=true;
            return;
        }
        if(Picker.IsOpen || Flyout.IsOpen || WarmupMenu.IsOpen) {
            if(e.Key==Key.Escape) {
                Picker.IsOpen=Flyout.IsOpen=WarmupMenu.IsOpen=false;
                e.Handled=true;
            }
            return;
        }
        bool ctrl=Keyboard.Modifiers==ModifierKeys.Control;
        if(e.Key==Key.F11 || (e.Key==Key.Escape && fullscreen && !Finding && !Notice.IsVisible)) {
            if(!e.IsRepeat)ToggleFullscreen();
            e.Handled=true;
            return;
        }
        if(ctrl && e.Key is Key.K or Key.F)Find(s,e);
        else if(ctrl && e.Key==Key.S && SaveButton.IsEnabled)TrySave();
        else if(ctrl && e.Key==Key.Enter && !e.IsRepeat)PlayNow(this,e);
        else if(e.Key==Key.Escape && Finding)Navigate(page);
        else if(e.Key==Key.Escape && Notice.IsVisible)Dismiss(s,e);
        else if(e.Key==Key.F1 && !e.IsRepeat){if(cfg.External)OpenCategory(OverlayPage);else Preview(s,e);}
        else if(ctrl && e.Key==Key.Tab) {
            CyclePage(1);
        }
        else if(ctrl && InfoPanel.IsVisible && e.Key==Key.PageUp)InfoScroll.PageUp();
        else if(ctrl && InfoPanel.IsVisible && e.Key==Key.PageDown)InfoScroll.PageDown();
        else if(e.Key==Key.PageUp)MoveRow(-Math.Max(1,(int)(Scroller.Height/rowHeight)));
        else if(e.Key==Key.PageDown)MoveRow(Math.Max(1,(int)(Scroller.Height/rowHeight)));
        else if(Search.IsKeyboardFocused && e.Key is Key.Down or Key.Enter && rows.Count>0)FocusRow(0);
        else if(Search.IsKeyboardFocused)return;
        else if(e.Key is Key.Home or Key.End && rows.Count>0)FocusRow(e.Key==Key.Home?0:rows.Count-1);
        else if(e.Key==Key.Down && (Modes.IsKeyboardFocusWithin || Navigation.IsKeyboardFocusWithin) && rows.Count>0)FocusRow(selected);
#if !OFFLINE
        else if(e.Key==Key.Up && selected==0 && Rows.IsKeyboardFocusWithin && EnginePanel.Visibility==Visibility.Visible)
            FocusCurrentEngine();
        else if(e.Key==Key.Down && EngineStrip.IsKeyboardFocusWithin && rows.Count>0)FocusRow(selected);
#endif
        else if(e.Key is Key.Up or Key.Down){
            int direction=e.Key==Key.Up?-1:1;
            if(!MoveBetaAction(direction))MoveRow(direction);
        }
        else if(e.Key is Key.Left or Key.Right) {
            if(page==DlssBeta.Page && Rows.Children.OfType<Button>().Any(b=>b.IsKeyboardFocused))return;
            int dir=e.Key==Key.Left?-1:1;
#if !OFFLINE
            if(EngineStrip.IsKeyboardFocusWithin)FocusNextEngine(dir);
            else
#endif
            if(Modes.IsKeyboardFocusWithin)CyclePage(dir);
            else if(Rows.IsKeyboardFocusWithin || Keyboard.FocusedElement is not Button)Step(selected,dir);
            else return;
        }
        else if(e.Key==Key.Enter && rows.Count>0 && (Rows.IsKeyboardFocusWithin && rows.Any(r=>r.Field.IsKeyboardFocused) || Keyboard.FocusedElement is not Button))OpenChoices(selected);
        else return;
        e.Handled=true;
    }

    void Preview(object sender,RoutedEventArgs e) {
        if(previewMode==2){ ClosePreview(sender,e); return; }
        previewMode++;
        Stage.Visibility=Visibility.Hidden;
        PreviewLayer.Visibility=Visibility.Visible;
        UpdatePreview();
        PreviewNext.Focus();
    }
    void ClosePreview(object sender,RoutedEventArgs e) {
        previewMode=0;
        Stage.Visibility=Visibility.Visible;
        PreviewLayer.Visibility=Visibility.Collapsed;
        if(rows.Count>0)FocusRow(selected);
    }

    void UpdatePreview() {
        var mode=previewMode==2?"expanded":cfg["panel_small_detail"]=="0"?"minimal":"compact";
        var image=OverlaySample.Draw(cfg,mode);
        PreviewImage.Source=image;
        PreviewImage.Tag=mode;
        var k=Math.Clamp(Layout.ActualHeight/1080,.8,1.8)*int.Parse(cfg["panel_scale"])/100;
        // Keep the sample controls clear of the HUD in small windows, even at 200%.
        bool stacked=Layout.ActualWidth<image.Width*k+444;
        double maxH=Math.Max(1,Layout.ActualHeight-(stacked?112:44));
        k=Math.Min(k,Math.Min(maxH/image.Height,Math.Max(1,Layout.ActualWidth-40)/image.Width));
        PreviewNote.Visibility=Layout.ActualWidth<455?Visibility.Collapsed:Visibility.Visible;
        PreviewImage.Width=image.Width*k;
        PreviewImage.Height=image.Height*k;
        bool right=cfg.PanelCorner.EndsWith("right");
        bool bottom=cfg["panel_corner"].StartsWith("bottom");
        PreviewPanel.HorizontalAlignment=right?HorizontalAlignment.Right:HorizontalAlignment.Left;
        PreviewPanel.VerticalAlignment=bottom?VerticalAlignment.Bottom:VerticalAlignment.Top;
        PreviewBar.HorizontalAlignment=right?HorizontalAlignment.Left:HorizontalAlignment.Right;
        PreviewBar.VerticalAlignment=stacked && bottom?VerticalAlignment.Top:VerticalAlignment.Bottom;
    }
}
