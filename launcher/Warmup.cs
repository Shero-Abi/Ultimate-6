using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using static Coast.Loc;

namespace Coast;

// Pipeline warm-up in the launcher: the engine's own `u6.exe precompile` builds every pipeline earlier runs
// recorded (cache-v06\pipelines\created-pipelines.bin) into the shader cache the game reads, before Play.
// The game then finds them instead of building them at its start.
//
// The cache only helps when it is built with exactly the game's settings: the engine keys its entries by the
// translated shaders, and those follow the engine's environment. So the launcher first runs the engine's own
// launch script in its check mode (-CheckU6: everything Play does up to the start of the game, nothing
// started, no file of the player changed) and takes the environment the script leaves behind; precompile
// runs with that environment, the game's tier (LARP_PREWARM_TIER) and the game's cache folder.
//
// All processes (the tool and its worker processes) live in one job object: Cancel, Play, closing the launcher
// or a crash of the launcher ends them together. Runs at normal priority so precompile finishes at full speed
// without being throttled onto E-cores while the player waits.
// An interrupted run loses nothing: the engine merges what its workers finished at the next run.
internal sealed partial class Warmup : IDisposable
{
    internal const string StampName="u6-warmup.txt";
    internal const string TierName="u6-warmup-tier.txt";
    internal sealed record State(string Stage,long Done,long Total,long Warm,double Fraction,double? Remaining,string? Message=null)
    {
        internal bool Running=>Stage is "prepare" or "translate" or "compile" or "merge";
    }

    // The engine's launch script in its check mode, then the environment it leaves (names and values in base64).
    internal const string Script="""
        # Ultimate 6 launcher: the game's environment for the pipeline warm-up. Runs the engine's launch script in
        # its check mode (nothing is started, no setting is changed) and prints the environment it leaves.
        param([string]$Launch,[string]$DataRoot,[switch]$NoAutoPreset,[string]$Preset='',[switch]$SeriesS,[switch]$Intro)
        $ErrorActionPreference = 'Stop'
        $a = @{ DataRoot = $DataRoot; CheckU6 = $true }
        if ($NoAutoPreset) { $a.NoAutoPreset = $true }
        if ($Preset) { $a.Profile = $Preset }
        if ($SeriesS) { $a.SeriesS = $true }
        if ($Intro) { $a.Intro = $true }
        & $Launch @a
        if ($LASTEXITCODE -ne 0) { exit 20 }
        $utf8 = [Text.Encoding]::UTF8
        foreach ($v in Get-ChildItem env:) {
            [Console]::Out.WriteLine('@env ' + [Convert]::ToBase64String($utf8.GetBytes($v.Name)) + ' ' + [Convert]::ToBase64String($utf8.GetBytes([string]$v.Value)))
        }
        exit 0
        """;

    // Reads the tool's lines into progress. The tool reports every 2 s; the remaining time follows a smoothed
    // rate of the last reports (a stall raises it), never the tool's own average since its start.
    internal sealed partial class Meter
    {
        [GeneratedRegex(@"^precompile: (\d+) recipes listed, (\d+) chosen, (\d+) already compiled, (\d+) to compile",RegexOptions.CultureInvariant,250)]
        private static partial Regex Planned();
        [GeneratedRegex(@"^precompile: translating (\d+)/(\d+) shaders",RegexOptions.CultureInvariant,250)]
        private static partial Regex Translating();
        [GeneratedRegex(@"^precompile: (\d+)/(\d+) compiled, (\d+) made, (\d+) faulty",RegexOptions.CultureInvariant,250)]
        private static partial Regex Compiled();
        [GeneratedRegex(@"^precompile: compiled=(\d+) made=(\d+) skipped_warm=(\d+) faulty_skipped=(\d+)",RegexOptions.CultureInvariant,250)]
        private static partial Regex Summary();
        internal string Stage="prepare";
        internal long Chosen,Warm,Pending,Done,TranslatedDone,TranslatedTotal;
        internal double? Rate;
        double lastTime; long lastDone; bool moving;

        internal State Now {
            get {
                double frac=0;
                if(Stage=="translate" && TranslatedTotal>0)
                    frac=Math.Clamp(TranslatedDone/(double)TranslatedTotal,0,1);
                else if(Chosen>0)
                    frac=Math.Clamp((Warm+Done)/(double)Chosen,0,1);
                string? msg=Stage=="translate" && TranslatedTotal>0?$"{TranslatedDone:N0} / {TranslatedTotal:N0}":null;
                return new(Stage,Done,Chosen,Warm,frac,
                    Stage=="compile" && Rate is >0 && Pending>Done?(Pending-Done)/Rate.Value:Stage=="merge"?0:null,msg);
            }
        }

        internal bool Feed(string line,double seconds) {
            try {
                if(Planned().Match(line) is {Success:true} p) {
                    Chosen=long.Parse(p.Groups[2].Value,CultureInfo.InvariantCulture);
                    Warm=long.Parse(p.Groups[3].Value,CultureInfo.InvariantCulture);
                    Pending=long.Parse(p.Groups[4].Value,CultureInfo.InvariantCulture);
                    TranslatedDone=0; TranslatedTotal=0;
                    Stage=Pending==0?"merge":"translate";
                    return true;
                }
                if(Translating().Match(line) is {Success:true} tr) {
                    Stage="translate";
                    TranslatedDone=long.Parse(tr.Groups[1].Value,CultureInfo.InvariantCulture);
                    TranslatedTotal=long.Parse(tr.Groups[2].Value,CultureInfo.InvariantCulture);
                    return true;
                }
                if(line.StartsWith("precompile: translated ",StringComparison.Ordinal)) {
                    Stage="compile"; lastTime=seconds; lastDone=0;
                    return true;
                }
                if(Compiled().Match(line) is {Success:true} c) {
                    Stage="compile";
                    Done=Math.Min(long.Parse(c.Groups[1].Value,CultureInfo.InvariantCulture),Pending>0?Pending:long.MaxValue);
                    double span=seconds-lastTime;
                    // The workers start for a few seconds before the first pipeline: the rate counts from there.
                    if(!moving) {
                        if(Done>lastDone){ moving=true; lastTime=seconds; lastDone=Done; }
                    } else if(span>.5) {
                        double rate=(Done-lastDone)/span;
                        Rate=Rate is double r?.2*rate+.8*r:rate;
                        lastTime=seconds; lastDone=Done;
                    }
                    return true;
                }
                if(line.StartsWith("precompile: workers finished",StringComparison.Ordinal)) {
                    Stage="merge"; Done=Pending;
                    return true;
                }
                if(Summary().IsMatch(line)) {
                    Stage="merge"; Done=Pending;
                    return true;
                }
            } catch(Exception e) when(e is RegexMatchTimeoutException or FormatException or OverflowException) { }
            return false;
        }
    }

    internal static string Remaining(double? seconds) {
        if(seconds is not double s || double.IsNaN(s) || double.IsInfinity(s))return T("estimating time …","Zeit wird geschätzt …");
        if(s<45)return T("less than a minute","unter 1 Min.");
        if(s>=24*3600)return T("more than a day left","noch über 1 Tag");
        var minutes=(int)Math.Round(s/60);
        if(minutes<90)return string.Format(T("about {0} min left","noch ca. {0} Min."),minutes);
        return string.Format(T("about {0} h {1} min left","noch ca. {0} Std. {1} Min."),minutes/60,minutes%60);
    }

    // Before the first pipeline there is no rate: the card shows how long the step has been running instead.
    internal static string Since(TimeSpan t)=>t.TotalMinutes>=1?string.Format(T("for {0}:{1:00} min","seit {0}:{1:00} Min."),(int)t.TotalMinutes,t.Seconds):string.Format(T("for {0} s","seit {0} s"),Math.Max(0,(int)t.TotalSeconds));
    internal static string Elapsed(TimeSpan t)=>t.TotalMinutes>=1?string.Format(T("{0} min {1} s","{0} Min. {1} s"),(int)t.TotalMinutes,t.Seconds):string.Format(T("{0} s","{0} s"),Math.Max(1,(int)t.TotalSeconds));

    static string Catalog(string engineRoot)=>Path.Combine(engineRoot,"cache-v06","pipelines","created-pipelines.bin");
    // Only after a game has run once is there a list of pipelines to build.
    internal static bool Possible(string engineRoot)=>File.Exists(Catalog(engineRoot)) && File.Exists(Path.Combine(engineRoot,"bin","u6.exe"));

    // What a finished warm-up covered: the list, the engine and the settings the environment came from.
    static string Fingerprint(string engineRoot,string settings) {
        var list=new FileInfo(Catalog(engineRoot));
        var u6=new FileInfo(Path.Combine(engineRoot,"bin","u6.exe"));
        // A new graphics driver compiles anew: the adapters and their driver versions count too.
        string adapters=string.Join(" | ",Hardware.Adapters.Select(a=>a.Name+" "+a.Driver));
        return $"list={list.Length}:{list.LastWriteTimeUtc.Ticks}\nengine={u6.Length}:{u6.LastWriteTimeUtc.Ticks}\nsettings={settings}\nadapters={adapters}\n";
    }
    static string StampPath(string engineRoot)=>Path.Combine(engineRoot,"cache-v06","pipelines",StampName);
    static string TierPath(string engineRoot)=>Path.Combine(engineRoot,"cache-v06","pipelines",TierName);
    internal static string? SelectedTier(string engineRoot) {
        try {
            if(!File.Exists(TierPath(engineRoot)))return null;
            return File.ReadAllText(TierPath(engineRoot)).Trim().ToLowerInvariant() switch {
                "essential" or "fast"=>"essential",
                "full"=>"full",
                _=>null
            };
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return null; }
    }
    internal static void SaveTier(string engineRoot,string? tier) {
        string path=TierPath(engineRoot), temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            if(tier is not ("essential" or "full")){
                if(File.Exists(path))File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp,tier+"\n");
            File.Move(temp,path,true);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
            try{ File.Delete(temp); }catch(Exception c) when(c is IOException or UnauthorizedAccessException){ }
        }
    }
    internal static bool IsWarm(string engineRoot,string settings) {
        try { return Possible(engineRoot) && File.Exists(StampPath(engineRoot)) && File.ReadAllText(StampPath(engineRoot))==Fingerprint(engineRoot,settings); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return false; }
    }
    internal static void Stamp(string engineRoot,string settings) {
        string path=StampPath(engineRoot), temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { File.WriteAllText(temp,Fingerprint(engineRoot,settings)); File.Move(temp,path,true); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { try{ File.Delete(temp); }catch(Exception c) when(c is IOException or UnauthorizedAccessException){ } }
    }

    // ---- Job object: the tool and every worker it starts end together.
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits { public long PerProcessUserTimeLimit,PerJobUserTimeLimit; public uint LimitFlags; public nuint MinimumWorkingSetSize,MaximumWorkingSetSize; public uint ActiveProcessLimit; public nuint Affinity; public uint PriorityClass,SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong ReadOperationCount,WriteOperationCount,OtherOperationCount,ReadTransferCount,WriteTransferCount,OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits { public BasicLimits Basic; public IoCounters Io; public nuint ProcessMemoryLimit,JobMemoryLimit,PeakProcessMemoryUsed,PeakJobMemoryUsed; }
    [DllImport("kernel32.dll",EntryPoint="CreateJobObjectW",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job,int kind,ref ExtendedLimits info,int size);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool TerminateJobObject(SafeFileHandle job,uint exitCode);
    [StructLayout(LayoutKind.Sequential)]
    struct Accounting { public long TotalUserTime,TotalKernelTime,ThisPeriodTotalUserTime,ThisPeriodTotalKernelTime; public uint TotalPageFaultCount,TotalProcesses,ActiveProcesses,TotalTerminatedProcesses; }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job,int kind,out Accounting info,int size,IntPtr returned);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool IsProcessInJob(IntPtr process,SafeFileHandle job,out bool result);
    const int BasicAccountingInformation=1;

    // True when `process` is our own precompile tool or one of its workers (not a running game).
    internal bool Owns(Process process) {
        try { return !job.IsClosed && !job.IsInvalid && IsProcessInJob(process.Handle,job,out bool inside) && inside; }
        catch(Exception e) when(e is Win32Exception or InvalidOperationException or ObjectDisposedException) { return false; }
    }

    // How many of the tool's processes are still alive (workers included); -1 if the job cannot say.
    int Alive=>QueryInformationJobObject(job,BasicAccountingInformation,out var info,Marshal.SizeOf<Accounting>(),IntPtr.Zero)?(int)info.ActiveProcesses:-1;

    // Waits until the last process of the job has ended, so the game finds neither a worker nor a held cache.
    internal bool WaitEmpty(TimeSpan limit) {
        var until=DateTime.UtcNow+limit;
        while(Alive>0) {
            if(DateTime.UtcNow>until)return false;
            Thread.Sleep(50);
        }
        return true;
    }
    const uint KillOnClose=0x2000;
    const int ExtendedLimitInformation=9;

    static SafeFileHandle Job() {
        var job=CreateJobObject(IntPtr.Zero,null);
        if(job.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
        var info=new ExtendedLimits{Basic=new BasicLimits{LimitFlags=KillOnClose}};
        if(!SetInformationJobObject(job,ExtendedLimitInformation,ref info,Marshal.SizeOf<ExtendedLimits>())) {
            var error=new Win32Exception(Marshal.GetLastWin32Error());
            job.Dispose();
            throw error;
        }
        return job;
    }

    readonly SafeFileHandle job=Job();
    readonly CancellationTokenSource stop=new();
    readonly string engineRoot,log;
    readonly ProcessStartInfo check;
    readonly string settings;
    readonly string? tierOverride;
    internal string Settings=>settings;
    internal readonly DateTime Started=DateTime.UtcNow;
    internal State Last { get; private set; }=new("prepare",0,0,0,0,null);
    internal bool Cancelled=>stop.IsCancellationRequested;

    // `check` is the engine's Play plan with the launch script swapped for Script (Configuration.WarmupPlan).
    internal Warmup(string engineRoot,ProcessStartInfo check,string settings,string log,string? tierOverride=null) {
        this.engineRoot=engineRoot; this.check=check; this.settings=settings; this.log=log; this.tierOverride=tierOverride;
    }

    static string Strip(string line)=>Regex.Replace(line,@"\x1B\[[0-9;?]*[ -/]*[@-~]","");

    // The engine's own start lock ("one start at a time", launch.ps1): held for the whole warm-up, so no game
    // starts from any launcher or script meanwhile. A mutex belongs to its thread: one thread takes, holds and
    // releases it.
    // launch.ps1 does not wait for the lock (a held one stops the start at once), so Dispose returns only
    // once the lock is really free again: Play right after a stopped warm-up must find it free.
    sealed class StartLock:IDisposable
    {
        readonly ManualResetEventSlim taken=new(), release=new(), released=new();
        bool held;
        internal StartLock() {
            new Thread(()=>{
                try {
                    using var mutex=new Mutex(false,@"Local\larp-start");
                    try { held=mutex.WaitOne(0); } catch(AbandonedMutexException) { held=true; }
                    taken.Set();
                    if(!held)return;
                    release.Wait();
                    mutex.ReleaseMutex();
                } finally { taken.Set(); released.Set(); }
            }){IsBackground=true,Name="U6 warm-up start lock"}.Start();
            taken.Wait();
        }
        internal bool Held=>held;
        public void Dispose(){ release.Set(); released.Wait(TimeSpan.FromSeconds(5)); }
    }

    internal async Task<State> Run(IProgress<State> progress) {
        var watch=Stopwatch.StartNew();
        void Report(State s){ Last=s; progress.Report(s); }
        Report(Last);
        TextWriter output=TextWriter.Null;
        using var start=new StartLock();
        try {
            if(!start.Held)
                return Finish(Report,new("failed",0,0,0,0,null,T("Ultimate 6 is starting or running. Warm up when the game is closed.","Ultimate 6 startet oder läuft gerade. Vorwärmen geht, wenn das Spiel geschlossen ist.")));
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            output=TextWriter.Synchronized(new StreamWriter(new FileStream(log,FileMode.Create,FileAccess.Write,FileShare.Read),new UTF8Encoding(false)){AutoFlush=true});
            // 1. The game's environment from the engine's own script.
            var environment=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var errors=new StringBuilder();
            using(var script=Start(check)) {
                var lines=Lines(script.StandardOutput,line=>{
                    if(line.StartsWith("@env ",StringComparison.Ordinal)) {
                        var parts=line.Split(' ');
                        if(parts.Length==3)environment[Decode(parts[1])]=Decode(parts[2]);
                    } else output.WriteLine("check: "+Strip(line));
                });
                var failures=Lines(script.StandardError,line=>{ errors.AppendLine(Strip(line)); output.WriteLine("check! "+Strip(line)); });
                using var limit=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                limit.CancelAfter(TimeSpan.FromMinutes(3));
                await script.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                await Task.WhenAll(lines,failures).ConfigureAwait(false);
                if(script.ExitCode!=0 || environment.Count==0)
                    return Finish(Report,new("failed",0,0,0,0,null,T("The engine's check did not pass: ","Die Prüfung der Engine ist fehlgeschlagen: ")+
                        (errors.ToString().Split('\n').Select(l=>l.Trim()).FirstOrDefault(l=>l.Length>0)??"exit "+script.ExitCode)));
            }
            string cache=environment.GetValueOrDefault("LARP_CACHE_DIR")??"";
            string expected=Path.Combine(engineRoot,"cache-v06");
            if(!string.Equals(Path.GetFullPath(cache.Length>0?cache:"."),expected,StringComparison.OrdinalIgnoreCase))
                return Finish(Report,new("failed",0,0,0,0,null,T("The engine chose another shader cache.","Die Engine hat einen anderen Shader-Cache gewählt.")));
            string tier=tierOverride is "essential" or "full"?tierOverride:
                environment.GetValueOrDefault("LARP_PREWARM_TIER")?.Trim().ToLowerInvariant() is "essential" or "fast"?"essential":"full";
            output.WriteLine($"tier {tier}, cache {expected}");

            // 2. The engine's tool with exactly that environment.
            var tool=new ProcessStartInfo(Path.Combine(engineRoot,"bin","u6.exe")){WorkingDirectory=engineRoot,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
            tool.Environment.Clear();
            foreach(var (k,v) in environment)tool.Environment[k]=v;
            foreach(var a in new[]{"precompile","--cache-dir",expected,"--tier",tier})tool.ArgumentList.Add(a);
            var meter=new Meter();
            string? failure=null;
            using var process=Start(tool);
            var lastReport=TimeSpan.Zero;
            var reading=Lines(process.StandardOutput,line=>{
                line=Strip(line);
                output.WriteLine(line);
                if(line.StartsWith("Error:",StringComparison.Ordinal))failure=line[6..].Trim();
                if(meter.Feed(line,watch.Elapsed.TotalSeconds))Report(meter.Now);
            });
            var logging=Lines(process.StandardError,line=>{
                line=Strip(line);
                output.WriteLine(line);
                if(line.StartsWith("Error:",StringComparison.Ordinal))failure=line[6..].Trim();
            });
            try { await process.WaitForExitAsync(stop.Token).ConfigureAwait(false); }
            catch(OperationCanceledException) { End(process); }
            await Task.WhenAll(reading,logging).ConfigureAwait(false);
            if(stop.IsCancellationRequested)return Finish(Report,meter.Now with{Stage="cancelled",Remaining=null});
            if(process.ExitCode!=0)
                return Finish(Report,meter.Now with{Stage="failed",Remaining=null,Message=failure??$"exit {process.ExitCode}"});
            Stamp(engineRoot,settings);
            return Finish(Report,meter.Now with{Stage="done",Fraction=1,Done=meter.Pending,Remaining=null,Message=Elapsed(watch.Elapsed)});
        } catch(OperationCanceledException) when(stop.IsCancellationRequested) {
            return Finish(Report,Last with{Stage="cancelled",Remaining=null});
        } catch(Exception e) when(e is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException or FormatException) {
            return Finish(Report,Last with{Stage="failed",Remaining=null,Message=e.Message});
        } finally {
            // Nothing of the tool outlives the run (a stopped run ends its workers too).
            if(stop.IsCancellationRequested || Last.Stage!="done")TerminateJobObject(job,1);
            await Task.Run(()=>WaitEmpty(TimeSpan.FromSeconds(20))).ConfigureAwait(false);
            output.WriteLine($"end after {watch.Elapsed:g}: {Last.Stage} {Last.Message}");
            await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    static State Finish(Action<State> report,State s){ report(s); return s; }
    static string Decode(string part)=>Encoding.UTF8.GetString(Convert.FromBase64String(part));

    Process Start(ProcessStartInfo start) {
        stop.Token.ThrowIfCancellationRequested();
        var process=Process.Start(start)??throw new IOException("start");
        // Before the tool starts its workers (it plans for seconds first); they join the job by themselves.
        if(!AssignProcessToJobObject(job,process.Handle)) {
            End(process);
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return process;
    }

    static async Task Lines(StreamReader reader,Action<string> each) {
        while(await reader.ReadLineAsync().ConfigureAwait(false) is string line)each(line);
    }

    void End(Process process) {
        TerminateJobObject(job,1);
        try { if(!process.WaitForExit(10000))process.Kill(true); } catch(Exception e) when(e is Win32Exception or InvalidOperationException) { }
    }

    // Ends the tool and its workers now and waits for them (the game must not start while they hold the cache).
    internal void Cancel() {
        if(!stop.IsCancellationRequested)stop.Cancel();
        TerminateJobObject(job,1);
    }

    // For a start that cannot await (Online, closing): end everything and wait until the last process is gone.
    internal bool CancelAndWait(TimeSpan limit) {
        Cancel();
        return WaitEmpty(limit);
    }

    public void Dispose() {
        Cancel();
        job.Dispose();
        stop.Dispose();
    }
}
