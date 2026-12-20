using System.IO;
using System.Windows;
using static Coast.Loc;

namespace Coast;

public partial class Shell
{
    void OpenPresets(object sender,RoutedEventArgs e) {
        if(!loaded)return;
        Picker.IsOpen=Flyout.IsOpen=false;
        var dialog=new PresetWindow(cfg,Clipboard.GetText,preset=>{
            if(running || prelaunchWarmup || WarmingUp || installing!=null)
                throw new InvalidOperationException(T("Wait for the game, warmup or installation to finish.","Warte, bis Spiel, Warmup oder Installation beendet sind."));
            CheckGame();
            if(preset.Engine=="u6" && !File.Exists(cfg.Engine))throw new IOException(T("Ultimate 6 is missing.","Ultimate 6 fehlt."));
            cfg.InjectPreset(preset);
        }){Owner=this};
        if(dialog.ShowDialog()!=true)return;
        infoEngine=cfg.Runtime;
#if !OFFLINE
        BuildEngineCards();
#endif
        RedrawHere();
        CheckWarmupNeed();
        Tell(cfg.Runtime?.Name+" · "+T("Preset saved.","Preset gespeichert."));
    }
}

internal partial class PresetWindow : Window
{
    readonly Configuration cfg;
    readonly Func<string> readClipboard;
    readonly Action<Configuration.SharedPreset> apply;
    Configuration.SharedPreset? pending;

    internal PresetWindow(Configuration configuration,Func<string> clipboard,Action<Configuration.SharedPreset> inject) {
        cfg=configuration;
        readClipboard=clipboard;
        apply=inject;
        InitializeComponent();
        PresetHeading.Text=Translate("Presets");
        Title="Ultimate 6 · "+PresetHeading.Text;
        Language=System.Windows.Markup.XmlLanguage.GetLanguage(LocaleTag);
        System.Windows.Automation.AutomationProperties.SetName(CloseButton,T("Close","Schließen"));
        CodeLabel.Text=T("Preset code","Preset-Code");
        PasteText.Text=T("Paste","Einfügen");
        Placeholder.Text=T("U6 / LMB / VODKA / Fidelity (Ctrl+V)","U6 / LMB / VODKA / Fidelity (Strg+V)");
        // Keep one extra character so an overlong paste is rejected, never silently accepted.
        Code.MaxLength=Configuration.MaxPresetLength+1;
        Reset();
    }

    void Reset() {
        pending=null;
        Brand.Text=cfg.Runtime?.Name??"Ultimate 6";
        Copy.IsEnabled=!cfg.External || cfg.Native!=null;
        CopyText.Text=T("Copy preset","Preset kopieren");
        InjectText.Text=T("Inject preset","Preset prüfen");
        InjectIcon.Text="\uE8CB";
        Inject.IsEnabled=!string.IsNullOrWhiteSpace(Code.Text);
        Placeholder.Visibility=Code.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        Hint.Text=T("Review a code before applying it, or copy your own preset to share.",
              "Prüfe den Code vor dem Übernehmen oder kopiere dein eigenes Preset zum Teilen.");
    }

    void CodeChanged(object sender,System.Windows.Controls.TextChangedEventArgs e)=>Reset();

    void PasteClick(object sender,RoutedEventArgs e) {
        try {
            string text=readClipboard().Trim();
            if(text.Length==0)throw new InvalidDataException(T("No text in the clipboard.","Die Zwischenablage enthält keinen Text."));
            if(text.Length>Configuration.MaxPresetLength)throw new InvalidDataException(T("Preset code too long.","Der Preset-Code ist zu lang."));
            if(Code.Text==text)Reset();
            else Code.Text=text;
            Code.Focus();
            Code.SelectAll();
            Code.ScrollToHome();
        } catch(Exception ex){ ShowError(ex); }
    }

    void CopyClick(object sender,RoutedEventArgs e) {
        if(pending!=null){ Reset(); Hint.Text=T("Nothing changed.","Keine Änderungen."); return; }
        try {
            Clipboard.SetText(cfg.CopyPreset());
            Hint.Text=T("Your preset code is ready to share. Paste it into a message.",
                "Dein Preset-Code ist kopiert. Füge ihn in eine Nachricht ein.");
        } catch(Exception ex){ ShowError(ex); }
    }

    void ShowError(Exception ex) {
        Reset();
        Hint.Text=ex is System.Runtime.InteropServices.ExternalException?
            T("Clipboard unavailable. Try again.","Zwischenablage gerade belegt. Versuche es erneut."):ex.Message;
    }

    void InjectClick(object sender,RoutedEventArgs e) {
        try {
            if(pending!=null){ apply(pending); DialogResult=true; return; }
            Review();
        } catch(Exception ex){ ShowError(ex); }
    }

    void Review() {
        var preset=Configuration.ReadPreset(Code.Text);
        pending=preset;
        var target=EngineStore.Find(preset.Engine)??throw new InvalidDataException(preset.Engine);
        Brand.Text=target.Name;
        var same=target.Builtin?!cfg.External:cfg.Runtime?.Id==target.Id && cfg.Native!=null;
        var count=same?preset.Values.Count(pair=>cfg[pair.Key]!=pair.Value):preset.Values.Count;
        Hint.Text=target.Name+"   ·   "+count+" "+(same?T("changed settings","geänderte Einstellungen"):T("settings · switch engine","Einstellungen · Engine wechseln"))+"\n"+
            T("Replace current settings, including unsaved edits?","Aktuelle und ungespeicherte Einstellungen ersetzen?");
        Copy.IsEnabled=true;
        CopyText.Text=T("Cancel","Abbrechen");
        InjectText.Text=T("Apply preset","Übernehmen");
        InjectIcon.Text="\uE73E";
    }
}
