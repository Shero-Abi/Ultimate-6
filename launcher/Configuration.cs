using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

// Retain the encoding, whitespace, section order and comments of hand-edited files.
sealed class Ini(string path)
{
    public readonly string Path = path;
    readonly byte[]? original = File.Exists(path) ? File.ReadAllBytes(path) : null;
    Encoding Codec => original switch {
        [0xFF,0xFE,..] => Encoding.Unicode, [0xFE,0xFF,..] => Encoding.BigEndianUnicode,
        [0xEF,0xBB,0xBF,..] => Encoding.UTF8, _ => new UTF8Encoding(false,true)
    };
    public string Content { get; private set; } = "";
    public string Text { get; private set; } = "";
    internal void ReplaceText(string value)=>Content=value;
    public void Read() => Content = Text = original is null ? "" : Codec.GetString(original.AsSpan(Codec.GetPreamble().Length));
    static Match Last(string text,string key) {
        // A reverse scan retries the unbounded value pattern at every character
        // in long template comments. Scan line starts once and keep the last key.
        var matches=Regex.Matches(text,@"^([ \t]*"+Regex.Escape(key)+@"[ \t]*=[ \t]*)([^;\r\n#]*)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return matches.Count==0?Match.Empty:matches[^1];
    }
    internal string? Get(string key,string alias) {
        var current=Last(Text,key);
        var previous=Last(Text,alias);
        var match=previous.Success && (!current.Success || previous.Index>current.Index)?previous:current;
        return match.Success?match.Groups[2].Value.Trim():null;
    }
    public string? Get(string key) {
        var match=Last(Text,key);
        return match.Success ? match.Groups[2].Value.Trim() : null;
    }
    public void Set(string key,string value,string section="") {
        var match=Last(Content,key);
        if(match.Success) {
            var g=match.Groups[2];
            var index=g.Index+g.Length-g.Value.TrimStart().Length;
            Content=Content.Remove(index,g.Value.Trim().Length).Insert(index,value);
            return;
        }
        var nl=Content.Contains("\r\n") || Content.Length==0 ? "\r\n" : "\n";
        string line=$"{key} = {value}"+nl;
        var pos=Content.Length;
        if(section!="") {
            var h=Regex.Match(Content,@"(?im)^[ \t]*\["+section+@"\][^\n]*(\n|$)");
            if(!h.Success) line="["+section+"]"+nl+line;
            else {
                var next=new Regex(@"(?m)^[ \t]*\[").Match(Content,h.Index+h.Length);
                if(next.Success) pos=next.Index;
            }
        }
        Content=Content.Insert(pos,(pos>0 && Content[pos-1]!='\n' ? nl : "")+line);
    }
    // Remove the lines that set any of `names`, as the engine's `remove_ini_keys` does.
    public void RemoveKeys(IEnumerable<string> names) {
        var set=new HashSet<string>(names,StringComparer.OrdinalIgnoreCase);
        Content=Regex.Replace(Content,@"(?m)^[ \t]*([^;#\[\r\n=]+?)[ \t]*=[^\r\n]*(\r?\n|$)",
            m=>set.Contains(m.Groups[1].Value.Trim())?"":m.Value);
    }
    public void Verify() {
        if (File.Exists(Path)!=(original!=null) || (original!=null && !original.SequenceEqual(File.ReadAllBytes(Path))))
            throw new IOException(System.IO.Path.GetFileName(Path)+T(" was changed outside the launcher. Please reload."," wurde extern geändert. Bitte neu laden."));
    }
    // VODKA v0.7.5 settings.rs (926b76cb, GPL-3.0), adapted from
    // readmet3xt-lab/Beer-by-Foxhound 7cfbd14 (GPL-3.0-or-later).
    // Keep the synced file across short scanner locks. Never retry a conflict.
    public void Commit(string token,Action<int>? wait=null) {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        string tmp=Path+"."+token+".tmp";
        var staged=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try {
            using(staged) {
                var codec=Codec;
                staged.Write(codec.Preamble);
                staged.Write(codec.GetBytes(Content));
                staged.Flush(true);
            }
            for(int retries=0;;retries++) {
                Verify();
                try {
                    if(original==null) File.Move(tmp,Path);
                    else File.Replace(tmp,Path,Path+"."+token+".bak");
                    return;
                } catch(Exception e) when(retries<20 && e is IOException or UnauthorizedAccessException &&
                    (e.HResult & 0xffff) is 5 or 32 or 33) {
                    (wait??Thread.Sleep)(25);
                }
            }
        } finally { if(File.Exists(tmp)) File.Delete(tmp); }
    }
    public void Rollback(string token) {
        // A later file may have been locked during commit. Preserve intervening
        // edits to a file already replaced, leaving the original in its backup.
        if(!File.Exists(Path))return;
        var bytes=File.ReadAllBytes(Path).AsSpan();
        var codec=Codec;
        if(!bytes.StartsWith(codec.Preamble) || !bytes[codec.Preamble.Length..].SequenceEqual(codec.GetBytes(Content)))return;
        if(original==null) File.Delete(Path);
        else File.Replace(Path+"."+token+".bak",Path,null);
    }
}

sealed partial class Configuration(string home,string? install=null)
{
    public readonly string Root=System.IO.Path.GetFullPath(home);
    internal string InstallRoot { get; }=Path.GetFullPath(install??home);
    internal string ModRoot=>At("Mods");
#if OFFLINE
    internal string ModProfile=>At("data","Local");
#else
    internal string ModProfile=>At("Mods",InstalledFolder(Root));
#endif
    internal string LocalMods=>Path.Combine(ModProfile,"larp","mods");
    internal string OnlineRoot=>At("Online");
    public string At(params string[] parts)=>Path.Combine([Root,..parts]);
    public string Game => Path.Combine(File.ReadLines(At("game-dir.txt")).FirstOrDefault()?.Trim() ?? "", GameLibrary.TitleFile);
    public string Engine => Path.Combine(LmbRoot,"bin","u6.exe");
    readonly RenderCapabilities rendering=new();
    public bool Supported(Setting s)=>s.Key switch {
        _ when DlssBeta.Owns(s.Key)=>IsLmb && !External && (s.Key==DlssBeta.Master || BetaEnabled),
        "lmb_hud" or "graphics_preset"=>false,
        _ when ReportedOnly(s.Key)=>ConsoleProfileSelected,
        "lmb_profile" or "fg_fallback" or "auto_fsr" or "sun_alpha_shadows" or "mvfg_sharp" or
        "mvfg_hudless" or "hdr_tonemap" or "hdr_dither" or "sdr_dither" or "rr_rt_blend" or "rr_reflections" or
        "rt_ultra" or "dark_edges" or "heat_haze" or "frame_pacing"=>IsLmb,
        "lmb_official_profile"=>Runtime?.Kind=="lmb",
        // LMB 0.7 keeps the intro in lmb.toml, set in its own launcher.
        "lmb_official_intro"=>Runtime is {Kind:"lmb"} r && !Engines.LauncherStarts(r),
        "vodka_console" or "vodka_resolution" or "vodka_intro"=>Runtime?.Kind=="vodka",
        "u6_shaders"=>false,
        "console"=>!IsLmb || this["lmb_profile"]=="custom",
        "rr_responsivity" or "rr_phase"=>IsLmb && rendering.Supports(Engine,s.Key),
        "subrender_workers" or "subrender_lpt"=>rendering.Supports(Engine,s.Key),
        _=>true
    };
    public string Log => Runtime is {Kind:"fidelity"} e?Path.Combine(Engines.FolderOf(e),"logs","launcher.log"):At("logs","launcher.log");
    public string ProfileDir => At("Launcher-Profile");
    readonly Dictionary<Source,Ini> files = [];
    readonly Dictionary<string,string> saved = [];
    readonly Dictionary<string,string> draft = [];
    static readonly string[] RayDetails=["bvh_quality","rt_directional_shadows","rt_local_shadows","rt_dynamic_shadows","rt_lod_light_shadows"];
    public static bool IsRayDetail(string key)=>RayDetails.Contains(key);
    // Keep P1 indices stable. UI, old ini files, profiles and imports all pass
    // through the same limits as the guarded engine settings.
    static string SafeChoice(string key,string value)=> (key,value) switch {
        ("rt_directional_shadows" or "rt_local_shadows","high" or "ultra")=>"medium",
        ("shadow_alpha_shadow_quality","ultra")=>"medium",
        ("alpha_transmission","ultra")=>"high",
        ("imposter_quality","high" or "ultra")=>"default",
        ("language","it")=>"en",
        ("rt_ultra","rr")=>"raw",
        _=>value
    };
    public string[] Choices(Setting s) {
        if(s.Key.StartsWith('@'))return s.Values;
        // An existing profile can store a title alias. Keep that raw value
        // selected while presenting only one row for each distinct effect.
        string v=this[s.Key];
        return s.Key switch {
            "lighting_quality" or "reflection_quality" or "water_lighting_quality" or
                "alpha_transmission" or "shadow_grass_shadows" =>
                ["default","low",v is "high" or "ultra"?v:"medium"],
            "fur_display_quality" or "decal_quality" or "subsurface_scatter_quality" =>
                ["default",v=="medium"?v:"low",v=="ultra"?v:"high"],
            "directional_shadow_quality"=>["default","medium","low","high","ultra"],
            "directional_screen_space_shadow_quality" or "world_height_shadow_quality" =>
                ["default","0","0.25","0.5","0.75",v is "2" or "3"?v:"1"],
            "imposter_quality"=>["default",v=="medium"?v:"low"],
            "internal_resolution"=>InternalChoices(),
            _=>s.Values.Where(option=>SafeChoice(s.Key,option)==option).ToArray()
        };
    }
    void NormalizeChoices() {
        foreach(var key in draft.Keys.ToArray())draft[key]=SafeChoice(key,draft[key]);
        if(draft["ray_tracing"]!="off" && !RayDetails.Select(key=>draft[key]).SequenceEqual(RayValues(draft["ray_tracing"])))
            draft["ray_tracing"]="on";
    }

    static string[] RayValues(string level)=>level switch {
        "low"=>["low","low","low","off","off"],
        "medium"=>["medium","low","low","on","off"],
        "high"=>["high","low","low","on","on"],
        "ultra"=>["ultra","medium","medium","on","on"],
        _=>["default","default","default","default","default"]
    };
    public string this[string k] {
        get=>k.StartsWith('@')?Native![k]:draft[k];
        set {
            if(k.StartsWith('@')){ Native![k]=value;return; }
            if(!Catalog.Keys[k].Values.Contains(value) && value!=saved[k]) throw new ArgumentException(T("Invalid choice for ","Ungültige Auswahl für ")+k);
            if(k=="lmb_profile" && (value!=draft[k] || IsConsoleProfile(value) ||
                (value!="custom" && Pinned && File.Exists(PresetPath(value))))) {
                SelectLmbProfile(value);
                return;
            }
            if(k=="ray_tracing" && draft[k]=="ultra" && value!="ultra" && draft["sun_alpha_shadows"]=="4ray") {
                draft["sun_alpha_shadows"]="off";
                if(value=="off")draft["rt_directional_shadows"]="low";
            }
            if(IsLmb && !External && value!=draft[k]) LinkResolution(k,value);
            draft[k]=SafeChoice(k,value);
            if(k=="rt_directional_shadows" && draft[k]=="medium" && draft["sun_alpha_shadows"]=="off")
                draft["sun_alpha_shadows"]="alpha";
            if(k=="sun_alpha_shadows" && value=="off" && draft["rt_directional_shadows"]=="medium"){
                draft["rt_directional_shadows"]="low";
                if(draft["ray_tracing"]=="ultra")draft["ray_tracing"]="on";
            }
            if(k=="engine" && !IsLmb && draft["frame_generator"] is "skodar" or "u6-hybrid")
                draft["frame_generator"]=CompatibleGenerator;
            if(k=="ray_tracing" && value!="off"){
                if(value=="ultra")draft["sun_alpha_shadows"]="4ray";
                var values=RayValues(value);
                for(int i=0;i<RayDetails.Length;i++)draft[RayDetails[i]]=values[i];
            }else if(IsRayDetail(k) && draft["ray_tracing"]!="off" &&
                     !RayDetails.Select(key=>draft[key]).SequenceEqual(RayValues(draft["ray_tracing"])))
                draft["ray_tracing"]="on";
        }
    }
    public bool Changed(Setting s)=>s.Key.StartsWith('@')?Native!.Changed(s):saved[s.Key]!=draft[s.Key];
    public int Count=>External?VisibleSettings.Count(Changed):Catalog.All.Count(Changed);
    public void Undo() {
        if(Native is {} model){model.Undo();draft["launcher_language"]=saved["launcher_language"];return;}
        if(External){foreach(var s in VisibleSettings)draft[s.Key]=saved[s.Key];return;}
        ClearPreset(); foreach(var s in Catalog.All) draft[s.Key]=saved[s.Key]; }
    public void Reset(IEnumerable<Setting> list) { foreach(var s in list) this[s.Key]=s.Initial; }

    internal bool HasSavedProfile=>files.Values.Any(ini=>File.Exists(ini.Path)) ||
        File.Exists(At("engines","U6-ENGINES.json")) || Warmup.SelectedTier(LmbRoot)!=null;

    public void Load() {
        native.Clear();
        ClearPreset();
        var controls = new[]{At("controls.ini"),At("data","7952987A","controls.ini"),At("bin","controls.ini")}
            .Concat(LmbRoots(Root).Select(dir=>Path.Combine(dir,"controls.ini")));
        var f = new Dictionary<Source,Ini>{
            [Source.Picture]=new(At("data","7952987A","settings.ini")),
            [Source.Menu]=new(At("data","7952987A","menu_style.ini")),
            [Source.Options]=new(At("options.ini")),
            [Source.Control]=new(controls.FirstOrDefault(File.Exists)??At("controls.ini")),
            [Source.Launcher]=new(At("launcher.ini"))
        };
        foreach(var ini in f.Values) ini.Read();
        f[Source.Extra]=f[Source.Picture];
        foreach(var (key,ini) in f) files[key]=ini;
        foreach(var s in Catalog.All) {
            var v=s.File is Source.Picture or Source.Extra
                ? files[s.File].Get(CanonicalPictureKey(s.Key)) ?? files[s.File].Get(s.Key)
                : files[s.File].Get(s.Key);
            if(s.Key is "hdr_tonemap" or "hdr_dither" && f[Source.Picture].Get(s.Key) is string hdrValue && hdrValue!="default")
                v=s.Key=="hdr_tonemap"?hdrValue:hdrValue switch { "0.00" or "0"=>"0", "1.00" or "1"=>"1", _=>v };
            if(s.Key=="stream_budget" && (v is null or "default")) v=files[Source.Menu].Get(s.Key);
            if(s.Key=="perf_overlay" && v=="medium") v="1";
            if(s.Key=="sensitivity" && v=="1.0") v="1";
            if(s.Key=="profile" && v=="gta5" && Gta5Bindings.Any(pair=>
                !string.Equals(files[Source.Control].Get(pair.Key),pair.Value,StringComparison.OrdinalIgnoreCase)))v="custom";
            if(v=="default" || string.IsNullOrEmpty(v)) v=s.Initial;
            // Keep custom budgets made outside the launcher, even when not in the quick choices.
            if(!s.Values.Contains(v) && !(s.Key is "stream_budget" or "card_budget" && Regex.IsMatch(v,"^[1-9][0-9]{0,6}$"))) v=s.Initial;
            saved[s.Key]=draft[s.Key]=SafeChoice(s.Key,v);
        }
        ReadF2Profile();
        if(draft["rt_directional_shadows"]=="medium" && draft["sun_alpha_shadows"]=="off")
            saved["sun_alpha_shadows"]=draft["sun_alpha_shadows"]="alpha";
        if(IsConsoleProfile(draft["lmb_profile"]))
            saved["console"]=draft["console"]=draft["lmb_profile"]=="Series S"?"series-s":"series-x";
        // A change in the in-game menu takes precedence over an old quality label.
        if(draft["ray_tracing"]!="off" && !RayDetails.Select(key=>draft[key]).SequenceEqual(RayValues(draft["ray_tracing"])))
            saved["ray_tracing"]=draft["ray_tracing"]="on";
    }

    // F10 can write the same INIs while the player browses the launcher. Start from
    // the latest files, then reapply only the unsaved choices for the next launch.
    public void ReloadAfterGame() {
        if(External){InvalidateEngine(Runtime!);return;}
        var edits=Catalog.All.Where(s=>Changed(s) || profileValues.ContainsKey(s.Key) && NeedsWrite(s))
            .ToDictionary(s=>s.Key,s=>draft[s.Key]);
        Load();
        if(edits.Remove("lmb_profile",out var profile))this["lmb_profile"]=profile;
        foreach(var (key,value) in edits)draft[key]=value;
        if(draft["ray_tracing"]!="off" && !RayDetails.Select(key=>draft[key]).SequenceEqual(RayValues(draft["ray_tracing"])))
            draft["ray_tracing"]="on";
    }

    public void Verify() {
        foreach(var f in files.Values.Distinct()) f.Verify();
    }

    public void Save(bool launching=false){
        if(Native!=null){SaveNative(launching);return;}
        SaveSettings(null);
    }
    void SaveSettings(Dictionary<string,string>? custom) {
        Verify();
        foreach(var file in files.Values.Distinct()) file.Read();
        if(F2Overrides!=null)files[Source.Picture].RemoveKeys(
            F2Options.Where(F2Overrides.ContainsKey).Select(k=>"u6_"+k).Append(F2ProfileKey));
        WriteLmbProfile(files[Source.Picture]);
        if(custom!=null) {
            var controls=files[Source.Control];
            controls.RemoveKeys(SharedBindings);
            foreach(var (key,value) in custom)controls.Set(key,value);
        }
        foreach(var s in Catalog.All.Where(s=>NeedsWrite(s) ||
            (s.File is Source.Picture or Source.Extra && CanonicalPictureKey(s.Key)!=s.Key && files[s.File].Get(s.Key)!=null))) {
            var v=this[s.Key];
            var key=s.Key;
            var ini=files[s.File];
            // Store explicit values even when they match the UI initial choice.
            // A title default can change across consoles and engine versions.
            if(s.Key is "hdr_tonemap" or "hdr_dither")
                files[Source.Picture].Set(s.Key,s.Key=="hdr_dither"?v+".00":v,"picture");
            // The engine takes `profile = classic|modern` only for a file whose bindings
            // already match it (gameinput `infer_profile`), else it calls the file Custom.
            // Clear the bindings as the F10 menu does: Classic is then applied, Modern is
            // the built-in layout.
            if(s.Key=="profile" && v!="custom") {
                ini.RemoveKeys(Bindings);
                if(v=="gta5") {
                    ini.Set("inherit_bindings","0");
                    foreach(var (action,binding) in Gta5Bindings)ini.Set(action,binding);
                }
            }
            if(s.Key=="frame_rate" && ConsoleProfileSelected)files[Source.Picture].Set("frame_rate",v,"picture");
            if(s.Key=="stream_budget") files[Source.Menu].Set(s.Key,v=="default"?"":v);
            if(s.Key=="card_budget" && v=="default") v="";
            if(s.File is Source.Picture or Source.Extra) key=CanonicalPictureKey(key);
            ini.Set(key,v,s.File switch { Source.Picture=>"picture",Source.Extra=>"untested",_=>"" });
        }
        // Strip legacy settings.ini keys ignored by U6 1.0.0 so canonical engine keys always win cleanly.
        files[Source.Picture].RemoveKeys(LegacyPictureKeys);
        // Values where the launcher's default differs from the engine's: write them once,
        // for either engine, so what the launcher shows is what runs. F10 owns later changes.
        var menu=files[Source.Menu];
        foreach(var k in new[]{"perf_overlay","panel_opacity","panel_color","panel_small_detail"})
            if(string.IsNullOrEmpty(menu.Get(k)) && !Changed(Catalog.Keys[k])) menu.Set(k,this[k]);
        var picture=files[Source.Picture];
        if(picture.Get("language") is null or "default" && !Changed(Catalog.Keys["language"])) picture.Set("language",this["language"],"picture");
        string id="u6-"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff");
        var done=new Stack<Ini>();
        try {
            foreach(var f in files.Values.Distinct().Where(f=>f.Text!=f.Content)){
                f.Commit(id); done.Push(f);
            }
        } catch { foreach(var f in done) f.Rollback(id); throw; }
        Load();
    }

    // Canonical engine names for older catalog keys and legacy keys ignored by U6 1.0.0.
    internal static string CanonicalPictureKey(string key)=>key switch {
        "object_detail_distance"=>"lod_scale",
        "texture_distance_all"=>"tex_lod_scale_global",
        "texture_upgrades_a_frame"=>"max_tex_upgrades_per_frame",
        "people_texture_limit"=>"ped_max_texture_quality",
        "people_props_texture_limit"=>"ped_prop_max_texture_quality",
        "vehicle_texture_limit"=>"vehicle_max_texture_quality",
        _=>key
    };
    static readonly string[] LegacyPictureKeys=[
        "decoration_texture_shift","object_detail_distance","texture_distance_all",
        "texture_distance_high_mat","texture_distance_medium_mat","texture_distance_low_mat",
        "texture_distance_buildings","texture_distance_objects","texture_distance_hd_models",
        "texture_distance_lone_hd","texture_distance_distant",
        "texture_distance_far_1","texture_distance_far_2","texture_distance_far_3","texture_distance_far_4",
        "texture_upgrades_a_frame","people_texture_limit","people_props_texture_limit",
        "vehicle_texture_limit","weapon_texture_limit","texture_level_bias"
    ];

    static readonly Dictionary<string,string> Gta5Bindings=ReadGta5Bindings();
    static Dictionary<string,string> ReadGta5Bindings() {
        using var stream=typeof(Configuration).Assembly.GetManifestResourceStream("U6.Gta5.ini")!;
        using var reader=new StreamReader(stream);
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        while(reader.ReadLine() is string line) {
            var pair=line.Split('#',';')[0].Split('=',2,StringSplitOptions.TrimEntries);
            if(pair.Length==2)result.Add(pair[0],pair[1]);
        }
        return result;
    }

    // Every controls.ini key and alias that binds a key or mouse button
    // (larp-hle gameinput/mouse.rs `binding_key_names`).
    static readonly string[] Bindings=("move_up,moveup,move_down,movedown,move_left,moveleft,move_right,moveright,sprint,a,jump,x,reload,b,"+
        "enter_vehicle,y,interact,weapon_wheel,lb,cover,rb,crouch,ls,look_behind,rs,focus,menu,start,view,back,select,dpad_up,dpadup,"+
        "dpad_down,dpaddown,dpad_left,dpadleft,dpad_right,dpadright,shoot_key,rt,aim_key,lt,handbrake,right_stick_mouse,rightstickmouse,"+
        "right_stick_up,rightstickup,right_stick_down,rightstickdown,right_stick_left,rightstickleft,right_stick_right,rightstickright,"+
        "walk,horn,radio_wheel,headlights,left_stick_drag,right_stick_drag,flight_throttle_up,flightthrottleup,flight_throttle_down,"+
        "flightthrottledown,flight_yaw_left,flightyawleft,flight_yaw_right,flightyawright,flight_pitch_down,flightpitchdown,flight_pitch_up,"+
        "flightpitchup,flight_roll_left,flightrollleft,flight_roll_right,flightrollright,flight_fire,flightfire,flight_gear,flightgear,"+
        "gta5_pc,partial_trigger,vehicle_throttle,vehicle_brake,input_veh_accelerate,input_veh_car_accelerate,input_veh_brake,"+
        "input_veh_car_brake,input_veh_horn,input_veh_headlight_next,melee,confirm,cancel,pause,map").Split(',');

    public void Export(string path) {
        var data=JsonSerializer.Serialize(draft.Where(p=>!DlssBeta.Owns(p.Key)).ToDictionary(),new JsonSerializerOptions{WriteIndented=true});
        File.WriteAllText(path,data);
    }
    public void Import(string path) {
        var values=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(path)) ?? throw new InvalidDataException(T("Empty profile.","Leeres Profil."));
        if(values.Count==0 || values.Any(p=>DlssBeta.Owns(p.Key) || !Catalog.Keys.TryGetValue(p.Key,out var s) || !s.Values.Contains(p.Value) && p.Value!=saved[p.Key]))
            throw new InvalidDataException(T("This profile contains unknown settings or values.","Dieses Profil enthält unbekannte Einstellungen oder Werte."));
        // Hydrate the preset before any explicit detail overrides, independent of JSON order.
        if(values.TryGetValue("lmb_profile",out var preset))this["lmb_profile"]=preset;
        if(values.TryGetValue("ray_tracing",out var level))this["ray_tracing"]=level;
        foreach(var (k,v) in values)
            if(k is not ("ray_tracing" or "lmb_profile" or "internal_resolution"))this[k]=v;
        // A stored absolute target wins regardless of JSON property order.
        if(values.TryGetValue("internal_resolution",out var target))this["internal_resolution"]=target;
        else if(values.ContainsKey("resolution"))this["internal_resolution"]="default";
    }

    public string? Problem(bool six=false,string? runner=null,string? gameFile=null) {
        if(!six && External)return RuntimeProblem();
        if(!six && !ConsoleProfileSelected && this["lmb_profile"]!="custom" && !File.Exists(PresetPath(this["lmb_profile"])))
            return T("Missing profile","Fehlendes Profil")+" · "+this["lmb_profile"];
        if(!File.Exists(six?runner??Engine:Engine) || (!six && (!File.Exists(LmbScript) || !File.Exists(Path.Combine(LmbRoot,"U6.sha256")))))
            return LmbName(this["engine"])+T(" is incomplete."," ist unvollständig.");
        try {
            var game=six?gameFile??Game:Game;
            if(!GameLibrary.Local(game) || !File.Exists(game))return T("Check the game folder · game-dir.txt","Spielordner prüfen · game-dir.txt");
        } catch(Exception e) when (e is IOException or UnauthorizedAccessException) {
            return T("Check the game folder · game-dir.txt","Spielordner prüfen · game-dir.txt");
        }
        return null;
    }

    internal string CompatibleGenerator=>this["auto_fsr"]=="1" && this["frame_generation"]=="2x"?"fsr":"mvfg";
#if !OFFLINE
    public ProcessStartInfo Plan(bool six=false,string? runner=null,string? gameFile=null) {
        if(Problem(six,runner,gameFile) is string error) throw new FileNotFoundException(error);
        if(!six) return External?RuntimePlan():LmbPlan();
        // Online sessions use the installed runner directly. SixRuntime owns the isolated client state.
        var p=new ProcessStartInfo(runner??Engine) {
            WorkingDirectory=Root,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var k in p.Environment.Keys.Where(k=>new[]{"LARP_","VODKA_","U6_"}.Any(prefix=>k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))).ToArray())
            p.Environment.Remove(k);
        void Set(string key,string v)=>p.Environment["LARP_"+key]=v;
        ApplyShaderHotfix(p.FileName,Set);
        Set("U6_OVERLAY",OverlaySize);
        Set("U6_LMB_HUD","off");
        Set("PERF_OVERLAY","0");
        Set("PANEL_CORNER",PanelCorner);
        Set("PANEL_COLOR",PanelColorFor(p.FileName,this["panel_color"]));
        Set("PANEL_SCALE",this["panel_scale"]);
        Set("PANEL_OPACITY",this["panel_opacity"]);
        Set("PANEL_SMALL_DETAIL",this["panel_small_detail"]);
        Set("CONTROLS_INI",files[Source.Control].Path);
        var bin=Path.GetDirectoryName(p.FileName)!;
        Set("DLSS_PATH",Path.Combine(bin,"dlss"));
        Set("FSR_PATH",Path.Combine(bin,"fsr"));
        if(File.Exists(Path.Combine(bin,"streamline","sl.interposer.dll")))
            Set("STREAMLINE_DIR",Path.Combine(bin,"streamline"));
        foreach(var flag in new[]{"HEAP_PASS_CLAIM","DEEP_BARRIERS","COPY_BATCH_BARRIERS"})Set(flag,"0");
        if(this["ray_tracing"]=="off"){
            // Never silently hand an off request to an older U6 executable.
            if(!RenderCapabilities.SupportsRtOff(p.FileName))
                throw new InvalidOperationException(T("Update the U6 engine to turn ray tracing off.","Zum Abschalten von Raytracing ist die neue U6-Engine erforderlich."));
            Set("RT_OFF","1");
        }
        // The direct runner accepts integers from 1 to 1000.
        // Passing the LMB token "unlimited" silently restores the title's 30 FPS cap.
        Set("FRAME_RATE",this["frame_rate"]=="unlimited"?"1000":this["frame_rate"]);
        if(six) {
            // Session isolation. The single-player profile and RR opt-in
            // must not change the renderer or expose profile writes in SixM.
            Set("RR_FIDELITY","0");
            Set("RR_FULL_RES","0");
            Set("RR_RAW_REFLECTIONS","0");
            Set("RR_RESPONSIVITY","0");
            Set("RR_PHASE","0");
            Set("RR_MIXED","0");
            Set("U6_SESSION","multiplayer");
            if(this["frame_generation"]=="off")StopFrameGeneration(Set);
        }
        ControllerPlan(Set);
        if(files[Source.Menu].Get("ds_triggers")==null && !Changed(Catalog.Keys["ds_triggers"])) Set("DS_TRIGGERS",this["ds_triggers"]);
        if(this["hdr"]=="1"){ Set("HDR","1"); Set("HDR_PAPER_WHITE",this["paper_white"]); Set("HDR_TONEMAP",this["hdr_tonemap"]); Set("HDR_DITHER",this["hdr_dither"]); }
        if(this["sdr_dither"]=="off") Set("U6_SDR_DITHER","0");
        Set("DLSS_PRESET",this["dlss_preset"]=="auto"?"0":this["dlss_preset"]);
        if(this["rr_rt_blend"] is not ("auto" or "off")) Set("RR_RT_BLEND",this["rr_rt_blend"]);
        if(this["ray_tracing"]!="off") Set("RT_ULTRA",this["rt_ultra"]);
        if(this["sun_alpha_shadows"]!="off" && !(six && this["ray_tracing"]=="ultra"))
            Set("SUN_ALPHA_SHADOWS",this["sun_alpha_shadows"]);
        if(this["mvfg_sharp"]=="off") Set("U6_MVFG_SHARP","0");
        if(this["mvfg_hudless"]=="off") Set("U6_MVFG_HUDLESS","0");
        if(this["frame_pacing"]=="smooth") Set("FRAME_PACING","smooth");
        if(this["dark_edges"]=="off") Set("DARK_EDGES","0");
        if(this["heat_haze"]=="off") Set("HEAT_HAZE","0");
        if(this["audio_fast"]=="0") Set("AUDIO_FAST","0");
        var args=p.ArgumentList;
        args.Add("run");args.Add(gameFile??Game);args.Add("--execute");
        args.Add("--console");args.Add(this["console"]);
        if(this["stream_budget"]!="default"){args.Add("--stream-budget");args.Add(this["stream_budget"]);}
        args.Add("--");
        if(this["intro"]=="0") args.Add("-skipToIIS");
        return p;
    }

    public ProcessStartInfo PlayPlan()=>Plan();
#else
    public ProcessStartInfo PlayPlan() {
        if(Problem() is string error)throw new FileNotFoundException(error);
        return LmbPlan();
    }
#endif
    public int LaunchHere() {
        var plan=PlayPlan();
        using var stage=DlssSession.Prepare(plan,BetaFolder,RequireBeta());
        // The engine's output goes on to the caller's (a window app hands its own handles on to no
        // child): copied here, as "Play" copies it into its log.
        using var process=Process.Start(plan)??throw new IOException(T("The engine could not be started.","Die Engine konnte nicht gestartet werden."));
        using var output=Console.OpenStandardOutput();
        using var errors=Console.OpenStandardError();
        Task.WaitAll(process.StandardOutput.BaseStream.CopyToAsync(output),process.StandardError.BaseStream.CopyToAsync(errors),process.WaitForExitAsync());
        return process.ExitCode;
    }

    internal ProcessStartInfo AnalysisPlan(string session) {
        if(External || this["engine"]!="lmb063" || !Path.IsPathFullyQualified(session))
            throw new InvalidOperationException(T("Select U6 + LMB 0.6.3 first.","Wähle zuerst U6 + LMB 0.6.3."));
        var plan=PlayPlan();
        plan.Environment["U6_PLAN_LARP_CARD_TIMES"]="1";
        plan.Environment["U6_PLAN_LARP_U6_DEV_DIR"]=session;
        return plan;
    }

    public async Task<int> Launch(Action started,string? session=null,Func<bool>? cancelled=null) {
        if(Problem() is string issue) throw new IOException(issue);
        if(!External)Verify();
        string runtimeRoot=Runtime is {Kind:"fidelity"} e?Engines.FolderOf(e):Root;
        foreach(string name in new[]{"logs","cache","data"})Directory.CreateDirectory(Path.Combine(runtimeRoot,name));
        Save(true);
        var plan=session==null?PlayPlan():AnalysisPlan(session);
        var beta=RequireBeta();
        string folder=BetaFolder;
        await using var stage=beta is {Staged:true}?await Task.Run(()=>DlssSession.Prepare(plan,folder,beta)):null;
        if(cancelled?.Invoke()==true)return 0;
        if(stage!=null && (CurrentBeta!=beta || Count!=0))
            throw new IOException(T("Settings changed. Start again.","Einstellungen geändert. Bitte erneut starten."));
        using var output=new FileStream(Log,FileMode.Create,FileAccess.Write,FileShare.Read);
        using var errors=new FileStream(Log+".err",FileMode.Create,FileAccess.Write,FileShare.Read);
        using var process=Process.Start(plan)??throw new IOException(T("The engine could not be started.","Die Engine konnte nicht gestartet werden."));
        started();
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(output),process.StandardError.BaseStream.CopyToAsync(errors),process.WaitForExitAsync());
        return process.ExitCode;
    }
}
