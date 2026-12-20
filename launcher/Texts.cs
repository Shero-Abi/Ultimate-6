using System.Windows.Automation;
using System.Windows.Controls;
using static Coast.Loc;

namespace Coast;

// Every text the window's markup holds, in the launcher's language.
public partial class Shell
{
    static void Describe(Control c,string text){ c.ToolTip=text; AutomationProperties.SetName(c,text); }

    void ApplyTexts() {
        UpdateLabels();
        NightLabel.Text=T("Dark mode","Dunkelmodus");
        Describe(NightSwitch,NightLabel.Text);
#if !OFFLINE
        ReportLabel.Text=T("Report a bug","Fehler melden");
        Describe(ReportButton,T("Report a bug · goes straight to the developer","Fehler melden · geht direkt an den Entwickler"));
#endif
        WarmupOfferText.Text=T("Warm up pipelines","Pipelines vorwärmen");
        Describe(WarmupOffer,T("Choose how many pipelines to prepare.","Umfang der Pipeline-Vorbereitung wählen."));
        WarmupFullTitle.Text=T("Full build","Vollständig");
        WarmupFullBadgeText.Text=T("Recommended","Empfohlen");
        WarmupFullDesc.Text=T("Prepare all recorded pipelines for smoother gameplay.",
            "Alle erfassten Pipelines für flüssigeres Spielen vorbereiten.");
        WarmupFastTitle.Text=T("Fast build","Schnell");
        WarmupFastDesc.Text=T("Prepare only the essentials.","Nur wichtige Pipelines vorbereiten.");
        WarmupFastWarn.Text=T("Brief stutters may occur in game.","Kurze Ruckler im Spiel möglich.");
        Describe(WarmupFullChoice,$"{WarmupFullTitle.Text} · {WarmupFullDesc.Text}");
        Describe(WarmupFastChoice,$"{WarmupFastTitle.Text} · {WarmupFastDesc.Text} · {WarmupFastWarn.Text}");
        SyncHeapTool();
#if !OFFLINE
        FluxerLabel.Text=T("Join Fluxer","Fluxer beitreten");
        Describe(FluxerButton,T("Join the Ultimate 6 community on Fluxer","Der Community von Ultimate 6 auf Fluxer beitreten"));
        Coffee.ToolTip=T("Open Ko-fi","Ko-fi öffnen");
        CoffeeLabel.Text=Translate("Buy me a Ko-fi");
        AutomationProperties.SetName(Coffee,CoffeeLabel.Text);
        AutomationProperties.SetHelpText(Coffee,(string)Coffee.ToolTip);
#endif
        Language=System.Windows.Markup.XmlLanguage.GetLanguage(LocaleTag);
        Simple.Content=T("Quick start","Schnellstart"); AutomationProperties.SetName(Simple,T("Quick start","Schnellstart"));
        SettingsTitle.Text=LauncherLabel.Text=Translate("Launcher");
        Title=Translate("Ultimate 6 Launcher");
        AutomationProperties.SetName(LauncherTab,LauncherLabel.Text);
        PresetLabel.Text=Translate("Presets");
        Describe(PresetTool,"Ultimate 6 · "+PresetLabel.Text);
#if !OFFLINE
        MultiplayerLabel.Text=T("Multiplayer","Mehrspieler");
        Describe(EnginePrevious,T("Previous engines","Vorherige Engines"));
        Describe(EngineNext,T("More engines","Weitere Engines"));
        SetEngineHeading();
#endif
        AdvancedLabel.Text=T("Advanced","Erweitert");
        AdvancedSwitch.ToolTip=T("Show all settings pages","Alle Einstellungsseiten anzeigen");
        AutomationProperties.SetName(AdvancedSwitch,T("Advanced settings","Erweiterte Einstellungen"));
#if !OFFLINE
        Describe(Multiplayer,T("Multiplayer · RP servers and chat","Multiplayer · RP-Server und Chat"));
        Describe(ModsTab,T("Mods · library and installed plugins","Mods · Bibliothek und installierte Plugins"));
        if(ModsPage.Content is ModsWindow mods)mods.ApplyTexts();
        if(OnlinePage.Content is OnlineWindow online)online.ApplyTexts();
#endif
        for(int i=0;i<nav.Count;i++){ nav[i].Content=Catalog.Pages[i]; AutomationProperties.SetName(nav[i],Catalog.Pages[i]); }
        Describe(MinButton,T("Minimize","Minimieren"));
        Describe(CloseButton,T("Close","Schließen"));
        Describe(Zoom,fullscreen?T("Exit fullscreen · F11","Vollbild beenden · F11"):T("Fullscreen · F11","Vollbild · F11"));
        Describe(SearchClose,T("Close search","Suche schließen"));
        Placeholder.Text=T("Search settings","Einstellungen durchsuchen");
        AutomationProperties.SetName(Search,T("Search settings","Einstellungen durchsuchen"));
        Describe(DismissButton,T("Close notice","Hinweis schließen"));
        ReloadButton.Content=T("Reload","Neu laden");
        Describe(OverlayTool,T("Overlay preview · F1","Overlay-Vorschau · F1"));
        OverlayLabel.Text=Translate("Overlay");
        AutomationProperties.SetName(ResetTool,T("Reset","Zurücksetzen"));
        ResetLabel.Text=T("Reset","Zurücksetzen");
        Describe(Profiles,T("Profiles","Profile"));
        ProfileLabel.Text=T("Profiles","Profile");
        Describe(FindTool,T("Search · Ctrl + K","Suchen · Strg + K"));
        Describe(UndoButton,T("Discard changes","Änderungen verwerfen"));
        SaveButton.Content=T("Apply","Übernehmen");
        SaveButton.ToolTip=T("Save changes · Ctrl + S","Änderungen speichern · Strg + S");
        Play.ToolTip=T("Save and play · Ctrl + Enter","Speichern und starten · Strg + Enter");
        AutomationProperties.SetName(Play,T("Play","Spiel starten"));
        if(!running)PlayText.Text=prelaunchWarmup?T("Warming up …","Vorwärmen …"):T("Play","Spiel starten");
        ImportButton.Content=T("Load profile …","Profil laden …");
        ExportButton.Content=T("Save profile as …","Profil speichern unter …");
        ResetAllButton.Content=T("Restore all defaults","Alle Vorgaben wiederherstellen");
        PreviewNote.Text=T("Sample data","Beispieldaten");
        PreviewNext.Content=T("F1  ·  Switch","F1  ·  Wechseln");
        PreviewBack.Content=T("Esc  ·  Back","Esc  ·  Zurück");
    }

    // The launcher language is a draft like every other value: follow it at once.
    void FollowLanguage() {
        string old=ActiveLocale;
        SetLocale(loaded?cfg["launcher_language"]:"en");
        if(ActiveLocale==old)return;
        ApplyTexts();
        Dispatcher.BeginInvoke(()=>{ if(loaded)RedrawHere(); });
    }
}
