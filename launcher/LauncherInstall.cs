using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Coast;

internal sealed partial class LauncherInstall
{
    internal const string Single=@"Local\Ultimate6-Coast-Launcher";
    const string Name="Ultimate6.exe";
    const string Helper="Apply.exe";

    // Copy our running build, never the download, to do the swap after Windows
    // releases the single-file launcher. The helper accepts no paths or commands.
    internal static void HandOff(string root,bool restart) {
        var feed=new LauncherFeed(root);
        string current=Path.Combine(root,Name);
        string helper=Path.Combine(feed.Stage,Helper);
        if(!string.Equals(Environment.ProcessPath,current,StringComparison.OrdinalIgnoreCase) ||
           (File.GetAttributes(feed.Stage)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        File.Copy(current,helper,true);
        using var child=Process.Start(new ProcessStartInfo(helper){
            UseShellExecute=false,WorkingDirectory=feed.Stage,
            ArgumentList={"--finish-update",Environment.ProcessId.ToString(),restart?"restart":"close"}
        })??throw new IOException();
    }

    internal static int Finish(string parent,string action) {
        var stage=new DirectoryInfo(AppContext.BaseDirectory);
        if(stage.Name!=".u6-update" || stage.Parent==null || Path.GetFileName(Environment.ProcessPath)!=Helper ||
           !int.TryParse(parent,out var id) || id<=0 || action is not ("restart" or "close"))return 2;
        string root=stage.Parent.FullName;
        var feed=new LauncherFeed(root);
        string exe=Path.Combine(root,Name);
        try{
            try{
                using var owner=Process.GetProcessById(id);
                if(!owner.WaitForExit(30000))return 2;
            }catch(ArgumentException){ /* Already closed. */ }
            using var single=new Mutex(false,Single);
            try{if(!single.WaitOne(0))return 2;}
            catch(AbandonedMutexException){ /* The previous launcher owned the mutex until exit. */ }
            try{
                if(LauncherRelease.Hash(exe)!=LauncherRelease.Hash(Environment.ProcessPath!))return 2;
                Swap(root,ValidateInstall);
            }finally{single.ReleaseMutex();}
        }catch{
            try{File.WriteAllText(feed.Failure,"Update failed");}catch(IOException){}catch(UnauthorizedAccessException){}
            return 1;
        }
        if(action=="restart") {
            using var app=Process.Start(new ProcessStartInfo(exe){WorkingDirectory=root,UseShellExecute=false});
        }
        return 0;
    }

    [GeneratedRegex(@"(?im)^Launcher[ \t]+Ultimate6\.exe[ \t]*\r?\nSHA-256[ \t]+([a-f0-9]{64})[ \t]*\r?$")]
    private static partial Regex LauncherEntry();

    internal static void Swap(string root,Action<string> verify) {
        var feed=new LauncherFeed(root);
        var release=LauncherRelease.Read(File.ReadAllBytes(feed.Manifest));
        if(new Version(release.Version)<=LauncherRelease.Installed)throw new InvalidDataException();
        string exe=Path.Combine(root,Name), build=Path.Combine(root,"BUILD.txt");
        string previous=Path.Combine(feed.Stage,"previous.bin"), previousBuild=Path.Combine(feed.Stage,"previous-build.txt");
        string nextBuild=Path.Combine(feed.Stage,"new-build.txt");
        string original=File.ReadAllText(build);
        var hash=LauncherEntry().Match(original).Groups[1];
        if(!hash.Success || !hash.Value.Equals(LauncherRelease.Hash(exe),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var updated=original.Remove(hash.Index,hash.Length).Insert(hash.Index,release.Sha256.ToLowerInvariant());
        updated=Regex.Replace(updated,@"\A([^\r\n]*\bLauncher[ \t]+)\d+\.\d+\.\d+\b",
            "${1}"+release.Version);
        File.WriteAllText(nextBuild,updated,new UTF8Encoding(true));
        release.Validate(feed.Pending);
        File.Replace(feed.Pending,exe,previous);
        bool manifestUpdated=false;
        try{
            release.Validate(exe);
            if(File.ReadAllText(build)!=original)throw new IOException();
            File.Replace(nextBuild,build,previousBuild);
            manifestUpdated=true;
            verify(exe);
        }catch{
            File.Replace(previous,exe,null);
            if(manifestUpdated)File.Replace(previousBuild,build,null);
            throw;
        }
    }

    static void ValidateInstall(string path) {
        foreach(string arg in new[]{"--check","--check-lmb"}){
            using var check=Process.Start(new ProcessStartInfo(path){
                UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)!,ArgumentList={arg}
            })??throw new IOException();
            if(!check.WaitForExit(45000)){check.Kill();check.WaitForExit();throw new TimeoutException();}
            if(check.ExitCode!=0)throw new InvalidDataException();
        }
    }
}
