using System.IO;
using System.Runtime.InteropServices;
using static Coast.Loc;

namespace Coast;

// VODKA v0.7.5 (926b76cb, GPL-3.0). U6 ships multiple engines. Probe their
// environment keys like LARP_RT_OFF, without loading a whole image into the heap.
sealed class RenderCapabilities
{
    (string path,long size,DateTime modified)? image;
    bool workers,lpt,rrGuides;

    public bool Supports(string engine,string key) {
        try {
            var file=new FileInfo(engine);
            if(!file.Exists)return false;
            var stamp=(engine,file.Length,file.LastWriteTimeUtc);
            if(image!=stamp) {
                using var stream=file.OpenRead();
                (workers,lpt,_,rrGuides)=Scan(stream);
                image=stamp;
            }
            return key switch {
                "subrender_workers"=>workers,
                "subrender_lpt"=>lpt,
                "rr_responsivity" or "rr_phase"=>rrGuides,
                _=>false
            };
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    // Launch decisions require the selected image, even if a replacement kept
    // its length and timestamp. Stream the marker search without the UI cache.
    internal static bool SupportsRtOff(string engine) {
        using var stream=File.OpenRead(engine);
        return Scan(stream,true).rtOff;
    }

    // The engine with the U6 overlays (F1 panel, F2 graphics, the "ultimate" panel colour).
    internal static bool SupportsU6Overlays(string engine) {
        try {
            using var stream=File.OpenRead(engine);
            return Contains(stream,"look.u6.graphics"u8);
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    static bool Contains(Stream stream,ReadOnlySpan<byte> key) {
        var buffer=new byte[64*1024];
        int kept=0;
        while(true) {
            int read=stream.Read(buffer.AsSpan(kept));
            if(read==0)return false;
            var chunk=buffer.AsSpan(0,kept+read);
            if(chunk.IndexOf(key)>=0)return true;
            kept=Math.Min(chunk.Length,key.Length-1);
            chunk[^kept..].CopyTo(buffer);
        }
    }

    static (bool workers,bool lpt,bool rtOff,bool rrGuides) Scan(Stream stream,bool findRt=false) {
        ReadOnlySpan<byte> workerKey="LARP_SUBRENDER_WORKERS"u8, lptKey="LARP_SUBRENDER_LPT"u8;
        var buffer=new byte[64*1024];
        int kept=0;
        ReadOnlySpan<byte> rtKey="LARP_RT_OFF"u8;
        ReadOnlySpan<byte> rrKey="DLSSD.ResponsivityMask"u8;
        int overlap=(findRt?rtKey.Length:Math.Max(rrKey.Length,Math.Max(workerKey.Length,lptKey.Length)))-1;
        bool workers=false,lpt=false,rtOff=false,rr=false;
        while(findRt ? !rtOff : (!workers || !lpt || !rr)) {
            int read=stream.Read(buffer.AsSpan(kept));
            if(read==0)break;
            var chunk=buffer.AsSpan(0,kept+read);
            if(findRt)rtOff=chunk.IndexOf(rtKey)>=0;
            else {
                workers=workers || chunk.IndexOf(workerKey)>=0;
                lpt=lpt || chunk.IndexOf(lptKey)>=0;
                rr=rr || chunk.IndexOf(rrKey)>=0;
            }
            kept=Math.Min(chunk.Length,overlap);
            chunk[^kept..].CopyTo(buffer);
        }
        return (workers,lpt,rtOff,rr);
    }
}

// VODKA v0.7.5 platform/windows/checks.rs (GPL-3.0). Advisory only. Query the
// actual cache volume, including mounted volumes and UNC shares, without a shell.
static class CacheSpace
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool GetDiskFreeSpaceExW(string path,out ulong available,nint total,nint free);

    internal static ulong? Available(string path) {
        if(!Path.IsPathFullyQualified(path))return null;
        var dir=new DirectoryInfo(path);
        while(dir!=null && !dir.Exists)dir=dir.Parent;
        if(dir==null)return null;
        var name=dir.FullName;
        if(!Path.EndsInDirectorySeparator(name))name+=Path.DirectorySeparatorChar;
        return GetDiskFreeSpaceExW(name,out var bytes,0,0)?bytes:null;
    }

    internal static string? Warning(ulong? bytes) {
        const ulong gib=1UL<<30;
        if(bytes is null or >=20*gib)return null;
        var free=bytes.Value/gib;
        return F("Shader cache drive: {0} GiB free. Keep 20 GiB available.",
                 "Shader-Cache: {0} GiB frei. Empfohlen sind 20 GiB.",free);
    }
}
