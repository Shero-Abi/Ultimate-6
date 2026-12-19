using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Coast.Loc;

namespace Coast;

public partial class Shell
{
    enum UpdateState { Local,Checking,Downloading,Current,Empty,Ready,Offline,Invalid,Failed }
    UpdateState updateState;
    LauncherRelease? pending;
    readonly CancellationTokenSource updateLifetime=new();
    bool restartForUpdate;
    string? engineStage;

    internal void EnableUpdates() {
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMinutes(30)};
        timer.Tick+=(_,_)=>CheckForUpdate(false);
        Loaded+=(_,_)=>{
            AnimateCoffee();
            if(File.Exists(new LauncherFeed(cfg.InstallRoot).Failure))SetUpdateState(UpdateState.Failed);
            else CheckForUpdate(false);
            timer.Start();
        };
        Coffee.IsVisibleChanged+=(_,_)=>AnimateCoffee();
        StateChanged+=(_,_)=>AnimateCoffee();
        Closed+=(_,_)=>{timer.Stop();updateLifetime.Cancel();};
    }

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

    void SetUpdateState(UpdateState state) {
        updateState=state;
        UpdateLabels();
    }

    void UpdateLabels() {
        bool ready=pending!=null || engineStage!=null, canRestart=engineStage==null && !running && !prelaunchWarmup && !OnlineVisible;
        UpdateTitle.Text=engineStage!=null && pending==null?"U6 Engine":pending!=null?$"Update {pending!.Version}":$"Launcher {LauncherRelease.Installed.ToString(3)}";
        string status=updateState switch {
            UpdateState.Checking=>T("Checking…","Prüfe Updates…"),
            UpdateState.Downloading=>T("Downloading…","Lade Update…"),
            UpdateState.Current=>T("Up to date","Aktuell"),
            UpdateState.Empty=>T("Up to date","Aktuell"),
            UpdateState.Ready=>canRestart?T("Restart now","Jetzt neu starten"):T("Install on exit","Beim Beenden"),
            UpdateState.Offline=>T("Offline · retry","Offline · erneut"),
            UpdateState.Invalid=>T("Update rejected","Update abgelehnt"),
            UpdateState.Failed=>T("Failed · retry","Fehler · erneut"),
            _=>""
        };
        UpdateStatus.Text=status;
        UpdateStatus.Visibility=status.Length>0?Visibility.Visible:Visibility.Collapsed;
        UpdateButton.IsEnabled=updateState is not (UpdateState.Checking or UpdateState.Downloading) && (!ready || canRestart);
        UpdateStatus.Foreground=ColorOf(ready || updateState is UpdateState.Failed or UpdateState.Invalid?"Pink":"Muted");
        string help=ready?T("Installed when you close the launcher.","Installation beim Schließen des Launchers."):
            T("Check for launcher updates","Nach Launcher-Updates suchen");
        Describe(UpdateButton,status.Length>0?$"{UpdateTitle.Text} · {status}\n{help}":$"{UpdateTitle.Text}\n{help}");
    }

    void UpdateClick(object sender,RoutedEventArgs e) {
        if(pending==null && engineStage==null){CheckForUpdate(true);return;}
        if(running || prelaunchWarmup || OnlineVisible)return;
        restartForUpdate=true;
        Close();
        if(!updateLifetime.IsCancellationRequested)restartForUpdate=false;
    }

    async void CheckForUpdate(bool manual) {
        if(pending!=null || engineStage!=null || updateState is UpdateState.Checking or UpdateState.Downloading ||
           (!manual && (running || prelaunchWarmup || updateState==UpdateState.Failed)))return;
        var feed=new LauncherFeed(cfg.InstallRoot);
        var lifetime=updateLifetime.Token;
        SetUpdateState(UpdateState.Checking);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try{
            var result=await Task.Run(async ()=>{
                if(manual && File.Exists(feed.Failure))File.Delete(feed.Failure);
                return await feed.Check(LauncherRelease.Installed,()=>
                    Dispatcher.InvokeAsync(()=>SetUpdateState(UpdateState.Downloading)),timeout.Token);
            },timeout.Token);
            if(lifetime.IsCancellationRequested)return;
            pending=result;
            if(result==null && !running && !prelaunchWarmup)
                engineStage=await Task.Run(()=>EngineUpdate.Stage(cfg,lifetime),lifetime);
            if(lifetime.IsCancellationRequested)return;
            SetUpdateState(result!=null || engineStage!=null?UpdateState.Ready:feed.Remote?UpdateState.Current:
                manual?UpdateState.Empty:UpdateState.Local);
        }catch(Exception ex) when(!lifetime.IsCancellationRequested){
            SetUpdateState(ex switch {
                System.Net.Http.HttpRequestException or OperationCanceledException=>UpdateState.Offline,
                InvalidDataException or System.Text.Json.JsonException or FormatException or
                    System.Security.Cryptography.CryptographicException=>UpdateState.Invalid,
                _=>UpdateState.Failed
            });
        }catch(Exception) when(lifetime.IsCancellationRequested){ }
    }

    internal void InstallOnExit() {
        if((pending==null && engineStage==null) || running || prelaunchWarmup)return;
        try{
            CheckGame();
            if(engineStage!=null){
                EngineUpdate.Apply(cfg,engineStage);

            }else LauncherInstall.HandOff(cfg.InstallRoot,restartForUpdate);
        }catch(Exception ex){
            MessageBox.Show(T("Could not start the update.","Update konnte nicht gestartet werden.")+
                "\n"+ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }
}
