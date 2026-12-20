using System.IO;
using System.Text.RegularExpressions;

namespace Coast;

sealed partial class Configuration
{
    // Keep a draft until Apply/Play. Only the union of keys owned by bundled
    // presets resets on profile changes. F10 edits survive subsequent launches.
    Dictionary<string,string>? profileBase, pendingProfile;
    readonly Dictionary<string,string> profileValues=[], profileSections=[];
    string PresetPath(string name)=>Path.Combine(LmbRoot,"bin","presets","launcher",name+".ini");

    void ClearPreset() {
        profileBase=pendingProfile=null;
        profileValues.Clear();profileSections.Clear();
    }

    static string CatalogKey(string key)=>key switch {
        "lod_scale"=>"object_detail_distance", "tex_lod_scale_global"=>"texture_distance_all",
        "max_tex_upgrades_per_frame"=>"texture_upgrades_a_frame",
        "ped_max_texture_quality"=>"people_texture_limit",
        "ped_prop_max_texture_quality"=>"people_props_texture_limit",
        "vehicle_max_texture_quality"=>"vehicle_texture_limit",
        _=>key
    };

    void SelectLmbProfile(string name) {
        // A deliberate re-selection must restore every console field, even after
        // editing this profile or switching back to the currently saved console.
        if(IsConsoleProfile(name)) { SelectConsoleProfile(name); return; }
        // An explicitly reselected PC preset restores its own output and mode
        // after a manual render pin. Undo remains available until Apply.
        if(name=="custom" || (name==saved["lmb_profile"] && !Pinned &&
            profileBase?.GetValueOrDefault("internal_resolution") is null or "default")) {
            if(profileBase!=null)foreach(var (key,value) in profileBase)draft[key]=value;
            ClearPreset();
            draft["lmb_profile"]=name;
            return;
        }
        var game=new Dictionary<string,string>();
        string section="picture";
        foreach(var line in File.ReadLines(Path.Combine(LmbRoot,"bin","settings-template.ini"))) {
            if(line.StartsWith('['))section=line.Trim('[',']',' ');
            else if(line.Length>0 && char.IsAsciiLetter(line[0]) && line.Contains('='))
                profileSections[line.Split('=')[0].Trim()]=section;
        }
        var launcher=new Dictionary<string,string>();
        // The three consoles have their own shared table. Legacy standalone
        // templates may be present in the official package but do not own
        // any settings in U6 console mode.
        foreach(var preset in Catalog.Keys["lmb_profile"].Values.Where(v=>v!="custom" && !IsConsoleProfile(v))) {
            foreach(var line in File.ReadLines(PresetPath(preset))) {
                var m=Regex.Match(line,@"^([a-z0-9_.]+)\s*=\s*([^;#]+)");
                if(!m.Success)continue;
                string key=m.Groups[1].Value, value=m.Groups[2].Value.Trim();
                if(key.StartsWith("launcher.")) {
                    if(preset==name)launcher[key[9..]]=value;
                } else if(!key.Contains('.')) {
                    // In 0.6.2 all bundled game keys have template value "default".
                    if(preset==name)game[key]=value;
                    else game.TryAdd(key,"default");
                }
            }
        }
        var next=new Dictionary<string,string> {
            ["console"]=launcher["_console"]=="s"?"series-s":"series-x",
            ["dlss_preset"]=launcher["dlss_preset"].ToUpperInvariant(),
            ["frame_rate"]=game["frame_rate"], ["ray_tracing"]="on"
        };
        foreach(var lk in new[]{"rt_ultra","sun_alpha_shadows","rr_rt_blend"})
            if(launcher.TryGetValue(lk,out var lv) && Catalog.Keys.TryGetValue(lk,out var ls) && ls.Values.Contains(lv))
                next[lk]=lv;
        foreach(var (key,raw) in game) {
            if(!Catalog.Keys.TryGetValue(CatalogKey(key),out var s) || s.File is not (Source.Picture or Source.Extra))continue;
            next[s.Key]=s.Values.Contains(raw) && raw!="default"?raw:s.Initial;
        }
        foreach(var k in next.Keys.ToArray()) {
            var value=SafeChoice(k,next[k]);
            if(value!=next[k]) {
                next[k]=value;
                if(game.ContainsKey(CanonicalPictureKey(k)))game[CanonicalPictureKey(k)]=value;
            }
        }
        // Older templates omit three fields that U6 now supports. Clear their
        // console overrides when a different bundled preset takes ownership.
        if(IsConsoleProfile(saved["lmb_profile"])) {
            foreach(var key in TitleProfiles.Keys) {
                if(!game.TryAdd(key,"default"))continue;
                profileSections[key]="untested";
                next[CatalogKey(key)]=Catalog.Keys[CatalogKey(key)].Initial;
            }
            next["aniso_16"]=launcher.GetValueOrDefault("aniso_16","on");
        }
        StageProfile(name,game,next);
    }

    void StageProfile(string name,Dictionary<string,string> game,Dictionary<string,string> next) {
        // A newly chosen preset owns its original render scale. A later
        // change to just the output captures that scale before the edit.
        profileSections["internal_resolution"]="picture";
        next["internal_resolution"]=game["internal_resolution"]="default";
        profileBase??=[];
        // Cycling through console presets must not leak its extra settings into a PC draft.
        foreach(var (key,value) in profileBase)
            if(!next.ContainsKey(key))draft[key]=value;
        foreach(var k in next.Keys)profileBase.TryAdd(k,draft[k]);
        pendingProfile=game;
        profileValues.Clear();
        foreach(var (key,value) in next) {
            draft[key]=value;
            if(Catalog.Keys[key].File is Source.Picture or Source.Extra)profileValues[key]=value;
        }
        draft["lmb_profile"]=name;
    }

    // Write the complete preset, including options absent from the U6 editor.
    // A user override wins even if it equals the value saved before selection.
    bool NeedsWrite(Setting s) {
        if(F2Overrides?.ContainsKey(s.Key)==true)return true;
        if(pendingProfile!=null && s.Key is "stream_budget" or "console" or "frame_rate" &&
           IsConsoleProfile(this["lmb_profile"]))return true;
        if(profileValues.TryGetValue(s.Key,out var value))return this[s.Key]!=value;
        if(Changed(s))return true;
        // Correct a stale out-of-range value on the next explicit save, never on load.
        if(files[s.File].Get(CanonicalPictureKey(s.Key)) is not string raw)return false;
        return raw!=SafeChoice(s.Key,raw) && this[s.Key]==SafeChoice(s.Key,raw);
    }
    void WriteLmbProfile(Ini picture) {
        if(pendingProfile==null)return;
        foreach(var (key,value) in pendingProfile)
            picture.Set(key,value,profileSections[key]);
    }
}
