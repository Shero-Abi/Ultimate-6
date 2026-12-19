// Deliberately no request logging. No user-supplied filenames or scripts. The only external fetch is the
// optional forwarding of bug reports to one fixed GitHub repository (REPORT_GITHUB_REPO, see `forward`).
const id = /^[a-f0-9]{16}$/;
const digest = /^[a-f0-9]{64}$/;
const label = /^[\p{L}\p{Nd} ._-]{2,32}$/u;
const ttl = 120;
const now = () => Math.floor(Date.now()/1000);
const today = () => Math.floor(Date.now()/86400000);
// Abuse limits. Registrations: at most `perAddress` a day from one address, `perNetwork` from one /24
// network and `perDay` in total, so neither one address nor an address pool can fill the database.
// Profiles unused for a year are removed. One address lists at most `listings` public or friends
// sessions at a time. Sync returns at most `blockedShown` blocked contacts, after all others.
const perAddress = 10, perNetwork = 20, perDay = 3000, idleDays = 365, listings = 3, friendsMax = 100, pendingMax = 100, blockedShown = 100;
// Bug reports from the launcher: anonymous, no online profile needed. At most `reportsPerAddress` a day
// from one address, `reportsPerNetwork` from one /24 network and `reportsPerDay` in total; kept
// `reportDays` days, never more than `reportsKept` and never more than `reportsStored` bytes. They live in
// their own database (binding REPORTS), so reports can never fill the directory's. The launcher removes
// user names, paths, e-mail and network addresses from the logs before they leave the PC; this side
// stores only the fields it knows.
const reportsPerAddress = 3, reportsPerNetwork = 10, reportsPerDay = 300, reportsKept = 5000, reportDays = 90,
    reportBytes = 131072, reportLogs = 98304, reportsStored = 400000000;
const categories = {crash:"Absturz", graphics:"Grafikfehler", performance:"Leistung", launcher:"Launcher", online:"Online", other:"Sonstiges"};
const systemKeys = {os:200, cpu:200, ram:60, gpu:200, vram:60, driver:100, display:200, engine:200, settings:800};
// Control, zero-width and bidirectional formatting characters: never part of a report.
const hidden = /[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F\u200B-\u200F\u2028-\u202E\u2060-\u2069\uFEFF]/;
const plain = (value, max, lines=false) => typeof value === "string" && value.length <= max && value.isWellFormed() &&
    !hidden.test(value) && (lines || !/[\r\n\t]/.test(value));
const valid = (pattern, value) => typeof value === "string" && pattern.test(value);
const name = value => valid(label,value) && value === value.trim() && value.length <= 32 &&
    !/[\uD800-\uDFFF]/.test(value) && !/\b\d{1,3}(?:\.\d{1,3}){3}\b/.test(value);
// Only the authenticated D1 profile may claim these names. Never trust a client-supplied ID or role.
const staff = new Set(["admin","administrator","administration","superadmin","headadmin","owner","coowner",
    "inhaber","betreiber","moderator","moderation","mod","headmod","staff","staffteam","team","teamlead",
    "teamleitung","support","supportteam","supporter","developer","dev","entwickler","management","official","offiziell",
    "adminteam","modteam","devteam","teammember","teammitglied","gamemaster","communitymanager","teamadmin"]);
const brands = ["ultimate6","ultimatesix","u6","sixm","6m","sheroabi"];
const lookalikes = {а:"a",α:"a",е:"e",ε:"e",і:"i",ι:"i",ı:"i",о:"o",ο:"o",р:"p",ρ:"p",с:"c",ѕ:"s",х:"x",χ:"x",
    м:"m",μ:"m",т:"t",τ:"t",ν:"v",η:"n",һ:"h",н:"h",в:"b",ԁ:"d",ӏ:"i",υ:"u"};
const leet = {"0":"o","1":"i","3":"e","4":"a","5":"s","7":"t","8":"b"};
function checkDirectoryName(value,me,env,profile=false) {
    requireThat(name(value) || (profile && valid(/^[0-9]$/,value)));
    const simple=value.normalize("NFKD").toLowerCase().replace(/[\p{M}\p{Default_Ignorable_Code_Point} ._-]/gu,"")
        .replace(/[^a-z0-9]/gu,c=>lookalikes[c]??c);
    requireThat(simple.length>0);
    const folded=simple.replace(/[0134578]/g,c=>leet[c]);
    // No exemption for the owner. Preserve unrelated names like Sussex and Sexton.
    const explicit=/sex|porn|hentai|onlyfans|nudes|nsfw|blowjob|fick|fuck|schwanz|pussy|dildo|erotik|^xxx$/.test(folded)
        && !/^(?:essex|sussex|middlesex|sexton)$/.test(folded);
    const role=s=>staff.has(s) || brands.some(b=>s===b || (s.startsWith(b) && staff.has(s.slice(b.length))) ||
        (s.endsWith(b) && staff.has(s.slice(0,-b.length))));
    const unnumbered=simple.replace(/^\p{Nd}+|\p{Nd}+$/gu,"").replace(/[0134578]/g,c=>leet[c]);
    const reserved=/^\p{Nd}+$/u.test(simple) || role(folded) || role(unnumbered);
    if(explicit || (reserved && !(me && valid(id,env.NAME_OWNER_ID) && me.id===env.NAME_OWNER_ID)))
        throw reply({error:"name_unavailable"},409);
}
// Optional host description in German or English. Plain text only: no markup, links,
// addresses, control, format or zero-width characters. Clients send NFKC-normalised text,
// so full-width or compatibility forms cannot hide a link or an address from these checks.
const prose = /^[\p{L}0-9 .,!?:;'"()\-–—&+#%*/„“”‚‘’]{1,200}$/u;
const smuggled = /\/\/|::|[\p{L}0-9]\.\p{L}{2}|[0-9]{1,3}(?:\.[0-9]{1,3}){3}|(?:[0-9a-f]{1,4}:){3,}[0-9a-f]{1,4}|&[#\p{L}0-9]+;/iu;
// Refuse private invitations, fingerprints and key-like strings even from older clients.
const privateData = /u6-[a-f0-9]{8}|[a-f0-9]{24,}|(?:[a-f0-9]{8}[- –—]*){3}[a-f0-9]{8}|[a-z0-9]{40,}|(?=[a-z0-9+/_=-]*[0-9+=])[a-z0-9+/_=-]{40,}/i;
function describe(value) {
    if (value === undefined || value === null || value === "") return null;
    requireThat(typeof value === "string" && value.length <= 200 && prose.test(value) &&
        value === value.trim() && value === value.normalize("NFKC") &&
        !/[\uD800-\uDFFF]/.test(value) && !smuggled.test(value) && !privateData.test(value));
    return value;
}
// Public listing identity: domain-separated SHA-256 over 32 random bytes. The input is
// discarded, so the value reveals nothing about the profile, its friend ID or its key.
async function listingIdentity() {
    const seed=new Uint8Array([...new TextEncoder().encode("U6-listing-identity-v1\0"),
        ...crypto.getRandomValues(new Uint8Array(32))]);
    return Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",seed)),
        n=>n.toString(16).padStart(2,"0")).join("");
}
const reply = (data={},status=200) => Response.json(data,{status,headers:{
    "cache-control":"private, no-store", "x-content-type-options":"nosniff", "referrer-policy":"no-referrer"
}});
function requireThat(value, status=400) {
    if (!value) throw reply({error:status},status);
}
function external(ip) {
    if (!valid(/^\d{1,3}(\.\d{1,3}){3}$/,ip)) return false;
    const octets=ip.split(".").map(Number);
    const [a,b,c]=octets;
    return octets.join(".")===ip && octets.every(n=>n<256) && a>0 && a<224 &&
        ![10,127].includes(a) && !(a===100 && b>=64 && b<=127) &&
        !(a===169 && b===254) && !(a===172 && b>=16 && b<=31) &&
        !(a===192 && (b===168 || b===0 || b===88 && c===99)) &&
        !(a===198 && (b===18 || b===19 || b===51 && c===100)) &&
        !(a===203 && b===0 && c===113);
}
async function bodyOf(request,limit=2048) {
    requireThat(request.headers.get("content-type")?.split(";")[0]==="application/json",415);
    requireThat(request.body && Number(request.headers.get("content-length")||0)<=limit,413);
    const reader=request.body.getReader(), bytes=new Uint8Array(limit);
    let used=0;
    for (;;) {
        const {value,done}=await reader.read();
        if (done) break;
        if (used+value.length>bytes.length) { await reader.cancel(); throw reply({},413); }
        bytes.set(value,used);
        used+=value.length;
    }
    const obj=JSON.parse(new TextDecoder().decode(bytes.subarray(0,used)));
    requireThat(obj && typeof obj==="object" && !Array.isArray(obj));
    return obj;
}
// HMAC-SHA-256 with the Worker secret THROTTLE_KEY: the throttle table holds no readable address.
async function keyed(env,text) {
    requireThat(typeof env.THROTTLE_KEY==="string" && env.THROTTLE_KEY.length>=32,503);
    const key=await crypto.subtle.importKey("raw",new TextEncoder().encode(env.THROTTLE_KEY),{name:"HMAC",hash:"SHA-256"},false,["sign"]);
    const mac=await crypto.subtle.sign("HMAC",key,new TextEncoder().encode(text));
    return Array.from(new Uint8Array(mac).subarray(0,16),n=>n.toString(16).padStart(2,"0")).join("");
}
// A daily count under a keyed hash: no address is stored, rows last one day. One atomic statement,
// so parallel requests cannot pass it.
async function counted(env,day,text,limit) {
    const row=await env.DB.prepare("INSERT INTO throttle(key,day,n) VALUES(?,?,1) ON CONFLICT(key) DO UPDATE SET n=n+1 RETURNING n")
        .bind(await keyed(env,day+"|"+text),day).first();
    requireThat(row && row.n<=limit,429);
}
async function report(request,env,ctx,ip) {
    const data=await bodyOf(request,reportBytes);
    requireThat(Object.hasOwn(categories,data.category));
    requireThat(valid(/^\d{1,3}\.\d{1,3}\.\d{1,3}$/,data.version) && valid(/^[\p{L}\p{Nd} ._()+-]{1,60}$/u,data.engine));
    requireThat(plain(data.text,4000,true) && data.text.trim().length>=10);
    const contact=data.contact===undefined || data.contact===null || data.contact==="" ? null : data.contact;
    requireThat(contact===null || plain(contact,100) && contact.trim().length>0);
    requireThat(data.system && typeof data.system==="object" && !Array.isArray(data.system));
    const system={};
    for (const [key,max] of Object.entries(systemKeys)) {
        const value=data.system[key];
        if (value===undefined || value===null || value==="") continue;
        requireThat(plain(value,max));
        system[key]=value;
    }
    let logs=null;
    if (data.logs!==undefined && data.logs!==null && data.logs!=="") {
        // gzip, base64: the launcher packs the cleaned log tails; anything else is refused.
        requireThat(valid(/^[A-Za-z0-9+/]+={0,2}$/,data.logs) && data.logs.length<=reportLogs && data.logs.length%4===0);
        const head=atob(data.logs.slice(0,4));
        requireThat(head.charCodeAt(0)===0x1f && head.charCodeAt(1)===0x8b);
        logs=data.logs;
    }
    requireThat(env.REPORTS,503);
    const day=today(), sql=(q,...args)=>env.REPORTS.prepare(q).bind(...args);
    requireThat((await sql("SELECT count(*) AS n FROM reports WHERE day=?",day).first()).n<reportsPerDay,429);
    await env.DB.prepare("DELETE FROM throttle WHERE day<?").bind(day).run();
    await counted(env,day,"report|"+ip,reportsPerAddress);
    await counted(env,day,"report|"+ip.split(".").slice(0,3).join(".")+".0/24",reportsPerNetwork);
    await sql("DELETE FROM reports WHERE day<?",day-reportDays).run();
    await sql("DELETE FROM reports WHERE id IN (SELECT id FROM reports ORDER BY created DESC,id LIMIT -1 OFFSET ?)",reportsKept-1).run();
    // Room for this report within the byte budget: the oldest go first.
    await sql("DELETE FROM reports WHERE id IN (SELECT id FROM (SELECT id,sum(length(text)+length(system)+coalesce(length(logs),0)+coalesce(length(contact),0)) "+
        "OVER (ORDER BY created DESC,id DESC) AS used FROM reports) WHERE used>?)",(Number(env.REPORTS_STORED)||reportsStored)-reportBytes).run();
    const id=crypto.randomUUID().replaceAll("-","").slice(-12);
    const stored={id,created:now(),day,category:data.category,version:data.version,engine:data.engine,
        text:data.text,contact,system:JSON.stringify(system),logs};
    await sql("INSERT INTO reports(id,created,day,category,version,engine,text,contact,system,logs,forwarded) VALUES(?,?,?,?,?,?,?,?,?,?,0)",
        id,stored.created,day,stored.category,stored.version,stored.engine,stored.text,contact,stored.system,logs).run();
    if (forwarding(env)) {
        const sent=forward(env,stored).then(ok=>ok && sql("UPDATE reports SET forwarded=1 WHERE id=?",id).run()).catch(()=>{});
        if (ctx?.waitUntil) ctx.waitUntil(sent); else await sent;
    }
    return reply({id});
}
const forwarding = env => typeof env.REPORT_GITHUB_TOKEN==="string" && env.REPORT_GITHUB_TOKEN.length>=20 &&
    valid(/^[A-Za-z0-9-]{1,39}\/[A-Za-z0-9._-]{1,100}$/,env.REPORT_GITHUB_REPO);
// Each report as an issue in the one repository REPORT_GITHUB_REPO names (keep it private: reports describe
// players' PCs). Every player-written text goes into a fenced block or a code span, so it cannot mention
// anyone, link, embed or format. The title holds only checked fields.
async function forward(env,r) {
    const system=JSON.parse(r.system);
    const span=value=>"`"+String(value).replace(/[`|\r\n]/g,"'")+"`";
    const fence=text=>{
        const run=Math.max(3,...[...text.matchAll(/~+/g)].map(m=>m[0].length));
        const bar="~".repeat(run+1);
        return bar+"text\n"+text+"\n"+bar;
    };
    let logs="";
    if (r.logs) {
        try {
            const packed=Uint8Array.from(atob(r.logs),c=>c.charCodeAt(0));
            const reader=new Blob([packed]).stream().pipeThrough(new DecompressionStream("gzip")).getReader();
            const parts=[]; let size=0;
            for (;;) {
                const {value,done}=await reader.read();
                if (done) break;
                size+=value.length;
                if (size>1<<20) { await reader.cancel(); break; }
                parts.push(value);
            }
            const text=new TextDecoder().decode(await new Blob(parts).arrayBuffer()).replace(new RegExp(hidden.source,"g"),"");
            logs=text.length>45000 ? "…\n"+text.slice(-45000) : text;
        } catch { logs="(Protokolle nicht lesbar)"; }
    }
    const rows=[["Kategorie",categories[r.category]],["Launcher",r.version],["Engine",r.engine],
        ...Object.entries(system).map(([k,v])=>[k,v])];
    const body=["| | |","|---|---|",...rows.map(([k,v])=>"| "+k+" | "+span(v)+" |"),"",
        "### Beschreibung","",fence(r.text),"",
        r.contact ? "Kontakt: "+span(r.contact)+"\n" : "",
        logs ? "<details><summary>Protokolle (bereinigt)</summary>\n\n"+fence(logs)+"\n\n</details>" : "",
        "","Report "+span(r.id)].join("\n");
    const response=await fetch("https://api.github.com/repos/"+env.REPORT_GITHUB_REPO+"/issues",{
        method:"POST", redirect:"manual",
        headers:{authorization:"Bearer "+env.REPORT_GITHUB_TOKEN,accept:"application/vnd.github+json",
            "x-github-api-version":"2022-11-28","user-agent":"u6-directory","content-type":"application/json"},
        body:JSON.stringify({title:"Bug-Report "+r.id+" · "+categories[r.category]+" · Launcher "+r.version+" · "+r.engine,body})
    });
    return response.status===201;
}
async function handle(request,env,ctx) {
    const url=new URL(request.url);
    requireThat(request.method==="POST" && !url.search && /^\/v1\/[a-z]+$/.test(url.pathname),404);
    const op=url.pathname.slice(4);
    // Only the internal service request may supply this field. The public edge Worker
    // rebuilds the headers and always discards client-supplied forwarding headers.
    const ip=url.hostname==="directory.invalid" ? request.headers.get("x-u6-peer") :
        request.headers.get("cf-connecting-ip");
    // IPv4 only: the launcher connects over IPv4, and a single IPv6 network has unlimited addresses.
    requireThat(valid(/^\d{1,3}(\.\d{1,3}){3}$/,ip),403);
    requireThat((await env.REQUESTS.limit({key:ip})).success,429);
    if (op==="report") return report(request,env,ctx,ip);
    const auth=request.headers.get("authorization");
    requireThat(valid(/^Bearer [a-f0-9]{64}$/,auth),401);
    const hash=await crypto.subtle.digest("SHA-256",new TextEncoder().encode(auth.slice(7)));
    const secret=Array.from(new Uint8Array(hash),n=>n.toString(16).padStart(2,"0")).join("");
    const data=await bodyOf(request);
    const sql=(q,...args)=>env.DB.prepare(q).bind(...args);
    const me=await sql("SELECT id,name FROM profiles WHERE digest=?",secret).first();
    if (op==="register") {
        checkDirectoryName(data.name,me,env,true);
        if (me) return reply(me);
        requireThat((await env.CREATES.limit({key:ip})).success,429);
        const day=today();
        requireThat((await sql("SELECT count(*) AS n FROM profiles WHERE created>=?",day).first()).n<perDay,429);
        // Daily counts per address and per /24 network under a keyed hash: no address is stored,
        // rows last one day. Each count is a single atomic statement, so parallel requests cannot pass it.
        await sql("DELETE FROM throttle WHERE day<?",day).run();
        await counted(env,day,ip,perAddress);
        await counted(env,day,ip.split(".").slice(0,3).join(".")+".0/24",perNetwork);
        // Reserve the last slot atomically. Seed from existing profiles when upgrading mid-day.
        // Deleting an account must not refund a registration.
        const reservation=await sql("INSERT INTO throttle(key,day,n) VALUES(?,?,1+(SELECT count(*) FROM profiles WHERE created>=?)) "+
            "ON CONFLICT(key) DO UPDATE SET n=n+1 WHERE n<? RETURNING n",
            await keyed(env,day+"|registrations"),day,day,perDay).first();
        requireThat(reservation && reservation.n<=perDay,429);
        await sql("DELETE FROM profiles WHERE id IN (SELECT id FROM profiles WHERE seen<? LIMIT 20)",day-idleDays).run();
        const uid=crypto.randomUUID().replaceAll("-","").slice(-16);
        await sql("INSERT OR IGNORE INTO profiles(id,digest,name,created,seen) SELECT ?,?,?,?,? WHERE (SELECT count(*) FROM profiles WHERE created>=?)<?",uid,secret,data.name,day,day,day,perDay).run();
        const user=await sql("SELECT id,name FROM profiles WHERE digest=?",secret).first();
        requireThat(user,429);
        return reply(user);
    }
    requireThat(me,401);
    const uid=me.id;
    // Any signed-in request keeps the profile from the idle clean-up (one write a day at most).
    await sql("UPDATE profiles SET seen=? WHERE id=? AND (seen IS NULL OR seen<?)",today(),uid,today()).run();
    // Expiration applies to every read even if the directory was previously idle.
    if (op==="sync" || op==="publish" || op==="renew")
        await sql("DELETE FROM sessions WHERE expires<=?",now()).run();
    const access="(s.scope='public' OR (s.scope='friends' AND EXISTS (SELECT 1 FROM contacts c WHERE c.state='friends' AND ((c.sender=? AND c.recipient=s.owner) OR (c.recipient=? AND c.sender=s.owner)))))";
    switch(op) {
    case "address":
        requireThat(external(ip),422);
        return reply({ip});
    case "delete":
        await sql("DELETE FROM profiles WHERE id=?",uid).run();
        return reply();
    case "rename":
        checkDirectoryName(data.name,me,env,true);
        await sql("UPDATE profiles SET name=? WHERE id=?",data.name,uid).run();
        return reply();
    case "rotate":
        // The host withdraws recognition: favourites saved by others no longer match.
        requireThat((await sql("UPDATE profiles SET server_id=? WHERE id=? AND NOT EXISTS (SELECT 1 FROM sessions WHERE owner=? AND expires>?)",await listingIdentity(),uid,uid,now()).run()).meta.changes===1,409);
        return reply();
    case "contact": {
        const other=data.id;
        requireThat(valid(id,other) && other!==uid);
        let change;
        const pair="((sender=? AND recipient=?) OR (sender=? AND recipient=?))";
        switch(data.action) {
        // Only friends and pending requests count, each against its own limit. A block never counts,
        // so strangers cannot fill a profile's list by sending requests that are then blocked.
        case "request":
            change=sql("INSERT OR IGNORE INTO contacts SELECT ?,id,'pending' FROM profiles WHERE id=? AND "+
                "(SELECT count(*) FROM contacts WHERE (sender=? OR recipient=?) AND state='friends')<? AND "+
                "(SELECT count(*) FROM contacts WHERE sender=? AND state='pending')<? AND "+
                "(SELECT count(*) FROM contacts WHERE (sender=? OR recipient=?) AND state='friends')<? AND "+
                "(SELECT count(*) FROM contacts WHERE recipient=? AND state='pending')<?",
                uid,other,uid,uid,friendsMax,uid,pendingMax,other,other,friendsMax,other,pendingMax);
            break;
        case "accept":
            change=sql("UPDATE contacts SET state='friends' WHERE sender=? AND recipient=? AND state='pending' AND "+
                "(SELECT count(*) FROM contacts WHERE (sender=? OR recipient=?) AND state='friends')<? AND "+
                "(SELECT count(*) FROM contacts WHERE (sender=? OR recipient=?) AND state='friends')<?",
                other,uid,uid,uid,friendsMax,other,other,friendsMax);
            break;
        case "block":
            change=sql("UPDATE contacts SET state='blocked',sender=?,recipient=? WHERE "+pair+" AND state<>'blocked'",uid,other,uid,other,other,uid);
            break;
        case "remove":
            change=sql("DELETE FROM contacts WHERE "+pair+" AND (state<>'blocked' OR sender=?)",uid,other,other,uid,uid);
            break;
        default: throw reply({},400);
        }
        requireThat((await change.run()).meta.changes===1,409);
        return reply();
    }
    case "sync": {
        // Friends first, then requests (each list has its own limit of 100), then at most
        // `blockedShown` blocked contacts: names chosen by strangers never push a friend out.
        const contact="SELECT p.id,CASE WHEN state='pending' AND sender=? THEN p.id ELSE p.name END AS name,CASE WHEN state='pending' THEN CASE WHEN sender=? THEN 'sent' ELSE 'received' END ELSE state END AS state FROM contacts JOIN profiles p ON p.id=CASE WHEN sender=? THEN recipient ELSE sender END ";
        const {serverAfter="",blockAfter=""}=data;
        requireThat(serverAfter==="" || valid(/^(friends|public):[0-9a-f]{64}$/,serverAfter));
        requireThat(blockAfter==="" || valid(id,blockAfter));
        // Keyset paging uses a service-assigned identity, independent of title or ticket.
        const cursor="s.scope||':'||coalesce(p.server_id,s.session)";
        const [peers,blocked,servers]=await env.DB.batch([
            sql(contact+"WHERE (sender=? OR recipient=?) AND state<>'blocked' ORDER BY CASE state WHEN 'friends' THEN 0 ELSE 1 END,name,p.id LIMIT 300",uid,uid,uid,uid,uid),
            sql(contact+"WHERE sender=? AND state='blocked' AND p.id>? ORDER BY p.id LIMIT ?",uid,uid,uid,uid,blockAfter,blockedShown+1),
            sql("SELECT s.session,s.title,s.slots,s.scope,CASE WHEN s.scope='friends' THEN s.owner END AS friend,p.server_id AS serverId,s.description FROM sessions s JOIN profiles p ON p.id=s.owner WHERE s.expires>? AND s.owner<>? AND "+access+" AND ("+cursor+")>? ORDER BY "+cursor+" LIMIT 151",now(),uid,uid,uid,serverAfter)
        ]);
        const last=servers.results[149];
        const contacts=[...peers.results,...blocked.results.slice(0,blockedShown)];
        // Launchers before 1.6.3 reject an entire snapshot for a one-character nickname.
        if(data.singleDigitNames!==true){
            for(const profile of [me,...contacts])if(/^[0-9]$/.test(profile.name))profile.name+=".";
        }
        return reply({me,contacts,servers:servers.results.slice(0,150),
            nextServer:servers.results.length>150 ? last.scope+":"+(last.serverId??last.session) : null,
            nextBlock:blocked.results.length>blockedShown ? blocked.results[blockedShown-1].id : null});
    }
    case "publish": {
        requireThat(valid(digest,data.session));
        let title=null,slots=null,description=null,target;
        if (data.scope==="code") {
            // Codes stay out of every listing. A description is neither needed nor stored.
            requireThat(valid(/^[A-Za-z0-9+/]{120,560}={0,2}$/,data.sealed));
            target=data.sealed;
        } else {
            requireThat(["public","friends"].includes(data.scope) && name(data.title) && !privateData.test(data.title.normalize("NFKC")));
            checkDirectoryName(data.title,me,env);
            requireThat(Number.isInteger(data.slots) && data.slots>=2 && data.slots<=32);
            requireThat(Number.isInteger(data.port) && data.port>=1024 && data.port<=65535 && valid(digest,data.pin));
            description=describe(data.description);
            // Never distribute an arbitrary third-party, loopback or LAN address.
            requireThat(external(ip) && data.ip===ip,422);
            // Use the stable service-assigned server identity rather than a client-chosen title for page
            // order. One address cannot fill the public list with many profiles.
            requireThat((await sql("SELECT count(*) AS n FROM sessions WHERE scope<>'code' AND owner<>? AND expires>? AND target LIKE ?",uid,now(),ip+":%").first()).n<listings,429);
            target=ip+":"+data.port+" "+data.pin;
            title=data.title;
            slots=data.slots;
            // Profiles from before the listing identity receive one on their next listed session.
            await sql("UPDATE profiles SET server_id=? WHERE id=? AND server_id IS NULL",await listingIdentity(),uid).run();
        }
        // The listing cap is checked again inside the write itself: one atomic statement, so
        // parallel publishes from one address cannot all pass the count above.
        const result=await sql("INSERT OR IGNORE INTO sessions(owner,session,scope,title,slots,target,expires,description) SELECT ?,?,?,?,?,?,?,? WHERE ?='code' OR (SELECT count(*) FROM sessions WHERE scope<>'code' AND owner<>? AND expires>? AND target LIKE ?)<? ON CONFLICT(owner) DO UPDATE SET session=excluded.session,scope=excluded.scope,title=excluded.title,slots=excluded.slots,target=excluded.target,expires=excluded.expires,description=excluded.description",
            uid,data.session,data.scope,title,slots,target,now()+ttl,description,data.scope,uid,now(),ip+":%",listings).run();
        requireThat(result.meta.changes===1,409);
        return reply();
    }
    case "renew":
    case "stop": {
        requireThat(valid(digest,data.session));
        const active=op==="renew";
        const changed=active ? await sql("UPDATE sessions SET expires=? WHERE owner=? AND session=? AND expires>? AND (scope='code' OR target LIKE ?)",now()+ttl,uid,data.session,now(),ip+":%").run()
            : await sql("DELETE FROM sessions WHERE owner=? AND session=?",uid,data.session).run();
        requireThat(!active || changed.meta.changes===1,410);
        return reply();
    }
    case "join": {
        requireThat(valid(digest,data.session));
        const row=await sql("SELECT s.title,s.target FROM sessions s WHERE s.session=? AND s.expires>? AND "+access,data.session,now(),uid,uid).first();
        requireThat(row,404);
        return reply(row);
    }
    case "resolve": {
        requireThat(valid(digest,data.session));
        const row=await sql("SELECT target AS sealed FROM sessions WHERE session=? AND scope='code' AND expires>?",data.session,now()).first();
        requireThat(row,404);
        return reply(row);
    }
    default: throw reply({},404);
    }
}
export default {
    async fetch(request,env,ctx) {
        try { return await handle(request,env,ctx); }
        catch(e) {
            if (e instanceof Response) return e;
            return reply({},e instanceof SyntaxError ? 400 : 503);
        }
    }
};
