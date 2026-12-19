using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Coast.Loc;

namespace Coast;

// Quick start's NVIDIA heap button and the pipeline warm-up card above Play.
public partial class Shell
{
    // ---- NVIDIA shader heap
    NvidiaHeap.Status? heap;
    bool heapBusy, heapChecked;
    string U6Root=>Configuration.LmbRoots(cfg.Root).First();

    // Only with an NVIDIA card and the U6 engine's tool present; in quick start.
    bool HeapAvailable=>loaded && !cfg.External && Hardware.HasNvidia && File.Exists(Path.Combine(U6Root,"bin","u6.exe"));

    async Task CheckHeap(Task<NvidiaHeap.Status?> query) {
        heapBusy=true;
        // The Shell constructor runs before Application.Run installs WPF's synchronization context.
        var ui=Dispatcher;
        NvidiaHeap.Status? result;
        try { result=await query.ConfigureAwait(false); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException) {
            result=null;
        }
        if(ui.HasShutdownStarted)return;
        try {
            await ui.InvokeAsync(()=>{
                heap=result;
                heapBusy=false;
                heapChecked=true;
                SyncHeapTool();
            });
        } catch(OperationCanceledException) when(ui.HasShutdownStarted) { }
    }

    internal void SyncHeapTool() {
        bool show=HeapAvailable && !advanced && !OnlineVisible && !ModsVisible;
        PresetTool.Visibility=(!advanced || cfg.External) && !OnlineVisible && !ModsVisible?Visibility.Visible:Visibility.Collapsed;
        HeapTool.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!show)return;
        if(!heapChecked && !heapBusy){
            // Even the read-only status check starts the engine's tool. Validate
            // its files first and keep them open until the query completes.
            string root=U6Root;
            _=CheckHeap(Task.Run(async ()=>{
                using var lease=NvidiaHeap.Trusted(root);
                return lease==null?null:await NvidiaHeap.Query(lease.Tool);
            }));
        }
        bool active=!heapBusy && heap?.U6.Managed==true;
        HeapLabel.Text=heapBusy?T("NVIDIA heap …","NVIDIA-Heap …"):
            heap is {Remove:false,Blocked:false} && !active?T("Enable NVIDIA heap","NVIDIA-Heap aktivieren"):T("NVIDIA heap","NVIDIA-Heap");
        HeapGlyph.Text=active?"\uE73E":"\uE945";
        HeapGlyph.Foreground=active?ColorOf("Pink"):HeapLabel.Foreground;
        HeapSize.Text=active?$"{heap!.U6.Mb} MB":"";
        HeapSizeBadge.Visibility=active?Visibility.Visible:Visibility.Collapsed;
        HeapTool.IsEnabled=!heapBusy && heap?.Blocked!=true;
        string action=heapBusy?T("Checking the NVIDIA profile …","NVIDIA-Profil wird geprüft …"):
            heap==null?T("Click to check the NVIDIA profile again.","Klicken, um das NVIDIA-Profil erneut zu prüfen."):
            heap.Blocked?T("A separate NVIDIA application profile would also be changed. Check it in the NVIDIA settings.",
                "Ein separates NVIDIA-Programmprofil wäre ebenfalls betroffen. Bitte in den NVIDIA-Einstellungen prüfen."):
            heap.Remove?T("Remove the entire shared NVIDIA profile for U6, Larp and VODKA. Driver defaults apply at the next game start.",
                "Gesamtes gemeinsames NVIDIA-Profil für U6, Larp und VODKA entfernen. Ab dem nächsten Spielstart gelten die Treiberstandards."):
            string.Format(T("Set the shared NVIDIA shader heap for U6, Larp and VODKA to {0} MB at the next game start.",
                "Gemeinsamen NVIDIA-Shader-Heap für U6, Larp und VODKA auf {0} MB setzen. Gilt ab dem nächsten Spielstart."),heap.Wanted);
        HeapTool.ToolTip=action;
        AutomationProperties.SetName(HeapTool,active?$"{HeapLabel.Text} {HeapSize.Text}":HeapLabel.Text);
        AutomationProperties.SetHelpText(HeapTool,action);
    }

    async void HeapClick(object sender,RoutedEventArgs e) {
        if(heapBusy || heap?.Blocked==true)return;
        var displayed=heap;
        heapBusy=true; SyncHeapTool();
        NvidiaHeap.Lease? lease=null;
        try {
            lease=await Task.Run(()=>NvidiaHeap.Trusted(U6Root));
            if(lease==null){
                heap=null;
                Tell(T("The Ultimate 6 engine is incomplete or changed. Reinstall the launcher update.","Die Ultimate-6-Engine ist unvollständig oder verändert. Spiele das Launcher-Update erneut ein."),true);
                return;
            }
            string tool=lease.Tool;
            var current=await Task.Run(()=>NvidiaHeap.Query(tool));
            await ToggleHeap(displayed,current,status=>NvidiaHeap.Apply(tool,status));
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException) {
            heap=null;
            Tell(T("The NVIDIA profile could not be read. ","Das NVIDIA-Profil konnte nicht gelesen werden. ")+ex.Message,true);
        } finally { lease?.Dispose(); heapBusy=false; SyncHeapTool(); }
    }

    async Task ToggleHeap(NvidiaHeap.Status? displayed,NvidiaHeap.Status? current,
        Func<NvidiaHeap.Status,Task<(NvidiaHeap.Outcome Result,NvidiaHeap.Status? Now)>> apply) {
        heap=current;
        if(heap==null){
            Tell(T("Could not verify the NVIDIA profile. Nothing changed.","NVIDIA-Profil konnte nicht geprüft werden. Keine Änderung."),true);
            return;
        }
        // A background profile change must never reverse the action the user clicked.
        if(displayed==null || heap.Blocked || displayed.Remove!=heap.Remove || displayed.Wanted!=heap.Wanted){
            Tell(T("NVIDIA status refreshed. Check the button before continuing.","NVIDIA-Status aktualisiert. Bitte die Schaltfläche erneut prüfen."));
            return;
        }
        Tell(heap.Remove?T("Confirm removal of the shared NVIDIA profile for U6, Larp and VODKA in Windows …",
            "Entfernen des gemeinsamen NVIDIA-Profils für U6, Larp und VODKA in Windows bestätigen …"):
            T("Confirm the NVIDIA profile change in Windows …","Änderung des NVIDIA-Profils in Windows bestätigen …"));
        var (result,now)=await apply(heap);
        if(result!=NvidiaHeap.Outcome.Declined)heap=now;
        Tell(result switch {
            NvidiaHeap.Outcome.Set=>string.Format(T("NVIDIA shader heap set to {0} MB for U6 from the next game start.",
                "NVIDIA-Shader-Heap für U6 ab dem nächsten Spielstart auf {0} MB gesetzt."),now!.U6.Mb),
            NvidiaHeap.Outcome.Removed=>T("Shared NVIDIA profile disabled. Driver defaults apply at the next game start.",
                "Gemeinsames NVIDIA-Profil deaktiviert. Ab dem nächsten Spielstart gelten die Treiberstandards."),
            NvidiaHeap.Outcome.Declined=>T("Cancelled. Nothing was changed.","Abgebrochen. Es wurde nichts geändert."),
            _=>T("Could not confirm the NVIDIA profile change.","Die Änderung des NVIDIA-Profils konnte nicht bestätigt werden.")
        },result==NvidiaHeap.Outcome.Failed);
    }

    // ---- Pipeline warm-up
    Warmup? warmup;
    Task<Warmup.State>? warmupTask;
    string? warmupSettings;
    Warmup.State? warmupShown;
    DispatcherTimer? warmupFade, warmupClock;
    DateTime warmupStage=DateTime.UtcNow;
    bool warmupNeeded, warmupCloseConfirmed, prelaunchWarmup;
    double infoMax=double.PositiveInfinity;
#if DEBUG && !OFFLINE
    CancellationTokenSource? warmupTestCancel;
    internal Func<System.Diagnostics.ProcessStartInfo,string,Action<Warmup.State>,CancellationToken,Task<Warmup.State>>? WarmupTestRun;
    internal Func<Action,string?,Task<int>>? LaunchTestRun;
    internal bool WarmingUp=>warmup!=null || warmupTestCancel!=null || warmupTask is {IsCompleted:false};
#else
    internal bool WarmingUp=>warmup!=null || warmupTask is {IsCompleted:false};
#endif

    // Ultimate 6 only (its own launch script and cache), once a game has recorded what it builds.
    bool WarmupApplies=>loaded && cfg.IsLmb && !cfg.External && Warmup.Possible(U6Root);
    // Settings and the engine's list change the answer: read again after each change (Refresh), not on resize.
    void CheckWarmupNeed()=>warmupNeeded=WarmupNeededNow;
    bool WarmupNeededNow {
        get {
            if(!WarmupApplies || cfg.Problem()!=null)return false;
            try { return !Warmup.IsWarm(U6Root,cfg.WarmupPlan(WarmupScript).Settings); }
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return false; }
        }
    }
    string WarmupScript=>cfg.At("cache","u6-warmup.ps1");

    // The prominent button above Play opens the upward Full/Fast chooser whenever U6 has recorded pipelines;
    // while running, the progress card replaces it.
    internal void SyncWarmup() {
        bool page=loaded && !OnlineVisible && !ModsVisible && previewMode==0;
        bool card=page && warmupShown!=null;
        WarmupCard.Visibility=card?Visibility.Visible:Visibility.Collapsed;
        WarmupOffer.Visibility=page && !card && !running && !prelaunchWarmup && installing==null && !WarmingUp && WarmupApplies?Visibility.Visible:Visibility.Collapsed;
        if(WarmupOffer.Visibility!=Visibility.Visible)WarmupMenu.IsOpen=false;
        LayoutWarmup();
    }

    // The warm-up button and progress card sit directly above Play, aligned to Play's right edge.
    // The help on the right ends above them, and in a narrow window the hint and notice leave their width free.
    void LayoutWarmup() {
        bool shown=WarmupCard.Visibility==Visibility.Visible || WarmupOffer.Visibility==Visibility.Visible;
        double gutter=Actions.Margin.Right;
        double offerWidth=Play.Width;
        double offerHeight=Math.Max(40,Play.Height-6);
        WarmupOffer.Width=offerWidth;
        WarmupOffer.Height=offerHeight;
        WarmupMenu.HorizontalOffset=offerWidth-WarmupMenuSurface.Width;
        WarmupCard.Margin=WarmupOffer.Margin=new Thickness(0,0,gutter,10);
        double reserve=!shown?0:WarmupCard.Visibility==Visibility.Visible?WarmupCard.ActualHeight>0?WarmupCard.ActualHeight+18:96:offerHeight+18;
        double rightGuard=WarmupCard.Visibility==Visibility.Visible?WarmupCard.Width:offerWidth;
        if(InfoPanel.Visibility==Visibility.Visible)InfoPanel.MaxHeight=Math.Max(80,infoMax-reserve);
        bool narrow=InfoPanel.Visibility!=Visibility.Visible && shown;
        Hint.Margin=new Thickness(92,4,narrow?26+rightGuard:26,0);
        Notice.MaxWidth=narrow?Math.Max(240,MainPanel.Width-rightGuard-60):700;
    }

    void WarmupOfferClick(object sender,RoutedEventArgs e) {
        if(WarmingUp || running || installing!=null || !WarmupApplies)return;
        Picker.IsOpen=Flyout.IsOpen=false;
        WarmupMenu.HorizontalOffset=WarmupOffer.Width-WarmupMenuSurface.Width;
        WarmupMenu.IsOpen=!WarmupMenu.IsOpen;
    }

    void WarmupFullClick(object sender,RoutedEventArgs e) {
        WarmupMenu.IsOpen=false;
        _=StartWarmup("full");
    }

    void WarmupFastClick(object sender,RoutedEventArgs e) {
        WarmupMenu.IsOpen=false;
        _=StartWarmup("essential");
    }

    internal Task<Warmup.State?> StartWarmup(string? tierOverride=null) {
        if(WarmingUp || running || installing!=null || !WarmupApplies)return Task.FromResult<Warmup.State?>(null);
        WarmupMenu.IsOpen=false;
        try { CheckGame(); }
        catch(Exception ex){ Error(ex); return Task.FromResult<Warmup.State?>(null); }
        (System.Diagnostics.ProcessStartInfo Plan,string Settings) plan;
        try {
            if(tierOverride is "essential" or "full")Warmup.SaveTier(U6Root,tierOverride);
            Directory.CreateDirectory(cfg.At("cache"));
            File.WriteAllText(WarmupScript,Warmup.Script,new System.Text.UTF8Encoding(true));
            plan=cfg.WarmupPlan(WarmupScript,tierOverride);
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException) { Error(ex); return Task.FromResult<Warmup.State?>(null); }
        warmupFade?.Stop();
        warmupSettings=plan.Settings;
        var task=RunWarmup(plan,tierOverride);
        warmupTask=task;
        return AwaitWarmup(task);
    }

    static async Task<Warmup.State?> AwaitWarmup(Task<Warmup.State> task)=>await task;

    async Task<Warmup.State> RunWarmup((System.Diagnostics.ProcessStartInfo Plan,string Settings) plan,string? tierOverride=null) {
        Warmup.State result;
#if DEBUG && !OFFLINE
        if(WarmupTestRun is {} testRun) {
            using var cancel=new CancellationTokenSource();
            warmupTestCancel=cancel;
            var initial=new Warmup.State("prepare",0,0,0,0,null);
            ShowWarmup(initial);
            try {
                result=await testRun(plan.Plan,plan.Settings,s=>{ if(warmupTestCancel==cancel)ShowWarmup(s); },cancel.Token);
                if(result.Stage=="done")Warmup.Stamp(U6Root,plan.Settings);
            } catch(OperationCanceledException) when(cancel.IsCancellationRequested) {
                result=initial with{Stage="cancelled",Remaining=null};
            } catch(Exception ex) {
                result=initial with{Stage="failed",Remaining=null,Message=ex.Message};
            } finally {
                if(warmupTestCancel==cancel)warmupTestCancel=null;
                warmupSettings=null;
            }
        } else
#endif
        {
            Warmup run;
            try { run=new Warmup(U6Root,plan.Plan,plan.Settings,cfg.At("logs","warmup.log"),tierOverride); }
            catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or IOException) {
                warmupSettings=null;
                Error(ex);
                return new("failed",0,0,0,0,null,ex.Message);
            }
            warmup=run;
            ShowWarmup(run.Last);
            var progress=new Progress<Warmup.State>(s=>{ if(warmup==run)ShowWarmup(s); });
            try {
                result=await run.Run(progress);
            } catch(Exception ex) {
                // Run reports its own failures; anything else still ends on the card, never as a silent stop.
                result=run.Last with{Stage="failed",Remaining=null,Message=ex.Message};
            } finally {
                if(warmup==run){ warmup=null; warmupSettings=null; }
                run.Dispose();
            }
        }
        CheckWarmupNeed();
        ShowWarmup(result);
        if(result.Stage=="done"){
            // A finished warm-up stays for a moment, then the corner is free again.
            warmupFade=new DispatcherTimer{Interval=TimeSpan.FromSeconds(9)};
            warmupFade.Tick+=(_,_)=>{ warmupFade?.Stop(); HideWarmup(); };
            warmupFade.Start();
        }
        return result;
    }

    void CancelWarmup() {
        warmup?.Cancel();
#if DEBUG && !OFFLINE
        warmupTestCancel?.Cancel();
#endif
    }

    // Before a non-U6 game, Online or closing: the tool and every worker end, and the start waits until the
    // last one is gone (they hold the game's cache, and the game check would take a worker for a running game).
    internal void StopWarmupForGame() {
        if(!WarmingUp)return;
        warmup?.CancelAndWait(TimeSpan.FromSeconds(15));
#if DEBUG && !OFFLINE
        warmupTestCancel?.Cancel();
#endif
    }
    internal async Task StopWarmupAsync() {
        if(!WarmingUp || warmupTask==null)return;
        CancelWarmup();
        await Task.WhenAny(warmupTask,Task.Delay(TimeSpan.FromSeconds(20)));
    }

    void WarmupCloseClick(object sender,RoutedEventArgs e) {
        if(WarmingUp){ CancelWarmup(); return; }
        HideWarmup();
    }

    string WarmupText(Warmup.State s) {
        string since=Warmup.Since(DateTime.UtcNow-warmupStage);
        return s.Stage switch {
            "prepare"=>T("Taking over your game settings","Spiel-Einstellungen werden übernommen")+" · "+since,
            "translate" when !string.IsNullOrEmpty(s.Message)=>string.Format(T("Translating shaders {0}","Shader werden übersetzt: {0}"),s.Message)+" · "+since,
            "translate"=>string.Format(T("{0:N0} pipelines · translating shaders","{0:N0} Pipelines · Shader werden übersetzt"),s.Total)+" · "+since,
            "compile" when s.Remaining==null=>$"{s.Warm+s.Done:N0} / {s.Total:N0}   ·   "+T("starting workers","Worker starten")+" · "+since,
            "compile"=>$"{s.Warm+s.Done:N0} / {s.Total:N0}   ·   {Warmup.Remaining(s.Remaining)}",
            "merge"=>T("Saving into the shader cache …","Wird im Shader-Cache gespeichert …"),
            "done"=>string.Format(T("{0:N0} pipelines · {1}","{0:N0} Pipelines · {1}"),s.Total,s.Message),
            "cancelled"=>T("Finished ones are kept; warm-up resumes before the next launch.","Fertige bleiben erhalten, das Vorwärmen setzt vor dem nächsten Start fort."),
            _=>s.Message??""};
    }

    void HideWarmup() {
        warmupShown=null;
        warmupClock?.Stop(); warmupClock=null;
        WarmupSweep.BeginAnimation(TranslateTransform.XProperty,null);
        SyncWarmup();
    }

    void ShowWarmup(Warmup.State s) {
        if(warmupShown?.Stage!=s.Stage)warmupStage=DateTime.UtcNow;
        warmupShown=s;
        // Steps without progress lines (taking over the settings, translating shaders) tick their own time.
        bool ticking=s.Stage is "prepare" or "translate" || (s.Stage=="compile" && s.Remaining==null);
        if(ticking && warmupClock==null) {
            warmupClock=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
            warmupClock.Tick+=(_,_)=>{ if(warmupShown is {} now && WarmingUp)WarmupDetail.Text=WarmupText(now); };
            warmupClock.Start();
        } else if(!ticking && warmupClock!=null){ warmupClock.Stop(); warmupClock=null; }
        bool determinate=s.Stage is "compile" or "merge" or "done" || (s.Stage=="translate" && !string.IsNullOrEmpty(s.Message)) || (s.Stage is "failed" or "cancelled" && s.Total>0);
        WarmupTitle.Text=s.Stage switch {
            "done"=>T("PIPELINES READY","PIPELINES BEREIT"),
            "failed"=>T("WARM-UP FAILED","VORWÄRMEN FEHLGESCHLAGEN"),
            "cancelled"=>T("WARM-UP PAUSED","VORWÄRMEN ANGEHALTEN"),
            "translate" when !string.IsNullOrEmpty(s.Message)=>T("TRANSLATING SHADERS","SHADER ÜBERSETZEN"),
            _=>T("WARMING UP PIPELINES","PIPELINES VORWÄRMEN")};
        WarmupPercent.Text=determinate && s.Stage!="failed"?$"{Math.Floor(s.Fraction*100):0} %":"";
        WarmupDetail.Text=WarmupText(s);
        // A failure shows its reason on up to two lines; the whole of it and the log's name in the tooltip.
        WarmupDetail.TextWrapping=s.Stage=="failed"?TextWrapping.Wrap:TextWrapping.NoWrap;
        WarmupDetail.MaxHeight=s.Stage=="failed"?38:double.PositiveInfinity;
        WarmupDetail.ToolTip=s.Stage=="failed"?s.Message+"\n"+T("Details: logs\\warmup.log","Details: logs\\warmup.log"):null;
        WarmupClose.ToolTip=s.Running?T("Cancel warm-up","Vorwärmen abbrechen"):T("Close","Schließen");
        AutomationProperties.SetName(WarmupClose,(string)WarmupClose.ToolTip);
        AutomationProperties.SetName(WarmupCard,WarmupTitle.Text+" · "+WarmupPercent.Text+" · "+WarmupDetail.Text);
        WarmupFill.Background=ColorOf(s.Stage=="failed"?"Muted":"Pink");
        if(determinate) {
            WarmupShimmer.Visibility=Visibility.Collapsed;
            WarmupSweep.BeginAnimation(TranslateTransform.XProperty,null);
            double to=s.Stage=="done"?1:s.Fraction;
            if(SystemParameters.ClientAreaAnimation && WarmupCard.IsVisible)
                WarmupScale.BeginAnimation(ScaleTransform.ScaleXProperty,new DoubleAnimation(to,TimeSpan.FromMilliseconds(450)){EasingFunction=new QuadraticEase()});
            else { WarmupScale.BeginAnimation(ScaleTransform.ScaleXProperty,null); WarmupScale.ScaleX=to; }
        } else {
            WarmupScale.BeginAnimation(ScaleTransform.ScaleXProperty,null);
            WarmupScale.ScaleX=0;
            if(WarmupShimmer.Visibility!=Visibility.Visible) {
                WarmupShimmer.Visibility=Visibility.Visible;
                double width=Math.Max(120,WarmupCard.Width-40);
                if(SystemParameters.ClientAreaAnimation)
                    WarmupSweep.BeginAnimation(TranslateTransform.XProperty,new DoubleAnimation(-90,width,TimeSpan.FromSeconds(1.5)){RepeatBehavior=RepeatBehavior.Forever});
                else WarmupSweep.X=width/3;
            }
        }
        SyncWarmup();
    }
}
