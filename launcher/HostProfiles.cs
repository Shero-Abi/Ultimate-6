using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using U6.Online;
using static Coast.Loc;

namespace Coast;

// A host setup the user saved on this PC. Only these four values: never an address,
// invitation, fingerprint, code, token or key. No setup exists until the user saves one.
internal sealed record HostProfile(string Title,string Description,int Slots,int Port);
internal sealed record HostProfileStore(int V,HostProfile[] Profiles);

internal partial class OnlineWindow
{
    internal const int MaxHostProfiles=20,MaxHostDescription=200;
    readonly List<HostProfile> hostProfiles=[];
    (HostProfile Profile,int Index)? removedProfile;
    bool hostProfilesBroken;
    string HostProfilePath=>Path.Combine(folder,"host-profiles.json");
    static readonly JsonSerializerOptions HostProfileJson=new(){WriteIndented=true};

    internal static string HostDescriptionError(string value)
    {
        if(value.Any(char.IsControl))return T("Remove control characters and line breaks.","Entferne Steuerzeichen und Zeilenumbrüche.");
        var plain=DirectoryClient.NormalizeDescription(value);
        return DirectoryClient.CheckDescription(plain) switch {
            DirectoryClient.DescriptionCheck.Ok=>"",
            DirectoryClient.DescriptionCheck.TooLong=>T("Use at most 200 characters.","Höchstens 200 Zeichen."),
            DirectoryClient.DescriptionCheck.Link=>T("Remove links and domain names.","Entferne Links und Domainnamen."),
            DirectoryClient.DescriptionCheck.Address=>T("Remove IP addresses.","Entferne IP-Adressen."),
            DirectoryClient.DescriptionCheck.Secret=>T("Remove codes, keys and fingerprints.","Entferne Codes, Schlüssel und Fingerabdrücke."),
            _=>T("Use plain text without markup or emoji.","Verwende Text ohne Markup oder Emoji.")
        };
    }

    static string? HostProfileError(HostProfile? p)
    {
        if(p==null || p.Title==null || p.Description==null)return T("Invalid setup.","Ungültige Vorlage.");
        if(DirectoryClient.PrivateLabel(p.Title))return T("Remove addresses and codes.","Entferne Adressen und Codes.");
        if(!Wire.Label(p.Title) || p.Title!=p.Title.Trim())
            return T("Server name: 2–32 letters, numbers, spaces or . - _","Servername: 2–32 Buchstaben, Zahlen, Leerzeichen oder . - _");
        if(HostDescriptionError(p.Description) is {Length:>0} error)return error;
        if(p.Slots is <2 or >32)return T("Max players: 2–32.","Spielerzahl: 2–32.");
        if(p.Port is <1024 or >65535)return T("Port: 1024–65535.","Port: 1024–65535.");
        return null;
    }

    void SetupHostProfiles()
    {
        ApplyHostProfileTexts();
        LoadHostProfiles();
        DrawHostProfiles();
    }

    internal void ApplyHostProfileTexts()
    {
        PresetHeading.Text=T("My server setups","Meine Servervorlagen");
        PresetHint.Text=T("Saves name, description, max players and port on this PC only. Never addresses, codes or keys.",
            "Speichert Name, Beschreibung, Spielerzahl und Port nur auf diesem PC. Niemals Adressen, Codes oder Schlüssel.");
        SavePreset.Content=T("Save current","Aktuelle speichern");
        UndoPreset.Content=T("Undo","Rückgängig");
        AutomationProperties.SetName(SavePreset,T("Save the current server setup","Aktuelle Servervorlage speichern"));
        DrawHostProfiles();
    }

    void LoadHostProfiles()
    {
        hostProfiles.Clear();
        hostProfilesBroken=false;
        PresetState.Text="";
        var info=new FileInfo(HostProfilePath);
        if(!info.Exists)return;
        try {
            if(info.Length is <2 or >65536 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
            var data=JsonSerializer.Deserialize<HostProfileStore>(File.ReadAllBytes(info.FullName));
            if(data is not {V:1,Profiles:{} list})throw new InvalidDataException();
            int skipped=0;
            foreach(var p in list){
                if(HostProfileError(p)!=null || hostProfiles.Count>=MaxHostProfiles ||
                   hostProfiles.Any(h=>h.Title.Equals(p.Title,StringComparison.OrdinalIgnoreCase))){skipped++;continue;}
                hostProfiles.Add(p);
            }
            if(skipped>0){
                hostProfilesBroken=true;
                PresetState.Text=T($"Skipped {skipped} invalid entries. Saving keeps a backup.",
                    $"Ungültige Einträge übersprungen ({skipped}). Beim Speichern bleibt eine Sicherung erhalten.");
            }
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException){
            hostProfiles.Clear();
            hostProfilesBroken=true;
            PresetState.Text=T("Saved setups are unreadable. Saving keeps a .bak copy.",
                "Gespeicherte Vorlagen sind unlesbar. Beim Speichern bleibt eine .bak-Kopie erhalten.");
        }
    }

    bool WriteHostProfiles()
    {
        try {
            Directory.CreateDirectory(folder);
            string temp=HostProfilePath+"."+Guid.NewGuid().ToString("N");
            try {
                using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    JsonSerializer.Serialize(file,new HostProfileStore(1,hostProfiles.ToArray()),HostProfileJson);
                    file.Flush(true);
                }
                if(hostProfilesBroken && File.Exists(HostProfilePath)){
                    if(File.GetAttributes(HostProfilePath).HasFlag(FileAttributes.ReparsePoint))throw new IOException();
                    string backup=HostProfilePath+".bak";
                    if(File.Exists(backup))backup=HostProfilePath+"."+Guid.NewGuid().ToString("N")+".bak";
                    File.Replace(temp,HostProfilePath,backup);
                }else File.Move(temp,HostProfilePath,true);
                hostProfilesBroken=false;
            } finally {
                if(File.Exists(temp))File.Delete(temp);
            }
            return true;
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException){
            PresetState.Text=T("Could not save setups. Check the online data folder.","Vorlagen konnten nicht gespeichert werden. Online-Datenordner prüfen.");
            return false;
        }
    }

    bool HostEditable()
    {
        if(request==null && six==null && !gameActive && !closing)return true;
        PresetState.Text=T("Stop the server and the game first.","Zuerst Server und Spiel beenden.");
        return false;
    }

    void SavePresetClick(object sender,RoutedEventArgs e)
    {
        if(!HostEditable())return;
        if(!int.TryParse(SixLimit.Text.Trim(),out int slots))slots=0;
        if(!int.TryParse(SixPort.Text.Trim(),out int port))port=0;
        var profile=new HostProfile(ServerTitle.Text.Trim(),Description.Text.Trim(),slots,port);
        if(HostProfileError(profile) is string error){PresetState.Text=error;return;}
        var previous=hostProfiles.ToList();
        int index=hostProfiles.FindIndex(h=>h.Title.Equals(profile.Title,StringComparison.OrdinalIgnoreCase));
        if(index<0 && hostProfiles.Count>=MaxHostProfiles){
            PresetState.Text=T("At most 20 setups. Remove one first.","Höchstens 20 Vorlagen. Zuerst eine entfernen.");
            return;
        }
        if(index>=0)hostProfiles[index]=profile;
        else hostProfiles.Insert(0,profile);
        if(!WriteHostProfiles()){hostProfiles.Clear();hostProfiles.AddRange(previous);return;}
        removedProfile=null;
        PresetState.Text=(index>=0?T("Updated","Aktualisiert"):T("Saved","Gespeichert"))+" · "+profile.Title;
        DrawHostProfiles();
    }

    void ApplyHostProfile(HostProfile profile)
    {
        if(!HostEditable())return;
        ServerTitle.Text=profile.Title;
        Description.Text=profile.Description;
        SixLimit.Text=profile.Slots.ToString();
        SixPort.Text=profile.Port.ToString();
        PresetState.Text=T("Loaded","Geladen")+" · "+profile.Title;
        SixView.ScrollToTop();
        ServerTitle.Focus();
    }

    void RemoveHostProfile(HostProfile profile)
    {
        if(!HostEditable())return;
        int index=hostProfiles.IndexOf(profile);
        if(index<0)return;
        hostProfiles.RemoveAt(index);
        if(!WriteHostProfiles()){hostProfiles.Insert(index,profile);return;}
        removedProfile=(profile,index);
        PresetState.Text=T("Removed","Entfernt")+" · "+profile.Title;
        DrawHostProfiles();
    }

    void UndoPresetClick(object sender,RoutedEventArgs e)
    {
        if(removedProfile is not {} removed || !HostEditable())return;
        if(hostProfiles.Count>=MaxHostProfiles ||
           hostProfiles.Any(h=>h.Title.Equals(removed.Profile.Title,StringComparison.OrdinalIgnoreCase))){
            PresetState.Text=T("Cannot restore. Name in use or list full.","Wiederherstellen nicht möglich. Name vergeben oder Liste voll.");
            removedProfile=null;
            DrawHostProfiles();
            return;
        }
        hostProfiles.Insert(Math.Min(removed.Index,hostProfiles.Count),removed.Profile);
        if(!WriteHostProfiles()){hostProfiles.Remove(removed.Profile);return;}
        removedProfile=null;
        PresetState.Text=T("Restored","Wiederhergestellt")+" · "+removed.Profile.Title;
        DrawHostProfiles();
    }

    void DrawHostProfiles()
    {
        UndoPreset.Visibility=removedProfile!=null?Visibility.Visible:Visibility.Collapsed;
        PresetList.Children.Clear();
        if(hostProfiles.Count==0){
            var empty=new TextBlock{Text=T("No saved setups yet.","Noch keine Vorlagen gespeichert."),
                FontSize=15,TextWrapping=TextWrapping.Wrap};
            empty.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            PresetList.Children.Add(empty);
            return;
        }
        foreach(var profile in hostProfiles){
            var row=new DockPanel{Margin=new Thickness(0,0,0,4),LastChildFill=true};
            var remove=new Button{Tag="remove",DataContext=profile,Width=40,Height=40,Padding=new Thickness(0),
                Margin=new Thickness(6,0,0,0),VerticalAlignment=VerticalAlignment.Center,
                Content=new TextBlock{Text="\uE74D",FontFamily=new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),FontSize=14},
                ToolTip=T("Remove","Entfernen")};
            AutomationProperties.SetName(remove,T($"Remove {profile.Title}",$"{profile.Title} entfernen"));
            remove.Click+=(_,_)=>RemoveHostProfile(profile);
            DockPanel.SetDock(remove,Dock.Right);
            row.Children.Add(remove);
            var text=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(10,4,6,4)};
            text.Children.Add(new TextBlock{Text=profile.Title,FontSize=17,TextTrimming=TextTrimming.CharacterEllipsis});
            var caption=new TextBlock{Text=$"{profile.Slots} "+T("players","Spieler")+$"  ·  Port {profile.Port}",
                FontSize=14,TextTrimming=TextTrimming.CharacterEllipsis};
            caption.SetResourceReference(TextBlock.ForegroundProperty,"Pink");
            text.Children.Add(caption);
            var load=new Button{Tag="load",DataContext=profile,Style=(Style)FindResource("Row"),Height=double.NaN,MinHeight=48,
                Padding=new Thickness(0),HorizontalContentAlignment=HorizontalAlignment.Stretch,Content=text,
                ToolTip=profile.Description.Length>0?profile.Description:null};
            AutomationProperties.SetName(load,T($"Load {profile.Title}",$"{profile.Title} laden"));
            load.Click+=(_,_)=>ApplyHostProfile(profile);
            row.Children.Add(load);
            PresetList.Children.Add(row);
        }
    }
}
