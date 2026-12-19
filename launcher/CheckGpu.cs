#if DEBUG
using System.IO;
using System.Text.Json;

namespace Coast;

internal static class CheckGpu
{
    // Validate a captured engine report without connecting to a running session.
    internal static int VerifyReport(string file) {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(file));
        var sample=GpuSession.Decode(doc.RootElement);
        if(sample.Seq<=0 || sample.Frames<=0 || sample.Graphics is not >0 || sample.Rows.Count==0)return 1;
        var hot=doc.RootElement.GetProperty("hot");
        if(!sample.Pure || hot.GetProperty("target").GetString() is not {Length:16} target)return 0;
        return sample.Rows.Any(x=>x.Target==target && x.Alt==(sample.Effective=="alt") && x.Calls>0)?0:1;
    }

    internal static void Run(string output) {
        const string hash="a657e35ddede6595";
        string root=Path.Combine(output,"gpu-"+Guid.NewGuid().ToString("N"));
        void Check(bool yes,string what) {if(!yes)throw new InvalidOperationException(what);}
        void Write(string file,object payload)=>File.WriteAllText(Path.Combine(root,file),JsonSerializer.Serialize(payload));
        Directory.CreateDirectory(Path.Combine(root,"hot",hash));
        Check(!GpuSession.ValidHash("../a657e35ddede6") && !GpuSession.ValidHash("aa"),"Bad target");
        var s=new GpuSession(root);
        Check(s.Poll()==null && !s.Connected,"No stale session");
        Write("session.json",new {schema="u6-dev/1",token="t",enabled=true,pid=Environment.ProcessId});
        bool alt=false;
        int n=0;
        long Seq()=>long.Parse(File.ReadAllLines(Path.Combine(root,"command.txt")).Last().Split(' ')[0]);
        void Ack(string token="t")=>Write("hot/status.json",new {token,last_seq=Seq(),target=hash,generation=1,
            targets=new[]{new {alt_pso=true,original_binds=alt?0:3,alt_binds=alt?3:0}},effective=alt?"alt":"orig"});
        GpuSample Report(bool pure=true) {
            Write("report.json",new {schema="u6-dev/1",seq=++n,frames=100,marks_not_taken_per_frame=0,
                queues=new[]{new {queue="graphics",available=true,ms_per_frame=20.0}},
                top=new[]{new {name="compute "+hash,ms_per_frame=alt?1.5:2,per_frame=1,dev_alt=alt?new{target=hash}:null}},
                hot=new{effective=alt?"alt":"orig",generation=1,pure}});
            return s.Poll()!;
        }
        s.Poll();s.Export(hash);
        File.WriteAllBytes(Path.Combine(root,"hot",hash,"original.dxil"),[1]);
        Ack("other-session");s.Poll();Check(s.Pending && !s.HasVariant(hash),"foreign acknowledgement");
        Ack();var a=Report();Check(a.Compute==null && a.Rows.Single().Target==hash && s.Poll()==null,"Queue unavailable or report duplicated");
        s.Compare(hash);
        for(int i=0;i<4;i++) {
            alt=i%2==1;Ack();
            var before=Seq();
            Report();Report(false);Report();Report();
            Check(before==Seq(),"Settling and mixed windows excluded");
            Report();Check(Seq()>before,"New phase");
        }
        Check(!s.Comparing && File.ReadAllText(Path.Combine(root,"command.txt")).EndsWith(" orig\n"),"Original requested");
        var json=JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(root,"ab-*.json").Single())).RootElement;
        Check(json.GetProperty("original_ms").GetDouble()==2 && json.GetProperty("variant_ms").GetDouble()==1.5,"A/B weighted times");
        s.End();Check(!s.Connected,"Session closed");
    }
}
#endif
