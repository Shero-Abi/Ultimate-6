using System.IO;
using static Coast.Loc;

namespace Coast;

sealed partial class Configuration
{
    // The engine embeds this same table for F2. These are title block values,
    // including the four read-only fields and the inherited console values.
    static readonly Dictionary<string,string[]> TitleProfiles=ReadProfiles();
    static Dictionary<string,string[]> ReadProfiles() {
        using var stream=typeof(Configuration).Assembly.GetManifestResourceStream("U6.ConsoleProfiles.tsv")!;
        using var reader=new StreamReader(stream);
        var table=new Dictionary<string,string[]>();
        while(reader.ReadLine() is string line) {
            if(line.StartsWith('#') || line.StartsWith("key\t"))continue;
            var cells=line.Split('\t');
            if(cells.Length!=4)throw new InvalidDataException("Invalid U6 profile row");
            table.Add(cells[0],cells);
        }
        if(table.Count!=93)throw new InvalidDataException("Incomplete U6 profile table");
        return table;
    }

    internal static bool IsConsoleProfile(string profile)=>profile is "XSX" or "Series S" or "PS5 Pro";
    internal bool ConsoleProfileSelected=>!External && IsLmb && IsConsoleProfile(this["lmb_profile"]);

    // These are actual game values outside the engine's list of writable choices.
    // "default" leaves the field untouched instead of approximating it.
    static bool InheritXbox(string key,bool seriesS)=>key is "water_quality" or "volumetrics_quality" ||
        seriesS && key is "grass_lod" or "manual_mip_bias";

    internal static bool ReportedOnly(string key)=>key is
        "desired_fps" or "graphics_quality_preset" or "texture_quality" or "sharpen_intensity";

    internal string ConsoleLabel(Setting s,string value) {
        if(s.Key=="upscaler" && value=="off")return T("Game scaling","Spielskalierung");
        if(s.Key is "decoration_resolution_shift" or "lens_flares_screen_res_div_exponent" &&
           value is not ("0" or "default"))return value;
        if(value=="default") {
            bool seriesS=this["lmb_profile"]=="Series S";
            if(s.Key=="stream_budget")return T("Game · ","Spiel · ")+(seriesS?"3977 MB":"6236 MB");
            if(InheritXbox(s.Key,seriesS)) {
                string raw=TitleProfiles[s.Key][seriesS?2:1];
                return s.Key is "water_quality" or "volumetrics_quality"
                    ? T("Game · ","Spiel · ")+raw : s.Label(raw);
            }
        }
        return s.Label(value);
    }

    void SelectConsoleProfile(string name) {
        bool seriesS=name=="Series S";
        var game=new Dictionary<string,string>();
        var next=ConsoleOverrides(seriesS);
        int column=name=="PS5 Pro"?3:seriesS?2:1;
        foreach(var (key,cells) in TitleProfiles) {
            var setting=Catalog.Keys[CatalogKey(key)];
            string value=column!=3 && InheritXbox(key,seriesS)?"default":cells[column];
            if(!setting.Values.Contains(value) || SafeChoice(setting.Key,value)!=value)
                throw new IOException(T("Unsupported console setting","Nicht unterstützte Konsoleneinstellung")+" · "+key);
            next[setting.Key]=game[key]=value;
        }
        // Remove competing PC overrides together with the old graphics preset.
        // Leave the user's display mode, HDR, input, overlays and saves alone.
        foreach(var key in new[]{"upscaler","upscaler_mode","rr_mode","rr_preset","upscaler_sharpening",
                "texture_bias","texture_detail","exposure","frame_generation","frame_generator",
                "crowd_density","traffic_density"}) {
            string value=key=="upscaler"?"off":Catalog.Keys[key].Initial;
            next[key]=game[key]=value;
        }
        game["vram_limit"]="off";
        foreach(var key in game.Keys) {
            profileSections[key]=key=="vram_limit" || key=="frame_rate" ||
                Catalog.Keys[CatalogKey(key)].File==Source.Picture?"picture":"untested";
        }
        StageProfile(name,game,next);
    }

    static Dictionary<string,string> ConsoleOverrides(bool seriesS)=>new Dictionary<string,string> {
        ["console"]=seriesS?"series-s":"series-x",
        ["ray_tracing"]="on", ["rt_ultra"]="off", ["sun_alpha_shadows"]="off",
        ["rr_reflections"]="auto", ["rr_responsivity"]="off", ["rr_phase"]="off", ["rr_rt_blend"]="off", ["dlss_preset"]="auto", ["aniso_16"]="off",
        ["stream_budget"]="default", ["depth_of_field"]="on", ["heat_haze"]="on",
        ["dark_edges"]="on", ["vignette"]="on"
    };

    // F2 commits all title fields and this handoff in one atomic settings.ini
    // replacement. Only reset launcher-owned overrides here. A later manual
    // edit in the overlay must win over the original profile selection.
    const string F2ProfileKey="u6_console_profile";
    static readonly string[] F2Options = [
        "rt_ultra","sun_alpha_shadows","rr_reflections","rr_responsivity","rr_phase",
        "rr_rt_blend","mvfg_sharp","mvfg_hudless"
    ];
    Dictionary<string,string>? F2Overrides;
    void ReadF2Profile() {
        F2Overrides=null;
        if(!IsLmb)return;
        var picture=files[Source.Picture];
        var values=new Dictionary<string,string>();
        if(picture.Get(F2ProfileKey) is string name && IsConsoleProfile(name)) {
            values=ConsoleOverrides(name=="Series S");
            values["lmb_profile"]=name;
            var cap=picture.Get("frame_rate");
            values["frame_rate"]=cap!=null && Catalog.Keys["frame_rate"].Values.Contains(cap)?cap:"30";
        }
        foreach(string key in F2Options) {
            var choice=picture.Get("u6_"+key);
            if(choice!=null && Catalog.Keys[key].Values.Contains(choice))values[key]=SafeChoice(key,choice);
        }
        if(values.Count==0)return;
        foreach(var (key,value) in values)saved[key]=draft[key]=value;
        F2Overrides=values;
    }
}
