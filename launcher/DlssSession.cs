using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Coast.Loc;

namespace Coast;

// DLLs can load before the game's entry point. Never place providers beside the normal
// engine or SixM. Use a stable executable path so the driver sees the same game each time.
internal sealed class DlssSession : IDisposable, IAsyncDisposable
{
    readonly string logs;
    string root;
    SafeFileHandle? lease;
    string? owner;
    bool prepared;
    int disposed;
    internal static string PathFor(string packages)=>Path.Combine(packages,"Session-1.0.8");
    DlssSession(string source,string staging) { logs=Path.Combine(source,"logs");root=staging; }

    // Keep an exclusive handle for the entire session, including F2 successors. Bind the
    // marker to the actual volume and file IDs. A copied marker must not grant ownership.
    [StructLayout(LayoutKind.Sequential)]
    struct Identity {
        public uint Attributes,CreatedLow,CreatedHigh,AccessLow,AccessHigh,WriteLow,WriteHigh;
        public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out Identity info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,FileShare share,nint security,
        FileMode mode,uint flags,nint template);
    const uint OpenLink=0x00200000,DirectoryHandle=0x02000000,ReadAccess=0x80000000,WriteAccess=0x40000000;
    static IOException Retain()=>new(T(
        "DLSS 5 Beta session is busy or its ownership could not be verified. No files replaced.",
        "DLSS 5 Beta ist belegt oder die Sitzung kann nicht sicher zugeordnet werden. Keine Dateien ersetzt."));

    static string IdentityOf(SafeFileHandle file) {
        if(file.IsInvalid || !GetFileInformationByHandle(file,out var id) || (id.IndexHigh|id.IndexLow)==0 ||
           (id.Attributes&(uint)FileAttributes.ReparsePoint)!=0 ||
           ((id.Attributes&(uint)FileAttributes.Directory)==0 && id.Links!=1))throw Retain();
        return $"{id.Volume:X8}{id.IndexHigh:X8}{id.IndexLow:X8}{id.CreatedHigh:X8}{id.CreatedLow:X8}";
    }

    string Owner(string folder,bool create=false) {
        using var dir=CreateFileW(folder,0,FileShare.ReadWrite,0,FileMode.Open,DirectoryHandle|OpenLink,0);
        string prefix="U6-DLSS5/1|"+IdentityOf(lease!)+"|"+IdentityOf(dir);
        using var marker=CreateFileW(Path.Combine(folder,".u6-session"),create?WriteAccess:ReadAccess,FileShare.None,
            0,create?FileMode.CreateNew:FileMode.Open,OpenLink,0);
        string id=prefix+"|"+IdentityOf(marker);
        byte[] bytes=Encoding.ASCII.GetBytes(id);
        if(create){
            RandomAccess.Write(marker,bytes,0);
            RandomAccess.FlushToDisk(marker);
        }else{
            byte[] actual=new byte[bytes.Length];
            if(RandomAccess.GetLength(marker)!=actual.Length || RandomAccess.Read(marker,actual,0)!=actual.Length ||
                !actual.AsSpan().SequenceEqual(bytes))throw Retain();
        }
        return id;
    }

    void Recover(string live) {
        string id=Owner(live);
        // The script's mutex also covers the interval before the first game process starts.
        using var launch=new Mutex(false,@"Local\larp-start");
        try{if(!launch.WaitOne(0))throw Retain();}catch(AbandonedMutexException){}
        try{
            CheckTree(live);
            WaitForGame(Path.Combine(live,"bin","u6.exe"),recovering:true);
            if(Owner(live)!=id)throw Retain();
            // A crash can leave unknown files. Preserve the entire old tree for inspection.
            Directory.Move(live,live+".recovered-"+Guid.NewGuid().ToString("N"));
        }finally{launch.ReleaseMutex();}
    }

    internal static DlssSession? Prepare(ProcessStartInfo start,string packages,DlssBeta.Plan? p) {
        if(p is not { Staged:true })return null;
        if(p.Problem!=null)throw new IOException(p.Problem);
        string engine=start.WorkingDirectory;
        int script=start.ArgumentList.IndexOf("-File")+1;
        if(script==0 || script>=start.ArgumentList.Count || start.ArgumentList[script]!=Path.Combine(engine,"bin","launch.ps1"))
            throw new InvalidDataException("DLSS 5 Beta");
        packages=Path.GetFullPath(packages);
        for(var dir=new DirectoryInfo(packages);dir!=null;dir=dir.Parent)DlssProvider.RejectLink(dir.FullName);
        string live=PathFor(packages);
        var session=new DlssSession(engine,live+".preparing-"+Guid.NewGuid().ToString("N"));
        try {
            session.lease=CreateFileW(live+".lock",ReadAccess|WriteAccess,FileShare.None,0,FileMode.OpenOrCreate,OpenLink,0);
            _=IdentityOf(session.lease);
            if(RandomAccess.GetLength(session.lease)!=0 || File.Exists(live))throw Retain();
            if(Directory.Exists(live))session.Recover(live);
            Directory.CreateDirectory(session.root);
            session.owner=session.Owner(session.root,create:true);
            DlssProvider.CopyEngine(engine,session.root);
            DlssProvider.Install(packages,Path.Combine(session.root,"bin"),p);
            CheckTree(session.root);
            if(session.Owner(session.root)!=session.owner)throw Retain();
            Directory.Move(session.root,live);
            session.root=live;
            session.prepared=true;
            if(session.Owner(live)!=session.owner)throw Retain();
            start.WorkingDirectory=live;
            start.ArgumentList[script]=Path.Combine(live,"bin","launch.ps1");
            // -DataRoot and the production pipeline cache are already set by LmbPlan.
            start.Environment["U6_PLAN_LARP_SCREENSHOTS"]=Path.Combine(engine,"screenshots");
            start.Environment["U6_PLAN_LARP_HDR_SHOTS"]=Path.Combine(engine,"hdrcalibration");
            if(start.ArgumentList.Contains("-CheckU6"))start.Environment["LARP_CACHE_DIR"]=Path.Combine(live,"cache-v06");
            return session;
        }catch{session.Dispose();throw;}
    }

    static void Retry(Action operation) {
        for(int i=0;;i++){
            try{operation();return;}
            catch(Exception e) when(i<20 && e is IOException or UnauthorizedAccessException){Thread.Sleep(150);}
        }
    }

    static void WaitForGame(string exe,bool recovering=false) {
        // F2 starts its successor before the first process exits. Never kill a game or delete
        // the executable to test for a lock. Check the image lock after the last known exit.
        var blocked=Stopwatch.StartNew();
        int quiet=0;
        for(;;){
            bool running=false,uncertain=false;
            foreach(var process in Process.GetProcessesByName("u6")){
                using(process){
                    try{
                        if(process.HasExited)continue;
                        var path=process.MainModule?.FileName;
                        if(path==null)uncertain=true;
                        else running|=string.Equals(path,exe,StringComparison.OrdinalIgnoreCase);
                    }catch(Exception e) when(e is Win32Exception or InvalidOperationException){uncertain=true;}
                }
            }
            if(!running && !uncertain){
                try{
                    using var idle=File.OpenHandle(exe,FileMode.Open,FileAccess.Write,FileShare.None);
                    if(++quiet==3)return;
                }catch(Exception e) when(e is IOException or UnauthorizedAccessException){uncertain=true;}
            }
            if(running)blocked.Restart();
            if(running || uncertain){
                quiet=0;
                if(recovering || blocked.ElapsedMilliseconds>15000)throw Retain();
            }
            Thread.Sleep(running?750:250);
        }
    }

    static void CheckTree(string dir) {
        DlssProvider.RejectLink(dir);
        foreach(var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos()){
            if(entry.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException(entry.FullName);
            if(entry is DirectoryInfo sub)CheckTree(sub.FullName);
        }
    }

    void SaveLogs() {
        string dest=Path.Combine(logs,"DLSS5-"+Guid.NewGuid().ToString("N"));
        foreach(string relative in new[]{@"logs\play.log",@"logs\play.log.err",@"logs\system.log",
            @"logs\pipelines-in-flight.txt",@"bin\OptiScaler.log",@"bin\dlssg_sm86\logs\dlssg_sm86.log",
            @"bin\OptiScaler\plugins\dlssg_sm86\logs\dlssg_sm86.log",@"dlssg_sm86\logs\dlssg_sm86.log"}){
            string source=Path.Combine(root,relative);
            if(!File.Exists(source))continue;
            string target=Path.Combine(dest,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source,target);
        }
    }

    public ValueTask DisposeAsync()=>new(Task.Run(Dispose));
    public void Dispose() {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        try {
            if(owner==null)return;
            DlssProvider.RejectLink(Path.GetDirectoryName(root)!);
            if(Owner(root)!=owner)throw Retain();
            if(prepared)WaitForGame(Path.Combine(root,"bin","u6.exe"));
            string retired=root+".cleanup-"+Guid.NewGuid().ToString("N");
            Retry(()=>{
                if(Owner(root)!=owner)throw Retain();
                Directory.Move(root,retired);
            });
            root=retired;
            if(Owner(root)!=owner)throw Retain();
            CheckTree(root);
            if(prepared)SaveLogs();
            if(Owner(root)!=owner)throw Retain();
            Retry(()=>Directory.Delete(root,true));
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){
            Trace.WriteLine("DLSS 5 Beta · "+T("Session retained","Sitzung erhalten")+" · "+root+" · "+e.Message);
        }finally{lease?.Dispose();}
    }
}
