using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using U6.Online;

namespace Coast;

// Pinned release p11.196 (network 11, build 191). The original runtime is supplied separately.
internal sealed partial class SixRuntime : IDisposable
{
    internal const string Release="p11.196";
    static readonly (string File,long Size,string Sha)[] Artifacts=[
        (@"larp\mods\sixm_host.dll",1090048,"0e30e4733f943bace4a039a78007200b9343ac54c699149107429345352525f6"),
        (@"larp\mods\sixm\sixm.dll",23913472,"e6b7b96011c2012e5ddfb03f555919d36947d41a0c16043b150eeb985b84569d"),
        (@"server\sixm-server.exe",17406976,"b91a8d555baa5f22a4910185af685384dc4c6ef3dff6bde21906795255cf72ac")
    ];
    readonly List<FileStream> locks=[];
    readonly string root;
    internal bool IsConnect {get;private set;}
    internal string? Address {get;private set;}
    internal string? Pin {get;private set;}
    internal bool Running=>server!=null && !server.HasExited;
    Process? server;
    Task? reader,errors,exit,stopping;
    Task? routerTask;
    internal string? InternetAddress {get;private set;}
    internal bool RouterLost {get;private set;}
    internal bool CleanupWarning {get;private set;}
    SixRuntime(string path)=>root=path;

    static void CheckPath(string path)
    {
        for(string? p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p)){
            if((File.Exists(p)||Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new Rejected("six-path");
        }
    }

    static void ExactFolder(string path,params string[] files)
    {
        CheckPath(path);
        if(!Directory.Exists(path))throw new Rejected("six-missing");
        var entries=Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).ToArray();
        if(files.Any(f=>!entries.Contains(f,StringComparer.OrdinalIgnoreCase)))throw new Rejected("six-missing");
        if(entries.Length!=files.Length)throw new Rejected("six-extra");
    }

    internal static void Layout(string path)
    {
        if(string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            !Directory.Exists(path))throw new Rejected("six-missing");
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if(root.Equals(local,StringComparison.OrdinalIgnoreCase) || Path.GetFileName(root)!="U6-SixM-p11.196")
            throw new Rejected("six-path");
        ExactFolder(Path.Combine(root,"larp","mods"),"sixm_host.dll","sixm");
        ExactFolder(Path.Combine(root,"larp","mods","sixm"),"sixm.dll");
        ExactFolder(Path.Combine(root,"server"),"sixm-server.exe");
    }

    internal static SixRuntime Verify(string path)
    {
        Layout(path);
        var runtime=new SixRuntime(Path.GetFullPath(path));
        try {
            runtime.IsConnect=ConnectCandidate(Path.Combine(runtime.root,Artifacts[2].File));
            foreach(var artifact in runtime.IsConnect?ConnectArtifacts:Artifacts){
                string file=Path.Combine(runtime.root,artifact.File);
                CheckPath(file);
                var stream=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                runtime.locks.Add(stream);
                CheckDigest(stream,artifact.Size,artifact.Sha,CancellationToken.None);
            }
            return runtime;
        } catch {runtime.Dispose();throw;}
    }

    internal static void RunnerFolders(string engine,string? disabled)
    {
        if(disabled?.Trim()=="1")throw new Rejected("six-disabled");
        CheckPath(engine);
        var bin=Directory.GetParent(engine)??throw new Rejected("six-engine");
        if(bin.Parent==null || !File.Exists(engine) || !Path.GetExtension(engine).Equals(".exe",StringComparison.OrdinalIgnoreCase))
            throw new Rejected("six-engine");
        foreach(var folder in new[]{bin.Parent.FullName,bin.FullName}){
            var dir=Path.Combine(folder,"mods");
            CheckPath(dir);
            if(Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any(f=>
                Path.GetExtension(f).Equals(".dll",StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(f).Equals(".asi",StringComparison.OrdinalIgnoreCase)))throw new Rejected("six-collision");
        }
        // Proxy loaders beside the runner (winmm.dll, VISE's xinput1_4.dll) would inject single-player mods into SixM.
        foreach(var proxy in new[]{"winmm.dll","xinput1_4.dll"})
            if(File.Exists(Path.Combine(bin.FullName,proxy)))throw new Rejected("six-collision");
    }

    static void Clean(ProcessStartInfo plan,string root)
    {
        foreach(string key in plan.Environment.Keys.Where(k=>k.StartsWith("SIXM_",StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("LARP_SIXM",StringComparison.OrdinalIgnoreCase) || k.Equals("U6_RP_PIPE",StringComparison.OrdinalIgnoreCase)).ToArray())
            plan.Environment.Remove(key);
        // A game process must not inherit deployment credentials from a developer shell.
        foreach(string key in plan.Environment.Keys.Where(k=>Regex.IsMatch(k,
            @"^(CLOUDFLARE_|CF_API_|AWS_|GITHUB_|GH_|AZURE_|OPENAI_|SSH_)|(_TOKEN|_SECRET|_API_KEY|_PASSWORD|_PRIVATE_KEY)$",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)).ToArray())plan.Environment.Remove(key);
        plan.Environment["LOCALAPPDATA"]=root;
    }

    internal static bool Private(string value)
    {
        if(!IPAddress.TryParse(value,out var ip) || ip.ToString()!=value)return false;
        return ip.GetAddressBytes() is [10,_,_,_] or [172,>=16 and <=31,_,_] or [192,168,_,_] or [127,0,0,1];
    }

    internal static IEnumerable<(string Ip,string Name)> Interfaces()
    {
        // Prefer a gateway-bearing interface over host-only virtual switches.
        var adapters=NetworkInterface.GetAllNetworkInterfaces()
            .Where(n=>n.OperationalStatus==OperationalStatus.Up && n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
            .Select(n=>(n.Name,Properties:n.GetIPProperties()))
            .OrderByDescending(n=>n.Properties.GatewayAddresses.Any(g=>g.Address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork))
            .ThenBy(n=>n.Name,StringComparer.OrdinalIgnoreCase);
        foreach(var adapter in adapters)
            foreach(var address in adapter.Properties.UnicastAddresses)
                yield return (address.Address.ToString(),adapter.Name);
    }

    internal static (string Ip,string Name)[] LanAddresses(IEnumerable<(string Ip,string Name)> adapters)=>
        adapters.Where(a=>a.Ip!="127.0.0.1" && Private(a.Ip)).DistinctBy(a=>a.Ip).ToArray();

    static bool Unicast(string value)=>IPAddress.TryParse(value,out var ip) && ip.ToString()==value &&
        ip.GetAddressBytes() is [>0 and <224 and not 127,_,_,_] and not [169,254,_,_];

    internal static (string Address,string Pin) Invitation(string command,bool allowPublic=false)
    {
        var match=Regex.Match(Unpack(command).Command,@"^join ([0-9.]+):([0-9]{1,5}) ([a-fA-F0-9]{64})\z");
        if(!match.Success || !(Private(match.Groups[1].Value) || allowPublic && Unicast(match.Groups[1].Value)) ||
           !int.TryParse(match.Groups[2].Value,out int port)
           || port is <1024 or >65535)throw new Rejected("six-invite");
        return ($"{match.Groups[1].Value}:{port}",match.Groups[3].Value.ToLowerInvariant());
    }

    internal static ProcessStartInfo PrepareHost(string root,string work,int port,int limit,string bind="127.0.0.1",string? bundle=null,string title="U6 Local",bool stage=false)
    {
        if(!Wire.Label(title))throw new Rejected("label");
        if(!Private(bind))throw new Rejected("six-bind");
        if(port is <1024 or >65535 || limit is <2 or >32)throw new Rejected("config");
        CheckPath(work);
        const string marker="# Ultimate 6 managed private host v1";
        var config=Path.Combine(work,"server.toml");
        CheckPath(config);
        if(File.Exists(config) && File.ReadLines(config).FirstOrDefault()!=marker)throw new Rejected("six-profile");
        foreach(string item in new[]{"sixm-server.key","sixm-server.key.lock","sixm-server.cert","sixm-server.cert.key","sixm-server.cert.lock","admins.txt","bans.json","data"})
            CheckPath(Path.Combine(work,item));
        string resources=bundle==null?"resources":$"bundles/{bundle}/resources";
        var directory=Path.Combine(work,resources);
        CheckPath(directory);
        Directory.CreateDirectory(directory);
        // U6 manages the router and its directory. SixM's "everyone" would also
        // advertise to its third-party directory, independent of the U6 listing.
        Setting(stage?Path.GetDirectoryName(directory)!:work,"server.toml",$"""
            {marker}
            key = "sixm-server.key"
            who = "home"
            open_port = false
            introduce = false
            bind = "{bind}:{port}"
            max_players = {limit}
            min_build = 191
            old_builds = "refuse"
            first_join = false
            resources = "{resources}"
            update_resources = false
            [fluxer]
            required = false
            trust = []
            [list]
            enabled = false
            name = "{title}"
            """);
        var plan=new ProcessStartInfo(Path.Combine(root,"server","sixm-server.exe")){
            WorkingDirectory=work,CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        Clean(plan,root);
        plan.Environment["SIXM_SERVER_UPDATE"]="off";
        plan.Environment["SIXM_RESTART"]="exit";
        plan.ArgumentList.Add("--config");
        plan.ArgumentList.Add("server.toml");
        return plan;
    }

    internal static (string Address,string Pin)? Ready(string line,int port,string bind="127.0.0.1")
    {
        var match=Regex.Match(line,@"(?:^|\s)sixm-server on ([0-9.]+:\d{1,5}) \(UDP/QUIC\); certificate sha256 ([0-9a-fA-F]{64})\s*$");
        if(!match.Success)return null;
        if(!Private(bind) || match.Groups[1].Value!=$"{bind}:{port}")throw new Rejected("six-port");
        return (match.Groups[1].Value,match.Groups[2].Value);
    }

    async Task ReadHost(Process child,int port,string bind,TaskCompletionSource ready)
    {
        try {
            while(await child.StandardOutput.ReadLineAsync().ConfigureAwait(false) is string line){
                if(!ready.Task.IsCompleted && Ready(line,port,bind) is {} match){
                    if(!OwnsPort(bind,port,child.Id))throw new Rejected("six-port");
                    // The pinned release stores its leaf certificate as DER.
                    // Never advertise a stale or unrelated fingerprint.
                    string cert=Path.Combine(child.StartInfo.WorkingDirectory,"sixm-server.cert");
                    CheckPath(cert);
                    if(!File.Exists(cert))throw new Rejected("six-cert");
                    using var file=File.OpenRead(cert);
                    if(file.Length is <1 or >65536 ||
                       !Convert.ToHexString(SHA256.HashData(file)).Equals(match.Pin,StringComparison.OrdinalIgnoreCase))
                        throw new Rejected("six-cert");
                    Address=match.Address;Pin=match.Pin;
                    ready.TrySetResult();
                }
            }
        } catch(Exception e){
            ready.TrySetException(e);
            // A rejected port must not leave the child waiting on a full stdout pipe.
            await child.StandardOutput.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
        finally {ready.TrySetException(new Rejected("six-host"));}
    }

    // Only the last managed profile is authoritative. Never import scripts, manifests
    // or an arbitrary path from an older bundle. Interrupted init leaves it intact.
    static void RestoreStores(string work,string init,string? previous,CancellationToken cancel)
    {
        if(previous==null)return;
        var matches=Regex.Matches(previous,@"(?m)^resources = ""(bundles/[0-9a-f]{32}/resources|resources)""\r?$");
        if(matches.Count!=1)throw new Rejected("six-store");
        string source=Path.Combine(work,matches[0].Groups[1].Value);
        CheckPath(source);
        if(!Directory.Exists(source))throw new Rejected("six-store");
        foreach(string directory in Directory.EnumerateDirectories(Path.Combine(init,"resources"))){
            cancel.ThrowIfCancellationRequested();
            CheckPath(directory);
            if(!File.Exists(Path.Combine(directory,"resource.toml")))continue;
            string old=Path.Combine(source,Path.GetFileName(directory),"store.json");
            CheckPath(old);
            FileStream stream;
            try {stream=File.OpenRead(old);}
            catch(FileNotFoundException){continue;}
            catch(DirectoryNotFoundException){continue;}
            using var input=stream;
            using var data=JsonDocument.Parse(input);
            if(data.RootElement.ValueKind!=JsonValueKind.Object)throw new Rejected("six-store");
            input.Position=0;
            using var output=File.Open(Path.Combine(directory,"store.json"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            input.CopyTo(output);
        }
    }

    static void AddSessionHud(string init,int limit)
    {
        string path=Path.Combine(init,"resources","u6hud");
        CheckPath(path);
        if(Directory.Exists(path) || File.Exists(path))throw new Rejected("six-existing");
        foreach(string name in new[]{"client.luau","server.luau","index.html","hud.css","hud.js","resource.toml"}){
            using var stream=typeof(SixRuntime).Assembly.GetManifestResourceStream("U6.Hud."+name)
                ?? throw new Rejected("six-host");
            using var reader=new StreamReader(stream);
            string source=reader.ReadToEnd();
            if(name=="server.luau")
                source=source.Replace("__U6_CAPACITY__",limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Setting(path,name,source);
        }
    }

    internal async Task StartHost(string folder,int port,int limit,string bind,CancellationToken cancel,string title="U6 Local")
    {
        if(server!=null || locks.Count==0)throw new Rejected("six-host");
        try {
            await StartCore(folder,port,limit,bind,cancel,title);
        }
        catch {
            try {await StopHost();}
            finally {Dispose();}
            throw;
        }
    }

    internal async Task OpenInternet(string bind,int port,CancellationToken cancel,Func<Task<string?>> checkExisting)
    {
        if(!Bound() || Address!=$"{bind}:{port}" || bind=="127.0.0.1")throw new Rejected("six-bind");
        try { await OpenRouter(bind,port,cancel); }
        catch(Rejected e) when(e.Code is "six-router" or "six-port"){
            cancel.ThrowIfCancellationRequested();
            string? existing=await checkExisting();
            if(existing==null)throw;
            cancel.ThrowIfCancellationRequested();
            var parts=existing.Split(':');
            if(parts.Length!=2 || !RouterLease.PublicIPv4(parts[0]) || parts[1]!=port.ToString() || !Bound())
                throw new Rejected("six-wan");
            InternetAddress=existing;
        }
    }

    async Task OpenRouter(string bind,int port,CancellationToken cancel)
    {
        RouterLease? lease=null;
        try {
            lease=await Task.Run(()=>RouterLease.Discover(bind,port),cancel);
            cancel.ThrowIfCancellationRequested();
            if(!Bound())throw new Rejected("six-host");
            await Task.Run(lease.Refresh,cancel);
            cancel.ThrowIfCancellationRequested();
            if(!Bound())throw new Rejected("six-host");
            InternetAddress=lease.Endpoint;
            routerTask=MaintainRouter(lease,ServerExit());
        }catch(Exception ex){
            if(lease!=null && !await Task.Run(lease.Close))throw new Rejected("six-cleanup");
            if(ex is OperationCanceledException or Rejected)throw;
            throw new Rejected("six-router");
        }
    }

    async Task MaintainRouter(RouterLease lease,Task ended)
    {
        try {
            var interval=TimeSpan.FromMinutes(1);
            int retries=0;
            while(await Task.WhenAny(ended,Task.Delay(interval))!=ended){
                if(ended.IsCompleted || !Bound())break;
                try {
                    await Task.Run(lease.Refresh);
                    retries=0;
                    interval=TimeSpan.FromMinutes(1);
                }catch(System.Runtime.InteropServices.COMException) when(retries<2){
                    // A missed IGD response does not imply a failed game connection.
                    retries++;
                    interval=TimeSpan.FromSeconds(5);
                }
            }
        }catch(Exception){RouterLost=true;}
        finally {
            InternetAddress=null;
            CleanupWarning=!await Task.Run(lease.Close);
        }
    }

    async Task StartCore(string folder,int port,int limit,string bind,CancellationToken cancel,string title)
    {
        cancel.ThrowIfCancellationRequested();
        if(bind!="127.0.0.1" && !await Task.Run(()=>LanAddresses(Interfaces()).Any(a=>a.Ip==bind),cancel))throw new Rejected("six-bind");
        var work=Path.Combine(folder,"SixM","host");
        string bundle=Guid.NewGuid().ToString("N");
        string init=Path.Combine(work,"bundles",bundle);
        CheckPath(Path.Combine(work,"launcher.lock"));
        Directory.CreateDirectory(work);
        locks.Add(File.Open(Path.Combine(work,"launcher.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None));
        if(IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Any(ep=>
            ep.Port==port && (ep.Address.Equals(IPAddress.Any) || ep.Address.ToString()==bind)))
            throw new Rejected("six-port");
        var plan=PrepareHost(root,work,port,limit,bind,bundle,title,stage:true);
        var config=Path.Combine(work,"server.toml");
        string? previous=File.Exists(config)?File.ReadAllText(config):null;
        string prepared=File.ReadAllText(Path.Combine(init,"server.toml"));
#if DEBUG
        ConfigureFixture(plan);
#endif
        // Keep identity, certificate, admins, bans and database beside the stable config.
        // Each init seeds only the pinned release's bundled content in a fresh directory.
        plan.WorkingDirectory=init;
        cancel.ThrowIfCancellationRequested();
        // When::Start skips all bundled resources if updates are off. Init writes only missing files.
        plan.ArgumentList.Add("init");
        using(var setup=Process.Start(plan)??throw new Rejected("six-host")){
            using var setupOutput=setup.StandardOutput;
            using var setupError=setup.StandardError;
            using var setupInput=setup.StandardInput;
            var output=setupOutput.BaseStream.CopyToAsync(Stream.Null);
            var error=setupError.BaseStream.CopyToAsync(Stream.Null);
            try {await setup.WaitForExitAsync(cancel).WaitAsync(TimeSpan.FromSeconds(20),cancel);}
            finally {
                if(!setup.HasExited){setup.Kill();await setup.WaitForExitAsync();}
                await Task.WhenAll(output,error);
            }
            if(setup.ExitCode!=0 || !File.Exists(Path.Combine(init,"resources","chat","resource.toml")))
                throw new Rejected("six-host");
        }
        cancel.ThrowIfCancellationRequested();
        AddSessionHud(init,limit);
        try {
            await Task.Run(()=>RestoreStores(work,init,previous,cancel),cancel);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){
            throw new Rejected("six-store");
        }
        plan.ArgumentList.RemoveAt(plan.ArgumentList.Count-1);
        plan.WorkingDirectory=work;
        cancel.ThrowIfCancellationRequested();
        if((File.Exists(config)?File.ReadAllText(config):null)!=previous)throw new Rejected("six-profile");
        Setting(work,"server.toml",prepared);
        server=Process.Start(plan)??throw new Rejected("six-host");
        exit=server.WaitForExitAsync();
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        errors=server.StandardError.BaseStream.CopyToAsync(Stream.Null);
        reader=ReadHost(server,port,bind,ready);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(20),cancel);
        cancel.ThrowIfCancellationRequested();
        if(!Running || !Bound())throw new Rejected("six-host");
    }

    internal bool Bound()
    {
        if(!Running || Address==null || Pin==null)return false;
        var ep=IPEndPoint.Parse(Address);
        return OwnsPort(ep.Address.ToString(),ep.Port,server!.Id);
    }

    internal Task ServerExit()=>exit??Task.CompletedTask;
    internal Task StopHost()=>stopping??=StopCore();

    async Task StopCore()
    {
        if(server==null)return;
        if(Running){
            try {
                // In supervisor mode a clean restart exits 75. No updater, no relaunch.
                await server.StandardInput.WriteLineAsync("restart now");
                await ServerExit().WaitAsync(TimeSpan.FromSeconds(12));
            } catch(Exception ex) when(ex is IOException or TimeoutException or InvalidOperationException){
                if(Running)server.Kill();
            }
        }
        await Task.WhenAll(ServerExit(),reader!,errors!);
        if(routerTask!=null)await routerTask;
        Address=Pin=null;
    }

    static void Setting(string folder,string name,string value)
    {
        var path=Path.Combine(folder,name);
        CheckPath(path);
        Directory.CreateDirectory(folder);
        var temp=path+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(temp,value);
        File.Move(temp,path,true);
    }

    internal static void PrepareClient(ProcessStartInfo plan,string root,string work,string address,string pin,string name,bool allowPublic=false)
    {
        if(!Wire.Label(name))throw new Rejected("label");
        (address,pin)=Invitation($"join {address} {pin}",allowPublic);
        CheckPath(work);
        Directory.CreateDirectory(work);
        Clean(plan,root);
        plan.WorkingDirectory=work;
        plan.Environment["LARP_DATA_DIR"]=Directory.CreateDirectory(Path.Combine(work,"data")).FullName;
        plan.Environment["LARP_CACHE_DIR"]=Directory.CreateDirectory(Path.Combine(work,"cache")).FullName;
        plan.Environment["LARP_MODS_WATCH"]="0";
        plan.Environment["SIXM_CLIENT_DLL"]=Path.Combine(root,"larp","mods","sixm","sixm.dll");
        plan.Environment["SIXM_HOST_LOG"]=Path.Combine(work,"sixm-host-"+Guid.NewGuid().ToString("N")+".log");
        plan.Environment.Remove("LARP_TRAINER");
        string data=Path.Combine(root,"larp","mods-data","sixm");
        if(File.Exists(Path.Combine(data,"no-autojoin.txt")))throw new Rejected("six-autojoin");
        Setting(Path.Combine(root,"larp","logs"),".sixm-reports-off","off");
        Setting(data,"no-update.txt","off");
        Setting(data,"discord.txt","off");
        Setting(data,"site.txt","http://127.0.0.1:1");
        Setting(data,"start-mode.txt","free");
        Setting(data,"last-server-mode.txt","free");
        Setting(data,"name.txt",name);
        Setting(data,"rejoin.txt","");
        Setting(data,"last-server.txt",address+" "+pin);
    }

    internal static ProcessStartInfo RunnerPlan(Configuration configuration,string? runner=null,string? gameFile=null)
    {
        try {RunnerFolders(runner??configuration.Engine,Environment.GetEnvironmentVariable("LARP_NO_MODS"));}
        catch(Rejected e) when(runner!=null && e.Code=="six-engine"){throw new Rejected("runner-incompatible");}
        if(gameFile!=null){
            CheckPath(gameFile);
            if(!Path.GetFileName(gameFile).Equals("game_scarlett_master.exe",StringComparison.OrdinalIgnoreCase))
                throw new Rejected("six-engine");
        }
        var plan=configuration.Plan(true,runner,gameFile);
        // SixM uses its own data directory. Forward the launcher's explicit picture
        // choices without copying the single-player profile or its save files.
        foreach(var (key,variable) in new[]{
            ("resolution","LARP_RESOLUTION"), ("upscaler","LARP_UPSCALER"),
            ("upscaler_mode","LARP_UPSCALER_SCALE"), ("frame_generation","LARP_FRAME_GENERATION"),
            ("frame_generator","LARP_FRAME_GENERATOR")
        }){
            string value=configuration[key];
            if(key=="frame_generator" && configuration["frame_generation"]=="off")continue;
            if(key=="upscaler" && value=="dlss-rr")value="dlss";
            if(key=="frame_generator" && value is "skodar" or "u6-hybrid")value=configuration.CompatibleGenerator;
            if(value!="default" && Catalog.Keys[key].Values.Contains(value))
                plan.Environment[variable]=value;
        }
        try {CheckRunner(plan.FileName);}
        catch(Rejected e) when(runner!=null && e.Code=="six-engine"){throw new Rejected("runner-incompatible");}
        return plan;
    }

    // A SixM runner must load mods, report loader failures, know the SixM host and honour
    // the separate data and cache folders that keep single-player saves untouched.
    internal static void CheckRunner(string path)
    {
        using(var file=File.OpenRead(path)){
            if(file.Length>512*1024*1024)throw new Rejected("six-engine");
            using var pe=new PEReader(file);
            if(pe.PEHeaders.CoffHeader.Machine!=Machine.Amd64)throw new Rejected("six-engine");
        }
        var image=File.ReadAllBytes(path);
        if(image.AsSpan().IndexOf("LARP_NO_MODS"u8)<0 ||
            image.AsSpan().IndexOf("LARP_DATA_DIR"u8)<0 ||
            image.AsSpan().IndexOf("LARP_CACHE_DIR"u8)<0 ||
            image.AsSpan().IndexOf("did not load (Windows error"u8)<0 ||
            image.AsSpan().IndexOf("mod loaded"u8)<0 ||
            image.AsSpan().IndexOf("b99f876b74d4a77f03af5f878223b27bd647b5c35a79d5decd9f716504239e93"u8)<0)
            throw new Rejected("six-engine");
    }

    internal ProcessStartInfo GamePlan(Configuration configuration,string folder,string name,string invitation,bool allowPublic,
        string? runner=null,string? gameFile=null)
    {
        var target=Invitation(invitation,allowPublic);
        Layout(root);
        var plan=RunnerPlan(configuration,runner,gameFile);
        PrepareClient(plan,root,Path.Combine(folder,"SixM","client"),target.Address,target.Pin,name,allowPublic);
        return plan;
    }

    public void Dispose()
    {
        if(server is {} child){
            server=null;
            using(child){
                if(!child.HasExited)child.Kill();
                child.StandardOutput.Dispose();
                child.StandardError.Dispose();
                try {child.StandardInput.Dispose();}catch(IOException){}
            }
        }
        foreach(var file in locks)file.Dispose();
        locks.Clear();
    }
}
