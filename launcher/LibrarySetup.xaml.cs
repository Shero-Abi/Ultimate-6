using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using static Coast.Loc;

namespace Coast;

internal partial class LibrarySetup : Window
{
    readonly string install;
    bool busy;
    CancellationTokenSource? setupCancel;
    internal Configuration? Result { get; private set; }

    internal LibrarySetup(string home,string? known) {
        install=home;
        InitializeComponent();
        MaxWidth=SystemParameters.WorkArea.Width;
        // A repair dialog for an existing library uses its saved selection.
        LanguageChoice.Visibility=GameLibrary.IsSetup?Visibility.Visible:Visibility.Collapsed;
        LanguageChoice.ItemsSource=Choices.Split('|').Select(LanguageName).ToArray();
        LanguageChoice.SelectedIndex=Array.IndexOf(Choices.Split('|'),ActiveLocale);
        if(known!=null && !GameLibrary.IsSetup)Loaded+=async (_,_)=>await Setup(known);
    }

    void ChooseLanguage(object sender,System.Windows.Controls.SelectionChangedEventArgs args){
        if(busy || Result!=null || LanguageChoice.SelectedIndex<0)return;
        SetLocale(Choices.Split('|')[LanguageChoice.SelectedIndex]);
        Language=System.Windows.Markup.XmlLanguage.GetLanguage(LocaleTag);
        System.Windows.Automation.AutomationProperties.SetName(LanguageChoice,T("Launcher language","Sprache des Launchers"));
        Heading.Text=T("Choose your game folder","Spielordner auswählen");
        Summary.Text=T("Select the folder containing game_scarlett_master.exe, data and pack. We'll remember it for future launches.",
            "Wähle den Ordner mit game_scarlett_master.exe, data und pack. Ultimate 6 merkt sich die Auswahl.");
#if !OFFLINE
        Detail.Text=T("Online edition · Engines, mods, multiplayer and pipeline caches are stored in the Ultimate 6 folder.",
            "Online-Ausgabe · Engines, Mods, Multiplayer-Dateien und Pipelines liegen im Ordner Ultimate 6.");
#else
        Detail.Text=T("Offline · Setup copies the bundled engine to Ultimate 6 Offline inside your game folder.",
            "Offline · Die beiliegende Engine wird im Spielordner unter Ultimate 6 Offline eingerichtet.");
#endif
        Choose.Content=T("Choose folder","Ordner auswählen");
        Cancel.Content=T("Cancel","Abbrechen");
    }

    void OnClosing(object? sender,CancelEventArgs e){e.Cancel=busy;if(busy)setupCancel?.Cancel();}

    async void SelectFolder(object sender,RoutedEventArgs args) {
        if(Result!=null){DialogResult=true;return;}
        var picker=new OpenFolderDialog {Title=T("Ultimate 6 · Choose your game folder","Ultimate 6 · Spielordner auswählen")};
        if(picker.ShowDialog(this)!=true)return;
        if(!GameLibrary.Valid(picker.FolderName)){
            Detail.Text=T("This folder is incomplete. Select the local folder containing game_scarlett_master.exe, data and pack.",
                "Der Ordner ist unvollständig. Wähle den lokalen Ordner mit game_scarlett_master.exe, data und pack.");
            return;
        }
#if !OFFLINE
        if(GameLibrary.IsSetup && !Bundled && MessageBox.Show(this,T(
            "Download and install the Ultimate 6 engine from GitHub or GTAHub? The launcher verifies the signed manifest and file hashes before installing.",
            "Ultimate 6 Engine von GitHub oder GTAHub herunterladen und installieren? Der Launcher prüft vor der Installation die signierte Versionsdatei und die Dateiprüfsummen.")+
            "\n\n"+Path.Combine(picker.FolderName,"Ultimate 6"),"Ultimate 6",MessageBoxButton.YesNo,MessageBoxImage.Question,
            MessageBoxResult.No)!=MessageBoxResult.Yes)return;
#endif
        await Setup(picker.FolderName);
    }

#if !OFFLINE
    bool Bundled=>File.Exists(Path.Combine(install,"BUILD.txt")) || Directory.Exists(Path.Combine(install,"engines"));
#endif
    async Task Setup(string game) {
        busy=true;
        LanguageChoice.IsEnabled=false;
        Actions.Visibility=Visibility.Hidden;
        Progress.Visibility=Visibility.Visible;
        Heading.Text=T("Preparing Ultimate 6","Ultimate 6 wird eingerichtet");
        Summary.Text=T("Preparing your library. The original game files stay in place.",
            "Deine Bibliothek wird eingerichtet. Die originalen Spieldateien bleiben an ihrem Platz.");
        Detail.Text=game;
        try {
            using var cancel=setupCancel=new CancellationTokenSource();
            var legacy=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
#if !OFFLINE
            if(GameLibrary.IsSetup && !Bundled){
                Result=await Task.Run(()=>EngineUpdate.Setup(install,game,legacy,
                    text=>Dispatcher.Invoke(()=>Detail.Text=text),cancel.Token));
            }else
#endif
                Result=await Task.Run(()=>GameLibrary.Prepare(install,game,legacy,GameLibrary.IsSetup));
        }catch(Exception e){
            LanguageChoice.IsEnabled=true;
            Heading.Text=T("Setup incomplete","Einrichtung unvollständig");
            Summary.Text=T("Check your folder and available space, then try again.",
                "Prüfe den Ordner und den freien Speicherplatz und versuche es erneut.");
            Detail.Text=e.Message;
            Actions.Visibility=Visibility.Visible;
            Progress.Visibility=Visibility.Collapsed;
        }finally {busy=false;setupCancel=null;}
        if(Result==null)return;
        if(!GameLibrary.IsSetup){DialogResult=true;return;}
        Heading.Text=T("Ready to play","Einrichtung abgeschlossen");
        Summary.Text=T("Next time, open Ultimate6.exe in this folder. You can now put the setup files away.",
            "Starte künftig Ultimate6.exe aus diesem Ordner. Den entpackten Setup-Ordner brauchst du dafür nicht mehr.");
        Detail.Text=Result.Root;
        Progress.Visibility=Visibility.Collapsed;
        Actions.Visibility=Visibility.Visible;
        Choose.Content=T("Open launcher","Launcher öffnen");
        Cancel.Content=T("Close","Schließen");
        Choose.Focus();
    }
}
