using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static Coast.Loc;

namespace Coast;

public partial class Shell : Window
{
    const int OverlayPage=3, Gear=6;
    const double ContentScale=.95;
    static readonly Setting[] StandardQuick=[
        Catalog.Keys["console"] with {NameText="Xbox profile|Xbox-Profil"},
        Catalog.Keys["resolution"],
        Catalog.Keys["frame_generation"] with {NameText="Frame generation|Frame Generation"},
        Catalog.Keys["upscaler"],
        Catalog.Keys["ray_tracing"],
        Catalog.Keys["engine"]
    ];
    static readonly Setting[] LmbQuick=[
        Catalog.Keys["lmb_profile"], StandardQuick[1], StandardQuick[2],
        Catalog.Keys["frame_generator"] with {NameText="Frame generator|Verfahren für Zwischenbilder"},
        StandardQuick[3], StandardQuick[4],
        Catalog.Keys["profile"] with {NameText="Mouse & keyboard|Maus & Tastatur"}
    ];
    // LMB and VODKA start with their own presets: the quick list shows only what reaches them.
    static readonly Setting[] LmbOfficialQuick=[
        Catalog.Keys["lmb_official_profile"] with {NameText="Profile|Profil"},
        Catalog.Keys["lmb_official_intro"] with {NameText="Play intro|Intro abspielen"}
    ];
    static readonly Setting[] VodkaQuick=[
        Catalog.Keys["vodka_console"] with {NameText="Xbox profile|Xbox-Profil"},
        Catalog.Keys["vodka_resolution"] with {NameText="Resolution|Auflösung"},
        Catalog.Keys["vodka_intro"] with {NameText="Play intro|Intro abspielen"}
    ];
    Setting[] Quick=>!loaded?StandardQuick:cfg.Native?.Quick ?? cfg.Runtime?.Kind switch{
        "lmb"=>LmbOfficialQuick.Where(cfg.Supported).ToArray(),
        "vodka"=>VodkaQuick,
        _=>cfg.IsLmb?LmbQuick:StandardQuick
    };
    // U6-specific labels and hints apply only while Ultimate 6 is the chosen engine.
    bool U6Lmb=>cfg.IsLmb && !cfg.External;
    readonly Configuration cfg;
    int page, selected, previewMode;
    bool advanced;
    double rowHeight=59;
    internal HeaderLayout Masthead=HeaderLayout.Fallback;
    bool running, loaded;
    bool OnlineVisible=>OnlinePage.Visibility==Visibility.Visible;
    bool ModsVisible=>ModsPage.Visibility==Visibility.Visible;
    readonly List<Button> nav=[];
    readonly List<Row> rows=[];
    Setting[] matches=[];
    bool Finding=>SearchBox.Visibility==Visibility.Visible;
    Brush ColorOf(string name)=>(Brush)FindResource(name);

    Button Advanced=>nav[0];

    internal Shell(Configuration configuration) {
        cfg=configuration;
        InitializeComponent();
        ConfigureEdition();
        LoadAppearance();
        PreviewBar.LayoutTransform=new ScaleTransform(ContentScale,ContentScale);
        var area=SystemParameters.WorkArea;
        MinHeight=Math.Min(MinHeight,area.Height-12);
        MinWidth=Math.Min(MinWidth,area.Width-12);
        Width=Math.Min(Width,area.Width-16);
        Height=Math.Min(Height,area.Height-16);
        ResizeContent(Width,Height);
        Layout.SizeChanged+=(_,e)=>ResizeContent(e.NewSize.Width,e.NewSize.Height);
        for(int i=0;i<=Gear;i++){
            int index=i;
            var b=ActionButton(Catalog.Pages[i],()=>OpenCategory(index));
            b.Style=(Style)FindResource("Tab");
            Navigation.Children.Add(b);
            nav.Add(b);
        }
        Picker.Opened+=(_,_)=>{
            Choices.ScrollIntoView(Choices.SelectedItem);
            Choices.UpdateLayout();
            (Choices.ItemContainerGenerator.ContainerFromIndex(Choices.SelectedIndex) as ListBoxItem)?.Focus();
        };
        LoadView();
        ApplyTexts();
        LoadConfig();
    }

    void ClipSidebar(object sender,SizeChangedEventArgs e) {
        const double cut=16;
        double w=e.NewSize.Width,h=e.NewSize.Height;
        var outline=new StreamGeometry();
        using(var path=outline.Open()){
            path.BeginFigure(new Point(cut,0),true,true);
            path.PolyLineTo([new(w,0),new(w,h-cut),new(w-cut,h),new(0,h),new(0,cut)],false,false);
        }
        outline.Freeze();
        Sidebar.Clip=outline;
        var margin=ArtPanel.Margin;
        ArtPanel.Height=Math.Max(0,h-margin.Top-margin.Bottom);
    }

    void ResizeContent(double width,double height) {
        if(width<1 || height<1)return;
        // A popup lives in its own presentation source. Close stale anchors on resize.
        Picker.IsOpen=Flyout.IsOpen=false;
        // Keep the layout breakpoints and sidebar independent of the content scale.
        double scale=Cover.Scale(width,height);
        double w=width/scale, h=height/scale;
        UiScale.ScaleX=UiScale.ScaleY=scale*ContentScale;
        Stage.Width=w/ContentScale;
        Stage.Height=h/ContentScale;
        bool narrow=w<1370, shortWindow=h<730;
        double gutter=Math.Clamp(w*.022,18,44)/ContentScale;
        double gap=(w<1150?14:20)/ContentScale;
        // Size the entire cut-corner panel together, including its vector logo and hit targets.
        double sidebarWidth=Math.Clamp(w*.155,198,236)/ContentScale;
        double sidebarScale=sidebarWidth/Sidebar.Width;
        SidebarScale.ScaleX=SidebarScale.ScaleY=sidebarScale;
        Sidebar.Margin=new Thickness(gap,gap,0,gap);
        double inset=gap+sidebarWidth+gutter;
        double available=Stage.Width-inset-gutter;
        double contentWidth=available*ContentScale;
        bool info=contentWidth>=1090;
        double listWidth=info?Math.Clamp(contentWidth*.55,690,1060):available;
        MainPanel.Width=listWidth;
        Rows.Width=listWidth-22;
        double tabHeight=w<1130?31:34;
        // Align the category strip with the center of the larger Launcher button.
        TitleBand.Height=Brand.Height*sidebarScale;
        double tabOffset=(LauncherTab.Margin.Top+LauncherTab.Height/2)*sidebarScale-tabHeight/2;
        TitleBand.Margin=new Thickness(0,0,0,showAdvanced?tabOffset:0);
        double header=gap+TitleBand.Height+tabOffset+tabHeight+14;
        // Without the advanced pages there is no tab strip: the content moves up under the title.
        HeaderHeight.Height=new GridLength(showAdvanced?header:gap+TitleBand.Height+12);
        FooterHeight.Height=new GridLength(Math.Clamp(h*.106,74,108));
        HeadingHeight.Height=new GridLength(advanced && !Finding?0:shortWindow?54:58);
        HintHeight.Height=new GridLength(info?58:66);
        MainPanel.Margin=new Thickness(inset,0,0,0);
        Modes.Margin=new Thickness(inset,gap,0,0);
        // Launcher and Online share one masthead: title band beside the wordmark, tabs on the Launcher button line.
        Masthead=new HeaderLayout(gap,TitleBand.Height,gap+TitleBand.Height+tabOffset,tabHeight,
            header,w<1130?19:22,w<1130?9:14);
        foreach(var b in nav.Prepend(Simple)){
            // Leave room for the GPU command beside the window controls.
            double pad=narrow?Masthead.Pad-4:Masthead.Pad;
            b.Padding=new Thickness(pad,0,pad,0);
            b.FontSize=Masthead.Font;
            b.Height=tabHeight;
        }
        Tools.Margin=new Thickness(inset,0,0,0);
        Actions.Margin=new Thickness(0,0,gutter,0);
#if !OFFLINE
        if(OnlinePage.Content is OnlineWindow online){
            online.Pages.Margin=new Thickness(inset,0,gutter,gutter);
            online.Masthead=Masthead;
        }
        if(ModsPage.Content is ModsWindow mods){
            mods.Pages.Margin=new Thickness(inset,0,gutter,gutter);
            mods.Masthead=Masthead;
        }
#endif
        WindowButtons.Margin=new Thickness(0,shortWindow?8:14,12,0);
        Play.Height=shortWindow?46:53;
        Play.Width=narrow?181:203;
        SaveButton.Width=narrow?128:156;
        SaveButton.Margin=new Thickness(8,0,12,0);
        Tools.MaxWidth=Math.Max(1,available-Play.Width-SaveButton.Width-UndoButton.Width-36);
        OverlayLabel.Visibility=ResetLabel.Visibility=ProfileLabel.Visibility=AdvancedLabel.Visibility=narrow && advanced?Visibility.Collapsed:Visibility.Visible;
        ResetTool.Margin=new Thickness(narrow?12:24,0,0,0);
        OverlayTool.Margin=new Thickness(narrow?12:24,0,0,0);
        PresetTool.Margin=new Thickness(narrow?12:22,0,0,0);
        PresetLabel.Visibility=available<960?Visibility.Collapsed:Visibility.Visible;
        Profiles.Margin=new Thickness(narrow?3:24,0,0,0);
        FindTool.Margin=new Thickness(narrow?3:25,0,narrow?1:10,0);
        var space=Stage.Height-HeaderHeight.Height.Value-FooterHeight.Height.Value-HeadingHeight.Height.Value
            -HintHeight.Height.Value-2;
        // The engine row sits above the quick list. In a short window its heading goes first.
        bool engineView=loaded && !advanced && !Finding && EngineStore.Catalog.Length>1;
        double cardHeight=Math.Clamp(Math.Floor(h*.086),60,78), engineHead=HeadingHeight.Height.Value, engineGap=shortWindow?12:18;
        rowHeight=Math.Clamp(Math.Floor(h*.0635),42,74);
        if(engineView && Math.Floor((space-engineHead-cardHeight-engineGap)/Quick.Length)<42)engineHead=0;
        if(engineView)space-=engineHead+cardHeight+engineGap;
        EnginePanel.Visibility=engineView?Visibility.Visible:Visibility.Collapsed;
        EngineHead.Height=engineHead;
        EngineHead.Visibility=engineHead>0?Visibility.Visible:Visibility.Collapsed;
        EngineStrip.Height=cardHeight;
        EngineStrip.Margin=new Thickness(0,0,0,engineGap);
        if(!advanced)rowHeight=Math.Min(rowHeight,Math.Floor(space/Quick.Length));
        Scroller.Height=advanced?Math.Floor(space/rowHeight)*rowHeight:Quick.Length*rowHeight;
        foreach(var r in rows)SizeRow(r);
        // Keep the quick list and viewport at the same measured height on resize,
        // including a portrait-to-landscape transition. Advanced pages scroll.
        Rows.Height=advanced?double.NaN:Scroller.Height;
        Rows.InvalidateMeasure();
        Rows.InvalidateArrange();
        InfoPanel.Visibility=info && !OnlineVisible && !ModsVisible?Visibility.Visible:Visibility.Collapsed;
        if(info){
            double start=inset+Math.Max(listWidth+48,available*.622);
            double top=(advanced && !Finding?rowHeight:HeadingHeight.Height.Value)/2-18;
            InfoPanel.Width=Stage.Width-start-gutter;
            InfoPanel.Margin=new Thickness(start,top,0,0);
            InfoPanel.MaxHeight=infoMax=Stage.Height-HeaderHeight.Height.Value-FooterHeight.Height.Value-top-4;
            ShowInfo();
        }
        SyncHint();
        HeapTool.Margin=new Thickness(narrow?12:24,0,0,0);
        SyncWarmup();
        if(previewMode!=0)UpdatePreview();
    }

    void SyncHint()=>Hint.Visibility=InfoPanel.Visibility==Visibility.Visible?Visibility.Hidden:Visibility.Visible;

    // Construct the actual release view without showing it or touching settings.
    internal bool ReadyForLaunch() {
        Layout.Measure(new Size(Width,Height));
        Layout.Arrange(new Rect(0,0,Width,Height));
        Layout.UpdateLayout();
        return loaded && Play.IsEnabled && !advanced && rows.Count==Quick.Length && rows[0].Field.ActualWidth>0;
    }

    void LoadConfig() {
        try {
            cfg.Load();loaded=true;
            LoadEngines();
            Modes.IsEnabled=MainPanel.IsEnabled=Tools.IsEnabled=true;
            Dismiss(this,new RoutedEventArgs());
            Navigate(page);
            // An engine that is only chosen, not installed yet, shows Install instead of an error.
            if(!NeedsInstall && cfg.Problem() is string error) Tell(error,true);
        } catch(Exception ex) {
            loaded=false;Play.IsEnabled=SaveButton.IsEnabled=UndoButton.IsEnabled=Modes.IsEnabled=Tools.IsEnabled=false;
            rows.Clear();Rows.Children.Clear();
            Error(ex);
        }
    }

    static Button ActionButton(string name, Action action) {
        var b=new Button{Content=name};
        AutomationProperties.SetName(b,name);
        b.Click+=(_,_)=>action();
        return b;
    }
    static void MarkTab(Button b,bool active) {
        b.Tag=active?"active":"inactive";
        AutomationProperties.SetItemStatus(b,active?T("Active","Aktiv"):"");
    }
    void ChooseSimple(object sender,RoutedEventArgs e)=>SetMode(false);
    void OpenCategory(int index) {
        if(!loaded)return;
        RevealAdvanced();
        advanced=true;
        Navigate(index);
    }
    void CyclePage(int direction) {
        if(!showAdvanced)return;
        int next=((advanced?page:-1)+direction+Gear+3)%(Gear+2)-1;
        if(next<0){SetMode(false);Simple.Focus();}
        else {OpenCategory(next);nav[next].Focus();}
    }
    void SetMode(bool useAdvanced) {
        if(!loaded)return;
#if !OFFLINE
        if(OnlineVisible && OnlinePage.Content is OnlineWindow online) {
            if(!online.Playing){online.ExitPage(()=>SetMode(useAdvanced));return;}
            // Keep the live client and server attached when viewing settings.
            HideOnline();
        } else if(advanced==useAdvanced)return;
#else
        if(advanced==useAdvanced)return;
#endif
        advanced=useAdvanced;
        Navigate(page);
    }
    void Navigate(int index) {
        if(!loaded)return;
        Picker.IsOpen=Flyout.IsOpen=false;
        page=index;
        CategoryStrip.Visibility=showAdvanced?Visibility.Visible:Visibility.Collapsed;
        if(advanced)infoEngine=null;
        MarkTab(Simple,!advanced);
        OverlayTool.Visibility=Profiles.Visibility=advanced && !cfg.External?Visibility.Visible:Visibility.Collapsed;
        FindTool.Visibility=
            advanced?Visibility.Visible:Visibility.Collapsed;
        SyncHeapTool();
        ResetTool.ToolTip=advanced?T("Restore the defaults of this selection","Vorgaben dieser Auswahl wiederherstellen"):T("Reset quick start","Schnellstart zurücksetzen");
        SearchBox.Visibility=Visibility.Collapsed;
        ResizeContent(Layout.ActualWidth>0?Layout.ActualWidth:Width,Layout.ActualHeight>0?Layout.ActualHeight:Height);
        if(Notice.Visibility==Visibility.Visible && ReloadButton.Visibility!=Visibility.Visible)Dismiss(this,new RoutedEventArgs());
        TitleText.Visibility=advanced?Visibility.Collapsed:Visibility.Visible;
        if(Search.Text.Length>0)Search.Clear();
        else Draw();
    }
    void Find(object sender,RoutedEventArgs e) {
        RevealAdvanced();
        SetMode(true);
        SearchBox.Visibility=Visibility.Visible;
        ResizeContent(Layout.ActualWidth>0?Layout.ActualWidth:Width,Layout.ActualHeight>0?Layout.ActualHeight:Height);
        TitleText.Visibility=Visibility.Collapsed;
        Search.Focus();Search.SelectAll();
        Draw();
    }
    void SearchChanged(object sender,TextChangedEventArgs e) {
        if(!loaded)return;
        Placeholder.Visibility=Search.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        Draw();
    }

    void Draw() {
        for(int i=0;i<nav.Count;i++)MarkTab(nav[i],advanced && !Finding && i==page);
        // The tab already says Quick start; with the tabs hidden the heading says it instead.
        TitleText.Text=advanced?Catalog.Pages[page].ToUpperInvariant():showAdvanced?T("SETTINGS","EINSTELLUNGEN"):T("QUICK START","SCHNELLSTART");
        BuildList(advanced && page==0 && !Finding?1:0);
    }

    void BuildList(int active,double offset=0) {
        if(nav.Count>5){
            var label=cfg.External?T("Game","Spiel"):Catalog.Pages[5];
            nav[5].Content=label;AutomationProperties.SetName(nav[5],label);
        }
        Profiles.Visibility=OverlayTool.Visibility=advanced && !cfg.External?Visibility.Visible:Visibility.Collapsed;
        SyncHeapTool();
        var query=Search.Text.Trim();
        matches=!advanced?Quick:cfg.VisibleSettings.Where(s=>Finding
            ? (s.Name+" "+s.Section+" "+s.Key+" "+s.Help+" "+Catalog.Pages[s.Page]+" "+string.Join(" ",s.Values.Select(s.Label))).Contains(query,StringComparison.CurrentCultureIgnoreCase)
            : s.Page==page).Where(cfg.Supported).ToArray();
        Picker.IsOpen=false;
        pendingOffset=null;
        rows.Clear();Rows.Children.Clear();
        foreach(var s in matches)AddRow(s);
        if(matches.Length==0) {
            Rows.Children.Add(new TextBlock{Text=T("No matching setting found.","Keine passende Einstellung gefunden."),Margin=new Thickness(18),FontSize=21});
        } else if(cfg.External){
            if(advanced && !Finding && page==Gear && !NeedsInstall)
                Link(T("Open engine folder","Engine-Ordner öffnen"),Engines.FolderOf(cfg.Runtime!));
        } else if(advanced && !Finding && page==5) {
            Link(T("Open Windows volume mixer","Windows-Lautstärkemixer öffnen"),"ms-settings:apps-volume");
        } else if(advanced && !Finding && page==Gear) {
            if(CacheSpace.Warning(CacheSpace.Available(cfg.At("cache"))) is string warning){
                var note=new TextBlock{Text=warning,Margin=new Thickness(18,10,8,4),FontSize=19,TextWrapping=TextWrapping.Wrap};
                note.SetResourceReference(TextBlock.ForegroundProperty,"Pink");
                Rows.Children.Add(note);
            }
            Link(T("Open Ultimate 6 folder","Ultimate 6-Ordner öffnen"),cfg.Root);
#if !OFFLINE
            if(Directory.Exists(cfg.ModRoot))Link(T("Mod library","Mod-Bibliothek"),cfg.ModRoot);
            if(Directory.Exists(cfg.OnlineRoot))Link(T("Multiplayer files","Multiplayer-Dateien"),cfg.OnlineRoot);
#endif
            string pipelines=Path.Combine(U6Root,"cache-v06","pipelines");
            if(Directory.Exists(pipelines))Link(T("Pipeline cache","Pipeline-Cache"),pipelines);
            if(!cfg.Root.Equals(cfg.InstallRoot,StringComparison.OrdinalIgnoreCase))
                Link(T("Launcher folder","Launcher-Ordner"),cfg.InstallRoot);
            if(File.Exists(cfg.Log))Link(T("Open launch logs","Startprotokolle öffnen"),cfg.At("logs"));
        }
        selected=Math.Clamp(active,0,Math.Max(0,rows.Count-1));
        Refresh();
        Scroller.ScrollToVerticalOffset(offset);
        if(IsLoaded && !Finding && SystemParameters.ClientAreaAnimation)
            Rows.BeginAnimation(OpacityProperty,new DoubleAnimation(.68,1,TimeSpan.FromMilliseconds(115)){FillBehavior=FillBehavior.Stop});
    }

    // One wheel detent advances a row. Precision deltas stay proportional.
    // Accumulate queued events since ScrollViewer applies its offset during layout.
    double? pendingOffset;
    void Wheel(object sender,MouseWheelEventArgs e) {
        if(ReportLayer.Visibility==Visibility.Visible || OnlineVisible || ModsVisible || !loaded || previewMode!=0 || Picker.IsOpen || Flyout.IsOpen || Scroller.ScrollableHeight<=0)return;
        double target=Math.Clamp((pendingOffset??Scroller.VerticalOffset)-rowHeight*e.Delta/120.0,0,Scroller.ScrollableHeight);
        pendingOffset=target;
        Scroller.ScrollToVerticalOffset(target);
        e.Handled=true;
    }
    void ScrollChanged(object sender,ScrollChangedEventArgs e) {
        if(e.OriginalSource!=Scroller || rows.Count==0)return;
        pendingOffset=null;
        int first=rows.FindIndex(r=>r.Box.TranslatePoint(new Point(),Rows).Y>=e.VerticalOffset-.1);
        int last=rows.FindLastIndex(r=>r.Box.TranslatePoint(new Point(),Rows).Y+r.Box.ActualHeight<=e.VerticalOffset+e.ViewportHeight+.1);
        if(first<0 || last<first)return;
        int index=Math.Clamp(selected,first,last);
        if(index!=selected)Select(Math.Min(rows.Count-1,index));
    }
    void MoveRow(int step) {
        if(rows.Count==0)return;
        FocusRow(Math.Clamp(selected+step,0,rows.Count-1));
    }
    void FocusRow(int index) {
        Select(index);
        var row=rows[index];
        if(!row.Field.Focus())Rows.Focus();
        if(index==0)Scroller.ScrollToTop();else row.Box.BringIntoView();
    }
    void RedrawHere() {
        BuildList(selected,Scroller.VerticalOffset);
        if(!advanced)ResizeContent(Layout.ActualWidth>0?Layout.ActualWidth:Width,Layout.ActualHeight>0?Layout.ActualHeight:Height);
    }
    void Link(string label,string path) {
        var b=ActionButton(label+"   ↗",()=>Guard(()=>Process.Start(new ProcessStartInfo(path){UseShellExecute=true})));
        b.SetResourceReference(ForegroundProperty,"Pink");b.HorizontalAlignment=HorizontalAlignment.Left;
        b.Margin=new Thickness(6,5,0,0);Rows.Children.Add(b);
    }

    sealed record Choice(string Value,string Label,string? Mode=null,bool Native=false);
    bool NativeQuick=>!cfg.External && !advanced && cfg["upscaler"]=="off" && cfg["scaling_mode"]=="1/1" && cfg["frame_generation"]=="off";
    sealed record Row(Setting Setting,Choice[] Options,Grid Box,Border Surface,Border Line,Button Field,
        TextBlock Name,TextBlock Value,Button Previous,Button Next,Slider? Scale,Grid? Section);

    Choice[] OptionsFor(Setting s) {
        if(!advanced && s.Key=="upscaler") {
            var quality=Catalog.Keys["upscaler_mode"];
            var options=new List<Choice>{new("default",T("Automatic","Automatisch"),"default")};
            // Preserve a custom automatic scale chosen in Advanced without crowding the quick list.
            if(cfg["upscaler"]=="default" && cfg[quality.Key]!="default")
                options.Add(new("default","Auto · "+quality.Label(cfg[quality.Key]),cfg[quality.Key]));
            options.Add(new("off",T("Off","Aus")));
            foreach(string api in cfg.IsLmb || cfg["upscaler"]=="dlss-rr"?new[]{"dlss","dlss-rr","fsr"}:new[]{"dlss","fsr"})
                foreach(string mode in quality.Values)
                    options.Add(new(api,s.Label(api)+(mode=="default"?"":" · "+quality.Label(mode)),mode));
            options.Add(new("off",T("Native 1:1 · FG off","Nativ 1:1 · FG aus"),Native:true));
            return options.ToArray();
        }
        var allowed=cfg.External || cfg.IsLmb?s.Values:s.Values.Where(v=>v is not ("skodar" or "u6-hybrid" or "dlss-rr" or "ultra+" or "unlimited")).ToArray();
        var values=allowed.Contains(cfg[s.Key])?allowed:[..allowed,cfg[s.Key]];
        if(cfg.IsLmb && s.Key=="lmb_profile")
            return values.Select(v=>new Choice(v,s.Label(v)+(v=="custom" && cfg["lmb_profile"]=="custom"?" · "+Catalog.Keys["console"].Label(cfg["console"]):""))).ToArray();
        if(U6Lmb && s.Key=="resolution" && cfg["lmb_profile"] is "PS5 Pro" or "Default")
            return values.Select(v=>new Choice(v,v=="default"?T("Monitor native","Monitorauflösung"):s.Label(v))).ToArray();
        return values.Select(v=>new Choice(v,s.Label(v))).ToArray();
    }
    int Current(Row row)=>Array.FindIndex(row.Options,c=>c.Value==cfg[row.Setting.Key] &&
        c.Native==(row.Setting.Key=="upscaler" && NativeQuick) &&
        (c.Mode==null || c.Mode==cfg["upscaler_mode"]));
    void Apply(Row row,int index) {
        var option=row.Options[index];
        if(option.Native) {
            cfg["scaling_mode"]="1/1";
            cfg["frame_generation"]="off";
        } else if(!advanced && row.Setting.Key=="upscaler" && option.Value=="off" && NativeQuick) {
            cfg["scaling_mode"]="default";
        }
        try { cfg[row.Setting.Key]=option.Value; }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or KeyNotFoundException) { Error(ex);return; }
        if(row.Setting.Key=="frame_generator" && cfg.IsLmb && option.Value!="default" && cfg["frame_generation"]=="off")
            cfg["frame_generation"]="2x";
        if(row.Setting.Key=="frame_generator" && cfg.IsLmb && option.Value=="u6-hybrid") {
            cfg["upscaler"]=cfg["ray_tracing"]=="off"?"dlss":"dlss-rr";
            if(cfg["upscaler_mode"]=="default")cfg["upscaler_mode"]="quality";
        }
        if(option.Mode!=null)cfg["upscaler_mode"]=option.Mode;
        if(ReloadButton.Visibility!=Visibility.Visible)Dismiss(this,new RoutedEventArgs());
        if(row.Setting.Key is "engine" or "lmb_profile" or "lmb_official_profile" || (advanced && row.Setting.Key=="console")) {
            if(!advanced && row.Setting.Key=="engine")selected=Quick.Length-1;
            RedrawHere();
            rows[selected].Field.Focus();
        } else Refresh();
    }
    void SizeRow(Row row) {
        row.Box.Height=rowHeight;
        row.Surface.Height=row.Field.Height=row.Previous.Height=row.Next.Height=rowHeight;
        if(row.Section!=null)row.Section.Height=rowHeight;
    }

    static bool UsesScale(string key)=>key is "sensitivity" or "exposure" or "gamma" or "paper_white"
        or "panel_scale" or "panel_opacity" or "hud_scale" or "object_detail_distance" or "grass_lod"
        or "texture_distance_all" or "tex_lod_scale_buildings" or "tex_lod_scale_objects" or "tex_lod_scale_hd"
        or "tex_lod_scale_lod" or "tex_lod_scale_slod1" or "tex_lod_scale_slod2" or "tex_lod_scale_slod3" or "tex_lod_scale_slod4"
        or "small_cull_threshold" or "upscaler_sharpening" or "texture_bias" or "manual_mip_bias"
        or "motion_blur_scale" or "motion_blur_limit" or "crowd_density" or "traffic_density"
        or "vehicle_lod_bias" or "vehicle_hd_count" or "texture_upgrades_a_frame" or "stream_budget" or "card_budget";

    void AddRow(Setting s) {
        if(cfg.IsLmb && s.Key=="perf_overlay")
            s=s with {NameText="U6 stats · F1|U6-Statistik · F1"};
        int i=rows.Count;
        var options=OptionsFor(s);
        Grid? section=null;
        if(advanced && !Finding && (i==0 || rows[^1].Setting.Section!=s.Section)){
            var title=new TextBlock{Text=s.Section,Style=(Style)FindResource("Heading"),FontSize=30,
                Padding=new Thickness(0,0,0,0),VerticalAlignment=VerticalAlignment.Center};
            section=new Grid{Height=rowHeight};
            section.Children.Add(title);
            Rows.Children.Add(section);
        }
        var surface=new Border{Background=Brushes.Transparent,BorderThickness=new Thickness(3,0,0,0)};
        var divider=new Border{Height=1.3,VerticalAlignment=VerticalAlignment.Bottom};
        var box=new Grid{Background=Brushes.Transparent};
        box.Children.Add(surface);box.Children.Add(divider);
        var field=ActionButton(s.Name,()=>OpenChoices(i));
        field.Padding=new Thickness(13,0,14,0);
        field.FontWeight=FontWeights.Normal;
        field.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        var label=new TextBlock{Text=s.Name,FontSize=21,VerticalAlignment=VerticalAlignment.Center,
            Margin=new Thickness(0,0,12,0),TextTrimming=TextTrimming.CharacterEllipsis};
        var value=new TextBlock{FontSize=21,MaxWidth=304,VerticalAlignment=VerticalAlignment.Center,
            TextAlignment=TextAlignment.Right,TextTrimming=TextTrimming.CharacterEllipsis};
        Grid.SetColumn(value,1);
        grid.Children.Add(label);grid.Children.Add(value);
        field.Content=grid;
        field.GotKeyboardFocus+=(_,_)=>{ ClearEngineInfo(); Select(i); };
        var back=Arrow(i,-1,s.Name);var forward=Arrow(i,1,s.Name);
        box.Children.Add(field);box.Children.Add(back);box.Children.Add(forward);
        Slider? slider=null;
        if(UsesScale(s.Key) && options.Length>1){
            back.Visibility=forward.Visibility=Visibility.Collapsed;
            value.Width=98;
            value.TextAlignment=TextAlignment.Center;
            value.Margin=new Thickness(160,0,0,0);
            slider=new Slider{Style=(Style)FindResource("SettingScale"),Maximum=options.Length-1,
                Width=150,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,0,113,0)};
            AutomationProperties.SetName(slider,s.Name);
            box.Children.Add(slider);
        } else if(options.Length<2)back.Visibility=forward.Visibility=Visibility.Collapsed;
        else value.Margin=new Thickness(0,0,77,0);
        box.MouseMove+=(_,_)=>{if(!Picker.IsOpen && !Flyout.IsOpen){ ClearEngineInfo(); Select(i); }};
        var row=new Row(s,options,box,surface,divider,field,label,value,back,forward,slider,section);
        if(slider!=null)slider.ValueChanged+=(_,e)=>{
            int index=(int)Math.Round(e.NewValue);
            if(Current(row)==index || !field.IsEnabled)return;
            Select(i);
            Apply(row,index);
        };
        SizeRow(row);
        rows.Add(row);
        Rows.Children.Add(box);
    }
    Button Arrow(int index,int direction,string name) {
        var b=ActionButton(name+(direction==1?T(" increase"," erhöhen"):T(" decrease"," verringern")),()=>Step(index,direction));
        b.Style=(Style)FindResource("Icon");b.Width=32;b.FontSize=16;
        b.HorizontalAlignment=HorizontalAlignment.Right;
        b.Margin=new Thickness(0,0,direction==1?9:41,0);
        var chevron=new System.Windows.Shapes.Path{
            Data=Geometry.Parse(direction==1?"M1 1 L7 8 L1 15":"M7 1 L1 8 L7 15"),
            StrokeThickness=2,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round
        };
        chevron.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,new System.Windows.Data.Binding("Foreground"){Source=b});
        b.Content=chevron;
        b.Focusable=false;
        return b;
    }

    void Select(int index) {
        if(index==selected || index<0 || index>=rows.Count)return;
        selected=index;
        UpdateHighlight();
    }

    void UpdateHighlight() {
        for(int i=0;i<rows.Count;i++) {
            var r=rows[i];
            bool on=i==selected;
            r.Surface.Background=on?ColorOf("Selection"):Brushes.Transparent;
            r.Surface.BorderBrush=on?ColorOf("RowAccent"):Brushes.Transparent;
            r.Field.Foreground=on?ColorOf("SelectionInk"):ColorOf("White");
            r.Next.Foreground=r.Previous.Foreground=r.Field.Foreground;
            r.Next.Opacity=r.Previous.Opacity=on?1:.56;
            r.Value.FontSize=r.Value.Text.Length>22?17:r.Value.Text.Length>16?19:21;
            r.Line.Background=i==rows.Count-1 || on || i==selected-1 || rows[i+1].Section!=null?Brushes.Transparent:ColorOf("Separator");
        }
        Position.Text=rows.Count>0?$"{selected+1}   /   {rows.Count}":"";
        ShowInfo();
        SyncHint();
        Hint.Text=infoEngine!=null && !advanced?P(infoEngine.Summary??""):rows.Count==0?T("Press Esc to return to the last category.","Mit Esc zur letzten Kategorie zurückkehren."):Help(rows[selected].Setting);
    }

    void Step(int index,int direction) {
        if(index<0 || index>=rows.Count)return;
        var r=rows[index];
        Select(index);
        if(!r.Field.IsEnabled)return;
        int count=r.Options.Length;
        int next=(Current(r)+direction+count)%count;
        // Cycling the upscaler must never turn off generated frames as a side effect.
        if(r.Options[next].Native)next=(next+direction+count)%count;
        Apply(r,next);
    }

    void OpenChoices(int index) {
        Select(index);
        var r=rows[index];
        if(!r.Field.IsEnabled)return;
        Choices.ItemsSource=r.Options.Select(o=>o.Label).ToArray();
        Choices.SelectedIndex=Current(r);
        AutomationProperties.SetName(Choices,r.Setting.Name);
        Picker.PlacementTarget=r.Value;
        ChoiceTitle.Text=r.Setting.Name;
        Picker.HorizontalOffset=-8;
        Choices.MaxHeight=Math.Min(312,Math.Max(117,Layout.ActualHeight*.45/UiScale.ScaleY));
        Picker.IsOpen=true;
    }
    void Choose(int index) {
        if(index<0 || rows.Count==0)return;
        var r=rows[selected];
        if(index>=r.Options.Length || !r.Field.IsEnabled)return;
        Picker.IsOpen=false;
        Apply(r,index);
        rows[selected].Field.Focus();
    }
    void ChooseClick(object sender,MouseButtonEventArgs e) {
        if(ItemsControl.ContainerFromElement(Choices,e.OriginalSource as DependencyObject) is ListBoxItem item){
            Choose(Choices.ItemContainerGenerator.IndexFromContainer(item));e.Handled=true;
        }
    }
    void ChooseKey(object sender,KeyEventArgs e) {
        if(e.Key==Key.Escape)Picker.IsOpen=false;
        else if(e.Key is Key.Enter or Key.Space)Choose(Choices.SelectedIndex);
        else return;
        e.Handled=true;
    }

    string Help(Setting s) {
        var text=s.Help;
        if(s.Key=="sensitivity")return T("Adjust how quickly the camera turns when you move the mouse.","Bestimmt, wie schnell sich die Kamera bei einer Mausbewegung dreht.");
        if(s.Key=="invert_y")return T("Reverse the vertical camera direction.","Kehrt die vertikale Kamerabewegung um.");
        if(s.Key=="ray_tracing")return cfg[s.Key] switch {
            "off"=>T("U6 skips ray queries and building ray tracing structures. Some areas may look dark. Restart the game to apply.","U6 deaktiviert Strahlenabfragen und den Aufbau der RT-Strukturen. Manche Bereiche können dunkel wirken. Gilt ab dem nächsten Spielstart."),
            "on"=>T("Ray tracing is on. Adjust individual shadows under Graphics or choose a quality level here.","Raytracing ist an. Passe einzelne Schatten unter Grafik an oder wähle hier eine Qualitätsstufe."),
            _=>T("Sets structure quality, sun and local shadows. Moving shadows start at Medium and distant shadows at High.","Regelt Strukturen, Sonnenlicht und lokale Schatten. Bewegliche Schatten sind ab Mittel aktiv, entfernte ab Hoch.")
        };
        if(s.Key=="graphics_preset") text=cfg[s.Key] switch {
            "balanced"=>T("Lowers fog and shadows, among others.","Reduziert unter anderem Nebel und Schatten."),
            "performance"=>T("Also lowers view distance and further detail.","Reduziert zusätzlich Sichtweite und weitere Details."),
            "auto"=>T("The engine picks the quality by the GPU.","Die Engine wählt die Qualität anhand der GPU."),
            _=>T("Original console quality without automatic reduction.","Originale Konsolenqualität ohne automatische Reduktion.")
        };
        if(s.Key=="resolution"){
            string res=cfg[s.Key];
            if(res=="default" && U6Lmb && cfg["lmb_profile"] is "PS5 Pro" or "Default")text=T("Use the native resolution of your monitor.","Nutzt die native Auflösung deines Monitors.");
            else if(res=="default")text=T("The resolution follows the selected console profile.","Die Auflösung folgt dem ausgewählten Konsolenprofil.");
            else if(cfg["upscaler"]!="off" && cfg["upscaler_mode"]!="default"){
                // Match dlss::render_size, including the f32 setting and grid cap.
                double scale=cfg["upscaler_mode"] switch { "native"=>1f, "ultra quality"=>.77f, "quality"=>2f/3, "balanced"=>.58f,"performance"=>.5f,_=>1f/3 };
                int Side(int output)=>Math.Clamp((int)Math.Floor(output*scale/16+.5),1,output/16)*16;
                string dims=string.Join(" × ",res.Split('x').Select(v=>Side(int.Parse(v))));
                text=T("Internal render size approx. ","Interne Zielgröße ca. ")+$"{dims}   ·   {Catalog.Keys["upscaler_mode"].Label(cfg["upscaler_mode"])}";
            }
        }
        if(s.Key=="upscaler" && !advanced)text=cfg["upscaler"] switch {
            "off" when NativeQuick=>T("Requests 1:1 game scaling without upscaling or frame generation.","Fordert Spielskalierung 1:1 ohne Upscaling und ohne Zwischenbilder an."),
            "off"=>T("Uses game scaling. Choose Native 1:1 in the list for full resolution.","Nutzt die Spielskalierung. Für volle Auflösung in der Liste Nativ 1:1 wählen."),
            "default"=>T("The engine picks the right upscaler automatically.","Die Engine wählt das passende Upscaling automatisch."),
            _=>T("Pick the quality level directly in the list.","Wähle die Qualitätsstufe direkt in der Liste.")
        };
        if(s.Key is "upscaler" or "frame_generation" && cfg["upscaler"]=="off" && cfg["frame_generation"]!="off")
            text=T("Frame generation requires upscaling.","Für Frame Generation muss Upscaling aktiviert sein.");
        if(cfg.IsLmb && s.Key=="engine")return T("F1 · U6 overlay     F2 · Graphics     F10 · Quick panel","F1 · U6-Overlay     F2 · Grafik     F10 · Schnellmenü");
        if(cfg.IsLmb && s.Key=="audio_fast")return T("Use the U6 audio decoder for faster XMA sample conversion.","Nutzt die U6-Optimierung zur schnelleren Umwandlung von XMA-Audiosamples.");
        if(cfg.IsLmb && s.Key=="perf_overlay")return T("F1 cycles the U6 overlay (compact, detailed, off).","F1 wechselt das U6-Overlay (klein, detailliert, aus).");
        if(s.File==Source.Extra) text=(text==""?s.Section:text)+T("   ·   Experimental game option","   ·   Experimentelle Spieloption");
        if(cfg.IsLmb && s.Key=="frame_generator" && cfg[s.Key]=="u6-hybrid")
            return cfg["auto_fsr"]=="1"
                ?T("U6 Skodar uses FSR at 2×, MVFG above. F1 shows the active generator.","U6 Skodar nutzt FSR bei 2×, darüber MVFG. F1 zeigt das aktive Verfahren.")
                :T("U6 Skodar uses MVFG. With unlimited FPS it adapts to the display at startup.","U6 Skodar nutzt MVFG. Bei unbegrenzten FPS richtet es sich ab Spielstart nach dem Monitor.");
        if(cfg.IsLmb && s.Key=="frame_generator" && cfg["fg_fallback"]=="1" && cfg[s.Key] is "skodar" or "dlss") {
            string backup=cfg.CompatibleGenerator.ToUpperInvariant();
            return T($"Requires DLSS Frame Generation. If unavailable, U6 tries {backup}. F1 shows the active method.",
                $"Benötigt DLSS Frame Generation. Falls sie fehlt, versucht U6 {backup}. F1 zeigt das aktive Verfahren.");
        }
        if(cfg.IsLmb && s.Key=="frame_generator")return cfg[s.Key]=="skodar"
            ?T("Skodar uses NVIDIA Streamline at startup. GPU and driver support are required. F1 shows the active generator.","Skodar nutzt NVIDIA Streamline beim Start. GPU und Treiber müssen es unterstützen. F1 zeigt das aktive Verfahren.")
            :T("Selecting a method while frame generation is off enables 2×. F1 shows the active method.","Bei ausgeschalteter Frame Generation aktiviert die Wahl eines Verfahrens 2×. F1 zeigt das aktive Verfahren.");
        if(s.Key=="frame_generator" && !Enabled(s))text=T("Turn on generated frames first.","Zum Auswählen zuerst Zwischenbilder aktivieren.");
        if(s.Key=="paper_white" && !Enabled(s))text=T("Turn on HDR10 first.","Zum Einstellen zuerst HDR10 aktivieren.");
        if(!Enabled(s) && text=="")text=T("Turn on the related feature first.","Aktiviere zuerst die zugehörige Funktion.");
        return text.Length==0?s.Section:text;
    }

    bool Enabled(Setting s)=>s.Key switch {
        _ when Configuration.IsRayDetail(s.Key)=>cfg["ray_tracing"]!="off",
        "paper_white"=>cfg["hdr"]=="1",
        "upscaler_mode" or "upscaler_sharpening"=>cfg["upscaler"]!="off",
        "dlss_preset"=>cfg["upscaler"] is "dlss" or "dlss-rr" or "default",
        "frame_generator"=>cfg.IsLmb || cfg["frame_generation"]!="off",
        "motion_blur_scale" or "motion_blur_limit"=>cfg["motion_blur"]!="off",
        "ds_trigger_strength"=>cfg["ds_triggers"]!="0",
        _=>true
    };

    void Refresh() {
        FollowLanguage();
        foreach(var r in rows) {
            var s=r.Setting;
            string label=r.Options[Current(r)].Label;
            if(advanced && s.Key=="upscaler" && cfg[s.Key] is "dlss" or "dlss-rr" or "fsr" && cfg["upscaler_mode"]!="default")
                label+=" · "+Catalog.Keys["upscaler_mode"].Label(cfg["upscaler_mode"]);
            r.Value.Text=label;
            if(r.Scale is {} slider){
                slider.IsEnabled=Enabled(s);
                slider.Value=Current(r);
                AutomationProperties.SetItemStatus(slider,label);
            }
            bool changed=cfg.Changed(s) || (!advanced && s.Key=="upscaler" &&
                (cfg.Changed(Catalog.Keys["upscaler_mode"]) || cfg.Changed(Catalog.Keys["scaling_mode"])));
            r.Name.Text=s.Name+(changed?"  •":"");
            r.Field.ToolTip=s.Name+"   ·   "+label;
            ToolTipService.SetInitialShowDelay(r.Field,1300);
            r.Field.IsEnabled=r.Next.IsEnabled=r.Previous.IsEnabled=Enabled(s);
            AutomationProperties.SetName(r.Field,s.Name+" · "+label);
            AutomationProperties.SetHelpText(r.Field,Help(s));
        }
        UpdateHighlight();
        CheckWarmupNeed();
        SyncWarmup();
        Play.IsEnabled=loaded && !running && !prelaunchWarmup && cfg.Problem()==null;
        PlayText.Text=running?T("Game running","Spiel läuft"):prelaunchWarmup?T("Warming up …","Vorwärmen …"):T("Play","Spiel starten");
        if(!running)SyncPlay();
        AutomationProperties.SetName(Play,PlayText.Text);
        UndoButton.IsEnabled=cfg.Count>0;
        SaveButton.IsEnabled=cfg.Count>0 && !running && !prelaunchWarmup;
        ToolTipService.SetShowOnDisabled(SaveButton,true);
        SaveButton.ToolTip=running
            ?T("These changes are ready to apply after you quit the game.","Du kannst die Änderungen nach Spielende übernehmen.")
            :T("Save changes · Ctrl + S","Änderungen speichern · Strg + S");
        // Reserve the action group's width even when a draft is cleared during a
        // resize or when Online returns. The Play target stays at the same edge.
        SaveButton.Visibility=UndoButton.Visibility=cfg.Count>0?Visibility.Visible:Visibility.Hidden;
    }
}
