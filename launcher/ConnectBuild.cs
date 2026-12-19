namespace Coast;

// Ultimate 6 Connect. Only these three matching files may run together.
internal sealed partial class SixRuntime
{
    static readonly (string File,long Size,string Sha)[] ConnectArtifacts=[
        (@"larp\mods\sixm_host.dll",1111040,"d9244b8093742ed9042ffe9f139c37b1ba701279c468a21f5a3cd65e3e5fbe43"),
        (@"larp\mods\sixm\sixm.dll",23927296,"a8e3000069ae8bbd81bb0ee52518c75344fac76ef3ec1536c45fbcf02b7493c8"),
        (@"server\sixm-server.exe",17499648,"2324f793f0745442416dc704123a9faff8b7e120a75cb0e5a06c0af2587e7d5c")
    ];
}
