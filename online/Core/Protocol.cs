using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace U6.Online;

public sealed class Rejected(string code) : IOException(code)
{
    public string Code => Message;
}

public record Pose(float X, float Y, float Z, float Yaw, bool Seated = false)
{
    public bool Valid() => Math.Abs(X)<=50000 && Math.Abs(Y)<=50000 && Math.Abs(Z)<=5000 && Math.Abs(Yaw)<=MathF.Tau;
    public double Distance(Pose p) => Math.Sqrt(Math.Pow(X-p.X,2)+Math.Pow(Y-p.Y,2)+Math.Pow(Z-p.Z,2));
    public Pose Toward(Pose b,float t) => new(float.Lerp(X,b.X,t),float.Lerp(Y,b.Y,t),float.Lerp(Z,b.Z,t),
        MathF.IEEERemainder(Yaw+MathF.IEEERemainder(b.Yaw-Yaw,MathF.Tau)*t,MathF.Tau), b.Seated);
}

public record Player(int Id,string Name,string Role,Pose At, bool InWorld=false);
public record Packet(string Op, int V=1, string? Name=null, string? Text=null, string? Key=null,
    string? Proof=null, string? Invite=null, int Id=0, int Count=0, int Limit=0,
    Player? Who=null, Pose? At=null, long Seq=0);

public static class Wire
{
    public const int Max=4096, Version=1;
    internal static readonly JsonSerializerOptions Json=new() {
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties=false, MaxDepth=6, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault
    };

    public static bool Label(string? s) => s is {Length:>=2 and <=32} && s.Trim()==s &&
        s.All(c=>char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.');
    public static bool Chat(string? s) => s is {Length:>=1 and <=256} && !string.IsNullOrWhiteSpace(s) &&
        !s.Any(c=>char.IsControl(c) || char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format);

    public static async Task Send(Stream stream, Packet packet, CancellationToken ct)
    {
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(packet,Json);
        if(data.Length>Max)throw new Rejected("size");
        byte[] frame=new byte[4+data.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame,data.Length);
        data.CopyTo(frame,4);
        await stream.WriteAsync(frame,ct).ConfigureAwait(false);
    }

    public static async Task<Packet> Read(Stream stream,CancellationToken ct)
    {
        byte[] header=new byte[4];
        await stream.ReadExactlyAsync(header,ct).ConfigureAwait(false);
        int n=BinaryPrimitives.ReadInt32BigEndian(header);
        if(n is <2 or >Max)throw new Rejected("size");
        byte[] bytes=new byte[n];
        await stream.ReadExactlyAsync(bytes,ct).ConfigureAwait(false);
        try {
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=6});
            if(doc.RootElement.ValueKind!=JsonValueKind.Object || !doc.RootElement.TryGetProperty("V",out _))
                throw new Rejected("version");
            var p=JsonSerializer.Deserialize<Packet>(bytes,Json);
            if(p?.V!=Version)throw new Rejected("version");
            if(string.IsNullOrEmpty(p.Op))throw new Rejected("invalid");
            return p;
        } catch(JsonException){throw new Rejected("invalid");}
    }
}

public sealed record Endpoint(string Host,int Port,bool Tls=false)
{
    public override string ToString() => $"{Host} · {Port}"+(Tls?" · TLS":"");
    public void Validate()
    {
        if(Port is <1 or >65535 || string.IsNullOrWhiteSpace(Host) || Host.Length>253 ||
            Uri.CheckHostName(Host)==UriHostNameType.Unknown)throw new Rejected("address");
        if(!Tls && !Host.Equals("localhost",StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(Host,out var ip) || !IPAddress.IsLoopback(ip)))throw new Rejected("tls");
    }
    internal async Task<Stream> Open(CancellationToken ct)
    {
        Validate();
        var tcp=new TcpClient { NoDelay=true };
        try {
            await tcp.ConnectAsync(Host.Equals("localhost",StringComparison.OrdinalIgnoreCase) && !Tls?"127.0.0.1":Host,Port,ct);
            if(!Tls && !IPAddress.IsLoopback(((IPEndPoint)tcp.Client.RemoteEndPoint!).Address))throw new Rejected("tls");
            var stream=tcp.GetStream();
            if(!Tls)return stream;
            var ssl=new SslStream(stream);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{TargetHost=Host},ct);
            return ssl;
        } catch { tcp.Dispose(); throw; }
    }
}

public sealed class Identity : IDisposable
{
    readonly ECDsa signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public string Key=>Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
    public static Identity Load(string path)
    {
        var id=new Identity();
        if(File.Exists(path)) id.signer.ImportPkcs8PrivateKey(File.ReadAllBytes(path),out _);
        else {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write};
            if(!OperatingSystem.IsWindows())options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            using var file=new FileStream(path,options);
            file.Write(id.signer.ExportPkcs8PrivateKey());
        }
        return id;
    }
    static byte[] Payload(string nonce,string name)=>Encoding.UTF8.GetBytes($"U6-RP/1\n{nonce}\n{name}");
    public Packet Join(string nonce,string name,string invite) => new("join",Name:name,Key:Key,Invite:invite,
        Proof:Convert.ToBase64String(signer.SignData(Payload(nonce,name),HashAlgorithmName.SHA256)));
    internal static bool Verify(Packet p,string nonce)
    {
        if(p.Key?.Length!=124 || p.Proof?.Length!=88)return false;
        try {
            using var key=ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(p.Key),out _);
            return key.ExportParameters(false).Curve.Oid.Value==ECCurve.NamedCurves.nistP256.Oid.Value &&
                Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())==p.Key &&
                key.VerifyData(Payload(nonce,p.Name!),Convert.FromBase64String(p.Proof),HashAlgorithmName.SHA256);
        } catch(Exception e) when(e is CryptographicException or FormatException or ArgumentException) { return false; }
    }
    public void Dispose()=>signer.Dispose();
}
