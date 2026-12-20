using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using U6.Online;

namespace Coast;

// Each origin has its own randomly generated device identity. No credentials in arguments,
// updater manifests, launcher.ini, environment variables, crash messages or URLs.
internal sealed class DirectoryClient : IDisposable
{
    internal static string? Service=>typeof(DirectoryClient).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a=>a.Key=="DirectoryOrigin")?.Value;
    readonly HttpClient http;
    readonly string identity;
    readonly byte[] entropy;
    // A prepared key can outlive a failed POST. Keep it for an idempotent retry.
    string Pending=>identity+".pending";
    internal bool Saved=>File.Exists(identity) && !File.Exists(Pending);
    internal void RequireRegistration(){
        File.WriteAllText(Pending,"1");
        Disable();
    }
    // Even six JSON bytes per UTF-16 unit for all 400 contacts and 150 listings fit.
    internal const int MaxSnapshotBytes=512*1024;
    internal bool Enabled=>Saved && File.Exists(identity+".enabled");
    internal sealed record Account(string Id,string Name);
    internal sealed record Contact(string Id,string Name,string State);
    // ServerId: stable, revocable listing identity of the host profile (64 lowercase hex,
    // unrelated to friend ID, key or address). Favourites store only this value and always
    // join through the directory, so the service decides access on every attempt.
    internal sealed record Listing(string Session,string Title,int Slots,string Scope,string? Friend,string? ServerId=null,string? Description=null);
    internal sealed record Snapshot(Account Me,Contact[] Contacts,Listing[] Servers,string? NextServer=null,string? NextBlock=null);
    sealed record Destination(string Title,string Target);
    sealed record Address(string Ip);
    sealed record Payload(string Sealed);
    internal sealed class Failure(int code,bool nameUnavailable=false):Exception(Loc.Translate("Directory operation failed")){
        internal int Code=>code;
        internal bool NameUnavailable=>nameUnavailable;
    }

    internal DirectoryClient(string folder,string origin)
    {
        var url=new Uri(origin,UriKind.Absolute);
        if(url.UserInfo!="" || url.PathAndQuery!="/" || url.Fragment!="" ||
            !(url.Scheme=="https" && url.IsDefaultPort && url.HostNameType==UriHostNameType.Dns
#if DEBUG
              || url.Scheme=="http" && url.Host=="127.0.0.1"
#endif
            ))throw new Failure(400);
        (entropy,identity)=IdentityOf(folder,url.GetLeftPart(UriPartial.Authority));
        Adopt(folder,url.GetLeftPart(UriPartial.Authority));
        var handler=new SocketsHttpHandler{
            AllowAutoRedirect=false,UseCookies=false,UseProxy=false,ConnectTimeout=TimeSpan.FromSeconds(5),
            PooledConnectionLifetime=TimeSpan.FromMinutes(3),
            // Same address family as the UDP transport. A host must prove the IPv4
            // in the listing matches the address seen by the edge.
            ConnectCallback=async (ctx,ct)=>{
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
                try {
                    await socket.ConnectAsync(ctx.DnsEndPoint.Host,ctx.DnsEndPoint.Port,ct);
                    return new NetworkStream(socket,ownsSocket:true);
                }catch{socket.Dispose();throw;}
            }
        };
        http=new HttpClient(handler){BaseAddress=new Uri(url,"v1/"),Timeout=TimeSpan.FromSeconds(9),MaxResponseContentBufferSize=MaxSnapshotBytes};
    }

#if DEBUG
    internal DirectoryClient(string folder,string origin,HttpMessageHandler transport):this(folder,origin){
        var service=http.BaseAddress;
        http.Dispose();
        http=new HttpClient(transport){BaseAddress=service,Timeout=TimeSpan.FromSeconds(9),MaxResponseContentBufferSize=MaxSnapshotBytes};
    }
#endif
    internal static (byte[] Entropy,string File) IdentityOf(string folder,string authority){
        var mix=SHA256.HashData(Encoding.UTF8.GetBytes("U6-directory-v1 "+authority));
        return (mix,Path.Combine(folder,"device-"+Convert.ToHexStringLower(mix)[..16]+".bin"));
    }
    // Where the official service ran before. A profile made there moves along once, and only to the
    // official new address (never to the service of a fork built with another origin): same key, so the
    // same friend ID and name (its record was copied with the move). The old file stays for an older
    // launcher; a marker keeps a deleted profile from coming back.
    internal static readonly (string From,string To)[] Moves=[("https://u6-multiplayer.pages.dev","https://online.ultimate6.workers.dev")];
    void Adopt(string folder,string authority){
        if(File.Exists(identity))return;
        foreach(var old in Moves.Where(m=>m.To==authority).Select(m=>m.From)){
            var (oldEntropy,oldFile)=IdentityOf(folder,old);
            if(!File.Exists(oldFile) || File.Exists(oldFile+".moved"))continue;
            byte[]? key=null;
            try{
                key=ProtectedData.Unprotect(File.ReadAllBytes(oldFile),oldEntropy,DataProtectionScope.CurrentUser);
                if(key.Length!=32)continue;
                byte[] encrypted=ProtectedData.Protect(key,entropy,DataProtectionScope.CurrentUser);
                using(var stream=new FileStream(identity,FileMode.CreateNew,FileAccess.Write,FileShare.None))stream.Write(encrypted);
                if(File.Exists(oldFile+".enabled"))File.WriteAllText(identity+".enabled","1");
                File.WriteAllText(oldFile+".moved",authority);
                return;
            }catch(Exception e) when(e is CryptographicException or IOException or UnauthorizedAccessException){
            }finally{ if(key!=null)CryptographicOperations.ZeroMemory(key); }
        }
    }
    void CreateIdentity(){
        Directory.CreateDirectory(Path.GetDirectoryName(identity)!);
        if(File.Exists(identity))return;
        File.WriteAllText(Pending,"1");
        byte[] key=RandomNumberGenerator.GetBytes(32);
        try{
            byte[] encrypted=ProtectedData.Protect(key,entropy,DataProtectionScope.CurrentUser);
            using var stream=new FileStream(identity,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(encrypted);
        }finally{CryptographicOperations.ZeroMemory(key);}
    }
    async Task<T> Post<T>(string method,object data,CancellationToken ct)
    {
        byte[] key=ProtectedData.Unprotect(File.ReadAllBytes(identity),entropy,DataProtectionScope.CurrentUser);
        using var request=new HttpRequestMessage(HttpMethod.Post,method){Content=JsonContent.Create(data)};
        try {
            if(key.Length!=32)throw new Failure(401);
            request.Headers.Authorization=new("Bearer",Convert.ToHexStringLower(key));
        } finally {CryptographicOperations.ZeroMemory(key);}
        using var response=await http.SendAsync(request,ct);
        if(response.StatusCode==HttpStatusCode.Conflict){
            try{
                var body=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if(body.ValueKind==JsonValueKind.Object && body.TryGetProperty("error",out var error) &&
                    error.ValueKind==JsonValueKind.String && error.GetString()=="name_unavailable")
                    throw new Failure(409,nameUnavailable:true);
            }catch(JsonException){ /* Older directory versions do not specify a reason. */ }
        }
        if(response.StatusCode!=HttpStatusCode.OK)throw new Failure((int)response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(ct))??throw new Failure(502);
    }
    Task Send(string method,object data,CancellationToken ct)=>Post<JsonElement>(method,data,ct);
    // The directory authenticates the owner. Local SixM and chat names still use Wire.Label.
    static bool ProfileName(string? value)=>Wire.Label(value) || value is {Length:1} && char.IsAsciiDigit(value[0]);
    static bool CanSubmitName(string value)=>ProfileName(value) && (value.All(char.IsDigit) || !PrivateLabel(value));
    internal async Task Enable(string name,CancellationToken ct){
        if(name.Length==0 && Saved){
            await Sync(ct);
            File.WriteAllText(identity+".enabled","1");
            return;
        }
        if(!CanSubmitName(name))throw new Failure(400);
        CreateIdentity();
        await Send("register",new{name},ct);
        File.Delete(Pending);
        File.WriteAllText(identity+".enabled","1");
    }
    internal void Disable()=>File.Delete(identity+".enabled");
    internal async Task Delete(CancellationToken ct){
        await Send("delete",new{},ct);
        Disable();
        File.Delete(identity);
    }
    internal Task Rename(string name,CancellationToken ct){
        if(!CanSubmitName(name))throw new Failure(400);
        return Send("rename",new{name},ct);
    }
    internal Task Change(string id,string action,CancellationToken ct)=>Send("contact",new{id,action},ct);
    static bool Hex(string? value,int n)=>value?.Length==n && value.All(char.IsAsciiHexDigit);
    static bool LowerHex(string? value,int n)=>value?.Length==n && value.All(c=>char.IsAsciiDigit(c) || c is >='a' and <='f');

    internal enum DescriptionCheck{Ok,TooLong,Characters,Link,Address,Secret}
    static readonly Regex PrivateData=new(@"u6-[a-f0-9]{8}|[a-f0-9]{24,}|(?:[a-f0-9]{8}[- –—]*){3}[a-f0-9]{8}|[a-z0-9]{40,}|(?=[a-z0-9+/_=-]*[0-9+=])[a-z0-9+/_=-]{40,}",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);
    internal static bool PrivateLabel(string text){
        string value=NormalizeDescription(text);
        return PrivateData.IsMatch(value) || AddressLike.IsMatch(value);
    }
    // Same rules as the directory Worker. Plain German or English text, at most 200
    // characters, no markup, links, IP addresses, line breaks, control or invisible characters.
    static readonly Regex Prose=new(@"\A[\p{L}0-9 .,!?:;'""()\-–—&+#%*/„“”‚‘’]*\z",RegexOptions.CultureInvariant);
    static readonly Regex LinkLike=new(@"//|[\p{L}0-9]\.\p{L}{2}|&[#\p{L}0-9]+;",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);
    static readonly Regex AddressLike=new(@"::|[0-9]{1,3}(?:\.[0-9]{1,3}){3}|(?:[0-9a-f]{1,4}:){3,}[0-9a-f]{1,4}",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);
    // Applied before sending: compatibility forms such as full-width letters become plain text.
    internal static string NormalizeDescription(string? text){
        try{return (text??"").Normalize(NormalizationForm.FormKC).Trim();}
        catch(ArgumentException){return text??"";} // Invalid UTF-16: left as is and rejected below.
    }
    internal static DescriptionCheck CheckDescription(string? text){
        if(string.IsNullOrEmpty(text))return DescriptionCheck.Ok;
        if(text.Length>200)return DescriptionCheck.TooLong;
        // Prose first: it excludes lone surrogates, on which IsNormalized would throw.
        if(!Prose.IsMatch(text) || text!=text.Trim() || !text.IsNormalized(NormalizationForm.FormKC))return DescriptionCheck.Characters;
        if(PrivateData.IsMatch(text))return DescriptionCheck.Secret;
        if(AddressLike.IsMatch(text))return DescriptionCheck.Address;
        return LinkLike.IsMatch(text)?DescriptionCheck.Link:DescriptionCheck.Ok;
    }
    internal async Task<Snapshot> Sync(CancellationToken ct,string? serverAfter=null,string? blockAfter=null){
        Snapshot s;
        try{
            s=await Post<Snapshot>("sync",new{singleDigitNames=true,serverAfter=serverAfter??"",blockAfter=blockAfter??""},ct);
        }catch(HttpRequestException e) when(e.HttpRequestError==HttpRequestError.ConfigurationLimitExceeded){
            throw new Failure(413);
        }
        if(s.Me==null || !Hex(s.Me.Id,16) || !ProfileName(s.Me.Name) ||
            s.Contacts is not {Length:<=400} || s.Servers is not {Length:<=150} ||
            s.NextServer!=null && (!Regex.IsMatch(s.NextServer,@"\A(friends|public):[0-9a-f]{64}\z") ||
                string.CompareOrdinal(s.NextServer,serverAfter)<=0) ||
            s.NextBlock!=null && (!LowerHex(s.NextBlock,16) || string.CompareOrdinal(s.NextBlock,blockAfter)<=0) ||
            s.Contacts.Any(p=>p==null || !Hex(p.Id,16) || !ProfileName(p.Name) || p.State is not ("sent" or "received" or "friends" or "blocked")) ||
            s.Servers.Any(v=>v==null || !Hex(v.Session,64) || !Wire.Label(v.Title) || v.Slots is <2 or >32 ||
                !(v.Scope=="public" && v.Friend==null || v.Scope=="friends" && Hex(v.Friend,16)) ||
                v.ServerId!=null && !LowerHex(v.ServerId,64)))
            throw new Failure(502);
        // A description the local rules do not accept is dropped, never shown, never fatal.
        return s with {Servers=s.Servers.Select(v=>v.Description is {Length:>0} d && CheckDescription(d)==DescriptionCheck.Ok?
            v:v with {Description=null}).ToArray()};
    }
    // Gives the own profile a new listing identity. Favourites others saved stop matching.
    internal Task ResetServerId(CancellationToken ct)=>Send("rotate",new{},ct);

    internal sealed record Lease(string Session,string? Code,string? PublicAddress=null);
    static byte[] KeyFor(string code){
        if(!Regex.IsMatch(code,@"\AU6-(?:[A-F0-9]{8}-){3}[A-F0-9]{8}\z"))throw new Failure(400);
        return Convert.FromHexString(code[3..].Replace("-",""));
    }
    static string SessionFor(byte[] key)=>Convert.ToHexStringLower(SHA256.HashData(key));
    internal static (Lease Lease,string Ciphertext) Seal(string invitation){
        byte[] key=RandomNumberGenerator.GetBytes(16),plain=Encoding.UTF8.GetBytes(invitation);
        string code="U6-"+string.Join("-",Convert.ToHexString(key).Chunk(8).Select(c=>new string(c)));
        byte[] packet=new byte[28+plain.Length];
        RandomNumberGenerator.Fill(packet.AsSpan(0,12));
        using var aes=new AesGcm(key,16);
        aes.Encrypt(packet.AsSpan(0,12),plain,packet.AsSpan(28),packet.AsSpan(12,16),"U6-code-v1"u8);
        return (new(SessionFor(key),code),Convert.ToBase64String(packet));
    }
    internal static string Unseal(string code,string ciphertext){
        byte[] packet=Convert.FromBase64String(ciphertext);
        if(packet.Length is <29 or >420)throw new Failure(400);
        using var aes=new AesGcm(KeyFor(code),16);
        byte[] plain=new byte[packet.Length-28];
        aes.Decrypt(packet.AsSpan(0,12),packet.AsSpan(28),packet.AsSpan(12,16),plain,"U6-code-v1"u8);
        string invitation=new UTF8Encoding(false,true).GetString(plain);
        var target=SixRuntime.Invitation(invitation,true);
        if(target.Address.StartsWith("127.") || !Wire.Label(SixRuntime.Unpack(invitation).Title))throw new Failure(400);
        return invitation;
    }
    internal async Task<string> Forwarded(string invitation,CancellationToken ct){
        var target=SixRuntime.Invitation(invitation);
        if(target.Address.StartsWith("127."))throw new Failure(400);
        string ip=(await Post<Address>("address",new{},ct)).Ip;
        if(!RouterLease.PublicIPv4(ip))throw new Failure(422);
        return SixRuntime.GuestShare(SixRuntime.Unpack(invitation).Title,target.Address,target.Pin,
            ip+":"+target.Address.Split(':')[1]);
    }
    async Task<Lease> RegisterSession(Lease lease,object data,CancellationToken ct){
        ct.ThrowIfCancellationRequested();
        // Once sent, wait for the bounded response even on window close. The caller
        // can then revoke a late success instead of leaving an orphan until expiry.
        try{
            await Send("publish",data,CancellationToken.None);
            return lease;
        }catch(Exception e) when(e is HttpRequestException or OperationCanceledException or JsonException or Failure {Code:>=500}){
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try{await Stop(lease,timeout.Token);}catch(Exception){throw new Failure(504);}
            throw;
        }
    }
    // The description is optional and only sent for friends or public listings; codes ignore it.
    internal async Task<Lease> Publish(string scope,string invitation,int slots,CancellationToken ct,string description=""){
        var endpoint=SixRuntime.Invitation(invitation,true);
        if(endpoint.Address.StartsWith("127."))throw new Failure(400);
        var parts=endpoint.Address.Split(':');
        if(scope=="code"){
            var (lease,sealedText)=Seal(invitation);
            // Keep the address out of the stored code. Check it at the client for WAN codes only.
            if(RouterLease.PublicIPv4(parts[0])){
                lease=lease with {PublicAddress=parts[0]};
                await CheckAddress(lease,ct);
            }
            return await RegisterSession(lease,new{scope,session=lease.Session,@sealed=sealedText},ct);
        }
        if(!RouterLease.PublicIPv4(parts[0]) || scope is not ("friends" or "public"))throw new Failure(422);
        description=NormalizeDescription(description);
        if(CheckDescription(description)!=DescriptionCheck.Ok)throw new Failure(400);
        string session=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        string title=SixRuntime.Unpack(invitation).Title;
        if(PrivateLabel(title))throw new Failure(400);
        return await RegisterSession(new(session,null),
            new{session,scope,title,slots,ip=parts[0],port=int.Parse(parts[1]),pin=endpoint.Pin,description},ct);
    }
    async Task CheckAddress(Lease lease,CancellationToken ct){
        if(lease.PublicAddress!=null && (await Post<Address>("address",new{},ct)).Ip!=lease.PublicAddress)
            throw new Failure(422);
    }
    internal async Task Renew(Lease lease,CancellationToken ct){
        await CheckAddress(lease,ct);
        await Send("renew",new{lease.Session},ct);
    }
    internal Task Stop(Lease lease,CancellationToken ct)=>Send("stop",new{lease.Session},ct);
    internal async Task<string> Resolve(string code,CancellationToken ct){
        code=code.Trim().ToUpperInvariant();
        var result=await Post<Payload>("resolve",new{session=SessionFor(KeyFor(code))},ct);
        return Unseal(code,result.Sealed);
    }
    internal async Task<string> Join(Listing listing,CancellationToken ct){
        var row=await Post<Destination>("join",new{listing.Session},ct);
        if(row.Title!=listing.Title)throw new Failure(410);
        var endpoint=SixRuntime.Invitation("join "+row.Target,true);
        if(!RouterLease.PublicIPv4(endpoint.Address.Split(':')[0]))throw new Failure(502);
        return SixRuntime.Share(row.Title,endpoint.Address,endpoint.Pin,true);
    }
    public void Dispose()=>http.Dispose();
}
