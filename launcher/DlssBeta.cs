using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

// Launcher-only settings. No beta flag belongs to a console profile, a shared preset or SixM.
internal static class DlssBeta
{
    internal const int Page=7;
    internal const string Master="dlss5_beta";
    internal const string Title="DLSS 5 Beta";
    internal static bool Owns(string key)=>key.StartsWith("dlss5_",StringComparison.Ordinal);
    internal static readonly Setting Switch=new(0,Title,Source.Launcher,Master,Title,
        "Opens a single-player tab. This experimental U6 feature uses optional community modules and has no NVIDIA certification. Neural Rendering stays off until you select a model. Turning the tab off keeps the shared frame generation setting.|Öffnet einen eigenen Tab für den Einzelspieler. Diese U6-Beta nutzt optionale Community-Module ohne NVIDIA-Zertifizierung. Neural Rendering bleibt bis zur Auswahl aus. Die gemeinsame Einstellung für Zwischenbilder bleibt beim Abschalten erhalten.",
        "off",["off","on"]);

    static Setting Field(string section,string key,string title,string values,string help) =>
        new(Page,section,Source.Launcher,"dlss5_"+key,title,help,values.Split('|')[0],values.Split('|'));

    internal static readonly Setting[] Fields=[
        Field("Graphics card|Grafikkarte","auto","GPU optimization|GPU-Optimierung","on|off",
            "Auto keeps your U6 settings until you enable a module. It then recommends a generator and model size for your GPU. Frame generation stays off if disabled. Turn Auto off to choose the method and size.|Auto behält deine U6-Einstellungen, bis du ein Modul aktivierst. Dann wählt es Verfahren und Modellgröße passend zur GPU. Ausgeschaltete Zwischenbilder bleiben aus. Schalte Auto für die manuelle Wahl ab."),
        Field("Graphics card|Grafikkarte","compat","Compatibility mode|Kompatibilitätsmodus","off|on",
            "Starts with the original U6 renderer and no beta modules. Your selections stay saved. Use this to compare an image or recover after a crash.|Startet mit dem ursprünglichen U6-Renderer ohne Beta-Module. Deine Auswahl bleibt gespeichert. So kannst du das Bild vergleichen oder nach einem Absturz wieder starten."),
        Field("Image|Bild","input","Upscaling|Upscaling","u6|dlss|dlss-rr",
            "Follow U6 uses your current setting. DLSS reconstructs a higher-resolution image. DLSS RR also cleans up ray-traced light and reflections. Each uses its own U6 quality level. A fixed internal resolution takes priority.|Wie in U6 übernimmt deine Auswahl. DLSS baut ein höher aufgelöstes Bild auf. DLSS RR entrauscht zusätzlich Licht und Reflexionen aus dem Raytracing. Es gilt die jeweilige U6-Qualitätsstufe. Eine feste interne Auflösung hat Vorrang."),
        Field("Image|Bild","nr","Neural Rendering","off|on|int8",
            "F5 adjusts light and materials after DLSS or RR. It costs GPU time and can change faces or fine details. On uses the standard model. INT8 tests lower precision for this step alone. Import the listed files below.|F5 bearbeitet Licht und Materialien nach DLSS oder RR. Das kostet GPU-Zeit und kann Gesichter oder Details verändern. An nutzt das normale Modell. INT8 testet für diesen Schritt eine geringere Rechengenauigkeit. Die benötigten Dateien kannst du unten importieren."),
        Field("Image|Bild","scale","Model resolution|Modellauflösung","50|25|30|35|40|45|55|60|65|70|75|80|85|90|95|100",
            "Sets the size used by Neural Rendering on each axis. At 50% the model processes a quarter of the output pixels. Lower values save work at the cost of fine detail.|Bestimmt die Bildgröße für Neural Rendering pro Achse. Bei 50 % verarbeitet das Modell ein Viertel der Ausgabepixel. Kleinere Werte sparen Rechenarbeit, können aber feine Details kosten."),
        Field("Image|Bild","rr","Ray Reconstruction","u6|optimized",
            "Follow U6 keeps your RR model. Optimized requests model F with SM86 on RTX 20/30. Select DLSS RR and enable ray tracing first. Reflection resolution and the response mask for moving objects still follow U6. Use Follow U6 with F5.|Wie in U6 behält dein RR-Modell. Optimiert wählt auf RTX 20/30 Modell F mit SM86. Aktiviere zuerst DLSS RR und Raytracing. Die Auflösung der Reflexionen und die Maske für bewegte Objekte bleiben bei U6. Wähle für F5 „Wie in U6“."),
        Field("Image|Bild","int8","INT8 acceleration|INT8-Beschleunigung","auto|off|precision|performance",
            "For RTX 20/30. Precision favors detail, Performance may introduce artifacts. SR acceleration applies to Performance and Ultra Performance. With RR, select Optimized separately. Auto keeps original SR and uses Precision for optimized RR.|Für RTX 20/30. Präzision schont Details, Leistung kann Bildfehler erzeugen. SR greift bei Leistung und Ultra-Leistung. Für RR separat Optimiert wählen. Auto belässt SR im Original und nutzt Präzision bei optimiertem RR."),
        Field("Motion|Bewegung","fg","Frame generator|Verfahren für Zwischenbilder","auto|mvfg|dlss|f5low",
            "MVFG uses the U6 motion vectors. NVIDIA uses DLSS-G. F5Low generates frames outside U6. Only one method runs. Generated frames improve motion but do not increase the game simulation rate.|MVFG nutzt die Bewegungsvektoren von U6. NVIDIA verwendet DLSS-G. F5Low erzeugt Zwischenbilder außerhalb von U6. Nur ein Verfahren läuft. Mehr Zwischenbilder machen Bewegungen flüssiger, die Spielsimulation bleibt gleich schnell."),
        Field("Motion|Bewegung","reflex","NVIDIA Reflex","u6|off|on|boost",
            "Reflex reduces the queue between input and rendering. Boost also keeps clock speeds higher and can draw more power. NVIDIA frame generation requires Reflex.|Reflex verkürzt die Warteschlange zwischen Eingabe und Bildberechnung. Boost hält zusätzlich den Takt hoch und kann mehr Strom brauchen. NVIDIA-Zwischenbilder benötigen Reflex.")
    ];

    // One on/off setting, shared with Quick Start and Graphics. Do not register a duplicate
    // key in Catalog, reset it with beta settings, or put a second copy into shared presets.
    internal static Setting Motion=>Catalog.Keys["frame_generation"] with {
        Page=DlssBeta.Page,SectionText="Motion|Bewegung",NameText="Frame generation|Frame Generation",
        HelpText="This is the same setting as Quick Start. Off stops all frame generation, including F5Low. 2× adds one image per rendered frame. Higher values can increase latency or cause artifacts. The method is saved for next time.|Dies ist die Einstellung aus dem Schnellstart. Aus stoppt alle Zwischenbilder einschließlich F5Low. 2× ergänzt ein Bild pro berechnetem Bild. Höhere Werte können Latenz und Bildfehler erhöhen. Das Verfahren bleibt für später gespeichert."
    };

    internal static string Label(string key,string v)=>v switch {
        "on"=>T("On","An"),"off"=>T("Off","Aus"),"auto"=>"Auto","u6"=>T("Follow U6","Wie in U6"),
        "optimized"=>T("Optimized","Optimiert"),"int8"=>"INT8","precision"=>T("Precision","Präzision"),
        "performance"=>T("Performance","Leistung"),"dlss" when key=="dlss5_fg"=>"NVIDIA DLSS-G",
        "dlss"=>"DLSS","dlss-rr"=>"DLSS RR","mvfg"=>"U6 MVFG","f5low"=>"F5Low","boost"=>"Boost",
        _ when key=="dlss5_scale"=>v+" %",_=>v.Replace('x','×')
    };

    internal sealed record Gpu(int Series,string Name,long Memory,int Driver)
    {
        internal bool Older=>Series is 20 or 30;
        internal bool Supported=>Series!=0;
        internal int Scale=>Memory is >0 and <=(8L<<30)?35:Series switch {20=>40,30=>50,40=>65,_=>75};
        internal string Method=>Older?"mvfg":"dlss";
        internal string Reason=>Series switch {
            20=>F("On Turing, U6 MVFG uses the game's motion vectors without a DLSS-G module. INT8 RR is optional. Start NR at {0}% to limit GPU load.","Auf Turing nutzt U6 MVFG die Bewegungsvektoren des Spiels ohne DLSS-G-Modul. INT8 für RR ist optional. Starte NR mit {0} %, um die GPU-Last zu begrenzen.",Scale),
            30=>F("On Ampere, U6 MVFG needs no extra module. INT8 for RR is optional. Start NR at {0}% to leave room for ray tracing.","Auf Ampere kommt U6 MVFG ohne Zusatzmodul aus. INT8 für RR ist optional. Starte NR mit {0} %, damit Spielraum für Raytracing bleibt.",Scale),
            40=>T("Ada supports NVIDIA frame generation at 2×. SR and RR use the original NVIDIA libraries.","Ada unterstützt NVIDIA-Zwischenbilder mit 2×. SR und RR nutzen die Originalbibliotheken von NVIDIA."),
            50=>T("Blackwell supports native multi frame generation, SR and RR without SM86. Optional Neural Rendering requests the NVIDIA model through the unsigned F5 module.","Blackwell unterstützt native Mehrfach-Zwischenbilder, SR und RR ohne SM86. Für optionales Neural Rendering fordert das unsignierte F5-Modul das NVIDIA-Modell an."),
            _=>T("No unambiguous supported GeForce RTX detected. U6 remains unchanged.","Keine eindeutige unterstützte GeForce RTX erkannt. U6 bleibt unverändert.")
        };
    }

    internal static Gpu Detect(IEnumerable<Hardware.Adapter> adapters) {
        var list=adapters.Where(a=>a.Nvidia).ToArray();
        if(list.Length!=1)return new(0,T("GPU unknown","GPU unbekannt"),0,0);
        var a=list[0];
        var match=Regex.Match(a.Name,@"\bGeForce\s+RTX\s+(20|30|40|50)\d{2}(?:D|Ti|Super)?\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        var driver=Regex.Match(a.Driver??"",@"^(\d{3,4})\.(\d{2})\b");
        // The mobile RTX 2050 is an Ampere GA107 despite the 20-series product name.
        int series=match.Success?int.Parse(match.Groups[1].Value):0;
        if(series==20 && match.Value.EndsWith("2050",StringComparison.Ordinal))series=30;
        return new(series,a.Name,a.Memory,
            driver.Success?int.Parse(driver.Groups[1].Value+driver.Groups[2].Value):0);
    }

    internal sealed record Plan(Gpu Card,string Input,string Generator,int Factor,string Reflex,
        string Nr,int Percent,string Acceleration,string? Problem,bool KeepGeneration,bool OverrideInput,bool OverrideReflex)
    {
        internal bool F5=>Nr!="off" || Generator=="f5low";
        internal bool Sm86=>Acceleration!="off" || (!KeepGeneration && Card.Older && Generator=="dlss");
        internal bool Rr=>Input=="dlss-rr";
        internal bool Staged=>F5 || Sm86;
        internal void Apply(ProcessStartInfo start) {
            if(Problem!=null)throw new IOException(Problem);
            void Set(string key,string value)=>start.Environment["U6_PLAN_LARP_"+key]=value;
            if(OverrideInput || F5)Set("UPSCALER",Input);
            if(OverrideReflex)Set("REFLEX",Reflex);
            if(KeepGeneration)return;
            if(Rr && Sm86 && Acceleration!="off")Set("DLSS_RR_PRESET","f");
            Set("REFLEX",Reflex);
            Set("FRAME_GENERATION",Generator is "off" or "f5low"?"off":Factor+"x");
            Set("FRAME_GENERATOR",Generator=="dlss"?"dlss":"mvfg");
            // U6's native presenter asks NGX directly. Keep Streamline for supported
            // hardware only, without changing the architecture seen by other modules.
            Set("FG_BACKEND",Generator=="dlss" && !Card.Older?"streamline":"native");
            Set("MFG_UNLOCKER","0");
            Set("STREAMLINE_VERIFY","1");
            start.Environment.Remove("U6_PLAN_LARP_MFG_UNLOCKER_DLL");
            start.Environment.Remove("U6_PLAN_LARP_FG_PACE_MADE");
            start.Environment.Remove("U6_PLAN_LARP_FRAME_CAP");
            if(Staged)start.Environment["U6_BETA_F5"]=!F5?"sm86":Generator=="f5low"?"f5low":"nr";
            Set("U6_AUTO_FSR","0");
            Set("U6_FG_FALLBACK","0");
            Set("XESS_FG","off");
            Set("FRAME_WARP","off");
            if(Staged)Set("NO_MODS","1");
        }
    }
}

sealed partial class Configuration
{
    internal bool CoreCheck {get;set;}
    internal bool BetaEnabled=>!CoreCheck && IsLmb && !External && this[DlssBeta.Master]=="on";
    internal string BetaFolder=>At(DlssBeta.Title);
    internal DlssBeta.Gpu BetaGpu=>DlssBeta.Detect(Hardware.Adapters);
    internal DlssBeta.Plan? CurrentBeta=>BetaEnabled && this["dlss5_compat"]!="on"?BetaPlan(BetaGpu):null;
    internal DlssBeta.Plan? RequireBeta() {
        var plan=CurrentBeta;
        if(plan?.Problem!=null)throw new IOException(plan.Problem);
        if(plan!=null)foreach(var file in DlssProvider.Required(plan))
            if(!File.Exists(Path.Combine(BetaFolder,file.Name)))
                throw new FileNotFoundException(T("Missing in DLSS 5 Beta","Fehlt in DLSS 5 Beta")+" · "+file.Name);
        return plan;
    }
    internal DlssBeta.Plan? BetaPlan(DlssBeta.Gpu card) {
        if(!BetaEnabled || this["dlss5_compat"]=="on" || !card.Supported)return null;
        string Read(string name)=>this["dlss5_"+name];
        bool automatic=Read("auto")=="on";
        string input=Read("input")=="u6"?this["upscaler"]:Read("input");
        bool rr=input=="dlss-rr";
        string nr=Read("nr");
        string generation=this["frame_generation"];
        string fg=generation=="off"?"off":automatic?"auto":Read("fg");
        int factor=generation=="off"?1:int.Parse(generation[..1]);
        bool optimized=card.Older && Read("rr")=="optimized";
        string acceleration=card.Older?Read("int8"):"off";
        if(!card.Older && nr=="int8")nr="off";
        if(acceleration=="auto")acceleration=optimized?"precision":"off";
        bool keep=nr=="off" && acceleration=="off" && (fg is "auto" or "off");
        if(keep && fg=="auto")fg=this["frame_generator"];
        else if(fg=="auto"){
            fg=input=="off"?"off":card.Series==40 && factor>2?"mvfg":card.Method;
            if(fg=="off")factor=1;
        }
        string reflex=Read("reflex")=="u6"?this["reflex"]:Read("reflex");
        if(!keep && fg is "dlss" or "f5low" && Read("reflex")=="u6" && reflex=="off")reflex="on";
        string? error=null;
        if(card.Driver==0 && (nr!="off" || fg=="f5low" || acceleration!="off" || (!keep && fg=="dlss" && card.Older)))
            error=T("NVIDIA driver version unknown. Check your driver or use compatibility mode.","NVIDIA-Treiberversion unbekannt. Prüfe deinen Treiber oder wähle den Kompatibilitätsmodus.");
        else if(optimized && (!rr || acceleration=="off"))
            error=T("Optimized RR needs DLSS RR and INT8 enabled.","Optimiertes RR benötigt DLSS RR und aktives INT8.");
        else if(rr && (!keep || Read("input")!="u6") && this["ray_tracing"]=="off")
            error=T("Enable ray tracing for DLSS RR.","Aktiviere Raytracing für DLSS RR.");
        else if(rr && !optimized && acceleration!="off")
            error=T("Select Optimized RR or turn INT8 off.","Wähle optimiertes RR oder schalte INT8 aus.");
        else if(acceleration!="off" && (!card.Older || card.Driver<58000))
            error=T("INT8 SR/RR requires RTX 20/30 and driver R580 or newer.","INT8 für SR/RR braucht RTX 20/30 und mindestens Treiber R580.");
        else if((nr!="off" || fg=="f5low" || acceleration!="off") && input is not ("dlss" or "dlss-rr"))
            error=T("Choose DLSS or DLSS RR in this tab first.","Wähle hier zuerst DLSS oder DLSS RR.");
        else if(!rr && acceleration!="off" && (Pinned || this["upscaler_mode"] is not ("performance" or "ultra performance")))
            error=T("INT8 SR needs Performance or Ultra Performance with automatic internal resolution.","INT8 für SR braucht Leistung oder Ultra-Leistung bei automatischer interner Auflösung.");
        else if(!keep && fg!="off" && input=="off")
            error=T("Frame generation requires an upscaler.","Für Zwischenbilder zuerst Upscaling einschalten.");
        else if((!keep || Read("reflex")!="u6") && fg is "dlss" or "f5low" && reflex=="off")
            error=T("Select Reflex On or Boost for this generator.","Wähle für dieses Verfahren Reflex An oder Boost.");
        else if(!keep && fg=="dlss" && card.Series==40 && factor>2)
            error=T("Select 2× for RTX 40 DLSS-G or use U6 MVFG.","Wähle 2× für RTX 40 DLSS-G oder nutze U6 MVFG.");
        else if(!keep && fg=="dlss" && card.Older && card.Driver<58000)
            error=T("SM86 requires driver R580 or newer.","SM86 benötigt mindestens Treiber R580.");
        else if((nr!="off" || fg=="f5low") && card.Driver<61656)
            error=T("F5 requires driver 616.56 or newer.","F5 benötigt Treiber 616.56 oder neuer.");
        var plan=new DlssBeta.Plan(card,input,fg,factor,reflex,nr,automatic?card.Scale:int.Parse(Read("scale")),acceleration,error,
            keep,Read("input")!="u6",Read("reflex")!="u6");
        // F5 owns SR/RR when it receives the DLSS input. SM86 may then supply only DLSS-G.
        if(plan.F5 && acceleration!="off")return plan with {Problem=T(
            "F5 needs the original SR/RR input. Choose Follow U6 for RR and INT8 Auto. SM86 can still provide NVIDIA FG.",
            "F5 benötigt die Originaleingabe für SR/RR. Wähle bei RR „Wie in U6“ und bei INT8 „Auto“. SM86 kann weiterhin NVIDIA FG übernehmen.")};
        return plan;
    }
}
