using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using U6.Online;
using static Coast.Loc;

namespace Coast;

// Positions shared by the Launcher and Online mastheads, in stage units: title band top and
// height, tab row top and height, total header height, tab font size and horizontal padding.
internal partial class OnlineWindow : UserControl
{
    readonly string folder;
    HeaderLayout masthead=HeaderLayout.Fallback;
    internal HeaderLayout Masthead {
        get=>masthead;
        set{ if(value==masthead)return; masthead=value; LayoutOnline(); }
    }
    readonly Dictionary<int,Player> roster=[];
    bool favoritesBroken;
    string FavoritesFile=>Path.Combine(folder,"favorites.json");
    RpHost? host;
    RpClient? client;
    CancellationTokenSource? request;
    Task operation=Task.CompletedTask;
    bool closing,finished,retry,filling;

    void LobbyTexts() {
        FavLabel.Content=T("Saved servers","Gespeicherte Server");
        AddressLabel.Content=T("IP address or host","IP-Adresse oder Host");
        PortLabel.Content=HostPortLabel.Content=Translate("Port");
        NicknameLabel.Content=T("RP name","RP-Name");
        InvitationLabel.Content=T("Invitation code","Einladungscode");
        HostNameLabel.Content=T("Server name","Servername");
        LimitLabel.Content=T("Limit · 1–32","Plätze · 1–32");
        SecretLabel.Content=T("New invitation · at least 12 characters","Neue Einladung · mindestens 12 Zeichen");
        Remember.Content=T("Save","Speichern");
        Forget.Content=T("Remove","Entfernen");
        Ping.Content=T("Check server","Server prüfen");
        Cancel.Content=T("Cancel","Abbrechen");
        Leave.Content=T("Leave lobby","Lobby verlassen");
        Send.Content=T("Send","Senden");
        Hosting.Header=T("Host on this PC · loopback only","Auf diesem PC hosten · nur lokal");
        AutomationProperties.SetName(Logs,T("Server log","Serverprotokoll"));
        AutomationProperties.SetName(Message,Translate("Chat"));
        AutomationProperties.SetName(History,Translate("Chat"));
    }

    internal OnlineWindow(string data,Configuration? config=null,Action? checkGame=null)
    {
        folder=data;
        InitializeComponent();
        var ink=Logo.Lettering.Bounds;
        SixLogo.Width=SixLogo.Height*ink.Width/ink.Height;
        SetupDirectory();
        SetupFields();
        ConfigureSix(config,checkGame);
        SetupNetwork();
        LobbyTexts();
        Status.Text=PackageState();
        Address.TextChanged+=(_,_)=>EndpointChanged();
        Port.TextChanged+=(_,_)=>EndpointChanged();
        Tls.Checked+=(_,_)=>EndpointChanged();
        Tls.Unchecked+=(_,_)=>EndpointChanged();
        try {
            if(File.Exists(FavoritesFile)){
                var list=JsonSerializer.Deserialize<Endpoint[]>(File.ReadAllBytes(FavoritesFile))??throw new JsonException();
                foreach(var ep in list)(ep??throw new JsonException()).Validate();
                foreach(var ep in list)Favorites.Items.Add(ep);
            }
        } catch(Exception){
            favoritesBroken=true;
            BackupFavorites.Content=T("Back up and reset","Sichern und zurücksetzen");
            FavoriteError.Text=T("Chat favorites could not be read. The original file is protected.",
                "Chat-Favoriten sind nicht lesbar. Die Originaldatei bleibt geschützt.");
            BackupFavorites.Visibility=FavoriteError.Visibility=Visibility.Visible;
        }
        Loaded+=(_,_)=>{if(!browsing)ServerTitle.Focus();else if(selected!=null)PlayFeatured.Focus();else StartAction.Focus();};
        Refresh();
    }

    // A live session survives switching back to the launcher. Refresh only
    // captions and hints, never reconnect, reload credentials or attach handlers.
    internal void ApplyTexts() {
        Language=System.Windows.Markup.XmlLanguage.GetLanguage(LocaleTag);
        DirectoryTexts();
        ProfileTexts();
        HostingTexts();
        ApplyHostProfileTexts();
        FieldTexts();
        SixTexts();
        NetworkTexts();
        RunnerTexts();
        LobbyTexts();
        FriendCode.Tag=new FieldState(T("Friend ID","Freundes-ID"),FriendCode.Text.Length==0,"","");
        if(favoritesBroken){
            BackupFavorites.Content=T("Back up and reset","Sichern und zurücksetzen");
            FavoriteError.Text=T("Chat favorites could not be read. The original file is protected.",
                "Chat-Favoriten sind nicht lesbar. Die Originaldatei bleibt geschützt.");
        }
        DrawContacts();
        ShowRunner();
        Refresh();
    }

    void EndpointChanged()
    {
        if(!filling && Favorites.SelectedItem is Endpoint ep && (Address.Text!=ep.Host || Port.Text!=ep.Port.ToString() || Tls.IsChecked!=ep.Tls))
            Favorites.SelectedIndex=-1;
        Invitation.Clear();
        retry=false;
        Status.Text=T("Disconnected","Getrennt");
        Refresh();
    }

    void Refresh()
    {
        bool joined=client!=null,busy=request!=null;
        ShowBackend(joined,busy);
        Browser.Visibility=joined?Visibility.Collapsed:Visibility.Visible;
        Browser.IsEnabled=!busy;
        Remember.IsEnabled=!favoritesBroken;
        Forget.IsEnabled=!favoritesBroken && Favorites.SelectedItem!=null;
        Join.Content=retry?T("Reconnect","Neu verbinden"):T("Join lobby","Lobby beitreten");
        Join.Visibility=Ping.Visibility=joined || busy?Visibility.Collapsed:Visibility.Visible;
        Cancel.Visibility=busy?Visibility.Visible:Visibility.Collapsed;
        Room.Visibility=Leave.Visibility=joined?Visibility.Visible:Visibility.Collapsed;
        HostFields.Visibility=host==null?Visibility.Visible:Visibility.Collapsed;
        HostFields.IsEnabled=!busy && !joined;
        HostToggle.IsEnabled=!busy && (host!=null || !joined);
        HostToggle.Content=host==null?T("Start server","Server starten"):T("Stop server","Server stoppen");
        if(sixMode){
            HostStatus.Text=six is {Running:true,Address:not null} && !stoppingHost?
                InvitePanel.Visibility==Visibility.Visible?ServerTitle.Text.Trim()+"  ·  "+(OnlineHost?T("Public","Öffentlich"):six.Address):
                    T("Invitation unavailable · restart the server","Einladung nicht verfügbar · Server neu starten"):"";
            HostStatus.Visibility=HostStatus.Text==""?Visibility.Collapsed:Visibility.Visible;
            return;
        }
        HostStatus.Text=host==null?"":T("Local","Lokal")+$" · 127.0.0.1 · {host.Port}    {host.Count} / {Limit.Text}";
        HostStatus.Visibility=host==null?Visibility.Collapsed:Visibility.Visible;
    }

    Endpoint Target()
    {
        var ep=new Endpoint(Address.Text.Trim(),int.TryParse(Port.Text,out int p)?p:0,Tls.IsChecked==true);
        ep.Validate();
        return ep;
    }

    void SelectFavorite(object sender,SelectionChangedEventArgs e)
    {
        if(Favorites.SelectedItem is Endpoint ep){
            filling=true;
            Address.Text=ep.Host;Port.Text=ep.Port.ToString();Tls.IsChecked=ep.Tls;
            filling=false;
        }
        Refresh();
    }

    void BackupFavoritesClick(object sender,RoutedEventArgs e){
        if(!favoritesBroken || !Confirm(T("Keep the original as a backup and start a new favorites list?",
            "Original als Sicherung erhalten und neue Favoritenliste beginnen?")))return;
        try{
            var backup=FavoritesFile+"."+Guid.NewGuid().ToString("N")+".bak";
            File.Move(FavoritesFile,backup);
            favoritesBroken=false;
            BackupFavorites.Visibility=Visibility.Collapsed;
            FavoriteError.Text=T("Backup saved · ","Sicherung erstellt · ")+Path.GetFileName(backup);
            Refresh();
        }catch(Exception e2) when(e2 is IOException or UnauthorizedAccessException){
            FavoriteError.Text=T("Backup failed. Original protected.","Sicherung fehlgeschlagen. Original bleibt geschützt.");
        }
    }

    void SaveFavorites(Endpoint? add)
    {
        if(favoritesBroken)return;
        try {
            var list=Favorites.Items.Cast<Endpoint>().ToList();
            if(add==null)list.Remove((Endpoint)Favorites.SelectedItem);
            else if(!list.Contains(add))list.Add(add);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(FavoritesFile+".new",JsonSerializer.SerializeToUtf8Bytes(list));
            File.Move(FavoritesFile+".new",FavoritesFile,true);
            Favorites.Items.Clear();
            foreach(var item in list)Favorites.Items.Add(item);
            Favorites.SelectedItem=add;
        } catch(Exception){Status.Text=T("Could not save favorites.","Favoriten konnten nicht gespeichert werden.");}
    }

    void RememberClick(object s,RoutedEventArgs e){try{SaveFavorites(Target());}catch(Exception ex){Error(ex);}}
    void ForgetClick(object s,RoutedEventArgs e)=>SaveFavorites(null);

    void Error(Exception ex)
    {
        if(sixMode && ex is Rejected {Code:"six-hash" or "six-extra" or "six-missing" or "six-path"}){
            verified=false;
            Package.Clear();
        }
        Status.Text=ex switch {
            DirectoryClient.Failure or System.Net.Http.HttpRequestException=>NetworkMessage(ex),
            Rejected runner when RunnerMessage(runner.Code) is string message=>message,
            Rejected r=>r.Code switch {
                "six-cert"=>T("The server certificate does not match the fingerprint. Start blocked.",
                    "Serverzertifikat und Fingerabdruck stimmen nicht überein. Start gesperrt."),
                "six-table"=>T("Cannot verify the UDP port owner.","UDP-Portbesitzer konnte nicht geprüft werden."),
                "six-version"=>VersionError,
                "six-source"=>T("Use a local folder containing only sixm_host.dll, sixm.dll and sixm-server.exe (p11.196).",
                    "Lokalen Ordner nur mit sixm_host.dll, sixm.dll und sixm-server.exe (p11.196) wählen."),
                "six-existing"=>T("An import already exists. Open it or choose another package.",
                    "Import bereits vorhanden. Diesen öffnen oder anderes Paket wählen."),
                "six-profile"=>T("Unmanaged server configuration. Start blocked.","Fremde Serverkonfiguration. Start gesperrt."),
                "six-store"=>T("Cannot restore server saves. Check the last resources folder and store.json.",
                    "Spielstände nicht lesbar. Letzten Ressourcenordner und store.json prüfen."),
                "six-stale"=>T("Invitation expired. Stop the server and select the address again.",
                    "Einladung abgelaufen. Server stoppen und Adresse erneut wählen."),
                "six-bind"=>T("No active IPv4 connection. Check your connection and start the lobby again.","Keine aktive IPv4-Verbindung. Verbindung prüfen und Lobby erneut starten."),
                "six-listing"=>T("Public listing lost. Lobby stopped. Start it again to reconnect.","Öffentlicher Eintrag verloren. Lobby gestoppt. Zum Verbinden erneut starten."),
                "six-directory"=>T("Online profile required. Sign in to host a public lobby.","Für eine öffentliche Lobby bitte dein Online-Profil aktivieren."),
                "six-invite"=>T("Check IPv4, port, fingerprint and public address permission.","IPv4, Port, Fingerabdruck und Freigabe für öffentliche Adressen prüfen."),
                "six-missing"=>T("Missing SixM package or files. Select U6-SixM-p11.196.","SixM-Paket oder Dateien fehlen. U6-SixM-p11.196 auswählen."),
                "six-path"=>T("Use a separate local folder named U6-SixM-p11.196 without links.","Eigenen lokalen Ordner U6-SixM-p11.196 ohne Verknüpfungen verwenden."),
                "six-extra"=>T("Unexpected file in the mod or server folder.","Unerwartete Datei im Mod- oder Serverordner."),
                "six-hash"=>T("Package size or SHA-256 mismatch. Start blocked.","Dateigröße oder SHA-256 stimmt nicht. Start gesperrt."),
                "six-engine"=>T("The installed game must support SixM.","Zum Beitreten muss das installierte Spiel SixM unterstützen."),
                "six-disabled"=>T("LARP_NO_MODS=1 disables mods.","LARP_NO_MODS=1 deaktiviert Mods."),
                "six-collision"=>T("Other mods or a proxy are present in this runner.","Weitere Mods oder eine Proxy-DLL im Runner gefunden."),
                "six-autojoin"=>T("Autojoin is disabled in this SixM profile.","Automatischer Beitritt ist im SixM-Profil deaktiviert."),
                "six-port"=>T("UDP port unavailable. Choose another.","UDP-Port belegt. Anderen wählen."),
                "six-router"=>T("Router forwarding unavailable. Check UPnP and restart the server.",
                    "Routerfreigabe nicht verfügbar. UPnP prüfen und Server neu starten."),
                "six-wan"=>T("Public IPv4 missing or changed. Check the router and restart.",
                    "Öffentliche IPv4 fehlt oder hat sich geändert. Router prüfen und neu starten."),
                "six-cleanup"=>T("Check the U6 UDP rule in the router. Removal was not confirmed.",
                    "UDP-Freigabe für U6 am Router prüfen. Entfernung nicht bestätigt."),
                "six-host"=>T("SixM server unavailable.","SixM-Server nicht verfügbar."),
                "invite"=>T("Invitation rejected.","Falsche Einladung."),
                "full"=>T("Server full.","Server voll."),
                "active"=>T("This identity is already connected.","Diese Identität ist schon verbunden."),
                "name"=>T("RP name already reserved.","RP-Name bereits vergeben."),
                "version"=>T("Incompatible protocol version.","Inkompatible Protokollversion."),
                "address"=>T("Check host and port.","Adresse und Port prüfen."),
                "tls"=>T("Enable TLS for remote hosts.","Für entfernte Server TLS aktivieren."),
                "config"=>T("Check name, invitation, port and limit.","Name, Einladung, Port und Limit prüfen."),
                "rate"=>T("Too many messages.","Zu viele Nachrichten."),
                "label"=>T("Use 2–32 letters, digits, spaces or . - _","2–32 Zeichen aus Buchstaben, Zahlen, Leerzeichen oder . - _"),
                _=>T("Session refused or invalid data.","Sitzung abgelehnt oder ungültige Daten.")
            },
            System.Security.Authentication.AuthenticationException=>T("TLS or certificate failed.","TLS oder Zertifikat fehlerhaft."),
            FileNotFoundException when sixMode=>T("Check the U6 engine and game-dir.txt in the Ultimate 6 folder.",
                "U6-Engine und game-dir.txt im Ultimate 6-Ordner prüfen."),
            TimeoutException=>T("No server confirmation in time.","Server hat nicht rechtzeitig geantwortet."),
            OperationCanceledException=>request?.IsCancellationRequested==true?T("Cancelled","Abgebrochen"):T("Timed out","Zeitüberschreitung"),
            _=>T("Check connection, port and local files.","Verbindung, Port und lokale Dateien prüfen.")
        };
    }

    async Task Run(Func<CancellationToken,Task> action)
    {
        if(request!=null || closing)return;
        ProgressSteps.Children.Clear();
        ProgressBar.IsIndeterminate=true;
        using var cts=request=new();
        Refresh();
        (sixMode?SixCancel:Cancel).Focus();
        Status.Text=T("Please wait …","Bitte warten …");
        try {await action(cts.Token);}
        catch(Exception ex){Error(ex);}
        finally {
            request=null;Refresh();
            if(!closing){if(client!=null)Message.Focus();else if(sixMode)FocusGameAction();else Join.Focus();}
        }
    }

    void FocusGameAction()
    {
        if(six!=null && !SixPlay.IsEnabled)SixName.Focus();
        else if(SixPlay.IsEnabled)SixPlay.Focus();
        else if(!verified)ImportPackage.Focus();
        else if(remote)RemoteCommand.Focus();
        else SixHost.Focus();
    }

    void PingClick(object s,RoutedEventArgs e)=>operation=Run(async ct=>{
        var (p,ms)=await RpClient.Query(Target(),ct);
        Status.Text=$"{p.Name}   ·   {p.Count} / {p.Limit}   ·   {ms} ms";
    });

    void JoinClick(object s,RoutedEventArgs e)=>operation=Run(async ct=>{
        var ep=Target();
        string name=Nickname.Text.Trim(),invite=Invitation.Password;
        if(!Wire.Label(name))throw new Rejected("label");
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ep}\n{name}")));
        using var identity=await Task.Run(()=>Identity.Load(Path.Combine(folder,key+".private")),ct);
        var session=await RpClient.Connect(ep,identity,name,invite,ct);
        if(ct.IsCancellationRequested){await session.DisposeAsync();ct.ThrowIfCancellationRequested();}
        client=session;
        retry=true;
        History.Clear();Message.Clear();
        roster.Clear();roster.Add(session.Self.Id,session.Self);
        Status.Text=Translate("Lobby")+$"  ·  {session.Welcome.Name}  ·  #{session.Self.Id}";
        ShowRoster();
        _=Listen(session);
    });

    void ShowRoster()
    {
        Roster.Text=$"{roster.Count} / {client!.Welcome.Limit}    "+string.Join("   ·   ",
            roster.Values.Select(p=>p.Name+(p.Role=="moderator"?" (Mod)":"")));
    }

    static void Append(TextBox box,string line)
    {
        if(box.LineCount>150 || box.Text.Length>24000)box.Clear();
        box.AppendText(line+Environment.NewLine);
        box.ScrollToEnd();
    }

    async Task Listen(RpClient session)
    {
        string? failure=null;
        await foreach(var p in session.Events.ReadAllAsync()){
            if(session!=client)return;
            switch(p.Op){
                case "player" when p.Who is {Id:>0} who && Wire.Label(who.Name):
                    if(roster.Count>=32 && !roster.ContainsKey(who.Id))break;
                    roster[who.Id]=who;ShowRoster();break;
                case "left":roster.Remove(p.Id);ShowRoster();break;
                case "chat" or "announce" when Wire.Label(p.Name) && Wire.Chat(p.Text):
                    Append(History,(p.Op=="announce"?"★ ":"")+p.Name+"   "+p.Text);break;
                case "error": failure=p.Text;break;
            }
        }
        if(session!=client)return;
        await Disconnect();
        if(failure!=null)Error(new Rejected(failure));
    }

    async Task Disconnect()
    {
        var old=client;
        client=null;
        Refresh();
        Status.Text=T("Disconnected","Getrennt");
        if(old!=null)await old.DisposeAsync();
    }

    void LeaveClick(object s,RoutedEventArgs e)=>operation=Run(_=>Disconnect());
    void CancelClick(object s,RoutedEventArgs e)=>request?.Cancel();
    void ChatKey(object s,KeyEventArgs e){if(e.Key==Key.Enter){e.Handled=true;SendClick(s,e);}}
    async void SendClick(object s,RoutedEventArgs e)
    {
        if(client==null || !Wire.Chat(Message.Text))return;
        string text=Message.Text;Message.Clear();Message.Focus();
        bool announce=text.StartsWith("/announce ",StringComparison.Ordinal);
        if(announce && (roster.GetValueOrDefault(client.Self.Id)?.Role!="moderator" || !Wire.Chat(text[10..]))){
            Append(History,T("A moderator and a message are required.","Nur Moderatoren können eine Nachricht ankündigen."));
            return;
        }
        try {await client.Send(announce?new("announce",Text:text[10..]):new("chat",Text:text));}
        catch(Exception ex){Error(ex);}
    }

    void HostClick(object s,RoutedEventArgs e)=>operation=Run(async ct=>{
        if(host!=null){
            await StopHost();
            Status.Text=client==null?T("Server stopped","Server gestoppt"):Translate("Lobby")+$" · {client.Welcome.Name}";
            return;
        }
        if(!int.TryParse(HostPort.Text,out int port) || port is <1 or >65535 || !int.TryParse(Limit.Text,out int max))
            throw new Rejected("config");
        var options=new HostOptions(HostName.Text.Trim(),port,max,Path.Combine(folder,"u6-rp"),Secret.Password);
        host=await Task.Run(()=>new RpHost(options,line=>Dispatcher.InvokeAsync(()=>{
            line=line switch {
                _ when line.StartsWith("joined ")=>T("joined ","Beitritt ")+line[7..],
                _ when line.StartsWith("left ")=>T("left ","Verlassen ")+line[5..],
                _=>line
            };
            Append(Logs,line);Refresh();
        })),ct);
        if(ct.IsCancellationRequested){await StopHost();ct.ThrowIfCancellationRequested();}
        Address.Text="127.0.0.1";Port.Text=port.ToString();Tls.IsChecked=false;
        Invitation.Password=options.Invite;Secret.Clear();
        Append(Logs,T("Started","Gestartet")+" · "+options.Name);
        Status.Text=T("Ready to join locally.","Lokaler Beitritt bereit.");
    });

    async Task StopHost()
    {
        if(host==null)return;
        var old=host;host=null;
        await old.DisposeAsync();
        Append(Logs,T("Stopped","Gestoppt"));
        Refresh();
    }

    internal bool MoveFavorite(Key key)
    {
        if(Favorites.Items.Count==0 || key is not (Key.Up or Key.Down or Key.Home or Key.End))return false;
        int last=Favorites.Items.Count-1;
        Favorites.SelectedIndex=key switch{
            Key.Home=>0, Key.End=>last,
            _=>Math.Clamp(Favorites.SelectedIndex+(key==Key.Up?-1:1),0,last)
        };
        Favorites.ScrollIntoView(Favorites.SelectedItem);
        (Favorites.ItemContainerGenerator.ContainerFromIndex(Favorites.SelectedIndex) as ListBoxItem)?.Focus();
        return true;
    }

    void KeyPressed(object s,KeyEventArgs e)
    {
        if(Favorites.IsKeyboardFocusWithin && MoveFavorite(e.Key)){e.Handled=true;return;}
        if(e.Key!=Key.Escape)return;
        e.Handled=true;
        if(Filters.Visibility==Visibility.Visible){Filters.Visibility=Visibility.Collapsed;FilterButton.Focus();return;}
        if(gameActive){Status.Text=T("Quit U6 before closing.","Bitte zuerst U6 beenden.");return;}
        if(request!=null)request.Cancel();else ReturnFromPage();
    }
    internal Action? OnExit;
    void Close()=>ExitPage(null);
    internal async void ExitPage(Action? next)
    {
        if(finished)return;
        if(closing)return;
        if(gameActive){Status.Text=T("Quit the game before closing.","Bitte zuerst das Spiel beenden.");return;}
        closing=true;PanelRoot.IsEnabled=false;
        networkTimer.Stop();
        networkLifetime.Cancel();
        request?.Cancel();
        await Task.Yield();
        await operation;
        await Disconnect();
        await StopHost();
        await EndSix();
        await CloseDirectory();
        finished=true;OnExit?.Invoke();next?.Invoke();
    }
}
