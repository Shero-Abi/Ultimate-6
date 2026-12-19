using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

// "Report a bug": the player's text, a short description of the PC and, if wanted, the tails of the
// launcher's and engine's logs go to the U6 online service (POST /v1/report). Anonymous: no account, no
// key, nothing in the launcher that could be misused. Before anything leaves the PC the logs lose the
// Windows user and computer name, user folders, e-mail and network addresses and anything that looks
// like a key; the player sees exactly what is sent (Preview) before pressing Send.
internal static partial class BugReport
{
    internal static readonly string[] Categories=["crash","graphics","performance","launcher","online","other"];
    internal static string CategoryLabel(string c)=>c switch {
        "crash"=>T("Crash","Absturz"), "graphics"=>T("Graphics","Grafik"), "performance"=>T("Performance","Leistung"),
        "launcher"=>"Launcher", "online"=>"Online", _=>T("Other","Sonstiges")};
    internal const int TextMax=4000, ContactMax=100, LogsMax=98304, LogBytesMax=256*1024;
    internal sealed record Payload(string Category,string Version,string Engine,string Text,string? Contact,
        Dictionary<string,string> System,string? Logs);

    // Control, zero-width and bidirectional formatting characters (the service refuses them).
    [GeneratedRegex(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F\u200B-\u200F\u2028-\u202E\u2060-\u2069\uFEFF]",RegexOptions.None,250)]
    private static partial Regex Hidden();
    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B[@-_]",RegexOptions.None,250)]
    private static partial Regex Ansi();
    // A user folder in any spelling: C:\Users\name, C:/Users/name, \\?\C:\Users\name, Z:\home\name, /Users/name.
    [GeneratedRegex(@"(?<lead>[\\/]+(?:users|home|documents and settings|dokumente und einstellungen)[\\/]+)(?<name>[^\\/\r\n""'<>|:*?]+)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,250)]
    private static partial Regex UserFolder();
    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}",RegexOptions.CultureInvariant,250)]
    private static partial Regex Mail();
    [GeneratedRegex(@"(?<![\d.])(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}(?![\d.]*\d)",RegexOptions.CultureInvariant,250)]
    private static partial Regex Ipv4();
    [GeneratedRegex(@"(?<![0-9a-f:])(?:(?:[0-9a-f]{1,4}:){4,7}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,6}:(?:[0-9a-f]{1,4}:){0,5}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,7}:)(?![0-9a-f:])",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,250)]
    private static partial Regex Ipv6();
    [GeneratedRegex(@"(?<key>\bbearer)(?<sep>\s+)(?<value>[^\s""',;]{6,})|(?<key>\b(?:token|secret|password|passwort|api[_-]?key|authorization|cookie)\b)(?<sep>[""']?\s*[:=]\s*[""']?)(?<value>(?:bearer\s+)?[^\s""',;]{6,})",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,250)]
    private static partial Regex Secret();
    [GeneratedRegex(@"\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,250)]
    private static partial Regex GuidPattern();
    [GeneratedRegex(@"\b[0-9a-f]{2}(?:-[0-9a-f]{2}){5}\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,250)]
    private static partial Regex Mac();
    // Any other absolute path (another drive, a folder named after someone): only its file name stays.
    // (A folder name may hold spaces, but no ", " or "; ": those end the sentence around the path.)
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}<])[A-Za-z]:[\\/]+(?:(?:(?![,;]\s)[^\\/\r\n""'<>|:*?])+[\\/]+)*(?<leaf>[^\\/\r\n""'<>|:*?\s,;]*)",RegexOptions.CultureInvariant,250)]
    private static partial Regex DrivePath();
    // Network paths: computer and share names go.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}<>\\/])\\\\(?![?.][\\/])[^\\/\s""'<>|]+(?:[\\/]+[^\\/\s""'<>|]+)?",RegexOptions.CultureInvariant,250)]
    private static partial Regex NetworkPath();
    // Keys, profile and invitation codes: long hex runs and long base64-like runs with a digit.
    [GeneratedRegex(@"\b[0-9a-f]{32,}\b|\bu6-[0-9a-f]{8,}\b|(?=[A-Za-z0-9+_=-]*\d)(?<![A-Za-z0-9+_=-])[A-Za-z0-9+_=-]{40,}",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,250)]
    private static partial Regex Token();

    internal static string Plain(string text,int max,bool lines) {
        text=Hidden().Replace(text.Replace("\r\n","\n").Replace('\r','\n'),"");
        if(!lines)text=Regex.Replace(text,@"[\n\t]+"," ");
        text=text.Trim();
        return text.Length>max?text[..max].TrimEnd():text;
    }

    // Names of this PC and user, as they may appear inside log lines (only those of three letters or more:
    // a shorter name would also wipe ordinary words).
    internal static string[] LocalNames() {
        var names=new List<string>{Environment.UserName,Environment.MachineName,Environment.UserDomainName};
        try { names.Add(Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\','/'))); } catch(Exception e) when(e is IOException or PlatformNotSupportedException) { }
        string[] placeholders=["user","email","removed"];
        return names.Where(n=>!string.IsNullOrWhiteSpace(n) && n.Trim().Length>=3 && !placeholders.Contains(n.Trim(),StringComparer.OrdinalIgnoreCase))
            .Select(n=>n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Logs are cleaned in blocks of lines: every pattern then works on a few kilobytes at a time, so a long log
    // cannot run into a pattern's time limit (a block that does is left out, never sent uncleaned).
    internal static string CleanLog(string text,IEnumerable<string> names,IEnumerable<(string Path,string Label)>? roots=null) {
        var local=names.ToArray();
        var known=(roots??[]).ToArray();
        var result=new StringBuilder(text.Length);
        int start=0;
        while(start<text.Length) {
            int end=Math.Min(text.Length,start+16384);
            if(end<text.Length) {
                int nl=text.LastIndexOf('\n',end-1,end-start);
                if(nl>start)end=nl+1;
                else {
                    // One very long line: up to its end, at most 64 KiB in one block.
                    int next=text.IndexOf('\n',end);
                    end=Math.Min(next<0?text.Length:next+1,start+65536);
                }
            }
            result.Append(Clean(text[start..end],local,known));
            start=end;
        }
        return result.ToString();
    }

    // Known folders by name: the launcher's, the game's and Windows' own. They keep the part below them, which
    // tells what went wrong (<launcher>\engines\…\u6.exe), without the folder names above it.
    internal static (string Path,string Label)[] LocalRoots(string? launcher,string? game) {
        var roots=new List<(string,string)>();
        void Add(string? path,string label) {
            if(string.IsNullOrWhiteSpace(path))return;
            try { path=Path.GetFullPath(path).TrimEnd('\\','/'); } catch(Exception e) when(e is ArgumentException or NotSupportedException or PathTooLongException or IOException) { return; }
            if(path.Length>3)roots.Add((path,label));
        }
        Add(launcher,"<launcher>");
        Add(game,"<game>");
        Add(Environment.GetEnvironmentVariable("OneDrive"),"<onedrive>");
        Add(Path.GetTempPath(),"<temp>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"<localappdata>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"<appdata>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"<userprofile>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"<programs-x86>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"<programs>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"<programdata>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"<windows>");
        return roots.OrderByDescending(r=>r.Item1.Length).ToArray();
    }

    internal static string Clean(string text,IEnumerable<string> names,IEnumerable<(string Path,string Label)>? roots=null) {
        try {
            text=Ansi().Replace(text,"");
            text=Hidden().Replace(text.Replace("\r\n","\n"),"");
            foreach(var (path,label) in roots??[]) {
                // Any separator spelling: C:\a\b, C:/a/b, C:\\a\\b (escaped), \\?\C:\a\b.
                var pattern=string.Join(@"[\\/]+",path.Split('\\','/').Select(Regex.Escape))+@"(?=[\\/""'\s:;,)\]]|$)";
                text=Regex.Replace(text,pattern,label,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
            }
            text=UserFolder().Replace(text,m=>m.Groups["lead"].Value+"<user>");
            text=NetworkPath().Replace(text,@"\\<network>");
            text=DrivePath().Replace(text,m=>@"<path>\"+m.Groups["leaf"].Value);
            text=Mail().Replace(text,"<email>");
            foreach(var name in names.OrderByDescending(n=>n.Length))
                text=Regex.Replace(text,@"(?<![\p{L}\p{Nd}])"+Regex.Escape(name)+@"(?![\p{L}\p{Nd}])","<user>",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
            text=Secret().Replace(text,m=>m.Groups["key"].Value+m.Groups["sep"].Value+"<removed>");
            text=GuidPattern().Replace(text,"<guid>");
            text=Token().Replace(text,"<id>");
            text=Mac().Replace(text,"<mac>");
            text=Ipv4().Replace(text,m=>m.Value.StartsWith("127.") || m.Value=="0.0.0.0"?m.Value:"<ip>");
            text=Ipv6().Replace(text,m=>m.Value.Any(char.IsAsciiDigit)?"<ip6>":m.Value);
            return text;
        } catch(RegexMatchTimeoutException) {
            // Never send a text the cleaning could not finish.
            return T("(lines left out: they could not be cleaned)","(Zeilen weggelassen: konnten nicht bereinigt werden)")+"\n";
        }
    }

    // The end of a log, from a line start, without locking out a running game that writes it.
    internal static string? Tail(string path,int bytes) {
        try {
            if(!File.Exists(path))return null;
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            long start=Math.Max(0,file.Length-bytes);
            file.Seek(start,SeekOrigin.Begin);
            var buffer=new byte[file.Length-start];
            file.ReadExactly(buffer);
            var text=Encoding.UTF8.GetString(buffer);
            if(start>0 && text.IndexOf('\n') is int nl and >=0)text=text[(nl+1)..];
            return text;
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) { return null; }
    }

    // The logs that tell what went wrong, newest part of each, cleaned and packed (gzip, base64).
    internal static string? PackLogs(IEnumerable<(string Name,string Path,int Bytes)> logs,IEnumerable<string> names,out string preview,
        IEnumerable<(string Path,string Label)>? roots=null,int limit=LogsMax) {
        var list=logs.ToArray();
        var local=names.ToArray();
        var known=(roots??[]).ToArray();
        // Hard-to-pack logs give up their older lines first, half at a time.
        for(double share=1;share>=1.0/1024;share/=2) {
            var text=new StringBuilder();
            foreach(var (name,path,bytes) in list) {
                var tail=Tail(path,(int)(Math.Min(bytes,LogBytesMax)*share));
                if(tail==null)continue;
                text.Append("===== ").Append(name).Append(" =====\n").Append(CleanLog(tail,local,known).TrimEnd()).Append("\n\n");
            }
            preview=text.ToString();
            if(preview.Length==0)return null;
            using var packed=new MemoryStream();
            using(var gzip=new GZipStream(packed,CompressionLevel.SmallestSize,true))gzip.Write(Encoding.UTF8.GetBytes(preview));
            var data=Convert.ToBase64String(packed.ToArray());
            if(data.Length<=limit)return data;
        }
        preview="";
        return null;
    }

    internal static readonly Dictionary<string,int> SystemLimits=new(){
        ["os"]=200,["cpu"]=200,["ram"]=60,["gpu"]=200,["vram"]=60,["driver"]=100,["display"]=200,["engine"]=200,["settings"]=800};

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window,IntPtr dc);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc,int index);
    static string Display() {
        int w=GetSystemMetrics(0), h=GetSystemMetrics(1), hz=0;
        var dc=GetDC(IntPtr.Zero);
        if(dc!=IntPtr.Zero){ hz=GetDeviceCaps(dc,116); ReleaseDC(IntPtr.Zero,dc); }
        return w>0?$"{w} × {h}"+(hz>1?$" · {hz} Hz":"")+$" · {GetSystemMetrics(80)} "+T("display(s)","Bildschirm(e)"):"";
    }

    internal static Dictionary<string,string> Describe(string engine,string settings) {
        var adapters=Hardware.Adapters.OrderByDescending(a=>a.Memory).ToArray();
        var system=new Dictionary<string,string>{
            ["os"]=Hardware.Windows, ["cpu"]=Hardware.Processor, ["ram"]=Hardware.Memory,
            ["gpu"]=string.Join(" | ",adapters.Select(a=>a.Name)),
            ["vram"]=string.Join(" | ",adapters.Select(a=>a.MemoryText)),
            ["driver"]=adapters.FirstOrDefault()?.Driver??"",
            ["display"]=Display(), ["engine"]=engine, ["settings"]=settings};
        return system.Where(p=>p.Value.Length>0).ToDictionary(p=>p.Key,p=>Plain(p.Value,SystemLimits[p.Key],false));
    }

    internal static string EngineName(string name) {
        var kept=Regex.Replace(name,@"[^\p{L}\p{Nd} ._()+-]","").Trim();
        return kept.Length==0?"Ultimate 6":kept.Length>60?kept[..60]:kept;
    }

    // Plain UTF-8 in the request (no \uXXXX for "+" or umlauts), so its size is what the service counts.
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal const int RequestMax=126*1024;
    internal static int Size(Payload p)=>JsonSerializer.SerializeToUtf8Bytes(p,Json).Length;

    // What Preview shows: the request body as it will be sent, logs unpacked.
    internal static string Show(Payload p,string logs)=>JsonSerializer.Serialize(p with{Logs=null},new JsonSerializerOptions(Json){WriteIndented=true,
        Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})+(logs.Length>0?"\n\n"+T("Logs (packed when sent):","Protokolle (beim Senden gepackt):")+"\n\n"+logs:"");

    internal sealed class Refused(int code,string message):Exception(message){ internal int Code=>code; }

#if DEBUG
    internal static HttpMessageHandler? TestTransport { get; set; }
#else
    static HttpMessageHandler? TestTransport=>null;
#endif
    static HttpClient Client(Uri origin) {
        HttpMessageHandler handler=new SocketsHttpHandler{
            AllowAutoRedirect=false,UseCookies=false,UseProxy=false,ConnectTimeout=TimeSpan.FromSeconds(6),
            // IPv4, as the online service accepts only that (see DirectoryClient).
            ConnectCallback=async (ctx,ct)=>{
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
                try { await socket.ConnectAsync(ctx.DnsEndPoint.Host,ctx.DnsEndPoint.Port,ct); return new NetworkStream(socket,ownsSocket:true); }
                catch { socket.Dispose(); throw; }
            }};
#if DEBUG
        if(TestTransport!=null)handler=TestTransport;
#endif
        return new HttpClient(handler,TestTransport==null){BaseAddress=new Uri(origin,"v1/"),Timeout=TimeSpan.FromSeconds(20),MaxResponseContentBufferSize=4096};
    }

    internal static Uri? Origin=>DirectoryClient.Service is string s && Uri.TryCreate(s,UriKind.Absolute,out var u) &&
        (u.Scheme=="https"
#if DEBUG
         || u.Scheme=="http" && u.Host=="127.0.0.1"
#endif
        )?u:null;

    sealed record Answer(string? Id);

    internal static async Task<string> Send(Payload payload,Uri origin,CancellationToken cancel) {
        using var http=Client(origin);
        using var response=await http.PostAsJsonAsync("report",payload,Json,cancel).ConfigureAwait(false);
        int code=(int)response.StatusCode;
        if(code==200 && await response.Content.ReadFromJsonAsync<Answer>(Json,cancel).ConfigureAwait(false) is {Id:{} id} && Regex.IsMatch(id,"^[a-f0-9]{12}$"))
            return id;
        throw new Refused(code,code switch {
            429=>T("Enough reports have arrived from this connection today. Thank you, please try again tomorrow.",
                   "Von diesem Anschluss sind heute schon genug Reports angekommen. Danke, versuch es gern morgen wieder."),
            413=>T("The report is too large.","Der Report ist zu groß."),
            400=>T("The service did not accept the report. Check the text and try again.","Der Dienst hat den Report nicht angenommen. Prüfe den Text und versuch es noch einmal."),
            403=>T("The service accepts reports over IPv4 only.","Der Dienst nimmt Reports nur über IPv4 an."),
            _=>T("The service is not reachable right now. Your text stays here; try again later.","Der Dienst ist gerade nicht erreichbar. Dein Text bleibt erhalten, versuch es später noch einmal.")});
    }
}
