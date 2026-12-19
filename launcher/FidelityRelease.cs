using System.IO;
using static Coast.Loc;

namespace Coast;

// Fidelity ships a patch, not a full runtime. Its two upstream archives have no
// published sums. Review and pin both together whenever the supported tag changes.
internal static class FidelityRelease
{
    internal const string Page="https://git.gtahub.st/808squigg/Fidelity",Tag="v1.2.0";
    const string Release=Page+"/releases/tag/"+Tag;
    internal static readonly ModAsset Base=new("larp-v1.3.0-windows-FULL.zip",132928911,
        "https://git.larpcity.xyz/larpcity/larp/releases/download/v1.3.0/larp-v1.3.0-windows-FULL.zip");
    internal static readonly ModAsset Update=new("Fidelity-v1.2.0-UPDATE.zip",20667065,
        Page+"/releases/download/"+Tag+"/Fidelity-v1.2.0-UPDATE.zip");
    internal const string BaseHash="4b8e5aa91feb90ff199679624efef402dc9864d11773533fc7d075d734873be7";
    internal const string UpdateHash="c39bac9113d13a8d27f4cd41d84ec71b420ded49ca5d917c5499e0a0537f7fd1";
    internal const string ExeHash="123278251fd6a0048b9f4be9d3f20471e78f2694daf3dc364296a5d2907a73a2";
    internal static long Size=>Base.Size+Update.Size;
    static readonly DateTimeOffset Published=new(2026,12,19,3,24,29,TimeSpan.Zero);
    internal static readonly ModInfo Info=new("Fidelity","808squigg","https://git.gtahub.st/808squigg",Page,0,
        "GPL-3.0-or-later",Published,"",Tag,"Fidelity "+Tag,Release,Published,[Update],"");
    internal static readonly ModRelease[] Releases=[new(Tag,Info.ReleaseName,Published,false,Release,[Update])];
    internal static readonly string[] Required=[
        @"bin\larp.exe",@"bin\D3D12\D3D12Core.dll",@"bin\dlss\nvngx_dlss.dll",@"bin\dlss\nvngx_dlssd.dll",
        @"bin\dlss\nvngx_dlssg.dll",@"bin\fsr\amd_fidelityfx_loader_dx12.dll",@"bin\fsr\amd_fidelityfx_upscaler_dx12.dll",
        @"bin\fsr\amd_fidelityfx_framegeneration_dx12.dll",@"bin\shader-replace\002e93a6cc2aa355.compute.dxil","Fidelity-README.md"
    ];
    internal static bool IsArchive(Uri uri)=>uri.IsAbsoluteUri && (uri.AbsoluteUri==Base.Url || uri.AbsoluteUri==Update.Url);
    internal static bool AllowedHop(Uri origin,Uri next)=>IsArchive(origin) && next.IsAbsoluteUri &&
        (origin.AbsoluteUri==next.AbsoluteUri || origin.AbsoluteUri==Update.Url && next.Scheme==Uri.UriSchemeHttps &&
         next.IsDefaultPort && next.UserInfo.Length==0 && next.Host=="lucia.st");

    // Optional NVIDIA runtime for Skodar. Only copy a known, complete set, including licenses.
    internal static readonly (string Name,string Sha)[] Streamline=[
        ("license.txt","7b6f23e7d6f3ad6292f9308d2b42cdc3d82ae4e9b2abb55f230279d83bedd43d"),
        ("nis.license.txt","f80ecfbce8a84a5b4c1c59dc5a9f0ee9cf5a989c9fba3a9486ee874f7595a454"),
        ("nvngx_dlss.dll","d00b5b0ab29c3ca101b70c3a5ecb3a01b7ef33766a3383a28a18623083e6123e"),
        ("nvngx_dlss.license.txt","3027f23ca5a46dd9cb8183fbd522983a86f64d7daac5982912bf9f214671f294"),
        ("nvngx_dlssg.dll","8d59d49b36410dd6b62fef2503a5871d347415bd85d943fa0848563a95dd50c7"),
        ("reflex.license.txt","ebf83c07fb3b2939908c3795d887afde3161c89a28ba391724efc784ce1bdabe"),
        ("sl.common.dll","38eea3b4209afc455636ea372b5933d65fcc13becec6c84d101dcfc4d8648f75"),
        ("sl.dlss.dll","18871eea87c90345da97d8109faa81ea7d5840e8d99b51b55b0e46cfa177f84e"),
        ("sl.dlss_g.dll","3ed9538df724993bea8a050195a6a78b9c8c8a566d5b05ade477aab3c390e90f"),
        ("sl.interposer.dll","b1d7395aebd7b9722841d64dcf7433680020b6a8e421f851c16d5ba0c2182edf"),
        ("sl.pcl.dll","5698c38e722318681f215c9fe68e45b9bedd51378acc699d8eee26e961e57770"),
        ("sl.reflex.dll","443577e869352436ff7ec8f4d9c90418d3e95368436ce219261e0f4f07a38122"),
    ];
}

internal sealed partial class EngineStore
{
    async Task StageFidelity(string work,string staging,ModSource source,IProgress<EngineProgress>? progress,CancellationToken cancel) {
        async Task<string> Fetch(ModAsset asset,string hash,long offset) {
            var path=Path.Combine(work,asset.Name);
            var report=progress==null?null:new Progress<(long Done,long Total)>(p=>
                progress.Report(new("download",offset+p.Done,FidelityRelease.Size)));
            await source.DownloadFile(new Uri(asset.Url),path,asset.Size,report,cancel);
            progress?.Report(new("verify",0,0));
            if(new FileInfo(path).Length!=asset.Size || await Task.Run(()=>Hash(path),cancel)!=hash)
                throw new ModException(T("Checksum mismatch for ","Prüfsumme stimmt nicht für ")+asset.Name);
            return path;
        }

        string full=await Fetch(FidelityRelease.Base,FidelityRelease.BaseHash,0);
        string patch=await Fetch(FidelityRelease.Update,FidelityRelease.UpdateHash,FidelityRelease.Base.Size);
        await Task.Run(()=>{
            string overlay=Path.Combine(work,"update");
            Extract(full,staging,1,progress,cancel);
            File.Delete(Path.Combine(staging,"2b-Optional-Defender-Exclusion-RunAsAdmin.bat"));
            Extract(patch,overlay,1,progress,cancel);
            foreach(string file in Directory.EnumerateFiles(overlay,"*",SearchOption.AllDirectories)){
                cancel.ThrowIfCancellationRequested();
                string dest=Path.Combine(staging,Path.GetRelativePath(overlay,file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file,dest,true);
            }
            foreach(string rel in FidelityRelease.Required)
                if(!File.Exists(Path.Combine(staging,rel)))throw new ModException("Fidelity · "+rel);
            if(Hash(Path.Combine(staging,"bin","larp.exe"))!=FidelityRelease.ExeHash)
                throw new ModException("Fidelity · larp.exe · SHA-256");

            string origin=Path.Combine(PackageRoot,"engines",Configuration.InstalledFolder(PackageRoot),"bin","streamline");
            string target=Path.Combine(staging,"bin","streamline");
            if(FidelityRelease.Streamline.All(x=>File.Exists(Path.Combine(origin,x.Name)))){
                Directory.CreateDirectory(target);
                foreach(var (name,sha) in FidelityRelease.Streamline){
                    cancel.ThrowIfCancellationRequested();
                    string copy=Path.Combine(target,name);
                    File.Copy(Path.Combine(origin,name),copy);
                    if(Hash(copy)!=sha){ Directory.Delete(target,true);break; }
                }
            }
        },cancel);
    }
}
