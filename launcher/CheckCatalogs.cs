#if DEBUG
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Coast;

// Signed lists from the online service: only the release key's signature, the right kind, a newer
// sequence and safe content replace what the launcher uses. Also the move of a device identity.
public partial class Shell
{
    static void CheckCatalogs(Shell sh,string output)
    {
        string publisher=CatalogFeed.Publisher, folder=CatalogFeed.Folder;
        var source=CatalogFeed.Source;
        try{
            // The lists built into this version are complete and pass the same checks as signed ones.
            Check(EngineStore.Embedded.Select(e=>e.Id).SequenceEqual(new[]{"u6","lmb","vodka","fidelity"}) &&
                  EngineStore.Trusted(Resource("U6.Engines.catalog.json"))?.Length==4,"Built-in engine list passes its own checks");
            Check(ModsWindow.Embedded().Length==14 && ModsWindow.Trusted(Resource("U6.Mods.catalog.json"))?.Length==14,"Built-in mod list passes its own checks");
            Check(LauncherLinks.Embedded.Support=="https://ko-fi.com/sm401064","Ko-fi page built in");
            LauncherLinks.Reset();
            Check(sh.CoffeeTarget=="https://ko-fi.com/sm401064","Ko-fi box opens the Ko-fi page");
            string? invitation=LauncherLinks.Embedded.Fluxer;
            Check(LauncherLinks.Invite(invitation),"Built-in community invite");
            string? OpenFluxer() {
                string? opened=null;
                sh.testSidebarOpen=link=>opened=link;
                try { Click(sh.FluxerButton); return opened; }
                finally { sh.testSidebarOpen=null; }
            }

            using var signer=new ECDsaCng(ECCurve.NamedCurves.nistP256);
            CatalogFeed.Publisher=Convert.ToBase64String(signer.Key.Export(CngKeyBlobFormat.EccPublicBlob));
            CatalogFeed.Folder=Path.Combine(output,"catalog");
            var served=new Dictionary<string,byte[]?>();
            CatalogFeed.Source=(kind,_)=>Task.FromResult(served.GetValueOrDefault(kind));
            byte[] Envelope(string kind,long sequence,byte[] payload,string? signedKind=null,ECDsa? key=null)=>
                JsonSerializer.SerializeToUtf8Bytes(new{Kind=kind,Sequence=sequence,Issued="2026-12-18T00:00:00Z",Payload=Convert.ToBase64String(payload),
                    Signature=Convert.ToBase64String((key??signer).SignData(Encoding.UTF8.GetBytes(CatalogFeed.Message(signedKind??kind,sequence,payload)),HashAlgorithmName.SHA256))});
            // Off the UI thread, as a blocking wait on it would hold the continuation.
            byte[]? Refresh(string kind)=>Task.Run(()=>CatalogFeed.Refresh(kind,kind switch{
                "engines"=>p=>EngineStore.Trusted(p)!=null, "mods"=>p=>ModsWindow.Trusted(p)!=null, _=>p=>LauncherLinks.Read(p)!=null})).GetAwaiter().GetResult();

            // Engines: a signed newer list with one more engine replaces the built-in one and is kept.
            var engines=JsonSerializer.Deserialize<List<Dictionary<string,object?>>>(Resource("U6.Engines.catalog.json")!)!;
            engines[0]["folder"]=Configuration.LegacyFolder;
            var older=EngineStore.Embedded.Where(e=>e.Kind!="fidelity").ToArray();
            Check(EngineStore.Trusted(JsonSerializer.SerializeToUtf8Bytes(older))?.Last().Id=="fidelity","Previous feed keeps Fidelity");
            var redirected=EngineStore.Embedded.Select(e=>e.Kind=="fidelity"?e with{Folder="elsewhere"}:e);
            Check(EngineStore.Trusted(JsonSerializer.SerializeToUtf8Bytes(redirected))==null,"Fidelity folder is fixed");
            Check(EngineStore.Trusted(JsonSerializer.SerializeToUtf8Bytes(engines))?.First().Folder=="Ultimate 6",
                "Legacy catalog uses the installed product folder");
            engines[0]["folder"]=Configuration.BuiltinFolder;
            engines.Add(new(){["id"]="test",["name"]="TEST",["kind"]="vodka",["folder"]="test",["repo"]="fixture/test",
                ["asset"]="^test\\.zip$",["checksums"]="^SHA256SUMS\\.txt$",["strip"]=0,["keep"]=new[]{"data"},["summary"]="Fixture"});
            byte[] list=JsonSerializer.SerializeToUtf8Bytes(engines);
            served["engines"]=Envelope("engines",2026121802,list);
            var fresh=Refresh("engines");
            Check(fresh!=null && EngineStore.Use(fresh) && EngineStore.Catalog.Any(e=>e.Id=="test") && EngineStore.Default.Id=="u6","Signed engine list adds an engine");
            EngineStore.ResetCatalog();
            Check(EngineStore.Catalog.Any(e=>e.Id=="test") && CatalogFeed.Cached("engines")?.Sequence==2026121802,"Verified engine list kept for the next start");
            Check(Refresh("engines")==null,"Same list is not applied twice");
            // Every forged, replayed or unsafe list is refused and the verified copy stays.
            using var stranger=new ECDsaCng(ECCurve.NamedCurves.nistP256);
            byte[] tampered=Envelope("engines",2026121803,list);
            var doc=JsonSerializer.Deserialize<Dictionary<string,object>>(tampered)!;
            var bytes=(byte[])list.Clone(); bytes[^2]^=1;
            doc["Payload"]=Convert.ToBase64String(bytes);
            var refused=new (string Label,byte[] Data)[]{
                ("older sequence",Envelope("engines",2026121801,list)),
                ("below the floor",Envelope("engines",2026121700,list)),
                ("other kind",Envelope("engines",2026121803,list,"mods")),
                ("other key",Envelope("engines",2026121803,list,null,stranger)),
                ("date in the future",Envelope("engines",long.Parse(DateTime.UtcNow.AddDays(10).ToString("yyyyMMdd")+"01"),list)),
                ("eleven digits",Envelope("engines",20261218030,list)),
                ("not a date",Envelope("engines",2026133101,list)),
                ("changed payload",JsonSerializer.SerializeToUtf8Bytes(doc)),
                ("not JSON",Encoding.UTF8.GetBytes("<html>")),
                ("too large",new byte[CatalogFeed.Limit+1])};
            foreach(var (label,data) in refused){
                served["engines"]=data;
                Check(Refresh("engines")==null && CatalogFeed.Cached("engines")?.Sequence==2026121802,"Engine list refused: "+label);
            }
            string Json(object o)=>JsonSerializer.Serialize(o);
            var unsafeEngines=new (string Label,string Json)[]{
                ("no Ultimate 6","[]"),
                ("moved Ultimate 6",Json(new[]{new{id="u6",name="Ultimate 6",kind="u6",folder="other"}})),
                ("second built-in kind",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="u6",folder="x",repo="a/b",asset="a",checksums="b"}})),
                ("parent folder kept",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="x",repo="a/b",asset="a",checksums="b",keep=new[]{".."}}})),
                ("folder outside",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="..",repo="a/b",asset="a",checksums="b"}})),
                ("same folder twice",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="ULTIMATE 6",repo="a/b",asset="a",checksums="b"}})),
                ("broken pattern",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="x",repo="a/b",asset="(",checksums="b"}})),
                ("unknown kind",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="exe",folder="x",repo="a/b",asset="a",checksums="b"}})),
                ("folder alias with a dot",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="Ultimate 6.",repo="a/b",asset="a",checksums="b"}})),
                ("reserved folder",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder=".u6-install-x",repo="a/b",asset="a",checksums="b"}})),
                ("missing id",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id=(string?)null,name="X",kind="vodka",folder="x",repo="a/b",asset="a",checksums="b"}})),
                ("empty keep entry",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="x",repo="a/b",asset="a",checksums="b",keep=new string?[]{null}}})),
                ("missing repository",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="x",repo=(string?)null,asset="a",checksums="b"}})),
                ("device folder",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="con",repo="a/b",asset="a",checksums="b"}})),
                ("saves folder",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="vodka-saves-20261218-120000",repo="a/b",asset="a",checksums="b"}})),
                ("device keep entry",Json(new object[]{new{id="u6",name="Ultimate 6",kind="u6",folder="Ultimate 6"},new{id="x",name="X",kind="vodka",folder="x",repo="a/b",asset="a",checksums="b",keep=new[]{"nul.txt"}}}))};
            long sequence=2026121810;
            foreach(var (label,json) in unsafeEngines){
                served["engines"]=Envelope("engines",sequence++,Encoding.UTF8.GetBytes(json));
                Check(Refresh("engines")==null && CatalogFeed.Cached("engines")?.Sequence==2026121802,"Engine list refused: "+label);
            }

            // Mods: same rules, and copy rules stay inside the engine folders.
            served["mods"]=Envelope("mods",2026121802,Resource("U6.Mods.catalog.json")!);
            Check(Refresh("mods") is {} mods && ModsWindow.Trusted(mods)?.Length==14 && ModsWindow.LoadCatalog().Length==14,"Signed mod list accepted");
            string Mod(string from,string to,string asset="^a\\.zip$",string repo="a/b")=>Json(new[]{new{repo,asset,strip=0,copy=new[]{new{from,to}}}});
            var unsafeMods=new (string Label,string Json)[]{
                ("parent target",Mod("a.dll","../x/")),("rooted source",Mod("C:/a.dll","bin/")),("backslash",Mod("a.dll","bin\\x")),
                ("dot folder",Mod("a.dll","bin/./x")),("broken pattern",Mod("a.dll","bin/","[")),
                ("same repository twice",Json(new[]{new{repo="a/b",asset="a",strip=0,copy=new[]{new{from="a",to="bin/"}}},new{repo="A/B",asset="a",strip=0,copy=new[]{new{from="a",to="bin/"}}}})),
                ("missing repository",Json(new[]{new{repo=(string?)null,asset="a",strip=0,copy=new[]{new{from="a",to="bin/"}}}})),
                ("empty copy rule",Json(new object[]{new{repo="a/b",asset="a",strip=0,copy=new object?[]{null}}})),
                ("missing target",Json(new[]{new{repo="a/b",asset="a",strip=0,copy=new[]{new{from="a",to=(string?)null}}}})),
                ("device target",Json(new[]{new{repo="a/b",asset="a",strip=0,copy=new[]{new{from="a",to="bin/con"}}}}))};
            foreach(var (label,json) in unsafeMods){
                served["mods"]=Envelope("mods",sequence++,Encoding.UTF8.GetBytes("{\"schema\":2,\"entries\":"+json+"}"));
                Check(Refresh("mods")==null && CatalogFeed.Cached("mods")?.Sequence==2026121802,"Mod list refused: "+label);
            }

            // Links: only plain https addresses.
            foreach(var bad in new[]{"http://ko-fi.com/x","https://user@ko-fi.com/x","https://ko-fi.com:444/x","javascript:alert(1)","https://ko-fi.com/x?a=b","https://1.2.3.4/x","file:///C:/x"}){
                served["links"]=Envelope("links",sequence++,Encoding.UTF8.GetBytes(Json(new{support=bad})));
                Check(Refresh("links")==null,"Link refused: "+bad);
            }
            served["links"]=Envelope("links",sequence++,Encoding.UTF8.GetBytes(Json(new{support="https://ko-fi.com/other"})));
            Check(Refresh("links") is {} links && LauncherLinks.Use(links) && sh.CoffeeTarget=="https://ko-fi.com/other","Signed link replaces the Ko-fi page");
            Check(OpenFluxer()==invitation,"Older signed lists retain the embedded invitation");
            foreach(var bad in new[]{"http://fluxer.gg/x","https://fluxer.gg.evil.com/x","https://fluxer.gg/","https://fluxer.gg/x/y",
                "https://fluxer.gg/x?redirect=other","https://fluxer.gg/%2f","https://user@fluxer.gg/x"}){
                served["links"]=Envelope("links",sequence++,Encoding.UTF8.GetBytes(Json(new{support=sh.CoffeeTarget,fluxer=bad})));
                Check(Refresh("links")==null && OpenFluxer()==invitation,"Reject malformed invite "+bad);
            }
            const string replacement="https://fluxer.gg/TestOnly";
            served["links"]=Envelope("links",sequence++,Encoding.UTF8.GetBytes(Json(new{support=sh.CoffeeTarget,fluxer=replacement})));
            Check(Refresh("links") is {} updated && LauncherLinks.Use(updated) && OpenFluxer()==replacement &&
                sh.CoffeeTarget=="https://ko-fi.com/other","Fluxer click uses the latest signed invite independently of Ko-fi");

            // The device identity of the previous service moves once, keeps its key and never returns after deletion.
            string devices=Path.Combine(output,"devices");
            Directory.CreateDirectory(devices);
            var (from,to)=DirectoryClient.Moves[0];
            // A fork built with its own service never takes the official key along.
            var (_,forkFile)=DirectoryClient.IdentityOf(devices,"https://fork.invalid");
            var (oldEntropy,oldFile)=DirectoryClient.IdentityOf(devices,from);
            byte[] secret=RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(oldFile,ProtectedData.Protect(secret,oldEntropy,DataProtectionScope.CurrentUser));
            File.WriteAllText(oldFile+".enabled","1");
            using(var fork=new DirectoryClient(devices,"https://fork.invalid"))
                Check(!fork.Saved && !File.Exists(forkFile) && !File.Exists(oldFile+".moved"),"No profile key moves to another service");
            using(var moved=new DirectoryClient(devices,to)){
                var (newEntropy,newFile)=DirectoryClient.IdentityOf(devices,to);
                Check(moved.Saved && moved.Enabled && ProtectedData.Unprotect(File.ReadAllBytes(newFile),newEntropy,DataProtectionScope.CurrentUser).SequenceEqual(secret) &&
                      File.Exists(oldFile) && File.Exists(oldFile+".moved"),"Profile key moves to the new service");
                File.Delete(newFile); File.Delete(newFile+".enabled");
            }
            using(var again=new DirectoryClient(devices,to))
                Check(!again.Saved,"A deleted profile does not come back from the old service");
        }finally{
            CatalogFeed.Publisher=publisher; CatalogFeed.Folder=folder; CatalogFeed.Source=source;
            EngineStore.ResetCatalog(); LauncherLinks.Reset();
        }
        Check(EngineStore.Catalog.Length==4 && LauncherLinks.Current.Support=="https://ko-fi.com/sm401064","Built-in lists back after the catalog checks");
    }

    // Live: the production download path against the service named in this build, the real release key
    // and the same content checks. Writes only to the isolated catalog folder of this check run.
    internal static int VerifyCatalogsLive(string output)
    {
        Directory.CreateDirectory(output);
        CatalogFeed.Source=null;
        CatalogFeed.Folder=Path.Combine(output,"catalog");
        var log=new List<string>{"service "+DirectoryClient.Service};
        foreach(var kind in CatalogFeed.Kinds){
            Func<byte[],bool> accept=kind switch{"engines"=>p=>EngineStore.Trusted(p)!=null,"mods"=>p=>ModsWindow.Trusted(p)!=null,_=>p=>LauncherLinks.Read(p)!=null};
            var payload=Task.Run(()=>CatalogFeed.Refresh(kind,accept)).GetAwaiter().GetResult();
            Check(payload!=null && CatalogFeed.Cached(kind) is {} c && c.Payload.SequenceEqual(payload),"Live "+kind+" list signed, valid and kept");
            Check(payload!.SequenceEqual(Resource(kind switch{"engines"=>"U6.Engines.catalog.json","mods"=>"U6.Mods.catalog.json",_=>"U6.Links.catalog.json"})!),"Live "+kind+" list equals the built-in one");
            Check(Task.Run(()=>CatalogFeed.Refresh(kind,accept)).GetAwaiter().GetResult()==null,"Live "+kind+" list not applied twice");
            log.Add($"PASS {kind} sequence {CatalogFeed.Cached(kind)!.Value.Sequence} bytes {payload!.Length}");
        }
        File.WriteAllLines(Path.Combine(output,"catalog-live.txt"),log);
        return 0;
    }

    static byte[]? Resource(string name)
    {
        using var stream=typeof(Shell).Assembly.GetManifestResourceStream(name);
        if(stream==null)return null;
        using var copy=new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
#endif
