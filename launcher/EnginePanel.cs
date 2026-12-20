using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static Coast.Loc;

namespace Coast;

// The Launcher tab's engine row: pick Ultimate 6, LMB, VODKA or Fidelity. An engine that is not there yet
// turns Play into Install; it then comes straight from its release, checked and unpacked.
public partial class Shell
{
    const string PlayGlyph="M0,1 Q0,-1 2,0 L15,8 Q17,9 15,10 L2,18 Q0,19 0,17 Z";
    EngineStore Engines=>cfg.Engines;
    internal bool showAdvanced;
    EngineEntry? infoEngine;
    string ViewFile=>cfg.At("launcher-view.txt");

#if !OFFLINE
    const string InstallGlyph="M6,0 H10 V8 H14.5 L8,15 L1.5,8 H6 Z M0,17 H16 V19 H0 Z";
    readonly Dictionary<string,ModInfo> engineInfo=[];
    // Each engine's published releases, newest first, for the card's menu.
    readonly Dictionary<string,ModRelease[]> engineReleases=[];
    readonly HashSet<string> engineOffline=[];
    readonly HashSet<string> versionsUnavailable=[];
    readonly Dictionary<string,Button> engineCards=[];
    readonly Dictionary<string,TextBlock> engineStates=[];
    ModSource? engineSource;
#if DEBUG
    // Offline fixtures for the verification run.
    internal static ModSource? EngineSourceOverride;
#endif
    internal ModSource EngineSource {
        get=>engineSource??=
#if DEBUG
            EngineSourceOverride??
#endif
            new ModSource(cfg.At("cache","Engines"));
        set=>engineSource=value;
    }
    internal Task EngineLoading=Task.CompletedTask;
    internal Func<string,bool>? ConfirmEngine { get; set; }
    EngineEntry? installing;
    string installStatus="";
    Popup? engineMenu;
    internal bool Installing=>installing!=null;
    bool NeedsInstall=>cfg.Runtime is {Builtin:false} e && !Engines.IsInstalled(e);

    bool AskEngine(string text)=>MessageBox.Show(this,text,"Ultimate 6",MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK;

    void LoadEngines() {
        Engines.CleanUp();
        cfg.Runtime=Engines.Chosen;
        // The built-in catalog and local installation records are enough to render the cards.
        BuildEngineCards();
    }

#else
    EngineEntry? installing=>null;
    internal bool Installing=>false;
    bool NeedsInstall=>false;
    void LoadEngines()=>cfg.Runtime=EngineStore.Default;
    void ClearEngineInfo()=>infoEngine=null;

#endif
    // The advanced pages stay hidden until the player asks for them; the choice is remembered.
    void LoadView() {
        try{ showAdvanced=File.Exists(ViewFile) && File.ReadAllText(ViewFile).Trim()=="advanced"; }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){ showAdvanced=false; }
        AdvancedSwitch.IsChecked=showAdvanced;
    }
    void SaveView() {
        string temp=ViewFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{ File.WriteAllText(temp,showAdvanced?"advanced":"simple"); File.Move(temp,ViewFile,true); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){
            try{ File.Delete(temp); }catch(Exception cleanup) when(cleanup is IOException or UnauthorizedAccessException){ }
        }
    }
    void ToggleAdvanced(object sender,RoutedEventArgs e)=>SetAdvancedView(AdvancedSwitch.IsChecked==true);
    internal void SetAdvancedView(bool on) {
        if(showAdvanced==on){ if(AdvancedSwitch.IsChecked!=on)AdvancedSwitch.IsChecked=on; return; }
        showAdvanced=on;
        AdvancedSwitch.IsChecked=on;
        SaveView();
        if(!loaded)return;
        if(!on && (advanced || Finding)){ advanced=false; SearchBox.Visibility=Visibility.Collapsed; }
        Navigate(page);
    }
    void RevealAdvanced() {
        if(showAdvanced)return;
        showAdvanced=true;
        AdvancedSwitch.IsChecked=true;
        SaveView();
    }

#if !OFFLINE
    // One GitHub round at a time: a menu opened during the first load waits for it instead of starting another.
    Task DescribeEngines(bool refresh) {
        if(!EngineLoading.IsCompleted)return EngineLoading;
        // Shell is constructed before Application.Run. Start on the dispatcher so every
        // continuation, including the first delayed catalog response, owns the WPF controls.
        return EngineLoading=Dispatcher.InvokeAsync(()=>DescribeAll(refresh)).Task.Unwrap();
    }

    async Task DescribeAll(bool refresh) {
        // The signed lists from the online service: engines first, so the cards below describe the current ones.
        using var catalogs=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var linkRequest=CatalogFeed.Refresh("links",p=>LauncherLinks.Read(p)!=null,catalogs.Token);
        if(await CatalogFeed.Refresh("engines",p=>EngineStore.Trusted(p)!=null,catalogs.Token) is {} engines && EngineStore.Use(engines)){
            if(engineMenu!=null)engineMenu.IsOpen=false;
            engineInfo.Clear();
            engineReleases.Clear();
            engineOffline.Clear();
            versionsUnavailable.Clear();
            cfg.Runtime=Engines.Chosen;
            infoEngine=infoEngine==null?null:EngineStore.Find(infoEngine.Id);
            BuildEngineCards(keepPage:true);
        }
        // Bound the entire GitHub round, including response bodies. One slow repo must
        // not hold back the card or the versions menu of another engine.
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(EngineStore.Catalog.Where(e=>!e.Builtin).Select(e=>DescribeEngine(e,refresh,limit.Token)));
        if(await linkRequest is {} links)LauncherLinks.Use(links);
        if(loaded)Refresh();
    }

    static bool EngineRequestFailed(Exception ex)=>ex is ModException or IOException or UnauthorizedAccessException
        or System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
        or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or InvalidDataException;

    async Task DescribeEngine(EngineEntry e,bool refresh,CancellationToken cancel) {
        try{
            engineInfo[e.Id]=e.Kind=="fidelity"?FidelityRelease.Info:await EngineSource.Describe(e.Source!,refresh,cancel);
            engineOffline.Remove(e.Id);
        }catch(Exception ex) when(EngineRequestFailed(ex)){
            engineOffline.Add(e.Id);
        }
        if(loaded && engineStates.TryGetValue(e.Id,out var state)){
            state.Text=EngineStatus(e);
            AutomationProperties.SetName(engineCards[e.Id],e.Name+" · "+state.Text);
            if(cfg.Runtime?.Id==e.Id && !running)SyncPlay();
            if(infoEngine?.Id==e.Id)ShowInfo();
        }
        try{
            var releases=e.Kind=="fidelity"?FidelityRelease.Releases:await EngineSource.Releases(e.Source!,refresh,cancel);
            engineReleases[e.Id]=e.Kind=="lmb" && releases.Any(r=>r.Tag=="v0.7.0-hotfix2")
                ?releases.OrderBy(r=>r.Tag is "v0.7.0-experimental" or "v0.7.0-hotfix1"?1:0).ToArray():releases;
            versionsUnavailable.Remove(e.Id);
        }catch(Exception ex) when(EngineRequestFailed(ex)){
            versionsUnavailable.Add(e.Id);
        }
        if(!loaded)return;
        if(engineMenu is {IsOpen:true} && menuEngine?.Id==e.Id)
            engineMenu.Child=EngineMenu(e);
    }

    const int CardsPerView=3;
    int firstEngine;
    int LastEnginePage=>Math.Max(0,EngineCards.Children.Count-CardsPerView);

    internal void BuildEngineCards(bool keepPage=false) {
        EngineCards.Children.Clear();
        engineCards.Clear();
        engineStates.Clear();
        var list=EngineStore.Catalog;
        foreach(var entry in list)EngineCards.Children.Add(EngineCard(entry));
        firstEngine=Math.Clamp(firstEngine,0,LastEnginePage);
        if(!keepPage)RevealEngine(Array.FindIndex(list,e=>e.Id==cfg.Runtime?.Id));
        PositionEngineCards();
    }

    void SetEngineHeading(){
        EngineTitle.Text=cfg.Runtime is {} chosen && engineCards.TryGetValue(chosen.Id,out var card) && !card.IsEnabled
            ?Translate("Engine")+" · "+chosen.Name:Translate("Engine");
    }

    void ResizeEngineCards(object sender,SizeChangedEventArgs args)=>PositionEngineCards();

    void PositionEngineCards(bool slide=false){
        int count=EngineCards.Children.Count;
        if(count==0)return;
        // Account for the space taken by the back arrow so the cards start at their old screen positions.
        bool hadBack=EnginePrevious.Visibility==Visibility.Visible;
        double backWidth=EnginePrevious.Width+EnginePrevious.Margin.Right;
        double shift=(hadBack?backWidth:0)-(firstEngine>0?backWidth:0);
        EnginePrevious.Visibility=firstEngine>0?Visibility.Visible:Visibility.Collapsed;
        EngineNext.Visibility=firstEngine<LastEnginePage?Visibility.Visible:Visibility.Collapsed;
        const double gap=12;
        double step=(EngineCards.ActualWidth+gap)/Math.Min(count,CardsPerView);
        for(int i=0;i<count;i++){
            var card=(Button)EngineCards.Children[i];
            bool shown=i>=firstEngine && i<firstEngine+CardsPerView;
            card.IsEnabled=card.IsHitTestVisible=shown;
            card.Width=Math.Max(0,step-gap);
            card.Height=EngineCards.ActualHeight;
            double before=Canvas.GetLeft(card),after=(i-firstEngine)*step;
            card.BeginAnimation(Canvas.LeftProperty,null);
            Canvas.SetLeft(card,after);
            if(slide && EngineCards.IsVisible && SystemParameters.ClientAreaAnimation && double.IsFinite(before)){
                var motion=new DoubleAnimation(before+shift,after,TimeSpan.FromMilliseconds(180)){
                    EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop};
                card.BeginAnimation(Canvas.LeftProperty,motion);
            }
        }
        SetEngineHeading();
    }

    void RevealEngine(int index){
        if(index<0)return;
        firstEngine=Math.Clamp(firstEngine,Math.Max(0,index-CardsPerView+1),Math.Min(index,LastEnginePage));
    }

    void SlideEngines(int direction){
        int next=Math.Clamp(firstEngine+direction,0,LastEnginePage);
        if(next==firstEngine)return;
        if(engineMenu!=null)engineMenu.IsOpen=false;
        firstEngine=next;
        PositionEngineCards(true);
        // Browsing never changes the engine used by Play.
        int revealed=direction>0?firstEngine+CardsPerView-1:firstEngine;
        var entry=EngineStore.Catalog[revealed];
        ShowEngine(entry);
        engineCards[entry.Id].Focus();
    }

    void PageEngines(object sender,RoutedEventArgs args)=>SlideEngines(sender==EngineNext?1:-1);
    void EngineWheel(object sender,MouseWheelEventArgs args){
        if(LastEnginePage==0 || args.Delta==0)return;
        SlideEngines(args.Delta<0?1:-1);
        args.Handled=true;
    }

    void FocusCurrentEngine(){
        if(cfg.Runtime==null || !engineCards.TryGetValue(cfg.Runtime.Id,out var card))return;
        RevealEngine(EngineCards.Children.IndexOf(card));
        PositionEngineCards();
        card.Focus();
    }

    void FocusNextEngine(int direction){
        if(EngineNext.IsKeyboardFocused || EnginePrevious.IsKeyboardFocused){SlideEngines(direction);return;}
        var current=engineCards.Values.FirstOrDefault(b=>b.IsKeyboardFocusWithin);
        if(current==null)return;
        int target=EngineCards.Children.IndexOf(current)+direction;
        if(target<0 || target>=EngineCards.Children.Count)return;
        var card=(Button)EngineCards.Children[target];
        if(!card.IsEnabled)SlideEngines(direction);
        else card.Focus();
    }

    static string SourceHost(EngineEntry e)=>(e.Kind=="fidelity"?"git.gtahub.st/":"github.com/")+e.Repo;
    static string PackageSize(EngineEntry e,ModAsset asset)=>FileSize(e.Kind=="fidelity"?FidelityRelease.Size:asset.Size);

    string EngineLine(EngineEntry e)=>e.Builtin?T("Default · Multiplayer","Standard · Multiplayer"):e.Owner;

    string EngineStatus(EngineEntry e) {
        if(installing?.Id==e.Id)return installStatus;
        if(e.Builtin)return T("Installed","Installiert");
        var record=Engines.Record(e);
        engineInfo.TryGetValue(e.Id,out var info);
        if(record!=null && Engines.IsInstalled(e))
            return info?.Tag is {} tag && tag!=record.Tag && EngineStore.Pick(e,info) is not null?T("Update ","Update ")+tag:record.Tag;
        if(info==null)return engineOffline.Contains(e.Id)?T("Offline","Offline"):T("Not installed","Nicht installiert");
        return EngineStore.Pick(e,info) is {} asset?(info.Tag??"")+"  ·  "+PackageSize(e,asset):T("No Windows download","Kein Windows-Download");
    }

    static string FileSize(long bytes)=>bytes>=1L<<30?$"{bytes/(double)(1L<<30):0.0} GB":bytes>=1L<<20?$"{bytes/(double)(1L<<20):0} MB":$"{Math.Max(1,bytes>>10)} KB";

    Button EngineCard(EngineEntry e) {
        bool chosen=cfg.Runtime?.Id==e.Id;
        var name=new TextBlock{Text=e.Name,Style=(Style)FindResource("Heading"),FontSize=26,TextTrimming=TextTrimming.CharacterEllipsis,
            VerticalAlignment=VerticalAlignment.Center};
        // The heading style sets its own white: follow the card's ink instead, which turns dark on the light theme's white selection.
        name.SetBinding(TextBlock.ForegroundProperty,new System.Windows.Data.Binding("Foreground"){RelativeSource=new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor,typeof(Button),1)});
        var more=new Button{Style=(Style)FindResource("Icon"),Content="\uE712",FontSize=15,Width=30,Height=28,Focusable=true,
            VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(6,0,0,0)};
        more.SetBinding(ForegroundProperty,new System.Windows.Data.Binding("Foreground"){RelativeSource=new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor,typeof(Button),1)});
        AutomationProperties.SetName(more,e.Name+" · "+T("more","mehr"));
        more.ToolTip=T("More","Mehr");
        more.Click+=(_,args)=>{ args.Handled=true; OpenEngineMenu(e,more); };
        DockPanel.SetDock(more,Dock.Right);
        var top=new DockPanel{LastChildFill=true};
        top.Children.Add(more);top.Children.Add(name);
        var state=new TextBlock{Text=EngineStatus(e),FontSize=14,Opacity=.86,Margin=new Thickness(0,1,0,0),
            TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=EngineLine(e)};
        var body=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        body.Children.Add(top);body.Children.Add(state);
        var card=new Button{Style=(Style)FindResource("EngineCard"),Content=body,Tag=chosen?"active":"inactive"};
        card.Click+=(_,_)=>ChooseEngine(e);
        card.MouseEnter+=(_,_)=>ShowEngine(e);
        card.GotKeyboardFocus+=(_,_)=>ShowEngine(e);
        AutomationProperties.SetName(card,e.Name+" · "+EngineStatus(e));
        AutomationProperties.SetItemStatus(card,chosen?T("Selected","Ausgewählt"):"");
        engineCards[e.Id]=card;
        engineStates[e.Id]=state;
        return card;
    }

    internal void ChooseEngine(EngineEntry e) {
        if(!loaded || prelaunchWarmup)return;
        infoEngine=e;
        if(cfg.Runtime?.Id==e.Id){ ShowInfo(); return; }
        cfg.Runtime=e;
        try{ Engines.Choose(e); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ Error(ex); }
        BuildEngineCards();
        RedrawHere();
        if(engineCards.TryGetValue(e.Id,out var card))card.Focus();
        // Choosing Ultimate 6 warms up its pipelines right away when its cache is not warm for these settings.
        CheckWarmupNeed();
        if(e.Builtin && warmupNeeded)_=StartWarmup();
    }

    void ShowEngine(EngineEntry e) {
        if(infoEngine?.Id==e.Id && InfoBody.Children.Count>0)return;
        infoEngine=e;
        ShowInfo();
        Hint.Text=P(e.Summary??"");
    }
    void ClearEngineInfo() {
        if(infoEngine==null)return;
        infoEngine=null;
        ShowInfo();
    }

    // The right-hand panel for an engine: what it is and the facts GitHub reports.
    void ShowEngineInfo(EngineEntry e) {
        InfoBody.Children.Clear();
        InfoBody.Children.Add(new TextBlock{Text=e.Name,Style=(Style)FindResource("Heading"),FontSize=30,TextWrapping=TextWrapping.Wrap});
        InfoBody.Children.Add(new Border{Height=2,Background=ColorOf("Rule"),Margin=new Thickness(0,7,0,0)});
        var summary=Text(P(e.Summary??""),20,Colors.White);
        summary.Margin=new Thickness(0,16,0,6);summary.LineHeight=29;
        InfoBody.Children.Add(summary);
        engineInfo.TryGetValue(e.Id,out var info);
        var record=Engines.Record(e);
        void Fact(string label,string? value) {
            if(string.IsNullOrWhiteSpace(value))return;
            var cell=new StackPanel{Margin=new Thickness(0,9,0,0)};
            var head=new TextBlock{Text=label,Style=(Style)FindResource("Heading"),FontSize=16,Foreground=ColorOf("Muted")};
            cell.Children.Add(head);
            cell.Children.Add(new TextBlock{Text=value,FontSize=17,TextWrapping=TextWrapping.Wrap,Foreground=ColorOf("White")});
            InfoBody.Children.Add(cell);
        }
        if(e.Builtin){
            Fact(T("Version","Version"),U6Version());
            Fact(T("Saves","Spielstände"),@"Ultimate 6\data");
            Fact(T("Multiplayer","Multiplayer"),T("SixM always uses this engine","SixM nutzt immer diese Engine"));
        }else{
            Fact(T("Source","Quelle"),SourceHost(e));
            string? release=info?.Tag is {} tag?tag+(info.Published is {} at?"  ·  "+at.LocalDateTime.ToString("d"):""):null;
            Fact(record!=null?T("Installed","Installiert"):e.Kind=="fidelity"?T("Supported release","Unterstützte Version"):T("Latest release","Neuestes Release"),
                record!=null?record.Tag+"  ·  "+record.Installed.LocalDateTime.ToString("d")+(info?.Tag is {} latest && latest!=record.Tag?T("   ·   latest ","   ·   neu ")+latest:""):release);
            if(info!=null && EngineStore.Pick(e,info) is {} asset)Fact(T("Download","Download"),(e.Kind=="fidelity"?"LarpCity 1.3.0 + Fidelity":asset.Name)+"  ·  "+PackageSize(e,asset));
            if(info!=null)Fact(T("License","Lizenz"),info.License??T("Not stated","Keine Angabe"));
            Fact(T("Saves","Spielstände"),T("Its own, inside the engine folder","Eigene, im Engine-Ordner"));
            Fact(T("Multiplayer","Multiplayer"),T("Single player only · SixM stays on Ultimate 6","Nur Einzelspieler · SixM bleibt bei Ultimate 6"));
            if(info==null && engineOffline.Contains(e.Id))Fact(T("GitHub","GitHub"),T("Not reachable right now","Gerade nicht erreichbar"));
        }
        if(!e.Builtin)Fact(T("Folder","Ordner"),@"engines\"+e.Folder);
    }

    EngineEntry? menuEngine;

    void OpenEngineMenu(EngineEntry e,Button anchor) {
        if(engineMenu!=null)engineMenu.IsOpen=false;
        menuEngine=e;
        if(e.Kind=="fidelity"){
            engineInfo[e.Id]=FidelityRelease.Info;
            engineReleases[e.Id]=FidelityRelease.Releases;
        }
        engineMenu=new Popup{PlacementTarget=anchor,Placement=PlacementMode.Bottom,AllowsTransparency=true,StaysOpen=false,Child=EngineMenu(e)};
        engineMenu.IsOpen=true;
    }

    // The card menu's content. The popup takes its inherited font from the "…" icon button it opens
    // from (Segoe Fluent Icons, which draws letters as boxes), so the menu sets the launcher's own.
    internal Border EngineMenu(EngineEntry e) {
        var items=new StackPanel();
        engineInfo.TryGetValue(e.Id,out var info);
        bool installed=Engines.IsInstalled(e);
        AddVersions(e,items);
        void Item(string text,Action act,bool warn=false) {
            var b=new Button{Content=text,HorizontalContentAlignment=HorizontalAlignment.Left,Foreground=ColorOf(warn?"Pink":"White"),
                Padding=new Thickness(12,0,16,0),Height=40,MinWidth=250,Background=Brushes.Transparent,BorderThickness=new Thickness(0)};
            b.Click+=(_,_)=>{ if(engineMenu!=null)engineMenu.IsOpen=false; Guard(act); };
            items.Children.Add(b);
        }
        void Open(string target)=>Process.Start(new ProcessStartInfo(target){UseShellExecute=true});
        // Only the pinned Fidelity page or a validated GitHub page opens.
        string page=e.Kind=="fidelity"?FidelityRelease.Page:info?.Page is {} reported && Uri.TryCreate(reported,UriKind.Absolute,out var shown) && ModSource.Allowed(shown)?shown.AbsoluteUri:"https://github.com/"+e.Repo;
        if(!e.Builtin){
            if(e.Kind!="fidelity"){
                string label=info==null && !versionsUnavailable.Contains(e.Id)?T("Check versions","Versionen suchen"):
                    T("Refresh versions","Versionen aktualisieren");
                var refresh=new Button{Content=label,Foreground=ColorOf("Pink"),HorizontalContentAlignment=HorizontalAlignment.Left,
                    Padding=new Thickness(12,0,16,0),Height=40,MinWidth=250,Background=Brushes.Transparent,BorderThickness=new Thickness(0)};
                refresh.Click+=(_,_)=>{
                    refresh.IsEnabled=false;
                    refresh.Content=T("Checking…","Prüfe…");
                    // DescribeEngine rebuilds the open menu on its dispatcher, including on failure.
                    _=DescribeEngines(true);
                };
                items.Children.Add(refresh);
            }
            Item((e.Kind=="fidelity"?T("View on GTAHub","Auf GTAHub ansehen"):T("View on GitHub","Auf GitHub ansehen"))+"   \u2197",()=>Open(page));
        }
        if(e.Builtin && Warmup.Possible(U6Root))
            Item(WarmingUp?T("Pipelines are warming up …","Pipelines werden vorgewärmt …"):T("Warm up pipelines","Pipelines vorwärmen"),()=>{ if(!WarmingUp)_=StartWarmup(); });
        if(installed)Item(T("Open folder","Ordner öffnen"),()=>Open(Engines.FolderOf(e)));
        if(installed && Engines.OwnLauncher(e) is {} own && File.Exists(own))
            Item(string.Format(T("Open {0}'s own launcher","Eigenen Launcher von {0} öffnen"),e.Name)+"   \u2197",()=>Process.Start(Configuration.EngineProcess(own,Engines.FolderOf(e))));
        // (A newer release is one of the versions above: no second entry for it.)
        if(!e.Builtin && installed)Item(T("Remove","Entfernen"),()=>RemoveEngine(e),true);
        var menu=new Border{Background=ColorOf("Popup"),BorderBrush=ColorOf("PopupEdge"),BorderThickness=new Thickness(1),Padding=new Thickness(6),Child=items};
        TextElement.SetFontFamily(menu,(FontFamily)FindResource("Body"));
        TextElement.SetFontSize(menu,16);
        TextElement.SetFontWeight(menu,FontWeights.Normal);
        return menu;
    }

    // The card menu always starts with the engine's versions: the installed one marked, each other
    // published release one click from being installed (with the usual question and checks).
    void AddVersions(EngineEntry e,StackPanel items) {
        items.Children.Add(new TextBlock{Text=T("VERSIONS","VERSIONEN"),Style=(Style)FindResource("Heading"),FontSize=17,
            Foreground=ColorOf("Muted"),Margin=new Thickness(12,4,12,4)});
        Button Row(string version,string? date,string? badge,bool strong,Action? act) {
            var left=new TextBlock{Text=version,FontSize=17,VerticalAlignment=VerticalAlignment.Center,FontWeight=strong?FontWeights.SemiBold:FontWeights.Normal};
            var when=new TextBlock{Text=date??"",FontSize=14,Opacity=.7,Margin=new Thickness(10,0,0,0),VerticalAlignment=VerticalAlignment.Center};
            var tag=new TextBlock{Text=badge??"",FontSize=14,Margin=new Thickness(18,0,0,0),VerticalAlignment=VerticalAlignment.Center,
                Foreground=ColorOf(strong?"Pink":"Muted")};
            DockPanel.SetDock(tag,Dock.Right);
            var line=new DockPanel{LastChildFill=false};
            line.Children.Add(tag);line.Children.Add(left);line.Children.Add(when);
            var b=new Button{Content=line,HorizontalContentAlignment=HorizontalAlignment.Stretch,Foreground=ColorOf("White"),
                Padding=new Thickness(12,0,12,0),Height=38,MinWidth=300,Background=Brushes.Transparent,BorderThickness=new Thickness(0)};
            if(act==null){ b.IsHitTestVisible=false; b.Focusable=false; }
            else b.Click+=(_,_)=>{ if(engineMenu!=null)engineMenu.IsOpen=false; Guard(act); };
            AutomationProperties.SetName(b,version+(badge is {Length:>0}?" · "+badge:""));
            items.Children.Add(b);
            return b;
        }
        if(e.Builtin){
            Row(U6Version()??"Ultimate 6",null,T("Installed","Installiert"),true,null);
        }else if(engineReleases.TryGetValue(e.Id,out var releases)){
            var record=Engines.Record(e);
            bool here=Engines.IsInstalled(e);
            // Only releases with this engine's Windows download (VODKA also publishes other parts).
            var usable=releases.Where(r=>EngineStore.Pick(e,new ModInfo("","","","",0,null,null,"",r.Tag,null,null,null,r.Assets,""))!=null).Take(8).ToArray();
            string? latest=engineInfo.TryGetValue(e.Id,out var currentInfo) && currentInfo.Tag=="v0.7.0-hotfix2"
                ?currentInfo.Tag:usable.FirstOrDefault(r=>!r.Prerelease)?.Tag;
            foreach(var r in usable){
                bool current=here && record?.Tag==r.Tag;
                string? badge=current?T("Installed","Installiert"):e.Kind=="fidelity"?T("Supported","Unterstützt"):r.Tag==latest?T("Latest","Neueste"):r.Prerelease?T("Preview","Vorschau"):null;
                Row(r.Tag,r.Published?.LocalDateTime.ToString("d"),badge,current,current?null:()=>_=InstallEngine(e,r));
            }
            if(usable.Length==0)Row(T("No release with a Windows download","Kein Release mit Windows-Download"),null,null,false,null);
        }else if(versionsUnavailable.Contains(e.Id)){
            Row(T("Versions unavailable","Versionen nicht verfügbar"),null,null,false,null);
        }else if(Engines.Record(e) is {} installed && Engines.IsInstalled(e)){
            Row(installed.Tag,null,T("Installed","Installiert"),true,null);
        }
        items.Children.Add(new Border{Height=1,Background=ColorOf("PopupEdge"),Margin=new Thickness(6,6,6,6),Opacity=.7});
    }

    string StageText(EngineProgress p) {
        int pct=p.Total>0?(int)Math.Clamp(p.Done*100/p.Total,0,100):0;
        return p.Stage switch{
            "checksums"=>T("Checksums …","Prüfsummen …"),
            "download"=>T("Downloading ","Lädt ")+pct+" %",
            "verify"=>T("Checking …","Prüft …"),
            "extract"=>T("Unpacking ","Entpackt ")+pct+" %",
            "runtime"=>T("D3D12 runtime …","D3D12-Laufzeit …"),
            _=>T("Finishing …","Abschluss …")};
    }

    // Asks once with everything the player should know, then installs in the background.
    internal async Task InstallEngine(EngineEntry e,ModRelease? version=null) {
        if(installing!=null || running || prelaunchWarmup || e.Builtin)return;
        if(e.Kind=="fidelity")engineInfo[e.Id]=FidelityRelease.Info;
        if(!engineInfo.ContainsKey(e.Id)){
            installing=e;
            installStatus=T("Checking…","Prüfe…");
            UpdateEngineProgress();
            try{await DescribeEngines(false);}
            finally{
                installing=null;
                if(!closingApp && loaded){Refresh();UpdateLabels();}
            }
            if(closingApp || running || prelaunchWarmup || cfg.Runtime?.Id!=e.Id ||
                EngineStore.Find(e.Id) is not {Builtin:false} current || current.Kind!=e.Kind)return;
            e=current;
        }
        if(!engineInfo.TryGetValue(e.Id,out var info)){
            Tell(T("GitHub is not reachable right now. Try again in a moment.","GitHub ist gerade nicht erreichbar. Versuche es gleich noch einmal."),true);
            return;
        }
        // A version chosen in the card's menu replaces the latest release's tag and files.
        if(version!=null)info=info with{Tag=version.Tag,ReleaseName=version.Name,ReleasePage=version.Page,Published=version.Published,Assets=version.Assets};
        var asset=EngineStore.Pick(e,info);
        if(asset==null){ Tell(string.Format(T("Release {0} has no Windows download.","Release {0} hat keinen Windows-Download."),info.Tag),true); return; }
        bool update=Engines.IsInstalled(e);
        string question=string.Format(!update?T("Install {0} {1}?","{0} {1} installieren?"):version!=null?T("Switch {0} to {1}?","{0} auf {1} wechseln?"):T("Update {0} to {1}?","{0} auf {1} aktualisieren?"),e.Name,info.Tag)+"\n\n"+
            T("Source: ","Quelle: ")+SourceHost(e)+"\n"+
            (e.Kind=="fidelity"?"LarpCity 1.3.0 · git.larpcity.xyz/larpcity/larp\n"+FidelityRelease.Base.Name+" + ":T("File: ","Datei: "))+asset.Name+" ("+PackageSize(e,asset)+")\n"+
            T("Folder: ","Ordner: ")+Engines.FolderOf(e)+"\n"+
            (e.Kind=="fidelity"?T("Both archives are verified against SHA-256 hashes pinned in this launcher.","Der Launcher prüft beide Archive anhand fest hinterlegter SHA-256-Werte."):
                T("Check: SHA-256 from the release's checksum file","Prüfung: SHA-256 aus der Prüfsummendatei des Releases"))+"\n"+
            (e.Kind=="vodka"?T("Also: Microsoft Direct3D 12 runtime from nuget.org, as pinned by VODKA (SHA-256 checked)","Dazu: Direct3D-12-Laufzeit von Microsoft über nuget.org, wie von VODKA festgelegt (SHA-256 geprüft)")+"\n":"")+
            T("License: ","Lizenz: ")+(info.License??T("not stated","keine Angabe"))+"\n\n"+
            (update?T("Saves, shader cache and settings are kept.","Spielstände, Shader-Cache und Einstellungen bleiben erhalten.")+"\n":"")+
            T("This engine is third-party software. It runs only in single player; SixM keeps Ultimate 6.",
              "Diese Engine ist Fremdsoftware. Sie läuft nur im Einzelspieler, SixM bleibt bei Ultimate 6.");
        if(!(ConfirmEngine??AskEngine)(question))return;
        installing=e;
        installStatus=T("Starting …","Startet …");
        UpdateEngineProgress();
        var progress=new Progress<EngineProgress>(p=>{ installStatus=StageText(p); UpdateEngineProgress(); });
        try{
            var record=await Engines.Install(e,info,EngineSource,progress,CancellationToken.None);
            cfg.ReloadAfterInstall(e);
            installing=null;
            Tell(string.Format(T("{0} {1} is ready.","{0} {1} ist bereit."),e.Name,record.Tag));
        }catch(Exception ex) when(ex is ModException or IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or InvalidDataException or TaskCanceledException){
            installing=null;
            Tell(string.Format(T("{0} could not be installed: ","{0} konnte nicht installiert werden: "),e.Name)+ex.Message,true);
        }finally{
            installing=null;
            if(loaded){ BuildEngineCards(); RedrawHere(); ShowInfo(); UpdateLabels(); }
        }
    }

    void UpdateEngineProgress() {
        if(installing!=null && engineStates.TryGetValue(installing.Id,out var state))state.Text=installStatus;
        // An archive swap may already have changed the schema while this callback was queued.
        if(loaded && installing!=null){SyncPlay();UpdateLabels();}
    }

    void RemoveEngine(EngineEntry e) {
        if(running || prelaunchWarmup){ Tell(T("Quit the game first.","Bitte zuerst das Spiel beenden."),true); return; }
        string question=string.Format(T("Remove {0}?","{0} entfernen?"),e.Name)+"\n\n"+
            T("The engine folder and its shader cache are deleted. Saves move to their own folder next to it.",
              "Der Engine-Ordner und sein Shader-Cache werden gelöscht. Spielstände wandern in einen eigenen Ordner daneben.");
        if(!(ConfirmEngine??AskEngine)(question))return;
        var saves=Engines.Remove(e);
        cfg.InvalidateEngine(e);
        cfg.Runtime=Engines.Chosen;
        BuildEngineCards();
        RedrawHere();
        Tell(saves!=null?string.Format(T("{0} removed. Saves kept in ","{0} entfernt. Spielstände liegen in "),e.Name)+saves:string.Format(T("{0} removed.","{0} entfernt."),e.Name));
    }

    internal Task DescribeEnginesNow()=>DescribeEngines(true);
    internal string[] EngineVersionsNow(EngineEntry e) {
        var rows=new StackPanel();
        AddVersions(e,rows);
        return rows.Children.OfType<Button>().Select(b=>AutomationProperties.GetName(b)).ToArray();
    }
    internal ModRelease? EngineRelease(EngineEntry e,string tag)=>engineReleases.TryGetValue(e.Id,out var list)?list.FirstOrDefault(r=>r.Tag==tag):null;
    internal string EngineStatusText(EngineEntry e)=>EngineStatus(e);
    internal void ShowEngineFor(EngineEntry e)=>ShowEngine(e);
    internal void RemoveEngineNow(EngineEntry e)=>RemoveEngine(e);

#endif
    // Play turns into Install for an engine that is not there yet.
    void SyncPlay() {
        if(prelaunchWarmup){
            Play.IsEnabled=false;
            PlayText.Text=T("Warming up …","Vorwärmen …");
            PlayIcon.Data=Geometry.Parse(PlayGlyph);
            Play.ToolTip=T("Prebuilding pipelines before launch …","Pipelines werden vor dem Spielstart vorgewärmt …");
#if !OFFLINE
        }else if(installing!=null && installing.Id==cfg.Runtime?.Id){
            Play.IsEnabled=false;
            PlayText.Text=installStatus;
            PlayIcon.Data=Geometry.Parse(InstallGlyph);
        }else if(NeedsInstall){
            var e=cfg.Runtime!;
            bool ready=!engineInfo.TryGetValue(e.Id,out var info) || EngineStore.Pick(e,info) is not null;
            Play.IsEnabled=loaded && !running && installing==null && ready;
            PlayText.Text=T("Install","Installieren");
            PlayIcon.Data=Geometry.Parse(InstallGlyph);
            Play.ToolTip=e.Kind=="fidelity"?T("Install Fidelity with LarpCity 1.3.0","Fidelity mit LarpCity 1.3.0 installieren"):string.Format(T("Install {0} from GitHub","{0} von GitHub installieren"),e.Name);
#endif
        }else{
            PlayIcon.Data=Geometry.Parse(PlayGlyph);
            Play.ToolTip=T("Save and play · Ctrl + Enter","Speichern und starten · Strg + Enter");
        }
        AutomationProperties.SetName(Play,PlayText.Text);
    }
}
