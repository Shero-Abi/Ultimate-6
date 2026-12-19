#if DEBUG
using System.IO;
using System.Text;
using System.Security.Cryptography;

namespace Coast;

public partial class Shell
{
    sealed class FidelityFiles(string archives):ModSource(Path.Combine(archives,"cache"))
    {
        internal bool Corrupt;
        internal override Task DownloadFile(Uri uri,string path,long limit,IProgress<(long Done,long Total)>? progress,CancellationToken cancel,bool runtime=false){
            Check(FidelityRelease.IsArchive(uri),"Unknown URL");
            bool patch=uri.AbsoluteUri==FidelityRelease.Update.Url;
            File.Copy(Path.Combine(archives,patch?"fid.zip":"base.zip"),path);
            Check(new FileInfo(path).Length==limit,"Archive size");
            if(patch && Corrupt){
                using var output=File.OpenWrite(path);
                output.WriteByte(0);
            }
            return Task.CompletedTask;
        }
    }

    // Exercise both real archives under a new scratch root. No title or runtime is launched.
    internal static int VerifyFidelity(string? archives,string installDir,string output){
        if(Directory.Exists(output))throw new IOException("Please use a new directory");
        Directory.CreateDirectory(output);
        bool live=archives==null;
        if(archives==null){
            archives=output;
            var client=new ModSource(output);
            foreach(var asset in new[]{FidelityRelease.Base,FidelityRelease.Update}){
                string path=Path.Combine(output,asset==FidelityRelease.Base?"base.zip":"fid.zip");
                Task.Run(()=>client.DownloadFile(new(asset.Url),path,asset.Size,null,CancellationToken.None)).GetAwaiter().GetResult();
            }
        }
        string root=Path.Combine(output,"Ultimate 6"),game=Path.Combine(output,"Game Files");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game,GameLibrary.TitleFile),"fixture");
        File.WriteAllText(Path.Combine(root,"game-dir.txt"),game);
        File.WriteAllText(Path.Combine(root,"options.ini"),"frame_rate = 30\n");
        var c=new Configuration(root,installDir);
        c.Load();
        var store=c.Engines;
        var fid=EngineStore.Find("fidelity")!;
        var source=new FidelityFiles(archives);
        var origin=new Uri(FidelityRelease.Update.Url);
        Check(FidelityRelease.AllowedHop(origin,new("https://lucia.st/a")) &&
            !FidelityRelease.AllowedHop(origin,new("http://lucia.st/a")) &&
            !FidelityRelease.AllowedHop(origin,new("https://lucia.st.invalid/a")) &&
            !FidelityRelease.AllowedHop(new(FidelityRelease.Base.Url),new("https://lucia.st/a")),"Download hosts");
        void Install()=>Task.Run(()=>store.Install(fid,FidelityRelease.Info,source,null,CancellationToken.None)).GetAwaiter().GetResult();

        c.Runtime=fid;
        var defaults=c.CopyPreset();
        var empty=Configuration.ReadPreset(defaults);
        try{c.InjectPreset(empty);throw new Exception("Missing engine accepted");}catch(IOException){}
        c["@ini.upscaler"]="dlss";
        Install();
        c.ReloadAfterInstall(fid);
        Check(c["@ini.upscaler"]=="dlss" && c.Count==1,"Quick start draft kept after installation");
        c.Native!.Undo();
        string folder=store.FolderOf(fid);
        Check(store.IsInstalled(fid) && store.Missing(fid)==null && store.Chosen.Builtin &&
            store.Record(fid)?.Size==FidelityRelease.Size &&
            Directory.EnumerateFiles(Path.Combine(folder,"bin","shader-replace"),"*",SearchOption.AllDirectories).Count()==243,
            "Install combines verified packages without changing the active engine");
        string exe=store.Exe(fid);
        Check(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(exe)))==FidelityRelease.ExeHash,"Wrong binary");
        Check(c.PlayPlan().Environment["LARP_FRAME_RATE"]=="60","Base defaults");
        string data=Path.Combine(folder,"data","7952987A");
        Directory.CreateDirectory(data);
        string file=Path.Combine(data,"settings.ini"),menu=Path.Combine(data,"menu_style.ini");
        string controls=Path.Combine(folder,"bin","controls.ini");
        File.WriteAllText(file,"[picture]\r\nframe_rate = 40\r\nresolution = default ; screen\r\n[untested]\r\nlod_scale = 1.5\r\nextra_local = 27\r\n",Encoding.Unicode);
        File.WriteAllText(menu,"perf_overlay = mini\npanel_corner = bottom-left\n");
        File.WriteAllText(controls,"sensitivity = 1.00\njump = X\n");
        File.WriteAllText(Path.Combine(folder,"fidelity.ini"),"[env]\nLARP_DATA_DIR = unrelated\n");
        c.InvalidateEngine(fid);
        Check(c["@ini.frame_rate"]=="40" && c["@menu.perf_overlay"]=="mini" && c["@ini.object_detail_distance"]=="1.5" &&
            c["@controls.sensitivity"]=="1","Native read and aliases");
        var fields=c.Native!.All;
        Check(fields.Length==142 && fields.All(s=>s.Key!="@ini.grass_lod"),"Fidelity field count");
        foreach(var s in fields)c[s.Key]=s.Values[^1];
        c["@ini.frame_generator"]="mvfg";c["@menu.fg_backend"]="ngx";c["@ini.frame_generation"]="2x";
        c["@ini.upscaler"]="dlss";c["@env.rt_positions_mb"]="auto";c["@env.rr"]="on";c["@launch.intro"]="off";
        c["@ini.resolution"]="2560x1440";c["@ini.frame_rate"]="60";c["@menu.stream_budget"]="6000";
        string code=c.CopyPreset();
        Check(code.StartsWith("FIDELITY-P1-") && Configuration.ReadPreset(code).Engine=="fidelity","Fidelity P1");
        foreach(string bad in new[]{code.Replace("FIDELITY-","VODKA-"),code[..^3],code[..30]+"!"+code[31..]}){
            try{Configuration.ReadPreset(bad);throw new Exception("Invalid preset");}catch(InvalidDataException){}
        }
        c.Runtime=EngineStore.Default;
        c.InjectPreset(Configuration.ReadPreset(code));
        Check(c.Runtime?.Id==fid.Id && store.Chosen.Id==fid.Id && c.CopyPreset()==code,"All settings survive engine switch and reload");
        var plan=c.PlayPlan();
        Check(plan.FileName==exe && plan.WorkingDirectory==folder && plan.ArgumentList.SequenceEqual(new[]{"run",c.Game,"--execute","--","-skipToIIS"}) &&
            plan.Environment["LARP_RR"]=="on" && plan.Environment["LARP_RT_POSITIONS_MB"]=="2048" &&
            plan.Environment["LARP_DATA_DIR"]==Path.Combine(folder,"data") &&
            plan.Environment["LARP_PIPELINE_CACHE_DIR"]==Path.Combine(folder,"cache","pipelines") &&
            !plan.Environment.Keys.Any(k=>new[]{"U6_","LMB_","VODKA_","SIXM_"}.Any(k.StartsWith)),"Direct isolated launch");
        Check(File.ReadAllText(file).Contains("resolution = 2560x1440 ; screen") && File.ReadAllText(file).Contains("extra_local = 27") &&
            File.ReadAllText(menu).Contains("stream_budget = 6000") && File.ReadAllText(controls).Contains("jump = X") &&
            File.ReadAllText(c.At("options.ini"))=="frame_rate = 30\n","Native files, local bindings and U6 untouched");
        if(File.Exists(Path.Combine(folder,"bin","streamline","sl.interposer.dll"))){
            c["@ini.frame_generator"]="skodar";
            Check(c.Plan().Environment["LARP_STREAMLINE_DIR"]==Path.Combine(folder,"bin","streamline"),"Skodar");
            c.Native!.Undo();
        }
        _=c.CopyPreset();
        File.AppendAllText(menu,"panel_scale = 80\n");
        try{c.Save();throw new Exception("External F10 change missed");}catch(IOException){}
        c.InvalidateEngine(fid);
        Check(c["@menu.panel_scale"]=="80","F10 change visible");
        source.Corrupt=true;
        try{Install();throw new Exception("Corrupt zip accepted");}catch(ModException ex) when(ex.Message.Contains(FidelityRelease.Update.Name)){}
        Check(store.IsInstalled(fid) && File.ReadAllText(controls).Contains("jump = X") &&
            !Directory.EnumerateDirectories(store.Dir,".u6-install-*").Any(),"Failed update leaves engine intact");
        source.Corrupt=false;
        Install();
        c.InvalidateEngine(fid);
        Check(c["@menu.panel_scale"]=="80" && File.ReadAllText(controls).Contains("jump = X"),"Update preserved native settings");
        c.InjectPreset(empty);
        Check(c.CopyPreset()==defaults && c["@menu.stream_budget"]=="default" &&
            c["@ini.bvh_quality"]=="default" && c["@menu.perf_overlay"]=="0","Restore defaults");
        File.Delete(Path.Combine(folder,"bin","dlss","nvngx_dlss.dll"));
        Check(!store.IsInstalled(fid) && store.Missing(fid)!=null,"Incomplete installation offers repair");
        Check(store.Remove(fid)!=null && !Directory.Exists(folder) && store.Chosen.Builtin,"Remove keeps saves and restores U6");
        File.WriteAllText(Path.Combine(output,"passed.txt"),"Fidelity v1.2.0 + LarpCity 1.3.0 · 142 fields · "+
            (live?"live download":"offline")+" · no game");
        return 0;
    }
}
#endif
