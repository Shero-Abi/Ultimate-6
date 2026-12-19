import test from "node:test";
import assert from "node:assert/strict";
import {DatabaseSync} from "node:sqlite";
import {readFileSync} from "node:fs";
import {randomBytes,createHash} from "node:crypto";
import {gzipSync,gunzipSync} from "node:zlib";
import worker from "./worker.mjs";
import gateway from "./edge.mjs";

const hex=()=>randomBytes(32).toString("hex");
const sha=text=>createHash("sha256").update(text).digest("hex");
const file=name=>readFileSync(new URL(name,import.meta.url),"utf8");
// Schema of the deployed 1.1.0 directory (6921b91), kept verbatim for the migration check.
const legacy=`CREATE TABLE IF NOT EXISTS profiles (
    id TEXT PRIMARY KEY, digest TEXT NOT NULL UNIQUE, name TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS contacts (
    sender TEXT NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
    recipient TEXT NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
    state TEXT NOT NULL CHECK(state IN ('pending','friends','blocked')),
    CHECK(sender <> recipient), PRIMARY KEY(sender,recipient)
);
CREATE UNIQUE INDEX IF NOT EXISTS pair ON contacts(min(sender,recipient),max(sender,recipient));
CREATE INDEX IF NOT EXISTS incoming ON contacts(recipient);
CREATE TABLE IF NOT EXISTS sessions (
    owner TEXT PRIMARY KEY REFERENCES profiles(id) ON DELETE CASCADE,
    session TEXT NOT NULL UNIQUE,
    scope TEXT NOT NULL CHECK(scope IN ('public','friends','code')),
    title TEXT, slots INTEGER, target TEXT NOT NULL, expires INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS expiry ON sessions(expires);
`;
function fresh(){
    const db=new DatabaseSync(":memory:");
    db.exec(file("schema.sql"));
    return db;
}
function setup(db=fresh()){
    const allow={limit:async()=>({success:true})};
    const env={REQUESTS:allow,CREATES:allow,THROTTLE_KEY:"t".repeat(32),DB:{
        prepare(q){
            return {bind(...args){
                const s=db.prepare(q);
                return {first:()=>s.get(...args),all:()=>({results:s.all(...args)}),run:()=>({meta:s.run(...args)})};
            }};
        }, batch:items=>items.map(s=>s.all())
    }};
    const ip="93.184.216.34";
    async function call(key,op,body={},status=200,source=ip){
        const headers={"cf-connecting-ip":source,"authorization":"Bearer "+key,"content-type":"application/json"};
        const r=await worker.fetch(new Request("https://example.test/v1/"+op,{method:"POST",headers,
            body:typeof body==="string"?body:JSON.stringify(body)}),env);
        assert.equal(r.status,status,op+" "+r.status);
        assert.equal(r.headers.get("cache-control"),"private, no-store");
        return r.json();
    }
    const a=hex(), b=hex(), c=hex();
    const register=(k,name)=>call(k,"register",{name});
    return {env,db,call,register,a,b,c,ip};
}

test("Only the authenticated owner can claim numbers, staff and project identities",async()=>{
    const {env,register,call,a,b,db,ip}=setup();
    const owner=await register(a,"Pilot");
    const guest=await register(b,"Rider");
    await call(b,"rename",{name:"Admin"},409); // No owner binding: fail closed.
    env.NAME_OWNER_ID=owner.id;
    for(const name of ["0","1","2","3","4","5","6","7","8","9","007","１２３","٠١٢","0.1",
        "Admin","Аdmіn","Àd_m-1.n","ＡＤＭＩＮ","4dm1n","Admin007","Moderator","Team","Owner","Support","Dev","Staff",
        "Ultimate 6","U6","SixM","Six M","6M","SheroAbi","Sh3ro_Abi","Ultimate 6 Admin","Team SixM","Admin-Team"]){
        const denied=await call(hex(),"register",{name,id:owner.id,role:"owner"},409);
        assert.deepEqual(denied,{error:"name_unavailable"});
        await call(b,"rename",{name,id:owner.id},409);
        await call(a,"rename",{name});
        assert.equal((await call(a,"sync",{singleDigitNames:true})).me.name,name);
    }
    assert.equal(db.prepare("SELECT count(*) n FROM profiles").get().n,2);
    assert.equal((await call(b,"sync")).me.name,guest.name);
    await call(a,"rename",{name:"0"});
    await call(a,"contact",{id:guest.id,action:"request"});
    await call(b,"contact",{id:owner.id,action:"accept"});
    for(const key of [a,b]){
        const read=s=>key===a?s.me.name:s.contacts[0].name;
        assert.equal(read(await call(key,"sync")),"0.");
        assert.equal(read(await call(key,"sync",{singleDigitNames:true})),"0");
    }
    const item={session:hex(),title:"SixM",scope:"public",pin:hex(),port:42319,ip,slots:8};
    await call(b,"publish",item,409);
    await call(a,"publish",item);
    await call(b,"publish",{...item,session:hex(),scope:"friends",title:"Admin"},409);
    await call(a,"delete");
    await call(a,"register",{name:"Admin"},409);
    await call(b,"rename",{name:"0"},409);
});

test("Explicit names are unavailable even to the owner, other short names remain open",async()=>{
    const {env,register,call,a,b,ip}=setup();
    env.NAME_OWNER_ID=(await register(a,"Pilot")).id;
    await register(b,"Max");
    for(const name of ["Sex","s.e_x","ＳＥＸ","S3x","5еХ","SexyBoy","Porn","P0rn","NSFW","Hentai","Fick","Blowjob","OnlyFans"]){
        await call(a,"rename",{name},409);
        await call(b,"rename",{name},409);
        await call(hex(),"register",{name},409);
        await call(a,"publish",{title:name,scope:"public",pin:hex(),port:42319,ip,slots:8,session:hex()},409);
    }
    for(const name of ["King","VIP","OG","Legend","God","Pro","AAA","Player01","TeamRocket","Sussex","Sexton","Müller","海星"])
        await call(b,"rename",{name});
    for(const name of ["A","00.00.00.00","---","ㅤㅤ",null,["admin"]])await call(a,"rename",{name},400);
});

test("The public edge forwards only the edge address and never returns upstream routing details",async()=>{
    const {register,a,env,ip}=setup();
    await register(a,"Test");
    const headers={"cf-connecting-ip":ip,"x-u6-peer":"8.8.8.8",authorization:"Bearer "+a,
        "content-type":"application/json","cookie":"do-not-forward"};
    const make=path=>new Request("https://gateway.invalid"+path,{method:"POST",headers,body:"{}"});
    const binding={DIRECTORY:{async fetch(url,init){
        assert.equal(url,"https://directory.invalid/v1/address");
        assert.ok(!init.headers.cookie);
        const response=await worker.fetch(new Request(url,{...init,duplex:"half"}),env);
        response.headers.set("x-private","private");
        return response;
    }}};
    const result=await gateway.fetch(make("/v1/address"),binding);
    assert.deepEqual(await result.json(),{ip});
    assert.equal(result.headers.get("x-private"),null);
    const direct=await worker.fetch(make("/v1/address"),env);
    assert.deepEqual(await direct.json(),{ip});
    assert.equal((await gateway.fetch(make("/_worker.js"),binding)).status,404);
    assert.equal((await gateway.fetch(make("/v1/join?code=private"),binding)).status,404);
    const redirect=await gateway.fetch(make("/v1/address"),{DIRECTORY:{fetch:()=>Response.redirect("https://internal.invalid/")}});
    assert.equal(redirect.status,503);
    assert.equal(redirect.headers.get("location"),null);
    // No catalog route reaches the directory, and no directory route answers GET.
    assert.equal((await gateway.fetch(new Request("https://gateway.invalid/v1/sync",{headers}),binding)).status,404);
    assert.equal((await gateway.fetch(new Request("https://gateway.invalid/v1/address",{method:"POST",
        headers:{...headers,"cf-connecting-ip":""},body:"{}"}),binding)).status,403);
});

test("Catalogs are static files; the script answers only directory calls, over IPv4",async()=>{
    // Cloudflare serves public/ before the script. Whatever reaches the script under /catalog is a miss.
    const env={DIRECTORY:{fetch(){throw new Error("no catalog or GET reaches the directory");}}};
    const call=(path,init={})=>gateway.fetch(new Request("https://edge.invalid"+path,{headers:{"cf-connecting-ip":"93.184.216.34"},...init}),env);
    for (const path of ["/catalog/engines.json","/catalog/x.json","/catalog/engines","/","/v1/sync","/robots.txt"]) {
        const r=await call(path);
        assert.equal(r.status,404,path);
        assert.equal(r.headers.get("cache-control"),"private, no-store");
        assert.equal(r.headers.get("set-cookie"),null);
        assert.equal(r.headers.get("access-control-allow-origin"),null);
    }
    for (const method of ["PUT","DELETE","PATCH"]) assert.equal((await call("/v1/sync",{method,body:"{}"})).status,404,method);
    // IPv6 peers never reach the directory: one network would hold unlimited addresses.
    for (const peer of ["2001:db8::1","::ffff:93.184.216.34","fe80::1",""])
        assert.equal((await gateway.fetch(new Request("https://edge.invalid/v1/sync",{method:"POST",
            headers:{"cf-connecting-ip":peer,"content-type":"application/json"},body:"{}"}),env)).status,403,peer);
    // The static part: three signed envelopes and the header rules Cloudflare applies to them.
    const rules=file("public/_headers");
    for (const line of ["/catalog/*","Cache-Control: public, max-age=300","X-Content-Type-Options: nosniff","Content-Security-Policy: default-src 'none'"])
        assert.ok(rules.includes(line),line);
    for (const kind of ["engines","mods","links"]) {
        const envelope=JSON.parse(file("public/catalog/"+kind+".json"));
        assert.equal(envelope.Kind,kind);
        assert.match(String(envelope.Sequence),/^20\d{8}$/);
        assert.ok(Buffer.from(envelope.Payload,"base64").length>0 && Buffer.from(envelope.Signature,"base64").length===64);
    }
});

test("Abuse limits: registrations per address and day, in total, idle clean-up, IPv4 only",async()=>{
    const {db,call,register,ip}=setup();
    const day=Math.floor(Date.now()/86400000);
    for (let i=0;i<10;i++) await register(hex(),"Player "+i);
    await call(hex(),"register",{name:"Eleventh"},429);
    // Another address still registers; nothing readable about either address is stored.
    await call(hex(),"register",{name:"Elsewhere"},200,"198.18.7.7");
    assert.ok(!JSON.stringify(db.prepare("SELECT * FROM throttle").all()).includes(ip));
    assert.ok(db.prepare("SELECT key FROM throttle").all().every(r=>/^[a-f0-9]{32}$/.test(r.key)));
    // Yesterday's counts are gone with the first registration of a new day.
    db.prepare("UPDATE throttle SET day=day-1").run();
    await register(hex(),"New day");
    assert.equal(db.prepare("SELECT count(*) AS n FROM throttle WHERE day<?").get(day).n,0);
    // A global daily cap protects the database against many addresses.
    db.prepare("UPDATE profiles SET created=?").run(day);
    const insert=db.prepare("INSERT INTO profiles(id,digest,name,created,seen) VALUES(?,?,?,?,?)");
    for (let i=db.prepare("SELECT count(*) AS n FROM profiles").get().n;i<3000;i++) insert.run(hex().slice(0,16),sha(hex()),"Bulk",day,day);
    await call(hex(),"register",{name:"Over cap"},429,"198.18.9.9");
    // Profiles unused for a year are removed when someone registers; active ones stay.
    db.prepare("UPDATE profiles SET created=?").run(day-2);
    const idle=hex();
    await register(idle,"Idle");
    db.prepare("UPDATE profiles SET seen=? WHERE name='Idle'").run(day-366);
    const active=hex();
    await call(active,"register",{name:"Active"},200,"198.18.10.10");
    assert.equal(db.prepare("SELECT count(*) AS n FROM profiles WHERE name='Idle'").get().n,0);
    await call(idle,"sync",{},401);
    // Any signed-in request marks a profile as seen once a day, not only sync.
    db.prepare("UPDATE profiles SET seen=? WHERE name='Active'").run(day-30);
    await call(active,"sync",{},200,"198.18.10.10");
    assert.equal(db.prepare("SELECT seen FROM profiles WHERE name='Active'").get().seen,day);
    db.prepare("UPDATE profiles SET seen=? WHERE name='Active'").run(day-30);
    await call(active,"rename",{name:"Active"},200,"198.18.10.10");
    assert.equal(db.prepare("SELECT seen FROM profiles WHERE name='Active'").get().seen,day);
    // One /24 network registers at most 20 profiles a day, whatever its addresses.
    db.prepare("DELETE FROM profiles WHERE name='Bulk'").run();
    for (let i=1;i<=20;i++) await call(hex(),"register",{name:"Net "+i},200,"151.101.40."+i);
    await call(hex(),"register",{name:"Net 21"},429,"151.101.40.99");
    await call(hex(),"register",{name:"Other net"},200,"151.101.41.1");
    // The directory itself also refuses anything but IPv4, and a missing secret stops registration.
    await call(active,"sync",{},403,"2001:db8::1");
    const {env}=setup();
    delete env.THROTTLE_KEY;
    const r=await worker.fetch(new Request("https://example.test/v1/register",{method:"POST",headers:{"cf-connecting-ip":"93.184.216.34",
        "authorization":"Bearer "+hex(),"content-type":"application/json"},body:JSON.stringify({name:"NoSecret"})}),env);
    assert.equal(r.status,503);
});

test("One address cannot fill the public list; order is not chosen by titles",async()=>{
    const {db,call,register,ip}=setup();
    const viewer=hex();
    await call(viewer,"register",{name:"Viewer"},200,"198.18.1.1");
    const listing=(title,pin=hex())=>({scope:"public",title,slots:8,port:42319,ip,pin,session:hex()});
    const hosts=[];
    for (let i=0;i<4;i++) { const k=hex(); hosts.push(k); await register(k,"Host "+i); }
    for (let i=0;i<3;i++) await call(hosts[i],"publish",listing("000 Spam "+i));
    await call(hosts[3],"publish",listing("000 Spam 3"),429);
    // The same host may replace its own listing.
    await call(hosts[0],"publish",listing("000 Spam 0 again"));
    // A real host on another address is always listed.
    const real=hex();
    await call(real,"register",{name:"Real"},200,"151.101.2.2");
    await call(real,"publish",{...listing("Beach Party"),ip:"151.101.2.2"},200,"151.101.2.2");
    const titles=(await call(viewer,"sync",{},200,"198.18.1.1")).servers.map(s=>s.title);
    assert.ok(titles.includes("Beach Party"));
    assert.equal(titles.length,4);
    // Expired listings of an address no longer count against it.
    db.prepare("UPDATE sessions SET expires=1 WHERE title LIKE '000%'").run();
    await call(hosts[3],"publish",listing("Later"));
});

test("Parallel publishes from one address still list at most three sessions",async()=>{
    const {db,call,register,ip}=setup();
    const hosts=[];
    for (let i=0;i<8;i++) { const k=hex(); hosts.push(k); await register(k,"Racer "+i); }
    const results=await Promise.all(hosts.map((k,i)=>call(k,"publish",
        {scope:"public",title:"Race "+i,slots:8,port:42319,ip,pin:hex(),session:hex()},null).catch(e=>e)));
    assert.ok(results.length===8);
    assert.equal(db.prepare("SELECT count(*) AS n FROM sessions WHERE scope<>'code'").get().n,3);
});
test("Strangers cannot fill a profile's contact list; blocks do not count",async()=>{
    const {call,register}=setup();
    const victim=hex(), friend=hex();
    const me=await register(victim,"Victim");
    const pal=await call(friend,"register",{name:"Friend"},200,"198.18.3.3");
    // 100 spam requests (each from its own profile) fill only the incoming queue.
    const spam=[];
    for (let i=0;i<100;i++) {
        const k=hex(); spam.push(k);
        const peer="198.18."+(10+Math.floor(i/10))+".1";
        await call(k,"register",{name:"Spam "+i},200,peer);
        await call(k,"contact",{id:me.id,action:"request"},200,peer);
    }
    await call(friend,"contact",{id:me.id,action:"request"},409,"198.18.3.3");
    // The victim can still send requests: outgoing has its own limit.
    await call(victim,"contact",{id:pal.id,action:"request"});
    await call(friend,"contact",{id:me.id,action:"accept"},200,"198.18.3.3");
    // Blocking the spam frees the queue for good; blocked rows count nowhere.
    const ids=(await call(victim,"sync")).contacts.filter(c=>c.state==="received").map(c=>c.id);
    assert.equal(ids.length,100);
    for (const id of ids) await call(victim,"contact",{id,action:"block"});
    const third=hex();
    const other=await call(third,"register",{name:"Third"},200,"198.18.5.5");
    await call(third,"contact",{id:me.id,action:"request"},200,"198.18.5.5");
    await call(victim,"contact",{id:other.id,action:"accept"});
    const state=Object.fromEntries((await call(victim,"sync")).contacts.map(c=>[c.id,c.state]));
    assert.equal(state[pal.id],"friends");
    assert.equal(state[other.id],"friends");
    assert.equal(Object.values(state).filter(s=>s==="blocked").length,100);
    // A blocked spammer cannot ask again.
    await call(spam[0],"contact",{id:me.id,action:"request"},409,"198.18.10.1");
    // Friends always come first; blocked contacts are listed last and at most 100 of them.
    const order=(await call(victim,"sync")).contacts.map(c=>c.state);
    assert.deepEqual(order.slice(0,2),["friends","friends"]);
    assert.equal(order.lastIndexOf("friends")<order.indexOf("blocked"),true);
});

test("Device registration, redaction, bad input and throttling",async()=>{
    const {call,db,env,a,b,register}=setup();
    await call(a,"sync",{},401);
    await call(a,"register",{name:"192.168.10.22"},400);
    await call(a,"register",{name:"Hi\nthere"},400);
    await call(b,"register",{name:"x".repeat(2200)},413);
    const me=await register(a,"Racer");
    assert.deepEqual(me,await register(a,"not overwritten"));
    assert.deepEqual(Object.keys(me).sort(),["id","name"]);
    assert.ok(!JSON.stringify(db.prepare("SELECT * FROM profiles").all()).includes(a));
    await call(a,"rename",{name:"Pilot"});
    assert.equal((await call(a,"sync")).me.name,"Pilot");
    env.CREATES={limit:()=>({success:false})};
    await call(b,"register",{name:"Pilot"},429);
    env.REQUESTS=env.CREATES;
    await call(a,"sync",{},429);
});

test("Friends, consent, expiry, revocation and address privacy",async()=>{
    const {db,a,b,c,ip,call,register}=setup();
    const A=await register(a,"Host"),B=await register(b,"Guest");
    assert.deepEqual(await call(a,"address",{}),{ip});
    await call(a,"address",{},422,"127.0.0.1");
    await register(c,"Observer");
    const contact=(k,id,action,status)=>call(k,"contact",{id,action},status);
    await contact(a,B.id,"request");
    assert.deepEqual((await call(a,"sync")).contacts,[{id:B.id,name:B.id,state:"sent"}]);
    await call(b,"rename",{name:"Renamed"});
    assert.equal((await call(a,"sync")).contacts[0].name,B.id);
    await contact(a,B.id,"accept",409);
    await contact(b,A.id,"request",409);
    assert.equal((await call(b,"sync")).contacts[0].state,"received");
    const session=hex(),pin=hex(), item={scope:"friends",title:"Beach",slots:12,port:42319,ip,pin,session};
    await call(a,"publish",{...item,port:25},400);
    await call(a,"publish",{...item,ip:"8.8.8.8"},422);
    for(const source of ["127.0.0.1","100.65.1.1","10.0.0.5","169.254.169.254"])
        await call(a,"publish",{...item,ip:source},422,source);
    // IPv6 is refused before anything else (one network holds unlimited addresses).
    await call(a,"publish",{...item,ip:"::1"},403,"::1");
    await call(a,"publish",item);
    await call(b,"join",{session},404);
    await contact(b,A.id,"accept");
    assert.equal((await call(a,"sync")).contacts[0].name,"Renamed");
    const data=await call(b,"sync");
    assert.equal(data.servers[0].friend,A.id);
    assert.equal(data.servers.length,1);
    for(const sensitive of [ip,pin,a,b]) assert.ok(!JSON.stringify(data).includes(sensitive));
    assert.equal((await call(c,"sync")).servers.length,0);
    await call(c,"join",{session},404);
    await call(c,"renew",{session},410);
    await call(c,"stop",{session});
    assert.equal((await call(b,"join",{session})).target,ip+":42319 "+pin);
    await contact(b,A.id,"block");
    await contact(a,B.id,"remove",409);
    await call(b,"join",{session},404);
    await contact(b,A.id,"remove");
    await contact(b,A.id,"request");
    await contact(a,B.id,"block");
    await contact(a,B.id,"remove");
    await contact(a,B.id,"request");
    await contact(a,B.id,"remove");
    await call(a,"publish",{...item,scope:"public"});
    assert.equal((await call(c,"sync")).servers[0].friend,null);
    await call(a,"renew",{session},410,"8.8.8.8");
    await call(a,"renew",{session});
    db.exec("UPDATE sessions SET expires=0");
    await call(b,"join",{session},404);
    await call(a,"renew",{session},410);
    assert.equal((await call(b,"sync")).servers.length,0);
});

test("Opaque encrypted codes are separate from discovery, lifecycle is owner-scoped",async()=>{
    const {db,call,register,a,b}=setup();
    const A=await register(a,"Pilot");
    await register(b,"Driver");
    await call(b,"contact",{id:A.id,action:"request"});
    const session=hex(),sealed=randomBytes(155).toString("base64");
    const item={scope:"code",sealed,session};
    await call(a,"publish",item);
    assert.equal((await call(b,"sync")).servers.length,0);
    await call(b,"join",{session},404);
    await call(b,"publish",item,409);
    assert.equal((await call(b,"resolve",{session})).sealed,sealed);
    const second=hex();
    await call(a,"publish",{...item,session:second});
    await call(a,"stop",{session});
    await call(b,"resolve",{session},404);
    await call(a,"renew",{session:second});
    await call(a,"stop",{session:second});
    await call(b,"resolve",{session:second},404);
    await call(a,"publish",item);
    await call(a,"delete");
    await call(a,"sync",{},401);
    assert.equal(db.prepare("SELECT * FROM sessions").all().length,0);
    assert.equal((await call(b,"sync")).contacts.length,0);
});

test("Listing identity is stable per host, private, revocable and absent from codes",async()=>{
    const {db,call,register,a,b,c,ip}=setup();
    const A=await register(a,"Host"),B=await register(b,"Guest");
    await register(c,"Observer");
    await call(a,"contact",{id:B.id,action:"request"});
    await call(b,"contact",{id:A.id,action:"accept"});
    const pin=hex(),listed=s=>({scope:"friends",title:"Beach",slots:8,port:42319,ip,pin,session:s});
    const first=hex();
    await call(a,"publish",listed(first));
    const seen=(await call(b,"sync")).servers[0];
    assert.match(seen.serverId,/^[a-f0-9]{64}$/);
    assert.equal(seen.description,null);
    // Unrelated to friend ID, bearer key, stored key digest, address and certificate pin.
    const row=db.prepare("SELECT * FROM profiles WHERE id=?").get(A.id);
    for(const linked of [A.id,a,row.digest,ip,pin,sha(A.id),sha(a),sha(row.digest),sha("U6-listing-identity-v1\0"+A.id)]){
        assert.notEqual(seen.serverId,linked);
        assert.ok(!seen.serverId.includes(linked));
    }
    assert.deepEqual(Object.keys(row).sort(),["created","digest","id","name","seen","server_id"]);
    assert.ok(Number.isInteger(row.created) && row.seen===row.created);
    assert.equal((await call(c,"sync")).servers.length,0);
    // A new session of the same host, friends or public, keeps the identity.
    await call(a,"stop",{session:first});
    const second=hex();
    await call(a,"publish",{...listed(second),scope:"public"});
    const again=(await call(c,"sync")).servers[0];
    assert.equal(again.serverId,seen.serverId);
    assert.equal(again.friend,null);
    assert.equal((await call(b,"sync")).servers[0].serverId,seen.serverId);
    for(const sensitive of [ip,pin,A.id,a]) assert.ok(!JSON.stringify(await call(c,"sync")).includes(sensitive));
    // Another host never shares it.
    const d=hex();
    await register(d,"Other");
    await call(d,"publish",{...listed(hex()),scope:"public"});
    const ids=(await call(c,"sync")).servers.map(s=>s.serverId);
    assert.equal(new Set(ids).size,2);
    // Codes stay invisible and never carry the identity.
    await call(a,"publish",{scope:"code",sealed:randomBytes(155).toString("base64"),session:second,description:"Nicht speichern"});
    assert.deepEqual((await call(c,"sync")).servers.map(s=>s.serverId),[ids.find(x=>x!==seen.serverId)]);
    assert.deepEqual(Object.keys(await call(b,"resolve",{session:second})),["sealed"]);
    assert.equal(db.prepare("SELECT description FROM sessions WHERE owner=?").get(A.id).description,null);
    // The host revokes recognition. Saved favourites stop matching at once.
    await call(a,"publish",{...listed(second),scope:"public"});
    await call(a,"rotate",{},409);
    await call(a,"stop",{session:second});
    await call(a,"rotate");
    await call(a,"publish",{...listed(second),scope:"public"});
    const rotated=(await call(c,"sync")).servers.find(s=>s.session===second).serverId;
    assert.match(rotated,/^[a-f0-9]{64}$/);
    assert.ok(!ids.includes(rotated));
    // Access stays a server decision: a blocked friend's favourite no longer resolves.
    await call(a,"publish",listed(second));
    await call(a,"contact",{id:B.id,action:"block"});
    assert.ok(!(await call(b,"sync")).servers.some(s=>s.serverId===rotated || s.session===second));
    await call(b,"join",{session:second},404);
    await call(a,"delete");
    assert.ok(!JSON.stringify(db.prepare("SELECT * FROM profiles").all()).includes(rotated));
    // A new profile on the same device is a different host.
    await register(a,"Host");
    await call(a,"publish",{...listed(hex()),scope:"public"});
    assert.ok(![seen.serverId,rotated].includes((await call(c,"sync")).servers.find(s=>s.title==="Beach").serverId));
});

test("Optional host description: German and English text only",async()=>{
    const {db,call,register,a,b,ip}=setup();
    await register(a,"Host");
    await register(b,"Guest");
    const item={scope:"public",title:"Beach",slots:8,port:42319,ip,pin:hex(),session:hex()};
    const shown=async description=>{
        await call(a,"publish",{...item,description});
        return (await call(b,"sync")).servers[0].description;
    };
    for(const text of [
        "Rennen/Drift/Freeroam/Cruise/Stunts-Party",
        "Entspannte Runde, Rennen & Freeroam – alle willkommen! Start: 20:00 Uhr (MEZ).",
        "Chill session, races & freeroam — everyone welcome! 2/4 slots, z.B. ab 18 Jahren.",
        "Grüße aus Köln; Straßenrennen „nur“ mit Respekt, d.h. kein Rammen. ‚Fair‘ #1 +100%",
        "Robert'); DROP TABLE sessions;--", "Park ".repeat(39)+"Nacht"])
        assert.equal(await shown(text),text);
    assert.equal(db.prepare("SELECT count(*) AS n FROM sessions").get().n,1);
    for(const empty of ["",null,undefined]) assert.equal(await shown(empty),null);
    const rejected=["x".repeat(201),"<b>hi</b>","Join https://example.test","Join http//x","www.example.com","example.com",
        "Discord.gg","Server 93.184.216.34","Server 93.184.216.34:42319","fe80::1","2001:db8:0:1:2","Line\nbreak","Tab\there",
        "Zero\u200Bwidth","Right\u202Eleft","Soft\u00ADhyphen"," Leading","Trailing ","Ｆｕｌｌｗｉｄｔｈ","Ligature ﬁ",
        "Mail me@example","a=b","Emoji 🙂","Math 𝐀","Lone \uD800","&lt;script&gt;","&#60;","back`tick","{braces}","[x]","e\u0301"];
    rejected.push("U6-" + ["DEADBEEF","00112233","44556677","8899AABB"].join("-"),"pin "+hex(),"token "+"x".repeat(50));
    for(const delimiter of ["-"," ","–","—"]){
        rejected.push("Code "+["0123ABCD","4567EF89","0123ABCD","4567EF89"].join(delimiter));
    }
    for(const text of rejected) await call(a,"publish",{...item,description:text},400);
    await call(a,"publish",{...item,title:"Ｕ６-11223344"},400);
    await call(a,"publish",{...item,title:"U6-DEADBEEF"},400);
    for(const wrong of [42,true,{},["x"]]) await call(a,"publish",{...item,description:wrong},400);
    // Nothing of a rejected request is stored.
    assert.equal((await call(b,"sync")).servers[0].description,null);
    // Longest legal request as the .NET client escapes it (\\uXXXX for non-ASCII) fits the 2048-byte limit.
    const esc=s=>[...s].map(ch=>ch.charCodeAt(0)<128 && !"\"'&+<>`".includes(ch)?ch:"\\u"+ch.charCodeAt(0).toString(16).padStart(4,"0")).join("");
    const raw=`{"session":"${hex()}","scope":"friends","title":"${esc("Ä".repeat(32))}","slots":32,"ip":"${ip}","port":65535,"pin":"${hex()}","description":"${esc("„".repeat(200))}"}`;
    assert.ok(Buffer.byteLength(raw)<=2048,String(Buffer.byteLength(raw)));
    await call(a,"publish",raw);
});

test("Migrations of a 1.1.0 directory keep data and match the fresh schema",async()=>{
    const old=new DatabaseSync(":memory:");
    old.exec(legacy);
    const digest=sha(hex());
    old.prepare("INSERT INTO profiles(id,digest,name) VALUES(?,?,?)").run("0123456789abcdef",digest,"Legacy");
    old.prepare("INSERT INTO sessions(owner,session,scope,title,slots,target,expires) VALUES(?,?,?,?,?,?,?)")
        .run("0123456789abcdef",hex(),"public","Old",4,"93.184.216.34:42319 "+hex(),Math.floor(Date.now()/1000)+60);
    const before=JSON.stringify([old.prepare("SELECT * FROM profiles").all(),old.prepare("SELECT * FROM sessions").all()]);
    old.exec(file("migrate-0002-listing.sql"));
    assert.throws(()=>old.exec(file("migrate-0002-listing.sql")),/duplicate column/);
    old.exec(file("migrate-0003-limits.sql"));
    assert.throws(()=>old.exec(file("migrate-0003-limits.sql")),/duplicate column/);
    const day=Math.floor(Date.now()/86400000);
    assert.deepEqual({...old.prepare("SELECT created,seen FROM profiles").get()},{created:day-1,seen:day});
    const shape=db=>JSON.stringify(["profiles","contacts","sessions","throttle"].map(t=>[
        db.prepare(`SELECT name,type,"notnull",dflt_value,pk FROM pragma_table_info('${t}')`).all(),
        db.prepare(`SELECT name,"unique" FROM pragma_index_list('${t}') ORDER BY name`).all()]));
    assert.equal(shape(old),shape(fresh()));
    const after=[old.prepare("SELECT id,digest,name FROM profiles").all(),
        old.prepare("SELECT owner,session,scope,title,slots,target,expires FROM sessions").all()];
    assert.equal(JSON.stringify(after),before);
    // Rows of 1.1.0 clients surface without identity or description until the next publish.
    const {call,register,a,ip}=setup(old);
    await register(a,"Viewer");
    const s=(await call(a,"sync")).servers[0];
    assert.equal(s.title,"Old");
    assert.equal(s.serverId,null);
    assert.equal(s.description,null);
    // A 1.1.0 client publishes without a description field and still gets an identity.
    const b=hex();
    await register(b,"OldClient");
    await call(b,"publish",{scope:"public",title:"Retro",slots:4,port:42319,ip,pin:hex(),session:hex()});
    const retro=(await call(a,"sync")).servers.find(v=>v.title==="Retro");
    assert.match(retro.serverId,/^[a-f0-9]{64}$/);
    assert.equal(retro.description,null);
});

// Bug reports: anonymous, no key, cleaned and packed by the launcher.
function reports(){
    const db=new DatabaseSync(":memory:");
    db.exec(file("reports.sql"));
    return db;
}
function binding(db){
    return {prepare(q){ return {bind(...args){ const s=db.prepare(q);
        return {first:()=>s.get(...args),all:()=>({results:s.all(...args)}),run:()=>({meta:s.run(...args)})}; }}; }};
}
function reporter(directory=fresh(),extra={}){
    const {env}=setup(directory);
    const db=reports();
    env.REPORTS=binding(db);
    Object.assign(env,extra);
    const waits=[];
    const ctx={waitUntil:p=>waits.push(p)};
    const good=(over={})=>({category:"crash",version:"1.6.0",engine:"Ultimate 6",
        text:"Das Spiel stürzt beim Laden ab.\nZweite Zeile.",system:{os:"Windows 11 Pro 26300",gpu:"NVIDIA GeForce RTX 2080 Ti",vram:"11 GB",unknown:"dropped"},
        logs:gzipSync(Buffer.from("line 1\nline 2\n")).toString("base64"),...over});
    async function send(body,status=200,source="93.184.216.34",headers={}){
        const text=typeof body==="string"?body:JSON.stringify(body);
        const r=await worker.fetch(new Request("https://example.test/v1/report",{method:"POST",
            headers:{"cf-connecting-ip":source,"content-type":"application/json",...headers},body:text}),env,ctx);
        assert.equal(r.status,status,"report "+r.status);
        assert.equal(r.headers.get("cache-control"),"private, no-store");
        return r.json();
    }
    return {env,db,directory,send,good,waits};
}

test("Bug reports need no profile, store only known fields and nothing about the address",async()=>{
    const {db,directory,send,good}=reporter();
    const {id}=await send(good());
    assert.match(id,/^[a-f0-9]{12}$/);
    const row=db.prepare("SELECT * FROM reports").get();
    assert.equal(row.category,"crash");
    assert.equal(row.text,"Das Spiel stürzt beim Laden ab.\nZweite Zeile.");
    assert.deepEqual(JSON.parse(row.system),{os:"Windows 11 Pro 26300",gpu:"NVIDIA GeForce RTX 2080 Ti",vram:"11 GB"});
    assert.equal(gunzipSync(Buffer.from(row.logs,"base64")).toString(),"line 1\nline 2\n");
    assert.equal(row.contact,null);
    assert.equal(row.forwarded,0);
    assert.ok(!JSON.stringify(db.prepare("SELECT * FROM reports").all()).includes("93.184.216.34"));
    assert.ok(!JSON.stringify(directory.prepare("SELECT * FROM throttle").all()).includes("93.184.216"));
    // Reports stay out of the directory's database.
    assert.equal(directory.prepare("SELECT count(*) AS n FROM sqlite_master WHERE name='reports'").get().n,0);
    // Without logs and with a contact.
    await send(good({logs:undefined,contact:"discord: tester",category:"graphics"}),200,"151.101.2.2");
    assert.equal(db.prepare("SELECT contact FROM reports WHERE category='graphics'").get().contact,"discord: tester");
});

test("Bug reports refuse bad input, hidden characters, other data and IPv6",async()=>{
    const {send,good}=reporter();
    const bad=[{category:"spam"},{category:undefined},{version:"1.6"},{version:"<b>"},{engine:"@everyone"},{engine:""},
        {text:"kurz"},{text:"x".repeat(4001)},{text:"hidden \u202e text here"},{text:"zero\u200bwidth text here"},{text:"\ud800 lonely surrogate"},
        {contact:"a\nb"},{contact:"x".repeat(101)},{system:"x"},{system:[]},{system:{gpu:"x".repeat(201)}},{system:{os:"tab\there"}},
        {logs:Buffer.from("plain text, not gzip").toString("base64")},{logs:"not base64!"},{logs:"A".repeat(98308)}];
    let source=0;
    for (const over of bad) await send(good(over),400,"151.101.3."+(++source));
    await send("{not json",400,"151.101.4.1");
    await send(JSON.stringify(good({text:"x".repeat(140000)})),413,"151.101.4.2");
    for (const peer of ["2001:db8::1","::ffff:93.184.216.34",""]) await send(good(),403,peer);
    // A report is never a directory call: a key does not change that, and no profile is made.
    await send(good(),200,"151.101.5.1",{authorization:"Bearer "+hex()});
});

test("Bug report limits: per address, per /24 network, per day in total; old reports expire",async()=>{
    const {db,directory,send,good}=reporter();
    const day=Math.floor(Date.now()/86400000);
    for (let i=0;i<3;i++) await send(good());
    await send(good(),429);
    for (let i=0;i<7;i++) await send(good(),200,"93.184.216."+(40+i));
    await send(good(),429,"93.184.216.99");
    await send(good(),200,"151.101.2.2");
    // The global cap holds against many networks.
    const insert=db.prepare("INSERT INTO reports(id,created,day,category,version,engine,text,system) VALUES(?,?,?,?,?,?,?,?)");
    for (let i=db.prepare("SELECT count(*) AS n FROM reports WHERE day=?").get(day).n;i<300;i++)
        insert.run(hex().slice(0,12),Math.floor(Date.now()/1000),day,"other","1.6.0","U6","bulk text","{}");
    await send(good(),429,"151.101.9.9");
    // Reports older than 90 days go with the next report; at most 5000 are kept.
    db.prepare("UPDATE reports SET day=day-91").run();
    directory.prepare("DELETE FROM throttle").run();
    await send(good(),200,"151.101.9.9");
    assert.equal(db.prepare("SELECT count(*) AS n FROM reports").get().n,1);
    for (let i=0;i<5200;i++) insert.run(hex().slice(0,12),i,day-1,"other","1.6.0","U6","bulk text","{}");
    await send(good(),200,"151.101.9.10");
    assert.equal(db.prepare("SELECT count(*) AS n FROM reports").get().n,5000);
    assert.equal(db.prepare("SELECT count(*) AS n FROM reports WHERE text<>'bulk text'").get().n,2);
});

test("Bug reports become issues in one private repository only when it is set up; text cannot mention or format",async()=>{
    const plainSetup=reporter();
    const original=globalThis.fetch;
    const sent=[];
    globalThis.fetch=async(url,init)=>{ sent.push({url,init}); return new Response("{}",{status:201}); };
    try {
        await plainSetup.send(plainSetup.good());
        assert.equal(sent.length,0);
        for (const extra of [{REPORT_GITHUB_TOKEN:"short",REPORT_GITHUB_REPO:"owner/reports"},{REPORT_GITHUB_TOKEN:"t".repeat(40),REPORT_GITHUB_REPO:"owner/../x"},
            {REPORT_GITHUB_TOKEN:"t".repeat(40),REPORT_GITHUB_REPO:"https://evil.invalid/x"}]) {
            const other=reporter(fresh(),extra);
            await other.send(other.good());
        }
        assert.equal(sent.length,0);
        const {db,send,good,waits}=reporter(fresh(),{REPORT_GITHUB_TOKEN:"t".repeat(40),REPORT_GITHUB_REPO:"owner/u6-reports"});
        const text="Hallo @everyone #1 [link](https://x.invalid) ![i](https://x.invalid/p.png)\n~~~~\n```\n<script>x</script>";
        const logs="C:\\Users\\<user>\\x\n~~~~~~ fence inside the log\n";
        const {id}=await send(good({text,contact:"me`|@x",logs:gzipSync(Buffer.from(logs)).toString("base64")}));
        await Promise.all(waits);
        assert.equal(sent.length,1);
        const {url,init}=sent[0];
        assert.equal(url,"https://api.github.com/repos/owner/u6-reports/issues");
        assert.equal(init.headers.authorization,"Bearer "+"t".repeat(40));
        assert.equal(init.redirect,"manual");
        const issue=JSON.parse(init.body);
        assert.equal(issue.title,"Bug-Report "+id+" · Absturz · Launcher 1.6.0 · Ultimate 6");
        assert.deepEqual(Object.keys(issue).sort(),["body","title"]);
        // The description sits in a fence longer than any tilde run inside it.
        const fence=issue.body.match(/^(~{4,})text\n([\s\S]*?)\n\1$/m);
        assert.ok(fence && fence[1].length>=5 && fence[2]===text,issue.body);
        assert.ok(issue.body.includes("Kontakt: `me''@x`"));
        assert.ok(issue.body.includes("~~~~~~~text\n"+logs.trimEnd()));
        assert.ok(!/\| [^|`]*@/.test(issue.body));
        assert.equal(db.prepare("SELECT forwarded FROM reports WHERE id=?").get(id).forwarded,1);
        // A failed forward keeps the report.
        globalThis.fetch=async()=>new Response("{}",{status:500});
        const second=await send(good(),200,"151.101.2.2");
        await Promise.all(waits);
        assert.equal(db.prepare("SELECT forwarded FROM reports WHERE id=?").get(second.id).forwarded,0);
    } finally { globalThis.fetch=original; }
});

test("The edge lets reports through up to 128 KiB, other calls stay small",async()=>{
    const seen=[];
    const env={DIRECTORY:{async fetch(url,init){ seen.push(url); return Response.json({},{status:200}); }}};
    const call=(path,length)=>gateway.fetch(new Request("https://edge.invalid"+path,{method:"POST",
        headers:{"cf-connecting-ip":"93.184.216.34","content-type":"application/json","content-length":String(length)},body:"{}"}),env);
    assert.equal((await call("/v1/report",100000)).status,200);
    assert.equal((await call("/v1/report",131073)).status,413);
    assert.equal((await call("/v1/sync",4096)).status,413);
    assert.deepEqual(seen,["https://directory.invalid/v1/report"]);
});

test("Bug reports stay within their byte budget and need their own database",async()=>{
    const {db,send,good}=reporter(fresh(),{REPORTS_STORED:"400000"});
    const insert=db.prepare("INSERT INTO reports(id,created,day,category,version,engine,text,system,logs) VALUES(?,?,?,?,?,?,?,?,?)");
    const day=Math.floor(Date.now()/86400000);
    for (let i=0;i<20;i++) insert.run("old"+String(i).padStart(9,"0"),i,day-1,"other","1.6.0","U6","bulk text","{}","A".repeat(20000));
    await send(good());
    const used=db.prepare("SELECT sum(length(text)+length(system)+coalesce(length(logs),0)) AS n FROM reports").get().n;
    assert.ok(used<=400000,"used "+used);
    // The newest are kept, the oldest went first.
    assert.equal(db.prepare("SELECT count(*) AS n FROM reports WHERE text<>'bulk text'").get().n,1);
    assert.equal(db.prepare("SELECT min(created) AS m FROM reports WHERE text='bulk text'").get().m>0,true);
    assert.equal(db.prepare("SELECT max(created) AS m FROM reports WHERE text='bulk text'").get().m,19);
    // Without the report database the service says so and stores nothing anywhere.
    const {env,send:missing,good:fine}=reporter();
    delete env.REPORTS;
    await missing(fine(),503,"151.101.2.2");
});

test("Only one registration can take the last daily slot, including after deletion",async()=>{
    const {db,a,b,call,env}=setup();
    const day=Math.floor(Date.now()/86400000);
    const insert=db.prepare("INSERT INTO profiles VALUES(?,?,?,NULL,?,?)");
    for(let i=0;i<2999;i++)insert.run(hex().slice(0,16),sha(hex()),"Pilot",day,day);
    const attempt=k=>worker.fetch(new Request("https://example.test/v1/register",{method:"POST",
        headers:{"cf-connecting-ip":"93.184.216.34",authorization:"Bearer "+k,"content-type":"application/json"},
        body:JSON.stringify({name:"Pilot"})}),env);
    const results=await Promise.all([attempt(a),attempt(b)]);
    assert.deepEqual(results.map(r=>r.status).sort(),[200,429]);
    assert.equal(db.prepare("SELECT count(*) AS n FROM profiles").get().n,3000);
    const winner=results[0].ok?a:b;
    await call(winner,"register",{name:"Pilot"});
    await call(winner,"delete");
    await call(hex(),"register",{name:"New"},429);
});

test("Stable, independent sync pages cover all listings and revocable blocks",async()=>{
    const {db,a,register,call}=setup();
    const me=await register(a,"Pilot");
    for(let i=0;i<152;i++){
        const id=hex().slice(0,16);
        db.prepare("INSERT INTO profiles(id,digest,name,server_id) VALUES(?,?,?,?)").run(id,sha(hex()),"Pilot",hex());
        if(i<101)db.prepare("INSERT INTO contacts VALUES(?,?,'blocked')").run(me.id,id);
        db.prepare("INSERT INTO sessions(owner,session,scope,title,slots,target,expires) VALUES(?,?,'public','Cruise',12,'fixture',?)")
            .run(id,hex(),Math.floor(Date.now()/1000)+120);
    }
    const first=await call(a,"sync");
    assert.deepEqual(first,await call(a,"sync"));
    assert.equal(first.servers.length,150);
    assert.equal(first.contacts.length,100);
    const rest=await call(a,"sync",{serverAfter:first.nextServer,blockAfter:first.nextBlock});
    assert.equal(new Set([...first.servers,...rest.servers].map(s=>s.serverId)).size,152);
    assert.equal(new Set([...first.contacts,...rest.contacts].map(c=>c.id)).size,101);
    assert.equal(rest.nextBlock,null);
    assert.equal(rest.nextServer,null);
    await call(a,"contact",{action:"remove",id:rest.contacts[0].id});
    assert.equal((await call(a,"sync")).nextBlock,null);
    await call(a,"sync",{serverAfter:"invalid"},400);
    await call(a,"sync",{blockAfter:"invalid"},400);
});
