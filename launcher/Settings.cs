using static Coast.Loc;

namespace Coast;

enum Source { Picture, Extra, Menu, Control, Options, Launcher }

// Name, help and section are "English|Deutsch" pairs (Loc.P).
record Setting(int Page, string SectionText, Source File, string Key, string NameText, string HelpText,
               string Initial, string[] Values)
{
    public string Name => P(NameText);
    public string Help => P(HelpText);
    public string Section => P(SectionText);

    public string Label(string v)=>Translate(ValueLabel(v));

    string ValueLabel(string v)
    {
        if(DlssBeta.Owns(Key))return DlssBeta.Label(Key,v);
        if(Key=="@menu.perf_overlay")return v switch{
            "0"=>T("Off","Aus"),"mini"=>T("Compact","Kompakt"),"1"=>T("Detailed","Detailliert"),_=>v
        };
        if(Key.StartsWith('@'))return v switch {
            "0" or "1" when Key is "@controls.enabled" or "@controls.keyboard_driving" or "@menu.mfg_unlocker" or "@menu.advisor" or "@menu.panel_small_detail" or "@menu.stretch" or
                "@menu.ds_haptics" or "@menu.ds_triggers" or "@env.fp16_full" or "@env.defer_lists" or "@env.send_as_prepared" or
                "@controls.vehicle_auto_center" or "@controls.invert_y" or "@controls.wheel_invert"=>v=="1"?T("On","An"):T("Off","Aus"),
            _ when v is not ("auto" or "default") && Key is "@menu.stream_budget" or "@menu.card_budget" or "@env.rt_positions_mb"=>v+" MB",
            _ when Key is "@menu.see" or "@menu.panel_scale" or "@menu.panel_opacity"=>v+"%",
            _ when Key=="@menu.haptics_gain"=>v+" dB",
            _ when Key=="@ini.frame_rate" && v!="default"=>v+" FPS",
            "false" or "off"=>T("Off","Aus"),"true" or "on"=>T("On","An"),
            "series-s"=>"Series S", "series-x"=>"Series X", "ps5-pro"=>"PS5 Pro", "high-end"=>"High End", "low-end"=>"Low End",
            "match_monitor"=>T("Monitor resolution","Monitorauflösung"),"default"=>T("Default","Standard"),
            "custom"=>T("Custom","Eigene"),"balanced"=>T("Balanced","Ausgewogen"),"quality"=>T("Quality","Qualität"),
            "perf" or "performance"=>"Performance", "dlss-rr"=>"DLSS RR","dlss"=>"DLSS","fsr"=>"FSR","xess"=>"XeSS",
            "mvfg"=>"MVFG","skodar"=>"Skodar","dittosr"=>"DittoSR","compact" or "mini"=>T("Compact","Kompakt"),
            "medium" when Key=="@ui.perf_overlay"=>T("Detailed","Detailliert"),"detailed"=>T("Detailed","Detailliert"),"auto"=>T("Automatic","Automatisch"),
            "0" when Key=="@display.frame_rate"=>T("Uncapped","Unbegrenzt"),
            _ when Key.EndsWith(".resolution")=>v.Replace("x"," × "),
            _ when v.Length>0=>char.ToUpperInvariant(v[0])+v[1..].Replace('_',' '),_=>v
        };
        if (Key is "frame_rate" or "desired_fps" && v!="default") return v=="unlimited"?T("Unlimited","Unbegrenzt"):v+" FPS";
        if (Key == "lmb_profile") return v switch {
            "custom"=>T("Custom","Eigene Einstellungen"), "Default"=>T("U6 Default","U6-Standard"),
            "XSX"=>"Xbox Series X", "Series S"=>"Xbox Series S", _=>v
        };
        if (Key == "lmb_official_profile") return v switch {
            "auto"=>T("Automatic","Automatisch"), "XSX"=>"Xbox Series X", "Series S"=>"Xbox Series S", _=>v
        };
        if (Key == "subrender_lpt" && v == "dynamic") return T("Dynamic","Dynamisch");
        if (Key == "paper_white") return v+" nits";
        if (Key == "launcher_language") return LanguageName(v);
        if (Key == "graphics_preset") return v switch { "console" => T("Original","Original"), "auto" => "Auto", "balanced" => T("Balanced","Balance"), "performance" => T("Performance","Leistung"), _ => v };
        if (Key == "lmb_hud") return v switch { "compact"=>T("Compact","Kompakt"), "expanded"=>T("Detailed","Details"), _=>T("Off","Aus") };
        if (Key == "perf_overlay") return v switch { "mini" => T("Compact","Kompakt"), "1" or "medium" => T("Detailed","Details"), _ => T("Off","Aus") };
        if (Key == "ds_lightbar") return v switch { "dynamic" => T("Dynamic","Dynamisch"), "blue" => T("Blue","Blau"), "amber" => T("Amber","Gold"), "red" => T("Red","Rot"), "white" => T("White","Weiß"), "off" => T("Off","Aus"), _ => "Magenta" };
        if (v == "default") return Key switch { "resolution" => T("Console default","Konsolenvorgabe"), "internal_resolution" or "upscaler" or "frame_generator" => T("Automatic","Automatisch"), "stream_budget" => T("Game","Spiel"), _ => T("Default","Standard") };
        if (Key == "language") return v switch { "de" => "Deutsch", "en" => "English", "it" => "Italiano", "fr" => "Français", "es" => "Español", "pl" => "Polski", "tr" => "Türkçe", "zh-CN" => "简体中文", "zh-TW" => "繁體中文", "pt-BR" => "Português", "ru" => "Русский", _ => v };
        if (Key is "resolution" or "vodka_resolution") return v.Replace("x", " × ");
        if (Key is "stream_budget" or "card_budget") return v+" MB";
        if (Key is "panel_opacity" or "panel_scale") return v+" %";
        if (Key is "object_detail_distance" or "grass_lod" or "texture_distance_all" or "upscaler_sharpening"
            or "tex_lod_scale_buildings" or "tex_lod_scale_objects" or "tex_lod_scale_hd" && v!="off")
            return (double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)*100).ToString("0")+" %";
        if (Key is "tex_lod_scale_lod" or "tex_lod_scale_slod1" or "tex_lod_scale_slod2" or "tex_lod_scale_slod3" or "tex_lod_scale_slod4"
            or "tex_lod_scale_mat_high" or "tex_lod_scale_mat_med" or "tex_lod_scale_mat_low" or "tex_lod_scale_orphan_hd")
            return v+"×";
        if (Key == "rr_preset" && v is "d" or "e" or "f") return v.ToUpperInvariant();
        if (Key == "hdr_tonemap") return v switch {
            "renodx" => "RenoDX", "psychov" => "PsychoV", "renodrt" => "RenoDRT",
            "aces" => "ACES", "dice" => "DICE", "reinhard" => "Reinhard",
            "game" => T("Game","Spiel"), _ => T("Off","Aus")
        };
        if (Key is "rt_directional_shadows" or "rt_local_shadows" && v=="medium")return T("Full","Voll");
        if (Key=="directional_shadow_quality" && v!="default")return v switch {
            "low"=>"1536", "medium"=>"1280", "high"=>"2048", "ultra"=>"4096", _=>v
        };
        if (Key=="shadow_alpha_shadow_quality" && v!="default")return v switch {
            "low"=>"1/4", "high"=>T("Full","Voll"), _=>"1/2"
        };
        if (Key is "lighting_quality" or "reflection_quality" or "water_lighting_quality" or
                "alpha_transmission" or "shadow_grass_shadows" && v is "medium" or "high" or "ultra")
            return T("Full","Voll");
        if (Key is "fur_display_quality" or "subsurface_scatter_quality" or "decal_quality" && v!="default")
            return v is "low" or "medium"?T("Low","Niedrig"):T("Full","Voll");
        if (Key=="imposter_quality" && v=="medium")return T("Low","Niedrig");
        if (Key is "directional_screen_space_shadow_quality" or "world_height_shadow_quality" && v is "2" or "3")
            return "1";
        if (Key=="rr_reflections")return v switch {
            "full"=>T("Hybrid · SSR + RT","Hybrid · SSR + RT"), "game"=>T("Game filters","Spielfilter"),
            _=>T("Automatic","Automatisch")
        };
        if (Key == "rt_ultra") return v switch {
            "crisp" => "Crisp", "max" => "Max", "raw" => "Raw", "rr" => "RR", _ => T("Off","Aus")
        };
        if (Key == "rr_rt_blend") return v switch {
            "0.75" => T("0.75 (Crisp)","0,75 (Scharf)"), "0.5" => T("0.50 (Strong)","0,50 (Stark)"),
            "off" => T("Off","Aus"), _ => T("Automatic","Automatisch")
        };
        if (Key == "frame_pacing") return v == "smooth" ? T("Smooth","Glatt") : T("Default","Standard");
        if (Key == "sun_alpha_shadows") return v switch {
            "alpha" => T("1-ray alpha (foliage)","1-Ray Alpha (Laub)"),
            "4ray" => T("4-ray supersampled (Ultra)","4-Ray Supersampled (Ultra)"),
            _ => T("Off","Aus")
        };
        if (Key is "decoration_resolution_shift" or "lens_flares_screen_res_div_exponent") return v=="0" ? T("Full (0)","Voll (0)") : "−"+v;
        if (Key is "ds_triggers" or "ds_haptics" or "keyboard_driving" or "invert_y" or "vehicle_auto_center" or "wheel_invert" or "panel_small_detail" or "hdr" or "hdr_dither" or "intro" or "stretch" or "advisor" or "audio_fast" or "fg_fallback" or "auto_fsr" or "u6_shaders" or "lmb_official_intro" or "vodka_intro")
            return v=="1" ? T("On","Ein") : v=="0" ? T("Off","Aus") : "Auto";
        return v switch {
            "series-x" => "Series X", "series-s" => "Series S", "borderless" => T("Borderless","Randlos"), "windowed" => T("Windowed","Fenster"),
            "off" => T("Off","Aus"), "on" => T("On","Ein"), "boost" => "Boost", "full" => T("Full","Voll"), "1 level down" => T("−1 level","−1 Stufe"), "2 levels down" => T("−2 levels","−2 Stufen"),
            "screen edges" => T("Screen edges","Bildrand"), "centered" => T("Centered","Zentriert"), "keys" => T("Keyboard","Tastatur"), "mnk" => T("Mouse & keyboard","Maus & Tastatur"), "pad" => "Controller",
            "low" => T("Low","Niedrig"), "medium" => T("Medium","Mittel"), "high" => T("High","Hoch"), "ultra" => "Ultra", "native" => T("Native","Nativ"),
            "quality" => T("Quality","Qualität"), "ultra quality" => T("Ultra quality","Ultra-Qualität"), "balanced" => T("Balanced","Ausgewogen"), "performance" => T("Performance","Leistung"),
            "ultra performance" => T("Ultra performance","Ultra-Leistung"), "playstation" => "PlayStation", "xbox" => "Xbox", "dlss" => "DLSS", "dlss-rr"=>"DLSS RR", "skodar"=>"Skodar", "u6-hybrid"=>"U6 Skodar", "ultra+"=>"Ultra+", "fsr" => "FSR", "mvfg" => "MVFG",
            "top-left" => T("Top left","Oben links"), "top-right" => T("Top right","Oben rechts"), "bottom-left" => T("Bottom left","Unten links"), "bottom-right" => T("Bottom right","Unten rechts"),
            "ultimate" => "Ultimate 6", "midnight" => T("Midnight","Mitternacht"), "black" => T("Black","Schwarz"), "plum" => T("Plum","Pflaume"), "violet" => T("Violet","Violett"), "wine" => T("Wine","Bordeaux"),
            "navy" => T("Navy","Nachtblau"), "graphite" => T("Graphite","Graphit"), "petrol" => "Petrol", "forest" => T("Forest","Wald"), "brown" => T("Brown","Braun"),
            "custom" => T("Custom","Eigene"), "gta5" => "GTA V PC", "classic" => T("Classic PC","Klassisch"), "modern" => T("Modern PC","Modern"), "strong" => T("Strong","Stark"), "weak" => T("Light","Leicht"),
            "lmb063" => "Ultimate 6", "auto" => "Auto", _ => char.ToUpperInvariant(v[0])+v[1..]
        };
    }
}

static class Catalog
{
    static readonly string[] PagesEn = ["Display","Graphics","World","Overlay","Controls","Audio","System"];
    static readonly string[] PagesDe = ["Anzeige","Grafik","Welt","Overlay","Steuerung","Audio","System"];
    static readonly string[] PagesEs = ["Pantalla","Gráficos","Mundo","Panel","Controles","Audio","Sistema"];
    static readonly string[] PagesFr = ["Affichage","Graphismes","Monde","Suivi","Commandes","Audio","Système"];
    public static string[] Pages => ActiveLocale switch {"de"=>PagesDe,"es"=>PagesEs,"fr"=>PagesFr,_=>PagesEn};
    public static readonly Setting[] All = Build();
    public static readonly Dictionary<string, Setting> Keys = All.ToDictionary(s=>s.Key);

    private static Setting[] Build()
    {
        var items = new List<Setting>();
        int page=0;
        string section="";
        const Source P=Source.Picture, M=Source.Menu, C=Source.Control, O=Source.Options, L=Source.Launcher, E=Source.Extra;
        void Add(Source f,string k,string n,string values,string start="default",string info="") {
            items.Add(new(page,section,f,k,n,info,start,values.Split('|')));
        }
        void Quality(string key,string name,string values="low|medium|high|ultra",string hint="")
            => Add(E,key,name,"default|"+values,"default",hint);
        const string Distance="0.25|0.5|0.75|1|1.5|2|4";
        section="Display|Anzeige";
        Add(M,"display_mode","Display mode|Anzeigemodus","borderless|windowed","windowed","Switch in game with Alt + Enter|Mit Alt + Enter im Spiel wechseln");
        Add(P,"resolution","Output resolution|Ausgabeauflösung","default|1280x720|1664x936|1920x1080|2560x1440|3440x1440|3840x2160|5120x1440","default","Output size of the game|Ausgabe des Spiels");
        Add(P,"internal_resolution","Internal resolution|Interne Auflösung","default|240p|312p|360p|418p|468p|480p|540p|543p|554p|624p|626p|720p|721p|832p|835p|900p|935p|936p|960p|1079p|1080p|1109p|1152p|1248p|1253p|1440p|1620p|1663p|1728p|1800p|2160p","default",
            "Choose the size of the scene before upscaling. Output changes keep this target. Restart the game to apply.|Größe des Bildes vor dem Upscaling. Beim Ändern der Ausgabe bleibt das Ziel erhalten. Spiel zum Anwenden neu starten.");
        Add(O,"frame_rate","Frame rate|Bildrate","30|40|60|120|240|unlimited","60","Real frames per second before frame generation|Echte Bilder pro Sekunde vor Frame Generation");
        Add(L,"lmb_profile","Profile|Profil","custom|Default|PS5 Pro|High End PC|XSX|Series S|Low-End (6 GB)","custom",
            "Choose a graphics preset, then adjust individual settings. Apply or Play saves the selection.|Grafikprofil wählen und danach Details anpassen. Übernehmen oder Spielen speichert die Auswahl.");
        Add(M,"console","Console profile|Konsolenprofil","series-x|series-s","series-x","Sets the game's graphics settings|Bestimmt die Grafikeinstellungen des Spiels");
        Add(P,"upscaler","Upscaling|Upscaling","default|off|dlss|fsr|dlss-rr","default","Automatic picks DLSS or FSR|Automatisch wählt DLSS oder FSR");
        Add(P,"texture_detail","Texture detail|Texturdetails","full|1 level down|2 levels down","full","Lower levels save video memory|Niedrigere Stufen sparen Grafikspeicher");
        Add(O,"stream_budget","Texture budget|Texturbudget","default|2000|2500|3000|4000|5000|6000","default","Memory for textures and geometry|Speicher für Texturen und Geometrie");
        section="Color & picture|Farben & Darstellung";
        Add(L,"hdr","HDR10|HDR10","0|1","0","Requires an HDR display|Benötigt einen HDR-Bildschirm");
        Add(L,"paper_white","HDR paper white|HDR-Papierweiß","80|100|120|150|180|200|250|300|400|500","150","Brightness of the interface in nits|Helligkeit der Oberfläche in Nits");
        Add(L,"hdr_tonemap","HDR tone mapper|HDR-Tonemapping","renodx|psychov|renodrt|aces|dice|reinhard|game|off","renodx","Native RenoDX HDR10 tone mapping before the HUD (active when HDR10 is on)|Natives RenoDX HDR10-Tonemapping vor dem HUD (aktiv wenn HDR10 an ist)");
        Add(L,"hdr_dither","HDR 10-bit dithering|HDR 10-Bit-Dithering","1|0","1","Eliminates banding in HDR sky, fog and dark gradients|Verhindert Farbabrisse in HDR-Himmel, Nebel und dunklen Verläufen");
        Add(L,"sdr_dither","SDR 8-bit dithering|SDR 8-Bit-Dithering","on|off","on","Triangular dithering removes 8-bit sky and fog banding (Ultimate 6 1.0.5+)|Trianguläres Dithering entfernt 8-Bit-Farbabrisse in Himmel und Nebel (Ultimate 6 1.0.5+)");
        Add(P,"exposure","Exposure|Belichtung","default|-2.0|-1.5|-1.0|-0.75|-0.5|-0.25|0.0|+0.25|+0.5|+0.75|+1.0|+1.5|+2.0","default","Correction in EV|Korrektur in EV");
        Add(P,"gamma","Gamma|Gamma","default|"+string.Join('|',Enumerable.Range(0,31)),"default","");
        Add(M,"stretch","Stretch picture|Bild strecken","0|1","0","Scale to the window width|Auf die Fensterbreite skalieren");
        Add(P,"sync_interval","Sync interval|Sync-Intervall","default|1|2|3|4");
        page=1;section="Graphics profile|Grafikprofil";
        Add(P,"graphics_preset","Graphics profile|Grafikprofil","console|balanced|performance|auto","console","");
        section="Upscaling|Upscaling";
        Add(P,"upscaler_mode","Render quality|Renderqualität","default|native|ultra quality|quality|balanced|performance|ultra performance","default","Share of the output resolution per axis|Anteil der Ausgabeauflösung pro Achse");
        Add(P,"rr_mode","Ray Reconstruction quality|Ray-Reconstruction-Qualität","default|native|quality|balanced|performance|ultra performance","default","Render scale under DLSS Ray Reconstruction (Balanced is recommended on RTX 20/30)|Render-Skala für DLSS Ray Reconstruction (Ausgewogen empfohlen auf RTX 20/30)");
        Add(P,"rr_preset","Ray Reconstruction model|Ray-Reconstruction-Modell","default|auto|d|e|f","default","Transformer model for DLSS Ray Reconstruction (F is sharpest and most stable)|Transformer-Modell für DLSS Ray Reconstruction (F ist am schärfsten und ruhigsten)");
        Add(L,"rr_reflections","RR reflections|RR-Reflexionen","auto|full|game","auto",
            "With DLSS RR, Automatic traces opaque reflections in the scene, including off-screen detail. Hybrid checks the screen first. Both use full internal resolution and can cost GPU time. Game filters keeps the original grid.|Mit DLSS RR erfasst Automatisch auch Spiegelungen von Objekten außerhalb des Bildes. Hybrid prüft zuerst den Bildschirminhalt. Beide verwenden die volle interne Auflösung und können GPU-Zeit kosten. Spielfilter belässt das Originalraster.");
        Add(L,"rr_responsivity","RR response mask|RR-Reaktionsmaske","off|on","off",
            "Optional guide for DLSS RR, especially model F. Reacts more quickly to changed lighting. May increase noise.|Zusatzmaske für DLSS RR, besonders Modell F. Reagiert schneller auf Lichtwechsel. Kann das Bildrauschen verstärken.");
        Add(L,"rr_phase","RR sample phase|RR-Abtastphase","off|on","off",
            "For Game filters at half reflection resolution. Aligns 2×2 samples only when the game confirms the same phase at capture and reconstruction.|Für Spielfilter bei halber Reflexionsauflösung. Richtet 2×2-Abtastungen nur bei bestätigter gleicher Phase in Aufnahme und Rekonstruktion aus.");
        Add(L,"rr_rt_blend","RR reflection clarity|RR-Reflexionsschärfe","auto|off|0.75|0.5","auto","Limits title RT temporal blur before DLSS Ray Reconstruction (0.75 keeps reflections crisp)|Begrenzt die temporale RT-Unschärfe vor DLSS Ray Reconstruction (0.75 hält Reflexionen knackig)");
        Add(P,"upscaler_sharpening","Sharpening|Nachschärfen","off|0.1|0.2|0.3|0.4|0.5|0.6|0.7|0.8|0.9|1","off","Only with DLSS or FSR (0.2–0.3 avoids tire/edge shimmer)|Nur mit DLSS oder FSR (20–30 % verhindert Reifen- und Kantenflimmern)");
        Add(P,"texture_bias","Texture sharpness bias|Textur-Schärfe-Bias","auto|0|0.25|0.5|0.75|1|1.25|1.5|2","auto","Mip LOD offset for upscalers (Auto keeps textures sharp without shimmer)|Mip-LOD-Ausgleich für Upscaler (Auto hält Texturen scharf ohne Flimmern)");
        Add(E,"manual_mip_bias","Manual mip bias|Manueller Mip-Bias","default|-2|-1|-0.5|0|0.5|1","default","Extra mip level offset (below 0 sharper, above 0 softer)|Zusätzlicher Mip-Versatz (unter 0 schärfer, über 0 weicher)");
        Add(L,"dlss_preset","DLSS model|DLSS-Modell","auto|A|B|C|D|E|F|G|H|I|J|K|L|M|N|O","auto","Auto picks the preset that suits the graphics card (M is DLSS 4.5 Gen-2 Transformer)|Auto wählt das Preset passend zur Grafikkarte (M ist der DLSS-4.5-Gen-2-Transformer)");
        Add(P,"scaling_mode","Internal game scaling|Interne Spielskalierung","default|1/1|1/2|2/3|3/4|4/5|5/6|7/8|9/10|11/12|14/15|29/30");
        section="Frame generation|Frame Generation";
        Add(P,"frame_generation","Generated frames|Zwischenbilder","off|2x|3x|4x|5x|6x","off","Available levels depend on GPU and driver|Verfügbare Stufen hängen von GPU und Treiber ab");
        Add(P,"frame_generator","Frame generation method|Verfahren für Zwischenbilder","default|dlss|fsr|mvfg|skodar|u6-hybrid");
        Add(L,"fg_fallback","Frame generation fallback|Ersatz für Frame Generation","0|1","1",
            "If DLSS or Skodar is unavailable, use MVFG when supported. F1 shows the active method in the U6 overlay.|Falls DLSS oder Skodar nicht verfügbar ist, nutzt U6 nach Möglichkeit MVFG. F1 zeigt das aktive Verfahren im U6-Overlay.");
        Add(L,"auto_fsr","Allow automatic FSR generation|FSR automatisch erlauben","0|1","0",
            "Off keeps FSR frame generation manual. On lets U6 Skodar and fallback prefer FSR at 2×. Upscaling stays separate.|Aus lässt FSR-Zwischenbilder nur bei manueller Wahl zu. An bevorzugt FSR bei 2× für U6 Skodar und Ersatz. Das Upscaling bleibt unverändert.");
        Add(L,"u6_shaders","Verified U6 shaders|Geprüfte U6-Shader","0|1","1",
            "Use the tested tile shader on matching RTX 2080 Ti hardware. Otherwise the standard shader stays active.|Nutzt den geprüften Kachel-Shader auf der passenden RTX 2080 Ti. Sonst bleibt der Standard-Shader aktiv.");
        Add(L,"mvfg_sharp","Sharp MVFG resolve|Scharfes MVFG-Resolve","on|off","on",
            "Uses a 5-tap bicubic filter for sharper generated frames without ringing (Ultimate 6 1.0.4+).|Nutzt einen 5-Tap-Bikubik-Filter für schärfere Zwischenbilder ohne Halos (Ultimate 6 1.0.4+).");
        Add(L,"mvfg_hudless","HUDless MVFG|HUD-freies MVFG","on|off","on",
            "Generates frames before HUD draw and overlays crisp UI afterwards (Ultimate 6 1.0.5+).|Erzeugt Zwischenbilder vor dem HUD und legt die UI danach gestochen scharf darüber (Ultimate 6 1.0.5+).");
        Add(L,"frame_pacing","Frame pacing|Frame-Pacing","default|smooth","default",
            "Smooth stabilizes fluctuating frame intervals when frame generation or caps are active.|Glatt stabilisiert schwankende Bildzeiten bei aktiver Frame Generation oder Begrenzung.");
        Add(P,"reflex","NVIDIA Reflex|NVIDIA Reflex","off|on|boost","on","Reduces input latency on supported GPUs|Reduziert die Eingabeverzögerung auf unterstützten GPUs");
        section="Camera|Kamera";
        Add(M,"depth_of_field","Depth of field|Tiefenschärfe","on|off","on","Disabling removes background blur in the distance|Ausschalten entfernt die Hintergrund-Unschärfe in der Ferne");
        Add(L,"vignette","Vignette|Vignette","on|off","on","Darkened screen corners|Abgedunkelte Bildecken");
        Add(L,"dark_edges","Dark screen edges|Dunkle Bildränder","on|off","on","Removes the game's dark edge vignette gradient when turned off|Entfernt den dunklen Bildrand-Verlauf des Spiels, wenn ausgeschaltet");
        Add(L,"heat_haze","Heat haze|Hitzeflimmern","on|off","on","Atmospheric heat distortion on hot roads and exhausts|Atmosphärisches Hitzeflimmern auf Straßen und Auspuffen");
        Add(P,"motion_blur","Motion blur|Bewegungsunschärfe","default|on|off","default","");
        Add(P,"motion_blur_scale","Strength|Stärke","default|0.25|0.5|0.75|1|1.5|2");
        Add(P,"motion_blur_limit","Limit|Grenzwert","default|4|8|12|16|24|32");
        Add(P,"taa","Temporal anti-aliasing|Zeitliche Kantenglättung","default|0|1|2","default","");
        section="Lighting & effects|Licht & Effekte";
        Quality("lighting_quality","Lighting|Beleuchtung"); Quality("ambient_lighting_quality","Ambient lighting|Umgebungsbeleuchtung");
        Quality("global_illumination_quality","Global illumination|Globale Beleuchtung");
        Quality("reflection_quality","Reflections|Reflexionen"); Quality("mirror_quality","Mirrors|Spiegel"); Quality("volumetrics_quality","Fog and light shafts|Nebel und Lichtstrahlen");
        Quality("volumetrics_lighting_quality","Volumetric lighting|Volumetrisches Licht"); Quality("volumetrics_raymarch_quality","Volumetric ray marching|Volumetrisches Raymarching");
        Quality("particle_quality","Particles|Partikel"); Quality("particle_lighting_quality","Particle lighting|Partikelbeleuchtung");
        Quality("volumetrics_raymarch_resolution_unclamped","Full resolution fog|Nebel in voller Auflösung","off|on","Removes the resolution limit for volumetric effects|Hebt die Auflösungsgrenze für volumetrische Effekte auf");
        Quality("lens_flares_screen_res_div_exponent","Lens flare resolution shift|Lens-Flare-Auflösungsstufe","0|1|2|3|4","0 keeps full lens flare resolution|0 behält volle Auflösung für Lens-Flares");
        Quality("alpha_transmission","Light through leaves and fabric|Licht durch Laub und Stoff");
        Quality("subsurface_scatter_quality","Subsurface scattering|Lichtstreuung");
        Quality("timecycle_quality","Time-of-day atmosphere|Tageszeit-Atmosphäre");
        section="Water|Wasser";
        Quality("water_quality","Water|Wasser"); Quality("water_reflection_ssr","Water reflections|Wasserreflexionen","off|on");
        Quality("water_lighting_quality","Water lighting|Wasserbeleuchtung");
        Quality("water_reflection_res_x","Reflection width|Reflexionsbreite","256|512|1024|2048","Width in pixels|Breite in Pixeln");
        Quality("water_reflection_res_y","Reflection height|Reflexionshöhe","128|256|512|1024","Height in pixels|Höhe in Pixeln");
        Quality("water_simulation_quality","Water simulation|Wassersimulation");
        Quality("water_surface_wave_sim_quality","Water waves|Wasserwellen");
        Quality("water_tessellation_quality","Water tessellation|Wasser-Tessellierung");
        section="Surfaces and streaming|Oberflächen und Streaming";
        Add(L,"aniso_16","16× anisotropic filtering|16× Anisotrope Filterung","on|off","on","Keeps roads and angled textures sharp into the distance|Hält Straßen und schräge Texturen weit in die Ferne scharf");
        Quality("tessellation","Tessellation|Tessellierung"); Quality("pom_quality","Parallax occlusion|Parallax-Occlusion (POM)");
        Quality("deepsurface_quality","Deformable surfaces|Verformbare Böden"); Quality("fur_display_quality","Fur quality|Fellqualität");
        Quality("decal_quality","Decals|Oberflächenabdrücke");
        Quality("decoration_resolution_shift","Decoration texture shift|Dekorations-Texturstufe","0|1|2|3","0 keeps full decoration texture resolution|0 behält volle Auflösung für Deko-Texturen");
        Quality("texture_upgrades_a_frame","Texture upgrades per frame|Texturwechsel pro Bild","1|2|5|10|20|40","Limits how many textures gain detail in one frame|Begrenzt die Zahl der Texturen, die pro Bild mehr Details erhalten");
        Quality("texture_streaming_quality","Texture streaming|Texturstreaming");
        Quality("map_msaa","Map anti-aliasing|Karten-Kantenglättung","off|on"); Quality("vrs_enabled","Variable rate shading|Variable Rate Shading","off|on");
        section="Ray tracing|Raytracing";
        Add(L,"ray_tracing","Ray tracing|Raytracing","off|on|low|medium|high|ultra","on","Ray tracing quality at game start|Raytracing-Qualität beim Spielstart");
        Add(L,"rt_ultra","RT denoiser preset|RT-Denoiser-Preset","crisp|off|max|raw|rr","off","Selects the reflection and GI filters at startup. Off keeps the game filters. DLSS RR uses separate reconstruction.|Wählt beim Start die Filter für Reflexionen und GI. Aus behält die Spielfilter. DLSS RR rekonstruiert separat.");
        Quality("bvh_quality","Structure quality|Qualität der Strukturen","low|medium|high|ultra|ultra+"); Quality("rt_directional_shadows","Sunlight|Sonnenlicht"); Quality("rt_local_shadows","Local lights|Lokale Lichtquellen");
        Quality("rt_dynamic_shadows","Moving objects|Bewegliche Objekte","off|on",""); Quality("rt_lod_light_shadows","Distant lights|Entfernte Lichtquellen","off|on","");
        section="Shadows|Schatten";
        Quality("directional_shadow_quality","Directional shadows|Gerichtete Schatten"); Quality("local_shadow_quality","Local shadows|Lokale Schatten"); Quality("shadow_soft_shadows","Soft shadows|Weiche Schatten"); Quality("shadow_long_shadows","Long shadows|Lange Schatten","off|on");
        Quality("directional_screen_space_shadow_quality","Sun shadows in screen space|Sonnenschatten im Bildraum","0|0.25|0.5|0.75|1|2|3");
        Quality("world_height_shadow_quality","Terrain shadows|Geländeschatten","0|0.25|0.5|0.75|1|2|3");
        Quality("shadow_alpha_shadow_quality","Translucent shadows|Halbtransparente Schatten");
        Quality("shadow_alpha_tinted_shadows","Tinted shadows|Farbige Schatten","off|on");
        Add(L,"sun_alpha_shadows","RT foliage sun shadows|RT-Laub-Sonnenschatten","off|alpha|4ray","off",
            "Ray-traced alpha-tested sun shadows through leaves and fences (1-ray alpha or 4-ray supersampled; zero extra BVH VRAM).|Raytracing-Sonnenschatten durch Laub und Zäune (1-Ray Alpha oder 4-Ray Supersampled; kein zusätzlicher BVH-VRAM).");
        Quality("shadow_grass_shadows","Grass|Gräser"); Quality("shadow_particle_shadows","Particle shadows|Partikelschatten","off|on"); Quality("ssro_sample_count","Screen-space reflections|Bildschirmreflexionen","1|2|4|8","Samples per pixel|Samples pro Pixel");
        section="Game values · effect unconfirmed|Spielwerte · Wirkung unbestätigt";
        const string Reported="Value in the game settings block. Its effect on rendering is unconfirmed.|Wert im Einstellungsblock des Spiels. Die Auswirkung auf das Bild ist unbestätigt.";
        Quality("texture_quality","Texture quality|Texturqualität","low|medium|high|ultra",Reported);
        Quality("desired_fps","Target frame rate|Zielbildrate","30|40|60",Reported);
        Quality("graphics_quality_preset","Graphics preset ID|Grafikprofil-ID","0|1|2|3",Reported);
        Quality("sharpen_intensity","Game sharpening|Spielschärfe","0|0.25|0.5|0.75|1|1.25|1.5|2",Reported);
        page=2; section="View distance|Sichtweite";
        Quality("object_detail_distance","Object detail|Objektdetails",Distance,"View distance for detailed objects|Sichtweite für detaillierte Objekte");
        Quality("texture_distance_all","Textures · global|Texturen · gesamt",Distance,"Global distance scale for high-resolution textures|Globale Distanz für hochauflösende Texturen");
        Quality("tex_lod_scale_mat_high","Textures · high materials|Texturen · High-Materialien","0.0625|0.125|0.1875|0.25|0.375|0.5|1","High-resolution texture distance for high-detail materials|Distanz für scharfe High-Detail-Materialien");
        Quality("tex_lod_scale_mat_med","Textures · medium materials|Texturen · Medium-Materialien","0.125|0.25|0.375|0.5|0.75|1|2","High-resolution texture distance for medium-detail materials|Distanz für scharfe Medium-Detail-Materialien");
        Quality("tex_lod_scale_mat_low","Textures · low materials|Texturen · Low-Materialien",Distance,"High-resolution texture distance for low-detail materials|Distanz für scharfe Low-Detail-Materialien");
        Quality("tex_lod_scale_buildings","Textures · buildings|Texturen · Gebäude",Distance,"High-resolution texture distance on buildings|Distanz für scharfe Gebäudetexturen");
        Quality("tex_lod_scale_objects","Textures · objects|Texturen · Objekte",Distance,"High-resolution texture distance on props and objects|Distanz für scharfe Objekttexturen");
        Quality("tex_lod_scale_hd","Textures · HD models|Texturen · HD-Modelle",Distance,"High-resolution texture distance on HD models|Distanz für scharfe HD-Modelle");
        Quality("tex_lod_scale_orphan_hd","Textures · standalone HD|Texturen · Einzelne HD-Modelle",Distance,"High-resolution texture distance for standalone HD models|Distanz für scharfe einzelne HD-Modelle");
        Quality("tex_lod_scale_lod","Textures · distant models|Texturen · Ferne Modelle","0.5|1|1.5|2|3|4|8","Sharpness distance for distant LOD models|Schärfedistanz für entfernte LOD-Modelle");
        Quality("tex_lod_scale_slod1","Textures · far 1|Texturen · Ferne 1","1|2|3|4|6|8|16","Far texture streaming ring 1|Ferne Textur-Stufe 1");
        Quality("tex_lod_scale_slod2","Textures · far 2|Texturen · Ferne 2","2|4|6|8|12|16|32","Far texture streaming ring 2|Ferne Textur-Stufe 2");
        Quality("tex_lod_scale_slod3","Textures · far 3|Texturen · Ferne 3","4|8|12|16|24|32|64","Far texture streaming ring 3|Ferne Textur-Stufe 3");
        Quality("tex_lod_scale_slod4","Textures · far 4 (skyline)|Texturen · Ferne 4 (Skyline)","8|16|24|32|48|64|128","Far skyline texture detail|Skyline-Texturdetails in der Ferne");
        Quality("small_cull_threshold","Small detail distance|Kleinteil-Sichtweite","0|0.5|1|2|4","Higher keeps small distant objects visible longer|Höhere Werte halten kleine Details weiter entfernt sichtbar");
        Quality("grass_lod","Grass|Gras",Distance,"View distance for vegetation|Sichtweite für Vegetation");
        Quality("tree_quality","Trees|Bäume"); Quality("imposter_quality","Distant objects|Entfernte Objekte");
        Quality("tree_tessellation_enabled","Tree tessellation|Baum-Tessellierung","off|on","Restart required. Can cause flicker and high GPU load.|Neustart erforderlich. Kann Flimmern und hohe GPU-Last verursachen.");
        section="City|Stadt";
        Quality("damage_models_enabled","Damage models|Schadensmodelle","off|on");
        Quality("hair_gpu_memory_budget","Hair memory budget|Haarspeicher");
        Quality("people_texture_limit","Textures · pedestrians|Texturen · Passanten"); Quality("people_props_texture_limit","Textures · accessories|Texturen · Accessoires"); Quality("weapon_max_texture_quality","Textures · weapons|Texturen · Waffen"); Quality("vehicle_hd_count","High-quality vehicles|Fahrzeuge in hoher Qualität","0|1|2|3|4|6|8","Maximum number at once|Maximale Anzahl gleichzeitig");
        Quality("vehicle_lod_bias","Vehicle detail|Fahrzeugdetails","-1|-0.5|0|0.5|1","Negative keeps full-detail wheels and bodywork at longer distance|Negativ hält echte HD-Reifen und Karosserien auf größere Entfernung"); Quality("vehicle_texture_limit","Vehicle textures|Fahrzeugtexturen"); Quality("hair_simulation_quality","Hair simulation|Haarsimulation");
        const string Density="default|0%|10%|25%|40%|50%|65%|75%|85%|100%|125%|150%";
        Add(P,"crowd_density","Crowd density|Passantendichte",Density,"default","Scales pedestrian density live|Skaliert die Passantendichte live");
        Add(P,"traffic_density","Traffic density|Verkehrsdichte",Density,"default","Scales road and parked vehicle density live|Skaliert die Verkehrsdichte live");
        page=3; section="Performance overlay|Leistungsanzeige";
        Add(M,"perf_overlay","At start|Beim Start","0|mini|1","mini","F1 cycles the U6 overlay (compact, detailed, off).|F1 wechselt das U6-Overlay (klein, detailliert, aus).");
        Add(L,"lmb_hud","FPS stats · F9|FPS-Statistik · F9","off|compact|expanded","off","FPS including generated frames, 1% low and CPU time. Shift+F9 opens the classic counter.|FPS mit Zwischenbildern, 1 % Low und CPU-Zeit. Umschalt+F9 öffnet den klassischen Zähler.");
        Add(M,"panel_corner","Position|Position","top-left|top-right|bottom-left|bottom-right","top-left","Corner of the U6 overlay|Ecke des U6-Overlays");
        // The engine knows 50 to 150 % (apps/larp run.rs `menu_choices`).
        Add(M,"panel_scale","Size|Größe","50|60|70|80|90|100|110|120|130|140|150","100","");
        Add(M,"panel_opacity","Opacity|Deckkraft","0|25|50|75|100","100","Only the background becomes transparent|Nur der Hintergrund wird transparent");
        Add(M,"panel_color","Background|Hintergrund","ultimate|midnight|violet|plum|wine|graphite|navy|black|forest|brown|petrol","ultimate");
        Add(M,"panel_small_detail","Compact details|Kompakte Details","0|1","0","Show history, 1% low and VRAM instead of the slim bar|Verlauf, 1 % Low und VRAM statt der schmalen Leiste anzeigen");
        section="Radar|Radar";
        Add(P,"hud_placement","Radar position|Position des Radars","centered|screen edges","centered","For ultrawide displays|Für Ultrawide-Bildschirme");
        Add(P,"hud_scale","Radar size|Größe des Radars","50%|75%|100%|125%|150%","100%","");
        page=4;section="Input|Eingabe";
        Add(M,"controls","Input device|Eingabegerät","auto|mnk|pad","auto","");
        Add(M,"prompts","Button prompts|Tastensymbole","auto|xbox|playstation|keys","auto");
        Add(P,"first_person","First-person view|Ego-Perspektive","off|on","off","Also F7 in game|Im Spiel auch mit F7");
        section="Mouse & keyboard|Maus & Tastatur";
        Add(C,"profile","Key layout|Belegung","gta5|classic|modern|custom","classic","GTA V PC uses the Default controller scheme. Rebind with F10.|GTA V PC setzt das Standard-Controllerschema voraus. Mit F10 anpassen.");
        Add(C,"sensitivity","Sensitivity|Empfindlichkeit","0.25|0.5|0.75|1|1.25|1.5|2|3","1","");
        Add(C,"invert_y","Invert Y axis|Y-Achse umkehren","0|1","0","");
        Add(C,"wheel_invert","Invert mouse wheel|Mausrad umkehren","0|1","0","");
        Add(C,"vehicle_auto_center","Center vehicle camera|Fahrzeugkamera zentrieren","0|1","1","");
        Add(C,"keyboard_driving","Keyboard driving|Tastatur beim Fahren","0|1","1","");
        section="DualSense|DualSense";
        Add(M,"ds_triggers","Adaptive triggers|Adaptive Trigger","auto|0|1","1","");
        Add(M,"ds_trigger_strength","Resistance|Widerstand","strong|medium|weak|off","strong");
        Add(M,"ds_haptics","Haptics|Haptik","auto|0|1","auto","");
        Add(M,"ds_lightbar","Light bar|Lichtleiste","dynamic|off|blue|red|amber|magenta|white","dynamic");
        page=5;section="Language|Sprache";
        // English by default: written explicitly, since the engine's own default follows Windows.
        Add(P,"language","Game menu language|Menüsprache im Spiel","en|de|fr|pl|tr|es|pt-BR|it|ru|zh-CN|zh-TW","en","F10 menu, overlay and in-game hints|F10-Menü, Overlay und Hinweise im Spiel");
        Add(M,"advisor","Hints at start|Hinweise beim Start","0|1","1","");
        section="Audio|Audio";
        Add(L,"audio_fast","Optimized audio processing|Optimierte Audioverarbeitung","0|1","1","Faster audio effects on processors with AVX|Beschleunigte Audioeffekte auf Prozessoren mit AVX");
        page=6;section="Launcher|Launcher";
        Add(L,"launcher_language","Launcher language|Sprache des Launchers",Choices,"en","Language of this window|Sprache dieses Fensters");
        section="Game start|Spielstart";
        Add(L,"engine","Engine|Engine","lmb063","lmb063","Installed engine|Installierte Engine");
        Add(L,"intro","Play intro|Intro abspielen","0|1","0","");
        // LMB and VODKA keep their own values, preset to what their own launchers start with.
        Add(L,"lmb_official_profile","LMB profile|LMB-Profil","auto|XSX|PS5 Pro|High End PC|Series S|Low-End (6 GB)","auto",
            "LMB's own presets. Automatic lets LMB choose for your graphics card, as its launcher does.|Die Voreinstellungen von LMB. Automatisch lässt LMB wie in seinem Launcher passend zur Grafikkarte wählen.");
        Add(L,"lmb_official_intro","LMB intro|LMB-Intro","0|1","0","LMB skips the intro unless you turn it on.|LMB überspringt das Intro, solange es aus ist.");
        Add(L,"vodka_console","VODKA console|VODKA-Konsole","series-s|series-x","series-s",
            "VODKA's launcher starts as Xbox Series S. Series X asks the game for more detail.|Der VODKA-Launcher startet als Xbox Series S. Series X fordert vom Spiel mehr Details an.");
        Add(L,"vodka_resolution","VODKA resolution|VODKA-Auflösung","default|1280x720|1664x936|1920x1080|2560x1440|3440x1440|3840x2160|5120x1440","default",
            "Default leaves the output size to VODKA, as its launcher does.|Standard überlässt die Ausgabegröße wie im VODKA-Launcher VODKA selbst.");
        Add(L,"vodka_intro","VODKA intro|VODKA-Intro","0|1","0","VODKA's launcher skips the intro.|Der VODKA-Launcher überspringt das Intro.");
        Quality("async_compute_enabled","Asynchronous compute|Asynchrone Berechnungen","off|on");
        Quality("transfer_queues_enabled","Transfer queues|Transferwarteschlangen","off|on");
        Add(M,"card_budget","VRAM budget|VRAM-Budget","default|4096|6144|8192|10240|12288","default","Limit for the engine's video memory|Grenze für den Grafikspeicher der Engine");
        Add(P,"nvapi_cvv","CPU access to VRAM|CPU-Zugriff auf VRAM","off|on","off","NVIDIA NVAPI");
        // VODKA v0.7.5 (926b76cb, GPL-3.0), adapted for U6's CPU-aware worker selection.
        section="Rendering|Rendering";
        Add(L,"subrender_workers","Rendering threads|Render-Threads","auto|5|6|7|8","auto","Auto lets the engine choose based on your CPU.|Auto überlässt die Auswahl der Engine passend zur CPU.");
        Add(L,"subrender_lpt","Render scheduling (LPT)|Renderplanung (LPT)","default|dynamic|off","default","Dynamic prioritizes longer tasks. Off keeps the original order.|Dynamisch zieht längere Aufgaben vor. Aus behält die ursprüngliche Reihenfolge bei.");
        items.Insert(items.FindIndex(s=>s.Key=="stream_budget")+1,DlssBeta.Switch);
        items.AddRange(DlssBeta.Fields);
        return items.ToArray();
    }
}
