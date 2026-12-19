#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using U6.Online;

namespace Coast;

internal partial class OnlineWindow
{
    // Debug proof for portable SixM runners. `runner` is a real compatible LARP runner. It is
    // only copied, read and hashed, never started. All fixtures stay inside the fresh `output`.
    internal static void CheckPortableRunner(string output,string runner)
    {
        output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        runner=Path.GetFullPath(runner);
        if(Directory.Exists(output) || File.Exists(output))throw new IOException("Use a fresh output directory");
        if(!File.Exists(runner))throw new FileNotFoundException("Missing runner",runner);
        Directory.CreateDirectory(output);
        bool german=Loc.German;
        using var log=new StreamWriter(Path.Combine(output,"runner-proof.txt")){AutoFlush=true};
        void Assert(bool ok,string label){
            if(!ok)throw new InvalidOperationException(label);
            log.WriteLine("PASS "+label);
        }
        void Reject(string code,Action test,string label){
            try {test();}
            catch(Rejected e) when(e.Code==code){Assert(true,code+" · "+label);return;}
            throw new InvalidOperationException("Expected "+code+" · "+label);
        }
        void Blocked(Action test,string label){
            try {test();}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException && e is not Rejected){Assert(true,"locked · "+label);return;}
            throw new InvalidOperationException("Not locked · "+label);
        }
        string Sha(string path)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        string Copy(string target,string? source=null){
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source??runner,target);
            return target;
        }
        try {
            log.WriteLine("runner "+new FileInfo(runner).Length+" "+Sha(runner));
            // Installed U6 fixture: single player and the default SixM runner use c.Engine.
            string install=Path.Combine(output,"install");
            var c=new Configuration(install);
            Directory.CreateDirectory(install);
            c.Load();
            Copy(c.Engine);
            File.WriteAllText(c.At("game-dir.txt"),install);
            File.WriteAllText(c.At(GameFileName),"Non-executable fixture");
            c.Load();
            string installedSha=Sha(c.Engine);
            string data=Path.Combine(output,"Online");
            Directory.CreateDirectory(data);

            // Portable port and separate game file. The game fixture is a copy of the runner, never started.
            string portable=Copy(Path.Combine(output,"portable","bin","larp.exe"));
            string portableU6=Copy(Path.Combine(output,"portable-u6","bin","u6.exe"));
            string renamed=Copy(Path.Combine(output,"portable-renamed","bin","u6-port.exe"));
            string gameFile=Copy(Path.Combine(output,"separate-game",GameFileName));
            var runnerPin=InspectRunner(portable,true,data);
            Assert(runnerPin.Path==portable && runnerPin.Size==new FileInfo(portable).Length && runnerPin.Sha==Sha(portable),
                "portable runner accepted with path, size and SHA-256");
            Assert(InspectRunner(portableU6,true,data).Sha==runnerPin.Sha,"portable u6.exe runner accepted");
            Assert(InspectRunner(renamed,true,data).Sha==runnerPin.Sha,"runner name is free, content is checked");
            var gamePin=InspectRunner(gameFile,false,data);
            Assert(gamePin.Path==gameFile && gamePin.Sha==Sha(gameFile),"separate game file accepted");

            // Strict refusals.
            string text=Path.Combine(output,"text","bin","larp.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(text)!);
            File.WriteAllBytes(text,Encoding.ASCII.GetBytes(new string('x',2<<20)+"LARP_NO_MODS LARP_DATA_DIR LARP_CACHE_DIR"));
            Reject("runner-incompatible",()=>InspectRunner(text,true,data),"text file as runner");
            string textGame=Path.Combine(output,"text-game",GameFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(textGame)!);
            File.Copy(text,textGame);
            Reject("runner-incompatible",()=>InspectRunner(textGame,false,data),"text file as game");
            string small=Path.Combine(output,"small","bin","larp.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(small)!);
            File.WriteAllBytes(small,File.ReadAllBytes(runner).AsSpan(0,4096).ToArray());
            Reject("runner-incompatible",()=>InspectRunner(small,true,data),"truncated runner");
            var image=File.ReadAllBytes(runner);
            int index=image.AsSpan().IndexOf("LARP_DATA_DIR"u8),patches=0;
            Assert(index>=0,"runner honours LARP_DATA_DIR");
            for(;index>=0;index=image.AsSpan().IndexOf("LARP_DATA_DIR"u8),patches++)image[index+12]=(byte)'X';
            log.WriteLine("patched LARP_DATA_DIR "+patches);
            string noData=Path.Combine(output,"no-data","bin","larp.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(noData)!);
            File.WriteAllBytes(noData,image);
            Reject("runner-incompatible",()=>InspectRunner(noData,true,data),"runner without separate data folder");
            Reject("runner-name",()=>InspectRunner(Copy(Path.Combine(output,"wrong-name","bin",GameFileName)),true,data),"game file as runner");
            Reject("runner-name",()=>InspectRunner(Copy(Path.Combine(output,"wrong-game","other.exe")),false,data),"game file name");
            Reject("runner-name",()=>InspectRunner(Copy(Path.Combine(output,"launcher","bin","Ultimate6.exe")),true,data),"launcher as runner");
            Reject("runner-place",()=>InspectRunner(Copy(Path.Combine(data,"bin","larp.exe")),true,data),"runner inside online data");
            Reject("runner-place",()=>InspectRunner(Copy(Path.Combine(output,"U6-SixM-"+SixRuntime.Release,"bin","larp.exe")),true,data),"runner inside SixM package");
            Reject("runner-path",()=>InspectRunner(@"\\localhost\share\bin\larp.exe",true,data),"UNC path");
            Reject("runner-path",()=>InspectRunner(@"portable\bin\larp.exe",true,data),"relative path");
            Reject("runner-path",()=>InspectRunner(portable+":alt",true,data),"alternate stream");
            string mods=Copy(Path.Combine(output,"mods-root","bin","larp.exe"));
            Directory.CreateDirectory(Path.Combine(output,"mods-root","mods"));
            File.WriteAllText(Path.Combine(output,"mods-root","mods","other.dll"),"fixture");
            Reject("six-collision",()=>InspectRunner(mods,true,data),"foreign mod beside runner");
            string proxy=Copy(Path.Combine(output,"proxy","bin","larp.exe"));
            File.WriteAllText(Path.Combine(output,"proxy","bin","winmm.dll"),"fixture");
            Reject("six-collision",()=>InspectRunner(proxy,true,data),"proxy DLL beside runner");
            string xinput=Copy(Path.Combine(output,"xinput","bin","larp.exe"));
            File.WriteAllText(Path.Combine(output,"xinput","bin","xinput1_4.dll"),"fixture");
            Reject("six-collision",()=>InspectRunner(xinput,true,data),"VISE proxy beside runner");
            string junction=Path.Combine(output,"junction");
            var mklink=new ProcessStartInfo("cmd.exe"){UseShellExecute=false,CreateNoWindow=true};
            foreach(string arg in new[]{"/d","/c","mklink","/J",junction,Path.Combine(output,"portable")})mklink.ArgumentList.Add(arg);
            using(var made=Process.Start(mklink)!){made.WaitForExit();}
            Assert(Directory.Exists(junction) && File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint),"junction fixture");
            Reject("runner-path",()=>InspectRunner(Path.Combine(junction,"bin","larp.exe"),true,data),"runner behind junction");

            // Confirmed, remembered choice: plan, lock and separate saves.
            var w=new OnlineWindow(data,c);
            w.SetupRunner();
            Assert(w.runnerPath==null && w.gamePath==null && w.runnerBlock==null && w.LockRunner()==null,"installed files by default");
            w.confirmRunner=(isRunner,pin)=>isRunner && pin==runnerPin?MessageBoxResult.Cancel:MessageBoxResult.None;
            Assert(w.ConfirmRunner(true,runnerPin)==MessageBoxResult.Cancel && w.runnerPath==null,"confirmation hook without a dialog");
            w.AcceptRunner(true,runnerPin,true);
            w.AcceptRunner(false,gamePin,true);
            string store=Path.Combine(data,"sixm-runner.dpapi");
            byte[] sealedStore=File.ReadAllBytes(store);
            Assert(w.runnerPath==portable && w.gamePath==gameFile && w.keepRunner && w.keepGame && w.runnerBlock==null,"confirmed portable choice");
            Assert(sealedStore.AsSpan().IndexOf(Encoding.UTF8.GetBytes(portable))<0 &&
                sealedStore.AsSpan().IndexOf(Encoding.Unicode.GetBytes(portable))<0 &&
                sealedStore.AsSpan().IndexOf(Encoding.ASCII.GetBytes(runnerPin.Sha))<0,"store is DPAPI protected");
            string work=Path.Combine(data,"SixM","client");
            string package=Path.Combine(output,"package-fixture","U6-SixM-"+SixRuntime.Release);
            Directory.CreateDirectory(package);
            using(var held=w.LockRunner()){
                Assert(held is RunnerLock && held.Name==portable,"runner and game locked for the session");
                Blocked(()=>File.Open(portable,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite).Dispose(),"runner write");
                Blocked(()=>File.Move(portable,portable+".moved"),"runner rename");
                Blocked(()=>File.Delete(portable),"runner delete");
                Blocked(()=>Directory.Move(Path.Combine(output,"portable"),Path.Combine(output,"portable-moved")),"runner folder rename");
                Blocked(()=>File.Open(gameFile,FileMode.Open,FileAccess.Write,FileShare.ReadWrite).Dispose(),"game write");
                Blocked(()=>File.Move(gameFile,gameFile+".moved"),"game rename");
                using(File.Open(portable,FileMode.Open,FileAccess.Read,FileShare.Read)){}
                var plan=SixRuntime.RunnerPlan(c,w.runnerPath,w.gamePath);
                Assert(plan.FileName==portable && plan.ArgumentList[0]=="run" && plan.ArgumentList[1]==gameFile &&
                    plan.ArgumentList.Contains("--execute") &&
                    plan.Environment["LARP_DLSS_PATH"]==Path.Combine(output,"portable","bin","dlss"),"SixM plan uses the portable runner and game file");
                SixRuntime.PrepareClient(plan,package,work,"127.0.0.1:30120",new string('a',64),"Runner Test");
                Assert(plan.Environment["LARP_DATA_DIR"]==Path.Combine(work,"data") &&
                    plan.Environment["LARP_CACHE_DIR"]==Path.Combine(work,"cache") &&
                    plan.Environment["LOCALAPPDATA"]==package && plan.WorkingDirectory==work &&
                    !plan.Environment["LARP_DATA_DIR"]!.StartsWith(install,StringComparison.OrdinalIgnoreCase),"separate SixM saves for the portable runner");
            }
            File.Open(portable,FileMode.Open,FileAccess.ReadWrite,FileShare.None).Dispose();
            Assert(true,"lock released after the session");
            var installedPlan=SixRuntime.RunnerPlan(c);
            Assert(installedPlan.FileName==c.Engine && installedPlan.ArgumentList[1]==c.Game && Sha(c.Engine)==installedSha,
                "installed engine unchanged and still the default");

            // Reuse, tamper and binding.
            var again=new OnlineWindow(data,c);
            again.SetupRunner();
            Assert(again.runnerPath==portable && again.gamePath==gameFile && again.keepRunner && again.keepGame && again.runnerBlock==null,"remembered choice restored");
            using(var reused=again.LockRunner())Assert(reused!=null,"remembered choice verified");
            var tampered=(byte[])sealedStore.Clone();
            tampered[tampered.Length/2]^=0x40;
            File.WriteAllBytes(store,tampered);
            var broken=new OnlineWindow(data,c);
            broken.SetupRunner();
            Assert(broken.runnerPath==null && broken.gamePath==null && broken.runnerBlock=="runner-store" && broken.ResetRunner.IsEnabled,"tampered store blocks");
            Reject("runner-store",()=>broken.LockRunner(),"tampered store start");
            File.WriteAllBytes(store,sealedStore);
            string other=Path.Combine(output,"Online-copy");
            Directory.CreateDirectory(other);
            File.WriteAllBytes(Path.Combine(other,"sixm-runner.dpapi"),sealedStore);
            var moved=new OnlineWindow(other,c);
            moved.SetupRunner();
            Assert(moved.runnerBlock=="runner-store" && moved.runnerPath==null,"store bound to its online folder");

            // Changes to a pinned file are detected and stay blocked.
            byte[] original=File.ReadAllBytes(portable);
            File.AppendAllText(portable,"x");
            var grown=new OnlineWindow(data,c);
            grown.SetupRunner();
            Assert(grown.runnerBlock=="runner-changed" && grown.runnerPath==portable,"size change blocks at load");
            Reject("runner-changed",()=>grown.LockRunner(),"size change start");
            var patched=(byte[])original.Clone();
            patched[^1]^=0x01;
            File.WriteAllBytes(portable,patched);
            var same=new OnlineWindow(data,c);
            same.SetupRunner();
            Assert(same.runnerBlock==null,"same-size change passes the quick check");
            Reject("runner-changed",()=>same.LockRunner(),"same-size change detected by SHA-256");
            Assert(same.runnerBlock=="runner-changed","change stays blocked");
            Reject("runner-changed",()=>same.LockRunner(),"second start still blocked");
            File.WriteAllBytes(portable,original);
            Reject("runner-changed",()=>same.LockRunner(),"restored bytes need a new confirmation");
            File.Delete(gameFile);
            var missing=new OnlineWindow(data,c);
            missing.SetupRunner();
            Assert(missing.runnerBlock=="runner-changed","missing game file blocks");
            Copy(gameFile);

            // Session only, installed files and reset.
            var session=new OnlineWindow(data,c);
            session.SetupRunner();
            session.AcceptRunner(true,runnerPin,false);
            Assert(session.runnerPath==portable && !session.keepRunner,"runner only selected for this session");
            session.AcceptRunner(false,gamePin,true);
            var separate=new OnlineWindow(data,c);
            Assert(separate.runnerPath==null && separate.gamePath==gameFile,"remembering game does not persist temporary runner");
            session.AcceptRunner(false,gamePin,false);
            session.AcceptRunner(true,runnerPin,true);
            separate=new OnlineWindow(data,c);
            Assert(separate.runnerPath==portable && separate.gamePath==null,"remembering runner does not persist temporary game");
            session.AcceptRunner(true,runnerPin,false);
            Assert(!File.Exists(store),"two temporary selections leave no persisted paths");
            var fresh=new OnlineWindow(data,c);
            fresh.SetupRunner();
            Assert(fresh.runnerPath==null && fresh.gamePath==null && fresh.runnerBlock==null,"next session uses installed files");
            fresh.AcceptRunner(true,InspectRunner(c.Engine,true,data),true);
            Assert(fresh.runnerPath==null && !File.Exists(store),"installed engine is the default, not a pin");
            fresh.AcceptRunner(true,runnerPin,true);
            fresh.AcceptRunner(false,gamePin,true);
            Assert(File.Exists(store) && fresh.ResetRunner.IsEnabled,"saved again");
            fresh.ResetRunnerChoice();
            Assert(!File.Exists(store) && fresh.runnerPath==null && fresh.gamePath==null && fresh.LockRunner()==null,"reset to installed files");

            // Bilingual texts.
            foreach(bool de in new[]{false,true}){
                Loc.German=de;
                var ui=new OnlineWindow(data,c);
                ui.SetupRunner();
                ui.AcceptRunner(true,runnerPin,false);
                string expected=de?"Runner wählen":"Choose runner";
                Assert((string)ui.PickRunner.Content==expected && ui.RunnerHeading.Text.Length>0 && ui.RunnerNote.Text.Length>0 &&
                    (string)ui.PickGame.Content!="" && (string)ui.ResetRunner.Content!="" && ui.RunnerState.Text.Contains(Path.GetFileName(portable)),
                    (de?"German":"English")+" runner texts");
                ui.AcceptRunner(false,gamePin,true);
                var rows=ui.RunnerState.Text.Split('\n');
                Assert(rows[0].EndsWith(de?"Nur diese Sitzung":"This session only") &&
                       rows[1].EndsWith(de?"Auf diesem PC gespeichert":"Saved on this PC") &&
                       !ui.RunnerState.Text.Contains(output,StringComparison.OrdinalIgnoreCase),
                       (de?"German":"English")+" shows consent per file without local folders");
                var codes=new[]{"runner-path","runner-place","runner-name","runner-incompatible","runner-changed","runner-store","runner-read"};
                Assert(codes.Select(RunnerMessage).Distinct().Count()==codes.Length && codes.All(x=>RunnerMessage(x) is {Length:>0}),
                    (de?"German":"English")+" runner messages");
                ui.ResetRunnerChoice();
            }
            log.WriteLine("PASS portable runner checks complete");
        } finally {
            Loc.German=german;
        }
    }
}
#endif
