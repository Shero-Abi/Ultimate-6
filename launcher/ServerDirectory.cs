using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Text.Json;
using Listing=Coast.DirectoryClient.Listing;
using static Coast.Loc;

namespace Coast;

internal partial class OnlineWindow
{
    bool browsing,selectionEnded;
    string? missingSession;
    void ResetSelection(){
        selectionGeneration++;
        missingSession=null;
        selectionEnded=false;
    }
    void DirectoryTexts() {
        DirectoryTab.Content=T("Servers","Server");
        DirectoryTitle.Text=T("Server list","Serverliste");
        FriendsTab.Content=T("Friends","Freunde");
        PlayCaption.Text=T("Connect","Verbinden");
        ShowLabel.Text=T("Show","Anzeigen");
        FilterButton.ToolTip=T("Filter servers","Server filtern");
        AutomationProperties.SetName(FilterButton,(string)FilterButton.ToolTip);
        AutomationProperties.SetName(Filter,T("Search servers","Server suchen"));
        ManageStars.Header=T("Manage local favorites","Lokale Favoriten verwalten");
        StarsHelp.Text=T("All saved hosts, including offline ones. Only their server IDs are stored.",
            "Alle gespeicherten Hosts, auch offline. Gespeichert sind nur Server-IDs.");
        RemoveStar.Content=T("Remove selected","Auswahl entfernen");
        ClearStars.Content=T("Clear favorites","Favoriten leeren");
        AutomationProperties.SetName(StarList,(string)ManageStars.Header);
        ProfileShortcut.ToolTip=T("Local profile","Lokales Profil");
        AutomationProperties.SetName(ProfileShortcut,(string)ProfileShortcut.ToolTip);
        InviteHeading.Text=T("Private session","Private Sitzung");
        InviteCopy.Text=T("Have an invitation? Join your host directly.","Mit einer Einladung direkt beim Host beitreten.");
        InviteAction.Content=T("Direct connect","Direkt verbinden");
        HostAction.Content=T("Host","Hosten");
        HostHeading.Text=T("Public lobby","Öffentliche Lobby");
        HostCopy.Text=T("Create a lobby anyone can find and join.","Erstelle eine Lobby, die jeder finden und betreten kann.");
        ActivityHeading.Text=T("Connection","Verbindung");
    }

    void SetupDirectory()
    {
        DirectoryTexts();
        SetupProfile();
        SetupHosting();
        PreviewMouseDown+=(_,e)=>{
            if(!Filters.IsMouseOver && !FilterButton.IsMouseOver)Filters.Visibility=Visibility.Collapsed;
        };
        Filters.LostKeyboardFocus+=(_,_)=>{
            if(!Filters.IsKeyboardFocusWithin && !FilterButton.IsMouseOver)Filters.Visibility=Visibility.Collapsed;
        };
        Pages.SizeChanged+=(_,_)=>LayoutOnline();
        Filter.TextChanged+=(_,_)=>{ResetSelection();ApplyFilter();};
        ApplyFilter();
    }

    enum View { Home, All, Saved, Recent, Shared, Public, Details, Friends, Profile, Info }
    View current,origin;
    Listing? selected;
    string? joiningId,bookOwner;
    DateTime? lastSync;
    sealed record ServerBook(string[] Saved,string[] Recent);
    ServerBook book=new([],[]);
    bool unreadableBook;
    string BookFile=>Path.Combine(folder,"servers-"+bookOwner+".json");

    // Only opaque host identifiers survive a restart. No tickets, pins, endpoints or contacts.
    void SelectBook(string? owner)
    {
        if(owner==bookOwner)return;
        ManageStars.IsExpanded=false;
        StarList.Items.Clear();
        bookOwner=owner;
        ResetSelection();
        book=new([],[]);
        selected=null;
        DirectoryHint.Text="";
        unreadableBook=false;
        if(owner==null)return;
        try{
            if(!File.Exists(BookFile))return;
            if(new FileInfo(BookFile).Length>128*1024)throw new JsonException();
            var data=JsonSerializer.Deserialize<ServerBook>(File.ReadAllBytes(BookFile));
            if(data?.Saved is not {Length:<=1000} || data.Recent is not {Length:<=20} ||
               data.Saved.Concat(data.Recent).Any(s=>s is not {Length:64} || !s.All(char.IsAsciiHexDigit)))throw new JsonException();
            book=new(data.Saved.Select(s=>s.ToLowerInvariant()).Distinct().ToArray(),
                data.Recent.Select(s=>s.ToLowerInvariant()).Distinct().ToArray());
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){
            unreadableBook=true;
            DirectoryHint.Text=T("Unreadable favorites preserved on disk.","Unlesbare Favoriten bleiben auf der Festplatte erhalten.");
        }
    }

    void WriteBook(ServerBook next)
    {
        if(bookOwner==null || unreadableBook)return;
        try{
            Directory.CreateDirectory(folder);
            string temp=BookFile+"."+Guid.NewGuid().ToString("N");
            try{
                File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(next));
                File.Move(temp,BookFile,true);
            }finally{if(File.Exists(temp))File.Delete(temp);}
            book=next;
            if(ManageStars.IsExpanded)DrawStars();
            DirectoryHint.Text="";
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){
            DirectoryHint.Text=T("Could not save server history.","Serververlauf konnte nicht gespeichert werden.");
        }
    }

    void RecordConnection()
    {
        if(joiningId is not string id || bookOwner==null)return;
        WriteBook(book with {Recent=book.Recent.Prepend(id).Distinct().Take(20).ToArray()});
    }

    void OpenFilter(object sender,RoutedEventArgs e)
    {
        if(Filters.Visibility==Visibility.Visible){Filters.Visibility=Visibility.Collapsed;return;}
        Filters.Visibility=Visibility.Visible;
        AllTab.Focus();
    }
    void OpenFriendServers(object sender,RoutedEventArgs e)=>Display(View.Shared);
    void OpenPublicServers(object sender,RoutedEventArgs e)=>Display(View.Public);

    sealed record Card(Listing Entry,string Subtitle,string Heart)
    {
        public string Title=>Entry.Title;
        public string Initial=>Title[..1].ToUpperInvariant();
        public Brush Accent=>Entry.Friend==null?Brushes.DarkSlateBlue:Brushes.DarkMagenta;
        public string Slots=>Entry.Slots+T(" slots"," Plätze");
    }

    string VisibilityLabel(Listing s){
        if(s.Friend==null)return T("Public","Öffentlich");
        var name=snapshot?.Contacts.FirstOrDefault(c=>c.Id==s.Friend && c.State=="friends")?.Name;
        return name==null?T("Friends","Freunde"):T("Hosted by ","Host: ")+name;
    }

    void SetSnapshot(DirectoryClient.Snapshot data)
    {
        staleSnapshot=false;
        if(selected!=null && !data.Servers.Any(v=>v.Session==selected.Session)){
            missingSession=selected.Session;
            selectionEnded=true;
        }
        if(missingSession!=null && data.Servers.FirstOrDefault(v=>v.Session==missingSession) is {} restored){
            ResetSelection();
            selected=restored;
        }
        snapshot=data;
        lastSync=DateTime.Now;
    }

    void ApplyFilter()
    {
        var data=Connected?snapshot:null;
        if(!Connected || data!=null)SelectBook(data?.Me.Id);
        ManageStars.Visibility=ShowIf(data!=null && !unreadableBook && book.Saved.Length>0);
        ManageStars.IsEnabled=!networkBusy;
        var active=data?.Servers??[];
        var query=Filter.Text.Trim();
        var view=current==View.Details?origin:current;
        bool Saved(Listing s)=>s.ServerId!=null && book.Saved.Contains(s.ServerId);
        int Rank(Listing s)=>s.ServerId==null?-1:Array.IndexOf(book.Recent,s.ServerId);
        bool Recent(Listing s)=>Rank(s)>=0;
        var visible=view switch{
            View.Saved=>active.Where(Saved),View.Recent=>active.Where(Recent).OrderBy(Rank),
            View.Shared=>active.Where(s=>s.Friend!=null),View.Public=>active.Where(s=>s.Friend==null),
            _=>active.AsEnumerable()
        };
        var matches=visible.Where(s=>$"{s.Title} {s.Description} {VisibilityLabel(s)}".Contains(query,StringComparison.OrdinalIgnoreCase))
            .Select(s=>new Card(s,VisibilityLabel(s)+(string.IsNullOrEmpty(s.Description)?"":"   ·   "+s.Description),Saved(s)?"\uEB52":"")).ToArray();

        void Option(Button button,string title,int count,bool picked){
            button.Tag=picked?"active":"inactive";
            var row=new DockPanel();
            var mark=new TextBlock{Width=28,TextAlignment=TextAlignment.Right,Text=picked?"\uE73E":"",
                FontFamily=new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")};
            mark.SetResourceReference(TextBlock.ForegroundProperty,"Pink");
            DockPanel.SetDock(mark,Dock.Right);
            row.Children.Add(mark);
            var total=new TextBlock{Text=count.ToString()};
            total.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            DockPanel.SetDock(total,Dock.Right);
            row.Children.Add(total);
            row.Children.Add(new TextBlock{Text=title});
            button.Content=row;
            AutomationProperties.SetName(button,title+" "+count);
        }
        Option(AllTab,T("All","Alle"),active.Length,view is View.Home or View.All);
        Option(StarsTab,T("Favorites","Favoriten"),active.Count(Saved),view==View.Saved);
        Option(RecentTab,T("Recently played","Zuletzt gespielt"),active.Count(Recent),view==View.Recent);
        Option(FriendsOnly,T("Friends","Freunde"),active.Count(s=>s.Friend!=null),view==View.Shared);
        Option(PublicOnly,T("Public","Öffentlich"),active.Count(s=>s.Friend==null),view==View.Public);
        bool filtered=view is View.Saved or View.Recent or View.Shared or View.Public;
        FilterButton.Foreground=(Brush)FindResource(filtered?"Pink":"White");
        FilterButton.IsEnabled=Filter.IsEnabled=data!=null;
        if(data==null)Filters.Visibility=Visibility.Collapsed;
        LiveHeading.Text=(view switch{
            View.Saved=>T("Favorites","Favoriten"),View.Recent=>T("Recently played","Zuletzt gespielt"),
            View.Shared=>T("Friends hosting","Freunde mit Server"),View.Public=>T("Public servers","Öffentliche Server"),
            _=>T("Online servers","Online-Server")
        })+(data==null?"":"   ·   "+matches.Length);
        bool available=matches.Length>0;
        bool empty=!available && query.Length==0 && !filtered;
        StartPanel.Visibility=ShowIf(empty || data==null);
        NoServers.Visibility=ShowIf((selectionEnded || !available) && !empty && data!=null);
        NoServers.Text=selectionEnded && available?T("Selected session is not listed here. Choose a server.","Die gewählte Sitzung ist hier nicht gelistet. Wähle einen Server."):
            query.Length>0?T("No matches. Try another name.","Keine Treffer. Versuche einen anderen Namen."):
            view==View.Saved?T("No favorites on this page.","Keine Favoriten auf dieser Seite."):
            view==View.Recent?T("No recent hosts on this page.","Keine zuletzt besuchten Hosts auf dieser Seite."):
            T("No matches on this page.","Keine Treffer auf dieser Seite.");
        if(current==View.Details && !matches.Any(c=>c.Entry.Session==selected?.Session))current=origin;
        var hero=selectionEnded?null:matches.FirstOrDefault(c=>c.Entry.Session==selected?.Session) ??
            matches.Where(c=>Recent(c.Entry)).MinBy(c=>Rank(c.Entry)) ?? matches.FirstOrDefault();
        selected=hero?.Entry;
        Feature.Visibility=ShowIf(hero!=null);
        ServerCards.ItemsSource=matches.Where(c=>c!=hero).ToArray();
        SpotlightTitle.Text=T("Other servers","Weitere Server");
        SpotlightTitle.Visibility=ShowIf(hero!=null && matches.Length>1);
        DetailPanel.Visibility=ShowIf(current==View.Details || !string.IsNullOrWhiteSpace(selected?.Description));
        PlayFeatured.IsEnabled=ServerCards.IsEnabled=Star.IsEnabled=!networkBusy;
        if(hero==null)return;
        var s=hero.Entry;
        HeroImage.Background=hero.Accent;
        ServerInitial.Text=hero.Initial;
        AutomationProperties.SetName(PlayFeatured,PlayCaption.Text+" · "+s.Title);
        Eyebrow.Text=(Recent(s)?T("Recently played  ·  ","Zuletzt gespielt  ·  "):"")+VisibilityLabel(s);
        Slots.Text=hero.Slots;
        HeroTitle.Text=s.Title.ToUpperInvariant();
        HeroTitle.ToolTip=s.Title;
        HeroText.Text=s.Description??"";
        HeroText.Visibility=ShowIf(HeroText.Text.Length>0);
        FeatureNote.Visibility=ShowIf(current==View.Details);
        FeatureNote.Text=VisibilityLabel(s)+"   ·   "+hero.Slots+"   ·   SixM "+SixRuntime.Release;
        Star.Visibility=ShowIf(s.ServerId!=null && !unreadableBook);
        Star.Content=Saved(s)?"\uEB52":"\uEB51";
        Star.Foreground=(Brush)FindResource(Saved(s)?"Pink":"White");
        string label=Saved(s)?T("Remove favorite","Favorit entfernen"):T("Save favorite","Als Favorit speichern");
        Star.ToolTip=label;
        AutomationProperties.SetName(Star,label+" · "+s.Title);
    }

    void StarsExpanded(object sender,RoutedEventArgs e)=>DrawStars();
    void StarSelection(object sender,SelectionChangedEventArgs e)=>RemoveStar.IsEnabled=StarList.SelectedItem!=null;
    void DrawStars(){
        StarList.Items.Clear();
        var titles=(snapshot?.Servers??[]).Where(s=>s.ServerId!=null).ToLookup(s=>s.ServerId!,s=>s.Title);
        foreach(var id in book.Saved){
            var label=(titles[id].FirstOrDefault()??T("Saved host","Gespeicherter Host"))+" · "+id[..12]+"…"+id[^6..];
            StarList.Items.Add(new ListBoxItem{Tag=id,Content=label,ToolTip=id,MinHeight=36});
        }
    }
    void RemoveStarClick(object sender,RoutedEventArgs e){
        if(networkBusy || StarList.SelectedItem is not ListBoxItem {Tag:string id})return;
        WriteBook(book with {Saved=book.Saved.Where(v=>v!=id).ToArray()});
        ApplyFilter();
    }
    void ClearStarsClick(object sender,RoutedEventArgs e){
        if(networkBusy || book.Saved.Length==0 || !Confirm(T("Remove all local favorites for this profile?",
            "Alle lokalen Favoriten dieses Profils entfernen?")))return;
        WriteBook(book with {Saved=[]});
        ApplyFilter();
    }

    void ToggleStar(object sender,RoutedEventArgs e)
    {
        if(selected?.ServerId is not string id || networkBusy)return;
        var next=new HashSet<string>(book.Saved);
        if(!next.Remove(id) && next.Count==1000){
            DirectoryHint.Text=T("Favorites full.","Favoritenliste voll.");
            return;
        }
        if(!book.Saved.Contains(id))next.Add(id);
        WriteBook(book with {Saved=next.ToArray()});
        ApplyFilter();
    }

    void StartClick(object sender,RoutedEventArgs e){
        if(directory==null || snapshot!=null && Connected)OpenJoin(sender,e);
        else SyncClick(sender,e);
    }
    void JoinSelected(object sender,RoutedEventArgs e){
        if(browsing && Backends.IsEnabled && selected!=null)JoinListing(selected);
    }
    void InspectServer(object sender,RoutedEventArgs e){
        if(sender is not Button {DataContext:Card card} || !browsing || networkBusy)return;
        if(current!=View.Details)origin=current;
        ResetSelection();
        selected=card.Entry;
        current=View.Details;
        ApplyFilter();
        ServerScroll.ScrollToTop();
        PlayFeatured.Focus();
    }

    void LayoutOnline()
    {
        double w=Pages.ActualWidth,h=Pages.ActualHeight;
        bool compact=w<950, tiny=w<690 || h<450;
        // Same masthead as the Launcher page: the title sits in the band beside the sidebar
        // wordmark and the tabs share the Launcher's tab line, height and type size.
        var head=masthead;
        TopBar.Height=new GridLength(head.Height);
        SixTitleBand.Margin=new Thickness(0,head.Top,0,0);
        SixTitleBand.Height=head.Title;
        RailPanel.Margin=new Thickness(0,head.TabTop-(RailPanel.Height-head.Tab)/2,0,0);
        foreach(var b in Backends.Children.OfType<Button>()){
            b.Height=head.Tab;
            b.FontSize=tiny?16:compact?18:head.Font;
            double pad=tiny?7:compact?10:head.Pad;
            b.Padding=new Thickness(pad,0,pad,0);
        }
        NewsWidth.Width=new GridLength(compact?0:Math.Clamp(w*.29,310,490));
        NewsPanel.Visibility=compact?Visibility.Collapsed:Visibility.Visible;
        Filter.Width=tiny?155:235;
        Contacts.Columns=w>=1220?3:w>=860?2:1;
        bool stacked=w<900;
        ContactColumn.Width=stacked?new GridLength(0):new GridLength(1,GridUnitType.Star);
        Grid.SetColumn(PeopleActions,stacked?0:1);
        Grid.SetRow(PeopleActions,stacked?1:0);
        PeopleBody.Margin=stacked?new Thickness(0,0,0,12):new Thickness(0,0,26,0);
        ContactQuery.Width=tiny?140:205;
        PackageAction.Visibility=!verified && six==null && !compact?Visibility.Visible:Visibility.Collapsed;
        ProfileShortcut.Visibility=Visibility.Visible;
        ProfileShortcut.Width=ProfileShortcut.Height=tiny?40:50;
        if(ProfileShortcut.Content is Viewbox vb) vb.Width=vb.Height=tiny?36:46;
        HeroImage.Visibility=SlotSummary.Visibility=tiny?Visibility.Collapsed:Visibility.Visible;
        HeroTitle.FontSize=tiny?22:34;
        PlayFeatured.Padding=new Thickness(tiny?10:21,0,tiny?10:21,0);
        PlayCaption.FontSize=tiny?19:23;
        DirectoryTitle.FontSize=tiny?21:26;
        Filters.Margin=new Thickness(0,tiny?46:50,45,0);
        Form.Padding=compact?new Thickness(10,6,10,6):new Thickness(21,14,12,16);
        IntroWidth.Width=new GridLength(compact?0:Math.Clamp(w*.30,340,500));
        Grid.SetColumn(ServiceIntro,compact?0:1);
        Grid.SetRow(ServiceIntro,compact?1:0);
        ServiceIntro.Margin=compact?new Thickness(0,6,0,0):new Thickness(26,0,0,0);
        ServiceIntro.Padding=compact?new Thickness(8,0,8,2):new Thickness(20,18,20,14);
        var presets=compact?CompactPresets:PreviewContent;
        if(PresetArea.Parent is Panel old && !ReferenceEquals(old,presets)){
            old.Children.Remove(PresetArea);
            presets.Children.Add(PresetArea);
        }
        PreviewScroll.Visibility=compact?Visibility.Collapsed:Visibility.Visible;
        GameActions.Orientation=compact?Orientation.Horizontal:Orientation.Vertical;
        FormHeading.Visibility=tiny || client!=null?Visibility.Collapsed:Visibility.Visible;
    }

    void UpdateScene(bool joined)
    {
        bool directory=browsing && current is View.Home or View.All or View.Saved or View.Recent or View.Shared or View.Public or View.Details;
        DirectoryView.Visibility=directory?Visibility.Visible:Visibility.Collapsed;
        Social.Visibility=browsing && current==View.Friends?Visibility.Visible:Visibility.Collapsed;
        ProfileView.Visibility=browsing && current is View.Profile or View.Info?Visibility.Visible:Visibility.Collapsed;
        Services.Visibility=browsing?Visibility.Collapsed:Visibility.Visible;
        DetailPanel.Visibility=ShowIf(current==View.Details || !string.IsNullOrWhiteSpace(selected?.Description));
        DirectoryTab.Tag=directory?"active":"inactive";
        FriendsTab.Tag=browsing && current==View.Friends?"active":"inactive";
        InfoTab.Tag=browsing && current==View.Info?"active":"inactive";
        PresetArea.Visibility=!remote && sixMode && six==null?Visibility.Visible:Visibility.Collapsed;
        bool pending=request!=null && sixMode && !gameActive && !closing;
        Connecting.Visibility=pending?Visibility.Visible:Visibility.Collapsed;
        Pages.IsEnabled=!pending;
        Pages.Effect=pending?new System.Windows.Media.Effects.BlurEffect{Radius=14}:null;
        ProgressTitle.Text=selecting?"SixM   /   p11.196":remote?T("Private session","Private Sitzung"):ServerTitle.Text;
        LayoutOnline();
        if(browsing)return;
        if(sixMode && !remote)ShowLobbySettings();
        string title=!sixMode?T("Chat lobby","Chat-Lobby"):remote?T("Direct connect","Direkt verbinden"):
            T("Host a lobby","Lobby erstellen");
        ServiceType.Text=!sixMode?"U6 RP":remote?"SixM":T("Server preview","Servervorschau");
        ServiceHeading.Text=!sixMode?Translate("Chat"):remote?T("Private session","Private Sitzung"):
            T("Public","Öffentlich")+"   ·   "+SixLimit.Text+T(" slots"," Plätze");
        ServiceCopy.Text=!sixMode?
            T("Join a text lobby with the host’s code. Saved addresses never include the code. Outside this PC, enable TLS.",
              "Mit dem Code des Hosts kommst du in den Textchat. Gespeichert wird nur die Adresse. Für andere Rechner brauchst du TLS."):
            T("Paste your invitation and confirm the fingerprint with the host. Only grant trust if you recognize the server.",
              "Füge die Einladung ein und gleiche den Fingerabdruck mit dem Host ab. Bestätige das Vertrauen nur, wenn du den Server kennst.");
        InviteCaption.Text=!sixMode?"U6 RP":remote?T("Invitation","Einladung"):T("Visibility","Sichtbarkeit");
        UpdateHostCopy();
        FormHeading.Text=title;
    }

    void OpenRecent(object sender,RoutedEventArgs e)=>Display(View.Recent);
    void OpenDirectory(object sender,RoutedEventArgs e)=>Browse();
    void OpenStars(object sender,RoutedEventArgs e)=>Display(View.Saved);
    internal void Browse()=>Display(View.All);
    internal void Home()=>Display(View.Home);
    void Display(View view)
    {
        if(!Backends.IsEnabled || closing || client!=null)return;
        Filters.Visibility=Visibility.Collapsed;
        if(!browsing)SelectRoute(false);
        browsing=true;
        bool returning=current==View.Details && origin==view;
        current=view;
        ResetSelection();
        if(view!=View.Details){
            origin=view;
            if(!returning)Filter.Clear();
        }
        DrawNetwork();
        Refresh();
        if(!returning)ServerScroll.ScrollToTop();
        if(view is View.Home or View.All or View.Details){
            if(Feature.Visibility==Visibility.Visible)PlayFeatured.Focus();else StartAction.Focus();
        }else Filter.Focus();
    }


    void ReturnFromPage()
    {
        if(request!=null){request.Cancel();return;}
        if(browsing && current==View.Details)Display(origin);
        else if(Backends.IsEnabled && client==null && (!browsing || current!=View.Home))Home();
        else Close();
    }
}
