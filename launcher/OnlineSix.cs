using System.Diagnostics;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using U6.Online;
using static Coast.Loc;

namespace Coast;

internal partial class OnlineWindow
{
    Configuration? configuration;
    Action? checkRunning;
    SixRuntime? six;
    bool sixMode=true,remote,gameActive,verified,replay,stoppingGame,stoppingHost;
    bool lanInterrupted;
    Process? game;
    string? lastFailure;
    (string Address,string Pin)? approvedTarget;

    void SixTexts() {
        SixTab.Content=T("Host","Hosten");
        JoinTab.ToolTip=T("Direct connect","Direkt verbinden");
        System.Windows.Automation.AutomationProperties.SetName(JoinTab,(string)JoinTab.ToolTip);
        LobbyTab.Content=Translate("Chat");
        ServerLabel.Content=T("Server name","Servername");
        SixLimitLabel.Content=T("Max players  ·  2–32","Maximale Spielerzahl  ·  2–32");
        SixNameLabel.Content=T("Player name","Spielername");
        Choose.Content=T("Choose folder","Ordner wählen");
        SixCancel.Content=T("Cancel","Abbrechen");
        CopyJoin.Content=T("Copy invitation","Einladung kopieren");
        RemoteLabel.Content=T("U6 invitation or SixM join command","U6-Einladung oder SixM-Join-Befehl");
        PublicJoin.Content=T("Allow a public server address","Öffentliche Serveradresse zulassen");
        TrustLabel.Text=T("I trust this host and its scripts.","Ich vertraue diesem Host und seinen Skripten.");
        StopGame.Content=T("Disconnect & quit U6","Trennen und U6 beenden");
        StopGame.ToolTip=T("To stay in the game, use F9 → disconnect.","Im Spiel bleiben mit F9 → disconnect.");
        SixBy.Text=T("by","von");
        InfoTab.Content=Translate("Info");
        PortCaption.Content=T("UDP Port","UDP-Port");
        System.Windows.Automation.AutomationProperties.SetName(SixPort,(string)PortCaption.Content);
        System.Windows.Automation.AutomationProperties.SetName(SixTitle,"SixM "+SixBy.Text+" Ultimate 6 (Beta)");
    }

    void ConfigureSix(Configuration? config,Action? checkGame)
    {
        configuration=config;
        checkRunning=checkGame;
        SixTexts();
        PublicJoin.Click+=(_,_)=>ChangedTarget();
        RemoteCommand.TextChanged+=(_,_)=>{joiningId=null;PublicJoin.IsChecked=false;ChangedTarget();};
        Trust.Checked+=(_,_)=>{
            if(Trust.IsEnabled)approvedTarget=SixRuntime.Invitation(RemoteCommand.Text,PublicJoin.IsChecked==true);
        };
        Trust.Click+=(_,_)=>Refresh();
        foreach(var field in new[]{SixName,ServerTitle,SixPort,SixLimit,Description})
            field.TextChanged+=(_,_)=>Refresh();
        DataObject.AddCopyingHandler(SixJoin,(_,e)=>{
            try {
                HostInvitation();
                // WPF has already prepared the payload. The selection may now belong to a newer session.
                if(e.DataObject.GetData(DataFormats.UnicodeText) is not string text || text.Length==0 || text!=SixJoin.SelectedText){
                    e.CancelCommand();
                    InviteHint.Text=T("Copy cancelled. Copy the current invitation again.",
                        "Kopieren abgebrochen. Die aktuelle Einladung erneut kopieren.");
                }
            }
            catch(Exception ex){e.CancelCommand();Error(ex);}
        });
    }

    void ChangedTarget()
    {
        LinkResult.Text="";
        replay=false;
        Trust.IsChecked=false;
        if(!gameActive && request==null)Status.Text=PackageState();
        Refresh();
    }

    void SelectRoute(bool join)
    {
        if(request!=null || six!=null || host!=null)return;
        LinkResult.Text="";
        if(joiningId!=null)RemoteCommand.Clear();
        joiningId=null;
        browsing=false;
        replay=false;
        sixMode=true;
        remote=join;
        PublicJoin.IsChecked=Trust.IsChecked=false;
        hostBind="";
        Status.Text=PackageState();
        Refresh();
        SixView.ScrollToTop();
        (join?RemoteCommand:ServerTitle).Focus();
    }

    Func<IEnumerable<(string Ip,string Name)>> interfaces=SixRuntime.Interfaces;

    (string Ip,string Name)[] ReadLan()
    {
        try {return SixRuntime.LanAddresses(interfaces());}
        catch(System.Net.NetworkInformation.NetworkInformationException){return [];}
    }

    bool Available(string ip)=>ip=="127.0.0.1" || ReadLan().Any(a=>a.Ip==ip);

    bool PreviewTarget()
    {
        bool code=RemoteCommand.Text.TrimStart().StartsWith("U6-",StringComparison.OrdinalIgnoreCase);
        Redeem.Visibility=code?Visibility.Visible:Visibility.Collapsed;
        if(code){
            TargetHint.Text=Connected?T("Resolve the code, then check the host.","Code auflösen und anschließend Host prüfen."):
                T("Enable your device profile in Settings to use a code.","Für einen Code das Geräteprofil in den Einstellungen aktivieren.");
            Redeem.IsEnabled=Connected && !networkBusy && request==null;
            return false;
        }
        if(string.IsNullOrWhiteSpace(RemoteCommand.Text)){
            TargetHint.Text=T("Compare the fingerprint with the host before joining.",
                "Vor dem Beitritt den Fingerabdruck mit dem Host abgleichen.");
            return false;
        }
        try {
            var target=SixRuntime.Invitation(RemoteCommand.Text,PublicJoin.IsChecked==true);
            string title=SixRuntime.Unpack(RemoteCommand.Text).Title;
            string ip=target.Address.Split(':')[0];
            string kind=ip=="127.0.0.1"?T("This PC only","Nur dieser PC"):SixRuntime.Private(ip)?"LAN":T("Public","Öffentlich");
            string version=title==""?T("Version unknown","Version unbekannt"):title+" · "+SixRuntime.Release;
            TargetHint.Text=$"{version}   /   {kind}  {target.Address}   /   SHA-256  {target.Pin[..6]}…{target.Pin[^6..]}";
            if(approvedTarget is {} prior && prior.Address==target.Address && prior.Pin!=target.Pin)
                TargetHint.Text+="\n"+T("Fingerprint changed. Compare the full value with the host.",
                    "Fingerabdruck geändert. Den vollständigen Wert mit dem Host abgleichen.");
            else if(ip=="127.0.0.1")
                TargetHint.Text+="\n"+T("For another PC, ask the host for a LAN invitation.",
                    "Für einen anderen PC eine LAN-Einladung vom Host anfordern.");
            return true;
        }catch(Rejected ex){
            bool publicTarget=false,sharedNetwork=false;
            if(PublicJoin.IsChecked!=true && ex.Code=="six-invite"){
                try {
                    var ip=SixRuntime.Invitation(RemoteCommand.Text,true).Address.Split(':')[0];
                    publicTarget=RouterLease.PublicIPv4(ip);
                    sharedNetwork=!publicTarget;
                }
                catch(Rejected){}
            }
            TargetHint.Text=sharedNetwork?T("Direct route outside private LAN ranges. Allow the address below only if you know this network. Not available for public listings.",
                "Direkte Route außerhalb privater LAN-Bereiche. Adresse unten nur bei bekanntem Netz zulassen. Keine öffentliche Listung."):
                publicTarget?T("Internet invitation. Allow the public address below, then check the fingerprint.",
                "Internet-Einladung. Unten die öffentliche Adresse zulassen, dann den Fingerabdruck prüfen."):
                ex.Code=="six-version"?VersionError:
                T("Check invitation, port, fingerprint and public address permission.",
                  "Einladung, Port, Fingerabdruck und Freigabe für öffentliche Adressen prüfen.");
            return false;
        }
    }

    static string VersionError=>T("Incompatible invitation. Use p11.196, protocol 11, build 191.",
        "Einladung inkompatibel. Benötigt wird p11.196, Protokoll 11, Build 191.");

    void ShowBackend(bool joined,bool busy)
    {
        UpdateScene(joined);
        ServiceBar.Visibility=browsing?Visibility.Collapsed:Visibility.Visible;

        GameActions.Visibility=SixView.Visibility=sixMode && !browsing?Visibility.Visible:Visibility.Collapsed;
        LobbyView.Visibility=!sixMode && !joined?Visibility.Visible:Visibility.Collapsed;
        Boundary.Visibility=browsing || joined?Visibility.Collapsed:Visibility.Visible;
        Backends.Visibility=joined?Visibility.Collapsed:Visibility.Visible;
        SixTab.Tag=!browsing && sixMode && !remote?"active":"inactive";
        JoinTab.Tag=!browsing && sixMode && remote?"active":"inactive";
        LobbyTab.Tag=sixMode?"inactive":"active";
        Backends.IsEnabled=!busy && six==null && host==null;
        ProfileShortcut.IsEnabled=Backends.IsEnabled && !joined && !closing;
        System.Windows.Controls.ToolTipService.SetShowOnDisabled(ProfileShortcut,true);
        ProfileShortcut.ToolTip=ProfileShortcut.IsEnabled?System.Windows.Automation.AutomationProperties.GetName(ProfileShortcut):
            T("Finish the current session first.","Zuerst die aktuelle Sitzung beenden.");
        JoinTab.IsEnabled=Backends.IsEnabled;
        Backends.Opacity=Backends.IsEnabled?1:0.65;
        if(!sixMode){
            Boundary.Text=T("U6 RP v1 · Text chat only. No game connection.","U6 RP v1 · Nur Textchat, keine Spielverbindung.");
            return;
        }
        bool ready=six?.Running==true && six.Pin!=null && !stoppingHost;
        bool canJoin=ready && InvitePanel.Visibility==Visibility.Visible;
        TunnelPanel.Visibility=canJoin && connectPackage && six?.InternetAddress==null && !gameActive
            ?Visibility.Visible:Visibility.Collapsed;
        TunnelPanel.IsEnabled=!busy;
        bool valid=remote && PreviewTarget();
        ConfigureProbe(valid,busy);
        Trust.IsEnabled=valid && !busy;
        Choose.IsEnabled=ReimportPackage.IsEnabled=ImportPackage.IsEnabled=!busy && six==null;
        bool imported=Directory.Exists(SixRuntime.ImportPath(folder));
        ReimportPackage.Visibility=ShowIf(imported);
        ReimportPackage.Content=T("Reimport files","Neu importieren");
        ImportPackage.Content=imported?T("Open import","Import öffnen"):T("Import files","Dateien importieren");
        ImportPackage.ToolTip=imported?SixRuntime.ImportPath(folder):
            T("Local sixm_host.dll, sixm.dll and sixm-server.exe","Lokale sixm_host.dll, sixm.dll und sixm-server.exe");
        string edition=connectPackage?"SixM by Ultimate 6 · Connect ("+SixRuntime.Release+")":"SixM by Ultimate 6 ("+SixRuntime.Release+")";
        PackageLabel.Text=verified?edition+T(" · SHA-256 verified"," · SHA-256 geprüft"):
            F("SixM by Ultimate 6 ({0}) required","SixM by Ultimate 6 ({0}) erforderlich",SixRuntime.Release);
        Package.Visibility=verified?Visibility.Visible:Visibility.Collapsed;
        SixInfo.Text=verified?"":imported?T("Open the saved import to check its files before starting.",
            "Öffne den vorhandenen Import, um die Dateien vor dem Start zu prüfen."):
            T("Import sixm_host.dll, sixm.dll and sixm-server.exe together or select the prepared package folder.",
            "Importiere sixm_host.dll, sixm.dll und sixm-server.exe zusammen oder wähle den fertigen Paketordner.");
        SixInfo.Visibility=verified?Visibility.Collapsed:Visibility.Visible;
        bool showPackage=six==null && !gameActive;
        PackageDetails.Visibility=ShowIf(showPackage && verified && !remote);
        PackageDetails.Content=T("SixM files · verified","SixM-Dateien · geprüft");
        SixHelp.Visibility=ShowIf(showPackage && (!verified || remote || PackageDetails.IsChecked==true));
        RemoteGroup.Visibility=remote?Visibility.Visible:Visibility.Collapsed;
        HostSetup.Visibility=!remote && six==null?Visibility.Visible:Visibility.Collapsed;
        HostSetup.IsEnabled=RemoteGroup.IsEnabled=SixName.IsEnabled=!busy;
        bool validPort=int.TryParse(SixPort.Text,out int p) && p is >=1024 and <=65535;
        bool validLimit=int.TryParse(SixLimit.Text,out int n) && n is >=2 and <=32;
        bool titleOk=ValidHostListing();
        bool nameOk=Wire.Label(SixName.Text.Trim());
        FieldHint.Text=OtherGameRunning?T("Game running. You can browse servers now and join after quitting.","Spiel läuft. Du kannst Server ansehen und nach Spielende beitreten."):
            gameActive?T("F3 · Players and ping on U6 hosts     /     F9 → disconnect to leave the session",
            "F3 · Spieler und Ping auf U6-Hosts     /     F9 → disconnect zum Trennen"):
            !nameOk && SixName.Text.Length==0 && (ready || valid)?
                T("Enter your player name to join.","Gib zum Beitreten deinen Spielernamen ein."):
            T("SixM keeps online data separate from single player.",
                "SixM speichert Online-Daten getrennt vom Einzelspieler.");
        FieldHint.Visibility=FieldHint.Text==""?Visibility.Collapsed:Visibility.Visible;
        SixHost.Visibility=!remote && (six==null || ready)?Visibility.Visible:Visibility.Collapsed;
        SixHost.IsEnabled=!remote && (ready?(!busy || gameActive):
            !busy && !networkBusy && verified && (NeedsProfile?directory!=null:validPort && validLimit && titleOk));
        SixHost.Tag=six==null?"start":"stop";
        SixHost.Content=six!=null?T("Stop lobby","Lobby stoppen"):NeedsProfile?
            T("Online profile","Online-Profil"):T("Start lobby","Lobby starten");
        SixPlay.Visibility=!gameActive && (remote || ready)?Visibility.Visible:Visibility.Collapsed;
        SixPlay.IsEnabled=!OtherGameRunning && !busy && !gameActive &&  nameOk && verified && (remote?valid && Trust.IsChecked==true:canJoin);
        SixPlay.Content=replay?T("Reconnect in U6","Neu verbinden in U6"):T("Start U6 and join","U6 starten und beitreten");
        SixCancel.Visibility=busy && !gameActive?Visibility.Visible:Visibility.Collapsed;
        F9Copy.Content=T("Copy F9 command","F9-Befehl kopieren");
        F9Copy.Visibility=gameActive && (remote || canJoin)?Visibility.Visible:Visibility.Collapsed;
        StopGame.Visibility=gameActive?Visibility.Visible:Visibility.Collapsed;
        StopGame.IsEnabled=game!=null && !stoppingGame;
        Boundary.Text=remote?T("SixM checks the server certificate and loads the host’s scripts.",
            "SixM prüft das Serverzertifikat und lädt die Skripte des Hosts."):
            T("Public lobby · Players can see your IP address.","Öffentliche Lobby · Spieler können deine IP-Adresse sehen.");
    }

    string PackageState()=>!verified?T("No verified SixM package selected.","Kein geprüftes SixM-Paket ausgewählt."):
        six is {Running:true}?T("Server running","Server läuft"):
        remote?T("Package verified · not connected","Paket geprüft · nicht verbunden"):
        NeedsProfile?T("Online profile required","Online-Profil erforderlich"):
            T("Ready to host","Bereit zum Hosten");

    void OpenSix(object sender,RoutedEventArgs e)
    {
        SelectRoute(false);
        if(!browsing && !remote && !verified && Directory.Exists(SixRuntime.ImportPath(folder)))SelectPackage(true);
    }
    void OpenJoin(object sender,RoutedEventArgs e)
    {
        SelectRoute(true);
        if(!browsing && remote && !verified && Directory.Exists(SixRuntime.ImportPath(folder)))SelectPackage(true);
    }
    void OpenLobby(object sender,RoutedEventArgs e)
    {
        joiningId=null;browsing=false;sixMode=false;Status.Text=T("Disconnected","Getrennt");Refresh();Address.Focus();
    }

    bool selecting;
    void ChooseClick(object sender,RoutedEventArgs e)=>SelectPackage(false);
    void ImportClick(object sender,RoutedEventArgs e)=>SelectPackage(true);

    void ReimportClick(object sender,RoutedEventArgs e){
        if(Confirm(T("Reimport the selected edition? Existing binaries will be backed up. Your profile stays in place.",
            "Gewählte Ausgabe neu importieren? Vorhandene Programmdateien werden gesichert. Dein Profil bleibt erhalten.")))
            SelectPackage(true,true);
    }
    void SelectPackage(bool import,bool repair=false)
    {
        if(selecting || request!=null || closing || six!=null)return;
        selecting=true;
        try {
            string path=SixRuntime.ImportPath(folder);
            bool reuse=import && !repair && Directory.Exists(path);
            if(!reuse){
                var dialog=new OpenFolderDialog{Title=import
                    ?T("p11.196 · Folder with sixm_host.dll, sixm.dll and sixm-server.exe",
                       "p11.196 · Ordner mit sixm_host.dll, sixm.dll und sixm-server.exe")
                    :T("Select U6-SixM-p11.196","U6-SixM-p11.196 wählen")};
                if(dialog.ShowDialog(Window.GetWindow(this))!=true)return;
                path=dialog.FolderName;
            }
            operation=Run(async ct=>{
                verified=connectPackage=false;
                LinkResult.Text="";
                Package.Clear();
                Refresh();
                Progress(0,T("Check package and hashes","Paket und Prüfsummen prüfen"));
                Status.Text=import && !reuse?T("Checking and importing p11.196 …","Prüfe und importiere p11.196 …")
                    :T("Checking p11.196 …","Prüfe p11.196 …");
                var selected=await Task.Run(()=>{
                    string target=repair?SixRuntime.Reimport(path,folder,ct):
                        import && !reuse?SixRuntime.Import(path,folder,ct):path;
                    using var check=SixRuntime.Verify(target);
                    return (target,check.IsConnect);
                },ct);
                ct.ThrowIfCancellationRequested();
                connectPackage=selected.IsConnect;
                Package.Text=selected.target;
                Package.CaretIndex=selected.target.Length;
                Package.ScrollToEnd();
                verified=true;
                Status.Text=PackageState();
            });
        } finally {selecting=false;}
    }

    bool ValidHostListing()=>Wire.Label(ServerTitle.Text.Trim()) && !DirectoryClient.PrivateLabel(ServerTitle.Text) &&
        HostDescriptionError(Description.Text).Length==0;

    void SixHostClick(object sender,RoutedEventArgs e)
    {
        if(gameActive && six is {} active && !stoppingHost){
            _=StopDuringGame(active);
            return;
        }
        if(six==null && OnlineHost){
            if(!verified || request!=null || networkBusy || remote || browsing || !sixMode || closing)return;
            if(NeedsProfile){ShowProfile(false);PlayerName.Focus();return;}
            if(!Confirm(T("Start a public lobby? SixM will request a temporary UDP port on your router. Registered players can see the lobby details and request your public IP, port and certificate fingerprint. Anyone with the invitation can connect.",
                "Öffentliche Lobby starten? SixM fordert eine temporäre UDP-Freigabe an. Registrierte Spieler sehen die Lobbydetails und können deine öffentliche IP, den Port und den Zertifikatsfingerabdruck abrufen. Jeder mit der Einladung kann beitreten.")))return;
        }
        operation=Run(async ct=>{
            if(six is {} current){await EndSix();if(!current.CleanupWarning)Status.Text=PackageState();return;}
            string path=Package.Text,title=ServerTitle.Text.Trim();
            if(remote || !verified || !ValidHostListing() || !int.TryParse(SixPort.Text,out int port) || port is <1024 or >65535 ||
                !int.TryParse(SixLimit.Text,out int slots) || slots is <2 or >32)
                throw new Rejected("config");
            if(OnlineHost && !Connected)throw new Rejected("six-directory");
            HostProgress(0);
            Status.Text=T("Preparing the lobby …","Lobby wird vorbereitet …");
            string bind=OnlineHost?await Task.Run(OnlineBind,ct):"127.0.0.1";
            hostBind=bind;
#if DEBUG
            if(fixtureMode!=null)six=SixRuntime.TestSession(folder,fixtureMode);
            else
#endif
            six=await Task.Run(()=>SixRuntime.Verify(path),ct);
            try {
                HostProgress(1);
                await six.StartHost(folder,port,slots,bind,ct,title);
                ct.ThrowIfCancellationRequested();
                if(!Available(bind))throw new Rejected("six-bind");
                if(OnlineHost){
                    HostProgress(2);
                    var session=six;
                    await session.OpenInternet(bind,port,ct,async ()=>{
                        // A pre-existing rule is only usable if our public endpoint answers with this server's pin.
                        if(!connectPackage || directory==null)return null;
                        string local=SixRuntime.Share(title,session.Address!,session.Pin!);
                        string forwarded=await directory.Forwarded(local,ct);
                        if(await SixRuntime.Probe(path,forwarded,true,ct)==null)return null;
                        return SixRuntime.Invitation(forwarded,true).Address;
                    });
                    ct.ThrowIfCancellationRequested();
                    HostProgress(3);
                    string invite=GuestInvitation(session.Address!,session.Pin!);
                    await PublishLobby(invite,slots,Description.Text.Trim(),ct,()=>
                        six==session && session.InternetAddress!=null && !session.RouterLost && session.Bound() && Available(bind));
                }
                ShowInvitation(six.Address!,six.Pin!);
                replay=false;
                Status.Text=OnlineHost?T("Public lobby listed · external join not tested","Lobby öffentlich gelistet · externer Beitritt ungeprüft"):
                    T("Server ready · UDP and certificate verified","Server bereit · UDP und Zertifikat geprüft");
                _=ObserveSix(six);
            } catch(DirectoryClient.Failure e) when(e.Code==401){
                await EndSix();
                directory?.RequireRegistration();
                snapshot=null;
                networkTimer.Stop();
                DrawNetwork();
                throw;
            } catch {await EndSix();throw;}
        });
    }

    async Task StopDuringGame(SixRuntime session)
    {
        stoppingHost=true;
        ClearInvitation();
        Refresh();
        Status.Text=T("Stopping server …","Server wird gestoppt …");
        try {
            await session.StopHost();
            if(session.CleanupWarning)Error(new Rejected("six-cleanup"));
            else if(six==session)Status.Text=T("Server stopped. Quit U6 to host again.","Server gestoppt. Zum erneuten Hosten U6 beenden.");
        }catch(Exception e){Error(e);}
        finally {stoppingHost=false;Refresh();}
    }

    string GuestInvitation(string address,string pin)
    {
        if(six?.RouterLost==true)throw new Rejected("six-router");
        if(OnlineHost && six!=null && six.InternetAddress==null)throw new Rejected("six-wan");
        return SixRuntime.GuestShare(ServerTitle.Text.Trim(),address,pin,six?.InternetAddress);
    }

    void ShowInvitation(string address,string pin)
    {
        lanInterrupted=false;
        bool local=address.StartsWith("127.0.0.1:",StringComparison.Ordinal);
        SixJoin.Text=GuestInvitation(address,pin);
        bool internet=six?.InternetAddress!=null;
        InviteTitle.Text=internet?T("Online lobby","Online-Lobby"):local?T("This PC only","Nur dieser PC"):T("LAN invitation","LAN-Einladung");
        InviteHint.Text=internet?T("Players can also paste this invitation under Direct connect. Stop the lobby to end hosting.",
            "Spieler können diese Einladung auch unter Direkt verbinden einfügen. Lobby stoppen beendet das Hosting."):local
            ?T("For guests, stop the server, choose a LAN address and restart.",
               "Für Gäste den Server stoppen, eine LAN-Adresse wählen und neu starten.")
            :T("Share privately. Guests paste the full line under Join. Anyone who can reach the server can join.",
               "Privat teilen und unter Beitreten einfügen. Wer den Server erreicht, kann beitreten.");
        UseTunnel.Content=T("Use my own UDP tunnel","Eigenen UDP-Tunnel verwenden");
        VerifyTunnel.Content=T("Test & copy","Prüfen & kopieren");
        TunnelInfo.Text=T("Enter the public IPv4:port of a tunnel already forwarding UDP to this server. The test contacts that endpoint. Only the tunnel address goes in this invitation.",
            "Öffentliche IPv4:Port eines bereits eingerichteten UDP-Tunnels zu diesem Server eingeben. Der Test kontaktiert diese Adresse. Die Einladung enthält nur die Tunneladresse.");
        InvitePanel.Visibility=Visibility.Visible;
        ShowSharing();
        SixHelp.Visibility=Visibility.Collapsed;
        SixView.ScrollToTop();
    }

    void ClearInvitation()
    {
        lanInterrupted=false;
        InvitePanel.Visibility=Visibility.Collapsed;
        UseTunnel.IsChecked=false;
        TunnelEndpoint.Clear();
        TunnelSetup.Visibility=Visibility.Collapsed;
        TunnelStatus.Text="";
        Withdraw();
        SixJoin.Clear();
        InviteHint.Text="";
    }

    void CopyJoinClick(object sender,RoutedEventArgs e)
    {
        try {CopyInvitation(Clipboard.SetText);}
        catch(Exception ex){Error(ex);}
    }

    void InvalidateInvitation()
    {
        ClearInvitation();
        Refresh();
        Error(new Rejected("six-stale"));
    }

    string HostInvitation()
    {
        if(!stoppingHost && six is {Running:true,Address:{} address,Pin:{} pin} session){
            string current=ValidateInvitation(address,pin);
            if(session.Bound())return current;
        }
        InvalidateInvitation();
        throw new Rejected("six-stale");
    }

    string ValidateInvitation(string address,string pin)
    {
        string expected=GuestInvitation(address,pin);
        if(InvitePanel.Visibility==Visibility.Visible && SixJoin.Text==expected &&
            int.TryParse(SixPort.Text,out int port) && address==$"{hostBind}:{port}"){
            if(Available(hostBind))return expected;
            SuspendLan();
            throw new Rejected("six-stale");
        }
        InvalidateInvitation();
        throw new Rejected("six-stale");
    }

    string LocalInvitation()
    {
        HostInvitation();
        return SixRuntime.Share(ServerTitle.Text.Trim(),six!.Address!,six.Pin!);
    }

    void CopyInvitation(Action<string> copy)=>WriteInvitation(HostInvitation(),copy);

    void WriteInvitation(string invitation,Action<string> copy)
    {
        try {
            copy(invitation);
            InviteHint.Text=SixRuntime.Invitation(invitation,true).Address.StartsWith("127.0.0.1:",StringComparison.Ordinal)
                ?T("Copied · only valid on this PC.","Kopiert · nur auf diesem PC gültig.")
                :T("Copied · paste the full line under Join.","Kopiert · unter Beitreten die ganze Zeile einfügen.");
        } catch(ExternalException){
            SixJoin.Focus();
            SixJoin.SelectAll();
            InviteHint.Text=T("Clipboard busy. Press Ctrl+C to copy.","Zwischenablage belegt. Mit Strg+C kopieren.");
        }
    }

    void SuspendLan()
    {
        ClearInvitation();
        lanInterrupted=true;
        Refresh();
        Status.Text=T("LAN lost. Waiting for the same address. Restart if it changed.",
            "LAN unterbrochen. Warte auf dieselbe Adresse. Bei neuer IP Server neu starten.");
    }

    void UpdateLan(string address,string pin,bool available)
    {
        if(!available){
            if(!lanInterrupted)SuspendLan();
            return;
        }
        if(!lanInterrupted || !int.TryParse(SixPort.Text,out int port) || address!=$"{hostBind}:{port}")return;
        ShowInvitation(address,pin);
        Refresh();
        Status.Text=T("LAN address restored. Check the game connection in F9.",
            "LAN-Adresse wieder da. Spielverbindung mit F9 prüfen.");
    }

    async Task ObserveSix(SixRuntime session)
    {
        var exit=session.ServerExit();
        try {
            while(!exit.IsCompleted){
                await Task.WhenAny(exit,Task.Delay(2000));
                if(six!=session || stoppingHost)return;
                bool? available=null;
                if(!exit.IsCompleted && session.Running && (InvitePanel.Visibility==Visibility.Visible || lanInterrupted) &&
                   hostBind!="127.0.0.1"){
                    string selected=hostBind;
                    available=await Task.Run(()=>Available(selected));
                    if(six!=session || stoppingHost)return;
                }
                if(exit.IsCompleted || !session.Running)break;
                if(OnlineHost && (available==false || advertised==null || !Connected || session.InternetAddress==null || session.RouterLost)){
                    string reason=session.RouterLost? "six-router":available==false?"six-bind":"six-listing";
                    ClearInvitation();
                    await session.StopHost();
                    if(six==session && !gameActive)await EndSix();
                    Error(new Rejected(session.CleanupWarning?"six-cleanup":reason));
                    return;
                }
                if(!session.Bound()){
                    ClearInvitation();
                    Status.Text=T("Server lost its UDP port.","Server hat den UDP-Port verloren.");
                    await session.StopHost();
                    if(six==session && !gameActive)await EndSix();
                    return;
                }
                if(available is bool present && session.Address is {} address && session.Pin is {} pin)
                    UpdateLan(address,pin,present);
            }
            if(six!=session || stoppingHost)return;
            ClearInvitation();
            Status.Text=T("SixM server exited.","SixM-Server beendet.");
            if(!gameActive)await EndSix();
        }catch(Exception e){
            if(six!=session)return;
            ClearInvitation();Error(e);
            try{await session.StopHost();}catch(Exception stop){Error(stop);}
            if(!gameActive){six=null;session.Dispose();}
        }finally {Refresh();}
    }

    async Task EndSix()
    {
        if(six==null)return;
        using var session=six;
        six=null;
        ClearInvitation();
        await session.StopHost();
        if(session.CleanupWarning)Error(new Rejected("six-cleanup"));
        hostBind="";
    }

    void F9Click(object sender,RoutedEventArgs e)
    {
        if(!gameActive)return;
        try {
            var target=SixRuntime.Invitation(remote?RemoteCommand.Text:LocalInvitation(),remote && PublicJoin.IsChecked==true);
            Clipboard.SetText($"join {target.Address} {target.Pin}");
            FieldHint.Text=T("Copied. Paste into the SixM console with F9.","Kopiert. Mit F9 in der SixM-Konsole einfügen.");
        }catch(ExternalException){
            FieldHint.Text=T("Clipboard busy. Try again.","Zwischenablage belegt. Erneut versuchen.");
        }catch(Rejected ex){Error(ex);}
    }

    void StopGameClick(object sender,RoutedEventArgs e)
    {
        // Only ask the U6 child created by this window to close normally.
        // Never kill a game or target a process found by name.
        if(!gameActive || game==null || stoppingGame)return;
        try {
            game.Refresh();
            if(!game.HasExited && game.CloseMainWindow()){
                stoppingGame=true;
                Status.Text=T("Confirm exit in U6 if prompted.","Beenden bei Bedarf in U6 bestätigen.");
                _=AllowRetry(game);
            }else Status.Text=T("Quit U6 in the game or use F9 → disconnect.","U6 im Spiel beenden oder F9 → disconnect verwenden.");
        }catch(InvalidOperationException){return;}
        catch(System.ComponentModel.Win32Exception){Status.Text=T("Quit U6 in the game.","U6 im Spiel beenden.");}
        Refresh();
    }

    async Task AllowRetry(Process child)
    {
        await Task.Delay(5000);
        if(game!=child)return;
        stoppingGame=false;Refresh();
    }

    void SixPlayClick(object sender,RoutedEventArgs e)=>operation=Run(async ct=>{
        if(OtherGameRunning || configuration==null || !verified || (remote?Trust.IsChecked!=true:six?.Bound()!=true))
            throw new Rejected("six-host");
        checkRunning?.Invoke();
        string path=Package.Text;
        string name=SixName.Text.Trim();
        string invitation=remote?RemoteCommand.Text:LocalInvitation();
        LaunchProgress(0);
        Status.Text=T("Checking SixM, game runtime and invitation …","Prüfe SixM, Spielstart und Einladung …");
        using var remoteFiles=remote?await Task.Run(()=>SixRuntime.Verify(path),ct):null;
        var session=remoteFiles??six??throw new Rejected("six-host");
        bool allowPublic=remote && PublicJoin.IsChecked==true;
        if(remote && SixRuntime.Invitation(invitation,allowPublic)!=approvedTarget)throw new Rejected("six-invite");
        LaunchProgress(1);
        using var runnerLock=await Task.Run(()=>LockRunner(),ct);
        var plan=await Task.Run(()=>session.GamePlan(configuration,folder,name,invitation,allowPublic,runnerPath,gamePath),ct);
        ct.ThrowIfCancellationRequested();
        if(!remote && (session!=six || invitation!=LocalInvitation()))throw new Rejected("six-host");
        checkRunning?.Invoke();
#if DEBUG
        if(verifyPlan!=null){verifyPlan(plan);return;}
#endif
        LaunchProgress(2);
        using var child=Process.Start(plan)??throw new Rejected("six-engine");
        game=child;
        try {
            var exit=Task.WhenAll(ObserveLoader(child),child.StandardOutput.BaseStream.CopyToAsync(Stream.Null),child.WaitForExitAsync());
            await TrackGame(exit,()=>child.ExitCode,plan.Environment["SIXM_HOST_LOG"]!,remote?null:session);
        }finally {game=null;stoppingGame=false;replay=true;}
    });

    internal static bool? LoaderResult(string line)
    {
        if(line.StartsWith("Mod sixm_host loaded (",StringComparison.Ordinal))return true;
        if(line.StartsWith("Mod sixm_host did not load (Windows error ",StringComparison.Ordinal))return false;
        return null;
    }

    async Task ObserveLoader(Process child)
    {
        // Keep draining stderr even after the mod result. No paths, user
        // messages, fingerprints or other engine output are forwarded.
        while(await child.StandardError.ReadLineAsync().ConfigureAwait(false) is string line){
            if(LoaderResult(line) is not bool loaded)continue;
            await Dispatcher.InvokeAsync(()=>{
                if(game!=child || !gameActive)return;
                if(!loaded){
                    lastFailure=T("The game could not load sixm_host.dll. Check VC++ x64.","Das Spiel konnte sixm_host.dll nicht laden. VC++ x64 prüfen.");
                    Status.Text=lastFailure;
                }else if(!clientReported)
                    Status.Text=T("The game loaded the host DLL · waiting for SixM","Das Spiel hat die Host-DLL geladen · warte auf SixM");
            });
        }
    }

    internal bool Playing=>gameActive;
    internal Action<bool>? GameActivity;
    internal bool OtherGameRunning { get; private set; }
    internal void SetOtherGame(bool active) {
        OtherGameRunning=active;
        Refresh();
    }

    bool clientReported;
    async Task TrackGame(Task exit,Func<int> exitCode,string path,SixRuntime? local)
    {
        gameActive=true;GameActivity?.Invoke(true);clientReported=false;lastFailure=null;Refresh();
        SixCancel.Visibility=Visibility.Collapsed;
        Status.Text=T("U6 launched · waiting for SixM","U6 gestartet · warte auf SixM");
        try {
            await WatchGame(exit,path,local);
            await exit;
            Status.Text=(lastFailure==null?"":lastFailure+" · ")+T("U6 exited · code ","U6 beendet · Code ")+exitCode();
        } finally {
            gameActive=false;
            GameActivity?.Invoke(false);
            if(local is {Running:false})await EndSix();
        }
    }

    enum JoinPhase { Loading, Connecting, Retrying, Connected, Disconnected, Failed }
    internal static string? GameStatus(string line)=>ParseStatus(line)?.Message;

    static (JoinPhase Phase,string Message)? ParseStatus(string line)
    {
        if(line.Contains("host: not installed:"))
            return (JoinPhase.Failed,T("SixM initialization failed. Quit U6.","SixM konnte nicht geladen werden. U6 beenden."));
        if(line.EndsWith("host: installed",StringComparison.Ordinal))
            return (JoinPhase.Loading,T("SixM initialized · waiting for the game world","SixM initialisiert · warte auf die Spielwelt"));
        if(line.Contains("mods: loaded sixm ",StringComparison.OrdinalIgnoreCase))
            return (JoinPhase.Loading,T("SixM client loaded · waiting for the game world","SixM-Client geladen · warte auf die Spielwelt"));
        if(line.Contains("SixM client missing:") || line.Contains("mods: failed") || line.Contains("LoadLibrary failed ("))
            return (JoinPhase.Failed,T("SixM client unavailable. Check package and VC++ x64.","SixM-Client fehlt. Paket und VC++ x64 prüfen."));
        const string prefix="[sixm] net: ";
        int pos=line.IndexOf(prefix,StringComparison.Ordinal);
        if(pos<0 || pos>0 && !line[..pos].EndsWith("mod: ",StringComparison.Ordinal) && !line[..pos].EndsWith("] ",StringComparison.Ordinal))return null;
        string message=line[(pos+prefix.Length)..];
        if(message.StartsWith("will join the last server once the world is up",StringComparison.Ordinal))
            return (JoinPhase.Loading,T("Autojoin queued · waiting for the game world","Beitritt vorgemerkt · warte auf die Spielwelt"));
        if(message.StartsWith("joining the last server: connecting to ",StringComparison.Ordinal))
            return (JoinPhase.Connecting,T("Connecting · checking the server certificate","Verbindungsaufbau · prüfe das Serverzertifikat"));
        if(System.Text.RegularExpressions.Regex.IsMatch(message,@"^connected as #\d+; \d+ others here\z"))
            return (JoinPhase.Connected,T("SixM reports a connection","SixM meldet eine Verbindung"));
        if(message.StartsWith("refused:",StringComparison.Ordinal) || message.StartsWith("no join of",StringComparison.Ordinal))
            return (JoinPhase.Failed,T("SixM join failed","SixM-Beitritt fehlgeschlagen"));
        if(message.StartsWith("disconnected",StringComparison.Ordinal) || message.StartsWith("again failed:",StringComparison.Ordinal))
            return (JoinPhase.Disconnected,T("SixM disconnected","SixM getrennt"));
        if(message.StartsWith("again:",StringComparison.Ordinal))
            return (JoinPhase.Retrying,T("SixM reconnecting …","SixM verbindet erneut …"));
        return null;
    }

    // A rename followed by immediate replacement can leave the old stream readable forever.
    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation {
        public uint Attributes,CreatedLow,CreatedHigh,AccessLow,AccessHigh,WriteLow,WriteHigh;
        public uint Volume,LengthHigh,LengthLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file,out FileInformation info);
    static (uint,uint,uint) LogIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle file){
        if(!GetFileInformationByHandle(file,out var info))throw new IOException("Log identity unavailable");
        return (info.Volume,info.IndexHigh,info.IndexLow);
    }

    async Task WatchGame(Task exit,string path,SixRuntime? local,TimeSpan? timeout=null)
    {
        StreamReader? reader=null;
        var pending=new StringBuilder();
        var buffer=new char[4096];
        bool skip=false;
        bool Active()=>!exit.IsCompleted && local is not {Running:false} && !stoppingHost;
        string noLog=T("SixM log unavailable. Check F9.","SixM-Protokoll nicht verfügbar. F9 prüfen.");
        var phase=JoinPhase.Loading;
        var limit=timeout??TimeSpan.FromMinutes(1);
        var elapsed=Stopwatch.StartNew();
        void ResetReader(){
            reader?.Dispose();reader=null;
            pending.Clear();skip=false;
            if(Active())Status.Text=noLog;
        }
        try {
            while(Active()){
                await Task.WhenAny(exit,Task.Delay(500));
                if(!Active())break;
                if(lastFailure==null && elapsed.IsRunning && elapsed.Elapsed>=limit){
                    Status.Text=phase==JoinPhase.Loading
                        ?T("World not ready yet. Finish the start menu in U6. SixM joins automatically.",
                            "Spielwelt noch nicht bereit. Startmenü in U6 bestätigen. SixM tritt automatisch bei.")
                        :T("No SixM confirmation yet. Check F9.","Noch keine Bestätigung von SixM. F9 prüfen.");
                    elapsed.Stop();
                }
                try {await ReadBatch();}
                catch(Exception e) when(e is IOException or UnauthorizedAccessException){ResetReader();}
            }
        } finally {reader?.Dispose();}

        async Task ReadBatch(){
            if(reader?.BaseStream is FileStream open){
                using var current=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                if(open.Length<open.Position || LogIdentity(open.SafeFileHandle)!=LogIdentity(current))ResetReader();
            }
            if(!File.Exists(path))return;
            reader??=new StreamReader(new FileStream(path,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite|FileShare.Delete,4096,FileOptions.Asynchronous));
            // EOF while the writer is midway through a line isn't a complete status.
            for(int batch=0;batch<32;batch++){
                int read=await reader.ReadAsync(buffer.AsMemory());
                if(!Active() || read==0)return;
                for(int i=0;i<read;i++){
                    if(buffer[i]=='\n'){
                        if(!skip && ParseStatus(pending.ToString().TrimEnd('\r')) is {} update)
                            Report(update.Phase,update.Message);
                        pending.Clear();skip=false;
                    }else if(pending.Length>=4096)skip=true;
                    else pending.Append(buffer[i]);
                }
            }
        }

        void Report(JoinPhase next,string message){
            clientReported=true;
            if(next is JoinPhase.Connected or JoinPhase.Disconnected or JoinPhase.Failed)
                elapsed.Stop();
            else if(next!=phase)elapsed.Restart();
            else if(!elapsed.IsRunning)return;
            if(next==JoinPhase.Connected && phase!=JoinPhase.Connected && local==null && remote)RecordConnection();
            phase=next;
            Status.Text=message;
            lastFailure=next==JoinPhase.Failed?message:null;
        }
    }
}
