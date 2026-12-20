using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

sealed partial class Configuration
{
    // Only catalog choices cross the clipboard. A changed choice order must never
    // silently map old indexes to new values.
    const string Prefix="U6-P1-";
    internal const int MaxPresetLength=24576;
    // Freeze both pre-console dictionaries with their original option order.
    // P1 serializes indexes. Restore the exact old dictionaries, including
    // the previous Unlimited index, before interpreting any saved code.
    static readonly Setting[] Before106=Catalog.All.Where(s=>!DlssBeta.Owns(s.Key) && s.Key is not ("rr_reflections" or "internal_resolution" or "rr_responsivity" or "rr_phase")).Select(s=>s.Key switch {
        "frame_rate"=>s with { Values=["30","40","60","unlimited"] },
        "directional_screen_space_shadow_quality" or "world_height_shadow_quality"=>
            s with { Values=["default","0","1","2","3"] },
        _=>s
    }).ToArray();
    static readonly Setting[] BeforeXbox=Before106.Where(s=>s.Key is not
        ("desired_fps" or "graphics_quality_preset" or "sharpen_intensity" or "tree_tessellation_enabled" or
         "damage_models_enabled" or "hair_gpu_memory_budget" or "async_compute_enabled" or "transfer_queues_enabled")).ToArray();
    internal static readonly Setting[] LegacySettings=BeforeXbox.Where(s=>s.Key is not
        ("launcher_language" or "lmb_official_profile" or "lmb_official_intro" or
         "vodka_console" or "vodka_resolution" or "vodka_intro" or "lmb_hud" or "u6_shaders" or
         "sun_alpha_shadows" or "mvfg_sharp" or "mvfg_hudless" or "hdr_tonemap" or "hdr_dither" or
         "sdr_dither" or "rr_rt_blend" or "rt_ultra" or "dark_edges" or "heat_haze" or "frame_pacing" or
         "ambient_lighting_quality" or "particle_lighting_quality" or "volumetrics_raymarch_quality" or
         "lens_flares_screen_res_div_exponent" or "tex_lod_scale_mat_high" or "tex_lod_scale_mat_med" or
         "tex_lod_scale_mat_low" or "tex_lod_scale_orphan_hd"))
        .OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray();
    // Retain the old 135-key decoder. A new fingerprint prevents a legacy
    // launcher from interpreting a 1.0.5 override at the wrong index.
    static readonly Setting[] PreviousSettings=BeforeXbox.Where(s=>s.Key is not
        ("launcher_language" or "lmb_official_profile" or "lmb_official_intro" or
         "vodka_console" or "vodka_resolution" or "vodka_intro" or "lmb_hud" or "u6_shaders" or
         "graphics_preset" or "texture_quality"))
        .OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray();
    internal static readonly Setting[] SharedSettings=Catalog.All.Where(s=>!DlssBeta.Owns(s.Key) && s.Key is not
        ("launcher_language" or "lmb_official_profile" or "lmb_official_intro" or
         "vodka_console" or "vodka_resolution" or "vodka_intro" or "lmb_hud" or "u6_shaders" or
         "graphics_preset")).OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray();
    static readonly Setting[] Console107=SharedSettings.Where(s=>s.Key is not ("rr_responsivity" or "rr_phase")).ToArray();
    static readonly Setting[] Console106=Console107.Where(s=>s.Key!="internal_resolution").ToArray();
    static readonly Setting[] Console105=Before106.Where(s=>SharedSettings.Any(n=>n.Key==s.Key))
        .OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray();
    static string[] SharedBindings=>[..Bindings,"inherit_bindings","enabled"];
    static byte[] Schema(Setting[] keys)=>SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        keys.Select(s=>s.Key+"="+string.Join('|',s.Values)).Concat(SharedBindings))))[..8];
    static InvalidDataException BadPreset()=>new(T("Invalid or incomplete U6 preset. Copy the full code again.",
        "Ungültiges oder unvollständiges U6-Preset. Kopiere den ganzen Code erneut."));
    static void CheckBinding(string value) {
        if(value.Length>96 || !Regex.IsMatch(value,@"\A[a-zA-Z0-9 _.,|+\-/:]*\z"))throw BadPreset();
    }
    internal sealed record SharedPreset(Dictionary<string,string> Values,Dictionary<string,string>? Controls,string? Tier,string Engine="u6");

    internal string CopyPreset() {
        if(Native is {} model)return model.Copy();
        if(External || !IsLmb)throw new InvalidOperationException(T("Select Ultimate 6 first.","Wähle zuerst Ultimate 6 aus."));
        Verify();
        using var buffer=new MemoryStream();
        using var writer=new BinaryWriter(buffer,Encoding.UTF8,true);
        writer.Write(Schema(SharedSettings));
        foreach(var s in SharedSettings) {
            int index=Array.IndexOf(s.Values,this[s.Key]);
            if(index>=255)throw BadPreset();
            writer.Write(index<0?byte.MaxValue:(byte)index);
            if(index<0)writer.Write(this[s.Key]);
        }
        writer.Write(Warmup.SelectedTier(LmbRoot) switch {"essential"=>(byte)1,"full"=>(byte)2,_=>(byte)0});
        if(this["profile"]=="custom") {
            foreach(var key in SharedBindings) {
                var value=files[Source.Control].Get(key);
                writer.Write(value!=null);
                if(value!=null){ CheckBinding(value); writer.Write(value); }
            }
        }
        var body=buffer.ToArray();
        writer.Write(SHA256.HashData(body)[..8]);
        string code=Prefix+Convert.ToBase64String(buffer.ToArray()).TrimEnd('=').Replace('+','-').Replace('/','_');
        _=ReadPreset(code);
        return code;
    }

    internal static SharedPreset ReadPreset(string text) {
        if(text.Length>MaxPresetLength)throw BadPreset();
        text=text.Trim();
        if(text.StartsWith("FIDELITY-P1-",StringComparison.Ordinal) || text.StartsWith("LMB-P1-",StringComparison.Ordinal) || text.StartsWith("VODKA-P1-",StringComparison.Ordinal))
            return NativeSettings.Decode(text);
        if(!text.StartsWith(Prefix,StringComparison.Ordinal))
            throw new InvalidDataException(T("Enter a compatible Ultimate 6 preset code.","Gib einen kompatiblen Ultimate 6-Preset-Code ein."));
        try {
            string payload=text[Prefix.Length..].Replace('-','+').Replace('_','/');
            var bytes=Convert.FromBase64String(payload.PadRight((payload.Length+3)/4*4,'='));
            if(bytes.Length<16 || !SHA256.HashData(bytes.AsSpan(0,bytes.Length-8)).AsSpan(0,8).SequenceEqual(bytes.AsSpan(bytes.Length-8)))throw BadPreset();
            using var buffer=new MemoryStream(bytes,0,bytes.Length-8,false);
            using var reader=new BinaryReader(buffer,new UTF8Encoding(false,true));
            var schema=reader.ReadBytes(8);
            var keys=schema.SequenceEqual(Schema(SharedSettings))?SharedSettings:
                schema.SequenceEqual(Schema(Console107))?Console107:
                schema.SequenceEqual(Schema(Console106))?Console106:
                schema.SequenceEqual(Schema(Console105))?Console105:
                schema.SequenceEqual(Schema(PreviousSettings))?PreviousSettings:
                schema.SequenceEqual(Schema(LegacySettings))?LegacySettings:
                throw new InvalidDataException(T("Different U6 settings version.","Andere U6-Einstellungsversion."));
            Dictionary<string,string> values=[];
            foreach(var s in keys) {
                int i=reader.ReadByte();
                if(i<s.Values.Length)values.Add(s.Key,s.Values[i]);
                else if(i==255 && s.Key is "stream_budget" or "card_budget" &&
                    reader.ReadString() is string budget && Regex.IsMatch(budget,@"\A[1-9][0-9]{0,6}\z"))values.Add(s.Key,budget);
                else throw BadPreset();
            }
            string? tier=reader.ReadByte() switch {0=>null,1=>"essential",2=>"full",_=>throw BadPreset()};
            Dictionary<string,string>? bindings=null;
            if(values["profile"]=="custom") {
                bindings=[];
                foreach(var key in SharedBindings) {
                    int present=reader.ReadByte();
                    if(present==0)continue;
                    if(present!=1)throw BadPreset();
                    var value=reader.ReadString();
                    CheckBinding(value);
                    bindings.Add(key,value);
                }
            }
            if(buffer.Position!=buffer.Length || values["engine"]!="lmb063")throw BadPreset();
            return new(values,bindings,tier);
        } catch(Exception ex) when(ex is FormatException or IOException or ArgumentException) { throw BadPreset(); }
    }

    internal void InjectPreset(SharedPreset preset) {
        if(preset.Engine!="u6"){ApplyNative(preset);return;}
        Verify();
        var next=new Configuration(Root,InstallRoot);
        next.Load();
        Verify();
        // Apply the bundled base first, then carry each individual override verbatim.
        next["lmb_profile"]=preset.Values["lmb_profile"];
        foreach(var (key,value) in preset.Values)
            if(key!="graphics_preset" && (key!="texture_quality" || preset.Values.ContainsKey("desired_fps")))
                next.draft[key]=value;
        if(!preset.Values.ContainsKey("rr_reflections"))next.draft["rr_reflections"]="auto";
        if(!preset.Values.ContainsKey("rr_responsivity"))next.draft["rr_responsivity"]="off";
        if(!preset.Values.ContainsKey("rr_phase"))next.draft["rr_phase"]="off";
        if(!preset.Values.ContainsKey("internal_resolution"))next.draft["internal_resolution"]="default";
        next.NormalizeChoices();
        var old=Warmup.SelectedTier(LmbRoot);
        var previous=Runtime;
        if(External)Engines.Choose(EngineStore.Default);
        try {
            if(old!=preset.Tier) {
                Warmup.SaveTier(LmbRoot,preset.Tier);
                if(Warmup.SelectedTier(LmbRoot)!=preset.Tier)throw new IOException(T("Cannot save warmup mode.","Warmup-Modus konnte nicht gespeichert werden."));
            }
            next.SaveSettings(preset.Controls);
        } catch {
            if(old!=preset.Tier)Warmup.SaveTier(LmbRoot,old);
            if(previous is {Builtin:false})Engines.Choose(previous);
            throw;
        }
        Runtime=EngineStore.Default;
        Load();
    }
}
