using System.Buffers.Binary;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

sealed partial class NativeSettings
{
    sealed record Field(int Page,string Path,string Name,string Type,string Options,bool Experimental=false)
    {
        internal string Key=>"@"+Path;
        internal string Leaf=>Path[(Path.LastIndexOf('.')+1)..];
        internal string Group=>Path[..Path.LastIndexOf('.')];
        internal string[] Values=>Options.Split('|');
        internal Setting Row(string engine,bool fidelity) {
            var choices=Values;
            var section=Group switch{
                "graphics.game" or "ini"=>Experimental?"Experimental|Experimentell":"Game|Spiel",
                "menu"=>"F10 menu|F10-Menü", "env"=>Experimental?"Experimental|Experimentell":"Fidelity",
                "launch" or "meta"=>"Launch|Start",
                "controls"=>"Controls|Steuerung", "graphics"=>"Graphics|Grafik",
                "display"=>"Display|Anzeige", "ui"=>"Interface|Oberfläche", _=>"Add-ons"
            };
            var name=Name;
            if(!name.Contains('|') && Catalog.Keys.TryGetValue(Leaf,out var shared) && Leaf is not ("engine" or "profile" or "perf_overlay"))
                name=shared.NameText;
            var detail=fidelity?FidelityHelp(this):engine+" · "+Path;
            return new(Page,section,Experimental?Source.Extra:Source.Launcher,Key,name,detail,choices[0],choices);
        }
    }

    static readonly Field[] Lmb=Schema(false),Vodka=Schema(true);
    readonly bool vodka,fidelity;
    readonly string folder;
    readonly Field[] fields;
    readonly Dictionary<string,string> saved=[],draft=[];
    readonly string? missingGeneration;
    readonly Ini config;
    readonly Ini? game;
    JsonObject json=new();
    string? problem;
    internal readonly Setting[] All,Quick;

    internal NativeSettings(EngineStore store,EngineEntry entry) {
        vodka=entry.Kind=="vodka";fidelity=entry.Kind=="fidelity";
        folder=store.FolderOf(entry);
        fields=fidelity?FidelityFields:vodka?Vodka:Lmb;
        All=fields.Select(f=>f.Row(entry.Name,fidelity)).OrderBy(s=>s.Page).ThenBy(s=>fidelity && s.File==Source.Extra)
            .ThenBy(s=>s.SectionText).ToArray();
        string[] basic=fidelity
            ? ["menu.console","ini.resolution","ini.upscaler","ini.upscaler_mode","ini.frame_generator","ini.frame_generation","menu.perf_overlay"]
            : vodka
            ? ["launch.console","launch.resolution","ini.upscaler","ini.upscaler_mode","ini.frame_generator","ini.frame_generation","launch.perfOverlay"]
            : ["meta.profile","display.resolution","graphics.upscaler","graphics.upscaler_mode","graphics.frame_generator","graphics.frame_generation","ui.perf_overlay"];
        Quick=basic.Select(k=>All.Single(s=>s.Key=="@"+k)).ToArray();
        config=new(Path.Combine(folder,fidelity?"fidelity.ini":vodka?"launcher-config.json":"lmb.toml"));
        if(vodka || fidelity)game=new(Path.Combine(folder,"data","7952987A","settings.ini"));
        if(fidelity){
            menu=new(Path.Combine(folder,"data","7952987A","menu_style.ini"));
            options=new(Path.Combine(folder,"options.ini"));
            controls=new(ControlsFile());
        }
        var toml=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach(var file in Files)file.Read();
            if(vodka){
                if(config.Text.Trim().Length!=0)json=JsonNode.Parse(config.Text)?.AsObject()??throw new InvalidDataException("launcher-config.json");
                if(json["paths"] is not (null or JsonObject) || json["launch"] is not (null or JsonObject))throw new InvalidDataException("launcher-config.json");
            }else if(!fidelity){
                Toml(config.Text,toml,null);
                if(toml.GetValueOrDefault("meta.schema_version","1")!="1")throw new InvalidDataException("lmb.toml · schema");
            }
        } catch(Exception ex) when(ex is JsonException or IOException or InvalidOperationException or InvalidDataException or DecoderFallbackException or ArgumentException){
            problem=entry.Name+" · "+ex.Message;
        }
        foreach(var f in fields){
            var value=fidelity?ReadFidelity(f):vodka?(f.Group=="ini"?game!.Get(f.Leaf):json["launch"] is JsonObject launch?launch[f.Leaf]?.ToString():null):toml.GetValueOrDefault(f.Path);
            if(f.Type=="b")value=value?.ToLowerInvariant();
            if(f.Type is "n" or "?" && decimal.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var num))
                value=num.ToString("G29",CultureInfo.InvariantCulture);
            if(f.Path=="ui.perf_overlay")value=value switch {
                "full" or "detail" or "detailed" or "expanded"=>"medium","compact"=>"mini",_=>value
            };
            var choices=f.Values;
            if(value==null && f.Path is "graphics.frame_generation" or "ini.frame_generation")
                missingGeneration=f.Key;
            saved[f.Key]=draft[f.Key]=choices.FirstOrDefault(x=>string.Equals(x,value,StringComparison.OrdinalIgnoreCase))??value??choices[0];
        }
    }

    internal string this[string key] {
        get=>draft[key];
        set {
            if(value==draft[key])return;
            if(!All.Single(s=>s.Key==key).Values.Contains(value) && value!=saved[key])throw new ArgumentException(key);
            draft[key]=value;
            if(vodka || fidelity)return;
            if(key=="@meta.profile"){ Profile(value); return; }
            if(key is "@meta.console" or "@display.frame_rate" || key.StartsWith("@graphics.",StringComparison.Ordinal))
                draft["@meta.profile"]="custom";
            if(key=="@display.frame_pacing" && value=="auto_vrr"){
                draft["@display.vsync"]="false"; draft["@display.frame_rate"]="0";
            }
            if(key=="@display.vsync" && value=="true" || key=="@display.frame_rate" && value!="0")draft["@display.frame_pacing"]="manual";
        }
    }
    void Profile(string value) {
        if(value=="custom")return;
        foreach(var key in HighEnd.Keys.Concat(Ps5.Keys).Concat(["@graphics.game.sync_interval","@graphics.game.alpha_transmission"]))
            draft[key]="default";
        foreach(var key in new[]{"tree_tessellation_enabled","stream_budget","card_budget","rt_ultra","rt_gi_ultra","rr_mode",
            "rr_rt_blend","hair_tile_shadows","aniso_16","weather_fix","dlss_preset","vram_limit","frame_generator","low_memory"})
            draft["@graphics."+key]=All.First(s=>s.Key=="@graphics."+key).Initial;
        bool low=value=="low-end",small=low || value=="series-s";
        draft["@meta.console"]=small?"series-s":"series-x";
        draft["@display.frame_rate"]=low?"30":"0";
        if(low)draft["@display.frame_pacing"]="manual";
        draft["@graphics.upscaler"]=small || value=="series-x"?"dlss":"dlss-rr";
        draft["@graphics.upscaler_mode"]=low?"perf":value=="series-x"?"quality":"balanced";
        draft["@graphics.frame_generation"]=low?"off":"2x";
        draft["@graphics.reflex"]=small?"on":"boost";
        draft["@graphics.ui_half"]=low?"off":"default";
        if(value is "high-end" or "ps5-pro" or "auto")
            foreach(var pair in value=="high-end"?HighEnd:Ps5)draft[pair.Key]=pair.Value;
    }

    internal bool Changed(Setting s)=>draft[s.Key]!=saved[s.Key];
    internal int Count=>All.Count(Changed);
    internal void Undo(){foreach(var p in saved)draft[p.Key]=p.Value;}
    IEnumerable<Ini> Files=>new[]{game,menu,controls,options,config}.OfType<Ini>();
    internal void Verify(){
        if(problem!=null)throw new IOException(problem);
        foreach(var file in Files)file.Verify();
        if(fidelity && controls!.Path!=ControlsFile())throw new IOException("Fidelity · controls.ini · "+T("Please reload.","Bitte neu laden."));
    }

    // Only touch known scalar keys inside their own section. Preserve native bindings,
    // paths, comments, overrides and any newer settings verbatim.
    static string Toml(string text,Dictionary<string,string>? read,Dictionary<string,string?>? updates){
        string section="",nl=text.Contains("\r\n")?"\r\n":"\n";
        var lines=new List<string>();
        void Finish(){
            if(updates==null)return;
            foreach(var key in updates.Keys.Where(k=>k[..k.LastIndexOf('.')]==section).ToArray()){
                if(updates.Remove(key,out var v) && v!=null){
                    string leaf=key[(section.Length+1)..];
                    if(section=="controls.bindings")leaf=leaf switch{
                        "halftrigger"=>"HalfTrigger","walkrunsprint"=>"WalkRunSprint",_=>leaf.ToUpperInvariant()
                    };
                    lines.Add(leaf+" = "+v);
                }
            }
        }
        foreach(string line in text.Replace("\r\n","\n").TrimEnd('\n').Split('\n')){
            var trim=line.Trim();
            if(trim.StartsWith('[') && trim.IndexOf(']') is int end && end>0){
                Finish();section=trim[1..end].Trim().ToLowerInvariant();
            }else if(!trim.StartsWith('#') && !trim.StartsWith(';') && line.IndexOf('=') is int eq && eq>0){
                var key=section+"."+line[..eq].Trim().ToLowerInvariant();
                var raw=line[(eq+1)..].Trim();
                int comment=-1; char quote='\0';
                for(int i=0;i<raw.Length;i++){
                    if(quote=='"' && raw[i]=='\\'){i++;continue;}
                    if(quote!='\0'){if(quote==raw[i])quote='\0';continue;}
                    if(raw[i] is '"' or '\'')quote=raw[i];
                    if(raw[i]=='#'){comment=i;break;}
                }
                if(read!=null)read[key]=(comment<0?raw:raw[..comment]).Trim().Trim('"','\'');
                if(updates!=null && updates.Remove(key,out var v)){
                    if(v!=null)lines.Add(line[..(eq+1)]+" "+v+(comment<0?"":" "+raw[comment..]));
                    continue;
                }
            }
            lines.Add(line);
        }
        Finish();
        if(updates!=null)foreach(var name in updates.Where(p=>p.Value!=null).Select(p=>p.Key[..p.Key.LastIndexOf('.')]).Distinct().ToArray()){
            section=name;lines.Add("["+name+"]");Finish();
        }
        return string.Join(nl,lines)+nl;
    }
    static string Quoted(string s)=>"\""+s.Replace("\\","\\\\").Replace("\"","\\\"")+"\"";
    internal void Save(string gameDir,bool replace=false,Ini? language=null) {
        Verify();
        foreach(var file in Files)file.Read();
        // An external launcher may discard inherited LARP_* flags. Materialize
        // an implicit Off, without replacing an engine's distinct Default choice.
        var pending=fields.Where(f=>replace || saved[f.Key]!=draft[f.Key] ||
            (f.Key==missingGeneration && draft[f.Key]=="off")).ToArray();
        if(fidelity){
            foreach(var f in pending)WriteFidelity(f,draft[f.Key]);
        }else if(vodka){
            var next=json.DeepClone().AsObject();
            var paths=(next["paths"]??=new JsonObject()).AsObject();
            paths["gameDir"]=gameDir;paths["larpExe"]=Path.Combine(folder,"vodka.exe");
            paths["dataDir"]=Path.Combine(folder,"data");paths["cacheDir"]=Path.Combine(folder,"cache");
            if(Directory.Exists(Path.Combine(folder,"shader-replace")))paths["shaderReplace"]=Path.Combine(folder,"shader-replace");
            var launch=(next["launch"]??=new JsonObject()).AsObject();
            foreach(var f in pending){
                var v=draft[f.Key];
                if(f.Group=="ini"){
                    if(v=="default")game!.RemoveKeys([f.Leaf]);
                    else game!.Set(f.Leaf,v,f.Experimental?"untested":"picture");
                }else launch[f.Leaf]=f.Type=="s"?JsonValue.Create(v):v=="auto"?null:JsonNode.Parse(v);
            }
            config.ReplaceText(next.ToJsonString(new JsonSerializerOptions{WriteIndented=true})+"\n");
        }else{
            var updates=new Dictionary<string,string?>{
                ["meta.schema_version"]="1",["meta.game_dir"]=Quoted(gameDir),["meta.setup_done"]="true"
            };
            foreach(var f in pending){
                var v=draft[f.Key];
                updates[f.Path]=f.Group=="graphics.game" && v=="default"?null:f.Type=="s"?Quoted(v):v;
            }
            if(draft["@controls.preset"]!=saved["@controls.preset"]){
                // Only replace the bindings owned by these two templates.
                var layout=draft["@controls.preset"];
                updates["controls.bindings.y"]=layout=="default"?null:Quoted("F");
                updates["controls.bindings.x"]=layout switch {"vodka"=>Quoted("E"),"classic"=>Quoted("R"),_=>null};
                updates["controls.bindings.halftrigger"]=layout=="vodka"?Quoted("LeftAlt"):null;
                updates["controls.bindings.walkrunsprint"]=layout=="vodka"?Quoted("LeftShift"):null;
            }
            config.ReplaceText(Toml(config.Text,null,updates));
        }
        var done=new Stack<Ini>();
        var id=Guid.NewGuid().ToString("N");
        try{
            foreach(var file in Files)if(file.Content!=file.Text){
                file.Commit(id);done.Push(file);
            }
            language?.Commit(id);
        }catch{foreach(var file in done)file.Rollback(id);throw;}
    }

    static byte[] Fingerprint(Field[] fields)=>SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',fields.Select(f=>f.Key+":"+f.Type+":"+f.Options))))[..8];
    static InvalidDataException Invalid()=>new(T("Invalid or incompatible engine preset.","Ungültiges oder inkompatibles Engine-Preset."));
    internal string Copy(){
        Verify();
        var bytes=new byte[16+2*fields.Length];
        Fingerprint(fields).CopyTo(bytes,0);
        for(int i=0;i<fields.Length;i++){
            int index=Array.IndexOf(fields[i].Values,draft[fields[i].Key]);
            if(index<0)throw new InvalidDataException(fields[i].Path+T(" has a custom value. Select a listed value to share."," hat einen Sonderwert. Zum Teilen einen Listenwert wählen."));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8+2*i),checked((ushort)index));
        }
        SHA256.HashData(bytes.AsSpan(0,bytes.Length-8))[..8].CopyTo(bytes,bytes.Length-8);
        return (fidelity?"FIDELITY-P1-":vodka?"VODKA-P1-":"LMB-P1-")+Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    }
    internal static Configuration.SharedPreset Decode(string text){
        bool vodka=text.StartsWith("VODKA-P1-",StringComparison.Ordinal);
        bool fidelity=text.StartsWith("FIDELITY-P1-",StringComparison.Ordinal);
        var fields=fidelity?FidelityFields:vodka?Vodka:Lmb;
        var body=text[(fidelity?"FIDELITY-P1-".Length:vodka?9:7)..];
        if(!Regex.IsMatch(body,@"\A[A-Za-z0-9_-]+\z"))throw Invalid();
        byte[] bytes;
        try{bytes=Convert.FromBase64String(body.Replace('-','+').Replace('_','/').PadRight((body.Length+3)/4*4,'='));}
        catch(FormatException){throw Invalid();}
        if(bytes.Length!=16+2*fields.Length || !bytes[..8].SequenceEqual(Fingerprint(fields)) ||
            !bytes[^8..].SequenceEqual(SHA256.HashData(bytes.AsSpan(0,bytes.Length-8))[..8]))throw Invalid();
        Dictionary<string,string> values=[];
        for(int i=0;i<fields.Length;i++){
            int index=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8+2*i));
            var choices=fields[i].Values;
            if(index>=choices.Length)throw Invalid();
            values.Add(fields[i].Key,choices[index]);
        }
        return new(values,null,null,fidelity?"fidelity":vodka?"vodka":"lmb");
    }
    internal void Import(Dictionary<string,string> values,string gameDir){
        if(fields.Length!=values.Count || fields.Any(f=>!values.TryGetValue(f.Key,out var value) || !f.Values.Contains(value)))throw Invalid();
        foreach(var pair in values)draft[pair.Key]=pair.Value;
        Save(gameDir,true);
    }
}

sealed partial class Configuration
{
    readonly Dictionary<string,NativeSettings> native=[];
    internal NativeSettings? Native {
        get{
            if(Runtime is not {Builtin:false} e)return null;
            if(native.TryGetValue(e.Id,out var cached))return cached;
            if(e.Kind=="lmb" && !Engines.LauncherStarts(e) && File.Exists(Engines.Exe(e)))return null;
            return native[e.Id]=new(Engines,e);
        }
    }
    internal void InvalidateEngine(EngineEntry e)=>native.Remove(e.Id);
    internal void ReloadAfterInstall(EngineEntry e){
        if(!native.Remove(e.Id,out var prior) || e.Kind!="fidelity" || prior.Count==0)return;
        // Keep choices made while the card still showed Install.
        var current=new NativeSettings(Engines,e);
        foreach(var setting in prior.All.Where(prior.Changed))current[setting.Key]=prior[setting.Key];
        native[e.Id]=current;
    }
    internal IEnumerable<Setting> VisibleSettings=>Native is {} model
        ? model.All.Append(Catalog.Keys["launcher_language"])
        : External?Catalog.All.Where(s=>s.Key=="launcher_language" || s.Key.StartsWith("lmb_official_")):Catalog.All;
#if !OFFLINE
    void SaveNative(bool launching){
        var e=Runtime!;
        const string key="launcher_language";
        Ini? language=null;
        if(Changed(Catalog.Keys[key])){
            language=files[Source.Launcher];
            language.Verify();
            language.Read();
            language.Set(key,draft[key]);
        }
        if(language!=null && !launching && Native!.Count==0){
            // Language is launcher-local even when the selected engine is not installed yet.
            language.Commit(Guid.NewGuid().ToString("N"));
        }else{
            if(!Engines.IsInstalled(e) || Engines.Missing(e)!=null || Engines.Running(e))throw new IOException(e.Name+T(" must be installed and closed."," muss installiert und geschlossen sein."));
            Native!.Save(GameFolder,language:language);
            InvalidateEngine(e);
        }
        if(language!=null){
            files[Source.Launcher]=new Ini(language.Path);
            files[Source.Launcher].Read();
            saved[key]=draft[key];
        }
    }
    void ApplyNative(SharedPreset preset){
        var e=EngineStore.Find(preset.Engine);
        if(e==null || e.Builtin || !Engines.IsInstalled(e) || Engines.Missing(e)!=null || Engines.Running(e) || e.Kind=="lmb" && !Engines.LauncherStarts(e))
            throw new IOException(preset.Engine.ToUpperInvariant()+T(" requires a current installation with its launcher closed."," benötigt eine aktuelle Installation mit geschlossenem Launcher."));
        if(native.TryGetValue(e.Id,out var existing))existing.Verify();
        var target=new NativeSettings(Engines,e);
        var previous=Engines.Chosen;
        Engines.Choose(e);
        try{ target.Import(preset.Values,GameFolder); }
        catch{Engines.Choose(previous);throw;}
        InvalidateEngine(e);Runtime=e;
    }
#else
    void SaveNative(bool launching)=>throw new InvalidOperationException();
    void ApplyNative(SharedPreset preset)=>throw new InvalidDataException(T(
        "The offline edition supports Ultimate 6 presets only.","Die Offline-Version unterstützt nur Ultimate 6-Presets."));
#endif

}
