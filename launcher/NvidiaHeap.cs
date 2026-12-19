using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Coast;

// U6's nv-profile tool controls the shared NVIDIA shader heap (0x001ABC0F).
// Query is read-only. Each change requires Windows elevation and a fresh read-back.
internal static partial class NvidiaHeap
{
    // The programs of every engine the launcher starts: U6 (u6.exe), LMB (larp.exe and LMB's CPU builds) and VODKA.
    internal static readonly string[] Programs=["u6.exe","larp.exe","larp-znver5.exe","larp-alderlake.exe","vodka.exe"];
    internal sealed record Entry(int Mb,string? Profile) {
        internal bool Managed=>Profile=="Larp (shader heap)";
        internal bool External=>!Managed && Profile is not (null or "Base Profile");
    }
    internal sealed record Status(IReadOnlyDictionary<string,Entry> Heaps,int Wanted)
    {
        internal Entry U6=>Heaps["u6.exe"];
        internal bool Ready=>Programs.All(p=>Heaps[p].Managed && Heaps[p].Mb==Wanted);
        // Decide from U6 itself. A legacy larp.exe profile alone must never trigger removal.
        internal bool Remove=>U6.Managed && U6.Mb>=Wanted;
        // The helper would also write to an unrelated application profile, but cannot undo that.
        internal bool Blocked=>!Remove && Heaps.Values.Any(h=>h.External);
        internal bool Confirms(Status now)=>Remove
            ?now.Heaps.Values.All(h=>!h.Managed) && !now.U6.External
            :now.Wanted==Wanted && now.Ready;
    }

    // The tool accepts 1024 and 2048. The larger heap takes video memory: cards with 8 GB or less get 1024,
    // the rest the maximum of 2048 (setup.ps1 Get-WantedShaderHeapMb). Unknown memory: 2048, as there.
    internal static int Wanted(long memory)=>memory>0 && memory<=(long)(8.5*(1L<<30))?1024:2048;

    [GeneratedRegex("""^(?<exe>[A-Za-z0-9._-]+[.]exe): (?:profile "(?<profile>[^"\r\n]+)", )?shader heap (?:(?<mb>\d+) MiB|not set)(?: \([^\r\n]*\))?\r?$""",RegexOptions.Multiline|RegexOptions.CultureInvariant,250)]
    private static partial Regex HeapLine();

    // A missing line is not the same as the driver default. Never toggle on partial output.
    internal static Status? Parse(string output,int wanted) {
        var found=new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach(Match m in HeapLine().Matches(output)) {
                string exe=m.Groups["exe"].Value;
                if(!Programs.Contains(exe,StringComparer.OrdinalIgnoreCase))continue;
                int mb=0;
                if(m.Groups["mb"].Success && (!int.TryParse(m.Groups["mb"].Value,out mb) || mb<=0))return null;
                string? profile=m.Groups["profile"].Success?m.Groups["profile"].Value:null;
                if((mb>0)!=(profile!=null) || !found.TryAdd(exe,new(mb,profile)))return null;
            }
        } catch(RegexMatchTimeoutException) { return null; }
        return found.Count==Programs.Length?new(found,wanted):null;
    }

    static IEnumerable<string> ExtraPrograms()=>Programs.Skip(1).SelectMany(p=>new[]{"--exe",p});

    static ProcessStartInfo Tool(string larp,IEnumerable<string> args) {
        var start=new ProcessStartInfo(larp){WorkingDirectory=Path.GetDirectoryName(larp)!,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var k in start.Environment.Keys.Where(k=>new[]{"LARP_","VODKA_","U6_"}.Any(p=>k.StartsWith(p,StringComparison.OrdinalIgnoreCase))).ToArray())
            start.Environment.Remove(k);
        foreach(var a in args)start.ArgumentList.Add(a);
        return start;
    }

    // Read-only: what the driver profile holds for each program now.
    internal static async Task<Status?> Query(string larp,CancellationToken cancel=default) {
        if(!File.Exists(larp) || !Hardware.HasNvidia)return null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var process=Process.Start(Tool(larp,["nv-profile",..ExtraPrograms()]))??throw new IOException("nv-profile");
        try {
            var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var text=await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return process.ExitCode==0?Parse(text,Wanted(Hardware.NvidiaMemory)):null;
        } catch(OperationCanceledException) {
            try{ process.Kill(true); }catch(Exception e) when(e is InvalidOperationException or Win32Exception){ }
            throw;
        }
    }

    // The engine's program and every library it loads from its own folder, each checked against the package's
    // U6.sha256 and held open (others may read, but not write, rename or delete) until the elevated run ends:
    // nothing can be swapped between the check and the start. A library the list does not name is refused.
    // (U6.sha256 sits in the same user folder; like the engine's own launcher this protects against a swapped
    // or planted file, not against a program that already runs as this user and rewrites both.)
    internal sealed class Lease(string tool,List<FileStream> held):IDisposable
    {
        internal string Tool=>tool;
        public void Dispose(){ foreach(var f in held)f.Dispose(); held.Clear(); }
    }

    internal static Lease? Trusted(string engineRoot) {
        var held=new List<FileStream>();
        try {
            string bin=Path.Combine(engineRoot,"bin"), sums=Path.Combine(engineRoot,"U6.sha256"), u6=Path.Combine(bin,"u6.exe");
            if(!File.Exists(u6) || !File.Exists(sums))return null;
            var listed=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var line in File.ReadLines(sums))
                if(line.Length>66 && line[64]==' ')listed[line[66..].Trim().Replace('/','\\')]=line[..64];
            var files=new List<string>{u6};
            files.AddRange(Directory.GetFiles(bin,"*.dll"));
            if(Directory.Exists(Path.Combine(bin,"D3D12")))files.AddRange(Directory.GetFiles(Path.Combine(bin,"D3D12"),"*.dll"));
            foreach(var path in files) {
                string relative=Path.GetRelativePath(engineRoot,path);
                if(!listed.TryGetValue(relative,out var expected)){ Release(); return null; }
                var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                held.Add(file);
                if(!Convert.ToHexString(SHA256.HashData(file)).Equals(expected,StringComparison.OrdinalIgnoreCase)){ Release(); return null; }
                file.Position=0;
            }
            return new Lease(u6,held);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) { Release(); return null; }
        void Release(){ foreach(var f in held)f.Dispose(); held.Clear(); }
    }

    internal enum Outcome { Set, Removed, Declined, Failed }

    internal static string ChangeArguments(Status before) {
        if(before.Blocked || before.Wanted is not (1024 or 2048))throw new InvalidOperationException();
        return before.Remove?"nv-profile --remove":
            string.Join(' ',new[]{"nv-profile","--mb",before.Wanted.ToString(System.Globalization.CultureInfo.InvariantCulture)}.Concat(ExtraPrograms()));
    }

    // One Windows prompt; the tool's console shows for a moment (an elevated program started hidden is what
    // antivirus heuristics look for). Afterwards the profile is read again: only a confirmed size counts.
    internal static async Task<(Outcome Result,Status? Now)> Apply(string larp,Status before) {
        var start=new ProcessStartInfo(larp){UseShellExecute=true,Verb="runas",WorkingDirectory=Path.GetDirectoryName(larp)!,
            WindowStyle=ProcessWindowStyle.Minimized};
        // Plain tokens only (no spaces or quotes), so one argument string is exact.
        start.Arguments=ChangeArguments(before);
        int exitCode;
        try {
            using var process=Process.Start(start);
            if(process==null)return (Outcome.Failed,null);
            // The tool needs a second; a prompt left open is not waited for forever.
            using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch(OperationCanceledException) { return (Outcome.Failed,null); }
            exitCode=process.ExitCode;
        } catch(Win32Exception e) when(e.NativeErrorCode==1223) {
            return (Outcome.Declined,null);
        } catch(Win32Exception) {
            return (Outcome.Failed,null);
        }
        var now=await Query(larp).ConfigureAwait(false);
        if(exitCode!=0 || now==null || !before.Confirms(now))return (Outcome.Failed,now);
        return (before.Remove?Outcome.Removed:Outcome.Set,now);
    }
}
