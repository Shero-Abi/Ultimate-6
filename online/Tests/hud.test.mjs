// node --test online/Tests/hud.test.mjs  (LUAU points at the Luau CLI)
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, mkdtempSync, writeFileSync, unlinkSync, rmdirSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { runInNewContext } from 'node:vm';
const source = name => readFileSync(new URL('../../launcher/OnlineHud/'+name,import.meta.url),'utf8');

test('only show fresh HUD messages and preserve zero RTT',()=>{
  let send,expire;
  const elements=Object.fromEntries(['count','limit','ping','player','hud','jitter','loss','quality'].map(k=>[k,{classList:{toggle(){}}}]));
  runInNewContext(source('hud.js'),{
    document:{getElementById:id=>elements[id]},window:{addEventListener:(_,f)=>send=data=>f({data})},
    setTimeout:f=>expire=f,clearTimeout(){}
  });
  const sample={type:'u6hud',show:true,id:3,count:7,limit:16,ms:0};
  send(sample);
  assert.equal(elements.hud.hidden,false);
  assert.equal(elements.ping.textContent,0);
  assert.equal(elements.count.textContent,7);
  assert.equal(elements.limit.textContent,'/ 16');
  assert.equal(elements.quality.hidden,true);
  send({...sample,loss:12,jitter:0});
  assert.equal(elements.quality.hidden,false);
  assert.equal(elements.loss.textContent,'1.2%');
  assert.equal(elements.jitter.textContent,'0 ms');
  send({...sample,ms:null,count:24,loss:-1,jitter:Infinity});
  assert.equal(elements.quality.hidden,true);
  assert.equal(elements.ping.textContent,'–');
  assert.equal(elements.count.textContent,'–');
  expire();
  assert.equal(elements.hud.hidden,true);
  send(sample);
  send({type:'u6hud',show:false});
  assert.equal(elements.hud.hidden,true);
});

test('server total, F3, focus, stale data, native fallback and disconnect',()=>{
  const script=`
local events, heartbeat, receive, payload = {}, nil, nil, nil
local clock, busy, key, browser, connected, latency = 0, false, false, true, true, 0
local native = false
local function on(name,f) events[name]=f end
local function set_interval(ms,f) heartbeat=f end
local function set_timeout(ms,f) f() end
local function now() return clock end
local function players() return {{id=7},{id=9},{id=10}} end
local function me() return if connected then {id=7} else nil end
local function roster_session() return {latency=latency, jitter_ms=4, loss_permille=10} end
local function IsNuiReady() return browser end
local function SendNUIMessage(data) payload=data; return true end
local net={on=function(k,f) receive=f end,emit=function(id,k,n,m) assert(id==-1); receive(n,m) end}
local input={pressed=function(k) assert(k=="f3");return key end,overlay_busy=function() return busy end}
local ui={show=function(place,w,rows) native=true;return true end,hide=function() native=false end}
do
${source('server.luau').replace('__U6_CAPACITY__','16')}
end
do
${source('client.luau')}
end
local function step(press)
 clock+=0.6
 key=press
 events.tick()
end
heartbeat()
step(false)
assert(payload==nil)
busy=true
step(true)
assert(payload==nil)
busy=false
step(true)
assert(payload.show and payload.id==7 and payload.ms==0 and payload.count==3 and payload.limit==16)
assert(payload.jitter==4 and payload.loss==10)
busy=true
step(false)
assert(not payload.show)
busy=false
latency=nil
step(false)
assert(payload.show and payload.ms==nil)
clock+=10
step(false)
assert(payload.count==nil)
events.player_joined()
step(false)
assert(payload.count==3)
step(true)
assert(not payload.show)
browser=false
step(true)
assert(native)
browser=true
step(false)
assert(not native and payload.show)
connected=false
step(false)
assert(not payload.show)
`;
  const dir=mkdtempSync(join(tmpdir(),'u6hud-'));
  const file=join(dir,'test.luau');
  writeFileSync(file,script);
  try { execFileSync(process.env.LUAU || 'luau',[file],{stdio:'inherit'}); }
  finally {unlinkSync(file);rmdirSync(dir);}
});
