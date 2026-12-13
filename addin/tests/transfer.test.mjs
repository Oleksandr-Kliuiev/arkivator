import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { test } from "node:test";
import { setImmediate as next } from "node:timers/promises";
import { client, owner, Problem, saved, setup } from "./panelFixture.mjs";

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
