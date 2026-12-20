#if DEBUG
using System.IO;
using System.Text.Json;

namespace Coast;

public partial class Shell
{
    // Called with the throwaway WPF fixture in VerifyLmbQuick. Use the same
    // controls as a player, including the Advanced tabs, Save, Undo and reload.
    void CheckInternalResolution(string output) {
        void Pick(string key,string value) {
            var row=rows.Single(r=>r.Setting.Key==key);
            Select(rows.IndexOf(row));
            int i=Array.FindIndex(row.Options,o=>o.Value==value);
            Check(i>=0,"Available "+key+"="+value);
            Choose(i);
            Check(cfg[key]==value,"Choose "+key+"="+value);
        }
        void Snapshot(string mode) {
            string dest=Path.Combine(output,"render-"+mode);
            Directory.CreateDirectory(Path.Combine(dest,"data","7952987A"));
            foreach(string path in new[]{"launcher.ini","options.ini","data/7952987A/settings.ini","data/7952987A/menu_style.ini"})
                File.Copy(cfg.At(path),Path.Combine(dest,path),true);
        }
        LoadConfig();
        Click(Simple);
        foreach(var (name,mode) in new[]{("XSX","series-x"),("Series S","series-s"),("PS5 Pro","ps5-pro"),
                ("Low-End (6 GB)","low"),("High End PC","high"),("Default","default")}) {
            Pick("lmb_profile",name);
            Check(!cfg.Pinned,"Profile owns its scale "+name);
            var prior=cfg.RenderSize();
            if(mode is "series-x" or "ps5-pro")Check(prior==(2560,1440),"4K console target");
            if(mode=="series-s")Check(prior==(1280,720),"Series S target");
            if(mode=="high")Check(prior==(2224,1248),"4K RR balanced");
            if(mode=="low")Check(prior==(960,544),"1080p performance");
            string next=mode=="default"?"3840x2160":"2560x1440";
            Pick("resolution",next);
            Check(cfg.Pinned && cfg.RenderSize()==prior,"Output independent "+name+" "+prior+" vs "+cfg.RenderSize());
            Click(nav[0]);
            Check(rows.Single(r=>r.Setting.Key=="internal_resolution").Value.Text.Contains($"{prior.Item1} × {prior.Item2}"),
                "Advanced reflects the saved target "+name);
            if(mode=="series-x")Render(Path.Combine(output,"render-xsx.png"),1280,800);
            Check(TrySave(),"Save target "+name);
            LoadConfig();
            Check(cfg.Pinned && cfg.RenderSize()==prior && cfg["resolution"]==next,"Save and reopen "+name);
            var ini=new Ini(cfg.At("data","7952987A","settings.ini"));ini.Read();
            Check(ini.Get("internal_resolution")==cfg["internal_resolution"] && ini.Get("resolution")==next,"Both INI values");
            Check(cfg.PlayPlan().ArgumentList.Contains("-SeriesS")==(mode=="series-s"),"Play with profile "+name);
            Snapshot(mode);
            Click(Simple);
            Pick("lmb_profile",name);
            Check(!cfg.Pinned && cfg.RenderSize()==prior,"Restore preset after output override "+name);
            Undo(this,new());
            Check(cfg.Pinned && cfg.RenderSize()==prior && cfg["resolution"]==next,"Undo preset restore "+name);
        }
        Pick("lmb_profile","XSX");
        Click(nav[0]);
        Pick("internal_resolution","1080p");
        Pick("resolution","2560x1440");
        Check(cfg.RenderSize()==(1920,1080),"Explicit render target");
        Pick("resolution","1280x720");
        Check(cfg.RenderSize()==(1280,720) && cfg["internal_resolution"]=="1080p","Output cap retains target");
        Pick("resolution","3840x2160");
        Check(cfg.RenderSize()==(1920,1080),"Restore after cap");
        Pick("upscaler","dlss");
        Click(nav[1]);
        Pick("upscaler_mode","balanced");
        Click(nav[0]);
        Check(!cfg.Pinned && cfg.RenderSize()==(2224,1248),"Manual scale unpins");
        Pick("resolution","2560x1440");
        Pick("internal_resolution","default");
        Check(cfg.RenderSize()==(1488,832),"1440p balanced grid");
        Pick("resolution","3840x2160");
        Check(cfg.RenderSize()==(1488,832),"Preserve both aligned axes");
        Pick("internal_resolution","1440p");
        Check(TrySave(),"Save fixed DLSS target");
        Snapshot("dlss");
        var code=cfg.CopyPreset();
        cfg["internal_resolution"]="720p";
        cfg.Save();
        cfg.InjectPreset(Configuration.ReadPreset(code));
        Check(cfg["internal_resolution"]=="1440p" && cfg.RenderSize()==(2560,1440),"Round trip pinned preset");
        string export=cfg.At("render-profile.json");
        cfg.Export(export);
        cfg["internal_resolution"]="720p";
        cfg.Import(export);
        Check(cfg["internal_resolution"]=="1440p" && cfg.RenderSize()==(2560,1440),"JSON round trip pinned preset");
        cfg["upscaler"]="fsr";
        Check(cfg.RenderSize()==(2560,1440),"FSR respects pin");
        cfg.Save();
        Snapshot("fsr");
        foreach(var res in new[]{"1280x720","1664x936","1920x1080","2560x1440","3840x2160"}) {
            foreach(var scale in Catalog.Keys["upscaler_mode"].Values) {
                cfg["resolution"]=res;
                cfg["upscaler_mode"]=scale;
                cfg["internal_resolution"]="default";
                var size=cfg.RenderSize();
                cfg["resolution"]="3840x2160";
                Check(cfg.RenderSize()==size,$"Preserve {res} {scale} at 4K");
            }
        }
        cfg.Undo();
        LoadConfig();
        Click(Simple);
        Pick("lmb_profile","Series S");
        Check(!cfg.Pinned && cfg.RenderSize()==(1280,720),"Console selection resets fixed target");
        cfg.Save();
        LoadConfig();
    }

    void CheckXboxProfiles(string output) {
        string settings=cfg.At("data","7952987A","settings.ini");
        void Pick(string name) {
            var profile=rows.Single(r=>r.Setting.Key=="lmb_profile");
            Select(rows.IndexOf(profile));
            Choose(Array.FindIndex(profile.Options,o=>o.Value==name));
        }
        void VerifyValues(string name,string stage) {
            bool seriesS=name=="Series S", pro=name=="PS5 Pro";
            string model=seriesS?"series-s":pro?"ps5-pro":"series-x";
            string res=seriesS?"1920x1080":"3840x2160";
            string Label(string key)=>rows.Single(r=>r.Setting.Key==key).Value.Text;
            Check(cfg["lmb_profile"]==name && cfg["console"]==(seriesS?"series-s":"series-x") && cfg["resolution"]==res && cfg["upscaler"]=="off" &&
                cfg["frame_generation"]=="off" && cfg["frame_rate"]=="30" && cfg["rt_ultra"]=="off",
                "Switch all Xbox startup overrides "+model);
            Check(Label("resolution")==res.Replace("x"," × ") && Label("upscaler")=="Game scaling" &&
                Label("frame_generation")=="Off" && Label("ray_tracing")=="On","Xbox Quick Start values");
            if(stage=="draft")Render(Path.Combine(output,model+"-quick.png"),1280,800);
            var snapshot=new Dictionary<string,string[]>();
            foreach(int index in new[]{0,1,2,6}) {
                Click(nav[index]);
                foreach(var row in rows) {
                    var s=row.Setting;
                    snapshot.Add(Configuration.CanonicalPictureKey(s.Key),[cfg[s.Key],row.Value.Text]);
                }
                if(stage=="draft" && index is 0 or 1 or 2)
                    Render(Path.Combine(output,model+"-tab-"+index+".png"),1280,800);
                if(index==0)Check(Label("stream_budget")== (seriesS?"Game · 3977 MB":"Game · 6236 MB"),"Console budget");
                if(index==1)Check(Label("manual_mip_bias")== (seriesS?"-1.5":"0") &&
                    Label("water_quality")== (pro?"High":"Game · 4") && Label("volumetrics_quality")== (pro?"Medium":"Game · 4") &&
                    Label("texture_quality")== (seriesS?"Medium":"High") &&
                    !rows.Single(r=>r.Setting.Key=="texture_quality").Field.IsEnabled &&
                    Label("bvh_quality")== (seriesS?"Low":pro?"Ultra":"High") && Label("reflection_quality")== (pro?"Full":"Low") &&
                    Label("global_illumination_quality")== (pro?"High":"Medium") && Label("map_msaa")== (pro?"On":"Off"),
                    "Display inherited and explicit title values separately");
                if(index==2)Check(Label("grass_lod")== (seriesS?"80 %":"100 %") &&
                    Label("vehicle_texture_limit")== (seriesS?"Medium":"Ultra") && Label("people_texture_limit")== (pro?"High":"Ultra") &&
                    Label("hair_gpu_memory_budget")== (seriesS?"Low":"High"),"World details");
                if(index==6)Check(Label("async_compute_enabled")=="On" && Label("transfer_queues_enabled")=="On",
                    "Queue settings");
            }
            File.WriteAllText(Path.Combine(output,model+"-"+stage+".json"),JsonSerializer.Serialize(snapshot));
            Click(Simple);
        }

        string before=File.ReadAllText(settings);
        foreach(string name in new[]{"XSX","PS5 Pro","Series S","PS5 Pro","XSX"}) {
            Pick(name);
            VerifyValues(name,"draft");
        }
        Check(File.ReadAllText(settings)==before,"Switching should not write before Apply");
        Undo(this,new());
        Check(cfg.Count==0 && cfg["frame_generator"]=="fsr","Xbox undo");
        Click(nav[0]);
        Pick("XSX");
        int profileIndex=rows.FindIndex(r=>r.Setting.Key=="lmb_profile");
        Step(profileIndex,1);
        Check(rows.Single(r=>r.Setting.Key=="resolution").Value.Text=="1920 × 1080" &&
            cfg["vehicle_hd_count"]=="0","One step in Advanced switches X to S");
        Step(profileIndex,-1);
        Check(rows.Single(r=>r.Setting.Key=="resolution").Value.Text=="3840 × 2160" &&
            cfg["vehicle_hd_count"]=="2","One step in Advanced switches S to X");
        Click(Simple);
        Pick("High End PC");
        foreach(string name in new[]{"XSX","Series S","PS5 Pro","XSX"}) {
            bool seriesS=name=="Series S", pro=name=="PS5 Pro";
            string model=seriesS?"series-s":pro?"ps5-pro":"series-x";
            Pick(name);
            Check(TrySave(),"Save "+model);
            LoadConfig();
            VerifyValues(name,"saved");
            var ini=new Ini(settings);ini.Read();
            Check(ini.Get("manual_mip_bias")== (seriesS?"default":"0") &&
                ini.Get("grass_lod")== (seriesS?"default":"1") && ini.Get("water_quality")== (pro?"high":"default") &&
                ini.Get("volumetrics_quality")== (pro?"medium":"default") && ini.Get("frame_rate")=="30" &&
                ini.Get("lod_scale")=="1" && ini.Get("vehicle_max_texture_quality")== (seriesS?"medium":"ultra"),
                "On-disk console settings "+model);
            string dest=Path.Combine(output,model);
            Directory.CreateDirectory(Path.Combine(dest,"data","7952987A"));
            foreach(string path in new[]{"launcher.ini","options.ini","data/7952987A/settings.ini","data/7952987A/menu_style.ini"})
                File.Copy(cfg.At(path),Path.Combine(dest,path),true);
            var plan=cfg.PlayPlan();
            Check(!plan.ArgumentList.Contains("-Profile") && plan.ArgumentList.Contains("-SeriesS")==seriesS &&
                plan.Environment["U6_STREAM_BUDGET"]=="default" && plan.Environment["U6_PLAN_LARP_STREAM_POOL_12G"]=="0" &&
                plan.Environment["U6_PLAN_LARP_FRAME_RATE"]=="30" && plan.Environment["U6_PLAN_LARP_ANISO_16"]=="0",
                "Console Play plan "+model);
            var code=cfg.CopyPreset();
            cfg["water_quality"]="low";
            cfg["frame_rate"]="60";
            cfg.Save();
            cfg.InjectPreset(Configuration.ReadPreset(code));
            Check(cfg["water_quality"]== (pro?"high":"default") && cfg["frame_rate"]=="30" && cfg.CopyPreset()==code,
                "Console preset sharing "+model);
            LoadConfig();
            if(pro) {
                Click(nav[0]);
                cfg["reflection_quality"]="low";
                Pick(name);
                Check(cfg["reflection_quality"]=="high" && cfg["bvh_quality"]=="ultra",
                    "Restore the saved Pro preset directly in Advanced");
                Click(Simple);
            }
        }
        // Re-select the saved model after changing details or browsing another one.
        cfg["reflection_quality"]="ultra";
        Pick("XSX");
        Check(cfg["reflection_quality"]=="low","Restore same Xbox model");
        Pick("Series S");
        Pick("XSX");
        Check(cfg["vehicle_hd_count"]=="2","Switch back to saved Xbox model");
        cfg["water_quality"]="high";
        cfg["frame_rate"]="60";
        cfg.Save();
        LoadConfig();
        Check(cfg["water_quality"]=="high" && cfg["frame_rate"]=="60" &&
            File.ReadAllText(settings).Contains("frame_rate = 60"),"User edits after console selection survive save");
        // This is the exact marker written by F2. Later per-field edits win,
        // including after the marker is consumed and the launcher reopens.
        string edited=File.ReadAllText(settings).Replace("resolution = 3840x2160","resolution = 1920x1080");
        File.WriteAllText(settings,edited+"\n[picture]\nu6_console_profile = Series S\n");
        cfg.Load();
        Check(cfg["lmb_profile"]=="Series S" && cfg["resolution"]=="1920x1080" &&
              cfg["frame_rate"]=="60" && cfg["water_quality"]=="high","Read F2 profile and later edits");
        cfg.Save();cfg.Load();
        Check(cfg["lmb_profile"]=="Series S" && cfg.PlayPlan().ArgumentList.Contains("-SeriesS") &&
              !File.ReadAllText(settings).Contains("u6_console_profile") && cfg["water_quality"]=="high",
              "Consume F2 marker and preserve the correct launch arguments");
        File.AppendAllText(settings,"""

            [picture]
            u6_rr_reflections = full
            u6_rr_responsivity = on
            u6_rr_phase = invalid
            u6_rt_ultra = raw
            u6_mvfg_hudless = off
            u6_mvfg_sharp = off
            u6_sun_alpha_shadows = 4ray
            u6_rr_rt_blend = 0.75
            u6_engine = other

            """);
        cfg.Load();
        Check(cfg["rr_reflections"]=="full" && cfg["rr_responsivity"]=="on" && cfg["rr_phase"]=="off" &&
              cfg["rt_ultra"]=="raw" && cfg["mvfg_sharp"]=="off" && cfg["mvfg_hudless"]=="off" &&
              cfg["sun_alpha_shadows"]=="4ray" && cfg["rr_rt_blend"]=="0.75",
              "Read F2 graphics settings without a pending console change");
        cfg.Save();cfg.Load();
        var persisted=File.ReadAllText(settings);
        var planF2=cfg.PlayPlan().Environment;
        Check(!persisted.Contains("u6_rr_reflections") && persisted.Contains("u6_engine = other") &&
              planF2["U6_PLAN_LARP_RR_MIXED"]=="1" && planF2["U6_PLAN_LARP_RR_RESPONSIVITY"]=="1" &&
              planF2["U6_PLAN_LARP_RT_ULTRA"]=="raw" && planF2["U6_PLAN_LARP_U6_MVFG_HUDLESS"]=="0" &&
              planF2["U6_PLAN_LARP_SUN_ALPHA_SHADOWS"]=="4ray","F2 graphics survive reopening and reach Play");
        foreach(var cap in new[]{"120","240","unlimited"}) {
            var ini=new Ini(settings);ini.Read();
            ini.Set("frame_rate",cap,"picture");
            ini.Set("u6_console_profile","Series S","picture");
            File.WriteAllText(settings,ini.Content);
            cfg.Load();
            Check(cfg["frame_rate"]==cap && cfg.Count==0,"F2 valid cap, no false changes "+cap);
            cfg.Save();cfg.Load();
            Check(cfg["frame_rate"]==cap && Configuration.ReadPreset(cfg.CopyPreset()).Values["frame_rate"]==cap,"F2 cap round trip "+cap);
        }
        cfg["ray_tracing"]="ultra";
        Check(cfg["rt_local_shadows"]=="medium" && cfg["rt_directional_shadows"]=="medium" &&
              cfg["sun_alpha_shadows"]=="4ray","Full RT shadows and supersampled sun");
        cfg["ray_tracing"]="high";
        Check(cfg["sun_alpha_shadows"]=="off","Leaving Ultra drops supersampling");
        cfg["ray_tracing"]="ultra";
        cfg["sun_alpha_shadows"]="off";
        Check(cfg["rt_directional_shadows"]=="low" && cfg["ray_tracing"]=="on","Disable the full sun path explicitly");
    }
}
#endif
