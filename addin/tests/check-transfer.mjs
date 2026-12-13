// Test the production TypeScript HTTP client against an isolated loopback host.
// Only synthetic mail and the fixture credentials of that private process are used.
import assert from "node:assert/strict";
import { readFile, writeFile, readdir } from "node:fs/promises";
import { join } from "node:path";
import { build } from "esbuild";
import { root, temporaryRun, withService } from "./loopback.mjs";

const bundle = await build({entryPoints:[join(root,"addin/src/api.ts")],platform:"node",
  bundle:true,write:false,format:"esm"});
const { client } = await import("data:text/javascript;base64," +
  Buffer.from(bundle.outputFiles[0].contents).toString("base64"));

const requests = [];
async function exercise(base, local) {
  globalThis.fetch = async (url, options) => {
    const bytes = options.body ? Buffer.byteLength(options.body) : 0;
    requests.push({method:options.method, bytes});
    return local(url,options);
  };
  const api = client(async ()=>"Fixture local-only");
  const restricted = client(async ()=>"Fixture local-sales");
  await api.session();
  await restricted.session();
  const attachment = Buffer.alloc(4 * 1024 * 1024, 0x47).toString("base64").match(/.{1,76}/g).join("\r\n");
  const eml = new TextEncoder().encode([
    "Message-ID: <loopback-transfer@example.invalid>", "Date: Tue, 24 Nov 2026 07:18:00 +0000",
    "From: Example <example@example.invalid>", "Subject: P22 1087 Transfer", "MIME-Version: 1.0",
    "Content-Type: application/octet-stream", 'Content-Disposition: attachment; filename="payload.bin"',
    "Content-Transfer-Encoding: base64", "", attachment, ""
  ].join("\r\n"));
  const project = "P22_1087";
  const save = (data, phase, id=crypto.randomUUID()) => api.put(id,project,phase,data,()=>{});
  requests.length = 0;
  const original = await save(eml,"design");
  assert.equal(original.state,"ready");
  assert.deepEqual(requests.map(r=>r.method),["POST","PUT"]);
  assert.equal(requests[1].bytes,eml.length);
  const initialBytes = requests.reduce((sum,r)=>sum+r.bytes,0);
  requests.length = 0;
  const id = crypto.randomUUID();
  const duplicate = await save(eml,"sales",id);
  assert.equal(duplicate.state,"duplicate");
  assert.equal(duplicate.skippedUpload,true);
  assert.equal(duplicate.path,original.path);
  assert.deepEqual(requests.map(r=>r.method),["POST"]);
  assert.ok(requests[0].bytes < 512);
  console.log("Request body bytes only. 4 MiB synthetic attachment. EML:",eml.length,
    "first save:",initialBytes,"repeat:",requests[0].bytes,"repeat PUTs: 0");
  assert.equal((await api.status(id)).path,original.path);
  const history = await api.history({phase:"design",project:"Fjord"});
  assert.deepEqual(history.items.map(r=>r.id),[id,original.id]);
  assert.equal((await api.history({phase:"sales"})).items.length,0);
  assert.equal((await restricted.history({})).items.length,0);
  await assert.rejects(restricted.put(crypto.randomUUID(),project,"sales",eml,()=>{}),/not_found/);
  const changed = eml.slice();
  changed[changed.length-10] = 0x41;
  // Hashes cannot tell another mailbox's copy from another message: the bytes decide.
  requests.length = 0;
  await assert.rejects(save(changed,"design"),/conflict/);
  assert.deepEqual(requests.map(r=>r.method),["POST","PUT"]);
  const copy = new Uint8Array([...new TextEncoder().encode(
    "Received: from mx2.example.invalid by box.example.invalid; Tue, 24 Nov 2026 07:18:03 +0000\r\n"),...eml]);
  requests.length = 0;
  const second = await save(copy,"sales");
  assert.equal(second.state,"duplicate");
  assert.equal(second.path,original.path);
  assert.deepEqual(requests.map(r=>r.method),["POST","PUT"]);
  requests.length = 0;
  const projects = join(base,".local/demo/projects");
  const files = (await readdir(projects,{recursive:true})).filter(name=>name.endsWith(".eml"));
  assert.deepEqual(files,[original.path]);
  let location = join(projects,files[0]);
  assert.ok((await readFile(location)).equals(eml));
  console.log("OK: one original EML, original phase, own history, other user denied, other content refused, other mailbox's copy is a duplicate.");
  assert.equal(api.canMove(),true);
  assert.equal(restricted.canMove(),false);
  await assert.rejects(restricted.previewMove(id),/forbidden/);
  const preview = await api.previewMove(id);
  assert.equal(preview.current.id,"design");
  assert.ok(!JSON.stringify(preview).includes(".eml"));
  const moveId = crypto.randomUUID();
  const choice = {operationId:id,from:"design",to:"sales",revision:preview.revision};
  const result = await api.move(moveId,choice,()=>{});
  assert.equal(result.state,"moved");
  assert.deepEqual(await api.moveStatus(moveId),result);
  assert.deepEqual(await api.move(moveId,choice,()=>{}),result);
  await assert.rejects(restricted.moveStatus(moveId),/not_found/);
  await assert.rejects(api.move(crypto.randomUUID(),choice,()=>{}),/stale_move/);
  const current = await api.status(original.id);
  assert.equal(current.phaseName,"1-Salsfase");
  assert.equal(current.path,(await api.status(id)).path);
  assert.equal((await api.history({phase:"design"})).items.length,0);
  // The original, the exact repeat and the other mailbox's copy follow the one file.
  assert.equal((await api.status(second.id)).path,current.path);
  assert.equal((await api.history({phase:"sales"})).items.length,3);
  const other = await restricted.put(crypto.randomUUID(),project,"sales",eml,()=>{});
  assert.equal(other.skippedUpload,true);
  assert.equal(other.canMove,false);
  assert.equal(other.path,current.path);
  const updated = (await readdir(projects,{recursive:true})).filter(name=>name.endsWith(".eml"));
  assert.deepEqual(updated,[current.path]);
  location = join(projects,current.path);
  assert.ok((await readFile(location)).equals(eml));
  assert.ok(!requests.some(r=>r.method==="PUT"));
  console.log("OK: authorized move, replay, stale request, every receipt of the file, history, one unchanged EML, no extra PUT.");
  await writeFile(location,changed);
  await assert.rejects(save(eml,"sales"),/review/);
  await assert.rejects(api.status(id),/review/);
  assert.ok(!requests.some(r=>r.method==="PUT"));
  console.log("OK: replaced file denied on precheck and receipt lookup.");
}

await temporaryRun(base => withService(base, async local => {
  const previous = globalThis.fetch;
  try { await exercise(base, local); }
  finally { globalThis.fetch = previous; }
}));
