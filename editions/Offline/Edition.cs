using System.Windows;
using System.Windows.Media;

namespace Coast;

internal static class Edition
{
    internal const string BundledManifest="2C3795E124C29087753998C76C308D96D8A2D56DED138EBCA215A525F0A992C2";
    internal const string Manifest="launcher-offline.json";
    internal const string EngineManifest="engine-offline.json";
    internal const string Scope="Ultimate6-Launcher-Offline-win-x64";
    internal const string EngineScope="Ultimate6-Engine-Offline-win-x64";
    internal const string Product="Ultimate 6 Offline";
    internal const string LauncherPrefix="Ultimate6-Offline-";
    internal const string EnginePrefix="Ultimate6-Engine-Offline-";
}

public partial class Shell
{
    void ConfigureEdition() {
        Title="Ultimate 6 Offline";
        ArtPanel.Margin=new Thickness(0,116,0,81);
        Multiplayer.Visibility=ModsTab.Visibility=ReportButton.Visibility=Visibility.Collapsed;
        FluxerButton.Visibility=Coffee.Visibility=Visibility.Collapsed;
        EditionIcon.Data=Geometry.Parse("M3 7 V5 A4 4 0 0 1 11 5 V7 M1 7 H13 V15 H1 Z M7 10 V12");
    }
}
