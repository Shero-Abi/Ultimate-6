using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static Coast.Loc;

namespace Coast;

public partial class Shell
{
    bool checkingPackages;
    bool hasRecoveredSession;
    DlssBeta.Plan? BetaGenerator=>cfg.CurrentBeta is {Problem:null,KeepGeneration:false} p?p:null;
    string ActiveUpscaler=>cfg.CurrentBeta?.Input??cfg["upscaler"];
    bool RrAvailable=>ActiveUpscaler=="dlss-rr" && cfg["ray_tracing"]!="off";
    bool MoveBetaAction(int direction) {
        if(page!=DlssBeta.Page || !advanced || Finding || !Rows.IsKeyboardFocusWithin)return false;
        var actions=Rows.Children.OfType<Button>().ToArray();
        int index=Array.FindIndex(actions,b=>b.IsKeyboardFocused);
        if(index<0 && (direction<0 || selected!=rows.Count-1))return false;
        if(index+direction<0)FocusRow(rows.Count-1);
        else if(index+direction<actions.Length){
            var next=actions[index+direction];
            next.Focus();
            next.BringIntoView();
        }
        return true;
    }
    static string PageName(int index)=>index==DlssBeta.Page?DlssBeta.Title:Catalog.Pages[index];
    void OpenBeta(object sender,RoutedEventArgs args) { if(cfg.BetaEnabled)OpenCategory(DlssBeta.Page); }

    bool BetaEditable(string key) {
        if(key is DlssBeta.Master or "dlss5_compat")return true;
        var card=cfg.BetaGpu;
        if(!card.Supported || cfg["dlss5_compat"]=="on")return false;
        bool manual=cfg["dlss5_auto"]=="off";
        return key switch {
            "dlss5_scale"=>manual && cfg.BetaPlan(card)?.Nr!="off",
            "dlss5_fg"=>manual,
            "dlss5_rr" or "dlss5_int8"=>card.Older,
            _=>true
        };
    }

    Choice[] BetaChoices(Setting s) {
        var card=cfg.BetaGpu;
        var values=s.Values.AsEnumerable();
        if(s.Key=="dlss5_nr" && !card.Older)values=["off","on"];
        if(s.Key=="dlss5_scale")values=values.OrderBy(int.Parse);
        return values.Select(v=>new Choice(v,s.Label(v))).ToArray();
    }

    string BetaValue(string key,string savedValue) {
        if(key is DlssBeta.Master or "dlss5_compat")return savedValue;
        var plan=cfg.BetaPlan(cfg.BetaGpu);
        if(plan==null)return "—";
        return key switch {
            "dlss5_fg" when plan.KeepGeneration=>DlssBeta.Label(key,"u6"),
            "dlss5_fg" when cfg["dlss5_auto"]=="on"=>DlssBeta.Label(key,plan.Generator),
            "dlss5_nr"=>DlssBeta.Label(key,plan.Nr),
            "dlss5_scale" when plan.Nr=="off"=>"—",
            "dlss5_scale"=>plan.Percent+" %",
            "dlss5_rr" or "dlss5_int8" when !plan.Card.Older=>T("Native","Nativ"),
            _=>savedValue
        };
    }

    string BetaHelp(Setting s) {
        if(s.Key is DlssBeta.Master or "frame_generation")return s.Help;
        if(!BetaEditable(s.Key)){
            if(!cfg.BetaGpu.Supported)return s.Help;
            if(cfg["dlss5_compat"]=="on")return T("Compatibility mode is active.","Kompatibilitätsmodus ist aktiv.")+" "+s.Help;
            if(s.Key is "dlss5_int8" or "dlss5_rr")return T("This GPU uses NVIDIA's own SR and RR.","Diese GPU nutzt SR und RR von NVIDIA.")+" "+s.Help;
            if(s.Key=="dlss5_scale" && cfg.CurrentBeta?.Nr=="off")return T("Enable Neural Rendering first.","Zuerst Neural Rendering einschalten.")+" "+s.Help;
            if(cfg["dlss5_auto"]=="on")return T("Turn off GPU optimization for manual control.","Schalte für die manuelle Wahl die GPU-Optimierung aus.")+" "+s.Help;
        }
        return s.Help;
    }

    string BetaStatus(DlssBeta.Plan? p) {
        if(p==null)return T("Original U6 settings","Originale U6-Einstellungen");
        if(p.Problem!=null)return p.Problem;
        string input=Catalog.Keys["upscaler"].Label(p.Input);
        if(p.Rr)input+=" · "+(p.Acceleration!="off" || cfg["rr_preset"]=="default"?"F":Catalog.Keys["rr_preset"].Label(cfg["rr_preset"]))+
            " · "+(cfg.Pinned?cfg.InternalLabel(cfg["internal_resolution"]):cfg["rr_mode"]=="default"?
                Catalog.Keys["upscaler_mode"].Label(cfg["upscaler_mode"]):Catalog.Keys["rr_mode"].Label(cfg["rr_mode"]));
        string fg=p.Generator=="off"?DlssBeta.Label("","off"):
            (p.KeepGeneration?Catalog.Keys["frame_generator"].Label(p.Generator):DlssBeta.Label("dlss5_fg",p.Generator))+" "+p.Factor+"×";
        string result=input+"  ·  "+fg+"  ·  Reflex "+DlssBeta.Label("",p.Reflex);
        if(p.Rr){
            result+="\n"+T("Reflections","Reflexionen")+" · "+Catalog.Keys["rr_reflections"].Label(cfg["rr_reflections"]);
            if(cfg.Supported(Catalog.Keys["rr_responsivity"]) && cfg["rr_responsivity"]=="on")
                result+=" · "+T("Response mask","Reaktionsmaske");
        }
        if(p.Nr!="off")result+=$"\nNR {p.Percent} %"+(p.Nr=="int8"?" · INT8":"");
        if(p.Sm86)result+="\nSM86 · "+(p.Generator=="dlss"?"DLSS-G ":"")+
            (p.Acceleration=="off"?"":(p.Rr?"RR F ":T("SR preset · ","SR-Vorgabe · "))+DlssBeta.Label("",p.Acceleration));
        if(p.Sm86 && p.Generator=="dlss")result+="\n"+T(
            "Experimental NGX path. If your GPU reports no support, select U6 MVFG.",
            "Experimenteller NGX-Pfad. Meldet die GPU keine Unterstützung, wähle U6 MVFG.");
        if(p.F5 && p.Sm86)result+="\n"+T(
            "F5 and SM86 together are untested in game. Try MVFG first.",
            "F5 und SM86 zusammen sind im Spiel ungeprüft. Teste zuerst MVFG.");
        if(p.Card.Series==20 && p.Sm86 && p.Generator=="dlss" && p.Factor>2)result+="\n"+T(
            "Above 2× is unverified on Turing. Start at 2×.",
            "Über 2× ist auf Turing ungeprüft. Beginne mit 2×.");
        if(p.Sm86 && p.Rr && p.Acceleration!="off")result+="\n"+T(
            "INT8 RR is requested. Only the SM86 log can confirm activation.",
            "INT8 für RR ist angefordert. Erst das SM86-Protokoll bestätigt die Aktivierung.");
        if(p.Staged)result+="\n"+T("Separate copy with community modules. Other mods stay off. Restarting with an F2 profile leaves the beta modules off.",
            "Separate Kopie mit Community-Modulen. Andere Mods bleiben aus. Nach einem F2-Profilneustart sind die Beta-Module aus.");
        return result;
    }

    void ShowBetaInfo(Setting s) {
        var card=cfg.BetaGpu;
        var plan=cfg.BetaPlan(card);
        void Line(string value,double size,Color color,int top=0,bool strong=false) {
            var label=Text(value,size,color,strong?FontWeights.SemiBold:FontWeights.Normal);
            label.Margin=new Thickness(0,top,10,0);
            InfoBody.Children.Add(label);
        }
        Line(s.Name,24,Colors.White,0,true);
        Line(BetaHelp(s),17,Colors.White,9);
        if(s.Key=="dlss5_nr" || plan is {Nr:not "off"}){
            if(card.Supported && card.Series<50)
                Line(T("On this GPU NR uses the modified, unsigned ShortFuse runtime.",
                    "NR nutzt auf dieser GPU die veränderte, unsignierte ShortFuse-Laufzeit."),15,PinkC,6);
            if(card.Older && (s.Key=="dlss5_nr" || plan?.Nr=="int8"))
                Line(T("INT8 NR on RTX 20/30 is experimental and unverified in U6.",
                    "INT8-NR auf RTX 20/30 ist experimentell und in U6 noch nicht im Spiel geprüft."),15,SoftC,5);
        }
        InfoBody.Children.Add(new Border{Height=1,Background=ColorOf("Rule"),Margin=new Thickness(0,16,10,0)});
        Line(card.Name.Replace("NVIDIA GeForce ","")+(card.Memory>0?$"  ·  {Math.Round(card.Memory/(double)(1L<<30))} GB":""),18,PinkC,14,true);
        if(card.Driver>0)Line(T("Driver ","Treiber ")+$"{card.Driver/100}.{card.Driver%100:00}",14,SoftC,3);
        Line(card.Reason,16,SoftC,7);
        Line(T("NEXT SINGLE-PLAYER START","NÄCHSTER EINZELSPIELERSTART"),13,VioletC,17,true);
        Line(BetaStatus(plan),16,plan?.Problem!=null?PinkC:Colors.White,6);
        if(hasRecoveredSession)Line(T(
            "A previous session was preserved. Open the beta folder to inspect it.",
            "Eine frühere Sitzung wurde aufbewahrt. Du findest sie im Beta-Ordner."),15,PinkC,9);
        if(plan is {Staged:true,Problem:null}) {
            var missing=DlssProvider.Required(plan).Where(f=>!File.Exists(Path.Combine(cfg.BetaFolder,f.Name))).Select(f=>f.Name);
            if(missing.Any())Line(T("Missing in the beta folder","Fehlt im Beta-Ordner")+"\n"+string.Join("\n",missing),15,PinkC,9);
            else Line(T("Files present. Check hashes before launch.","Dateien vorhanden. Prüfsummen vor dem Start prüfen."),15,SoftC,9);
        }
    }

    async Task CheckBetaFiles(bool import) {
        if(checkingPackages || prelaunchWarmup || running)return;
        var plan=cfg.CurrentBeta;
        if(plan?.Problem!=null){Tell(plan.Problem);return;}
        if(plan is not {Staged:true}){Tell(T("This selection needs no extra files.","Diese Auswahl benötigt keine Zusatzdateien."));return;}
        try {
            string target=cfg.BetaFolder;
            string? source=null;
            if(import){
                var picker=new Microsoft.Win32.OpenFolderDialog{Title=T("Select the folder with the requested packages","Ordner mit den benötigten Paketen auswählen")};
                if(picker.ShowDialog(this)!=true)return;
                source=picker.FolderName;
            }
            checkingPackages=true;
            Tell(T("Checking the selected files …","Prüfe die ausgewählten Dateien …"));
            await Task.Run(()=>{
                if(source==null)DlssProvider.Check(target,plan);
                else DlssProvider.Import(source,target,plan);
            });
            if(!closingApp && cfg.CurrentBeta==plan)Tell(T("Package hashes match. Game compatibility is untested.","Paket-Prüfsummen stimmen. Spielkompatibilität bleibt ungeprüft."));
        }catch(Exception ex){if(!closingApp && cfg.CurrentBeta==plan)Tell(ex.Message);}
        finally{
            checkingPackages=false;
            if(!closingApp)ShowInfo();
        }
    }

    void AddBetaActions() {
        hasRecoveredSession=false;
        try {
            hasRecoveredSession=Directory.Exists(cfg.BetaFolder) &&
                Directory.EnumerateDirectories(cfg.BetaFolder,"Session-1.0.8.recovered-*").Any();
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){Trace.WriteLine(e.Message);}
        var summary=Text(BetaStatus(cfg.BetaPlan(cfg.BetaGpu)),16,SoftC);
        summary.Margin=new Thickness(15,14,10,6);
        Rows.Children.Add(summary);
        void Add(string name,Action action) {
            var button=ActionButton(name,()=>Guard(action));
            button.SetResourceReference(ForegroundProperty,"Pink");
            button.HorizontalAlignment=HorizontalAlignment.Left;
            button.Padding=new Thickness(14,8,8,8);
            Rows.Children.Add(button);
        }
        Add(T("Open beta folder","Beta-Ordner öffnen"),()=>{
            Directory.CreateDirectory(cfg.BetaFolder);
            Process.Start(new ProcessStartInfo(cfg.BetaFolder){UseShellExecute=true});
        });
        Add(T("Import files …","Dateien importieren …"),()=>_=CheckBetaFiles(true));
        Add(T("Check files","Dateien prüfen"),()=>_=CheckBetaFiles(false));
        Add(T("Restore original U6 settings","Originale U6-Einstellungen wiederherstellen"),()=>{
            cfg.Reset(DlssBeta.Fields);
            cfg[DlssBeta.Master]="off";
            Navigate(0);
            FocusRow(Math.Max(0,rows.FindIndex(r=>r.Setting.Key==DlssBeta.Master)));
            Tell(T("Beta off. Apply to save.","Beta aus. Mit Übernehmen speichern."));
        });
    }
}
