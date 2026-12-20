using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using static Coast.Loc;

namespace Coast;

// Only local, digest-pinned packages. Never scan a game directory or load a plugin in the launcher.
internal static class DlssProvider
{
    internal sealed record Package(string Name,string Hash);
    internal static readonly Package F5=new("U6-F5.dll","1a40d64a57abc0f7fd8060d65374159ae9a3a361aa2bb3598920f62da85a4488");
    internal static readonly Package Extras=new("v0.1.43-Optiscaler-F5.zip","405646d9a7d931cc841d3906ae92b15e2496edd0e3fdfaaf880fbe21b0edcbb5");
    internal static readonly Package Kernels=new("Optional-INT8-Kernels.zip","4c4dda55bd16d5aa941c36ec9b647bf284ee25e60f0c4b4049ce29b42ce8fcae");
    internal static readonly Package Ampere=new("OptiScaler-NR-v0.10.3.3.zip","20074ab0efe88ba5b4de1e87d2b70d032385a64ac60183a4dc9d2c1fe74dda99");
    internal static readonly Package Sm86=new("dlssg-release-0.4.3-bugfix2-x64.zip","032735c063d372d52961ca4583d449fa2f800be74d5d6373da3ee9b574bc0860");
    internal static readonly Package Original=new("nvngx_dlssnr_310.9.16-nvidia.zip","e5a47df515eeb7bdc6540a610ab20635dce3481c321b134393f7a297febbba1b");
    internal static readonly Package Legacy=new("nvngx_dlssnr_310.9.16-shortfuse.zip","4d0966c87676312b6468cc513ec7ee28618be068104fd97af9fe58ca663a8437");
    internal static IEnumerable<Package> Required(DlssBeta.Plan p) {
        // Even SM86 by itself needs the process filter. In this mode F5 only loads the ASI.
        if(p.Staged)yield return F5;
        if(p.F5){
            yield return Extras;
            if(p.Nr!="off")yield return p.Card.Series==50?Original:Legacy;
            if(p.Nr=="int8"){
                yield return Kernels;
                if(p.Card.Series==30)yield return Ampere;
            }
        }
        if(p.Sm86)yield return Sm86;
    }

    internal static void RejectLink(string path) {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(T("Unexpected link","Unerwartete Verknüpfung")+" · "+Path.GetFileName(path));
    }

    static FileStream Open(string path,string hash) {
        if(!File.Exists(path))throw new FileNotFoundException(
            T("Missing file in DLSS 5 Beta","Fehlende Datei für DLSS 5 Beta")+" · "+Path.GetFileName(path));
        RejectLink(Path.GetDirectoryName(path)!);
        RejectLink(path);
        var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try {
            if(!Convert.ToHexString(SHA256.HashData(input)).Equals(hash,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(T("Checksum mismatch","Falsche Prüfsumme")+" · "+Path.GetFileName(path));
            input.Position=0;
            return input;
        }catch{input.Dispose();throw;}
    }

    internal static void Check(string folder,DlssBeta.Plan plan) {
        foreach(var file in Required(plan))using(Open(Path.Combine(folder,file.Name),file.Hash)){}
    }

    internal static void Import(string source,string folder,DlssBeta.Plan plan) {
        Directory.CreateDirectory(folder);
        RejectLink(folder);
        foreach(var file in Required(plan)){
            string path=Path.Combine(folder,file.Name);
            if(File.Exists(path)){using(Open(path,file.Hash)){} continue;}
            using var input=Open(Path.Combine(source,file.Name),file.Hash);
            string temp=path+"."+Guid.NewGuid().ToString("N")+".part";
            try{
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    input.CopyTo(output);
                File.Move(temp,path);
            }finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }

    static void Copy(Stream input,string root,string relative) {
        root=Path.TrimEndingDirectorySeparator(root);
        string path=Path.GetFullPath(relative,root);
        if(relative.Contains(':') || !path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(relative);
        var dir=Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for(;dir!=null && dir.FullName.Length>=root.Length;dir=dir.Parent)RejectLink(dir.FullName);
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        input.CopyTo(output);
    }

    // Only the two exact 1.0.8 manifests. Copy no loose DLLs, configuration overrides or old mods.
    internal static void CopyEngine(string source,string target) {
        string path=Path.Combine(source,"U6.sha256");
        RejectLink(source);
        RejectLink(path);
        byte[] manifest=File.ReadAllBytes(path);
        string digest=Convert.ToHexStringLower(SHA256.HashData(manifest));
        if(digest is not ("d60b030aea4c8d7b61901366e32288d3701bad913b7ef82a696f08c3a9fc3322" or
                         "d68d2141061bec9b88018dc3d6ee6c7760a0014cbd583ff86c849ce82139cf85"))
            throw new IOException(T("Beta modules require the verified U6 1.0.8 package. Select Compatibility mode.",
                "Beta-Module benötigen das geprüfte U6-1.0.8-Paket. Wähle den Kompatibilitätsmodus."));
        foreach(string line in Encoding.ASCII.GetString(manifest).Split('\n',StringSplitOptions.RemoveEmptyEntries)) {
            string relative=line[66..].TrimEnd('\r');
            using var input=Open(Path.Combine(source,relative),line[..64]);
            Copy(input,target,relative);
        }
        File.WriteAllBytes(Path.Combine(target,"U6.sha256"),manifest);
    }

    static string Plugins(string bin)=>Path.Combine(bin,"OptiScaler","plugins");
    internal static void Install(string folder,string bin,DlssBeta.Plan p) {
        if(p.Problem!=null)throw new IOException(p.Problem);
        if(p.Staged)Directory.CreateDirectory(Plugins(bin));
        HashSet<string>? ampereFiles=null;
        foreach(var file in Required(p)){
            // Hash and extract from the same open handle. Never run the vendor installers.
            using var input=Open(Path.Combine(folder,file.Name),file.Hash);
            if(file==F5){Copy(input,bin,"dxgi.dll");continue;}
            using var zip=new ZipArchive(input,ZipArchiveMode.Read);
            void Extract(string name,string? target=null){
                using var stream=(zip.GetEntry(name)??throw new InvalidDataException(name)).Open();
                Copy(stream,bin,target??name);
            }
            void Tree(string prefix,HashSet<string>? selected=null){
                int count=0;
                foreach(var e in zip.Entries){
                    // The pinned RTX 30 archive uses DOS separators. Preserve the archive key.
                    string relative=e.FullName.Replace('\\','/');
                    if(!relative.StartsWith(prefix,StringComparison.Ordinal) || relative.EndsWith('/'))continue;
                    if(selected!=null && !selected.Remove(relative[prefix.Length..]))continue;
                    using var data=e.Open();
                    Copy(data,file==Sm86?Plugins(bin):bin,relative);
                    count++;
                }
                if(count==0 || selected?.Count>0)throw new InvalidDataException(prefix);
            }
            if(file==Extras){
                if(p.Nr!="off")Extract("nvngx.dll_dlssnr.dll");
                if(p.Generator=="f5low"){
                    Extract("OptiScaler/plugins/f5low.dll");
                    Extract("OptiScaler/libxess_fg.dll");
                    Extract("OptiScaler/libxell.dll");
                }
            }else if(file==Original || file==Legacy)Extract("nvngx_dlssnr.dll");
            else if(file==Kernels){
                string root="OptiScaler/nr_kernels/"+KernelSet(p)+"/";
                // F5 NeededFiles for the fixed single pass, preset A, Original (weights 1).
                // Don't unpack the FP8, second weight set or model B payloads each launch.
                using var reader=new StreamReader((zip.GetEntry(root+"set.txt")??throw new InvalidDataException(root)).Open());
                var needed=new HashSet<string>(StringComparer.Ordinal);
                while(reader.ReadLine() is string line){
                    if(!line.StartsWith("file.",StringComparison.Ordinal) || line.EndsWith("|w=2",StringComparison.Ordinal))continue;
                    needed.Add(line[(line.IndexOf('=')+1)..line.IndexOf('|')]);
                }
                if(!needed.Contains("int8/int8_set1.bin"))throw new InvalidDataException(root);
                if(p.Card.Series==30){
                    ampereFiles=needed;
                    needed=zip.Entries.Select(e=>e.FullName).Where(n=>n.StartsWith(root+"fixes/",StringComparison.Ordinal)
                        && !n.EndsWith('/')).Select(n=>n[root.Length..]).ToHashSet(StringComparer.Ordinal);
                    needed.Add("nr_engine.dll");
                }
                needed.Add("set.txt");
                Tree(root,needed);
            }else if(file==Ampere)Tree("OptiScaler/nvfp4/",ampereFiles??throw new InvalidDataException(file.Name));
            else if(file==Sm86){
                // The plugin, its INI and its payload all resolve from the same directory.
                Extract("version.dll","OptiScaler/plugins/U6-SM86.asi");
                Tree("dlssg_sm86/backend/");
                if(p.Generator=="dlss"){
                    Tree("dlssg_sm86/runtime/");
                    Tree("dlssg_sm86/kernels/");
                }
                if(p.Acceleration!="off")Tree(p.Rr?"dlssg_sm86/rr/":"dlssg_sm86/sr/");
            }
        }
        WriteSettings(bin,p);
    }

    static string KernelSet(DlssBeta.Plan p)=>p.Card.Series==20?"INT8 (RTX 20)":"INT8 (RTX 30+)";
    internal static void WriteSettings(string bin,DlssBeta.Plan p) {
        if(p.Problem!=null || (p.Generator=="off"?p.Factor!=1:p.Factor is <2 or >6) ||
            p.Percent is <25 or >100 || p.F5 && p.Acceleration!="off")
            throw new InvalidDataException(p.Problem??"DLSS 5 Beta");
        var ini=new StringBuilder();
        void Section(string name,params string[] lines){
            ini.AppendLine("["+name+"]");
            foreach(string line in lines)ini.AppendLine(line);
            ini.AppendLine();
        }
        void Write(string name) {
            using var stream=new FileStream(Path.Combine(bin,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(Encoding.ASCII.GetBytes(ini.ToString()));
            ini.Clear();
        }
        static string Flag(bool value)=>value?"true":"false";
        if(p.Staged) {
            bool low=p.Generator=="f5low";
            Section("ProcessFilter","TargetProcessName=u6.exe");
            Section("Hotfix","CheckForUpdate=false");
            Section("Log","LogToFile=true","LogLevel=2","SingleFile=true","LogFileName=OptiScaler.log",
                "LogGpuMemory=false","LogToConsole=false","D3D12Dred=false","CrashDump=false","LogAsync="+(p.F5?"auto":"false"));
            Section("Libraries","OptiDllPath=OptiScaler","NvngxFeaturePath=dlss");
            Section("Upscalers","Dx12Upscaler=dlss","RRUpscaler=dlssd","RRAllowRegularUpscalers=false");
            Section("Inputs","EnableDlssInputs=true","EnableXeSSInputs=false","EnableFsr2Inputs=false","EnableFsr3Inputs=false","EnableFfxInputs=false");
            Section("DLSS","Enabled=true","RenderPresetOverride=false","UseGenericAppIdWithDlss=false");
            Section("DLSSD","RenderPresetOverride=false");
            Section("DlssNr","Enabled="+Flag(p.Nr!="off"),"Passes=1",
                "WorkingScale="+(p.Percent/100m).ToString("0.00",CultureInfo.InvariantCulture),
                "ModelResolutionAuto=false","Preset=1","WeightsSetA=Original","WeightsSetB=auto",
                "RunBeforeSR=false","DeferredDLSS=false","FinishedPicture=false",
                "KernelSet="+(p.Nr=="int8"?KernelSet(p):"auto"),"VitEvery=1","VitEveryPlain=1");
            Section("FrameGen","External="+Flag(!low),"Enabled="+Flag(low),
                "FGInput="+(low?"upscaler":"nofg"),"FGOutput="+(low?"f5low":"nofg"),"FGNvngxReplacement=None");
            if(low){
                Section("F5Low","FrameGenerator=xefg_tensor");
                Section("XeFG","InterpolationCount="+(p.Factor-1),"MaxInterpolations="+(p.Factor-1),
                    "DynamicMFG=false","IgnoreInitChecks=false","LowLatencyOutput=reflex");
            }
            Section("Framerate","FramerateLimit=0","LowLatencyInput="+(p.Reflex=="off"?"off":"game"));
            Section("fakenvapi","UseFakenvapi=false","ForceXeLL=false","ForceReflex=0");
            Section("MFGUnlock","XeFG=false","RTX40=false","RTX2030=false");
            Section("Spoofing","Dxgi=false","StreamlineSpoofing=false","Registry=false","SpoofHAGS=false",
                "User32=false","Vulkan=false","VulkanExtensionSpoofing=false","D3DFeatureLevel=false","UEIntelAtomics=false");
            Section("Plugins","LoadAsiPlugins="+Flag(p.Sm86),"LoadSpecialK=false","LoadReShade=false");
            Section("Menu","ShortcutKey=-1","FGShortcutKey=-1","FpsShortcutKey=-1","FpsCycleShortcutKey=-1","ShowFps=false","DisableSplash=true","F5LowHint=false");
            Write("OptiScaler.ini");
        }
        if(p.Sm86){
            bool perf=p.Acceleration=="performance";
            bool nvidia=p.Generator=="dlss";
            Section("General","Enabled="+(nvidia?"1":"0"));
            if(nvidia){
                Section("FrameGeneration","Engine=DLSS","MaxGeneratedFrames="+(p.Factor-1));
                Section("DLSSG","Optimized=1","Mode=Quality","Preset=A");
                Section("Runtime","Mode=Bundled");
            }
            // The NR kernels and the U6 hardware policy both need the real adapter.
            Section("Compatibility","SpoofArchToGame=0");
            Section("SuperResolution","Mode="+(p.Acceleration=="off" || p.Rr?"Off":perf?"Auto-PERF":"Auto-INT8"));
            Section("RayReconstruction","Mode="+(p.Acceleration=="off" || !p.Rr?"Off":perf?"Performance":"Mixed"));
            Section("Logging","Level=1",@"Directory=dlssg_sm86\logs");
            Write("OptiScaler/plugins/dlssg_sm86.ini");
        }
    }
}
