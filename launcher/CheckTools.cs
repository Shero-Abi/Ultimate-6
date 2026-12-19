#if DEBUG
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Coast;

// Bug report cleaning and sending, the NVIDIA heap sizes and tool check, the warm-up's progress reading,
// its plan and the three new surfaces (heap button, warm-up card, report card) in the real window.
public partial class Shell
{
    sealed class Recorder(Func<HttpRequestMessage,HttpResponseMessage> answer):HttpMessageHandler
    {
        internal readonly List<(HttpRequestMessage Request,string Body)> Seen=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel) {
            Seen.Add((request,request.Content==null?"":await request.Content.ReadAsStringAsync(cancel)));
            return answer(request);
        }
    }

    // Live: the real warm-up on a copy of an installation (never the player's own folder): a cancelled run
    // leaves no process behind, a full run finishes and marks the cache warm, a second run has nothing left.
    internal static int VerifyWarmupLive(string root,string output) {
        Directory.CreateDirectory(output);
        var log=new StreamWriter(Path.Combine(output,"warmup-live.txt")){AutoFlush=true};
        var c=new Configuration(root);
        c.Load();
        var script=Path.Combine(output,"u6-warmup.ps1");
        File.WriteAllText(script,Warmup.Script,new UTF8Encoding(true));
        string engine=Configuration.LmbRoots(root).First();
        string u6=Path.Combine(engine,"bin","u6.exe");
        int Running()=>System.Diagnostics.Process.GetProcessesByName("u6").Count(p=>{ using(p){ try{ return string.Equals(p.MainModule?.FileName,u6,StringComparison.OrdinalIgnoreCase); }catch(Exception e) when(e is System.ComponentModel.Win32Exception or InvalidOperationException){ return false; } } });
        Warmup.State Run(string name,Func<Warmup.State,bool>? cancelWhen=null) {
            var (plan,settings)=c.WarmupPlan(script);
            using var w=new Warmup(engine,plan,settings,Path.Combine(output,name+".log"));
            var progress=new Inline(s=>{
                log.WriteLine($"{name} {DateTime.Now:HH:mm:ss} {s.Stage} {s.Warm+s.Done}/{s.Total} {s.Fraction:P1} {Warmup.Remaining(s.Remaining)} {s.Message}");
                if(cancelWhen?.Invoke(s)==true)w.Cancel();
            });
            var result=Task.Run(()=>w.Run(progress)).GetAwaiter().GetResult();
            log.WriteLine($"{name} result {result.Stage} {result.Message}");
            return result;
        }
        Check(Running()==0,"No engine tool running before the test");
        var stopped=Run("cancel",s=>s.Stage=="compile" && s.Done>=200);
        Thread.Sleep(1500);
        Check(stopped.Stage=="cancelled" && Running()==0,"Cancel ends the tool and every worker ("+stopped.Stage+", "+Running()+" left)");
        var settingsNow=c.WarmupPlan(script).Settings;
        Check(!Warmup.IsWarm(engine,settingsNow),"A cancelled run does not count as warm");
        var full=Run("full");
        Check(full.Stage=="done" && full.Total>1000 && full.Fraction==1 && Warmup.IsWarm(engine,settingsNow),"Full warm-up finishes and marks the cache ("+full.Stage+" "+full.Message+")");
        Check(Running()==0,"Nothing left running after the warm-up");
        var again=Run("again");
        Check(again.Stage=="done" && again.Warm==again.Total,"A second run has nothing left to build ("+again.Warm+"/"+again.Total+")");
        log.WriteLine("OK");
        return 0;
    }

    // Live: the start lock and a stop in the middle of compiling, on a fresh copy (never the player's folder).
    // Another holder of the engine's start lock keeps the warm-up from starting; a stop leaves no process.
    internal static int VerifyWarmupStop(string root,string output) {
        Directory.CreateDirectory(output);
        var log=new StreamWriter(Path.Combine(output,"warmup-stop.txt")){AutoFlush=true};
        var c=new Configuration(root);
        c.Load();
        var script=Path.Combine(output,"u6-warmup.ps1");
        File.WriteAllText(script,Warmup.Script,new UTF8Encoding(true));
        string engine=Configuration.LmbRoots(root).First();
        string u6=Path.Combine(engine,"bin","u6.exe");
        int Running()=>System.Diagnostics.Process.GetProcessesByName("u6").Count(p=>{ using(p){ try{ return string.Equals(p.MainModule?.FileName,u6,StringComparison.OrdinalIgnoreCase); }catch(Exception e) when(e is System.ComponentModel.Win32Exception or InvalidOperationException){ return false; } } });
        Warmup.State Run(string name,Func<Warmup.State,bool>? cancelWhen=null) {
            var (plan,settings)=c.WarmupPlan(script);
            using var w=new Warmup(engine,plan,settings,Path.Combine(output,name+".log"));
            var progress=new Inline(s=>{
                log.WriteLine($"{name} {DateTime.Now:HH:mm:ss} {s.Stage} {s.Warm+s.Done}/{s.Total} {Warmup.Remaining(s.Remaining)} {s.Message}");
                if(cancelWhen?.Invoke(s)==true)w.Cancel();
            });
            var result=Task.Run(()=>w.Run(progress)).GetAwaiter().GetResult();
            log.WriteLine($"{name} result {result.Stage} {result.Message} running {Running()}");
            return result;
        }
        Check(Running()==0,"No engine tool running before the test");
        // Someone else's start (a game, another launcher) holds the lock.
        var holder=new ManualResetEventSlim(); var free=new ManualResetEventSlim();
        var thread=new Thread(()=>{ using var m=new Mutex(false,@"Local\larp-start"); m.WaitOne(); holder.Set(); free.Wait(); m.ReleaseMutex(); });
        thread.Start(); holder.Wait();
        var locked=Run("locked");
        free.Set(); thread.Join();
        Check(locked.Stage=="failed" && locked.Message!.Contains("starting or running") && Running()==0,"No warm-up while a start holds the lock");
        // A stop while the workers compile: the run returns only after the last process ended.
        var stopped=Run("stop",s=>s.Stage=="compile" && s.Done>=300);
        Check(stopped.Stage=="cancelled" && Running()==0,"Stop ends every worker before it returns ("+stopped.Stage+", "+Running()+" left)");
        // The lock is free again for a game, the moment the run has returned (launch.ps1 does not wait for it).
        using(var m=new Mutex(false,@"Local\larp-start")) {
            bool got;
            try { got=m.WaitOne(0); } catch(AbandonedMutexException) { got=true; }
            Check(got,"The start lock is free after the warm-up");
            if(got)m.ReleaseMutex();
        }
        log.WriteLine("OK");
        return 0;
    }

    // Live, read-only: what the NVIDIA profile holds for the engines' programs (no rights, nothing written).
    internal static int VerifyHeapLive(string engineRoot,string output) {
        Directory.CreateDirectory(output);
        using var lease=NvidiaHeap.Trusted(engineRoot);
        Check(lease!=null,"Shipped tool and its libraries pass their checksums");
        var status=Task.Run(()=>NvidiaHeap.Query(lease!.Tool)).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(output,"heap-live.txt"),
            $"nvidia {Hardware.HasNvidia} vram {Hardware.NvidiaMemory} wanted {NvidiaHeap.Wanted(Hardware.NvidiaMemory)}\n"+
            string.Join("\n",Hardware.Adapters.Select(a=>$"{a.Name} {a.Vendor:X4} {a.Memory} {a.Driver}"))+"\n"+
            (status==null?"no status":string.Join("\n",status.Heaps.Select(p=>$"{p.Key} {p.Value.Mb} managed {p.Value.Managed}"))+$"\nready {status.Ready} remove {status.Remove} blocked {status.Blocked}")+"\n");
        Check(!Hardware.HasNvidia || status!=null && status.Heaps.Count==NvidiaHeap.Programs.Length,"Every program's heap read");
        return 0;
    }

    // Live: one real report to the service this build names, built the way the window builds it.
    internal static int VerifyReportLive(string output) {
        Directory.CreateDirectory(output);
        var origin=BugReport.Origin;
        Check(origin!=null,"This build names an online service");
        var log=Path.Combine(output,"live.log");
        File.WriteAllText(log,"line one\n"+Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"AppData","x.log")+" user "+Environment.UserName+" on "+Environment.MachineName+"\nlast line\n");
        var names=BugReport.LocalNames();
        var logs=BugReport.PackLogs([("live.log",log,4096)],names,out var shown);
        var payload=new BugReport.Payload("other",LauncherRelease.Installed.ToString(3),"Ultimate 6",
            "Automatischer Prüf-Report des Launchers (1.6.0-Abnahme), bitte ignorieren.",null,BugReport.Describe("Ultimate 6 · check","check=1"),logs);
        File.WriteAllText(Path.Combine(output,"report-sent.txt"),BugReport.Show(payload,shown));
        Check(!shown.Contains(Environment.UserName,StringComparison.OrdinalIgnoreCase) || Environment.UserName.Length<3,"Sent logs hold no user name");
        var id=Task.Run(()=>BugReport.Send(payload,origin!,CancellationToken.None)).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(output,"report-id.txt"),id);
        return 0;
    }

    // Progress callbacks right where they happen (no window, no dispatcher in these checks).
    sealed class Inline(Action<Warmup.State> each):IProgress<Warmup.State> { public void Report(Warmup.State value)=>each(value); }

    static NvidiaHeap.Status HeapSample(int wanted,int u6,int other) {
        string Line(string exe,int mb)=>mb==0?$"{exe}: shader heap not set (the driver's 512 MiB)":
            $"{exe}: profile \"Larp (shader heap)\", shader heap {mb} MiB (0x{mb<<20:X8})";
        return NvidiaHeap.Parse(string.Join("\r\n",NvidiaHeap.Programs.Select(p=>Line(p,p=="u6.exe"?u6:other))),wanted)
            ??throw new IOException("Missing heap status");
    }

    static void CheckHeapStartup(string output) {
        // Match normal startup before Application.Run, including an asynchronous driver reply.
        var shell=new Shell(new Configuration(Path.Combine(output,"heap-startup")));
        var original=SynchronizationContext.Current;
        var ready=HeapSample(2048,2048,2048);
        try {
            foreach(bool fail in new[]{false,true}){
                var reply=new TaskCompletionSource<NvidiaHeap.Status?>(TaskCreationOptions.RunContinuationsAsynchronously);
                SynchronizationContext.SetSynchronizationContext(null);
                var work=shell.CheckHeap(reply.Task);
                Check(shell.heapBusy && !work.IsCompleted,"Heap probe is asynchronous");
                if(fail)reply.SetException(new IOException("missing tool"));
                else reply.SetResult(ready);
                SynchronizationContext.SetSynchronizationContext(original);
                Await(work,5);
                Check(!shell.heapBusy && shell.heapChecked && shell.heap==(fail?null:ready),
                    "Startup probe updates WPF on its dispatcher without a synchronization context");
            }
        } finally {
            SynchronizationContext.SetSynchronizationContext(original);
            shell.Close();
        }
    }

    static void CheckTools(Shell sh,Configuration c,string output) {
        CheckHeapStartup(output);
        // ---- Cleaning: nothing about the user, the PC or the network leaves in a log.
        string[] names=["Max","DESKTOP-ABC123"];
        string raw="\u001b[2m2026-12-18T12:32:54.989607Z\u001b[0m INFO larp_core::logging: started\n"+
            @"log: C:\Users\Max Muster\AppData\Local\larp\play.log"+"\n"+
            @"cache \\?\C:\Users\max\x and C:/Users/Max/y and Z:\home\max\z and /Users/max/w"+"\n"+
            "user Max on DESKTOP-ABC123 · Maxwell stays · mail a.b+c@example.de\n"+
            "peer 93.184.216.34:42319, local 127.0.0.1, build 10.0.26300.7171, ip6 2001:db8::1 and fe80::1%3, rust larp_core::cafe::bad\n"+
            "authorization: Bearer abcdef0123456789 · header bearer 0f1e2d3c4b5a6978 · token=xyz1234567 · token budget exceeded · password = \"hunter22\"\n"+
            "scope blobs-5190edda60c22c236fed5c1064fedef5d7f0723e6bfcba3126045f5f829ef554 shader 2dc364df0123abcd invite u6-1a2b3c4d\n"+
            "zero\u200bwidth \u202eflip\u202c\npath D:/Spiele-Ordner/Ultimate-6/engines/Ultimate 6\n";
        string clean=BugReport.Clean(raw,names);
        foreach(var gone in new[]{"Max","max","DESKTOP-ABC123","Muster","a.b+c@example.de","93.184.216.34","2001:db8::1","fe80::1","abcdef0123456789","0f1e2d3c4b5a6978","xyz1234567","hunter22",
            "5190edda60c22c236fed5c1064fedef5d7f0723e6bfcba3126045f5f829ef554","u6-1a2b3c4d","\u001b","\u200b","\u202e"})
            Check(!System.Text.RegularExpressions.Regex.IsMatch(clean,@"(?<![\p{L}\p{Nd}])"+System.Text.RegularExpressions.Regex.Escape(gone)+@"(?![\p{L}\p{Nd}])"),"Report cleaning removes "+gone+"\n"+clean);
        foreach(var kept in new[]{"12:32:54.989607Z","larp_core::logging","127.0.0.1","10.0.26300.7171","Maxwell stays","token budget exceeded","2dc364df0123abcd","larp_core::cafe::bad",
            @"<path>\<user>\AppData",@"<path>\<user>/y",@"<path>\<user>\z","/Users/<user>/w","<user> on <user>","<email>","<ip>:42319","<ip6>","authorization: <removed>","bearer <removed>","token=<removed>","password = \"<removed>\"",
            @"path <path>\Ultimate 6"})
            Check(clean.Contains(kept,StringComparison.Ordinal),"Report cleaning keeps "+kept+"\n"+clean);
        // Known folders keep what lies below them; any other path keeps only its file name; network names,
        // GUIDs, MAC addresses and IPv6 prefixes go.
        var rooted=BugReport.Clean(@"log: D:\Spiele Ordner\Ultimate 6\logs\play.log, D:/Spiele Ordner/Ultimate 6/x.ini, D:\\Spiele Ordner\\Ultimate 6\\y, "+
            @"game F:\Games\GTA\game.exe, other D:\Max Mustermann\Games\a.exe, share \\NAS-HOME\Backup\f.txt, "+
            "id 123e4567-e89b-12d3-a456-426614174000, mac 00-1A-2B-3C-4D-5E, net 2001:db8:: and d3d12::Device",
            names,[(@"D:\Spiele Ordner\Ultimate 6","<launcher>"),(@"F:\Games\GTA","<game>")]);
        foreach(var kept in new[]{@"<launcher>\logs\play.log","<launcher>/x.ini",@"<launcher>\\y",@"<game>\game.exe",@"<path>\a.exe",@"\\<network>\f.txt",
            "id <guid>","mac <mac>","net <ip6> and","d3d12::Device"})
            Check(rooted.Contains(kept,StringComparison.Ordinal),"Folder cleaning keeps "+kept+"\n"+rooted);
        foreach(var gone in new[]{"Spiele Ordner","Ultimate 6","Mustermann","NAS-HOME","Backup","123e4567","1A-2B","2001:db8"})
            Check(!rooted.Contains(gone,StringComparison.Ordinal),"Folder cleaning removes "+gone+"\n"+rooted);
        var roots=BugReport.LocalRoots(c.Root,null);
        Check(roots.Any(r=>r.Label=="<launcher>") && roots.Any(r=>r.Label=="<localappdata>") && roots.Any(r=>r.Label=="<windows>") &&
            roots.Select(r=>r.Path.Length).SequenceEqual(roots.Select(r=>r.Path.Length).OrderByDescending(n=>n)),"Known folders, longest first");
        Check(BugReport.Plain(" a\r\nb\u0007\tc \u2066x ",100,true)=="a\nb\tc x" && BugReport.Plain("a\nb\tc",100,false)=="a b c" && BugReport.Plain("abcdef",3,false)=="abc","Plain text for the service");
        Check(BugReport.EngineName("LMB <v0.7> @dev")=="LMB v0.7 dev" && BugReport.EngineName("@@")=="Ultimate 6","Engine names the service accepts");
        Check(!BugReport.LocalNames().Any(n=>n.Length<3 || n.Equals("user",StringComparison.OrdinalIgnoreCase)),"Only names of three letters or more");

        // ---- Packing: the newest part of each log, cleaned, within the service's limit even for huge logs.
        var logs=Path.Combine(output,"report-logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs,"a.log"),"first line\n"+@"C:\Users\Max\secret\path"+"\nlast line\n");
        var big=new StringBuilder();
        var random=new Random(7);
        for(int i=0;i<60000;i++)big.Append("frame ").Append(i).Append(' ').Append(Convert.ToHexString(BitConverter.GetBytes(random.NextInt64()))[..10]).Append(" ok\n");
        File.WriteAllText(Path.Combine(logs,"b.log"),big.ToString());
        var packed=BugReport.PackLogs([("a.log",Path.Combine(logs,"a.log"),48*1024),("b.log",Path.Combine(logs,"b.log"),4<<20),("missing",Path.Combine(logs,"none.log"),1024)],names,out var shown);
        Check(packed!=null && packed.Length<=BugReport.LogsMax && packed.Length%4==0,"Packed logs fit the service");
        using(var gz=new GZipStream(new MemoryStream(Convert.FromBase64String(packed!)),CompressionMode.Decompress))
        using(var text=new StreamReader(gz,Encoding.UTF8))
            Check(text.ReadToEnd()==shown,"Preview shows what is packed");
        Check(shown.Contains("===== a.log =====") && shown.Contains(@"<path>\<user>\secret") && !shown.Contains("Max") && !shown.Contains("missing") &&
            shown.Contains("frame 59999 ") && !shown.Contains("frame 0 "),"Logs: newest part, cleaned, missing ones skipped");
        Check(BugReport.PackLogs([("none",Path.Combine(logs,"none.log"),1024)],names,out _)==null,"No logs, no attachment");
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var long1=BugReport.CleanLog(big.ToString()+"mail max@example.de at the end\n",names);
        Check(timer.Elapsed<TimeSpan.FromSeconds(20) && long1.EndsWith("mail <email> at the end\n") && !long1.Contains("left out"),"A long log is cleaned in full, in blocks "+timer.Elapsed);
        Check(BugReport.CleanLog(new string('x',100000)+"@example.de\n",names).Length<100100,"One very long line is bounded");

        // ---- The request: only the fields the service knows, contact left out when empty.
        var system=BugReport.Describe("Ultimate 6 · test","resolution=default");
        Check(system.Keys.All(BugReport.SystemLimits.ContainsKey) && system.All(p=>p.Value.Length<=BugReport.SystemLimits[p.Key] && !p.Value.Contains('\n')) &&
            system.ContainsKey("os") && system.ContainsKey("cpu"),"PC summary within the service's limits");
        var payload=new BugReport.Payload("crash","1.6.0","Ultimate 6","Das Spiel stürzt ab.",null,system,packed);
        var json=JsonSerializer.Serialize(payload,BugReport.Json);
        using(var doc=JsonDocument.Parse(json))
            Check(doc.RootElement.EnumerateObject().Select(p=>p.Name).SequenceEqual(new[]{"category","version","engine","text","system","logs"}),"Report fields "+json[..Math.Min(json.Length,120)]);
        Check(BugReport.Show(payload,"LOG").Contains("\"text\": \"Das Spiel stürzt ab.\"") && BugReport.Show(payload,"LOG").EndsWith("LOG"),"Preview of the request");
        Check(json.Contains("stürzt") && !json.Contains("\\u") && (packed!.Contains('+')?json.Contains('+'):true) && BugReport.Size(payload)==Encoding.UTF8.GetByteCount(json),"Plain UTF-8 request, size as sent");

        var origin=new Uri("https://reports.invalid/");
        HttpResponseMessage Json(int code,string body)=>new((HttpStatusCode)code){Content=new StringContent(body,Encoding.UTF8,"application/json")};
        try {
            var ok=new Recorder(_=>Json(200,"{\"id\":\"0123456789ab\"}"));
            BugReport.TestTransport=ok;
            Check(Task.Run(()=>BugReport.Send(payload,origin,CancellationToken.None)).GetAwaiter().GetResult()=="0123456789ab","Report sent, number returned");
            var (request,body)=ok.Seen.Single();
            Check(request.Method==HttpMethod.Post && request.RequestUri==new Uri("https://reports.invalid/v1/report") &&
                request.Content?.Headers.ContentType?.MediaType=="application/json" && request.Headers.Authorization==null && body==json,"Report request: POST, no key, the shown body");
            foreach(var (code,answer) in new[]{(429,"{}"),(400,"{}"),(503,"{}"),(200,"{\"id\":\"../../x\"}"),(200,"[]")}) {
                BugReport.TestTransport=new Recorder(_=>Json(code,answer));
                try { Task.Run(()=>BugReport.Send(payload,origin,CancellationToken.None)).GetAwaiter().GetResult(); Check(false,"Refusal accepted "+code); }
                catch(BugReport.Refused e){ Check(e.Code==code && e.Message.Length>10,"Refusal "+code); }
                catch(JsonException){ Check(answer=="[]","Bad answer "+answer); }
            }
        } finally { BugReport.TestTransport=null; }

        // ---- NVIDIA heap: the engine's sizes, the tool's lines, and only the shipped tool may run elevated.
        const long G=1L<<30;
        Check(NvidiaHeap.Wanted(0)==2048 && NvidiaHeap.Wanted(6*G)==1024 && NvidiaHeap.Wanted(8*G)==1024 && NvidiaHeap.Wanted((long)(8.5*G))==1024 &&
            NvidiaHeap.Wanted(10*G)==2048 && NvidiaHeap.Wanted(11*G)==2048 && NvidiaHeap.Wanted(16*G)==2048 && NvidiaHeap.Wanted(24*G)==2048 && NvidiaHeap.Wanted(32*G)==2048,"Heap size by video memory");
        var heapsOk=true;
        string sample="u6.exe: shader heap not set (the driver's 512 MiB)\n"+
            "larp.exe: profile \"Larp (shader heap)\", shader heap 2048 MiB (0x80000000)\n"+
            "larp-znver5.exe: shader heap not set (the driver's 512 MiB)\n"+
            "larp-alderlake.exe: shader heap not set (the driver's 512 MiB)\nvodka.exe: shader heap not set (the driver's 512 MiB)\nevil.exe: shader heap 9999 MiB\n";
        var legacy=NvidiaHeap.Parse(sample,2048)!;
        Check(legacy.Heaps.Count==5 && legacy.U6.Mb==0 && legacy.Heaps["larp.exe"].Mb==2048 && !legacy.Remove && !legacy.Blocked &&
            NvidiaHeap.ChangeArguments(legacy)=="nv-profile --mb 2048 --exe larp.exe --exe larp-znver5.exe --exe larp-alderlake.exe --exe vodka.exe","Larp alone enables U6 at 2048");
        Check(NvidiaHeap.Parse(sample.Replace("vodka.exe","missing.exe"),2048)==null && NvidiaHeap.Parse(sample+sample,2048)==null &&
            NvidiaHeap.Parse(sample.Replace("2048","99999999999"),2048)==null,"Reject partial, duplicate and unreadable profile data");
        Check(NvidiaHeap.Parse(sample.Replace("Larp (shader heap)","Custom"),2048)!.Blocked &&
            !NvidiaHeap.Parse(sample.Replace("Larp (shader heap)","Base Profile"),2048)!.Blocked,"Distinguish shared, external and inherited values");
        foreach(int size in new[]{1024,2048}) {
            var off=HeapSample(size,0,0);
            var on=HeapSample(size,size,size);
            var partial=HeapSample(size,size,0);
            Check(NvidiaHeap.ChangeArguments(off).StartsWith($"nv-profile --mb {size} ") && off.Confirms(on) && !off.Confirms(partial)
                && !off.Confirms(off),"Enable and confirm all programs "+size);
            Check(NvidiaHeap.ChangeArguments(on)=="nv-profile --remove" && on.Confirms(off) && !on.Confirms(partial) &&
                !on.Confirms(on) && !on.Confirms(legacy),"Disable and verify removal "+size);
        }
        Check(!HeapSample(2048,1024,1024).Remove && !legacy.Confirms(HeapSample(2048,1024,1024)),"Upgrade a lower U6 heap");
        var engine=Path.Combine(output,"heap-engine");
        Directory.CreateDirectory(Path.Combine(engine,"bin","D3D12"));
        string Sum(string text)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        void Write(string rel,string text)=>File.WriteAllText(Path.Combine(engine,rel),text);
        Write(@"bin\u6.exe","tool"); Write(@"bin\vcruntime140.dll","crt"); Write(@"bin\D3D12\D3D12Core.dll","d3d");
        string manifest=$"{new string('0',64)}  bin/launch.ps1\n{Sum("tool")}  bin/u6.exe\n{Sum("crt")}  bin/vcruntime140.dll\n{Sum("d3d")}  bin/D3D12/D3D12Core.dll\n";
        Write("U6.sha256",manifest);
        using(var lease=NvidiaHeap.Trusted(engine)) {
            Check(lease?.Tool==Path.Combine(engine,"bin","u6.exe"),"Shipped tool and libraries trusted");
            // Held: no swap between the check and the elevated start.
            bool locked;
            try { File.WriteAllText(Path.Combine(engine,"bin","vcruntime140.dll"),"planted"); locked=false; } catch(IOException) { locked=true; }
            Check(locked,"Checked library cannot be replaced while held");
            try { File.Move(Path.Combine(engine,"bin","u6.exe"),Path.Combine(engine,"bin","moved.exe")); locked=false; } catch(IOException) { locked=true; }
            Check(locked,"Checked tool cannot be renamed while held");
            Check(File.ReadAllText(Path.Combine(engine,"bin","u6.exe"))=="tool","Others may still read it");
        }
        Write(@"bin\version.dll","planted");
        Check(NvidiaHeap.Trusted(engine)==null,"An unlisted library next to the tool is refused");
        File.Delete(Path.Combine(engine,"bin","version.dll"));
        Write(@"bin\D3D12\D3D12Core.dll","changed");
        Check(NvidiaHeap.Trusted(engine)==null,"A changed library is refused");
        Write(@"bin\D3D12\D3D12Core.dll","d3d");
        Write(@"bin\u6.exe","changed");
        Check(NvidiaHeap.Trusted(engine)==null,"Changed tool refused");
        Write(@"bin\u6.exe","tool");
        using(var again=NvidiaHeap.Trusted(engine))Check(again!=null,"Restored files trusted again");
        File.Delete(Path.Combine(engine,"U6.sha256"));
        Check(NvidiaHeap.Trusted(engine)==null && heapsOk,"Tool without checksums refused");
        Check(Hardware.DriverText(0x10DE,(32L<<48)|(0L<<32)|(15L<<16)|9144)=="591.44 (32.0.15.9144)" && Hardware.DriverText(0x1002,(31L<<48)|(0L<<32)|(24033L<<16)|1003)=="31.0.24033.1003","Driver versions");

        // ---- Warm-up progress, from the engine tool's real lines (precompile of R12, 4000 recipes).
        var meter=new Warmup.Meter();
        (double,string)[] lines=[(2.67,"precompile: 83496 recipes listed, 4000 chosen, 300 already compiled, 3700 to compile, 0 without shaders"),
            (2.77,"precompile: translated 714 of 714 shaders (0 failed) and 0 quad mask variants in 0.1 s"),
            (4.78,"precompile: 0/3700 compiled, 0 made, 0 faulty, 0.0/s"),(6.79,"precompile: 0/3700 compiled, 0 made, 0 faulty, 0.0/s"),
            (10.84,"precompile: 1223/3700 compiled, 1223 made, 0 faulty, 151.5/s"),(12.85,"precompile: 3316/3700 compiled, 3316 made, 0 faulty, 329.0/s")];
        Check(meter.Now.Stage=="prepare" && meter.Now.Remaining==null,"Warm-up starts preparing");
        meter.Feed(lines[0].Item2,lines[0].Item1);
        Check(meter.Now is {Stage:"translate",Total:4000,Warm:300} && Math.Abs(meter.Now.Fraction-.075)<1e-9,"Plan read");
        Check(meter.Feed("precompile: translating 357/714 shaders",2.72) && meter.Now is {Stage:"translate",Message:"357 / 714"} && Math.Abs(meter.Now.Fraction-0.5)<1e-9,"Live shader translation progress");
        meter.Feed(lines[1].Item2,lines[1].Item1); meter.Feed(lines[2].Item2,lines[2].Item1); meter.Feed(lines[3].Item2,lines[3].Item1);
        Check(meter.Now is {Stage:"compile",Remaining:null},"No time before the first pipeline");
        meter.Feed(lines[4].Item2,lines[4].Item1);
        var first=meter.Now.Remaining;
        // The rate counts from the first finished pipeline, not from the workers' start.
        Check(first==null,"The first report starts the rate");
        meter.Feed(lines[5].Item2,lines[5].Item1);
        double left=meter.Now.Remaining??-1;
        Check(left>0 && left<10 && Math.Abs(meter.Now.Fraction-3616/4000.0)<1e-9,$"Remaining time from the recent rate {first} {meter.Now.Remaining}");
        meter.Feed("precompile: 3316/3700 compiled, 3316 made, 0 faulty, 200.0/s",16.9);
        Check(meter.Now.Remaining>left,"A stall raises the remaining time");
        Check(!meter.Feed("random log line",17) && !meter.Feed("precompile: 99999999999999999999/1 compiled, 0 made, 0 faulty, 1/s",17),"Other lines ignored");
        meter.Feed("precompile: workers finished 3700 records in 16.90 s",19.6);
        Check(meter.Now is {Stage:"merge",Done:3700,Remaining:0},"Merging after the workers");
        var warm=new Warmup.Meter();
        warm.Feed("precompile: 83496 recipes listed, 83496 chosen, 83496 already compiled, 0 to compile, 0 without shaders",3);
        Check(warm.Now is {Stage:"merge",Fraction:1},"Already warm: nothing to compile");
        Check(Warmup.Remaining(null).Length>0 && Warmup.Remaining(30)=="less than a minute" && Warmup.Remaining(600)=="about 10 min left" &&
            Warmup.Remaining(7260)=="about 2 h 1 min left" && Warmup.Remaining(double.PositiveInfinity)==Warmup.Remaining(null) &&
            Warmup.Remaining(1e12)=="more than a day left" && Warmup.Since(TimeSpan.FromSeconds(75))=="for 1:15 min","Remaining time text");

        // ---- The warm-up plan: Play's environment, the check script in front of the launch script.
        var script=c.At("cache","u6-warmup.ps1");
        var plan=c.WarmupPlan(script);
        var args=plan.Plan.ArgumentList;
        int file=args.IndexOf("-File");
        Check(file>0 && args[file+1]==script && args[file+2]=="-Launch" && args[file+3]==Path.Combine(c.LmbRoot,"bin","launch.ps1") &&
            !args.Contains("-Profile") && args.Contains("-NoAutoPreset") && args.Contains("-DataRoot") && plan.Plan.Environment["LARP_CACHE_DIR"]==Path.Combine(c.LmbRoot,"cache-v06") &&
            plan.Plan.Environment.ContainsKey("U6_PLAN_LARP_U6_OVERLAY"),"Warm-up runs Play's plan in check mode "+string.Join(' ',args));
        Check(c.WarmupPlan(script).Settings==plan.Settings && plan.Settings.Length==32,"Warm-up settings fingerprint stable");
        var hdr=c["hdr"];
        c["hdr"]=hdr=="1"?"0":"1";
        Check(c.WarmupPlan(script).Settings!=plan.Settings,"Other settings, other fingerprint");
        c["hdr"]=hdr;
        Check(c.WarmupPlan(script).Settings==plan.Settings,"Same settings again, same fingerprint");
        Check(Warmup.Script.Contains("CheckU6 = $true") && Warmup.Script.Contains("@env ") && !Warmup.Script.Contains("Start-Process") && !Warmup.Script.Contains("Invoke-"),"Check script starts nothing");
        Check(!Warmup.Possible(c.LmbRoot),"No warm-up before a game recorded its pipelines");
        Directory.CreateDirectory(Path.Combine(c.LmbRoot,"cache-v06","pipelines"));
        File.WriteAllText(Path.Combine(c.LmbRoot,"cache-v06","pipelines","created-pipelines.bin"),"list");
        Check(Warmup.Possible(c.LmbRoot) && !Warmup.IsWarm(c.LmbRoot,plan.Settings),"Warm-up offered once a list exists");

        // ---- The surfaces in the window.
        sh.Fit(1280,800);
        sh.Refresh();
        Check(sh.WindowButtons.Children.Count==3 && sh.FindName("GpuTool")==null,"GPU F3 button removed from window bar");
        Check(sh.UpdateStatus.IsVisible==sh.UpdateTitle.IsVisible && sh.UpdateStatus.Text=="Check updates","Idle sidebar offers a manual check");
        Check(sh.WarmupOffer.Visibility==Visibility.Visible && sh.WarmupCard.Visibility==Visibility.Collapsed,"Warm-up offered on the launcher page");
        Check(sh.WarmupOffer.Width>=sh.Play.Width && sh.WarmupOffer.Height>=40 && sh.WarmupMenu.Placement==System.Windows.Controls.Primitives.PlacementMode.Top,
            $"Warm-up button matches Play prominence ({sh.WarmupOffer.Width}x{sh.WarmupOffer.Height} vs Play {sh.Play.Width}x{sh.Play.Height}) and opens upward");
        Check(sh.WarmupFastWarn.Text.Contains("stutter",StringComparison.OrdinalIgnoreCase),"Fast build option shows English stutter warning");
        // Render the upward chooser card directly so visual QA can verify layout in both languages.
        sh.WarmupMenuSurface.Measure(new Size(sh.WarmupMenuSurface.Width,600));
        sh.WarmupMenuSurface.Arrange(new Rect(0,0,sh.WarmupMenuSurface.Width,sh.WarmupMenuSurface.DesiredSize.Height));
        sh.WarmupMenuSurface.UpdateLayout();
        File.WriteAllBytes(Path.Combine(output,"tools-warmup-menu-en.png"),Png(sh.WarmupMenuSurface,(int)sh.WarmupMenuSurface.Width,(int)Math.Ceiling(sh.WarmupMenuSurface.DesiredSize.Height)));
        // Tier selection: Fast vs Full produce distinct fingerprints and persist cleanly.
        var fullPlan=c.WarmupPlan(script,"full");
        var fastPlan=c.WarmupPlan(script,"essential");
        Check(fullPlan.Plan.Environment["LARP_PREWARM_TIER"]=="full" && fastPlan.Plan.Environment["LARP_PREWARM_TIER"]=="essential" &&
            fullPlan.Settings!=fastPlan.Settings,"Full and Fast warm-up plans set explicit tier and distinct fingerprints");
        Warmup.SaveTier(c.LmbRoot,"essential");
        Check(Warmup.SelectedTier(c.LmbRoot)=="essential" && c.PlayPlan().Environment["LARP_PREWARM_TIER"]=="essential","Saved Fast tier reaches PlayPlan");
        Warmup.SaveTier(c.LmbRoot,null);
        Check(Warmup.SelectedTier(c.LmbRoot)==null,"Clearing tier restores default");
        Check(sh.HeapTool.Visibility==(Hardware.HasNvidia?Visibility.Visible:Visibility.Collapsed),"Heap button in quick start with an NVIDIA card");
        if(Hardware.HasNvidia) {
            var prior=(sh.heap,sh.heapChecked,sh.heapBusy);
            sh.heapChecked=true;
            sh.heapBusy=false;
            foreach(var state in new NvidiaHeap.Status?[]{legacy,HeapSample(2048,2048,2048),HeapSample(2048,1024,0),null}) {
                sh.heap=state;
                sh.SyncHeapTool();
                bool visible=state?.U6.Managed==true;
                Check(sh.HeapSizeBadge.Visibility==(visible?Visibility.Visible:Visibility.Collapsed) &&
                    sh.HeapSize.Text==(visible?$"{state!.U6.Mb} MB":"") &&
                    System.Windows.Automation.AutomationProperties.GetName(sh.HeapTool).Contains(sh.HeapSize.Text),"Badge matches U6 only");
                if(state?.Ready==true){
                    sh.Render(Path.Combine(output,"heap-active.png"),1280,800);
                    sh.Render(Path.Combine(output,"heap-narrow.png"),1024,720);
                    sh.Fit(1280,800);
                }
            }
            // Run the click decision and UI refresh with a simulated UAC and driver response.
            var enabled=HeapSample(2048,2048,2048);
            var disabled=HeapSample(2048,0,0);
            sh.heap=legacy;
            int writes=0;
            void Toggle(NvidiaHeap.Status? read,NvidiaHeap.Outcome result) {
                Await(sh.ToggleHeap(sh.heap,read,before=>{
                    writes++;
                    Check(before.Remove==(result!=NvidiaHeap.Outcome.Set),"Click sends the expected profile operation");
                    NvidiaHeap.Status? now=result==NvidiaHeap.Outcome.Set?enabled:result==NvidiaHeap.Outcome.Removed?disabled:null;
                    return Task.FromResult((result,now));
                }));
                sh.SyncHeapTool();
            }
            Toggle(legacy,NvidiaHeap.Outcome.Set);
            Check(writes==1 && sh.HeapSize.Text=="2048 MB","First click enables U6 even with an existing Larp profile");
            Toggle(enabled,NvidiaHeap.Outcome.Declined);
            Check(writes==2 && sh.HeapSize.Text=="2048 MB","Declined elevation keeps the last confirmed value");
            Toggle(enabled,NvidiaHeap.Outcome.Removed);
            Check(writes==3 && sh.HeapSizeBadge.Visibility==Visibility.Collapsed,"Second confirmed click disables the profile");
            Toggle(enabled,NvidiaHeap.Outcome.Failed);
            Toggle(null,NvidiaHeap.Outcome.Failed);
            Check(writes==3 && sh.HeapSize.Text=="","Changed or missing read-back cannot invert an action");
            (sh.heap,sh.heapChecked,sh.heapBusy)=prior;
            sh.SyncHeapTool();
        }
        sh.Render(Path.Combine(output,"tools-offer.png"),1280,800);
        foreach(var (name,state) in new (string,Warmup.State)[]{
            ("prepare",new("prepare",0,0,0,0,null)),
            ("compile",new("compile",31000,83496,4300,(4300+31000)/83496.0,372)),
            ("done",new("done",79196,83496,4300,1,null,"4 min 12 s")),
            ("failed",new("failed",0,0,0,0,null,"The engine's check did not pass: Invalid U6 launch plan"))}) {
            sh.ShowWarmup(state);
            sh.Render(Path.Combine(output,$"tools-warmup-{name}.png"),1280,800);
            Check(sh.WarmupCard.Visibility==Visibility.Visible && sh.WarmupOffer.Visibility==Visibility.Collapsed,"Warm-up card "+name);
        }
        Check(sh.WarmupDetail.Text.Contains("Invalid U6 launch plan") && sh.WarmupPercent.Text=="","Failure shown");
        sh.ShowWarmup(new("translate",0,4000,300,0.5,null,"357 / 714"));
        Check(sh.WarmupTitle.Text=="TRANSLATING SHADERS" && sh.WarmupPercent.Text=="50 %" && sh.WarmupDetail.Text.Contains("357 / 714"),"Live translate card "+sh.WarmupDetail.Text);
        sh.ShowWarmup(new("compile",31000,83496,4300,(4300+31000)/83496.0,372));
        Check(sh.WarmupPercent.Text=="42 %" && sh.WarmupDetail.Text.Contains("35,300 / 83,496") && sh.WarmupDetail.Text.Contains("about 6 min left"),"Progress text "+sh.WarmupDetail.Text);
        sh.Render(Path.Combine(output,"tools-warmup-narrow.png"),900,620);
        sh.Render(Path.Combine(output,"tools-warmup-4k.png"),3840,2160);
        sh.HideWarmup();
        Check(sh.WarmupCard.Visibility==Visibility.Collapsed,"Card closes");
        CheckPrelaunchWarmup(output);
        sh.OpenReport();
        sh.Render(Path.Combine(output,"tools-report.png"),1280,800);
        sh.Render(Path.Combine(output,"tools-report-small.png"),900,620);
        sh.Fit(580,420);
        sh.Fit(1920,630);
        sh.Fit(3840,2160);
        Check(sh.ReportLayer.Visibility==Visibility.Visible && sh.ReportLayer.Children.Count==1,"Report card opens");
        sh.ShowReportPreview(BugReport.Show(payload,shown[..Math.Min(shown.Length,3000)]));
        sh.Render(Path.Combine(output,"tools-report-preview.png"),1280,800);
        sh.Fit(580,420);
        sh.Fit(1920,630);
        sh.ShowReportThanks("0123456789ab");
        sh.Render(Path.Combine(output,"tools-report-thanks.png"),1280,800);
        sh.CloseReport();
        Check(sh.ReportLayer.Visibility==Visibility.Collapsed,"Report card closes");
        Loc.German=true;
        sh.ApplyTexts();
        Check(sh.WarmupFastWarn.Text.Contains("Ruckler",StringComparison.OrdinalIgnoreCase),"Fast build option shows German stutter warning");
        sh.WarmupMenuSurface.Measure(new Size(sh.WarmupMenuSurface.Width,600));
        sh.WarmupMenuSurface.Arrange(new Rect(0,0,sh.WarmupMenuSurface.Width,sh.WarmupMenuSurface.DesiredSize.Height));
        sh.WarmupMenuSurface.UpdateLayout();
        File.WriteAllBytes(Path.Combine(output,"tools-warmup-menu-de.png"),Png(sh.WarmupMenuSurface,(int)sh.WarmupMenuSurface.Width,(int)Math.Ceiling(sh.WarmupMenuSurface.DesiredSize.Height)));
        sh.Render(Path.Combine(output,"tools-sidebar-de.png"),1280,800);
        sh.OpenReport();
        sh.Render(Path.Combine(output,"tools-report-de.png"),1280,800);
        sh.Fit(580,420);
        sh.reportText="Beim Start öffnet sich ein leeres Fenster.";
        if(BugReport.Origin!=null) {
            var offline=new Recorder(_=>Json(503,"{}"));
            try {
                BugReport.TestTransport=offline;
                sh.reportPreviewed=(payload,sh.ReportKey);
                Await(sh.SendReport(new TextBlock(),new Button()));
            } finally { BugReport.TestTransport=null; sh.reportPreviewed=null; }
            sh.Render(Path.Combine(output,"tools-report-error-de.png"),1280,630);
            var retry=FindButtons(sh.ReportLayer).OfType<Button>().Single(b=>b.Content as string=="Senden");
            Check(offline.Seen.Count==1 && retry.IsEnabled && sh.reportText.Length>0,"Retry available without editing the report");
        }
        sh.CloseReport();
        sh.reportText="";
        Loc.German=false;
        sh.ApplyTexts();
        sh.NightSwitch.IsChecked=false;
        sh.ShowWarmup(new("compile",31000,83496,4300,(4300+31000)/83496.0,372));
        sh.OpenReport();
        sh.Render(Path.Combine(output,"tools-light.png"),1280,800);
        sh.CloseReport();
        sh.HideWarmup();
        sh.NightSwitch.IsChecked=true;
        File.Delete(Path.Combine(c.LmbRoot,"cache-v06","pipelines","created-pipelines.bin"));
        sh.Refresh();
    }

    // Play prebuilds pipelines in the launcher when cold, awaits a matching running warm-up, restarts if
    // settings changed, aborts launch when cancelled or failed, and launches immediately when warm or on first run.
    static void CheckPrelaunchWarmup(string output) {
        var root=Path.Combine(output,"prelaunch-warmup-"+Guid.NewGuid().ToString("N"));
        var c=new Configuration(root);
        Directory.CreateDirectory(c.At("data","7952987A"));
        File.WriteAllText(c.At("options.ini"),"frame_rate = 60\n");
        File.WriteAllText(c.At("game-dir.txt"),root);
        File.WriteAllText(c.At("game_scarlett_master.exe"),"fixture");
        File.WriteAllText(FixtureEngine(c),"fixture");
        c.Load();
        string pipelines=Path.Combine(c.LmbRoot,"cache-v06","pipelines");
        Directory.CreateDirectory(pipelines);
        string catalog=Path.Combine(pipelines,"created-pipelines.bin");
        string stamp=Path.Combine(pipelines,Warmup.StampName);
        File.WriteAllText(catalog,"list");
        var sh=new Shell(c);
        int warmRuns=0, warmCancelled=0, launches=0;
        TaskCompletionSource<Warmup.State>? gate=null;
        var seenSettings=new List<string>();
        try {
            sh.Fit(1280,800);
            sh.LaunchTestRun=(started,_)=>{ launches++; started(); return Task.FromResult(0); };
            sh.WarmupTestRun=async (_,settings,report,ct)=>{
                warmRuns++;
                seenSettings.Add(settings);
                report(new("compile",50,100,0,.5,10));
                using var reg=ct.Register(()=>{ warmCancelled++; gate?.TrySetCanceled(ct); });
                var current=gate;
                if(current!=null)return await current.Task;
                return new("done",100,100,0,1,null,"1 s");
            };

            // 1. Cold cache with unsaved draft: saves first, disables Play ("Warming up …"), warms up, then launches.
            c["hdr"]="1";
            Check(c.Count==1,"Unsaved setting before Play");
            gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var play=sh.StartGameAsync(null);
            Check(c.Count==0 && c["hdr"]=="1","Play saves settings before checking/running warm-up");
            Check(sh.WarmingUp && sh.prelaunchWarmup && !sh.Play.IsEnabled && sh.PlayText.Text=="Warming up …" && launches==0,
                "Play disables itself and shows Warming up while prebuilding");
            gate.SetResult(new("done",100,100,0,1,null,"2 s"));
            Await(play,10);
            Check(warmRuns==1 && launches==1 && !sh.prelaunchWarmup && sh.Play.IsEnabled && sh.PlayText.Text=="Play" &&
                Warmup.IsWarm(c.LmbRoot,seenSettings[^1]),"Cold Play warmed up then launched");

            // 2. Already warm: launches immediately without starting another warm-up.
            gate=null;
            Await(sh.StartGameAsync(null),10);
            Check(warmRuns==1 && launches==2,"Warm Play launches immediately");

            // 3. Matching warm-up already running: Play awaits it instead of cancelling it.
            File.Delete(stamp);
            gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var bg=sh.StartWarmup();
            Check(sh.WarmingUp && warmRuns==2,"Background warm-up started");
            var joinPlay=sh.StartGameAsync(null);
            Check(warmRuns==2 && warmCancelled==0 && sh.prelaunchWarmup && !sh.Play.IsEnabled && sh.PlayText.Text=="Warming up …",
                "Play awaits matching running warm-up without cancelling");
            gate.SetResult(new("done",100,100,0,1,null,"2 s"));
            Await(joinPlay,10);
            Await(bg,10);
            Check(warmRuns==2 && warmCancelled==0 && launches==3,"Matching running warm-up finished and launched");

            // 4. Running warm-up with old settings + user changed setting before Play: cancels old, warms new, launches.
            File.Delete(stamp);
            var firstGate=new TaskCompletionSource<Warmup.State>(TaskCreationOptions.RunContinuationsAsynchronously);
            gate=firstGate;
            var staleBg=sh.StartWarmup();
            Check(sh.WarmingUp && warmRuns==3,"Stale warm-up running");
            c["hdr"]="0";
            var nextGate=new TaskCompletionSource<Warmup.State>(TaskCreationOptions.RunContinuationsAsynchronously);
            sh.WarmupTestRun=async (_,settings,report,ct)=>{
                warmRuns++;
                seenSettings.Add(settings);
                report(new("compile",50,100,0,.5,10));
                using var reg=ct.Register(()=>{ warmCancelled++; nextGate.TrySetCanceled(ct); });
                return await nextGate.Task;
            };
            var changedPlay=sh.StartGameAsync(null);
            Await(staleBg,10);
            Check(warmCancelled==1 && warmRuns==4 && seenSettings[^1]!=seenSettings[^2] && sh.prelaunchWarmup && !sh.Play.IsEnabled,
                "Stale warm-up cancelled and replaced with new settings fingerprint");
            nextGate.SetResult(new("done",100,100,0,1,null,"2 s"));
            Await(changedPlay,10);
            Check(launches==4 && Warmup.IsWarm(c.LmbRoot,seenSettings[^1]),"Fresh warm-up finished and launched");

            // 5. Cancelled during Play: aborts launch cleanly and notifies the user.
            File.Delete(stamp);
            var cancelGate=new TaskCompletionSource<Warmup.State>(TaskCreationOptions.RunContinuationsAsynchronously);
            sh.WarmupTestRun=async (_,settings,report,ct)=>{
                warmRuns++;
                report(new("compile",10,100,0,.1,20));
                using var reg=ct.Register(()=>cancelGate.TrySetCanceled(ct));
                return await cancelGate.Task;
            };
            var cancelledPlay=sh.StartGameAsync(null);
            Check(sh.WarmingUp && sh.prelaunchWarmup && !sh.Play.IsEnabled,"Prelaunch warm-up active before cancel");
            Click(sh.WarmupClose);
            Await(cancelledPlay,10);
            Check(launches==4 && !sh.prelaunchWarmup && sh.Play.IsEnabled && sh.Notice.Visibility==Visibility.Visible,
                "Cancelled warm-up aborts launch and informs the user");

            // 6. Failed during Play: aborts launch cleanly and keeps error on card.
            sh.WarmupTestRun=(_,_,_,_)=>Task.FromResult(new Warmup.State("failed",0,0,0,0,null,"simulated precompile failure"));
            Await(sh.StartGameAsync(null),10);
            Check(launches==4 && !sh.prelaunchWarmup && sh.Play.IsEnabled && sh.WarmupCard.Visibility==Visibility.Visible &&
                sh.WarmupDetail.Text.Contains("simulated precompile failure"),"Failed warm-up aborts launch and shows error");

            // 7. First-ever run (no created-pipelines.bin): launches immediately without warm-up.
            int beforeFirstRun=warmRuns;
            File.Delete(catalog);
            if(File.Exists(stamp))File.Delete(stamp);
            sh.Refresh();
            Await(sh.StartGameAsync(null),10);
            Check(warmRuns==beforeFirstRun && launches==5,"First run without pipeline catalog launches immediately");
        } finally {
            sh.WarmupTestRun=null;
            sh.LaunchTestRun=null;
            sh.Close();
        }
    }
}
#endif
