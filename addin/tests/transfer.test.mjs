import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { setImmediate as next } from "node:timers/promises";
import { client, owner, Problem, saved, setup, slowUpload, uploadTimeout } from "./panelFixture.mjs";

const hash = data => createHash("sha256").update(data).digest("hex").toUpperCase();
const bytes = text => new TextEncoder().encode(text);
const mail = bytes("Message-ID: <a@example.invalid>\r\nSubject: Secret\r\n\r\nPrivate content");
const project = "P22_1087";
const noop = () => {};
const ok = data => ({ok:true,status:200,json:async()=>data});

async function session(t, reply) {
  const calls = [];
  t.mock.method(globalThis,"fetch",async (url,options)=>{
    if(url === "/api/session") return ok({owner});
    assert.equal(options.headers["X-Arkiver-Owner"],owner);
    assert.equal(options.headers.Authorization,"Bearer fixture");
    calls.push({url,...options});
    return reply(url,options);
  });
  const api = client(async () => "Bearer fixture");
  await api.session();
  return {api,calls};
}

test("duplicate check sends only two hashes, code and phase, never the EML", async t => {
  const id = crypto.randomUUID();
  const {api,calls} = await session(t,()=>ok({...saved(id),state:"duplicate"}));
  const result = await api.put(id,project,"design",mail,noop);
  assert.equal(result.skippedUpload,true);
  assert.equal(calls.length,1);
  assert.equal(calls[0].url,"/api/archives/"+id+"/check");
  assert.equal(calls[0].method,"POST");
  assert.deepEqual(JSON.parse(calls[0].body),{
    project,phase:"design",digest:hash(mail),messageIdHash:hash("a@example.invalid")
  });
});

test("explicit miss uploads the original bytes once with the same UUID", async t => {
  const id = crypto.randomUUID();
  const {api,calls} = await session(t,url=>ok(url.endsWith("/check")?{id,state:"upload"}:saved(id)));
  const data = bytes("Subject: A\r\n\r\nMessage-ID: <body@ignored.invalid>\r\n");
  const result = await api.put(id,project,"sales",data,noop);
  assert.equal(result.state,"ready");
  assert.deepEqual(calls.map(c=>c.method),["POST","PUT"]);
  assert.deepEqual(JSON.parse(calls[0].body),{project,phase:"sales",digest:hash(data)});
  assert.equal(calls[1].url,"/api/archives/"+id);
  assert.equal(calls[1].body,data);
});

test("conflict, mismatched ID and lost check response never trigger a blind upload", async t => {
  const id = crypto.randomUUID();
  const replies = [
    ()=>({ok:false,status:409,json:async()=>({code:"conflict"})}),
    ()=>ok({state:"upload",id:crypto.randomUUID()}),
    ()=>{ throw new Error("lost"); }
  ];
  const {api,calls} = await session(t,()=>replies.shift()());
  for(const error of [/conflict/, /unavailable/, /offline/])
    await assert.rejects(api.put(id,project,"sales",mail,noop),error);
  assert.deepEqual(calls.map(c=>c.method),["POST","POST","POST"]);
});

test("switch while the server checks a miss cancels PUT and removes the unused marker", async t => {
  let reply,notify;
  const started = new Promise(done=>{notify=done;});
  const s = setup();
  const {api,calls} = await session(t,url=>new Promise(done=>{
    reply = () => done(ok({id:url.split("/").at(-2),state:"upload"}));
    notify();
  }));
  s.api.put = api.put;
  await s.start();
  s.el("phases").firstElementChild.click();
  await started;
  s.mail.id="new"; s.mail.subject="P24 0150"; s.change();
  reply(); await next();
  assert.deepEqual(calls.map(c=>c.method),["POST"]);
  assert.equal(localStorage.length,0);
  assert.equal(s.el("number").value,"P24_0150");
});

test("guard runs again after token acquisition, before any network request", async t => {
  const {api,calls} = await session(t,()=>{throw new Error("should not send");});
  await assert.rejects(api.put(crypto.randomUUID(),project,"design",mail,()=>{throw new Problem("changed");}),/changed/);
  assert.deepEqual(calls,[]);
});

test("upload limit grows with the message while every other request keeps 15 seconds", async t => {
  assert.equal(uploadTimeout(0),120000);
  assert.equal(uploadTimeout(1048576),152000);
  assert.equal(uploadTimeout(25*1048576),920000);
  const limits = [];
  const original = globalThis.setTimeout;
  // Never fires: only the requested limits are recorded.
  t.mock.method(globalThis,"setTimeout",(run,ms)=>{ limits.push(ms); return original(()=>{},0); });
  const id = crypto.randomUUID();
  const {api} = await session(t,url=>ok(url.endsWith("/check")?{id,state:"upload"}:saved(id)));
  const large = new Uint8Array(3*1048576+1);
  await api.put(id,project,"sales",large,noop);
  await api.status(id);
  // Session, early check, the upload of 3 MiB and one byte, status.
  assert.deepEqual(limits,[15000,15000,217000,15000]);
});

test("a stalled upload is stopped at its own limit and reported as uncertain, not as saved", async t => {
  t.mock.timers.enable({apis:["setTimeout"]});
  const id = crypto.randomUUID();
  let aborted = false, uploading;
  const started = new Promise(done=>{uploading=done;});
  const {api} = await session(t,(url,options)=>url.endsWith("/check") ? ok({id,state:"upload"}) :
    new Promise((_,fail)=>{
      options.signal.addEventListener("abort",()=>{ aborted = true; fail(new Error("aborted")); });
      uploading();
    }));
  const data = new Uint8Array(1048576);
  const sending = api.put(id,project,"sales",data,noop);
  const outcome = assert.rejects(sending,/offline/);
  // Hashing runs off the main thread: wait for the upload itself, not for a number of turns.
  await started;
  // The earlier fixed limit of two minutes would have stopped this megabyte here.
  t.mock.timers.tick(uploadTimeout(data.byteLength)-1);
  await next();
  assert.equal(aborted,false);
  t.mock.timers.tick(1);
  await outcome;
  assert.equal(aborted,true);
});

test("a large message tells the employee to expect minutes and to keep the panel open", async () => {
  const s = setup();
  const seen = [];
  let release, uploading;
  const started = new Promise(done=>{uploading=done;});
  s.mailbox.export = async () => Buffer.alloc(slowUpload).toString("base64");
  s.api.put = (id,code,phase,data) => new Promise(done=>{
    seen.push(data.byteLength,s.el("notice").textContent);
    release = () => done(saved(id));
    uploading();
  });
  await s.start(slowUpload);
  s.el("phases").firstElementChild.click();
  await started;
  assert.equal(seen[0],slowUpload);
  assert.match(seen[1],/stor e-post \(5 MB\).*flere minutter.*Hold panelet åpent\.$/);
  release();
  for(let i=0;i<20 && s.el("receipt").hidden;i++) await next();
  assert.equal(s.el("receipt").hidden,false);
});
