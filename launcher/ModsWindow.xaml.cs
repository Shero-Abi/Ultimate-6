using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Coast.Loc;

namespace Coast;

// Signed recipes and live GitHub releases share the same installer and library.
internal partial class ModsWindow : UserControl
{
    readonly Configuration? cfg;
    ModEntry[] catalog;
    // Only the launcher's own list follows the online service; a list handed in (checks) stays as given.
    readonly bool online;
    readonly ModSource source;
    readonly ModInstaller? installer;
    readonly Func<bool> gameRunning;
    readonly Dictionary<string,ModInfo> infos=[];
    readonly Dictionary<string,string> failures=[];
    readonly Dictionary<string,BitmapSource> pictures=[];
    readonly HashSet<string> busy=[];
    readonly Dictionary<string,string> progress=[];
    readonly CancellationTokenSource lifetime=new();
    ModEntry? detail;
    readonly string? localMods;
    readonly string library;
    bool installedView, loading;
    HeaderLayout masthead=HeaderLayout.Fallback;
    internal HeaderLayout Masthead {
        get=>masthead;
        set{ if(value==masthead)return; masthead=value; LayoutMods(); }
    }

    internal ModsWindow(Configuration? config,ModEntry[]? entries=null,ModSource? mods=null,string? data=null,Func<bool>? running=null,string? localMods=null)
    {
        cfg=config;
        online=entries==null;
        catalog=(entries??LoadCatalog()).Where(e=>e.Valid).ToArray();
        string folder=data??cfg?.ModRoot??throw new ArgumentNullException(nameof(data));
        library=folder;
        source=mods??new ModSource(Path.Combine(folder,"cache"));
        gameRunning=running??(()=>false);
        this.localMods=localMods??cfg?.LocalMods;
        if(cfg!=null)installer=new ModInstaller(Path.GetDirectoryName(Path.GetDirectoryName(cfg.Engine)!)!,folder,this.localMods!,gameRunning);
        InitializeComponent();
        Pages.SizeChanged+=(_,_)=>LayoutMods();
        Search.TextChanged+=(_,_)=>SearchHint.Visibility=Search.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        ApplyTexts();
        ShowView(false);
        _=Load(false);
    }

    // The signed list from the online service (last verified copy), else the one built into this version.
    internal static ModEntry[] LoadCatalog()=>Trusted(CatalogFeed.Cached("mods")?.Payload)??Embedded();
    internal static ModEntry[] Embedded()
    {
        using var stream=typeof(ModsWindow).Assembly.GetManifestResourceStream("U6.Mods.catalog.json");
        if(stream==null)return [];
        using var buffer=new MemoryStream();
        stream.CopyTo(buffer);
        return Trusted(buffer.ToArray())??throw new InvalidDataException("Invalid embedded mod catalog");
    }
    // A list from the service is used only when every entry is valid and no repository repeats.
    internal static ModEntry[]? Trusted(byte[]? payload)
    {
        if(payload==null)return null;
        try{
            // The object envelope prevents older clients from executing recipes without their dependencies.
            using var doc=JsonDocument.Parse(payload);
            if(doc.RootElement.GetProperty("schema").GetInt32()!=2)return null;
            var list=doc.RootElement.GetProperty("entries").Deserialize<ModEntry[]>(new JsonSerializerOptions{PropertyNameCaseInsensitive=true});
            if(list is not {Length:>0 and <=200} || list.Any(m=>m?.Requires is {} id && !list.Any(d=>d.Repo==id && d.Requires==null)) || !list.All(m=>m!=null && m.Valid) ||
               list.Select(m=>m.Repo.ToUpperInvariant()).Distinct().Count()!=list.Length)return null;
            return list;
        }catch(Exception ex) when(ex is not OutOfMemoryException){ return null; }
    }

    internal IReadOnlyList<ModEntry> Catalog=>catalog;
    internal ModInstaller? Installer=>installer;
    internal int Pictures=>pictures.Count;
    internal Task Loading{ get; private set; }=Task.CompletedTask;
    internal ModInfo? Info(ModEntry mod)=>infos.GetValueOrDefault(mod.Repo);

    // Reads every repository; the cache keeps the page usable offline.
    internal Task Load(bool refresh)
    {
        Loading=LoadAll(refresh);
        return Loading;
    }
    async Task LoadAll(bool refresh)
    {
        loading=true;
        FillLibrary();
        if(online && await CatalogFeed.Refresh("mods",p=>Trusted(p)!=null,lifetime.Token) is {} signed && Trusted(signed) is {} list){
            if(!Installing){
                catalog=list;
                if(detail!=null){
                    detail=list.FirstOrDefault(m=>m.Repo==detail.Repo);
                    if(detail==null)ShowView(false);
                }
                FillLibrary();
            }
        }
        foreach(var mod in catalog.OrderByDescending(m=>m.Package!=null).ToArray()){
            try{
                infos[mod.Repo]=await source.Describe(mod,refresh,lifetime.Token);
                failures.Remove(mod.Repo);
            }catch(Exception e) when(e is not OperationCanceledException || !lifetime.IsCancellationRequested){
                failures[mod.Repo]=e.Message;
            }
            FillLibrary();
            if(detail==mod)ShowDetail(mod);
            _=LoadPicture(mod);
        }
        loading=false;
        FillLibrary();
    }

    async Task LoadPicture(ModEntry mod)
    {
        if(pictures.ContainsKey(mod.Repo) || Info(mod) is not {} info)return;
        var uri=mod.Package?.Image is {} imageUrl?new Uri(imageUrl):ModMarkdown.Picture(info.Readme,mod.Repo,info.Branch);
        if(uri==null)return;
        try{
            var bytes=await source.Image(uri,lifetime.Token);
            var image=new BitmapImage();
            image.BeginInit();
            image.CacheOption=BitmapCacheOption.OnLoad;
            image.CreateOptions=BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth=840;
            image.StreamSource=new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            pictures[mod.Repo]=image;
            FillLibrary();
            if(detail==mod)ShowDetail(mod);
        }catch(Exception e) when(e is not OperationCanceledException){ /* The page works without the picture. */ }
    }

    // Folders the engine loads .dll and .asi plugins from (apps/larp/src/mods.rs, plan_installed_mods).
    internal string[] Folders {
        get {
            var list=new List<string>();
            if(cfg!=null){
                string bin=Path.GetDirectoryName(cfg.Engine)!;
                list.Add(Path.Combine(Path.GetDirectoryName(bin)!,"mods"));
                list.Add(Path.Combine(bin,"mods"));
            }
            if(localMods!=null)list.Add(localMods);
            return list.ToArray();
        }
    }

    internal static IEnumerable<FileInfo> Plugins(IEnumerable<string> folders)
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var folder in folders){
            FileInfo[] files;
            try{ files=new DirectoryInfo(folder).Exists?new DirectoryInfo(folder).GetFiles():[]; }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){ continue; }
            foreach(var file in files.OrderBy(f=>f.Name,StringComparer.OrdinalIgnoreCase))
                if(file.Extension.Equals(".dll",StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".asi",StringComparison.OrdinalIgnoreCase))
                    if(seen.Add(file.Name))yield return file;
        }
    }

    internal void ApplyTexts()
    {
        PageTitle.Text=T("Mods","Mods");
        LibraryTab.Content=T("Library","Bibliothek");
        InstalledTab.Content=T("Installed","Installiert");
        LibraryTitle.Text=T("Mod library","Mod-Bibliothek");
        SearchHint.Text=T("Search mods","Mods suchen");
        ReloadLibrary.ToolTip=T("Refresh catalog","Katalog aktualisieren");
        AutomationProperties.SetName(ReloadLibrary,(string)ReloadLibrary.ToolTip);
        SourceNote.Text=T("Signed catalog · SHA-256 verification","Signierter Katalog · SHA-256-Prüfung");
        LibraryEmptyTitle.Text=T("No mods in the library yet","Noch keine Mods in der Bibliothek");
        LibraryEmptyText.Text=T("Mods appear here with their description, creator and version.",
            "Mods erscheinen hier mit Beschreibung, Creator und Version.");
        BackToLibrary.Content="\u2190  "+T("Library","Bibliothek");
        foreach(var m in catalog)
            if(m.Package is {} p && Info(m) is {} i)infos[m.Repo]=i with{Description=T(p.Description,p.German)};
        InstalledTitle.Text=T("Installed mods","Installierte Mods");
        OpenFolder.Content=T("Open folder","Ordner öffnen");
        Refresh.ToolTip=T("Refresh","Aktualisieren");
        AutomationProperties.SetName(Refresh,(string)Refresh.ToolTip);
        AutomationProperties.SetName(Search,SearchHint.Text);
        InstalledNote.Text=T("Ultimate 6 loads .dll and .asi plugins from these folders when the game starts:",
            "Ultimate 6 lädt .dll- und .asi-Plugins aus diesen Ordnern beim Spielstart:")+"\n"+string.Join("\n",Folders);
        InstalledEmptyTitle.Text=T("No mods installed","Keine Mods installiert");
        InstalledEmptyText.Text=T("Install a mod from the library, or place a .dll or .asi plugin in the mods folder.",
            "Installiere eine Mod aus der Bibliothek oder lege ein .dll- oder .asi-Plugin in den Ordner mods.");
        FillLibrary();
        FillInstalled();
        if(detail!=null)ShowDetail(detail);
    }

    void ShowLibrary(object sender,RoutedEventArgs e){ detail=null; ShowView(false); }
    void ShowInstalled(object sender,RoutedEventArgs e){ detail=null; ShowView(true); }
    void ShowView(bool installed)
    {
        installedView=installed;
        LibraryView.Visibility=!installed && detail==null?Visibility.Visible:Visibility.Collapsed;
        DetailView.Visibility=!installed && detail!=null?Visibility.Visible:Visibility.Collapsed;
        InstalledView.Visibility=installed?Visibility.Visible:Visibility.Collapsed;
        LibraryTab.Tag=installed?"inactive":"active";
        InstalledTab.Tag=installed?"active":"inactive";
        AutomationProperties.SetItemStatus(LibraryTab,installed?"":T("Active","Aktiv"));
        AutomationProperties.SetItemStatus(InstalledTab,installed?T("Active","Aktiv"):"");
        if(installed)FillInstalled();
    }
    internal bool Installing=>busy.Count!=0;
    internal bool InstalledVisible=>installedView;
    internal bool DetailVisible=>DetailView.Visibility==Visibility.Visible;

    void SearchChanged(object sender,TextChangedEventArgs e)=>FillLibrary();
    void ReloadClick(object sender,RoutedEventArgs e){ if(!loading)_=Load(true); }

    internal ModEntry[] Matches {
        get {
            string query=Search.Text.Trim();
            return catalog.Where(m=>query.Length==0 ||
                $"{m.Title} {m.Repo} {m.Category} {Translate(m.Category??"")} {Info(m)?.Description} {Info(m)?.Creator}".Contains(query,StringComparison.CurrentCultureIgnoreCase)).ToArray();
        }
    }

    ModRecord? Record(ModEntry mod)=>installer?.Load().GetValueOrDefault(mod.Repo);

    // Label, style and availability of the install button, and one short line about its state.
    internal (string Label,bool Primary,bool Enabled,string Status) State(ModEntry mod,Dictionary<string,ModRecord>? records=null)
    {
        records??=installer?.Load()??[];
        var info=Info(mod);
        if(busy.Contains(mod.Repo))return (T("Installing…","Installiere…"),true,false,progress.GetValueOrDefault(mod.Repo)??"");
        if(busy.Count!=0)return (T("Please wait","Bitte warten"),false,false,"");
        var record=records.GetValueOrDefault(mod.Repo);
        var asset=info!=null?ModInstaller.Pick(mod,info):null;
        if(record!=null){
            if(info?.Tag is {} tag && asset!=null && tag!=record.Tag)
                return (T("Update","Aktualisieren"),true,installer!=null,record.Tag+"  \u2192  "+tag);
            return (T("Remove","Entfernen"),false,installer!=null,T("Installed","Installiert")+"  ·  "+record.Tag);
        }
        if(info==null)return (T("Install","Installieren"),true,false,failures.ContainsKey(mod.Repo)?T("GitHub not reachable","GitHub nicht erreichbar"):T("Loading…","Lädt…"));
        if(asset==null)return (T("Install","Installieren"),true,false,T("No Windows download","Kein Windows-Download"));
        var dep=Dependency(mod,records);
        if(installer?.Blocked(dep??mod,records) is {} conflict)return (T("Conflict","Konflikt"),false,false,conflict);
        return (T("Install","Installieren"),true,installer!=null,dep==null?Size(asset.Size):"+ "+dep.Title+"  ·  "+Size(asset.Size));
    }

    ModEntry? Dependency(ModEntry mod,Dictionary<string,ModRecord> records)=>mod.Requires is {} id && !records.ContainsKey(id)
        ?catalog.Single(m=>m.Repo==id):null;

    string CheckLabel(ModEntry mod)=>mod.Package==null?T("SHA-256 from the release","SHA-256 aus dem Release")
        :T("SHA-256 from signed catalog","SHA-256 aus signiertem Katalog");

    string Notice(ModEntry mod){
        if(mod.Tool)return T("Portable third-party app. Open its folder under Installed for setup.","Portable Fremdsoftware. Öffne zur Einrichtung den Ordner unter Installiert.");
        if(mod.Copy.Any(r=>r.To.StartsWith("bin/") || r.To.StartsWith("mods/")))
            return T("SixM is locked while the loader is installed.","SixM bleibt gesperrt, solange der Loader installiert ist.");
        return T("Single player only","Nur Einzelspieler");
    }

    void FillLibrary()
    {
        var shown=Matches;
        Cards.Children.Clear();
        var records=installer?.Load()??[];
        foreach(var mod in shown)Cards.Children.Add(Card(mod,records));
        LibraryCount.Text=T("Available","Verfügbar")+" · "+shown.Length;
        LibraryEmpty.Visibility=catalog.Length==0?Visibility.Visible:Visibility.Collapsed;
        LibraryScroll.Visibility=catalog.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    // Pictures are centred: photos and banners fill the frame, logos with transparency fit inside it.
    FrameworkElement Thumb(ModEntry mod,double width,double height)
    {
        var frame=new Border{Width=width,Height=height,ClipToBounds=true,BorderThickness=new Thickness(1),
            BorderBrush=new SolidColorBrush(Color.FromArgb(0x30,255,255,255)),SnapsToDevicePixels=true};
        if(pictures.TryGetValue(mod.Repo,out var picture)){
            bool logo=picture.Format==PixelFormats.Bgra32 || picture.Format==PixelFormats.Pbgra32;
            var brush=new ImageBrush(picture){Stretch=logo?Stretch.Uniform:Stretch.UniformToFill,AlignmentX=AlignmentX.Center,AlignmentY=AlignmentY.Center};
            brush.Freeze();
            frame.Background=new SolidColorBrush(Color.FromArgb(0x55,0x0A,0x06,0x12));
            frame.Child=new Border{Background=brush,Margin=logo?new Thickness(5):new Thickness(0)};
            return frame;
        }
        frame.Background=(Brush)FindResource("HeroSky");
        frame.Child=new TextBlock{Text=mod.Title[..1],Style=(Style)FindResource("Heading"),FontSize=height*.62,
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        return frame;
    }

    internal readonly Dictionary<string,Button> InstallButtons=[];
    internal readonly Dictionary<string,Button> EntryButtons=[];

    FrameworkElement Card(ModEntry mod,Dictionary<string,ModRecord> records)
    {
        var info=Info(mod);
        var state=State(mod,records);
        var install=new Button{Content=state.Label,Style=(Style)FindResource(state.Primary?"Primary":"Action"),Width=164,
            IsEnabled=state.Enabled,Tag=mod};
        install.Click+=InstallClick;
        AutomationProperties.SetName(install,state.Label+" · "+mod.Title);
        var status=new TextBlock{Text=state.Status,ToolTip=state.Status,FontSize=13,Margin=new Thickness(0,7,0,0),TextAlignment=TextAlignment.Center,
            Width=164,TextTrimming=TextTrimming.CharacterEllipsis};
        status.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        var side=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(20,0,0,0)};
        side.Children.Add(install);side.Children.Add(status);
        DockPanel.SetDock(side,Dock.Right);

        var thumb=Thumb(mod,128,72);
        thumb.Margin=new Thickness(0,0,20,0);
        thumb.VerticalAlignment=VerticalAlignment.Center;
        DockPanel.SetDock(thumb,Dock.Left);

        var text=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        text.Children.Add(new TextBlock{Text=mod.Title,Style=(Style)FindResource("Heading"),FontSize=27,TextTrimming=TextTrimming.CharacterEllipsis});
        var meta=new TextBlock{FontSize=14,Margin=new Thickness(0,0,0,5),TextTrimming=TextTrimming.CharacterEllipsis,
            Text=string.Join("   ·   ",new[]{Translate(mod.Category??""),T("by ","von ")+(info?.Creator??mod.Owner),info?.Tag,info is {Stars:>0}?"\u2605 "+info.Stars:null}
                .Where(s=>!string.IsNullOrWhiteSpace(s)))};
        meta.SetResourceReference(TextBlock.ForegroundProperty,"Pink");
        text.Children.Add(meta);
        var summary=new TextBlock{FontSize=15,TextWrapping=TextWrapping.Wrap,MaxHeight=44,TextTrimming=TextTrimming.WordEllipsis,LineHeight=22,
            LineStackingStrategy=LineStackingStrategy.BlockLineHeight,
            Text=info?.Description is {Length:>0} d?d:failures.ContainsKey(mod.Repo)?T("GitHub is not reachable right now.",
                "GitHub ist gerade nicht erreichbar."):T("Loading from GitHub…","Lädt von GitHub…")};
        summary.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        text.Children.Add(summary);

        var row=new DockPanel{Margin=new Thickness(14,12,18,12)};
        row.Children.Add(side);row.Children.Add(thumb);row.Children.Add(text);
        var entry=new Button{Content=row,Style=(Style)FindResource("Entry"),Tag=mod,Cursor=System.Windows.Input.Cursors.Hand};
        entry.Click+=(_,_)=>ShowDetail(mod);
        AutomationProperties.SetName(entry,mod.Title+" · "+T("details","Details"));
        InstallButtons[mod.Repo]=install;
        EntryButtons[mod.Repo]=entry;
        return entry;
    }

    static string Size(long bytes)=>bytes>=1048576?$"{bytes/1048576.0:0.0} MB":$"{Math.Max(1,bytes/1024)} KB";

    void BackClick(object sender,RoutedEventArgs e){ detail=null; ShowView(false); FillLibrary(); }

    // One fact: a small Bebas label over its value, divided like the settings rows.
    void Fact(string label,string? value,string? link=null,string? tip=null)
    {
        if(string.IsNullOrWhiteSpace(value))return;
        var cell=new StackPanel{Margin=new Thickness(0,10,0,10)};
        var head=new TextBlock{Text=label,Style=(Style)FindResource("Heading"),FontSize=15};
        head.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        cell.Children.Add(head);
        if(link!=null){
            var b=new Button{Content=value+"  \u2197",Style=(Style)FindResource("Link"),Tag=link,FontSize=16,HorizontalAlignment=HorizontalAlignment.Left,
                Margin=new Thickness(0,2,0,0),ToolTip=tip??link};
            b.Click+=RepoClick;
            AutomationProperties.SetName(b,label+" · "+value);
            cell.Children.Add(b);
        }else cell.Children.Add(new TextBlock{Text=value,FontSize=16,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,2,0,0),ToolTip=tip});
        var line=new Border{Height=1};
        line.SetResourceReference(Border.BackgroundProperty,"Separator");
        if(Facts.Children.Count>1)Facts.Children.Add(line);
        Facts.Children.Add(cell);
    }

    // Short, readable place names instead of full paths; the tooltip keeps the full path.
    string Place(string key)=>key switch{
        "tools"=>T("Separate tools folder","Separater Tools-Ordner"),
        "local"=>T("Ultimate 6 · Single-player mods","Ultimate 6 · Einzelspieler-Mods"),
        "bin"=>T("Beside u6.exe (U6 engine)","Neben u6.exe (U6-Engine)"),
        _=>T("Engine mods folder","Mods-Ordner der Engine")};

    internal void ShowDetail(ModEntry mod)
    {
        detail=mod;
        var info=Info(mod);
        var state=State(mod);
        HeroEyebrow.Text=Translate(mod.Category??"");
        HeroTitle.Text=mod.Title;
        HeroByline.Text=string.Join("   ·   ",new[]{T("by ","von ")+(info?.Creator??mod.Owner),info is {Stars:>0}?"\u2605 "+info.Stars:null}
            .Where(s=>!string.IsNullOrWhiteSpace(s)));
        HeroInstall.Content=state.Label;
        HeroInstall.Style=(Style)FindResource(state.Primary?"Primary":"Action");
        HeroInstall.IsEnabled=state.Enabled;
        HeroInstall.Tag=mod;
        // The size already sits in the stats row; the hero only reports a state worth reading.
        bool plain=state.Primary && Record(mod)==null && !busy.Contains(mod.Repo) && info!=null && ModInstaller.Pick(mod,info)!=null;
        HeroStatus.Text=plain?"":state.Status;
        HeroStatus.Visibility=plain?Visibility.Collapsed:Visibility.Visible;
        HeroGitHub.Content=(mod.Site switch{"gitlab.com"=>"GitLab","git.gtahub.st"=>"GTAHub",_=>"GitHub"})+"  \u2197";
        HeroGitHub.Tag=mod.Page;
        AutomationProperties.SetHelpText(HeroGitHub,mod.Site+"/"+mod.Repo);
        if(pictures.TryGetValue(mod.Repo,out var picture)){ HeroPicture.Source=picture; HeroFrame.Visibility=Visibility.Visible; }
        else { HeroPicture.Source=null; HeroFrame.Visibility=Visibility.Collapsed; }

        // Facts beside the README. The repository link lives only in the hero.
        Facts.Children.Clear();
        var heading=new StackPanel{Margin=new Thickness(0,0,0,4)};
        heading.Children.Add(new TextBlock{Text=T("Details","Details"),Style=(Style)FindResource("Heading"),FontSize=24});
        var rule=new Border{Height=2,Margin=new Thickness(0,5,0,0)};
        rule.SetResourceReference(Border.BackgroundProperty,"Rule");
        heading.Children.Add(rule);
        Facts.Children.Add(heading);
        var asset=info!=null?ModInstaller.Pick(mod,info):null;
        var record=Record(mod);
        Fact(T("Creator","Ersteller"),info?.Creator??mod.Owner,info?.CreatorPage??"https://"+mod.Site+"/"+mod.Owner,T("Creator profile","Profil des Erstellers"));
        Fact(T("Version","Version"),info?.Tag is {} tag?tag+((info.Published??info.Updated) is {} at?"  ·  "+at.LocalDateTime.ToString("d"):""):null);
        Fact(T("Download","Download"),asset!=null?Size(asset.Size):null,null,asset?.Name);
        if(info?.License!=null)Fact(T("License","Lizenz"),info.License);
        if(mod.Requires is {} dep)Fact(T("Requires","Benötigt"),catalog.Single(m=>m.Repo==dep).Title);
        Fact(mod.Tool?T("Setup","Einrichtung"):"Multiplayer",Notice(mod));
        var places=mod.Copy.Select(r=>r.To.Split('/')[0]).Distinct().ToArray();
        Fact(T("Installs into","Installiert nach"),string.Join("\n",places.Select(Place)),null,
            installer!=null?string.Join("\n",places.Select(installer.Base)):null);
        Fact(T("Check","Prüfung"),CheckLabel(mod),null,mod.Package?.Sha256);
        if(record!=null)Fact(T("Installed","Installiert"),record.Tag+"  ·  "+record.Installed.LocalDateTime.ToString("d"));

        ReadmeBody.Children.Clear();
        if(info?.Description is {Length:>0} description)
            ReadmeBody.Children.Add(new TextBlock{Text=description,FontSize=19,TextWrapping=TextWrapping.Wrap,LineHeight=28,
                LineStackingStrategy=LineStackingStrategy.BlockLineHeight,Margin=new Thickness(0,0,0,6)});
        if(mod.Package is {} package){
            void Section(string title,string body){
                ReadmeBody.Children.Add(new TextBlock{Text=title,Style=(Style)FindResource("Heading"),FontSize=23,Margin=new Thickness(0,16,0,4)});
                ReadmeBody.Children.Add(new TextBlock{Text=body,FontSize=16,LineHeight=24,TextWrapping=TextWrapping.Wrap});
            }
            if(mod.Requires is {} requirement){
                var loader=catalog.Single(m=>m.Repo==requirement);
                Section(T("Loader","Loader"),loader.Title+"  ·  "+(Record(loader)!=null?T("Installed","Installiert"):
                    T("Included in the installation after confirmation.","Wird nach Bestätigung mitinstalliert."))+"\n"+Notice(loader));
            }
            Section(T("Package contents","Paketinhalt"),string.Join("\n",mod.Copy.Select(r=>r.From.TrimEnd('/').Split('/').Last()+
                (r.From.EndsWith('/')?"/":"")+(r.Keep?T("   ·   Keep existing settings","   ·   Vorhandene Einstellungen behalten"):""))));
            Section(T("Verified against","Prüfgrundlage"),mod.Asset+"\nSHA-256  ·  "+package.Sha256);
        }
        if(info!=null && info.Readme.Length>0){
            // Skip the README's own title and anything that only repeats the description above.
            var blocks=ModMarkdown.Parse(info.Readme).Where(b=>b.Kind!=ModMarkdown.Kind.Heading1 &&
                !(b.Kind==ModMarkdown.Kind.Paragraph && (b.Text.Replace("*","").Trim().Equals(info.Description.Trim(),StringComparison.OrdinalIgnoreCase) ||
                  b.Text.Replace("*","").Trim().Equals(mod.Title,StringComparison.OrdinalIgnoreCase)))).Take(48);
            foreach(var block in ModMarkdown.Render(blocks,this))ReadmeBody.Children.Add(block);
        }else if(info==null){
            ReadmeBody.Children.Add(new TextBlock{Text=failures.ContainsKey(mod.Repo)?T("GitHub is not reachable right now.","GitHub ist gerade nicht erreichbar."):
                T("Loading from GitHub…","Lädt von GitHub…"),FontSize=16});
        }
        ReadmeScroll.ScrollToTop();
        ShowView(false);
    }

    void RepoClick(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement {Tag:string url} && Uri.TryCreate(url,UriKind.Absolute,out var uri) && ModSource.PackageAddress(uri))Launch(uri.AbsoluteUri);
    }

    async void InstallClick(object sender,RoutedEventArgs e)
    {
        e.Handled=true;
        if(sender is not FrameworkElement {Tag:ModEntry mod} || installer==null || busy.Count!=0)return;
        if(!catalog.Contains(mod)){ShowView(false);FillLibrary();return;}
        if(gameRunning()){
            MessageBox.Show(T("Quit the game before changing mods.","Bitte zuerst das Spiel beenden."),"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Information);
            return;
        }
        var record=Record(mod);
        var info=Info(mod);
        bool update=record!=null && info?.Tag is {} tag && tag!=record.Tag && ModInstaller.Pick(mod,info)!=null &&
            !installedView;
        if(record!=null && !update){
            if(MessageBox.Show(string.Format(T("Remove {0} {1}? Files you changed stay in place.","{0} {1} entfernen? Von dir geänderte Dateien bleiben erhalten."),mod.Title,record.Tag),
                "Ultimate 6",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            try{
                var kept=installer.Uninstall(mod);
                if(kept.Length>0)MessageBox.Show(T("Changed files were kept:","Geänderte Dateien wurden behalten:")+"\n"+string.Join("\n",kept),"Ultimate 6");
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ModException){
                MessageBox.Show(ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
            }
            Refreshed(mod);
            return;
        }
        if(info==null || ModInstaller.Pick(mod,info) is not {} asset)return;
        var dependency=Dependency(mod,installer.Load());
        if(dependency!=null && (Info(dependency) is not {} data || ModInstaller.Pick(dependency,data)==null)){
            MessageBox.Show(T("Reload the catalog to load ","Katalog neu laden für ")+dependency.Title,"Ultimate 6");
            return;
        }
        if(installer.Blocked(dependency??mod,installer.Load()) is {} blocked){
            MessageBox.Show(blocked,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Information);
            return;
        }
        var targets=string.Join("\n",mod.Copy.Concat(dependency?.Copy??[]).Select(r=>r.To.Split('/')[0]).Distinct().Select(installer.Base));
        string question=string.Format(T("Install {0} {1} by {2}?","{0} {1} von {2} installieren?"),mod.Title,info.Tag,info.Creator)+"\n\n"+
            T("Source: ","Quelle: ")+mod.Site+"/"+mod.Repo+"\n"+
            T("File: ","Datei: ")+$"{asset.Name} ({Size(asset.Size)})\n"+
            T("Into: ","Ziel: ")+targets+"\n"+
            CheckLabel(mod)+"\n"+
            (dependency==null?"":T("Also install ","Zusätzlich installieren ")+dependency.Title+" "+Info(dependency)!.Tag+" ("+dependency.Site+"/"+dependency.Repo+")\n")+
            "\n"+Notice(mod)+(mod.Tool?"":"\n"+T("Mods run third-party code in the game. Back up your saves.","Mods führen fremden Code im Spiel aus. Sichere deine Spielstände."));
        if(MessageBox.Show(question,"Ultimate 6",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        busy.Add(mod.Repo);
        ReloadLibrary.IsEnabled=false;
        Refreshed(mod);
        var report=new Progress<string>(step=>{
            if(!busy.Contains(mod.Repo))return;
            progress[mod.Repo]=step switch{
                "checksums"=>T("Reading checksums…","Lese Prüfsummen…"),
                "download"=>T("Downloading…","Lade herunter…"),
                _=>T("Checking and installing…","Prüfe und installiere…")};
            Refreshed(mod);
        });
        try{
            var depInfo=dependency==null?null:Info(dependency);
            await Task.Run(()=>installer.InstallWithDependency(mod,info,dependency,depInfo,source,report,lifetime.Token));
        }catch(Exception ex) when(ex is not OperationCanceledException || !lifetime.IsCancellationRequested){
            MessageBox.Show(T("The mod was not installed.","Die Mod wurde nicht installiert.")+"\n"+ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
        }finally{
            busy.Remove(mod.Repo);
            ReloadLibrary.IsEnabled=true;
            progress.Remove(mod.Repo);
        }
        Refreshed(mod);
    }

    void Refreshed(ModEntry mod)
    {
        FillLibrary();
        if(detail==mod)ShowDetail(mod);
        if(installedView)FillInstalled();
    }

    void FillInstalled()
    {
        InstalledList.Children.Clear();
        var records=installer?.Load()??[];
        var owned=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var mod in catalog){
            if(!records.TryGetValue(mod.Repo,out var record))continue;
            foreach(var f in record.Files)owned.Add(Path.GetFileName(f.Path));
            var remove=new Button{Content=T("Remove","Entfernen"),Style=(Style)FindResource("Action"),Tag=mod,VerticalAlignment=VerticalAlignment.Center};
            remove.IsEnabled=busy.Count==0;
            remove.Click+=InstallClick;
            DockPanel.SetDock(remove,Dock.Right);
            var text=new StackPanel();
            text.Children.Add(new TextBlock{Text=mod.Title,Style=(Style)FindResource("Heading"),FontSize=22});
            var line=new TextBlock{Text=$"{record.Tag}  ·  {record.Files.Length} "+T("files","Dateien")+"  ·  "+mod.Site+"/"+mod.Repo,FontSize=13,
                TextTrimming=TextTrimming.CharacterEllipsis};
            line.SetResourceReference(TextBlock.ForegroundProperty,"Pink");
            text.Children.Add(line);
            var row=new DockPanel();
            row.Children.Add(remove);
            if(mod.Tool && installer!=null){
                var folder=installer.Resolve(mod.Copy[0].To);
                var open=new Button{Content=T("Open folder","Ordner öffnen"),Style=(Style)FindResource("Action"),Margin=new Thickness(0,0,8,0),IsEnabled=Directory.Exists(folder)};
                open.Click+=(_,_)=>Launch(folder);
                DockPanel.SetDock(open,Dock.Right);
                row.Children.Add(open);
            }
            row.Children.Add(text);
            InstalledList.Children.Add(Box(row));
        }
        var files=Plugins(Folders).Where(f=>!owned.Contains(f.Name)).ToArray();
        foreach(var file in files){
            var row=new DockPanel();
            var size=new TextBlock{Text=$"{Math.Max(1,file.Length/1024):N0} KB",FontSize=15,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,0,0)};
            size.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            DockPanel.SetDock(size,Dock.Right);
            row.Children.Add(size);
            var text=new StackPanel();
            text.Children.Add(new TextBlock{Text=Path.GetFileNameWithoutExtension(file.Name),Style=(Style)FindResource("Heading"),FontSize=22,
                TextTrimming=TextTrimming.CharacterEllipsis});
            var where=new TextBlock{Text=file.Extension.TrimStart('.').ToUpperInvariant()+" · "+file.DirectoryName,FontSize=13,
                TextTrimming=TextTrimming.CharacterEllipsis};
            where.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            text.Children.Add(where);
            row.Children.Add(text);
            InstalledList.Children.Add(Box(row));
        }
        int count=InstalledList.Children.Count;
        InstalledEmpty.Visibility=count==0?Visibility.Visible:Visibility.Collapsed;
        InstalledScroll.Visibility=count==0?Visibility.Collapsed:Visibility.Visible;
        // The tab label stays fixed so the tab row never changes width; the count sits in the heading.
        InstalledTitle.Text=T("Installed mods","Installierte Mods")+" · "+count;
    }

    Border Box(UIElement child)
    {
        var box=new Border{Child=child,Padding=new Thickness(16,10,16,10),Margin=new Thickness(0,0,0,8)};
        box.SetResourceReference(Border.BackgroundProperty,"Card");
        return box;
    }

    void RefreshClick(object sender,RoutedEventArgs e)=>FillInstalled();

    // Open the entire library, including the archive and backup directories.
    void OpenFolderClick(object sender,RoutedEventArgs e)
    {
        string folder=library;
        try{
            Directory.CreateDirectory(folder);
            Launch(folder);
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ModException){
            MessageBox.Show(ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }

    static void Launch(string target)
    {
        try{ using var _=Process.Start(new ProcessStartInfo(target){UseShellExecute=true}); }
        catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException){
            MessageBox.Show(ex.Message,"Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }

    void LayoutMods()
    {
        double w=Pages.ActualWidth;
        var head=masthead;
        TopBar.Height=new GridLength(head.Height);
        TitleBand.Margin=new Thickness(0,head.Top,0,0);
        TitleBand.Height=head.Title;
        Tabs.Margin=new Thickness(0,head.TabTop,0,0);
        foreach(var b in Tabs.Children.OfType<Button>()){
            b.Height=head.Tab;
            b.FontSize=w<950?18:head.Font;
            double pad=w<950?10:head.Pad;
            b.Padding=new Thickness(pad,0,pad,0);
        }
        SearchField.Width=w<700?170:250;
        SourceNote.Visibility=w<900?Visibility.Collapsed:Visibility.Visible;
        bool narrow=w<980;
        FactsWidth.Width=new GridLength(narrow?0:Math.Clamp(w*.25,280,360));
        FactsPanel.Visibility=narrow?Visibility.Collapsed:Visibility.Visible;
        HeroFrame.MaxWidth=w<760?0:Math.Max(0,w*.38);
        Hero.Height=w<700?196:236;
    }
}
