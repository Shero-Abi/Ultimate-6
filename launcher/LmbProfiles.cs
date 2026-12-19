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
        if(name=="custom" || name==saved["lmb_profile"]) {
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
        foreach(var preset in Catalog.Keys["lmb_profile"].Values.Where(v=>v!="custom")) {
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
        foreach(var (key,raw) in game) {
            if(!Catalog.Keys.TryGetValue(CatalogKey(key),out var s) || s.File is not (Source.Picture or Source.Extra))continue;
            next[s.Key]=s.Values.Contains(raw) && raw!="default"?raw:s.Initial;
        }
        profileBase??=next.Keys.ToDictionary(k=>k,k=>draft[k]);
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
    bool NeedsWrite(Setting s)=>profileValues.TryGetValue(s.Key,out var value)?this[s.Key]!=value:Changed(s);
    void WriteLmbProfile(Ini picture) {
        if(pendingProfile==null)return;
        foreach(var (key,value) in pendingProfile)
            picture.Set(key,value,profileSections[key]);
    }
}
