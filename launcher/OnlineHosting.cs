using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using static Coast.Loc;

namespace Coast;

internal partial class OnlineWindow
{
    void HostingTexts() {
        ListingTitle.Text=T("Public online lobby","Öffentliche Online-Lobby");
        AutomationProperties.SetName(Capacity,T("Max players","Maximale Spielerzahl"));
    }

    void SetupHosting()
    {
        HostingTexts();
        PackageDetails.FontSize=15;
        PackageDetails.Click+=(_,_)=>Refresh();
        SetupHostProfiles();
        Capacity.Value=12;
        Capacity.ValueChanged+=(_,_)=>{
            if(!int.TryParse(SixLimit.Text,out var n) || n!=(int)Capacity.Value)
                SixLimit.Text=((int)Capacity.Value).ToString();
        };
        SixLimit.TextChanged+=(_,_)=>{
            if(int.TryParse(SixLimit.Text,out var n) && n is >=2 and <=32)Capacity.Value=n;
        };
    }

    // Only the isolated process checks can launch without a public endpoint.
#if DEBUG
    bool testLoopback;
    internal bool OnlineHost=>!testLoopback;
#else
    internal bool OnlineHost=>true;
#endif
    internal string hostBind="";

    string OnlineBind() {
        var addresses=ReadLan();
        if(addresses.Length==0)throw new U6.Online.Rejected("six-bind");
        return addresses[0].Ip;
    }

    bool NeedsProfile=>OnlineHost && six==null && !Connected;
    void ShowLobbySettings() {
        LobbyNotice.Text=NeedsProfile?
            directory==null?T("This build has no online directory.","In dieser Version fehlt das Online-Verzeichnis."):
            T("Enable your online profile to list a lobby for all players.","Aktiviere dein Online-Profil, damit alle Spieler deine Lobby finden."):
            T("Players can find and join your lobby from the server list.",
              "Spieler können deine Lobby in der Serverliste finden und direkt beitreten.");
    }

    void Progress(int current,params string[] steps)
    {
        ProgressBar.IsIndeterminate=current==0;
        ProgressBar.Maximum=steps.Length;
        ProgressBar.Value=current;
        ProgressSteps.Children.Clear();
        for(int i=0;i<steps.Length;i++){
            var row=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,4,0,4)};
            row.Children.Add(new TextBlock{
                FontFamily=new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize=14,Width=26,VerticalAlignment=VerticalAlignment.Center,
                Text=i<current?"\uE73E":i==current?"\uE76C":"\uEA3A",
                Foreground=(Brush)FindResource(i<=current?"Pink":"Muted")});
            row.Children.Add(new TextBlock{Text=steps[i],FontSize=17,Opacity=i>current?.58:1});
            ProgressSteps.Children.Add(row);
        }
    }

    void LaunchProgress(int step)=>Progress(step,
        T("Verify SixM files","SixM-Dateien prüfen"),
        T("Check game and invitation","Spiel und Einladung prüfen"),
        T("Start game","Spiel starten"));

    void HostProgress(int step)=>Progress(step,
        T("Verify server files","Serverdateien prüfen"),
        T("Start server and verify certificate","Server starten und Zertifikat prüfen"),
        T("Set up internet access","Internetzugang einrichten"),
        T("List the public lobby","Lobby öffentlich listen"));
}
