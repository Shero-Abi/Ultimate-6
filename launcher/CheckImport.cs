#if DEBUG
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using U6.Online;

namespace Coast;

internal sealed partial class SixRuntime
{
    // Unlike Directory.CreateDirectory this fails if someone else created the final directory.
    [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool ReserveTestDirectory(string path,IntPtr securityAttributes);

    // Reserve a new local tree without replacing an existing directory, even if another
    // run wins the race. The rotation callback never accepts a caller-supplied key path.
    static Action CreatePrivateHostTest(string output)
    {
        if(!Path.IsPathFullyQualified(output) || Path.GetPathRoot(output)!.Length!=3 ||
            new DriveInfo(Path.GetPathRoot(output)!).DriveType!=DriveType.Fixed)
            throw new IOException("Use a new local test directory.");
        foreach(var special in new[]{Environment.SpecialFolder.UserProfile,Environment.SpecialFolder.LocalApplicationData,
                                     Environment.SpecialFolder.ApplicationData}){
            string home=Environment.GetFolderPath(special,Environment.SpecialFolderOption.DoNotVerify);
            if(home.Length>0 && (output.Equals(home,StringComparison.OrdinalIgnoreCase) ||
                output.StartsWith(Path.TrimEndingDirectorySeparator(home)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Use a test directory outside the user profile.");
        }
        CheckPath(output);
        string parent=Path.GetDirectoryName(output)??throw new IOException("Missing test parent.");
        Directory.CreateDirectory(parent);
        CheckPath(parent);
        if(!ReserveTestDirectory(output,IntPtr.Zero))
            throw new IOException("Cannot reserve a fresh test directory.",new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        CheckPath(output);
        string cert=Path.Combine(output,"Host","SixM","host","sixm-server.cert");
        return () => {
            CheckPath(cert);
            CheckPath(cert+".key");
            if(!File.Exists(cert) || !File.Exists(cert+".key") || Path.Exists(cert+".first") || Path.Exists(cert+".key.first"))
                throw new IOException("Expected a fresh test certificate pair.");
            File.Move(cert,cert+".first");
            File.Move(cert+".key",cert+".key.first");
        };
    }

    internal static int CheckPackage(string source,string runner,string output,bool originalServer=false)
    {
        Action? rotate=null;
        if(originalServer){
            output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            rotate=CreatePrivateHostTest(output);
        }else{
            if(Directory.Exists(output))throw new IOException("Use a fresh output directory");
            Directory.CreateDirectory(output);
        }
        System.Windows.Media.RenderOptions.ProcessRenderMode=System.Windows.Interop.RenderMode.SoftwareOnly;
        using var log=new StreamWriter(Path.Combine(output,"package-proof.txt")){AutoFlush=true};
        if(originalServer)CheckSocketCases.Verify(log);
        void Assert(bool ok,string label) {
            if(!ok)throw new InvalidOperationException(label);
            log.WriteLine("PASS "+label);
        }
        void Reject(string code,Action test){
            try {test();} catch(Rejected e) when(e.Code==code){Assert(true,code);return;}
            throw new InvalidOperationException("Expected "+code);
        }
        string install=Path.Combine(output,"offline-fixture");
        var c=new Configuration(install);
        Directory.CreateDirectory(install);
        c.Load();
        Directory.CreateDirectory(Path.GetDirectoryName(c.Engine)!);
        File.Copy(runner,c.Engine);
        File.WriteAllText(c.At("game-dir.txt"),install);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"Non-executable fixture");
        c.Load();
        c["resolution"]="2560x1440";
        c["upscaler"]="dlss";
        c["upscaler_mode"]="quality";
        c["frame_generation"]="2x";
        c["frame_generator"]="fsr";
        string pin=new string('a',64);
        string invite=Share("Test server","127.0.0.1:30120",pin);
        var profiles=new HashSet<string>();
        foreach(string role in new[]{"Host","Guest"}){
            string folder=Path.Combine(output,role);
            var path=Import(source,folder,default);
            Reject("six-existing",()=>Import(source,folder,default));
            using var session=Verify(path);
            var plan=session.GamePlan(c,folder,role,invite,false);
            Assert(plan.Environment["LARP_RESOLUTION"]=="2560x1440" &&
                plan.Environment["LARP_UPSCALER"]=="dlss" && plan.Environment["LARP_UPSCALER_SCALE"]=="quality" &&
                plan.Environment["LARP_FRAME_GENERATION"]=="2x" && plan.Environment["LARP_FRAME_GENERATOR"]=="fsr" &&
                plan.Environment["LARP_DATA_DIR"]==Path.Combine(folder,"SixM","client","data"),
                role+" SixM isolated profile with launcher 1440p DLSS Quality and FSR FG 2x");
            var client=Path.Combine(path,"larp","mods","sixm","sixm.dll");
            Assert(profiles.Add(path) && plan.Environment["LOCALAPPDATA"]==path &&
                plan.Environment["SIXM_CLIENT_DLL"]==client && plan.FileName==c.Engine &&
                plan.ArgumentList.Contains("--execute") && plan.WorkingDirectory==Path.Combine(folder,"SixM","client") &&
                File.ReadAllText(Path.Combine(path,"larp","mods-data","sixm","last-server.txt"))==Unpack(invite).Command[5..],
                role+" imported, verified, SixM start plan only");
            foreach(var item in session.IsConnect?ConnectArtifacts:Artifacts)log.WriteLine(item.File+" "+item.Size+" "+item.Sha);
        }
        string bad=Path.Combine(output,"modified-copy");
        Directory.CreateDirectory(bad);
        foreach(var item in Artifacts){
            var name=Path.GetFileName(item.File);
            File.Copy(Path.Combine(source,name),Path.Combine(bad,name));
        }
        using(var file=File.Open(Path.Combine(bad,"sixm_host.dll"),FileMode.Open,FileAccess.ReadWrite)){
            int first=file.ReadByte();
            file.Position=0;file.WriteByte((byte)(first^1));
        }
        string rejected=Path.Combine(output,"reject");
        Reject("six-hash",()=>Import(bad,rejected,default));
        File.WriteAllText(Path.Combine(bad,"extra.txt"),"");
        Reject("six-source",()=>Import(bad,rejected,default));
        // Offline script absent during the SixM checks above. Only Play needs it.
        File.WriteAllText(Path.Combine(c.LmbRoot,"bin","launch.ps1"),"fixture");
        File.WriteAllText(Path.Combine(c.LmbRoot,"U6.sha256"),"fixture");
        Assert(!Directory.Exists(ImportPath(rejected)) && c.Plan().Environment["LOCALAPPDATA"]==c.ModProfile,
            "no partial import or changes to offline launch");
        OnlineWindow.CheckPackageFlow(output,c,log,rotate);
        return 0;
    }

    internal static void CheckImport(string sandbox)
    {
        string source=Directory.CreateDirectory(Path.Combine(sandbox,"release")).FullName;
        string folder=Path.Combine(sandbox,"import-target");
        string target=ImportPath(folder);
        static void Assert(bool ok){if(!ok)throw new InvalidOperationException("Import verification failed");}
        static void Reject(string code,Action action){
            try {action();}
            catch(Rejected e) when(e.Code==code){return;}
            throw new InvalidOperationException("Expected "+code);
        }
        var expected=Artifacts.Select((a,i)=>{
            byte[] data=[(byte)i,42,99];
            File.WriteAllBytes(Path.Combine(source,Path.GetFileName(a.File)),data);
            return (a.File,Size:(long)data.Length,Sha:Convert.ToHexString(SHA256.HashData(data)));
        }).ToArray();
        string Copy(Action<string>? hook=null,CancellationToken cancel=default)
            =>CopyRelease(source,folder,expected,cancel,hook);
        Reject("six-hash",()=>Import(source,folder,default));
        string original=Path.Combine(source,"sixm.dll");
        var saved=File.ReadAllBytes(original);
        File.WriteAllBytes(original,[0,0,0]);
        Reject("six-hash",()=>Copy());
        Assert(!Directory.Exists(folder));
        File.Delete(original);
        Reject("six-source",()=>Copy());
        File.WriteAllBytes(original,saved);
        string extra=Path.Combine(source,"another.dll");
        File.WriteAllText(extra,"unrelated");
        Reject("six-source",()=>Copy());
        Assert(File.ReadAllText(extra)=="unrelated");
        File.Delete(extra);
        Reject("six-hash",()=>Copy(staged=>File.WriteAllBytes(Path.Combine(staged,expected[0].File),[4,5,6])));
        using var cts=new CancellationTokenSource();
        try {Copy(_=>cts.Cancel(),cts.Token);throw new Exception("Import was not cancelled");}
        catch(OperationCanceledException){}
        Assert(!Directory.Exists(target) && !Directory.EnumerateDirectories(Path.GetDirectoryName(target)!).Any());
        // Emulate two overlapping attempts. Only one may publish its verified tree.
        Reject("six-existing",()=>Copy(_=>Copy()));
        Layout(target);
        foreach(var file in expected)
            Assert(File.ReadAllBytes(Path.Combine(target,file.File)).SequenceEqual(File.ReadAllBytes(Path.Combine(source,Path.GetFileName(file.File)))));
        string profile=Path.Combine(target,"larp","mods-data","sixm");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile,"name.txt"),"Existing");
        Reject("six-existing",()=>Copy());
        Assert(File.ReadAllText(Path.Combine(profile,"name.txt"))=="Existing" && saved.SequenceEqual(File.ReadAllBytes(original)));
        Reject("six-hash",()=>Verify(target));
        var broken=Path.Combine(target,expected[1].File);
        File.WriteAllBytes(broken,[0]);
        Reject("six-hash",()=>CopyRelease(source,folder,expected,default,
            staged=>File.WriteAllBytes(Path.Combine(staged,expected[2].File),[4]),repair:true));
        Assert(File.ReadAllBytes(broken).Length==1);
        // A conflicting file prevents the second swap. The first swap must roll back.
        var serverDir=Path.Combine(target,"server");
        Directory.Move(serverDir,serverDir+".held");
        File.WriteAllText(serverDir,"conflict");
        try{CopyRelease(source,folder,expected,default,repair:true);throw new InvalidOperationException("Expected conflict");}
        catch(IOException){}
        Assert(File.ReadAllBytes(broken).Length==1 && File.ReadAllText(Path.Combine(profile,"name.txt"))=="Existing" &&
            File.ReadAllText(serverDir)=="conflict");
        File.Delete(serverDir);
        Directory.Move(serverDir+".held",serverDir);
        CopyRelease(source,folder,expected,default,repair:true);
        var backup=Directory.GetDirectories(Path.GetDirectoryName(target)!,"*.backup-*").Single(p=>File.Exists(Path.Combine(p,expected[1].File)));
        Assert(File.ReadAllBytes(Path.Combine(backup,expected[1].File)).Length==1 &&
            File.ReadAllBytes(broken).SequenceEqual(saved) && File.ReadAllText(Path.Combine(profile,"name.txt"))=="Existing");
    }
}
#endif
