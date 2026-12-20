#if DEBUG
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Coast;

public partial class Shell
{
    [DllImport("user32.dll",EntryPoint="SendMessageW")]
    static extern nint SetupHitMessage(nint hwnd,uint msg,nint wParam,nint lParam);

    // A ComboBox in the caption can look correct and still drag the window.
    // Ask only this test window for its non-client hit tests, without moving the mouse.
    static void CheckSetupHitArea(LibrarySetup setup,Action<bool,string> require) {
        const uint WM_NCHITTEST=0x84;
        const int HTCLIENT=1,HTCAPTION=2;
        setup.WindowStartupLocation=WindowStartupLocation.Manual;
        setup.Left=SystemParameters.VirtualScreenLeft-setup.Width-100;
        setup.Top=0;
        setup.ShowActivated=false;
        setup.ShowInTaskbar=false;
        setup.Opacity=0;
        setup.Show();
        setup.UpdateLayout();
        var hwnd=new WindowInteropHelper(setup).Handle;
        int Hit(FrameworkElement element,double x,double y) {
            var p=element.PointToScreen(new Point(x,y));
            int position=(int)Math.Round(p.Y)<<16 | ((int)Math.Round(p.X)&0xffff);
            return (int)SetupHitMessage(hwnd,WM_NCHITTEST,0,position);
        }
        var box=setup.LanguageChoice;
        require(hwnd!=0 && box.IsVisible && box.IsEnabled && box.ActualWidth>40 && box.ActualHeight>12,
            "Setup language selector has no usable layout");
        require(Hit(box,-12,5)==HTCAPTION,"Setup title must remain draggable");
        var arrow=new Point(box.ActualWidth-12,5);
        require(box.InputHitTest(arrow) is {} target &&
            ReferenceEquals(target,setup.InputHitTest(box.TranslatePoint(arrow,setup))),
            "Setup language arrow covered by another control");
        foreach(double x in new[]{box.ActualWidth/2,box.ActualWidth-12})
            foreach(double y in new[]{5,box.ActualHeight/2,box.ActualHeight-5})
                require(Hit(box,x,y)==HTCLIENT,$"Setup language selector is a caption at {x},{y}");
    }

#if OFFLINE
    sealed class OfflineProbes:System.Net.Http.HttpMessageHandler
    {
        internal int Calls;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken cancel){
            var uri=request.RequestUri;
            if(uri!=LauncherFeed.GitHub.Index && uri!=LauncherFeed.GtaHub.Index)throw new InvalidDataException("Unexpected network request");
            System.Threading.Interlocked.Increment(ref Calls);
            // A newer Online release must never be offered or downloaded here.
            const string index="""[{"draft":false,"prerelease":false,"tag_name":"launcher-v99.0.0","assets":[{"name":"launcher.json"},{"name":"Ultimate6-99.0.0.exe"},{"name":"engine.json"}]}]""";
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK){
                Content=new System.Net.Http.StringContent(index)});
        }
    }

    void CheckOfflineButton(){
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher));
        var handler=new OfflineProbes();
        using var client=new System.Net.Http.HttpClient(handler);
        updateFeed=new LauncherFeed(cfg.InstallRoot,client);
        testUpdateConsent=_=>throw new InvalidDataException("Unexpected download dialog");
        EnableUpdates();
        RaiseEvent(new RoutedEventArgs(LoadedEvent));
        if(handler.Calls!=0 || updateState!=UpdateState.Local)throw new InvalidDataException("Automatic check");
        UpdateButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var end=DateTime.UtcNow.AddSeconds(15);
        while(updateState==UpdateState.Checking && DateTime.UtcNow<end){
            var frame=new System.Windows.Threading.DispatcherFrame();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,new Action(()=>frame.Continue=false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Thread.Sleep(1);
        }
        int expected=LauncherRelease.Hash(Path.Combine(cfg.LmbRoot,"U6.sha256"))==Edition.BundledManifest?4:2;
        if(handler.Calls!=expected || updateState!=UpdateState.Current || Directory.Exists(updateFeed.Stage))
            throw new InvalidDataException($"Offline manual check: {handler.Calls}, {updateState}");
    }
#endif

    // Use an extracted distribution, never a user's library. No game is started.
    internal static int VerifyBundle(string package,string scratch) {
        static void Require(bool ok,string reason) {
            if(!ok)throw new InvalidDataException(reason);
        }
        static void Reject(Action operation) {
            try { operation(); }
            catch(Exception e) when(e is IOException or InvalidDataException) { return; }
            throw new InvalidDataException("Invalid package or destination accepted");
        }
        if(Directory.Exists(scratch))throw new IOException("New scratch folder required");
        string game=Path.Combine(scratch,"game"),old=Path.Combine(scratch,"old");
        string root=Path.Combine(game,GameLibrary.Name);
        Directory.CreateDirectory(Path.Combine(game,"data"));
        Directory.CreateDirectory(Path.Combine(game,"pack"));
        File.WriteAllText(Path.Combine(game,GameLibrary.TitleFile),"fixture");
        Directory.CreateDirectory(Path.Combine(old,"Ultimate6","Online"));
        File.WriteAllText(Path.Combine(old,"Ultimate6","Online","identity"),"fixture");
        Reject(()=>GameLibrary.Prepare(old,game,old,true));
        Require(!Directory.Exists(root),"Incomplete setup published");
        var c=GameLibrary.Prepare(package,game,old,true);
        Require(c.Root==root && File.Exists(c.At("Ultimate6.exe")) && GameLibrary.Current(root).Root==root,"Wrong install path");
        Reject(()=>GameLibrary.Prepare(package,game,old,true));
        Require(!Directory.GetDirectories(game,".u6-*").Any(),"Setup residue");
        var view=new Shell(c);
        Require(view.ReadyForLaunch(),"Quick Start");
        string preset=c.CopyPreset();
        c.InjectPreset(Configuration.ReadPreset(preset));
        Require(c.CopyPreset()==preset,"Preset round trip");
        var play=c.PlayPlan();
        Require(play.WorkingDirectory==c.LmbRoot && play.Environment["LOCALAPPDATA"]==c.ModProfile,"Wrong launch environment");
        var png=new PngBitmapEncoder();
        var image=new RenderTargetBitmap((int)view.Width,(int)view.Height,96,96,System.Windows.Media.PixelFormats.Pbgra32);
        image.Render(view.Layout);
        png.Frames.Add(BitmapFrame.Create(image));
        using(var file=File.Create(Path.Combine(scratch,"launcher.png")))png.Save(file);
        foreach(var (code,title) in new[]{("es","Inicio rápido"),("fr","Démarrage rapide"),("en","Quick start")}){
            c["launcher_language"]=code;
            view.Refresh();
            view.Layout.UpdateLayout();
            var label=view.UpdateTitle;
            var width=new System.Windows.Media.FormattedText(label.Text,label.Language.GetEquivalentCulture(),
                label.FlowDirection,new System.Windows.Media.Typeface(label.FontFamily,label.FontStyle,label.FontWeight,
                label.FontStretch),label.FontSize,label.Foreground,1).Width;
            Require(width<=label.ActualWidth+1,$"Clipped update title in {code}: {width} / {label.ActualWidth}");
#if OFFLINE
            string edition=code switch {"es"=>"Sin conexión","fr"=>"Hors ligne",_=>"Offline"};
#else
            string edition=code switch {"es"=>"Lanzador","fr"=>"Lanceur",_=>"Launcher"};
#endif
            Require(view.UpdateTitle.Text.StartsWith(edition+" ",StringComparison.Ordinal) &&
                view.Title.StartsWith(code switch {"es"=>"Lanzador","fr"=>"Lanceur",_=>"Ultimate 6 Launcher"},StringComparison.Ordinal),
                "Localized edition and window title: "+code);
            Require((string)view.Simple.Content==title && c["language"]=="en" && c.CopyPreset()==preset,
                "Language, preset and game settings must be independent: "+code);
        }
#if OFFLINE
        Require(!Directory.Exists(c.OnlineRoot) && !Directory.Exists(c.ModRoot) && !Directory.Exists(c.At("cache","Catalog")),"Imported online data");
        Require(typeof(Configuration).GetMethod("Plan")==null,"Multiplayer launch path");
        Require(EngineStore.Catalog.Length==1 && EngineStore.Find("vodka")==null && !c.External,"External engine");
        Require(view.UpdateTitle.Text.StartsWith("Offline ",StringComparison.Ordinal) && view.UpdateButton.IsEnabled && view.EnginePanel.Visibility==Visibility.Collapsed,"Offline identity");
        foreach(var control in new UIElement[]{view.Multiplayer,view.ModsTab,view.ReportButton,view.FluxerButton,view.Coffee})
            Require(control.Visibility==Visibility.Collapsed,"Unexpected online control");
        var assembly=typeof(Shell).Assembly;
        foreach(var dep in assembly.GetReferencedAssemblies())
            Require(dep.Name!="U6.Core" && dep.Name!="System.Net.Sockets","Network dependency "+dep.Name);
        foreach(var type in new[]{"OnlineWindow","ModsWindow","CatalogFeed","BugReport","SixRuntime"})
            Require(assembly.GetType("Coast."+type)==null,"Online module "+type);
        foreach(var name in assembly.GetManifestResourceNames())
            Require(!name.StartsWith("U6.Hud.") && !name.EndsWith(".catalog.json"),"Online resource "+name);
        view.CheckOfflineButton();
        string script=Path.Combine(c.LmbRoot,"bin","launch.ps1"),manifest=Path.Combine(c.LmbRoot,"U6.sha256");
        foreach(string path in new[]{script,manifest}){
            byte[] original=File.ReadAllBytes(path);
            try {File.AppendAllText(path,"# changed");Reject(()=>c.PlayPlan());}
            finally {File.WriteAllBytes(path,original);}
        }
#else
        Require(!view.reportLogs && view.Multiplayer.Visibility==Visibility.Visible && view.ModsTab.Visibility==Visibility.Visible,"Online defaults");
        var marker=Path.Combine(c.LmbRoot,"engine.json");
        if(File.Exists(Path.Combine(Configuration.LmbRoots(package).Single(),"engine.json")))
            Require(EngineUpdate.Read(File.ReadAllBytes(marker)).Version=="1.0.4","Missing engine signature");
#endif
        var setup=new LibrarySetup(package,null);
        setup.LanguageChoice.Visibility=Visibility.Visible;
        try{CheckSetupHitArea(setup,Require);}
        finally{setup.Close();}
        return 0;
    }
}
#endif
