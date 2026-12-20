using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using U6.Online;
using static Coast.Loc;

namespace Coast;

internal partial class OnlineWindow
{
    // Keep existing local names accessible for removal. New friendships require mutual consent.
    sealed record LocalProfile(string Name,string[] Friends);
    LocalProfile profile=new("",[]);
    string ProfileFile=>Path.Combine(folder,"launcher-profile.json");
    bool profileUnreadable;

    void ProfileTexts() {
        FriendsTitle.Text=T("Friends","Freunde");
        PeopleTitle.Text=T("My friends","Meine Freunde");
        PlayerCaption.Text=T("Default player name","Standard-Spielername");
        SavePlayer.Content=T("Save profile","Profil speichern");
        AutomationProperties.SetName(PlayerName,PlayerCaption.Text);
        AutomationProperties.SetName(ContactQuery,T("Find a friend","Freund suchen"));
        TipsTitle.Text=T("In game","Im Spiel");
        TipsText.Text=T("F3  ·  Players and ping on U6 hosts\nF9  ·  Session controls",
            "F3  ·  Spieler und Ping auf U6-Hosts\nF9  ·  Sitzung verwalten");
    }

    void SetupProfile()
    {
        try {
            if(File.Exists(ProfileFile)){
                var p=JsonSerializer.Deserialize<LocalProfile>(File.ReadAllText(ProfileFile));
                if(p is not {Name:not null,Friends:not null} ||
                   (p.Name.Length>0 && !Wire.Label(p.Name)) || p.Friends.Any(n=>n==null || !Wire.Label(n)))
                    throw new JsonException();
                profile=p;
            }
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){
            profileUnreadable=true;
            PlayerStatus.Text=ContactStatus.Text=T("Unable to read the profile. File preserved.","Profil nicht lesbar. Datei bleibt erhalten.");
        }
        PlayerName.Text=SixName.Text=profile.Name;
        ProfileTexts();
        ContactQuery.TextChanged+=(_,_)=>DrawContacts();
        PlayerName.TextChanged+=(_,_)=>{if(!profileUnreadable)PlayerStatus.Text="";};
        DrawContacts();
    }

    bool SaveLocal(LocalProfile next)
    {
        if(profileUnreadable)return false;
        try {
            Directory.CreateDirectory(folder);
            var temp=ProfileFile+"."+Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(temp,ProfileFile,true);
            profile=next;
            return true;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){
            PlayerStatus.Text=ContactStatus.Text=T("Could not save local profile.","Lokales Profil konnte nicht gespeichert werden.");
            return false;
        }
    }

    void SaveProfile(object sender,RoutedEventArgs e)
    {
        string name=PlayerName.Text.Trim();
        if(name.Length!=0 && !Wire.Label(name)){
            PlayerStatus.Text=T("Check your player name.","Bitte prüfe deinen Spielernamen.");
            return;
        }
        if(!SaveLocal(profile with {Name=name}))return;
        SixName.Text=name;
        DrawNetwork();
        PlayerStatus.Text=T("Saved on this PC.","Auf diesem PC gespeichert.");
    }

    void OpenProfile(object sender,RoutedEventArgs e)=>ShowProfile(false);
    void OpenInfo(object sender,RoutedEventArgs e)=>ShowProfile(true);
    void ShowProfile(bool info)
    {
        Display(info?View.Info:View.Profile);
        ProfileEditor.Visibility=info?Visibility.Collapsed:Visibility.Visible;
        InfoArt.Visibility=info?Visibility.Visible:Visibility.Collapsed;
        ProfileHeading.Text=info?"SixM by Ultimate 6 (Beta)  ·  "+SixRuntime.Release:T("Local profile","Lokales Profil");
        PrivacyTitle.Text=info?T("Host a server","Server hosten"):T("Privacy","Privatsphäre");
        PrivacyCopy.Text=info?T("Sign in, name your lobby and start hosting. SixM sets up the internet connection and lists the lobby publicly. Players can see your IP address.",
            "Melde dich an, benenne deine Lobby und starte sie. SixM richtet die Internetverbindung ein und listet die Lobby öffentlich. Spieler können deine IP-Adresse sehen."):
            T("Local contacts stay here. Online friends see your online name and shared sessions. Direct connections reveal your network address to the other player.",
              "Lokale Kontakte bleiben hier. Online-Freunde sehen deinen Onlinenamen und freigegebene Sitzungen. Bei Direktverbindungen sieht die Gegenseite deine Netzwerkadresse.");
        DataTitle.Text=info?TipsTitle.Text:T("Saved on this PC","Auf diesem PC gespeichert");
        DataCopy.Text=info?TipsText.Text:T("Player name, host settings and IDs for favorites and recent servers stay here. Clear the name and save to remove it.",
            "Spielername, Host-Einstellungen sowie Kennungen für Favoriten und zuletzt besuchte Server bleiben hier. Leere den Namen und speichere, um ihn zu entfernen.");
    }

    void OpenFriends(object sender,RoutedEventArgs e)
    {
        Display(View.Friends);
        ContactQuery.Clear();
        if(Connected)FriendCode.Focus();else RequestFriend.Focus();
    }

    void DrawContacts()
    {
        Contacts.Children.Clear();
        LocalContactHeading.Text=T("Previous local contacts","Frühere lokale Kontakte");
        LocalContactHeading.Visibility=ContactsEmpty.Visibility=ShowIf(profile.Friends.Length>0);
        ContactsEmpty.Text=T("Names saved on this PC. Use a friend ID to connect.",
            "Auf diesem PC gespeicherte Namen. Nutze eine Freundes-ID zum Verbinden.");
        foreach(string name in profile.Friends.Where(n=>n.Contains(ContactQuery.Text.Trim(),StringComparison.OrdinalIgnoreCase))){
            var remove=NetworkButton(T("Remove","Entfernen"),()=>{
                if(!SaveLocal(profile with {Friends=profile.Friends.Where(n=>n!=name).ToArray()}))return;
                ContactStatus.Text="";
                DrawContacts();
            },name);
            var row=DirectoryRow(name,T("Local","Lokal"),remove);
            row.Margin=new Thickness(0,0,10,6);
            Contacts.Children.Add(row);
        }
        if(directory!=null)DrawNetwork();
    }
}
