using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using U6.Online;
using static Coast.Loc;
using Listing=Coast.DirectoryClient.Listing;
using Lease=Coast.DirectoryClient.Lease;

namespace Coast;

internal partial class OnlineWindow
{
    readonly CancellationTokenSource networkLifetime=new();
    readonly DispatcherTimer networkTimer=new(){Interval=TimeSpan.FromSeconds(45)};
    DirectoryClient? directory;
    DirectoryClient.Snapshot? snapshot;
    bool Connected=>directory?.Enabled==true;
    bool networkBusy,withdrawalFailed;
    string networkError="";
    Task networkWork=Task.CompletedTask,withdrawal=Task.CompletedTask;
    Lease? advertised;
    long leaseConfirmed;
    readonly DispatcherTimer expiryTimer=new(){Interval=TimeSpan.FromSeconds(1)};
    void ConfirmLease(long sentAt){
        leaseConfirmed=sentAt;
        expiryTimer.Start();
        ReportScope();
    }
    bool LeaseFresh(){
        if(advertised==null)return false;
        if(Environment.TickCount64-leaseConfirmed<120_000)return true;
        Withdraw();
        ShowSharing();
        PublishState.Text=T("Public listing expired. Restart your lobby.",
            "Öffentlicher Eintrag abgelaufen. Starte die Lobby erneut.");
        return false;
    }
    int publicationGeneration,selectionGeneration;
    string? serverAfter,blockAfter;
    bool staleSnapshot;
    string? scope;

    static Visibility ShowIf(bool value)=>value?Visibility.Visible:Visibility.Collapsed;

    void NetworkTexts() {
        AccountTitle.Text=T("Online profile","Online-Profil");
        CloudNotice.Text=T("Optional. Use a nickname. Your name, friend ID and connections are stored on Cloudflare. The sign-in key stays with this Windows user. No email or account recovery. Hosted lobbies are public.",
            "Optional. Verwende einen Spitznamen. Name, Freundes-ID und Kontakte werden bei Cloudflare gespeichert. Der Anmeldeschlüssel bleibt bei diesem Windows-Benutzer. Keine E-Mail oder Kontowiederherstellung. Gehostete Lobbys sind öffentlich.");
        AccountName.Content=T("Update name","Name übernehmen");
        AccountCopy.Content=ShareFriend.Content=T("Copy my ID","Meine ID kopieren");
        RotateIdentity.Content=T("Reset server ID","Server-ID zurücksetzen");
        AccountDelete.Content=T("Delete profile","Profil löschen");
        LocalContactHeading.Text=T("Local contacts","Lokale Kontakte");
        PeopleNote.Text=T("Use a friend ID to exchange requests. Shared sessions appear here.",
            "Sende eine Anfrage per Freundes-ID. Freigegebene Sitzungen erscheinen hier.");
        OnlineFriendsTitle.Text=T("Online friends","Online-Freunde");
        RequestFriend.Content=T("Send request","Anfrage senden");
        Redeem.Content=T("Resolve code","Code auflösen");
        RemoteLabel.Content=T("U6 code, invitation or SixM join command","U6-Code, Einladung oder SixM-Join-Befehl");
        AutomationProperties.SetName(FriendCode,T("Friend ID","Freundes-ID"));
    }

    void SetupNetwork()
    {
        SetupRunner();
        try{
            if(DirectoryClient.Service is {Length:>0} origin)directory=new(folder,origin);
        }catch(Exception){directory=null;}
        CloudSettings.Visibility=ShowIf(directory!=null);
        NetworkTexts();
        FriendCode.Tag=new FieldState(T("Friend ID","Freundes-ID"),true,"","");
        FriendCode.TextChanged+=(_,_)=>FriendCode.Tag=new FieldState(T("Friend ID","Freundes-ID"),FriendCode.Text.Length==0,"","");
        FriendCode.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;RequestClick(this,e);}};
        expiryTimer.Tick+=(_,_)=>LeaseFresh();
        networkTimer.Tick+=(_,_)=>{
            if(!Connected || closing || networkBusy)return;
            if(advertised!=null)Network(RenewLease);
            else if(browsing && IsVisible)Network(Sync);
        };
        Loaded+=(_,_)=>{
            if(Connected && !closing){
                networkTimer.Start();
                Network(Sync);
            }
        };
        DrawNetwork();
    }

    static string NetworkMessage(Exception e)=>e switch{
        DirectoryClient.Failure { NameUnavailable:true }=>T("This name is reserved or blocked. Choose another name.",
            "Dieser Name ist reserviert oder gesperrt. Wähle einen anderen Namen."),
        DirectoryClient.Failure { Code:400 }=>T("Check nickname, friend ID or invitation code. Avoid IP addresses in names.",
            "Spitznamen, Freundes-ID oder Code prüfen. Keine IP-Adresse als Namen verwenden."),
        DirectoryClient.Failure { Code:401 }=>T("Enter a nickname and enable your profile again.","Spitznamen eingeben und Profil erneut aktivieren."),
        DirectoryClient.Failure { Code:404 or 410 }=>T("Session expired or unavailable.","Sitzung abgelaufen oder nicht verfügbar."),
        DirectoryClient.Failure { Code:409 }=>T("Request unavailable or already handled.","Anfrage nicht möglich oder bereits bearbeitet."),
        DirectoryClient.Failure { Code:422 }=>T("Public IPv4 mismatch. Check VPN and router.","Öffentliche IPv4 stimmt nicht überein. VPN und Router prüfen."),
        DirectoryClient.Failure { Code:429 }=>T("Limit reached. Retry later. Registration limits may last until tomorrow.","Limit erreicht. Später erneut versuchen. Registrierungslimits können bis morgen gelten."),
        DirectoryClient.Failure { Code:413 }=>T("Directory response too large.","Verzeichnisantwort zu groß."),
        DirectoryClient.Failure { Code:504 }=>T("Sharing status unknown. Stop the host to prevent new connections. The listing expires within two minutes.",
            "Freigabe unklar. Stoppe den Host, um neue Verbindungen zu verhindern. Der Eintrag verfällt innerhalb von zwei Minuten."),
        System.Security.Cryptography.AuthenticationTagMismatchException=>T("Invalid code.","Ungültiger Code."),
        System.Security.Cryptography.CryptographicException=>T("Check your device key or invitation.","Geräteschlüssel oder Einladung prüfen."),
        _=>T("Directory unavailable. Direct invitations still work.","Verzeichnis nicht erreichbar. Direkte Einladungen funktionieren weiterhin.")
    };

    void Network(Func<CancellationToken,Task> job)
    {
        if(networkBusy || closing || directory==null)return;
        networkWork=Perform();
        async Task Perform(){
            networkBusy=true;
            networkError=accountNotice="";
            try{
                DrawNetwork();
                await job(networkLifetime.Token);
            }catch(Exception e){
                if(closing)return;
                networkError=NetworkMessage(e);
                if(e is DirectoryClient.Failure {Code:401}){
                    Withdraw();
                    networkTimer.Stop();
                    snapshot=null;
                    lastSync=null;
                    serverAfter=blockAfter=null;
                    try{directory.RequireRegistration();}
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                        networkError=T("Could not update your local sign-in.","Lokale Anmeldung konnte nicht aktualisiert werden.");
                    }
                }
                if(remote && !browsing)Status.Text=networkError;
                if(six!=null)PublishState.Text=networkError;
            }finally{
                networkBusy=false;
                if(!closing){DrawNetwork();ShowSharing();if(remote || !browsing && sixMode)Refresh();}
            }
        }
    }

    Task Sync(CancellationToken ct)=>LoadPage(serverAfter,blockAfter,ct);
    async Task LoadPage(string? servers,string? blocks,CancellationToken ct){
        DirectoryClient.Snapshot data;
        try{data=await directory!.Sync(ct,servers,blocks);}
        catch{staleSnapshot=snapshot!=null;throw;}
        ct.ThrowIfCancellationRequested();
        if(servers!=serverAfter){
            ResetSelection();
            selected=null;
            ServerScroll.ScrollToTop();
        }
        serverAfter=servers;
        blockAfter=blocks;
        SetSnapshot(data);
    }
    void PageClick(object sender,RoutedEventArgs e){
        if(!Connected || snapshot==null)return;
        if(sender==ServerNext || sender==ServerFirst)
            Network(ct=>LoadPage(sender==ServerNext?snapshot.NextServer:null,blockAfter,ct));
        else Network(ct=>LoadPage(serverAfter,sender==BlockNext?snapshot.NextBlock:null,ct));
    }
    async Task InitialSync(CancellationToken ct){
        await Sync(ct);
        if(SixName.Text.Length==0 && snapshot!=null && Wire.Label(snapshot.Me.Name))SixName.Text=snapshot.Me.Name;
    }

    void AccountClick(object sender,RoutedEventArgs e)
    {
        if(directory==null || networkBusy)return;
        Network(async ct=>{
            if(Connected){
                await EndSharing();
                directory.Disable();
                networkTimer.Stop();
                lastSync=null;
                snapshot=null;
                return;
            }
            string nickname=PlayerName.Text.Trim();
            await directory.Enable(nickname,ct);
            ct.ThrowIfCancellationRequested();
            networkTimer.Start();
            await InitialSync(ct);
        });
    }
    void RenameClick(object sender,RoutedEventArgs e)=>Network(async ct=>{
        await directory!.Rename(PlayerName.Text.Trim(),ct);
        await Sync(ct);
    });
    bool Confirm(string question)=>MessageBox.Show(Window.GetWindow(this),question,"Ultimate 6",
        MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
    void RotateClick(object sender,RoutedEventArgs e)
    {
        if(!Connected || networkBusy || advertised!=null || !Confirm(T("Reset your server ID? Players who saved your server will have to favorite it again. Your friend ID stays the same.",
            "Server-ID zurücksetzen? Spieler müssen deinen Server erneut als Favoriten speichern. Deine Freundes-ID bleibt gleich.")))return;
        Network(async ct=>{
            await directory!.ResetServerId(ct);
            accountNotice=T("Server ID reset.","Server-ID zurückgesetzt.");
        });
    }
    string accountNotice="";
    void DeleteClick(object sender,RoutedEventArgs e)
    {
        if(!Connected || networkBusy || !Confirm(T("Delete this profile, friendships and requests permanently? Local contacts stay. This profile’s saved servers and history on this PC will be removed.",
            "Profil, Freunde und Anfragen endgültig löschen? Lokale Kontakte bleiben. Favoriten und Verlauf dieses Profils auf diesem PC werden gelöscht.")))return;
        Network(async ct=>{
            await EndSharing();
            if(bookOwner==null)await Sync(ct);
            SelectBook(snapshot?.Me.Id??bookOwner);
            await directory!.Delete(ct);
            try{if(bookOwner!=null && File.Exists(BookFile))File.Delete(BookFile);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                accountNotice=T("Could not remove local history.","Lokaler Verlauf konnte nicht entfernt werden.");
            }
            lastSync=null;
            snapshot=null;
            networkTimer.Stop();
        });
    }
    void SyncClick(object sender,RoutedEventArgs e){
        if(!Connected){ShowProfile(false);PlayerName.Focus();return;}
        Network(Sync);
    }
    void CopyIdClick(object sender,RoutedEventArgs e){
        if(snapshot==null)return;
        try{
            Clipboard.SetText(snapshot.Me.Id);
            AccountState.Text=FriendsState.Text=T("Friend ID copied","Freundes-ID kopiert")+"  ·  "+snapshot.Me.Id;
        }catch(Exception){AccountState.Text=FriendsState.Text=T("Clipboard unavailable.","Zwischenablage nicht verfügbar.");}
    }

    void RequestClick(object sender,RoutedEventArgs e){
        if(!Connected){ShowProfile(false);PlayerName.Focus();return;}
        ChangeFriend(FriendCode.Text.Trim().ToLowerInvariant(),"request");
    }
    void ChangeFriend(string id,string action)=>Network(async ct=>{
        if(id.Length!=16 || !id.All(char.IsAsciiHexDigit))throw new DirectoryClient.Failure(400);
        await directory!.Change(id,action,ct);
        if(action=="request" && FriendCode.Text.Trim().Equals(id,StringComparison.OrdinalIgnoreCase))FriendCode.Clear();
        await Sync(ct);
    });

    Button NetworkButton(string title,Action click,string label)
    {
        var b=new Button{Content=title,Style=(Style)FindResource("Action"),Padding=new Thickness(12,0,12,0),
            Height=34,FontSize=17,Margin=new Thickness(4,3,0,3)};
        AutomationProperties.SetName(b,title+" · "+label);
        b.Click+=(_,_)=>click();
        return b;
    }
    DockPanel DirectoryRow(string name,string detail,params Button[] actions)
    {
        var row=new DockPanel{Margin=new Thickness(0,0,0,3),Background=new SolidColorBrush(Color.FromArgb(68,30,27,46))};
        var buttons=new WrapPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,2,8,2)};
        foreach(var action in actions)buttons.Children.Add(action);
        DockPanel.SetDock(buttons,Dock.Right);
        row.Children.Add(buttons);
        var text=new StackPanel{Margin=new Thickness(12,7,5,7)};
        text.Children.Add(new TextBlock{Text=name,ToolTip=name,FontSize=19,TextTrimming=TextTrimming.CharacterEllipsis});
        var caption=new TextBlock{Text=detail,FontSize=14,TextWrapping=TextWrapping.Wrap};
        caption.SetResourceReference(TextBlock.ForegroundProperty,"Pink");
        text.Children.Add(caption);
        row.Children.Add(text);
        return row;
    }
    void DrawNetwork()
    {
        bool enabled=directory!=null,connected=Connected,ready=connected && snapshot!=null;
        if(!connected)serverAfter=blockAfter=null;
        ApplyFilter();
        var name=ready?snapshot!.Me.Name:profile.Name;
        ProfileInitial.Text=name.Length==0?"U6":name[..1].ToUpperInvariant();
        ProfileIndicator.Fill=ready?Brushes.LightGreen:networkBusy?Brushes.LightPink:Brushes.LightSlateGray;
        var profileLabel=name.Length==0?T("Profile","Profil"):name;
        AutomationProperties.SetName(ProfileShortcut,profileLabel);
        if(ProfileShortcut.IsEnabled)ProfileShortcut.ToolTip=profileLabel;
        ActiveFriends.Children.Clear();
        FriendsHint.Visibility=ShowIf(!ready);
        FriendsHint.Text=connected?T("Refresh to see friends.","Aktualisiere die Liste, um Freunde zu sehen."):
            T("Use a friend ID to connect with other players.","Verbinde dich über die Freundes-ID mit anderen Spielern.");
        FriendsTitle.Text=connected?T("Friends hosting","Freunde mit Server"):T("Friends","Freunde");
        ContactAction.Content=T("Friends","Freunde");
        RemoteContacts.Visibility=ShowIf(enabled);
        AccountToggle.Content=connected?T("Sign out","Abmelden"):directory?.Saved==true?T("Sign in","Anmelden"):T("Enable online","Online aktivieren");
        RotateIdentity.Visibility=AccountName.Visibility=AccountCopy.Visibility=AccountDelete.Visibility=ShowIf(connected);
        SyncNow.Content=T("Refresh","Aktualisieren");
        ServerFirst.Content=T("First page","Erste Seite");
        ServerNext.Content=T("More servers","Weitere Server");
        BlockFirst.Content=T("First blocks","Erste Sperren");
        BlockNext.Content=T("More blocks","Weitere Sperren");
        ServerFirst.Visibility=ShowIf(ready && serverAfter!=null);
        ServerNext.Visibility=ShowIf(ready && snapshot?.NextServer!=null);
        BlockFirst.Visibility=ShowIf(ready && blockAfter!=null);
        BlockNext.Visibility=ShowIf(ready && snapshot?.NextBlock!=null);
        ServerFirst.IsEnabled=ServerNext.IsEnabled=BlockFirst.IsEnabled=BlockNext.IsEnabled=!networkBusy;
        SyncNow.Visibility=ShowIf(connected);
        ShareFriend.Visibility=FriendCode.Visibility=ShowIf(connected);
        RequestFriend.Content=connected?T("Send request","Anfrage senden"):T("Set up","Einrichten");
        AccountCopy.IsEnabled=ShareFriend.IsEnabled=ready && !networkBusy;
        RotateIdentity.IsEnabled=!networkBusy && advertised==null;
        AccountName.IsEnabled=AccountToggle.IsEnabled=AccountDelete.IsEnabled=SyncNow.IsEnabled=
            RequestFriend.IsEnabled=ActiveFriends.IsEnabled=OnlineContacts.IsEnabled=!networkBusy;
        string status=networkError!=""?networkError:networkBusy?T("Updating …","Aktualisierung …"):
            !connected?T("Online profile inactive","Online-Profil inaktiv"):
            !ready?T("Refresh to connect.","Zum Verbinden aktualisieren."):snapshot!.Me.Name+"  ·  "+snapshot.Me.Id;
        AccountState.Text=accountNotice.Length>0?accountNotice+"  ·  "+status:status;
        FriendsState.Text=status;
        LiveState.Text=ready && !networkBusy && networkError==""?
            T("Only active listings. Check the host before connecting.","Nur aktive Freigaben. Prüfe den Host vor dem Verbinden."):status;
        LiveState.Visibility=ShowIf(ready || networkBusy || networkError!="");
        OnlineIdentity.Text=ready?snapshot!.Me.Name:!connected?T("Signed out","Abgemeldet"):T("No connection","Keine Verbindung");
        ServiceSummary.Text=ready?
            T("Shared sessions","Freigegebene Sitzungen")+"  ·  "+snapshot!.Servers.Length+"\n"+
            T("Friends","Freunde")+"  ·  "+snapshot.Contacts.Count(c=>c.State=="friends")+
            (lastSync==null?"":"\n"+T("Updated","Aktualisiert")+"  ·  "+lastSync.Value.ToString("T")):
            networkBusy?T("Connecting …","Verbinde …"):T("Sign in to host a public lobby.","Zum Hosten einer öffentlichen Lobby anmelden.");
        ComponentSummary.Text="Ultimate 6  ·  "+LauncherRelease.Display+"\nSixM by Ultimate 6 ("+SixRuntime.Release+")  ·  "+
            (verified?T("Verified","Geprüft"):Directory.Exists(SixRuntime.ImportPath(folder))?T("Imported","Importiert"):T("No import","Kein Import"));

        StartEyebrow.Text="ULTIMATE 6   /   "+Translate("ONLINE");
        StartAction.IsEnabled=!networkBusy;
        if(ready && staleSnapshot)LiveState.Text+=" · "+T("Last known data","Letzter bekannter Stand");
        if(ready && (serverAfter!=null || snapshot!.NextServer!=null))
            LiveState.Text+=" · "+T("Search and filters apply to this page.","Suche und Filter gelten für diese Seite.");
        if(!enabled){
            StartHeading.Text=T("Direct connection","Direktverbindung");
            StartMessage.Text=T("Use a SixM invitation to join your host.","Mit einer SixM-Einladung beim Host beitreten.");
            StartAction.Content=InviteAction.Content;
        }else if(!connected){
            StartHeading.Text=T("Play together","Zusammen spielen");
            StartMessage.Text=T("Choose a nickname to find public servers and join your friends.",
                "Wähle einen Spitznamen, um öffentliche Server zu finden und mit Freunden zu spielen.");
            StartAction.Content=directory!.Saved?T("Sign in","Anmelden"):T("Set up online profile","Online-Profil einrichten");
        }else if(!ready){
            StartHeading.Text=networkBusy?T("Finding servers","Suche Server"):T("Directory unavailable","Verzeichnis nicht erreichbar");
            StartMessage.Text=networkBusy?T("Loading your friends and active sessions.","Freunde und aktive Sitzungen werden geladen."):
                T("Try again or join with a direct invitation.","Versuche es erneut oder nutze eine direkte Einladung.");
            StartAction.Content=SyncNow.Content;
        }else{
            StartHeading.Text=T("No shared sessions","Keine Freigaben");
            StartMessage.Text=T("No servers are listed right now. Start your own or join with an invitation.",
                "Gerade ist kein Server gelistet. Starte deinen eigenen oder nutze eine Einladung.");
            StartAction.Content=InviteAction.Content;
        }

        OnlineContacts.Children.Clear();
        ContactsState.Text=ready?"":connected?T("No contact list available.","Keine Kontaktliste verfügbar."):
            T("Set up your profile to exchange friend requests.","Richte dein Profil ein, um Freundschaftsanfragen auszutauschen.");
        if(!ready || snapshot==null)return;
        foreach(var v in snapshot.Servers.Where(v=>v.Friend!=null).Take(5)){
            var friend=snapshot.Contacts.FirstOrDefault(c=>c.Id==v.Friend && c.State=="friends");
            if(friend!=null)ActiveFriends.Children.Add(DirectoryRow(friend.Name,v.Title,
                NetworkButton(T("Join","Beitreten"),()=>JoinListing(v),v.Title)));
        }
        if(ActiveFriends.Children.Count==0)ActiveFriends.Children.Add(new TextBlock{
            Text=T("No friends sharing a session.","Keine freigegebenen Sitzungen."),TextWrapping=TextWrapping.Wrap});
        foreach(var p in snapshot.Contacts.Where(p=>p.Name.Contains(ContactQuery.Text.Trim(),StringComparison.OrdinalIgnoreCase))){
            var actions=new List<Button>();
            var hosted=snapshot.Servers.FirstOrDefault(v=>v.Friend==p.Id);
            string state=p.State switch{
                "received"=>T("Request","Anfrage"),"sent"=>T("Sent","Gesendet"),
                "blocked"=>T("Blocked","Blockiert"),_=>hosted?.Title??T("Friend","Freund")
            };
            Button Act(string text,string action)=>NetworkButton(text,()=>ChangeFriend(p.Id,action),p.Name);
            if(p.State=="received")actions.Add(Act(T("Accept","Annehmen"),"accept"));
            if(hosted!=null)actions.Add(NetworkButton(T("Join","Beitreten"),()=>JoinListing(hosted),p.Name));
            if(p.State is "received" or "friends")actions.Add(Act(T("Block","Sperren"),"block"));
            actions.Add(Act(p.State switch{
                "received"=>T("Decline","Ablehnen"),"blocked"=>T("Unblock","Freigeben"),
                "sent"=>T("Cancel","Zurückziehen"),_=>T("Remove","Entfernen")
            },"remove"));
            OnlineContacts.Children.Add(DirectoryRow(p.Name,p.State=="sent"?state:state+"  ·  "+p.Id,actions.ToArray()));
        }
        if(OnlineContacts.Children.Count==0)ContactsState.Text=ContactQuery.Text.Trim().Length>0?
            T("No matching friends.","Keine passenden Freunde."):T("No friends or requests yet.","Noch keine Freunde oder Anfragen.");
    }

    void JoinListing(Listing item){
        var from=current;
        int generation=selectionGeneration;
        Network(async ct=>{
            string invitation;
            try{invitation=await directory!.Join(item,ct);}
            catch(DirectoryClient.Failure e) when(e.Code is 404 or 410){
                if(snapshot!=null)SetSnapshot(snapshot with {Servers=snapshot.Servers.Where(v=>v.Session!=item.Session).ToArray()});
                throw;
            }
            if(closing || !browsing || current!=from || generation!=selectionGeneration || !Backends.IsEnabled)return;
            SelectRoute(true);
            FillInvitation(invitation);
            joiningId=item.ServerId;
        });
    }
    void RedeemClick(object sender,RoutedEventArgs e){
        if(!Connected)return;
        string input=RemoteCommand.Text;
        Network(async ct=>{
            string invitation=await directory!.Resolve(input,ct);
            if(!closing && !browsing && remote && request==null && RemoteCommand.Text==input)FillInvitation(invitation);
        });
    }
    void FillInvitation(string invitation)
    {
        Trust.IsChecked=PublicJoin.IsChecked=false;
        approvedTarget=null;
        RemoteCommand.Text=invitation;
        SixView.ScrollToTop();
        if(!verified && Directory.Exists(SixRuntime.ImportPath(folder)))SelectPackage(true);
        Refresh();
    }

    void ShowSharing()
    {
        PublishBox.Visibility=ShowIf(six is {Running:true} && !stoppingHost && InvitePanel.Visibility==Visibility.Visible);
    }

    async Task PublishLobby(string invite,int slots,string description,CancellationToken ct,Func<bool> active)
    {
        ct.ThrowIfCancellationRequested();
        if(directory==null || !Connected || closing || advertised!=null)throw new Rejected("six-directory");
        string ip=SixRuntime.Invitation(invite,true).Address.Split(':')[0];
        if(!RouterLease.PublicIPv4(ip) || !active())throw new Rejected("six-wan");
        int generation=publicationGeneration;
        long sentAt=Environment.TickCount64;
        var lease=await directory.Publish("public",invite,slots,ct,description);
        try {
            ct.ThrowIfCancellationRequested();
            if(generation!=publicationGeneration || closing || !Connected || !active())throw new Rejected("six-stale");
        } catch {await Release(lease);throw;}
        advertised=lease with {PublicAddress=ip};
        scope="public";
        networkTimer.Stop();networkTimer.Start();
        ConfirmLease(sentAt);
    }

    void ReportScope()=>PublishState.Text=scope=="public"?
        T("Listed in the server browser.","In der Serverliste sichtbar."):"";

    async Task RenewLease(CancellationToken ct){
        if(!LeaseFresh() || advertised is not {} lease)return;
        try{
            HostInvitation();
            long sentAt=Environment.TickCount64;
            await directory!.Renew(lease,ct);
            if(advertised==lease)ConfirmLease(sentAt);
        }catch(DirectoryClient.Failure e) when(e.Code is 401 or 410 or 422){
            if(advertised==lease)Withdraw();
            throw;
        }
    }
    async Task EndSharing(){
        Withdraw();
        ShowSharing();
        await withdrawal;
        if(withdrawalFailed)networkError=RemovalWarning;
    }
    static string RemovalWarning=>T("Removal unconfirmed. Expires within two minutes.",
        "Entfernung unbestätigt. Läuft innerhalb von zwei Minuten ab.");
    async Task Release(Lease lease){
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try{await directory!.Stop(lease,timeout.Token);}
        catch(Exception){
            if(advertised==null){
                withdrawalFailed=true;
                PublishState.Text=RemovalWarning;
            }
        }
    }
    void Withdraw(){
        expiryTimer.Stop();
        publicationGeneration++;
        var lease=advertised;
        advertised=null;
        scope=null;
        PublishState.Text="";
        if(lease!=null){
            withdrawalFailed=false;
            withdrawal=Task.WhenAll(withdrawal,Release(lease));
        }
    }
    async Task CloseDirectory(){
        Withdraw();
        await networkWork;
        await withdrawal;
        directory?.Dispose();
        networkLifetime.Dispose();
    }
}
