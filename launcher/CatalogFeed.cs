using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Coast;

// The engine, mod and link lists come from the U6 online service (GET /catalog/<kind>.json). Each one is
// signed offline with the launcher's release key: the key that signs launcher updates, under its own
// message prefix. The service only stores and serves the bytes. A list it changed, an older one it
// replays or one meant for another kind fails the check here; the launcher then keeps its last verified
// copy, else the list built into this version. The catalog request carries no account, key or ID.
internal static class CatalogFeed
{
    internal sealed record Envelope(string Kind,long Sequence,string Issued,string Payload,string Signature);
    internal static readonly string[] Kinds=["engines","mods","links"];
    internal const int Limit=256*1024;
    // The lists built into this version count as sequence Floor. Only a signed list with a higher
    // sequence replaces them, so a cached or replayed list never overrides a newer launcher's own.
    // Raise Floor whenever the built-in lists change.
    internal const long Floor=2026121801;
    internal static string Publisher=LauncherRelease.Publisher;
    internal static string Folder=Path.Combine(AppContext.BaseDirectory,"cache","Catalog");
    // Replaced in checks; null means the online service named in this build.
    internal static Func<string,CancellationToken,Task<byte[]?>>? Source=null;
    static readonly JsonSerializerOptions Options=new(){PropertyNameCaseInsensitive=true};
    static readonly HttpClient Http=new(new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,
        ConnectTimeout=TimeSpan.FromSeconds(5),PooledConnectionLifetime=TimeSpan.FromMinutes(5)}){
        Timeout=TimeSpan.FromSeconds(8),MaxResponseContentBufferSize=Limit};

    internal static string Message(string kind,long sequence,byte[] payload)=>
        $"Ultimate6-Catalog-v1\n{kind}\n{sequence}\n{Convert.ToHexString(SHA256.HashData(payload))}";

    // The payload of a correctly signed envelope for this kind; anything else throws InvalidDataException.
    // `fresh`: a list just downloaded must not be dated in the future. The saved copy is not held
    // to the clock again, so turning the PC clock back cannot make it lapse and let an older list in.
    internal static (long Sequence,byte[] Payload) Open(byte[] data,string kind,bool fresh=true)
    {
        if(data.Length is 0 or >Limit || !Kinds.Contains(kind))throw new InvalidDataException();
        try{
            var e=JsonSerializer.Deserialize<Envelope>(data,Options);
            if(e is null || e.Kind!=kind || !Plausible(e.Sequence,fresh) ||
               string.IsNullOrEmpty(e.Payload) || string.IsNullOrEmpty(e.Signature))throw new InvalidDataException();
            byte[] payload=Convert.FromBase64String(e.Payload);
            if(payload.Length is 0 or >Limit)throw new InvalidDataException();
            using var key=CngKey.Import(Convert.FromBase64String(Publisher),CngKeyBlobFormat.EccPublicBlob);
            using var verifier=new ECDsaCng(key);
            if(!verifier.VerifyData(Encoding.UTF8.GetBytes(Message(kind,e.Sequence,payload)),Convert.FromBase64String(e.Signature),HashAlgorithmName.SHA256))
                throw new InvalidDataException();
            return (e.Sequence,payload);
        }catch(Exception ex) when(ex is JsonException or FormatException or CryptographicException or NotSupportedException){
            throw new InvalidDataException();
        }
    }

    // A sequence is a date and a counter (yyyyMMddNN): ten digits, a real date, at most two days ahead.
    // A typo such as an eleventh digit can never lock out every later list.
    internal static bool Plausible(long sequence,bool fresh=true)
    {
        string text=sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return text.Length==10 && sequence>=Floor &&
            DateTime.TryParseExact(text[..8],"yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal|System.Globalization.DateTimeStyles.AdjustToUniversal,out var day) &&
            (!fresh || day<=DateTime.UtcNow.Date.AddDays(2));
    }

    static string FileOf(string kind)=>Path.Combine(Folder,kind+".json");

    // The last verified copy, checked again on every read; only when it is newer than the built-in list.
    internal static (long Sequence,byte[] Payload)? Cached(string kind)
    {
        try{ return Open(File.ReadAllBytes(FileOf(kind)),kind,fresh:false) is var c && c.Sequence>Floor?c:null; }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException){ return null; }
    }

    // Asks the service. Returns the new payload only when it is signed, newer than the copy here and
    // accepted by the caller's content check; only then does it replace the copy here.
    internal static async Task<byte[]?> Refresh(string kind,Func<byte[],bool> accept,CancellationToken cancel=default)
    {
        // The whole exchange, body included, ends after 15 seconds: a slow server cannot hold it open.
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        cancel=limit.Token;
        try{
            byte[]? data=Source!=null?await Source(kind,cancel).ConfigureAwait(false):await Download(kind,cancel).ConfigureAwait(false);
            if(data==null)return null;
            var fresh=Open(data,kind);
            if(fresh.Sequence<=(Cached(kind)?.Sequence??Floor) || !Accepts(accept,fresh.Payload))return null;
            Directory.CreateDirectory(Folder);
            string temp=FileOf(kind)+"."+Guid.NewGuid().ToString("N")+".tmp";
            await File.WriteAllBytesAsync(temp,data,cancel).ConfigureAwait(false);
            File.Move(temp,FileOf(kind),true);
            return fresh.Payload;
        }catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or IOException or
                                   UnauthorizedAccessException or InvalidDataException){
            return null;
        }
    }

    // A content check that fails in any way rejects the list.
    static bool Accepts(Func<byte[],bool> accept,byte[] payload)
    {
        try{ return accept(payload); }
        catch(Exception ex) when(ex is not OutOfMemoryException){ return false; }
    }

    static async Task<byte[]?> Download(string kind,CancellationToken cancel)
    {
        if(DirectoryClient.Service is not {Length:>0} origin || !Uri.TryCreate(origin,UriKind.Absolute,out var root) ||
           root.Scheme!="https" || root.UserInfo!="" || root.PathAndQuery!="/")return null;
        using var response=await Http.GetAsync(new Uri(root,"catalog/"+kind+".json"),HttpCompletionOption.ResponseHeadersRead,cancel).ConfigureAwait(false);
        if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>Limit)return null;
        await using var stream=await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var copy=new MemoryStream();
        var buffer=new byte[16384];
        for(int n;(n=await stream.ReadAsync(buffer,cancel).ConfigureAwait(false))>0;){
            if(copy.Length+n>Limit)return null;
            copy.Write(buffer,0,n);
        }
        return copy.ToArray();
    }
}

// Links the launcher opens in the browser, such as the Ko-fi page. Only plain https addresses.
internal static class LauncherLinks
{
    internal sealed record Set(string Support,string? Fluxer=null);
    static Set? current;
    internal static Set Embedded=>Read(Resource())??new Set("");
    internal static Set Current=>current??=Read(CatalogFeed.Cached("links")?.Payload)??Embedded;
    internal static void Reset()=>current=null;

    static byte[]? Resource()
    {
        using var stream=typeof(LauncherLinks).Assembly.GetManifestResourceStream("U6.Links.catalog.json");
        if(stream==null)return null;
        using var copy=new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    internal static bool Safe(string? link)=>link is {Length:>0 and <=200} && Uri.TryCreate(link,UriKind.Absolute,out var u) &&
        u.Scheme=="https" && u.IsDefaultPort && u.UserInfo=="" && u.HostNameType==UriHostNameType.Dns && u.Query=="" && u.Fragment=="" &&
        link==u.AbsoluteUri.TrimEnd('/') + (link.EndsWith('/')?"/":"");

    internal static bool Invite(string? link) {
        const string prefix="https://fluxer.gg/";
        return Safe(link) && link!.StartsWith(prefix,StringComparison.Ordinal) && link.Length>prefix.Length &&
            link.Skip(prefix.Length).All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    internal static Set? Read(byte[]? payload)
    {
        if(payload==null)return null;
        try{
            var set=JsonSerializer.Deserialize<Set>(payload,new JsonSerializerOptions{PropertyNameCaseInsensitive=true});
            return set!=null && Safe(set.Support) && (set.Fluxer==null || Invite(set.Fluxer))?set:null;
        }catch(JsonException){ return null; }
    }

    internal static bool Use(byte[]? payload)
    {
        if(Read(payload) is not {} set)return false;
        current=set;
        return true;
    }
}
