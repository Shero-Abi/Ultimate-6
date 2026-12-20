using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static Coast.Loc;

namespace Coast;

public partial class Shell
{
    enum UpdateState { Local,Checking,Available,Downloading,Current,Ready,Offline,Invalid,Failed }
    UpdateState updateState;
    LauncherRelease? pending;
    readonly CancellationTokenSource updateLifetime=new();
    LauncherFeed? updateFeed;
    LauncherFeed.Offer[] launcherOffers=[];
    EngineUpdate.Offer[] engineOffers=[];
    CancellationTokenSource? activeDownload;
    bool installRequested,closeAfterCancel;
    EngineUpdate.Staged? engineStage;

#if DEBUG
    Func<string,bool>? testUpdateConsent;
#endif

    string? U6Version() {
        try{
            var first=File.ReadLines(Path.Combine(cfg.InstallRoot,"BUILD.txt")).FirstOrDefault()?.Split('|');
            if(first is {Length:>1})return first[1].Split('(')[0].Trim();
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
        return null;
    }

    internal void EnableUpdates() {
        Loaded+=(_,_)=>{
#if !OFFLINE
            AnimateCoffee();
#endif
            if(File.Exists(new LauncherFeed(cfg.InstallRoot).Failure))SetUpdateState(UpdateState.Failed);
            else UpdateLabels();
        };
#if !OFFLINE
        Coffee.IsVisibleChanged+=(_,_)=>AnimateCoffee();
        StateChanged+=(_,_)=>AnimateCoffee();
#endif
        Closed+=(_,_)=>updateLifetime.Cancel();
    }

#if !OFFLINE
    // Signed lists from earlier launchers contain only the support link.
    internal string? FluxerTarget=>LauncherLinks.Current.Fluxer ?? LauncherLinks.Embedded.Fluxer;
    void JoinFluxer(object sender,RoutedEventArgs e) {
        var invite=FluxerTarget;
        if(LauncherLinks.Invite(invite))OpenSidebarLink(invite!);
        else Tell(T("The community invite is unavailable.","Die Community-Einladung ist nicht verfügbar."),true);
    }

#if DEBUG
    Action<string>? testSidebarOpen;
#endif
    void OpenSidebarLink(string link) {
#if DEBUG
        if(testSidebarOpen!=null){ testSidebarOpen(link); return; }
#endif
        Guard(()=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link){UseShellExecute=true}));
    }

    // The Ko-fi page comes from the signed link list (LauncherLinks); nothing opens without a safe https address.
    internal string? CoffeeTarget=>LauncherLinks.Safe(LauncherLinks.Current.Support)?LauncherLinks.Current.Support:null;
    void CoffeeClick(object sender,System.Windows.Input.MouseButtonEventArgs e){ e.Handled=true; OpenCoffee(); }
    void CoffeeKey(object sender,System.Windows.Input.KeyEventArgs e){
        if(e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space){ e.Handled=true; OpenCoffee(); }
    }
    void OpenCoffee(){
        if(CoffeeTarget is {} link)OpenSidebarLink(link);
    }

    // Corners of the Ko-fi outline (CupOutline in Shell.xaml), clockwise from the top left.
    static readonly Point[] CupCorners=[new(10,1),new(156,1),new(156,25),new(146,35),new(10,35),new(10,1)];
    const double CoffeeLap=6.5;
    internal RadialGradientBrush? coffeeLight;

    // A radial light moves along the outline instead of a dash, so it never splits at
    // corners or at the path's start and fades evenly on both sides.
    static RadialGradientBrush CoffeeLight() {
        var light=new RadialGradientBrush{MappingMode=BrushMappingMode.Absolute,Center=CupCorners[0],GradientOrigin=CupCorners[0],
            RadiusX=17,RadiusY=17};
        light.GradientStops.Add(new GradientStop(Color.FromArgb(255,255,244,250),0));
        light.GradientStops.Add(new GradientStop(Color.FromArgb(235,255,122,184),.38));
        light.GradientStops.Add(new GradientStop(Color.FromArgb(80,255,96,170),.72));
        light.GradientStops.Add(new GradientStop(Color.FromArgb(0,255,96,170),1));
        return light;
    }

    void AnimateCoffee() {
        if(coffeeLight==null){
            coffeeLight=CoffeeLight();
            CoffeeGlint.Stroke=CoffeeHalo.Stroke=coffeeLight;
        }
        coffeeLight.BeginAnimation(RadialGradientBrush.CenterProperty,null);
        coffeeLight.BeginAnimation(RadialGradientBrush.GradientOriginProperty,null);
        if(!Coffee.IsVisible || running || WindowState==WindowState.Minimized || !SystemParameters.ClientAreaAnimation)return;
        double total=0;
        for(int i=1;i<CupCorners.Length;i++)total+=(CupCorners[i]-CupCorners[i-1]).Length;
        // Constant speed: each corner is reached after its share of the perimeter.
        var lap=new PointAnimationUsingKeyFrames{Duration=TimeSpan.FromSeconds(CoffeeLap),RepeatBehavior=RepeatBehavior.Forever};
        double run=0;
        lap.KeyFrames.Add(new LinearPointKeyFrame(CupCorners[0],KeyTime.FromTimeSpan(TimeSpan.Zero)));
        for(int i=1;i<CupCorners.Length;i++){
            run+=(CupCorners[i]-CupCorners[i-1]).Length;
            lap.KeyFrames.Add(new LinearPointKeyFrame(CupCorners[i],KeyTime.FromTimeSpan(TimeSpan.FromSeconds(CoffeeLap*run/total))));
        }
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(lap,60);
        coffeeLight.BeginAnimation(RadialGradientBrush.CenterProperty,lap);
        coffeeLight.BeginAnimation(RadialGradientBrush.GradientOriginProperty,lap);
    }

#endif
    void SetUpdateState(UpdateState state) {
        updateState=state;
        UpdateLabels();
    }

    void UpdateLabels() {
        bool ready=updateState==UpdateState.Ready, available=updateState==UpdateState.Available;
        bool busy=updateState is UpdateState.Checking or UpdateState.Downloading;
        bool canInstall=!OnlineVisible && !running && !prelaunchWarmup && !Installing;
#if OFFLINE
        string label=Translate("Offline");
#else
        string label=Translate("Launcher");
#endif
        UpdateTitle.Text=launcherOffers.Length>0?label+" "+launcherOffers[0].Release.Version:
            engineOffers.Length>0?Translate("U6 Engine")+" "+engineOffers[0].Info.Version:
            $"{label} {LauncherRelease.Display.Replace("-beta."," β")}";
        UpdateTitle.FontSize=UpdateTitle.Text.Contains('β')?11:13;
        UpdateTitle.ToolTip=LauncherRelease.Display;
        UpdateStatus.Text=updateState switch {
            UpdateState.Checking=>T("Checking…","Prüfe Updates…"),
            UpdateState.Available=>T("Review update","Update ansehen"),
            UpdateState.Downloading=>T("Downloading…","Lade Update…"),
            UpdateState.Current=>T("Up to date","Aktuell"),
            UpdateState.Ready when !canInstall=>T("Ready to install","Bereit"),
            UpdateState.Ready=>pending!=null?T("Install & restart","Installieren"):T("Install & close","Installieren"),
            UpdateState.Offline=>T("Offline · retry","Offline · erneut"),
            UpdateState.Invalid=>T("Update rejected","Update abgelehnt"),
            UpdateState.Failed=>T("Failed · retry","Fehler · erneut"),
            _=>T("Check updates","Updates suchen")
        };
        UpdateButton.IsEnabled=!busy && !running && !prelaunchWarmup && (!ready || canInstall);
        UpdateStatus.Foreground=ColorOf(ready || available || updateState is UpdateState.Failed or UpdateState.Invalid?"Pink":"Muted");
        string help=updateState switch {
            UpdateState.Checking=>T("Checking versions only.","Nur Versionsinformationen werden geprüft."),
            UpdateState.Available=>T("Review the source and confirm before downloading.","Quelle ansehen und Download bestätigen."),
            UpdateState.Downloading=>T("Closing cancels the download.","Schließen bricht den Download ab."),
            UpdateState.Ready when !canInstall=>T("Finish other tasks and return to the launcher.","Beende andere Vorgänge und kehre zum Launcher zurück."),
            UpdateState.Ready=>T("Verified. Click to install. Closing normally discards the download.",
                "Geprüft. Zum Installieren klicken. Normales Schließen verwirft den Download."),
            _=>T("Check for launcher and U6 engine updates. Downloads require confirmation.",
                "Nach Launcher- und U6-Engine-Updates suchen. Downloads erfordern eine Bestätigung.")
        };
        Describe(UpdateButton,$"{UpdateTitle.Text} · {UpdateStatus.Text}\n{help}");
    }

    string UpdateQuestion() {
        bool launcher=launcherOffers.Length>0;
        var sources=launcher?launcherOffers.Select(o=>o.Source?.Authority??T("Local Updates folder","Lokaler Updates-Ordner")):
            engineOffers.Select(o=>o.Folder.Authority);
        string current=launcher?LauncherRelease.Display:U6Version()??"–";
        string version=launcher?launcherOffers[0].Release.Version:engineOffers[0].Info.Version;
        return Translate(launcher?"Launcher":"Ultimate 6 Engine")+$"   {current} → {version}\n"+
            T("Source","Quelle")+" · "+string.Join(" / ",sources.Distinct())+"\n\n"+
            T("The manifest signature is valid. The download will be checked against its SHA-256 hash.",
              "Die Signatur der Versionsdatei ist gültig. Der Download wird anhand der SHA-256-Prüfsumme geprüft.")+"\n\n"+
            (launcher?T("Click Install & restart afterwards to apply it.","Mit „Installieren“ übernimmst du das Update und startest den Launcher neu."):
                      T("Click Install afterwards to close the launcher and update the engine.","Klicke anschließend auf „Installieren“, um den Launcher zu schließen und die Engine zu aktualisieren."))+
            "\n\n"+T("Download now?","Jetzt herunterladen?");
    }

    async void UpdateClick(object sender,RoutedEventArgs e) {
        if(!UpdateButton.IsEnabled || closingApp || updateLifetime.IsCancellationRequested)return;
        if(updateState==UpdateState.Ready){
            if(OnlineVisible || running || prelaunchWarmup || Installing || ModsBusy())return;
            try{CheckGame();}catch(Exception ex){Error(ex);return;}
            installRequested=true;
            Close();
            if(!updateLifetime.IsCancellationRequested)installRequested=false;
            return;
        }
        bool download=updateState==UpdateState.Available;
        if(download){
            var question=UpdateQuestion();
#if DEBUG
            if(testUpdateConsent!=null){if(!testUpdateConsent(question))return;}
            else
#endif
            if(MessageBox.Show(this,question,"Ultimate 6",MessageBoxButton.YesNo,MessageBoxImage.Question,
                MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        }
        await RunUpdate(download);
    }

    async Task RunUpdate(bool download) {
        if(updateLifetime.IsCancellationRequested || updateState is UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready ||
            download!=(updateState==UpdateState.Available))return;
        var feed=updateFeed??=new LauncherFeed(cfg.InstallRoot);
        SetUpdateState(download?UpdateState.Downloading:UpdateState.Checking);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        if(download)activeDownload=timeout;
        else timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var cancel=timeout.Token;
        try{
            if(!download){
                if(File.Exists(feed.Failure))File.Delete(feed.Failure);
                launcherOffers=await Task.Run(()=>feed.Discover(LauncherRelease.Installed,cancel),cancel);
                // Upgrade the launcher first. The next manual check uses its engine installer.
                if(launcherOffers.Length==0)
                    engineOffers=await Task.Run(()=>EngineUpdate.Discover(cfg,feed,cancel),cancel);
                cancel.ThrowIfCancellationRequested();
                SetUpdateState(launcherOffers.Length+engineOffers.Length>0?UpdateState.Available:UpdateState.Current);
                return;
            }
            if(launcherOffers.Length>0)
                pending=await Task.Run(()=>feed.StageUpdate(launcherOffers,LauncherRelease.Installed,cancel),cancel);
            else
                engineStage=await Task.Run(()=>EngineUpdate.Stage(cfg,feed,engineOffers,cancel),cancel);
            SetUpdateState(UpdateState.Ready);
        }catch(Exception ex){
            launcherOffers=[];
            engineOffers=[];
            SetUpdateState(ex switch {
                System.Net.Http.HttpRequestException or OperationCanceledException=>UpdateState.Offline,
                InvalidDataException or System.Text.Json.JsonException or FormatException or
                    System.Security.Cryptography.CryptographicException=>UpdateState.Invalid,
                _=>UpdateState.Failed
            });
        }finally{
            activeDownload=null;
            if(closeAfterCancel){closeAfterCancel=false;_=Dispatcher.InvokeAsync(Close);}
        }
    }

    internal void InstallOnExit() {
        if(pending==null && engineStage==null)return;
        try{
            if(!installRequested || running || prelaunchWarmup){
                if(engineStage!=null)EngineUpdate.Discard(cfg,engineStage.Folder);
                else if(updateFeed is {} feed && (File.GetAttributes(feed.Stage)&FileAttributes.ReparsePoint)==0){
                    File.Delete(feed.Pending);
                    File.Delete(feed.Manifest);
                }
                return;
            }
            CheckGame();
            if(engineStage!=null)EngineUpdate.Apply(cfg,engineStage);
            else{
                if(updateFeed==null || LauncherRelease.Read(File.ReadAllBytes(updateFeed.Manifest))!=pending)
                    throw new InvalidDataException();
                LauncherInstall.HandOff(cfg.InstallRoot,true);
            }
        }catch(Exception ex){
            MessageBox.Show(T("Could not finish the update operation.","Der Update-Vorgang konnte nicht abgeschlossen werden.")+
                "\n"+ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }
}
