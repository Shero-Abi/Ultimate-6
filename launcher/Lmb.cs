using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using static Coast.Loc;

namespace Coast;

sealed partial class Configuration
{
    const string UltraGiPlanKey="U6_PLAN_LARP_RT_GI_ULTRA";
    const string RawReflectionsPlanKey="U6_PLAN_LARP_RR_RAW_REFLECTIONS";
    internal static readonly string[] LmbEngines=["lmb063"];
    // The historical stored value "1" means Detailed. The engine parses "1" as Small.
    internal string OverlaySize=>this["perf_overlay"]=="1"?"detailed":this["perf_overlay"];
    void ControllerPlan(Action<string,string> set) {
        if(this["ds_triggers"]!="0")set("DS_TRIGGER_STRENGTH",this["ds_trigger_strength"]);
        if(this["ds_haptics"]!="auto")set("DS_HAPTICS",this["ds_haptics"]);
        if(this["ds_lightbar"]!="dynamic")set("DS_LIGHTBAR",this["ds_lightbar"]=="blue"?"0000FF":this["ds_lightbar"]);
    }
    internal string PanelCorner=>this["panel_corner"];
    internal bool IsLmb=>Array.IndexOf(LmbEngines,this["engine"])>=0;
    internal const string BuiltinFolder="Ultimate 6";
    internal const string LegacyFolder="u6-lmb-0.6.3";
    internal static string LmbFolder(string engine)=>engine=="lmb063"?BuiltinFolder:throw new ArgumentOutOfRangeException(nameof(engine));
    internal static string LmbName(string engine)=>LmbFolder(engine);

    // Launcher-only updates must still open an existing library before its engine is moved.
    // New libraries always use the product name. Never merge two existing engine trees.
    internal static string InstalledFolder(string root) {
        string engines=Path.Combine(root,"engines");
        return !Directory.Exists(Path.Combine(engines,BuiltinFolder)) &&
            File.Exists(Path.Combine(engines,LegacyFolder,"U6.sha256"))?LegacyFolder:BuiltinFolder;
    }
    internal string LmbRoot=>At("engines",InstalledFolder(Root));
    internal static IEnumerable<string> LmbBinDirs(string root)=>LmbRoots(root).Select(slot=>Path.Combine(slot,"bin"));
    internal static IEnumerable<string> LmbRoots(string root)=>[Path.Combine(root,"engines",InstalledFolder(root))];

    // The U6 panel colour "ultimate" (the sidebar's) exists from the engine with the U6 overlays on.
    // An older engine would draw its first colour (black) for a name it does not know: give it midnight.
    internal static string PanelColorFor(string exe,string color)=>
        color!="ultimate" || RenderCapabilities.SupportsU6Overlays(exe)?color:"midnight";
    string LmbScript=>Path.Combine(LmbRoot,"bin","launch.ps1");

    // Temporary override for the shipped 1.0.1 image only. A replacement
    // engine owns its defaults, even if it keeps the same name and version.
    static void ApplyShaderHotfix(string binary,Action<string,string> set) {
        const string affected="4D9E3F699839F303203B47A276C1CCA6A221D280278249D5D1C573AC86E9E136";
        var file=new FileInfo(binary);
        if(!file.Exists || file.Length!=29_238_784 || Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(binary)))!=affected)return;
        set("DIRECT_CONSTANTS","0");
        set("USER_LIST_WORDS","0");
    }

    // U6 and LMB share the user's title settings and saves. Never mix their
    // translator caches, DLLs, shader packs or diagnostic environments.
    // The engine has no generator named 'off'. The requested number of extra frames is
    // the switch. Pin a passive method as well, so saved Skodar cannot set up Streamline.
    internal static void StopFrameGeneration(Action<string,string> set) {
        set("FRAME_GENERATION","off");
        set("FRAME_GENERATOR","mvfg");
        set("FG_BACKEND","native");
        set("MFG_UNLOCKER","0");
        set("XESS_FG","off");
        set("FRAME_WARP","off");
        set("U6_FG_FALLBACK","0");
        set("U6_AUTO_FSR","0");
    }

    ProcessStartInfo LmbPlan(bool warmup=false) {
#if OFFLINE
        GameLibrary.VerifyOfflineEngine(LmbRoot);
#endif
        var plan=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe")) {
            WorkingDirectory=LmbRoot,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        var env=plan.Environment;
        foreach(var k in env.Keys.Where(k=>new[]{"LARP_","VODKA_","U6_"}.Any(prefix=>k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))).ToArray())
            env.Remove(k);
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-File",LmbScript,"-DataRoot",Path.TrimEndingDirectorySeparator(Root),"-NoAutoPreset"})
            plan.ArgumentList.Add(arg);
        // Do not reapply the legacy PC templates (1440p, DLSS and 2x FG)
        // after the launcher has committed the console settings and any edits.
        if(ConsoleProfileSelected) {
            if(this["lmb_profile"]=="Series S")plan.ArgumentList.Add("-SeriesS");
            env["U6_PLAN_LARP_STREAM_POOL_12G"]="0";
        } else if(this["lmb_profile"]!="custom") {
            plan.ArgumentList.Add("-Profile");
            plan.ArgumentList.Add(this["lmb_profile"]);
            if(this["resolution"]=="default" && this["lmb_profile"]=="Default")
                env["U6_PROFILE_MONITOR"]="1";
        } else if(this["console"]=="series-s")plan.ArgumentList.Add("-SeriesS");
        if(this["intro"]=="1")plan.ArgumentList.Add("-Intro");
        env["LARP_CACHE_DIR"]=Path.Combine(LmbRoot,"cache-v06");
        if(Warmup.SelectedTier(LmbRoot) is string savedTier)env["LARP_PREWARM_TIER"]=savedTier;
        env["LOCALAPPDATA"]=ModProfile;
        env["LARP_CPU_VARIANT"]="x86-64-v3";
        env["U6_STREAM_BUDGET"]=this["stream_budget"];
        env["U6_CARD_BUDGET"]=this["card_budget"];
        void Set(string key,string value)=>env["U6_PLAN_LARP_"+key]=value;
        ApplyShaderHotfix(Engine,Set);
        if(this["ray_tracing"]=="off"){
            if(!RenderCapabilities.SupportsRtOff(Engine))
                throw new InvalidOperationException(T("This engine build cannot disable ray tracing.","Dieser Engine-Build kann Raytracing nicht deaktivieren."));
            Set("RT_OFF","1");
        }
        // The title allocates full-size reflection targets at GI tier 3. Opt in
        // only for an explicit Ultra setting, never for a console default.
        else if(this["global_illumination_quality"]=="ultra")env[UltraGiPlanKey]="1";
        Set("U6_PROFILE",ConsoleProfileSelected?this["lmb_profile"]:"custom");
        // The engine additionally requires a successful startup RR feature
        // and a verified reflection layout. Never change GI to get a full grid.
        bool rt=this["ray_tracing"]!="off";
        bool full=rt && this["rr_reflections"]!="game";
        env[RawReflectionsPlanKey]=full?"1":"0";
        Set("RR_FULL_RES",full?"1":"0");
        Set("RR_MIXED",full && this["rr_reflections"]=="full"?"1":"0");
        Set("RR_RESPONSIVITY",rt && this["rr_responsivity"]=="on"?"1":"0");
        Set("RR_PHASE",rt && !full && this["rr_phase"]=="on"?"1":"0");
        Set("CONTROLS_INI",files[Source.Control].Path);
        Set("U6_FG_FALLBACK",this["fg_fallback"]);
        Set("U6_AUTO_FSR",this["auto_fsr"]);
        Set("AUDIO_FAST",this["audio_fast"]);
        // 0.6.3 keeps these three D3D12 experiments off by default. Force the same
        // values here so the shipped plan can never re-enable them, while an unset
        // variable behaves identically (the engine's own default is off).
        if(this["engine"]=="lmb063")
            foreach(var flag in new[]{"HEAP_PASS_CLAIM","DEEP_BARRIERS","COPY_BATCH_BARRIERS"})Set(flag,"0");
        // Run the vendor-independent generators through the local presentation
        // path. Respect an explicit title rate and never cap a disabled generator.
        if(this["frame_generator"]=="u6-hybrid" && this["frame_generation"]!="off" && this["upscaler"]!="off") {
            Set("FG_BACKEND","native");
            Set("FG_PACE_MADE","1");
            if(this["frame_rate"]=="unlimited")Set("FRAME_CAP","auto");
        }
        Set("U6_OVERLAY",OverlaySize);
        Set("U6_LMB_HUD","off");
        Set("PERF_OVERLAY","0");
        Set("PANEL_CORNER",PanelCorner);
        foreach(var k in new[]{"panel_scale","panel_color","panel_opacity","panel_small_detail","frame_rate","hdr"})
            Set(k.ToUpperInvariant(),k=="panel_color"?PanelColorFor(Engine,this[k]):this[k]);
        if(this["hdr"]=="1"){ Set("HDR_PAPER_WHITE",this["paper_white"]); Set("HDR_TONEMAP",this["hdr_tonemap"]); Set("HDR_DITHER",this["hdr_dither"]); }
        if(this["sdr_dither"]=="off")Set("U6_SDR_DITHER","0");
        if(this["depth_of_field"]=="off")Set("DOF","0");
        if(this["vignette"]=="off"){ Set("VIGNETTE","0"); Set("HDR_VIGNETTE","0"); }
        if(this["dark_edges"]=="off")Set("DARK_EDGES","0");
        if(this["heat_haze"]=="off")Set("HEAT_HAZE","0");
        if(this["aniso_16"]=="off")Set("ANISO_16","0");
        if(this["texture_bias"]!="auto")Set("TEXTURE_BIAS",this["texture_bias"]);
        // Zero delegates the choice to DLSS. An absent override would inherit
        // the template's letter even after the player selects Automatic.
        Set("DLSS_PRESET",this["dlss_preset"]=="auto"?"0":this["dlss_preset"]);
        if(this["rr_rt_blend"] is not ("auto" or "off"))Set("RR_RT_BLEND",this["rr_rt_blend"]);
        if(this["ray_tracing"]!="off")Set("RT_ULTRA",this["rt_ultra"]);
        if(this["sun_alpha_shadows"]!="off")Set("SUN_ALPHA_SHADOWS",this["sun_alpha_shadows"]);
        if(this["mvfg_sharp"]=="off")Set("U6_MVFG_SHARP","0");
        if(this["mvfg_hudless"]=="off")Set("U6_MVFG_HUDLESS","0");
        if(this["frame_pacing"]=="smooth")Set("FRAME_PACING","smooth");
        ControllerPlan(Set);
        if(this["ds_triggers"]!="auto")Set("DS_TRIGGERS",this["ds_triggers"]);
        if(this["subrender_workers"]!="auto")Set("SUBRENDER_WORKERS",this["subrender_workers"]);
        if(this["subrender_lpt"]!="default")Set("SUBRENDER_LPT",this["subrender_lpt"]);
        if(CurrentBeta is {Problem:null} beta){
            // Only a changed reconstruction path can affect game pipeline preparation.
            if(!warmup)beta.Apply(plan);
            else{
                if(beta.OverrideInput && beta.Input!=this["upscaler"])Set("UPSCALER",beta.Input);
                if(beta.Rr && beta.Acceleration!="off")Set("DLSS_RR_PRESET","f");
            }
        }
        if(!warmup && this["frame_generation"]=="off")StopFrameGeneration(Set);
        return plan;
    }

    // The pipeline warm-up runs Play's plan with the launch script in check mode (Warmup.Script prints the
    // environment the script leaves). Same environment, same switches; -Profile becomes the script's -Preset.
    // The fingerprint names the settings that reach the engine, so a finished warm-up counts only for them.
    internal (ProcessStartInfo Plan,string Settings) WarmupPlan(string script,string? tierOverride=null) {
        if(Problem() is string error)throw new FileNotFoundException(error);
        if(External || !IsLmb)throw new InvalidOperationException(T("Only Ultimate 6 warms up its pipelines here.","Nur Ultimate 6 wärmt seine Pipelines hier vor."));
        var plan=LmbPlan(warmup:true);
        if(tierOverride is "essential" or "full")plan.Environment["LARP_PREWARM_TIER"]=tierOverride;
        // GI changes runtime targets and RR filtering uses a shader constant.
        // Neither changes the compiled pipelines or their warm-up stamp.
        var parts=plan.Environment.Where(p=>p.Key!=UltraGiPlanKey && p.Key!=RawReflectionsPlanKey &&
                p.Key is not ("U6_PLAN_LARP_U6_PROFILE" or "U6_PLAN_LARP_RR_FULL_RES" or
                              "U6_PLAN_LARP_RR_MIXED" or "U6_PLAN_LARP_RR_RESPONSIVITY" or "U6_PLAN_LARP_RR_PHASE" or
                              "U6_PLAN_LARP_DLSS_RR_PRESET") &&
                (p.Key.StartsWith("U6_",StringComparison.OrdinalIgnoreCase) || p.Key.StartsWith("LARP_",StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>p.Key+"="+p.Value).Concat(plan.ArgumentList.Skip(4));
        string settings=Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n",parts))))[..32];
        var args=plan.ArgumentList;
        int file=args.IndexOf("-File");
        if(file<0 || args[file+1]!=LmbScript)throw new InvalidOperationException("plan");
        args[file+1]=script;
        args.Insert(file+2,"-Launch");
        args.Insert(file+3,LmbScript);
        int preset=args.IndexOf("-Profile");
        if(preset>=0)args[preset]="-Preset";
        return (plan,settings);
    }

    // Validate the real installed packages and the final PowerShell environment
    // without starting a game, touching saves or invoking a measurement script.
    // Every installed LMB slot is checked in turn; the selection returns to the
    // saved engine afterwards and launcher.ini stays untouched.
    internal int CheckLmb() {
        var saved=this["engine"];
        var runtime=Runtime;
        Runtime=null;
        try {
            var result=0; var installed=false;
            foreach(var engine in LmbEngines) {
                this["engine"]=engine;
                if(!Directory.Exists(LmbRoot))continue;
                Directory.CreateDirectory(At("logs"));
                if(!installed) {
                    using(File.Create(At("logs","u6-lmb-check.log"))){}
                    using(File.Create(At("logs","u6-lmb-check.err"))){}
                }
                installed=true;
                var plan=PlayPlan();
                foreach(var line in File.ReadLines(Path.Combine(LmbRoot,"U6.sha256"))) {
                    var path=Path.GetFullPath(line[66..],LmbRoot);
                    if(!path.StartsWith(LmbRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return 2;
                    using var file=File.OpenRead(path);
                    if(!Convert.ToHexString(SHA256.HashData(file)).Equals(line[..64],StringComparison.OrdinalIgnoreCase))return 3;
                }
                plan.ArgumentList.Add("-CheckU6");
                var beta=RequireBeta();
                using var stage=DlssSession.Prepare(plan,BetaFolder,beta);
                using var output=File.Open(At("logs","u6-lmb-check.log"),FileMode.Append,FileAccess.Write,FileShare.Read);
                using var errors=File.Open(At("logs","u6-lmb-check.err"),FileMode.Append,FileAccess.Write,FileShare.Read);
                using var header=new StreamWriter(output){AutoFlush=true};
                header.WriteLine($"=== {LmbName(engine)} · {Path.GetFileName(LmbRoot)} ===");
                if(beta!=null)header.WriteLine($"DLSS 5 Beta · input={beta.Input} FG={beta.Generator} factor={beta.Factor} NR={beta.Nr} SR/RR={beta.Acceleration} Reflex={beta.Reflex}");
                using var process=Process.Start(plan)??throw new IOException(T("Could not check the engine.","Engine-Prüfung fehlgeschlagen."));
                Task.WaitAll(process.StandardOutput.BaseStream.CopyToAsync(output),process.StandardError.BaseStream.CopyToAsync(errors),process.WaitForExitAsync());
                if(process.ExitCode!=0)result=result==0?process.ExitCode:result;
            }
            return installed?result:2;
        } finally { this["engine"]=saved; Runtime=runtime; }
    }
}
