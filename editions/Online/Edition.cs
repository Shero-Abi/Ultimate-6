namespace Coast;

internal static class Edition
{
    internal const string Manifest="launcher.json";
    internal const string EngineManifest="engine.json";
    internal const string Scope="Ultimate6-Launcher-win-x64";
    internal const string EngineScope="Ultimate6-Engine-win-x64";
    internal const string Product="Ultimate 6";
    internal const string LauncherPrefix="Ultimate6-";
    internal const string EnginePrefix="Ultimate6-Engine-";
}

public partial class Shell
{
    void ConfigureEdition() {
        Title="Ultimate 6 Online";
        Multiplayer.Click+=OpenOnline;
        ModsTab.Click+=OpenMods;
        ReportButton.Click+=ReportClick;
        FluxerButton.Click+=JoinFluxer;
        Coffee.MouseLeftButtonUp+=CoffeeClick;
        Coffee.KeyDown+=CoffeeKey;
        EngineStrip.PreviewMouseWheel+=EngineWheel;
        EngineNext.Click+=PageEngines;
        EnginePrevious.Click+=PageEngines;
        EngineCards.SizeChanged+=ResizeEngineCards;
    }
}
