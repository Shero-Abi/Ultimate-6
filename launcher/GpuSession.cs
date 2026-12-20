using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Coast.Loc;

namespace Coast;

internal record GpuRow(string Name, double Ms, double? Calls, double? Max, string? Target, bool Alt);
internal record GpuSample(long Seq,int Frames,double? Graphics,double? Compute,double Lost,List<GpuRow> Rows,
                          string Effective,long Generation,bool Pure,string Missing);
internal sealed class GpuSession(string root)
{
    internal string Root=>root;
    internal string? Message {get;private set;}
    internal string Result {get;private set;}="";
    internal bool Pending=>pending>0;
    internal bool Connected=>token!=null;
    internal bool Comparing=>trial!=null;
    internal bool Exported(string hash)=>Connected && target==hash && File.Exists(At("hot",hash,"original.dxil"));
    internal bool HasVariant(string hash)=>Exported(hash) && available;
    internal static bool ValidHash(string s)=>s.Length==16 && s.All(char.IsAsciiHexDigit);
    string At(params string[] parts)=>Path.Combine([root,..parts]);
    long seq,lastReport,pending,generation;
    string? token;
    string target="",effective="";
    bool available,identical;
    int binds;
    DateTime deadline;
    Trial? trial;

    static JsonElement? Read(string path) {
        if(!File.Exists(path))return null;
        try {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(stream.Length>8*1024*1024)throw new InvalidDataException(Loc.Translate("GPU report > 8 MiB"));
            return JsonSerializer.Deserialize<JsonElement>(stream);
        } catch(IOException){return null;}
        catch(JsonException){return null;}
    }
    static string Str(JsonElement obj,string key)=>obj.TryGetProperty(key,out var v)?v.GetString()??"":"";
    static long Int(JsonElement obj,string key)=>obj.TryGetProperty(key,out var v) && v.TryGetInt64(out long n)?n:0;
    static double? Num(JsonElement obj,string key)=>obj.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():null;
    static bool Yes(JsonElement obj,string key)=>obj.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.True;
    static IEnumerable<JsonElement> Items(JsonElement obj,string key)=>obj.TryGetProperty(key,out var a) && a.ValueKind==JsonValueKind.Array?a.EnumerateArray():[];
    static bool Schema(JsonElement obj)=>Str(obj,"schema")=="u6-dev/1";
    internal static GpuSample Decode(JsonElement raw) {
        if(!Schema(raw))throw new InvalidDataException(Loc.Translate("Unknown GPU report version"));
        double? Queue(string name) {
            foreach(var q in Items(raw,"queues"))
                if(Str(q,"queue")==name && Yes(q,"available"))return Num(q,"ms_per_frame");
            return null;
        }
        var rows=new List<GpuRow>();
        foreach(var item in Items(raw,"top").Concat(Items(raw,"between"))) {
            if(Num(item,"ms_per_frame") is not double ms)continue;
            string name=Str(item,"name");
            var match=Regex.Match(name,@"\bcompute\s+([0-9a-f]{16})\b");
            bool alt=item.TryGetProperty("dev_alt",out var a) && a.ValueKind==JsonValueKind.Object;
            string? hash=match.Success?match.Groups[1].Value:alt?Str(a,"target"):null;
            rows.Add(new((Str(item,"queue")=="compute"?"C  ":"G  ")+name,ms,Num(item,"per_frame"),Num(item,"longest_ms"),hash,alt));
        }
        var hot=raw.GetProperty("hot");
        return new(Int(raw,"seq"),checked((int)Int(raw,"frames")),Queue("graphics"),Queue("compute"),
            Num(raw,"marks_not_taken_per_frame")??double.NaN,rows,Str(hot,"effective"),Int(hot,"generation"),Yes(hot,"pure"),
            string.Join(" · ",Items(raw,"missing").Select(x=>x.GetString())));
    }
    void Send(params string[] commands) {
        if(!Connected)throw new InvalidOperationException(T("Engine not ready.","Engine noch nicht bereit."));
        var text=new StringBuilder();
        foreach(string cmd in commands)text.Append(++seq).Append(' ').Append(cmd).Append('\n');
        var tmp=At("command.tmp");
        File.WriteAllText(tmp,text.ToString(),new UTF8Encoding(false));
        File.Move(tmp,At("command.txt"),true);
        pending=seq;
        deadline=DateTime.UtcNow.AddSeconds(25);
        Message=T("Waiting for engine confirmation…","Warte auf Bestätigung der Engine…");
    }
    internal void Export(string hash) {
        if(!ValidHash(hash))throw new ArgumentException(Loc.Translate("Expected 16 hex digits"));
        Send("target "+hash);
        available=false;
    }
    internal void Import(string hash,string file) {
        if(!Exported(hash))throw new InvalidOperationException(Loc.Translate("Export original first"));
        using var source=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        Span<byte> magic=stackalloc byte[4];
        if(source.Length is <32 or >8388608 || source.Read(magic)!=4 || !magic.SequenceEqual("DXBC"u8))
            throw new InvalidDataException(T("Choose a DXIL container up to 8 MiB.","Wähle einen DXIL-Container bis 8 MiB."));
        var relative="alt/"+hash+"-"+Guid.NewGuid().ToString("N")+".dxil";
        Directory.CreateDirectory(At("alt"));
        source.Position=0;
        using(var dest=new FileStream(At(relative),FileMode.CreateNew,FileAccess.Write,FileShare.None))source.CopyTo(dest);
        Send("load "+relative);
    }
    internal void Apply(string hash) {
        if(!HasVariant(hash))throw new InvalidOperationException(Loc.Translate("No compatible variant"));
        Send("alt");
    }
    internal void Restore()=>Send("orig");
    internal void Compare(string hash) {
        if(!HasVariant(hash) || Pending || identical)
            throw new InvalidOperationException(T("Load a distinct variant first.","Lade zuerst eine abweichende Variante."));
        trial=new Trial(hash,generation);
        Result="";
        try {Advance();} catch {trial=null;throw;}
    }
    void Advance() {
        var t=trial!;
        t.Until=DateTime.UtcNow.AddSeconds(55);
        t.Settle=true;
        Send("mark "+t.Label,t.Alt?"alt":"orig");
    }
    internal void Cancel() {
        trial=null;
        Result=T("Test stopped. Requesting the original.","Test beendet. Original angefordert.");
        Restore();
    }
    internal void End() {
        if(Comparing)Result=T("Session ended before comparison finished.","Sitzung vor Abschluss des Vergleichs beendet.");
        trial=null;
        pending=0;
        token=null;
    }

    internal GpuSample? Poll() {
        if(token==null) {
            if(Read(At("session.json")) is not JsonElement s)return null;
            if(!Schema(s) || !Yes(s,"enabled") || Int(s,"pid")<=0 || Str(s,"token")=="") {
                Message=T("Analysis unavailable. ","Analyse nicht verfügbar. ")+Str(s,"reason");return null;
            }
            token=Str(s,"token");
        }
        if(Read(At("hot","status.json")) is JsonElement status && Str(status,"token")==token) {
            seq=Math.Max(seq,Int(status,"last_seq"));
            if(Pending && Int(status,"last_seq")>=pending)pending=0;
            target=Str(status,"target");
            generation=Int(status,"generation");
            effective=Str(status,"effective");
            identical=Yes(status,"identical_to_original");
            var targets=Items(status,"targets").ToArray();
            available=targets.Length>0 && targets.All(t=>Yes(t,"alt_pso"));
            binds=(int)targets.Sum(t=>Int(t,effective=="alt"?"alt_binds":"original_binds"));
            var last=Items(status,"commands").LastOrDefault();
            var error=Str(status,"error");
            if(last.ValueKind==JsonValueKind.Object && !Yes(last,"ok"))error=Str(last,"message");
            if(!Pending) {
                Message=error.Length>0?error:target==""?T("Pick a compute shader and export the original.","Wähle einen Compute-Shader und exportiere das Original."):
                    $"{target}  ·  {Str(status,"state")}  ·  {effective}  ·  {binds} binds"+
                    (identical?T("  ·  identical DXIL","  ·  identisches DXIL"):"");
                if(Comparing && (error.Length>0 || target!=trial!.Hash || generation!=trial.Generation || !available))Cancel();
            }
        }
        if(Pending && DateTime.UtcNow>deadline) {
            pending=0;
            if(Comparing)Cancel();
            Message=T("No confirmation. Check the game and status.json.","Keine Bestätigung. Prüfe Spiel und status.json.");
        }
        if(trial!=null && DateTime.UtcNow>trial.Until) {
            Cancel();
            Result=T("Too few comparable samples. Original requested.","Zu wenige vergleichbare Messungen. Original angefordert.");
        }
        if(Read(At("report.json")) is not JsonElement raw || Int(raw,"seq")<=lastReport)return null;
        var sample=Decode(raw);
        lastReport=sample.Seq;
        if(!Pending && trial!=null)Evaluate(sample);
        return sample;
    }

    // Each switch gets a settling interval. Only count complete windows with
    // real binds of the chosen pipeline and the same alternative generation.
    sealed class Trial(string hash,long gen) {
        public readonly string Hash=hash;
        public readonly long Generation=gen;
        public readonly List<(int Step,int Frames,double Ms,double Spans)> Data=[];
        public int Step=>Data.Count/3;
        public bool Alt=>Step%2==1;
        public string Label=>(Alt?"B":"A")+(Step/2+1);
        public DateTime Until;
        public bool Settle;
    }
    void Evaluate(GpuSample sample) {
        var t=trial!;
        var mode=t.Alt?"alt":"orig";
        if(sample.Generation!=t.Generation || sample.Effective!=mode || effective!=mode || binds<=0)return;
        if(t.Settle){t.Settle=false;return;}
        if(!sample.Pure || sample.Frames<=0 || sample.Lost!=0)return;
        var rows=sample.Rows.Where(x=>x.Target==t.Hash).ToArray();
        if(rows.Length==0 || rows.Any(x=>x.Alt!=t.Alt || !(x.Calls>0)))return;
        t.Data.Add((t.Step,sample.Frames,rows.Sum(x=>x.Ms),rows.Sum(x=>x.Calls!.Value)));
        Result=$"{t.Hash}  ·  {t.Label}  ·  {t.Data.Count} / 12";
        if(t.Data.Count%3!=0)return;
        if(t.Data.Count<12){Advance();return;}
        trial=null;
        Restore();
        (double Ms,double Spans) Avg(int side) {
            var a=t.Data.Where(x=>x.Step%2==side).ToArray();
            return (a.Sum(x=>x.Ms*x.Frames)/a.Sum(x=>x.Frames),a.Sum(x=>x.Spans*x.Frames)/a.Sum(x=>x.Frames));
        }
        var a=Avg(0);var b=Avg(1);
        string delta=Math.Abs(a.Spans-b.Spans)>.1*a.Spans
            ?T("Load differs by over 10%","Lastunterschied über 10 %")
            :$"Δ {b.Ms-a.Ms:+0.000;-0.000;0.000} ms";
        Result=$"{t.Hash}  ·  A {a.Ms:F3} ms  ·  B {b.Ms:F3} ms  ·  {delta}";
        File.WriteAllText(At($"ab-{t.Hash}-{lastReport}.json"),JsonSerializer.Serialize(new {
            hash=t.Hash,generation=t.Generation,original_ms=a.Ms,variant_ms=b.Ms,
            windows=t.Data.Select(x=>new {step=x.Step,frames=x.Frames,ms=x.Ms,spans=x.Spans})
        },new JsonSerializerOptions{WriteIndented=true}));
    }
}
