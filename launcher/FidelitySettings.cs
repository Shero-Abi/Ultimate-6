using System.Diagnostics;
using System.Globalization;
using System.IO;
using static Coast.Loc;

namespace Coast;

sealed partial class NativeSettings
{
    readonly Ini? menu,controls,options;

    static string FidelityHelp(Field f)=>f.Path switch {
        "menu.console"=>"Choose the console profile used at startup. F10 can change it for the next launch.|Wähle das Konsolenprofil für den Spielstart. Änderungen über F10 gelten ab dem nächsten Start.",
        "ini.resolution"=>"Sets the output size at startup. Default follows the console profile.|Legt die Ausgabeauflösung beim Start fest. Standard folgt dem Konsolenprofil.",
        "ini.upscaler"=>"Pick the upscaler for Fidelity. Ray Reconstruction under Graphics requires DLSS.|Wähle das Upscaling für Fidelity. Ray Reconstruction unter Grafik benötigt DLSS.",
        "ini.upscaler_mode"=>"Quality controls the internal render resolution before upscaling.|Die Qualitätsstufe bestimmt die interne Auflösung vor dem Hochskalieren.",
        "ini.frame_generator"=>"Select a generator and set its multiplier below. Skodar requires NVIDIA Streamline at startup.|Wähle das Verfahren und darunter den Faktor. Skodar benötigt NVIDIA Streamline beim Start.",
        "ini.frame_generation"=>"Select the multiplier for generated frames. Available modes depend on the GPU and generator.|Wähle den Faktor für Zwischenbilder. Die Unterstützung hängt von Grafikkarte und Verfahren ab.",
        "menu.perf_overlay"=>"Fidelity’s own performance panel. F9 changes it during play. F10 opens settings.|Das Leistungsfenster von Fidelity. F9 wechselt die Ansicht im Spiel. F10 öffnet die Einstellungen.",
        "ini.bvh_quality" or "env.rt_positions_mb"=>"Auto uses 2048 MB for Ultra+ ray-tracing geometry and the engine default otherwise.|Automatisch nutzt für die Raytracing-Geometrie mit Ultra+ 2048 MB. Sonst gilt die Vorgabe der Engine.",
        "env.rr"=>"Reconstructs ray-traced effects with DLSS. NoHit omits reflection distances for comparison.|Rekonstruiert Raytracing-Effekte mit DLSS. NoHit lässt zum Vergleich Reflexionsdistanzen weg.",
        "env.quad_branches"=>"Fidelity’s texture detail correction. Enabled by default.|Korrektur der Texturdetails von Fidelity. Standardmäßig aktiv.",
        "menu.stream_budget"=>"Caps texture and geometry streaming in MB. Lower values may reduce texture detail.|Begrenzt den Speicher für Texturen und Geometrie in MB. Kleinere Werte können Details reduzieren.",
        "ini.frame_rate"=>"Fidelity targets this many frames per second before frame generation.|Zielbildrate von Fidelity vor der Erzeugung von Zwischenbildern.",
        _ when f.Group=="env"=>"Fidelity · LARP_"+f.Leaf.ToUpperInvariant(),
        _=>"Fidelity · "+(f.Group switch{"ini"=>"settings.ini","menu"=>"menu_style.ini","controls"=>"controls.ini",_=>"fidelity.ini"})+" · "+f.Leaf
    };

    // Fidelity searches in this order, and F10 creates bin/controls.ini on a clean install.
    string ControlsFile(){
        string[] places=[Path.Combine(folder,"controls.ini"),Path.Combine(folder,"data","7952987A","controls.ini"),
            Path.Combine(folder,"bin","controls.ini")];
        return places.FirstOrDefault(File.Exists)??places[^1];
    }

    Ini FidelityFile(Field f)=>f.Group switch{
        "menu"=>menu!, "ini"=>game!, "controls"=>controls!,
        "env" or "launch"=>config, _=>throw Invalid()
    };

    string? ReadFidelity(Field f){
        var file=FidelityFile(f);
        var value=file.Get(f.Leaf);
        if(f.Group=="ini" && FidelityAliases.TryGetValue(f.Leaf,out var old))
            value=file.Get(f.Leaf,old);
        // F10 owns explicit settings. Use the base launcher's defaults only for missing values.
        if(f.Path=="ini.frame_rate" && value is null or "" or "default")
            return options!.Get("frame_rate") switch{"30"=>"30","40"=>"40",_=>"60"};
        if(f.Path=="menu.stream_budget" && value==null)return options!.Get("stream_budget");
        if(f.Path=="menu.perf_overlay" && value=="medium")return "1";
        if(f.Path=="controls.keyboard_driving" && value==null)return controls!.Get("profile") is null or "classic"?"1":"0";
        if(f.Path=="controls.enabled" && value==null)return menu!.Get("controls")=="pad"?"0":"1";
        if(f.Group=="controls" && f.Leaf!="sensitivity")
            value=value?.ToLowerInvariant() switch{"true" or "on"=>"1","false" or "off"=>"0",_=>value};
        if(f.Path=="controls.sensitivity" && decimal.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var number))
            return number.ToString("G29",CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(value)?null:value;
    }

    void WriteFidelity(Field f,string value){
        if(!f.Values.Contains(value))throw Invalid();
        var file=FidelityFile(f);
        if(f.Group=="ini" && FidelityAliases.TryGetValue(f.Leaf,out var old))file.RemoveKeys([old]);
        if(f.Path is "ini.frame_rate" or "menu.stream_budget")options!.Set(f.Leaf,value);
        if(f.Group=="menu" && value=="default"){file.RemoveKeys([f.Leaf]);return;}
        string section=f.Group=="ini"?(f.Leaf=="keep_graphics_pipelines"?"layer":f.Experimental?"untested":"picture"):
            f.Group is "launch" or "env"?f.Group:"";
        file.Set(f.Leaf,value,section);
    }

    internal ProcessStartInfo FidelityPlan(string gamePath){
        Verify();
        string bin=Path.Combine(folder,"bin");
        var plan=Configuration.EngineProcess(Path.Combine(bin,"larp.exe"),folder);
        plan.CreateNoWindow=plan.RedirectStandardError=plan.RedirectStandardOutput=true;
        var env=plan.Environment;
        env["LARP_CACHE_DIR"]=Path.Combine(folder,"cache");
        env["LARP_PIPELINE_CACHE_DIR"]=Path.Combine(folder,"cache","pipelines");
        env["LARP_DATA_DIR"]=Path.Combine(folder,"data");
        env["LARP_DLSS_PATH"]=Path.Combine(bin,"dlss");
        env["LARP_FSR_PATH"]=Path.Combine(bin,"fsr");
        env["LARP_TRAINER"]=this["@launch.trainer"]=="on"?"1":"0";
        if(game!.Get("frame_rate") is null or "default" or "" && this["@ini.frame_rate"] is "30" or "40" or "60")
            env["LARP_FRAME_RATE"]=this["@ini.frame_rate"];
        if(this["@ini.frame_generation"]=="off"){
            env["LARP_FRAME_GENERATION"]="off";
            env["LARP_FRAME_GENERATOR"]="mvfg";
            env["LARP_FG_BACKEND"]="ngx";
            env["LARP_MFG_UNLOCKER"]="0";
            env["LARP_XESS_FG"]="off";
        }else if(this["@ini.frame_generator"]=="skodar" || this["@menu.fg_backend"]=="streamline"){
            string path=Path.Combine(bin,"streamline");
            foreach(string name in new[]{"sl.interposer.dll","sl.common.dll","sl.dlss_g.dll","sl.pcl.dll","sl.reflex.dll","nvngx_dlssg.dll"})
                if(!File.Exists(Path.Combine(path,name)))
                    throw new IOException("Fidelity · NVIDIA Streamline · "+T("Missing ","Fehlt ")+name);
            env["LARP_STREAMLINE_DIR"]=path;
        }

        // Only reviewed switches and enumerated values can enter the child environment.
        foreach(var f in fields.Where(f=>f.Group=="env")){
            string value=this[f.Key];
            if(!f.Values.Contains(value))throw new InvalidDataException("Fidelity · "+f.Leaf);
            if(f.Leaf=="rt_positions_mb" && value=="auto" && this["@ini.bvh_quality"]=="ultra+")value="2048";
            if(value=="default" || value=="auto" && f.Leaf!="defer_lists")continue;
            env["LARP_"+f.Leaf.ToUpperInvariant()]=value;
        }

        foreach(string arg in new[]{"run",gamePath,"--execute"})plan.ArgumentList.Add(arg);
        // Fresh installations use F10's menu file. Honor a legacy options.ini budget until F10 takes over.
        if(menu!.Get("stream_budget")==null && int.TryParse(this["@menu.stream_budget"],NumberStyles.None,
            CultureInfo.InvariantCulture,out int budget) && budget>0){
            plan.ArgumentList.Add("--stream-budget");
            plan.ArgumentList.Add(budget.ToString(CultureInfo.InvariantCulture));
        }
        plan.ArgumentList.Add("--");
        if(this["@launch.intro"]=="off")plan.ArgumentList.Add("-skipToIIS");
        return plan;
    }
}
