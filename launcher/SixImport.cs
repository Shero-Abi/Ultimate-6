using System.IO;
using System.Security.Cryptography;
using U6.Online;

namespace Coast;

internal sealed partial class SixRuntime
{
    static string PackagePath(string folder,bool connect)
        =>Path.Combine(folder,"SixM",connect?"Connect-"+ConnectArtifacts[2].Sha[..12]:"","U6-SixM-"+Release);

    internal static string ImportPath(string folder)
    {
        string enhanced=PackagePath(folder,true);
        return Directory.Exists(enhanced)?enhanced:PackagePath(folder,false);
    }

    // A size match only selects a candidate. Every byte of all three files must
    // match that same manifest before any file can be used or installed.
    static bool ConnectCandidate(string server)
    {
        CheckPath(server);
        var info=new FileInfo(server);
        if(!info.Exists || info.Length!=ConnectArtifacts[2].Size)return false;
        if(info.Length!=Artifacts[2].Size)return true;
        using var stream=info.OpenRead();
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(ConnectArtifacts[2].Sha,StringComparison.OrdinalIgnoreCase);
    }

    static void CheckDigest(FileStream stream,long size,string sha,CancellationToken cancel)
    {
        if(stream.Length!=size)throw new Rejected("six-hash");
        var hash=SHA256.HashDataAsync(stream,cancel).AsTask().GetAwaiter().GetResult();
        if(!Convert.ToHexString(hash).Equals(sha,StringComparison.OrdinalIgnoreCase))
            throw new Rejected("six-hash");
        stream.Position=0;
    }

    // Only the compiled-in release manifest is available to the launcher. Import
    // produces a directory, never an executable session. Verify runs again on use.
    internal static string Import(string source,string folder,CancellationToken cancel)
        =>CopyRelease(source,folder,Artifacts,cancel);

    internal static string Reimport(string source,string folder,CancellationToken cancel)
        =>CopyRelease(source,folder,Artifacts,cancel,repair:true);

    // Keep user data and saves in place. Swap only the two verified binary trees.
    // Old files, including unexpected ones, remain in a unique sibling backup.
    static void RepairBinaries(string staged,string target){
        using var guard=new FileStream(target+".repair-lock",FileMode.CreateNew,FileAccess.ReadWrite,
            FileShare.None,1,FileOptions.DeleteOnClose);
        var backup=target+".backup-"+Guid.NewGuid().ToString("N");
        string[] paths=[Path.Combine("larp","mods"),"server"];
        foreach(var part in paths)CheckPath(Path.Combine(target,part));
        var moved=new Stack<(string From,string To)>();
        void Move(string from,string to){
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Directory.Move(from,to);
            moved.Push((from,to));
        }
        try{
            foreach(string part in paths){
                var old=Path.Combine(target,part);
                if(Directory.Exists(old))Move(old,Path.Combine(backup,part));
                Move(Path.Combine(staged,part),old);
            }
            Layout(target);
        }catch{
            while(moved.TryPop(out var step))Directory.Move(step.To,step.From);
            throw;
        }
    }

    static string CopyRelease(string source,string folder,(string File,long Size,string Sha)[] files,
        CancellationToken cancel
#if DEBUG
        ,Action<string>? afterCopy=null
#endif
        ,bool repair=false
    )
    {
        cancel.ThrowIfCancellationRequested();
        if(!Path.IsPathFullyQualified(source) || source.StartsWith(@"\\") ||
            new DriveInfo(Path.GetPathRoot(source)!).DriveType==DriveType.Network)
            throw new Rejected("six-source");
        source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        CheckPath(source);
        var names=files.Select(a=>Path.GetFileName(a.File)).ToArray();
        if(!Directory.Exists(source) || !Directory.EnumerateFileSystemEntries(source)
            .Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(names.Order(StringComparer.OrdinalIgnoreCase),StringComparer.OrdinalIgnoreCase))
            throw new Rejected("six-source");

        bool connect=files==Artifacts && ConnectCandidate(Path.Combine(source,"sixm-server.exe"));
        if(connect)files=ConnectArtifacts;
        string target=Path.GetFullPath(PackagePath(folder,connect));
        string parent=Path.GetDirectoryName(target)!;
        CheckPath(target);
        if((!repair && Directory.Exists(target)) || File.Exists(target))throw new Rejected("six-existing");
        string scratch=Path.Combine(parent,".import-"+Guid.NewGuid().ToString("N"));
        string staged=Path.Combine(scratch,Path.GetFileName(target));
        var sources=new List<FileStream>();
        bool created=false;
        try {
            // Keep the validated handles open until commit so the copy reads exactly those bytes.
            foreach(var item in files){
                string file=Path.Combine(source,Path.GetFileName(item.File));
                CheckPath(file);
                var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                sources.Add(input);
                CheckDigest(input,item.Size,item.Sha,cancel);
            }
            cancel.ThrowIfCancellationRequested();
            Directory.CreateDirectory(scratch);
            created=true;
            for(int i=0;i<files.Length;i++){
                string file=Path.Combine(staged,files[i].File);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var output=File.Open(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                sources[i].CopyToAsync(output,cancel).GetAwaiter().GetResult();
                output.Flush(true);
            }
#if DEBUG
            afterCopy?.Invoke(staged);
#endif
            Layout(staged);
            foreach(var item in files){
                string file=Path.Combine(staged,item.File);
                CheckPath(file);
                using var copy=File.OpenRead(file);
                CheckDigest(copy,item.Size,item.Sha,cancel);
            }
            cancel.ThrowIfCancellationRequested();
            if(repair && Directory.Exists(target)){
                CheckPath(target);
                RepairBinaries(staged,target);
                return target;
            }
            // Same volume, no replace. A concurrent import may win this race.
            try {Directory.Move(staged,target);}
            catch(IOException) when(Directory.Exists(target)){throw new Rejected("six-existing");}
            return target;
        } finally {
            foreach(var input in sources)input.Dispose();
            if(created && Directory.Exists(scratch))Directory.Delete(scratch,true);
        }
    }
}
