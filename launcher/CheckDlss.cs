#if DEBUG && !OFFLINE
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace Coast;

public partial class Shell
{
    // Pure plans use synthetic adapters. CheckU6 runs the pinned PowerShell plan, never the game.
    internal static int VerifyDlss(string engine,string packages,string output) {
        if(Directory.Exists(output))throw new IOException("Fresh output required");
        Directory.CreateDirectory(output);
        var c=new Configuration(Path.Combine(output,"library"));
        Directory.CreateDirectory(c.At("data","7952987A"));
        File.WriteAllText(c.At("launcher.ini"),"engine = lmb063\n");
        File.WriteAllText(c.At("game-dir.txt"),c.Root);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        File.WriteAllText(c.At("data","7952987A","settings.ini"),"[picture]\nupscaler = dlss-rr\nframe_generation = 2x\nrr_preset = e\n");
        var slot=c.At("engines",Configuration.BuiltinFolder);
        Directory.CreateDirectory(slot);
        DlssProvider.CopyEngine(engine,slot);
        var sh=new Shell(c);
        var original=c.PlayPlan();
        var warmup=c.WarmupPlan("probe").Settings;
        Check(c.CurrentBeta==null && !original.Environment.ContainsKey("U6_BETA_F5"),"clean start");
        c["launcher_language"]="de";
        sh.Refresh();
        sh.OpenCategory(0);
        int master=sh.rows.FindIndex(r=>r.Setting.Key==DlssBeta.Master);
        Check(master>=0 && sh.BetaTab.Visibility==Visibility.Collapsed,"switch before activation");
        sh.Select(master);
        sh.Choose(Array.FindIndex(sh.rows[master].Options,o=>o.Value=="on"));
        Check(c.BetaEnabled && sh.page==DlssBeta.Page && sh.rows.Count==DlssBeta.Fields.Length+1,"open tab");
        sh.Render(Path.Combine(output,"de.png"),1440,900);
        Check(Loc.German && sh.rows[0].Name.Text.StartsWith("GPU-Optimierung") &&
            sh.HintScroll.Visibility==Visibility.Collapsed,"localized split view");
        Check(sh.InfoPanel.Visibility==Visibility.Visible && sh.InfoBody.Children.Count>=6,"right hand help");
        for(int i=0;i<sh.rows.Count;i++){
            sh.Select(i);
            Check(sh.BetaHelp(sh.rows[i].Setting).Length>=25 && sh.InfoBody.Children.Count>=6,"description "+i);
        }
        foreach(var size in new[]{(580,420),(800,600),(960,540),(1280,720),(1920,1080)}){
            sh.Fit(size.Item1,size.Item2);
            Check(sh.InfoPanel.Visibility==Visibility.Visible && sh.InfoPanel.ActualWidth>225,"right hand panel "+size);
        }
        c.Save(true);
        var saved=new Configuration(c.Root);
        saved.Load();
        Check(saved.BetaEnabled && saved["rr_preset"]=="e","persist and preserve");
        static DlssBeta.Gpu Card(int series,string driver="616.56")=>DlssBeta.Detect([
            new Hardware.Adapter("NVIDIA GeForce RTX "+series+"80 Ti",0x10de,11L<<30,driver+" (32.0.16.1656)")]);
        Check(!DlssBeta.Detect([]).Supported && !DlssBeta.Detect([
            new Hardware.Adapter("RTX A5000",0x10de,0,null)]).Supported,"unknown GPU");
        var mobile=new Hardware.Adapter("NVIDIA GeForce RTX 2050 Laptop GPU",0x10de,4L<<30,"616.56");
        Check(DlssBeta.Detect([new Hardware.Adapter("NVIDIA GeForce RTX 5090D",0x10de,32L<<30,"1000.12")])
            is {Series:50,Driver:100012},"suffix and driver version");
        Check(DlssBeta.Detect([new Hardware.Adapter("Intel Graphics",0x8086,0,null),mobile]).Series==30 &&
            !DlssBeta.Detect([mobile,mobile]).Supported,"hybrid laptop and ambiguous device");
        foreach(int s in new[]{20,30,40,50}){
            var auto=c.BetaPlan(Card(s))!;
            var clean=c.PlayPlan();
            auto.Apply(clean);
            Check(auto.Problem==null && auto.Card.Series==s && auto.KeepGeneration && !auto.Staged &&
                clean.Environment.OrderBy(x=>x.Key).SequenceEqual(original.Environment.OrderBy(x=>x.Key)),"keep U6 "+s);
            c["dlss5_nr"]="on";
            var neural=c.BetaPlan(Card(s))!;
            Check(neural.Problem==null && neural.Generator==(s<40?"mvfg":"dlss") && neural.F5 && !neural.Sm86,"automatic "+s);
            c["dlss5_nr"]="off";
        }
        c["frame_generation"]="4x";
        c["frame_generator"]="u6-hybrid";
        foreach(int s in new[]{20,30,40,50}){
            var inherited=c.BetaPlan(Card(s))!;
            var keep=c.PlayPlan();
            inherited.Apply(keep);
            Check(inherited.KeepGeneration && inherited.Factor==4 && inherited.Generator=="u6-hybrid" &&
                keep.Environment["U6_PLAN_LARP_FG_PACE_MADE"]=="1","keep U6 hybrid "+s);
        }
        c["frame_generator"]="default";
        c["frame_generation"]="2x";
        c["dlss5_auto"]="off";
        c["dlss5_fg"]="dlss";
        c["frame_generation"]="6x";
        Check(c.BetaPlan(Card(40))!.Problem!=null && c.BetaPlan(Card(50))!.Factor==6,"native FG limits");
        var blackwell=new ProcessStartInfo();
        c.BetaPlan(Card(50))!.Apply(blackwell);
        Check(blackwell.Environment["U6_PLAN_LARP_FG_BACKEND"]=="streamline" &&
              blackwell.Environment["U6_PLAN_LARP_FRAME_GENERATION"]=="6x" && !blackwell.Environment.ContainsKey("U6_BETA_F5"),
              "RTX 50 native NVIDIA generation without community modules");
        c["frame_generation"]="2x";
        c["dlss5_rr"]="optimized";
        c["dlss5_int8"]="precision";
        var rr=c.BetaPlan(Card(20))!;
        Check(rr.Problem==null && rr.Sm86 && !rr.F5 && rr.Rr,"optimized RR");
        var plan=c.PlayPlan();
        rr.Apply(plan);
        Check(plan.Environment["U6_PLAN_LARP_DLSS_RR_PRESET"]=="f" && c["rr_preset"]=="e","RR preset override");
        if(c.CurrentBeta is {Acceleration:"precision",Problem:null})
            Check(c.WarmupPlan("probe").Plan.Environment["U6_PLAN_LARP_DLSS_RR_PRESET"]=="f" &&
                  c.WarmupPlan("probe").Settings==warmup,"warmup uses F without invalidating the cache");
        Check(plan.Environment["U6_PLAN_LARP_RR_FULL_RES"]==original.Environment["U6_PLAN_LARP_RR_FULL_RES"],"preserve U6 reflection grid");
        c["dlss5_nr"]="int8";
        Check(c.BetaPlan(Card(20))!.Problem!=null,"two SR owners rejected");
        c["dlss5_rr"]="u6";
        c["dlss5_int8"]="auto";
        Check(c.BetaPlan(Card(20,"580.11"))!.Problem!=null,"unsupported driver");
        sh.RedrawHere();
        sh.Select(sh.rows.FindIndex(r=>r.Setting.Key=="dlss5_nr"));
        sh.Render(Path.Combine(output,"compact.png"),800,600);
        sh.Render(Path.Combine(output,"nr.png"),1280,720);
        foreach(var (code,title,apply,help) in new[]{
            ("es","Inicio rápido","Aplicar","F5 ajusta"),
            ("fr","Démarrage rapide","Appliquer","F5 ajuste")}){
            c["launcher_language"]=code;
            sh.Refresh();
            sh.OpenCategory(DlssBeta.Page);
            sh.Select(sh.rows.FindIndex(r=>r.Setting.Key=="dlss5_nr"));
            Check(Loc.ActiveLocale==code && (string)sh.Simple.Content==title && (string)sh.SaveButton.Content==apply &&
                sh.BetaHelp(sh.rows[sh.selected].Setting).StartsWith(help) && c["language"]=="en","independent locale "+code);
            sh.Render(Path.Combine(output,code+".png"),1280,720);
            sh.Render(Path.Combine(output,code+"-compact.png"),800,600);
            sh.OpenCategory(Gear);
            sh.Render(Path.Combine(output,code+"-system.png"),1280,720);
            c.Save();
            var reload=new Configuration(c.Root);
            reload.Load();
            Check(reload["launcher_language"]==code && reload["language"]=="en","locale persisted "+code);
        }
        c["launcher_language"]="en";
        sh.Refresh();
        sh.OpenCategory(DlssBeta.Page);
        sh.Render(Path.Combine(output,"en.png"),1600,900);
        var joint=c.BetaPlan(Card(20))!;
        Check(joint.Sm86 && joint.F5 && joint.Problem==null,"F5 NR and SM86 FG");
        Check(c.WarmupPlan("probe").Settings==warmup && !c.WarmupPlan("probe").Plan.Environment.ContainsKey("U6_BETA_F5"),
            "runtime-only beta does not invalidate warmup");
        string invalid=Path.Combine(output,"invalid");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid,DlssProvider.F5.Name),"tampered");
        try {DlssProvider.Check(invalid,joint);throw new Exception("accepted tampered inputs");}
        catch(InvalidDataException){}
        try {DlssProvider.CopyEngine(invalid,invalid);throw new Exception("accepted missing manifest");}
        catch(FileNotFoundException){}
        DlssProvider.Import(packages,c.BetaFolder,joint);
        DlssProvider.Check(c.BetaFolder,joint);
        File.WriteAllText(Path.Combine(slot,"bin","extra.asi"),"fixture");
        // Inspect only the launch fields we own after the real PowerShell script has applied
        // the ini, profile and U6_PLAN overrides. -CheckU6 prevents any game process.
        string probe=Path.Combine(output,"effective.ps1");
        File.WriteAllText(probe,"""
            param([string]$Launch)
            $ErrorActionPreference='Stop'
            & $Launch -DataRoot $env:U6_TEST_LIBRARY -NoAutoPreset -CheckU6
            if ($LASTEXITCODE -ne 0) { exit 7 }
            Write-Output "Effective=$env:LARP_FRAME_GENERATION|$env:LARP_FRAME_GENERATOR|$env:LARP_FG_BACKEND|$env:LARP_MFG_UNLOCKER|$env:LARP_XESS_FG|$env:LARP_U6_AUTO_FSR|$env:LARP_U6_FG_FALLBACK|$env:LARP_NO_MODS|$env:LARP_STREAMLINE_VERIFY|$env:LARP_UPSCALER|$env:U6_BETA_F5|$env:LARP_DLSS_RR_PRESET"
            """);
        void CheckPlan(ProcessStartInfo info,string name,string expected){
            int script=info.ArgumentList.IndexOf("-File")+1;
            string launch=info.ArgumentList[script];
            info.ArgumentList[script]=probe;
            while(info.ArgumentList.Count>script+1)info.ArgumentList.RemoveAt(script+1);
            info.ArgumentList.Add(launch);
            info.Environment["U6_TEST_LIBRARY"]=c.Root;
            using var proc=Process.Start(info)!;
            var log=proc.StandardOutput.ReadToEndAsync();
            var err=proc.StandardError.ReadToEndAsync();
            proc.WaitForExit();
            File.WriteAllText(Path.Combine(output,name+".log"),log.Result+err.Result);
            Check(proc.ExitCode==0 && log.Result.Contains("U6 check OK") && log.Result.Contains("Effective="+expected),"effective "+name);
        }
        CheckPlan(plan,"rr-plan","2x|dlss|native|0|off|0|0|1|1|");
        Check(File.ReadAllText(Path.Combine(output,"rr-plan.log")).Contains("|sm86|f"),"effective RR F only for the process");
        string stage;
        var start=c.PlayPlan();
        joint.Apply(start);
        start.ArgumentList.Add("-CheckU6");
        var stagingTimer=Stopwatch.StartNew();
        using(var session=DlssSession.Prepare(start,c.BetaFolder,joint)){
            stagingTimer.Stop();
            stage=start.WorkingDirectory;
            Check(stage!=slot && !File.Exists(Path.Combine(stage,"bin","extra.asi")),"private copy");
            string f5=File.ReadAllText(Path.Combine(stage,"bin","OptiScaler.ini"));
            Check(f5.Contains("External=true") && f5.Contains("KernelSet=INT8 (RTX 20)") && f5.Contains("LogToFile=true") &&
                File.Exists(Path.Combine(stage,"bin","OptiScaler","plugins","U6-SM86.asi")),"joint stage");
            Check(File.ReadAllText(Path.Combine(stage,"bin","OptiScaler","plugins","dlssg_sm86.ini")).Contains("SpoofArchToGame=0") &&
                Directory.Exists(Path.Combine(stage,"bin","OptiScaler","plugins","dlssg_sm86","runtime")),"plugin-relative files");
            CheckPlan(start,"check","2x|dlss|native|0|off|0|0|1|1|dlss-rr|nr|");
            try{using var collision=DlssSession.Prepare(c.PlayPlan(),c.BetaFolder,joint);throw new Exception("session replaced");}
            catch(IOException){}
            File.WriteAllText(Path.Combine(stage,"logs","play.log"),"fixture");
        }
        Check(!Directory.Exists(stage) && !File.Exists(Path.Combine(slot,"bin","dxgi.dll")),"cleanup");
        Check(Directory.EnumerateFiles(Path.Combine(slot,"logs"),"play.log",SearchOption.AllDirectories)
            .Any(path=>File.ReadAllText(path)=="fixture"),"session log retained");
        // Simulate process loss without terminating any process. Move the owned tree out
        // of sight until the lease closes, then test an impostor followed by the original.
        string retained=stage+".held";
        using(var lease=DlssSession.Prepare(c.PlayPlan(),c.BetaFolder,joint)){
            Directory.Move(stage,retained);
        }
        Directory.CreateDirectory(stage);
        File.Copy(Path.Combine(retained,".u6-session"),Path.Combine(stage,".u6-session"));
        File.WriteAllText(Path.Combine(stage,"keep.txt"),"foreign");
        void MustRetain(){
            try{using var collision=DlssSession.Prepare(c.PlayPlan(),c.BetaFolder,joint);throw new Exception("unexpected recovery");}
            catch(IOException){}
        }
        MustRetain();
        Check(File.ReadAllText(Path.Combine(stage,"keep.txt"))=="foreign","copied marker grants no ownership");
        Directory.Move(stage,Path.Combine(output,"foreign"));
        Directory.Move(retained,stage);
        File.WriteAllText(Path.Combine(stage,"keep.txt"),"owned");
        using(var busy=File.OpenRead(Path.Combine(stage,"bin","u6.exe")))MustRetain();
        Check(File.Exists(Path.Combine(stage,"keep.txt")),"locked image retained");
        using(var recovered=DlssSession.Prepare(c.PlayPlan(),c.BetaFolder,joint)){
            string archive=Directory.EnumerateDirectories(c.BetaFolder,"*.recovered-*").Single();
            Check(File.ReadAllText(Path.Combine(archive,"keep.txt"))=="owned" &&
                !File.Exists(Path.Combine(stage,"keep.txt")),"archive without reusing stale files");
        }
        sh.OpenCategory(DlssBeta.Page);
        Check(sh.hasRecoveredSession,"archived session visible in the beta tab");
        void VerifyFiles(DlssBeta.Plan request,string name,params string[] files){
            var dest=Directory.CreateDirectory(Path.Combine(output,name)).FullName;
            DlssProvider.Install(packages,dest,request);
            foreach(string relative in files)Check(File.Exists(Path.Combine(dest,relative)),name+" · "+relative);
        }
        VerifyFiles(rr,"sm86","dxgi.dll",@"OptiScaler\plugins\U6-SM86.asi",@"OptiScaler\plugins\dlssg_sm86.ini");
        Check(!File.Exists(Path.Combine(output,"sm86","winmm.dll")) && plan.Environment["U6_BETA_F5"]=="sm86","no ungated proxy");
        VerifyFiles(c.BetaPlan(Card(30))!,"ampere",@"OptiScaler\nvfp4\int8\int8_set1.bin",
            @"OptiScaler\nr_kernels\INT8 (RTX 30+)\set.txt",@"OptiScaler\nr_kernels\INT8 (RTX 30+)\nr_engine.dll",
            @"OptiScaler\nr_kernels\INT8 (RTX 30+)\fixes\i8_fused_256_ds_wait.sm86.cubin");
        Check(!File.Exists(Path.Combine(output,"ampere","OptiScaler","nvfp4","int8","int8_set2.bin")),"unused weights stay packed");
        c["dlss5_nr"]="on";
        VerifyFiles(c.BetaPlan(Card(50))!,"blackwell","nvngx_dlssnr.dll","dxgi.dll");
        c["dlss5_nr"]="off";
        c["dlss5_fg"]="f5low";
        var low=c.BetaPlan(Card(20))!;
        var external=c.PlayPlan();
        low.Apply(external);
        Check(external.Environment["U6_PLAN_LARP_FRAME_GENERATION"]=="off" &&
            external.Environment["U6_PLAN_LARP_FRAME_GENERATOR"]=="mvfg" && external.Environment["U6_BETA_F5"]=="f5low","exclusive external FG");
        VerifyFiles(low,"f5low",@"OptiScaler\plugins\f5low.dll","OptiScaler.ini");
        CheckPlan(external,"external-plan","off|mvfg|native|0|off|0|0|1|1|dlss-rr|f5low|");
        sh.RedrawHere();
        void SetGeneration(string mode){
            int row=sh.rows.FindIndex(r=>r.Setting.Key=="frame_generation");
            Check(row>=0,"visible frame generation master");
            sh.Select(row);
            sh.Choose(Array.FindIndex(sh.rows[row].Options,o=>o.Value==mode));
            Check(c["frame_generation"]==mode,"change master "+mode);
        }
        SetGeneration("off");
        Check(sh.rows.All(r=>r.Setting.Key!="dlss5_fg"),"hide beta generator");
        sh.ResetPage(sh,new RoutedEventArgs());
        Check(c["frame_generation"]=="off" && c["dlss5_fg"]=="auto","beta reset clears hidden choice only");
        c["dlss5_auto"]="off";
        foreach(var method in new[]{"dlss","f5low","mvfg","auto"}){
            c["dlss5_fg"]=method;
            var stopped=c.BetaPlan(Card(20))!;
            Check(stopped.Generator=="off" && stopped.Factor==1 && !stopped.Staged,"suppress "+method);
        }
        sh.SetMode(false);
        Check(sh.rows.All(r=>r.Setting.Key!="frame_generator"),"hide quick generator");
        sh.Render(Path.Combine(output,"off.png"),1280,720);
        SetGeneration("2x");
        Check(sh.rows.Any(r=>r.Setting.Key=="frame_generator"),"restore quick generator");
        sh.OpenCategory(Catalog.Keys["frame_generation"].Page);
        SetGeneration("off");
        Check(sh.rows.All(r=>r.Setting.Key!="frame_generator"),"hide advanced generator");
        c["dlss5_fg"]="f5low";
        c.Save(true);
        c.Load();
        var off=c.PlayPlan().Environment;
        CheckPlan(c.PlayPlan(),"off-plan","off|mvfg|native|0|off|0|0|");
        Check(off["U6_PLAN_LARP_FRAME_GENERATION"]=="off" && off["U6_PLAN_LARP_XESS_FG"]=="off" &&
            off["U6_PLAN_LARP_MFG_UNLOCKER"]=="0" && off["U6_PLAN_LARP_FG_BACKEND"]=="native" &&
            !off.ContainsKey("U6_BETA_F5") && c.RequireBeta() is not {Staged:true},"saved master disables the provider");
        c["dlss5_nr"]="on";
        var noFg=c.BetaPlan(Card(20))!;
        Check(noFg.Generator=="off" && noFg.F5 && !noFg.Sm86,"NR without FG");
        VerifyFiles(noFg,"nr-only","OptiScaler.ini");
        Check(!File.Exists(Path.Combine(output,"nr-only","OptiScaler","plugins","f5low.dll")) &&
            File.ReadAllText(Path.Combine(output,"nr-only","OptiScaler.ini")).Contains("FGOutput=nofg"),"no external generation");
        c["dlss5_nr"]="off";
        c["dlss5_rr"]="optimized";
        var rrOnly=c.BetaPlan(Card(20))!;
        Check(rrOnly.Sm86 && !rrOnly.F5 && rrOnly.Rr && rrOnly.Generator=="off","optimized RR without generation");
        VerifyFiles(rrOnly,"rr-only",@"OptiScaler\plugins\dlssg_sm86.ini");
        string pluginDir=Path.Combine(output,"rr-only","OptiScaler","plugins");
        string sm86=File.ReadAllText(Path.Combine(pluginDir,"dlssg_sm86.ini"));
        Check(sm86.Contains("Enabled=0") && !sm86.Contains("[FrameGeneration]") && sm86.Contains("Mode=Mixed") &&
            !Directory.Exists(Path.Combine(pluginDir,"dlssg_sm86","runtime")) &&
            !Directory.Exists(Path.Combine(pluginDir,"dlssg_sm86","kernels")),"SM86 FG payload omitted");
        c["dlss5_rr"]="u6";
        c["upscaler"]="fsr";
        c["dlss5_input"]="dlss-rr";
        if(c.CurrentBeta!=null)Check(sh.Enabled(Catalog.Keys["rr_mode"]) && sh.Enabled(Catalog.Keys["dlss_preset"]) &&
            c.PlayPlan().Environment["U6_PLAN_LARP_UPSCALER"]=="dlss-rr",
            "shared RR settings with beta override");
        c["upscaler"]="dlss-rr";
        c["dlss5_input"]="u6";
        c["dlss5_compat"]="on";
        Check(c.CurrentBeta==null && !c.PlayPlan().Environment.ContainsKey("U6_BETA_F5"),"compatibility mode");
        c.Reset(DlssBeta.Fields);
        c[DlssBeta.Master]="off";
        c.Save(true);
        c.Load();
        sh.OpenCategory(0);
        Check(!c.BetaEnabled && sh.BetaTab.Visibility==Visibility.Collapsed && c["rr_preset"]=="e","restore");
        File.WriteAllText(Path.Combine(output,"tests.txt"),"PASS: WPF, settings, simulated RTX 20/30/40/50, package staging, U6 plan. Real adapter: "+c.BetaGpu+
            Environment.NewLine+"Local test fixture, joint RTX 20 INT8 staging time (ms): "+stagingTimer.ElapsedMilliseconds);
        return 0;
    }
}
#endif
