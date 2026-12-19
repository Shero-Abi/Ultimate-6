using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Coast.Loc;

namespace Coast;

public partial class Shell
{
    // One launcher preference per installation. It is intentionally not a game
    // option, so applying a preset or undoing edits cannot change the theme.
    string AppearanceFile=>cfg.At("appearance.txt");
    readonly ResourceDictionary night=new(){Source=new Uri("pack://application:,,,/Night.xaml")};
    bool NightMode=>NightSwitch.IsChecked==true;

    void LoadAppearance() {
        bool enabled=true;
        try {
            if(File.Exists(AppearanceFile))
                enabled=File.ReadAllText(AppearanceFile).Trim()!="sunset";
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
        NightSwitch.IsChecked=enabled;
        NightSwitch.Checked+=ChangeAppearance;
        NightSwitch.Unchecked+=ChangeAppearance;
        SetPalette(this);
        if(LoadSidebarArt(cfg) is {} source)SidebarArt.Source=source;
    }

    void SetPalette(FrameworkElement scope) {
        var merged=scope.Resources.MergedDictionaries;
        if(!NightMode)merged.Remove(night);
        else if(!merged.Contains(night))merged.Add(night);
    }

    void ChangeAppearance(object sender,RoutedEventArgs e) {
        SetPalette(this);
#if !OFFLINE
        if(OnlinePage.Content is OnlineWindow online)SetPalette(online);
        if(ModsPage.Content is ModsWindow mods)SetPalette(mods);
#endif
        if(loaded && !OnlineVisible && !ModsVisible)UpdateHighlight();
        string temp=AppearanceFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            File.WriteAllText(temp,NightMode?"night":"sunset");
            File.Move(temp,AppearanceFile,true);
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            try {File.Delete(temp);}catch(Exception cleanup) when(cleanup is IOException or UnauthorizedAccessException){}
            MessageBox.Show(this,T("The theme will only apply until you close the launcher. Check write access to the launcher folder.",
                "Das Design gilt nur bis zum Schließen. Prüfe die Schreibrechte für den Launcher-Ordner."),
                "Ultimate 6",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }

    void ThemeKey(object sender,KeyEventArgs e) {
        if(e.Key!=Key.Enter)return;
        e.Handled=true;
        if(e.IsRepeat)return;
        NightSwitch.IsChecked=!NightMode;
    }

    // Only read the artwork next to the configured game. No artwork is copied
    // to the launcher, uploaded or included in a release.
    static BitmapSource? LoadSidebarArt(Configuration configuration) {
        try {
            string game=configuration.Game;
            if(!Path.IsPathFullyQualified(game) || game.StartsWith(@"\\") || !File.Exists(game))return null;
            var file=new FileInfo(Path.Combine(Path.GetDirectoryName(game)!,"xbs_splash.png"));
            if(!file.Exists || file.Length is <=0 or >16*1024*1024 ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint))return null;
            using var stream=file.OpenRead();
            var decoder=new PngBitmapDecoder(stream,BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.None);
            var splash=decoder.Frames[0];
            if(splash.PixelWidth!=1920 || splash.PixelHeight!=1080)return null;
            // Keep the full width of the car panel. SidebarArt fades its angled
            // upper-right edge into the sidebar before the neighbouring panel.
            var crop=new CroppedBitmap(splash,new Int32Rect(391,625,398,422));
            var image=new WriteableBitmap(crop);
            image.Freeze();
            return image;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or FormatException or System.Runtime.InteropServices.COMException){
            return null;
        }
    }
}
