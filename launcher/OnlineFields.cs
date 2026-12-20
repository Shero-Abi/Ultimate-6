using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using U6.Online;
using static Coast.Loc;

namespace Coast;

internal partial class OnlineWindow
{
    internal record FieldState(string Placeholder,bool Empty,string Counter,string Error)
    {
        public bool Invalid=>Error.Length>0;
        public Visibility ShowHint=>Empty?Visibility.Visible:Visibility.Collapsed;
        public Visibility ShowError=>Invalid?Visibility.Visible:Visibility.Collapsed;
    }

    void PasteInvitation(object sender,RoutedEventArgs e)
    {
        try {
            string text=Clipboard.GetText().Trim();
            if(text.Length==0 || text.Length>RemoteCommand.MaxLength){
                Status.Text=T("Copy one complete invitation first.","Kopiere zuerst eine vollständige Einladung.");
                return;
            }
            RemoteCommand.Text=text;
            RemoteCommand.Focus();
            RemoteCommand.CaretIndex=text.Length;
        }catch(System.Runtime.InteropServices.COMException){
            Status.Text=T("Clipboard unavailable. Try Ctrl+V.","Zwischenablage nicht verfügbar. Versuche Strg+V.");
        }
    }

    readonly List<Action> refreshFieldLanguage=[];

    void FieldTexts() {
        PasteInvite.Content=T("Paste","Einfügen");
        DescriptionLabel.Content=new TextBlock{TextWrapping=TextWrapping.Wrap,
            Text=T("Description · optional · visible in listings","Beschreibung · optional · in Listen sichtbar")};
        EmptyLobby.Text=T("No saved addresses","Noch keine Adresse gespeichert");
        foreach(var update in refreshFieldLanguage)update();
    }

    void SetupFields()
    {
        static void Set(Control box,FieldState state)
        {
            box.Tag=state;
            AutomationProperties.SetHelpText(box,state.Invalid?state.Error:state.Placeholder);
        }

        void Field(TextBox box,Func<string> hint,Func<string,string>? validate=null,bool count=false)
        {
            bool edited=false;
            void Update(){
                string value=box.Text;
                string error=edited && validate!=null?validate(value.Trim()):"";
                Set(box,new(hint(),value.Length==0,count?$"{value.Length} / {box.MaxLength}":"",error));
            }
            box.TextChanged+=(_,_)=>{edited=true;Update();};
            refreshFieldLanguage.Add(Update);
        }

        void Masked(PasswordBox box,Func<string> hint,bool creating)
        {
            void Update(){
                using var secret=box.SecurePassword;
                int length=secret.Length;
                string error=creating && length is >0 and <12?
                    T("Use at least 12 characters.","Mindestens 12 Zeichen eingeben."):"";
                Set(box,new(hint(),length==0,"",error));
            }
            box.PasswordChanged+=(_,_)=>Update();
            refreshFieldLanguage.Add(Update);
        }

        static string NameError(string value)=>Wire.Label(value)?"":value.Length<2?
            T("Use at least two characters.","Mindestens zwei Zeichen eingeben."):
            T("Use letters, numbers, spaces or . - _","Erlaubt sind Buchstaben, Zahlen, Leerzeichen und . - _");
        static string Range(string value,int min,int max)=>
            int.TryParse(value,out int n) && n>=min && n<=max?"":$"{min}–{max}";

        Field(Filter,()=>T("Search","Suche"));
        Field(ContactQuery,()=>T("Find a friend","Freund suchen"));
        Field(PlayerName,()=>T("Player name","Spielername"),s=>s.Length==0?"":NameError(s));
        Field(ServerTitle,()=>T("Choose a server name","Servernamen eingeben"),name=>DirectoryClient.PrivateLabel(name)?
            T("Remove addresses and codes.","Entferne Adressen und Codes."):NameError(name),true);
        Description.MaxLength=MaxHostDescription;
        Field(Description,()=>T("Where do you meet? What will you do?","Wo trefft ihr euch? Was habt ihr vor?"),HostDescriptionError,true);
        Field(SixPort,()=>"30120",v=>Range(v,1024,65535));
        Field(SixLimit,()=>"12",v=>Range(v,2,32));
        Field(SixName,()=>T("Your name in the game","Dein Name im Spiel"),NameError,true);
        Field(RemoteCommand,()=>T("Paste the entire invitation here","Vollständige Einladung hier einfügen"));
        Field(HostName,()=>T("Lobby name","Lobbyname"),NameError);
        Field(HostPort,()=>"27160",v=>Range(v,1,65535));
        Field(Limit,()=>"12",v=>Range(v,1,32));
        Field(Nickname,()=>T("Character name","Name deiner Figur"),NameError);
        Field(Address,()=>"127.0.0.1",v=>Uri.CheckHostName(v)==UriHostNameType.Unknown?
            T("Enter a host name or IP without a port.","Host oder IP ohne Port eingeben."):"");
        Field(Port,()=>"27160",v=>Range(v,1,65535));
        Field(Message,()=>T("Message the lobby","Nachricht an die Lobby"));
        Masked(Invitation,()=>T("Code from the host","Code vom Host"),false);
        Masked(Secret,()=>T("Choose a private code","Eigenen Code festlegen"),true);
        FieldTexts();
        Description.TextChanged+=(_,_)=>UpdateHostCopy();
    }

    void UpdateHostCopy()
    {
        bool hosting=!browsing && sixMode && !remote;
        PreviewName.Visibility=hosting?Visibility.Visible:Visibility.Collapsed;
        if(!hosting)return;
        PreviewName.Text=ServerTitle.Text.Trim();
        ServiceCopy.Text=!string.IsNullOrWhiteSpace(Description.Text)?Description.Text.Trim():
            T("Add a description so players know what to expect.",
              "Gib eine Beschreibung ein, damit Spieler wissen, was sie erwartet.");
    }
}
