#if DEBUG
using System.IO;
using System.Text;

namespace Coast;

// Headless fixtures only. No engine execution, WPF startup or installed settings.
static class CheckRendering
{
    static void Check(bool ok,string name) {
        if(!ok)throw new InvalidOperationException(name);
    }

    public static int Run(string output) {
        var first=new Configuration(Path.Combine(output,"first-"+Guid.NewGuid().ToString("N")));
        var slot=first.At("engines",Configuration.LmbFolder("lmb063"));
        Directory.CreateDirectory(Path.Combine(slot,"bin"));
        File.WriteAllText(Path.Combine(slot,"bin","u6.exe"),"fixture");
        File.WriteAllText(Path.Combine(slot,"bin","launch.ps1"),"fixture");
        File.WriteAllText(first.At("game-dir.txt"),first.Root);
        File.WriteAllText(first.At("game_scarlett_master.exe"),"fixture");
        first.Load();
        first["lmb_profile"]="custom";
        Check(first.Problem()!=null,"Incomplete U6 slot must not launch");
        File.WriteAllText(Path.Combine(slot,"U6.sha256"),"fixture");
        first.Load();
        first["lmb_profile"]="custom";
        Check(first["engine"]=="lmb063" && first.Engine==Path.Combine(slot,"bin","u6.exe") &&
            first.Problem()==null,"Complete default U6 slot is launchable");
        Check(first["perf_overlay"]=="mini" && first["panel_small_detail"]=="0" && first["panel_corner"]=="top-left" && first.PanelCorner=="top-left" &&
            first["panel_color"]=="ultimate" && first["lmb_hud"]=="off" && !first.Supported(Catalog.Keys["lmb_hud"]),
            "Default U6 overlay is top-left, small, ultimate, with old LMB HUD hidden");
        File.WriteAllText(first.At("launcher.ini"),"engine = lmb062\n");
        first.Load();
        Check(first["engine"]=="lmb063","Do not restore a removed engine slot");
        var c=new Configuration(Path.Combine(output,"render-"+Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(c.At("bin"));
        File.WriteAllText(c.At("game-dir.txt"),c.Root);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        const string workers="LARP_SUBRENDER_WORKERS", lpt="LARP_SUBRENDER_LPT";
        foreach(var legacy in new[]{"coast","active","lmb062"}) {
            File.WriteAllText(c.At("launcher.ini"),"engine = "+legacy+"\n");
            c.Load();
            Check(c["engine"]=="lmb063" && c.Problem()!=null,"Removed engine must not launch: "+legacy);
        }
        Directory.CreateDirectory(Path.Combine(c.LmbRoot,"bin"));
        File.WriteAllText(c.Engine,workers+" "+lpt);
        File.WriteAllText(Path.Combine(c.LmbRoot,"bin","launch.ps1"),"fixture");
        File.WriteAllText(Path.Combine(c.LmbRoot,"U6.sha256"),"fixture");
        c["perf_overlay"]="1";c["lmb_hud"]="compact";c["subrender_workers"]="6";
        c["subrender_lpt"]="dynamic";c["console"]="series-s";
        c.Save();
        var combined=c.PlayPlan();
        var env=combined.Environment;
        Check(combined.ArgumentList.Contains("-SeriesS") && combined.ArgumentList.Contains("-DataRoot") &&
            !combined.ArgumentList.Contains("-ToolEnv") && env["LARP_CACHE_DIR"]==Path.Combine(c.LmbRoot,"cache-v06") &&
            env["U6_PLAN_LARP_PANEL_SMALL_DETAIL"]=="0" && env["U6_PLAN_LARP_U6_OVERLAY"]=="detailed" && env["U6_PLAN_LARP_U6_LMB_HUD"]=="off" &&
            env["U6_PLAN_LARP_PERF_OVERLAY"]=="0" && env["U6_PLAN_LARP_PANEL_CORNER"]=="top-left" &&
            c.PanelCorner=="top-left" && !c.Supported(Catalog.Keys["lmb_hud"]) &&
            env["U6_PLAN_"+workers]=="6" && env["U6_PLAN_"+lpt]=="dynamic" &&
            !env.Keys.Any(k=>k.StartsWith("LARP_BENCH_") || k=="LARP_INPUT_SCRIPT"),
            "U6 overlay top-left, old LMB HUD forced off, clean Play environment and U6 scheduler");
        Check(env["U6_PLAN_LARP_U6_FG_FALLBACK"]=="0" && !env.ContainsKey("U6_PLAN_LARP_RT_OFF"),"No fallback while FG is off, RT defaults");
        Check(c["panel_color"]=="ultimate" && env["U6_PLAN_LARP_PANEL_COLOR"]=="midnight",
              "The Ultimate 6 panel colour falls back to midnight on an engine without the U6 overlays");
        Check(!c.Supported(Catalog.Keys["rr_phase"]) && !c.Supported(Catalog.Keys["rr_responsivity"]),
            "Hide extended RR controls for an earlier binary");
        File.AppendAllText(c.Engine," look.u6.graphics DLSSD.ResponsivityMask");
        Check(c.Supported(Catalog.Keys["rr_phase"]) && c.Supported(Catalog.Keys["rr_responsivity"]),
            "Enable extended RR controls for the selected binary");
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_PANEL_COLOR"]=="ultimate","The Ultimate 6 panel colour on the overlay engine");
        c["panel_color"]="plum";
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_PANEL_COLOR"]=="plum","Other panel colours pass unchanged");
        c["panel_color"]="ultimate";
        Check(env["U6_PLAN_LARP_U6_AUTO_FSR"]=="0","No implicit FSR");
        const string gi="global_illumination_quality", permitGi="U6_PLAN_LARP_RT_GI_ULTRA";
        string previousGi=c[gi], previousWater=c["water_quality"];
        c["water_quality"]="ultra";
        foreach(string value in new[]{"default","low","medium","high"}) {
            c[gi]=value;
            Check(!c.PlayPlan().Environment.ContainsKey(permitGi),"Water must respect GI "+value);
        }
        var high=c.WarmupPlan(c.At("check-warmup.ps1"));
        c[gi]="ultra";
        c.Save();
        c.Load();
        var ultra=c.WarmupPlan(c.At("check-warmup.ps1"));
        Check(c[gi]=="ultra" && c.PlayPlan().Environment[permitGi]=="1" && ultra.Plan.Environment[permitGi]=="1",
            "Saved Ultra GI reaches Play and warm-up");
        Check(ultra.Settings==high.Settings,"Changing only GI can reuse the pipeline cache");
        Check(!c.Plan(six:true).Environment.ContainsKey("LARP_RT_GI_ULTRA"),"No single-player GI override in SixM");
        const string raw="U6_PLAN_LARP_RR_RAW_REFLECTIONS";
        const string grid="U6_PLAN_LARP_RR_FULL_RES";
        Check(high.Plan.Environment[raw]=="1" && ultra.Plan.Environment[raw]=="1" &&
              high.Plan.Environment[grid]=="1" && ultra.Plan.Environment[grid]=="1",
            "Auto requests a full internal RR grid independently of the GI tier");
        const string mixed="U6_PLAN_LARP_RR_MIXED", phase="U6_PLAN_LARP_RR_PHASE", mask="U6_PLAN_LARP_RR_RESPONSIVITY";
        foreach(string value in new[]{"default","low","medium","high","ultra"}) {
            c[gi]=value;
            var auto=c.PlayPlan().Environment;
            Check(auto[grid]=="1" && auto[mixed]=="0" && auto[mask]=="0" && auto[phase]=="0" &&
                c[gi]==value,"Auto enables the scene trace without raising GI "+value);
        }
        c[gi]="high";c["rr_reflections"]="full";
        var full=c.WarmupPlan(c.At("check-warmup.ps1"));
        Check(full.Plan.Environment[grid]=="1" && full.Plan.Environment[mixed]=="1" && full.Settings==high.Settings,"RR opt-in does not invalidate warm-up");
        c["rr_reflections"]="game";
        Check(c.PlayPlan().Environment[raw]=="0" && c.PlayPlan().Environment[grid]=="0","Game filters disable both RR overrides");
        c["rr_responsivity"]="on"; c["rr_phase"]="on";
        var half=c.PlayPlan().Environment;
        Check(half[phase]=="1" && half[mask]=="1" && half[mixed]=="0","Guide controls on original grids");
        c["rr_reflections"]="auto";c[gi]="ultra";
        Check(c.PlayPlan().Environment[phase]=="0","Phase is only available for half-resolution inputs");
        c["rr_responsivity"]="off"; c["rr_phase"]="off";
        string previousUpscaler=c["upscaler"];
        c["upscaler"]="dlss-rr";
        var rr=c.PlayPlan();
        Check(rr.Environment[raw]=="1" && rr.Environment[grid]=="1" && rr.Environment[permitGi]=="1" && c["upscaler"]=="dlss-rr",
            "Full-resolution reconstruction retains the explicit Ultra GI choice");
        var multiplayer=c.Plan(six:true);
        Check(!multiplayer.Environment.ContainsKey(raw) && multiplayer.Environment["LARP_RR_RAW_REFLECTIONS"]=="0" &&
              multiplayer.Environment["LARP_RR_FULL_RES"]=="0" && multiplayer.Environment["LARP_U6_SESSION"]=="multiplayer" &&
              new[]{"FIDELITY","MIXED","PHASE","RESPONSIVITY"}.All(k=>multiplayer.Environment["LARP_RR_"+k]=="0"),
            "No single-player RR override in SixM");
        foreach(var key in new[]{"reflection_quality","subsurface_scatter_quality","decal_quality","alpha_transmission",
                "shadow_grass_shadows","water_lighting_quality","lighting_quality","fur_display_quality"}) {
            var setting=Catalog.Keys[key];
            Check(c.Choices(setting).Select(setting.Label).Distinct().Count()==3 && c.Choices(setting).Length==3,
                "Distinct low/full levels and default for "+key);
        }
        Check(c.Choices(Catalog.Keys["directional_shadow_quality"]).SequenceEqual(["default","medium","low","high","ultra"]),
              "Sun texel sizes are ordered by resolution");
        c["upscaler"]=previousUpscaler;
        c[gi]=previousGi;
        c["water_quality"]=previousWater;
        c.Save();
        Check(!c.PlayPlan().Environment.ContainsKey(permitGi),"Leaving GI Ultra drops the override");
        c["frame_generation"]="2x";
        c["frame_generator"]="skodar";
        Check(c.CompatibleGenerator=="mvfg" && c.PlayPlan().Environment["U6_PLAN_LARP_U6_FG_FALLBACK"]=="1",
              "Skodar fallback at 2x and SixM prefer MVFG");
        c["auto_fsr"]="1";
        Check(c.CompatibleGenerator=="fsr" && c.PlayPlan().Environment["U6_PLAN_LARP_U6_AUTO_FSR"]=="1","Explicit FSR opt in");
        c["frame_generation"]="3x";
        Check(c.CompatibleGenerator=="mvfg","Do not force 2x for higher factors");
        c["auto_fsr"]="0";c["frame_generation"]="2x";
        c["ray_tracing"]="off";
        try { c.PlayPlan();throw new Exception("Stale LMB accepted RT off"); } catch(InvalidOperationException) {}
        File.AppendAllText(c.Engine," LARP_RT_OFF");
        c[gi]="ultra";
        Check(!c.PlayPlan().Environment.ContainsKey(permitGi),"Ray tracing off takes priority over Ultra GI");
        c[gi]=previousGi;
        c["fg_fallback"]="0";
        var off=c.PlayPlan();
        Check(off.Environment["U6_PLAN_LARP_RT_OFF"]=="1" && off.Environment["U6_PLAN_LARP_U6_FG_FALLBACK"]=="0","LMB opt outs");
        c["ray_tracing"]="on";
        var six=c.Plan(six:true);
        foreach(string key in new[]{"LARP_DIRECT_CONSTANTS","LARP_USER_LIST_WORDS"})
            Check(!off.Environment.ContainsKey("U6_PLAN_"+key) && !six.Environment.ContainsKey(key),
                "Other engine binaries retain their own shader defaults");
        Check(six.FileName==c.Engine && six.FileName.EndsWith(Path.Combine("bin","u6.exe")) &&
            !six.Environment.ContainsKey("U6_PLAN_LARP_U6_FG_FALLBACK") &&
            six.Environment["LARP_U6_OVERLAY"]=="detailed" && six.Environment["LARP_U6_LMB_HUD"]=="off" &&
            six.Environment["LARP_PERF_OVERLAY"]=="0" && six.Environment["LARP_PANEL_CORNER"]=="top-left" &&
            six.Environment["LARP_PANEL_COLOR"]=="ultimate" && six.Environment["LARP_PANEL_SCALE"]=="100" &&
            six.Environment["LARP_PANEL_OPACITY"]=="100" && six.Environment["LARP_PANEL_SMALL_DETAIL"]=="0" &&
            c.IsLmb && c.PlayPlan().FileName!=six.FileName,"Direct SixM launch uses u6.exe and U6 overlay defaults");
        c["panel_small_detail"]="1";
        c.Save();
        c.Load();
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_PANEL_SMALL_DETAIL"]=="1" &&
            c.Plan(six:true).Environment["LARP_PANEL_SMALL_DETAIL"]=="1","Explicit graph survives reload on both paths");
        c["frame_generator"]="u6-hybrid";c["frame_generation"]="2x";c["upscaler"]="dlss-rr";c["frame_rate"]="unlimited";
        Check(c.Plan(six:true).Environment["LARP_FRAME_RATE"]=="1000" && c["frame_rate"]=="unlimited",
            "SixM uses a numeric cap without changing the LMB profile");
        c.Save();
        var controls=Path.Combine(c.LmbRoot,"controls.ini");
        Directory.CreateDirectory(c.LmbRoot);
        File.WriteAllText(controls,"sensitivity = 2\nx = J\nvehicle_auto_center = 0\n");
        c.Load();
        c["profile"]="gta5";
        c.Save();
        var pc=new Ini(controls);
        pc.Read();
        Check(c["profile"]=="gta5" && pc.Get("x")==null && pc.Get("horn")=="E" && pc.Get("dpad_up")=="Up, Mouse3"
              && pc.Get("flight_fire")=="Space, Mouse2" && pc.Get("sensitivity")=="2" && pc.Get("vehicle_auto_center")=="0"
              && c.PlayPlan().Environment["U6_PLAN_LARP_CONTROLS_INI"]==controls,"Shared GTA V PC bindings");
        File.AppendAllText(controls,"horn = J\n");
        c.ReloadAfterGame();
        Check(c["profile"]=="custom","F10 edits survive reload");
        c["profile"]="modern";
        c.Save();
        pc=new Ini(controls);
        pc.Read();
        Check(pc.Get("gta5_pc")==null && pc.Get("vehicle_throttle")==null && pc.Get("horn")==null &&
              pc.Get("flight_fire")==null && pc.Get("sensitivity")=="2","Clear PC bindings, keep options");
        var hybrid=c.PlayPlan().Environment;
        Check(c["frame_generator"]=="u6-hybrid" && hybrid["U6_PLAN_LARP_FG_BACKEND"]=="native" &&
              hybrid["U6_PLAN_LARP_FRAME_CAP"]=="auto" && hybrid["U6_PLAN_LARP_FG_PACE_MADE"]=="1" &&
              !hybrid.ContainsKey("U6_PLAN_LARP_U6_SHADER_DIR"),"Hybrid persisted without obsolete shader pack");
        c["frame_rate"]="60";c["u6_shaders"]="0";
        Check(c.Plan(six:true).Environment["LARP_FRAME_RATE"]=="60","SixM respects explicit frame rates");
        Check(!c.PlayPlan().Environment.ContainsKey("U6_PLAN_LARP_FRAME_CAP") &&
              !c.PlayPlan().Environment.ContainsKey("U6_PLAN_LARP_U6_SHADER_DIR"),"Preserve explicit rate and shader opt-out");
        c["frame_rate"]="unlimited";c["frame_generation"]="off";
        var disabled=c.PlayPlan().Environment;
        Check(!disabled.ContainsKey("U6_PLAN_LARP_FRAME_CAP") && !disabled.ContainsKey("U6_PLAN_LARP_FG_PACE_MADE") &&
              disabled["U6_PLAN_LARP_FG_BACKEND"]=="native" && disabled["U6_PLAN_LARP_FRAME_GENERATION"]=="off" &&
              disabled["U6_PLAN_LARP_U6_FG_FALLBACK"]=="0" && disabled["U6_PLAN_LARP_U6_AUTO_FSR"]=="0" &&
              c.Plan(true).Environment["LARP_FRAME_GENERATION"]=="off","No forced FG or fallback");
        // The native 0.6.3 slot: same combined flow, no shader overrides, and the
        // three D3D12 safety defaults of 0.6.3 forced into the plan. With the
        // variables unset the engine keeps them off as well, so both paths agree.
        c["engine"]="lmb063";c["u6_shaders"]="1";
        Directory.CreateDirectory(Path.Combine(c.LmbRoot,"bin"));
        File.WriteAllText(c.Engine,workers+" "+lpt+" LARP_RT_OFF");
        File.WriteAllText(Path.Combine(c.LmbRoot,"bin","launch.ps1"),"fixture");
        File.WriteAllText(Path.Combine(c.LmbRoot,"U6.sha256"),"fixture");
        Check(c.Problem()==null,"Combined 0.6.3 slot recognized");
        Check(!c.Supported(Catalog.Keys["u6_shaders"]),"Only native shaders");
        c["fg_fallback"]="1";
        c["frame_generation"]="2x";
        var native=c.PlayPlan().Environment;
        var gpuPlan=c.AnalysisPlan(c.At("logs","gpu-test")).Environment;
        Check(gpuPlan["U6_PLAN_LARP_CARD_TIMES"]=="1" && gpuPlan["U6_PLAN_LARP_U6_DEV_DIR"]==c.At("logs","gpu-test") &&
              !native.ContainsKey("U6_PLAN_LARP_CARD_TIMES") && !native.ContainsKey("U6_PLAN_LARP_U6_DEV_DIR"),
              "Profiler is a single-launch opt-in");
        Check(native["U6_PLAN_LARP_HEAP_PASS_CLAIM"]=="0" && native["U6_PLAN_LARP_DEEP_BARRIERS"]=="0" &&
              native["U6_PLAN_LARP_COPY_BATCH_BARRIERS"]=="0","0.6.3 forces the three D3D12 safety defaults");
        Check(!native.ContainsKey("U6_PLAN_LARP_U6_SHADER_DIR") &&
              native["LARP_CACHE_DIR"]==Path.Combine(c.LmbRoot,"cache-v06") &&
              native["U6_PLAN_LARP_U6_FG_FALLBACK"]=="1" &&
              native["U6_PLAN_LARP_U6_LMB_HUD"]=="off" &&
              native["U6_PLAN_LARP_PERF_OVERLAY"]=="0" &&
              native["U6_PLAN_LARP_PANEL_CORNER"]=="top-left","Native slot without shader dir, own cache, fallback kept, LMB HUD off");
        c["ray_tracing"]="off";
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_RT_OFF"]=="1","0.6.3 turns ray tracing off itself");
        c["ray_tracing"]="on";
        c.Undo();
        c["lmb_hud"]="off";
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_PERF_OVERLAY"]=="0" &&
              c.PlayPlan().Environment["U6_PLAN_LARP_U6_LMB_HUD"]=="off" &&
              c.PlayPlan().Environment["U6_PLAN_LARP_U6_OVERLAY"]=="detailed","Old LMB HUD always off");
        c["perf_overlay"]="0";c["lmb_hud"]="expanded";
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_U6_OVERLAY"]=="0" &&
              c.PlayPlan().Environment["U6_PLAN_LARP_U6_LMB_HUD"]=="off" &&
              c.PlayPlan().Environment["U6_PLAN_LARP_PERF_OVERLAY"]=="0","Old LMB HUD stays off even when draft set");
        c["panel_corner"]="bottom-right";
        Check(c.PanelCorner=="bottom-right" && c.PlayPlan().Environment["U6_PLAN_LARP_PANEL_CORNER"]=="bottom-right","Bottom-right corner");
        c["panel_corner"]="top-left";
        Check(c.PanelCorner=="top-left" && c.PlayPlan().Environment["U6_PLAN_LARP_PANEL_CORNER"]=="top-left","Top-left never remaps to top-right");
        File.Delete(Path.Combine(c.LmbRoot,"bin","launch.ps1"));
        Check(c.Problem()!=null && c.Plan(six:true).FileName==c.Engine,"Online independent of offline script");
        var missing=c.At("missing","cache");
        Check(CacheSpace.Available(missing)!=null && !Directory.Exists(c.At("missing")),"Missing cache directory");
        Check(CacheSpace.Available(@"\\?\"+missing)!=null && CacheSpace.Available("relative") is null,"Windows paths");
        Check(CacheSpace.Warning(null)==null && CacheSpace.Warning(20UL<<30)==null &&
            CacheSpace.Warning((20UL<<30)-1)!=null,"Low space threshold");
        CheckCommit(c.At("test.ini"));
        Check(!native.ContainsKey("U6_PLAN_LARP_DLSS_RR_SCALE") && !gpuPlan.ContainsKey("U6_PLAN_LARP_DLSS_RR_SCALE") &&
            !gpuPlan.ContainsKey("U6_PLAN_LARP_DLSS_RR_PRESET"),"No RR model or scale overrides");
        Check(c["sun_alpha_shadows"]=="off" && c["mvfg_sharp"]=="on" &&
            !native.ContainsKey("U6_PLAN_LARP_SUN_ALPHA_SHADOWS") && !native.ContainsKey("U6_PLAN_LARP_U6_MVFG_SHARP"),
            "1.0.4 sun-alpha and MVFG sharp defaults emit no override");
        File.WriteAllText(Path.Combine(c.LmbRoot,"bin","launch.ps1"),"fixture");
        c["sun_alpha_shadows"]="alpha"; c["mvfg_sharp"]="off";
        var opt104=c.PlayPlan().Environment;
        var six104=c.Plan(six:true).Environment;
        Check(opt104["U6_PLAN_LARP_SUN_ALPHA_SHADOWS"]=="alpha" && opt104["U6_PLAN_LARP_U6_MVFG_SHARP"]=="0" &&
            six104["LARP_SUN_ALPHA_SHADOWS"]=="alpha" && six104["LARP_U6_MVFG_SHARP"]=="0",
            "1.0.4 sun-alpha=alpha and mvfg_sharp=off forward to both Play and SixM");
        c["sun_alpha_shadows"]="4ray"; c["mvfg_sharp"]="on";
        opt104=c.PlayPlan().Environment;
        six104=c.Plan(six:true).Environment;
        Check(opt104["U6_PLAN_LARP_SUN_ALPHA_SHADOWS"]=="4ray" && !opt104.ContainsKey("U6_PLAN_LARP_U6_MVFG_SHARP") &&
            six104["LARP_SUN_ALPHA_SHADOWS"]=="4ray" && !six104.ContainsKey("LARP_U6_MVFG_SHARP"),
            "1.0.4 sun-alpha=4ray and mvfg_sharp=on forward cleanly");
        c["sun_alpha_shadows"]="off";
        c["ds_lightbar"]="blue";c["ds_haptics"]="0";c["ds_trigger_strength"]="medium";c["ds_triggers"]="1";
        var pad=c.PlayPlan().Environment;
        Check(pad["U6_PLAN_LARP_DS_TRIGGER_STRENGTH"]=="medium" && pad["U6_PLAN_LARP_DS_HAPTICS"]=="0" &&
              pad["U6_PLAN_LARP_DS_LIGHTBAR"]=="0000FF","Controller settings reach U6");
        c["ds_trigger_strength"]="strong";c["ds_lightbar"]="dynamic";c["ds_haptics"]="auto";c["ds_triggers"]="auto";
        Check(c["mvfg_hudless"]=="on" && c["sdr_dither"]=="on" && c["hdr_tonemap"]=="renodx" && c["hdr_dither"]=="1" &&
            c["rt_ultra"]=="off" && c["rr_rt_blend"]=="auto" && c["dark_edges"]=="on" && c["heat_haze"]=="on" && c["frame_pacing"]=="default" &&
            native["U6_PLAN_LARP_RT_ULTRA"]=="off" &&
            !native.ContainsKey("U6_PLAN_LARP_U6_MVFG_HUDLESS") && !native.ContainsKey("U6_PLAN_LARP_U6_SDR_DITHER") &&
            !native.ContainsKey("U6_PLAN_LARP_HDR_TONEMAP") &&
            !native.ContainsKey("U6_PLAN_LARP_RR_RT_BLEND") && !native.ContainsKey("U6_PLAN_LARP_DARK_EDGES") &&
            !native.ContainsKey("U6_PLAN_LARP_HEAT_HAZE") && !native.ContainsKey("U6_PLAN_LARP_FRAME_PACING"),
            "1.8.24 defaults preserve original RT filters and emit no spurious overrides in SDR");
        c["hdr"]="1"; c["hdr_tonemap"]="psychov"; c["hdr_dither"]="0"; c["sdr_dither"]="off";
        c["mvfg_hudless"]="off"; c["rt_ultra"]="off"; c["rr_rt_blend"]="0.75";
        c["dark_edges"]="off"; c["heat_haze"]="off"; c["frame_pacing"]="smooth";
        var opt105=c.PlayPlan().Environment;
        var six105=c.Plan(six:true).Environment;
        Check(opt105["U6_PLAN_LARP_HDR_TONEMAP"]=="psychov" && opt105["U6_PLAN_LARP_HDR_DITHER"]=="0" &&
            opt105["U6_PLAN_LARP_U6_SDR_DITHER"]=="0" && opt105["U6_PLAN_LARP_U6_MVFG_HUDLESS"]=="0" &&
            opt105["U6_PLAN_LARP_RT_ULTRA"]=="off" && opt105["U6_PLAN_LARP_RR_RT_BLEND"]=="0.75" &&
            opt105["U6_PLAN_LARP_DARK_EDGES"]=="0" && opt105["U6_PLAN_LARP_HEAT_HAZE"]=="0" &&
            opt105["U6_PLAN_LARP_FRAME_PACING"]=="smooth" &&
            six105["LARP_HDR_TONEMAP"]=="psychov" && six105["LARP_HDR_DITHER"]=="0" &&
            six105["LARP_U6_SDR_DITHER"]=="0" && six105["LARP_U6_MVFG_HUDLESS"]=="0" &&
            six105["LARP_RT_ULTRA"]=="off" && six105["LARP_RR_RT_BLEND"]=="0.75" &&
            six105["LARP_DARK_EDGES"]=="0" && six105["LARP_HEAT_HAZE"]=="0" &&
            six105["LARP_FRAME_PACING"]=="smooth",
            "1.8.16 quality, HDR, MVFG HUDless, RT Ultra opt-out, PostFX and pacing forward to both Play and SixM");
        c["ray_tracing"]="off"; c["rt_ultra"]="crisp";
        Check(!c.PlayPlan().Environment.ContainsKey("U6_PLAN_LARP_RT_ULTRA") &&
            !c.Plan(six:true).Environment.ContainsKey("LARP_RT_ULTRA"),
            "RT Ultra suppressed when ray tracing is off");
        c["ray_tracing"]="on"; c["hdr"]="0"; c["sdr_dither"]="on"; c["mvfg_hudless"]="on";
        c["rt_ultra"]="crisp"; c["rr_rt_blend"]="auto"; c["dark_edges"]="on"; c["heat_haze"]="on"; c["frame_pacing"]="default";
        c["ambient_lighting_quality"]="ultra"; c["particle_lighting_quality"]="high";
        c["volumetrics_raymarch_quality"]="ultra"; c["lens_flares_screen_res_div_exponent"]="0";
        c["tex_lod_scale_mat_high"]="1"; c["tex_lod_scale_orphan_hd"]="2";
        c.Save();
        string extraIni=File.ReadAllText(c.At("data","7952987A","settings.ini"));
        Check(extraIni.Contains("ambient_lighting_quality = ultra") &&
            extraIni.Contains("particle_lighting_quality = high") &&
            extraIni.Contains("volumetrics_raymarch_quality = ultra") &&
            extraIni.Contains("lens_flares_screen_res_div_exponent = 0") &&
            extraIni.Contains("tex_lod_scale_mat_high = 1") &&
            extraIni.Contains("tex_lod_scale_orphan_hd = 2"),
            "1.8.16 R13 title settings persist under [untested] in settings.ini");
        c["dlss_preset"]="auto";
        Check(c.PlayPlan().Environment["U6_PLAN_LARP_DLSS_PRESET"]=="0" &&
            c.Plan(six:true).Environment["LARP_DLSS_PRESET"]=="0","Auto overrides a bundled DLSS model");
        VerifyPictureChoices(output);
        CheckGpu.Run(output);
        return 0;
    }

    static void VerifyPictureChoices(string output) {
        var cfg=new Configuration(Path.Combine(output,"picture-options"));
        Directory.CreateDirectory(cfg.At("data","7952987A"));
        var path=cfg.At("data","7952987A","settings.ini");
        File.WriteAllText(path,"[picture]\nhdr_tonemap = game\nhdr_dither = 0.00\n[untested]\nrt_local_shadows = ultra\nalpha_transmission = ultra\n");
        cfg.Load();
        Check(cfg["rt_local_shadows"]=="medium" && cfg["alpha_transmission"]=="high" &&
            cfg["hdr_tonemap"]=="game" && cfg["hdr_dither"]=="0","Read actual limits and saved HDR overrides");
        cfg["hdr_tonemap"]="renodx";cfg["hdr_dither"]="1";cfg.Save();cfg.Load();
        var ini=new Ini(path);ini.Read();
        Check(ini.Get("rt_local_shadows")=="medium" && ini.Get("alpha_transmission")=="high" &&
            ini.Get("hdr_tonemap")=="renodx" && ini.Get("hdr_dither")=="1.00","Correct stale overrides only when saving");
        var rows=Catalog.All.Where(s=>cfg.Supported(s) && s.File is Source.Picture or Source.Extra)
            .Select(s=>(Setting:s,Key:Configuration.CanonicalPictureKey(s.Key),Choices:s.Key=="internal_resolution"?s.Values:cfg.Choices(s))).ToArray();
        // Rotate each setting from its current value through its complete domain.
        // Check the real INI as well as a fresh launcher reload on every pass.
        var routes=new List<string>();
        // Relative scale and an absolute pin deliberately supersede one
        // another. Rotate the absolute row independently, through all saved
        // heights including the pre-grid anchors hidden from the chooser.
        foreach(var batch in rows.GroupBy(r=>r.Key=="internal_resolution"))
        for(int pass=0;pass<batch.Max(r=>r.Choices.Length);pass++) {
            var round=new Dictionary<string,string>();
            foreach(var r in batch.Where(r=>pass<r.Choices.Length)) {
                string key=r.Setting.Key;
                int index=(Array.IndexOf(r.Choices,cfg[key])+1)%r.Choices.Length;
                cfg[key]=round[key]=r.Choices[index];
            }
            cfg.Save();ini=new Ini(path);ini.Read();cfg.Load();
            foreach(var (key,value) in round) {
                string name=Configuration.CanonicalPictureKey(key);
                var raw=ini.Get(name);
                Check(raw==value && cfg[key]==value,$"{key} expected {value}, INI {raw}, reloaded {cfg[key]}");
                routes.Add(name+"\t"+value+"\t"+Catalog.Keys[key].Label(value));
            }
        }
        Check(routes.Distinct().Count()==rows.Sum(r=>r.Choices.Length),"Distinct picture choices");
        File.WriteAllLines(Path.Combine(output,"picture-choices.tsv"),routes);
    }

    static void CheckCommit(string path) {
        File.WriteAllText(path,"threads = 5 ; keep\r\n",Encoding.Unicode);
        var ini=new Ini(path);
        ini.Read();ini.Set("threads","7");
        using var locked=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        int waits=0;
        ini.Commit("retry",ms=>{
            Check(ms==25 && File.Exists(path+".retry.tmp"),"Keep staged INI");
            if(++waits==2)locked.Dispose();
        });
        Check(waits==2 && File.ReadAllText(path)=="threads = 7 ; keep\r\n" &&
            File.ReadAllText(path+".retry.bak")=="threads = 5 ; keep\r\n" &&
            File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.Unicode.Preamble),"Atomic replacement");
        var next=new Ini(path);
        next.Read();next.Set("threads","8");
        using var edit=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        waits=0;
        try {
            next.Commit("edit",_=>{waits++;edit.Dispose();File.AppendAllText(path,"external",Encoding.Unicode);});
            throw new InvalidOperationException("Concurrent edit overwritten");
        } catch(IOException) {}
        ini.Rollback("retry");
        Check(waits==1 && File.ReadAllText(path).EndsWith("external") && !File.Exists(path+".edit.tmp"),
            "Preserve external edits during retry and rollback");
        var blocked=new Ini(path);
        blocked.Read();blocked.Set("threads","6");
        using var busy=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        waits=0;
        try { blocked.Commit("limit",_=>waits++);throw new InvalidOperationException("Expected lock"); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
        Check(waits==20 && !File.Exists(path+".limit.tmp"),"Bounded retries");
    }
}
#endif
