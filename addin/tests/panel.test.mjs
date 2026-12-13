import assert from "node:assert/strict";
import { test } from "node:test";
import { setImmediate as next } from "node:timers/promises";
import { candidates, decode, Problem, Pending, project, owner, marker, saved, setup } from "./panelFixture.mjs";

test("only complete project numbers, in order, unique", () => {
  assert.deepEqual(candidates("SV: P22 1087, p22-1087 P22_1087 / p24-0011"),["P22_1087","P24_0011"]);
  assert.deepEqual(candidates("AP22 1087 P22 10870 P22 1087X Æp23_5432"),[]);
});

test("binary fidelity and size limit, including Base64 padding", () => {
  assert.deepEqual([...decode("AAECA/8=",5)], [0,1,2,3,255]);
  assert.throws(() => decode("AAECA/8=",4),/too_large/);
  assert.throws(() => decode("!",5),/invalid_mail/);
});

test("no export before explicit choice and no double submit", async () => {
  const { start,el,calls } = setup();
  await start();
  assert.deepEqual(calls,["P22_1087"]);
  const btn = el("phases").lastElementChild;
  btn.click(); btn.click(); await next();
  assert.deepEqual(calls,["P22_1087","export",["P22_1087","design",65,66,67]]);
  assert.equal(el("receipt").hidden,false);
  assert.equal(localStorage.length,0);
});

test("manual edit invalidates old folder choices", async () => {
  const { start,el } = setup();
  await start();
  el("number").value = "p24-0055";
  el("number").dispatchEvent(new document.defaultView.Event("input"));
  assert.equal(el("phases").childElementCount,0);
  el("find").click(); await next();
  assert.match(el("project").textContent,/0055/);
});

test("two projects require a selection, no automatic request", async () => {
  const { start,el,calls } = setup("P22-1087 og P24_1111");
  await start();
  assert.deepEqual(calls,[]);
  el("choices").lastElementChild.click(); await next();
  assert.deepEqual(calls,["P24_1111"]);
});

test("late result cannot change a new message", async () => {
  const { api,start,el,mail,change } = setup();
  let finish;
  api.resolve = () => new Promise(resolve => { finish = resolve; });
  const first = start(); await next();
  mail.id = "new"; mail.subject = "ingen nummer"; change();
  finish(project("P22_1087")); await first;
  assert.equal(el("selection").hidden,true);
  assert.equal(el("number").value,"");
});

test("switch during export cancels the upload", async () => {
  const { start,el,mailbox,mail,calls,change } = setup();
  mailbox.export = async () => { mail.id = "two"; mail.subject = "P21-3456"; change(); return "QUJD"; };
  await start(); el("phases").firstElementChild.click(); await next();
  assert.deepEqual(calls,["P22_1087","P21_3456"]);
  assert.equal(el("number").value,"P21_3456");
});

test("lost response stores only UUID and a new panel verifies it", async () => {
  const { start,el,api } = setup();
  api.put = async () => { throw new Problem("offline"); };
  await start(); el("phases").firstElementChild.click(); await next();
  assert.equal(localStorage.length,1);
  const id = localStorage.key(0).slice(marker("").length);
  assert.equal(localStorage.getItem(marker(id)), "1");
  assert.match(id,/^[0-9a-f-]{36}$/);
  assert.equal(el("check").hidden,false);
  const reopen = setup("other",id);
  await reopen.start();
  assert.equal(reopen.el("path").textContent,"mail.eml");
  assert.equal(reopen.el("folder-path").textContent,"Nord");
  assert.equal(localStorage.length,0);
  assert.deepEqual(reopen.calls,[]);
});

test("a refused upload for low disk space clears the pending marker and never confirms", async () => {
  const {start,el,api} = setup();
  api.put = async () => { throw new Problem("storage_low"); };
  await start();
  el("phases").firstElementChild.click();
  await next();
  assert.match(el("notice").textContent, /ledig plass/);
  assert.equal(el("receipt").hidden, true);
  assert.equal(el("check").hidden, true);
  assert.equal(localStorage.length, 0);
});

test("unconfirmed request cannot silently repeat", async () => {
  const { start,el,api,calls } = setup("P22-1087",crypto.randomUUID());
  api.status = async () => { throw new Problem("not_found"); };
  await start();
  assert.deepEqual(calls,[]);
  assert.equal(el("details").hidden,true);
  el("retry").click(); await next();
  assert.deepEqual(calls,["P22_1087"]);
});

test("duplicate explains original location and clears recovery ID", async () => {
  const { start,el,api } = setup();
  api.put = async id => ({ ...saved(id), state: "duplicate", path: "previous.eml" });
  await start(); el("phases").firstElementChild.click(); await next();
  assert.equal(el("saved").textContent,"Allerede arkivert");
  assert.equal(el("path").textContent,"previous.eml");
  assert.equal(localStorage.length,0);
});

test("two windows use separate IDs and cannot erase another actor's entries", () => {
  setup();
  const left = new Pending(owner), right = new Pending(owner), bob = new Pending("B".repeat(64));
  const a = crypto.randomUUID(), b = crypto.randomUUID(), c = crypto.randomUUID();
  left.add(a); right.add(b); bob.add(c);
  assert.deepEqual(right.ids(),[a,b].sort());
  left.remove(a);
  assert.deepEqual(right.ids(),[b]);
  assert.deepEqual(bob.ids(),[c]);
  right.remove(b);
  assert.deepEqual(left.ids(),[]);
  assert.equal(localStorage.length,1);
});

test("two interrupted saves can be checked independently in one panel", async () => {
  const [one,two] = [crypto.randomUUID(),crypto.randomUUID()].sort();
  const {el,api,start} = setup("another mail",one);
  localStorage.setItem(marker(two),"1");
  let transferring = true;
  api.status = async id => {
    if (id === one && transferring) throw new Problem("receiving");
    return saved(id);
  };
  await start();
  assert.equal(el("check").hidden,false);
  assert.equal(el("retry").hidden,true);
  assert.equal(el("operation").textContent,one);
  assert.match(el("notice").textContent,/mottar/);
  el("operation-list").firstElementChild.click(); await next();
  assert.equal(el("operation").textContent,two);
  assert.equal(localStorage.length,1);
  assert.equal(localStorage.key(0),marker(one));
  transferring = false;
  el("operation-list").firstElementChild.click(); await next();
  assert.equal(el("operation").textContent,one);
  assert.equal(localStorage.length,0);
});

test("a failed upload requires an explicit new attempt", async () => {
  const {el,api,start,calls} = setup("P22 1087",crypto.randomUUID());
  api.status = async () => { throw new Problem("failed"); };
  await start();
  assert.match(el("notice").textContent,/avbrutt/);
  assert.equal(el("retry").hidden,false);
  assert.equal(el("check").hidden,true);
  assert.deepEqual(calls,[]);
  el("retry").click(); await next();
  assert.deepEqual(calls,["P22_1087"]);
  assert.equal(localStorage.length,0);
});

test("legacy marker cannot be claimed by an unrelated account", async () => {
  const { api,start,el } = setup();
  const id = crypto.randomUUID();
  localStorage.setItem("arkiver.pending.v1",id);
  api.status = async () => { throw new Problem("not_found"); };
  await start();
  assert.equal(localStorage.getItem("arkiver.pending.v1"),id);
  assert.equal(el("operation").textContent,"");
  assert.equal(el("outstanding").hidden,true);
  await new Pending("B".repeat(64)).migrate({status: async () => saved(id)});
  assert.equal(localStorage.getItem("arkiver.pending.v1"),null);
  assert.deepEqual(new Pending("B".repeat(64)).ids(),[id]);
  assert.deepEqual(new Pending(owner).ids(),[]);
});

test("copy the original UNC folder on duplicate and the UUID alone", async () => {
  const { start,el,api } = setup();
  const writes = [];
  Object.defineProperty(document.defaultView.navigator,"clipboard",{value:{writeText: async text => writes.push(text)}});
  const folder = "\\\\server\\prosjekt\\P22_1087 Nord\\1-Salsfase";
  api.put = async id => ({...saved(id), state:"duplicate", folderPath:folder, isNetworkPath:true });
  await start(); el("phases").lastElementChild.click(); await next();
  assert.match(el("phase-name").textContent,/1-Salsfase/);
  assert.match(el("folder-label").textContent,/nettverket/);
  el("copy-path").click(); await next();
  el("copy-id").click(); await next();
  assert.deepEqual(writes,[folder,el("operation").textContent]);
  assert.match(writes[1],/^[a-f0-9-]{36}$/);
});

test("relative paths are labelled and can be selected when clipboard is blocked", async () => {
  const {start,el} = setup();
  await start(); el("phases").firstElementChild.click(); await next();
  assert.match(el("folder-label").textContent,/Relativ/);
  el("copy-path").click(); await next();
  const fallback = el("copy-fallback");
  assert.equal(fallback.hidden,false);
  assert.equal(fallback.value,"Nord");
  assert.equal(fallback.selectionEnd,4);
});

test("a mismatched receipt cannot dismiss the original operation", async () => {
  const id = crypto.randomUUID();
  const {start,el,api} = setup("P22 1087",id);
  api.status = async () => saved(crypto.randomUUID());
  await start();
  assert.equal(el("receipt").hidden,true);
  assert.equal(el("operation").textContent,id);
  assert.equal(localStorage.getItem(marker(id)),"1");
});

test("a changed account cannot inspect or remove the first account's pending saves", async () => {
  const first = crypto.randomUUID(), second = crypto.randomUUID();
  const {start,el,api} = setup("P22 1087",first);
  localStorage.setItem(marker(second),"1");
  api.status = async () => { throw new Problem("account_changed"); };
  await start();
  assert.equal(el("reload").hidden,false);
  assert.equal(el("operation").textContent,"");
  assert.equal(el("operation-list").children.length,0);
  assert.equal(el("outstanding").hidden,true);
  assert.deepEqual(new Pending(owner).ids(),[first,second].sort());
});

test("a blocked storage API still lets the open panel verify a lost reply", async () => {
  const {start,el,api} = setup();
  Object.defineProperty(globalThis,"localStorage",{
    configurable:true, get() { throw new Error("blocked"); }
  });
  let attempted;
  api.put = async id => { attempted = id; throw new Problem("offline"); };
  await start();
  el("phases").firstElementChild.click(); await next();
  assert.equal(el("operation").textContent,attempted);
  assert.equal(el("check").hidden,false);
  el("check").click(); await next();
  assert.equal(el("receipt").hidden,false);
  assert.equal(el("operation").textContent,attempted);
  assert.equal(el("check").hidden,true);
});

function typeQuery(el, query) {
  const field = el("number");
  field.value = query;
  field.dispatchEvent(new document.defaultView.Event("input"));
  el("find").click();
}

test("recent projects and a single name hit still require choosing a project, then a phase", async () => {
  const {start,api,el,calls} = setup("Ingen prosjektnummer");
  const recent = project("P22_1087");
  api.recent = async () => ({items:[recent]});
  api.search = async text => {
    assert.equal(text,"Fjord");
    return {items:[{code:"P24_0150", name:"P24_0150 Fjordtunet"}]};
  };
  await start();
  assert.match(el("suggestions-title").textContent,/Sist brukte/);
  assert.match(el("matches").textContent,/Nord/);
  assert.equal(el("phases").childElementCount,0);
  typeQuery(el," Fjord ");
  await next();
  assert.match(el("matches").textContent,/Fjordtunet/);
  assert.equal(el("matches").children.length,1);
  assert.equal(el("phases").childElementCount,0);
  assert.deepEqual(calls,[]);
  el("matches").firstElementChild.click(); await next();
  assert.equal(el("suggestions").hidden,true);
  assert.equal(el("number").value,"P24_0150");
  assert.deepEqual(calls,["P24_0150"]);
  assert.equal(localStorage.length,0);
  el("phases").lastElementChild.click(); await next();
  assert.deepEqual(calls.at(-1),["P24_0150","design",65,66,67]);
});

test("recent projects do not preserve an old phase and access is resolved again before export", async () => {
  const {start,api,el,calls} = setup();
  api.recent = async () => ({items:[project("P24_0150")]});
  await start();
  const old = el("phases").firstElementChild;
  el("recent").click(); await next();
  assert.equal(el("phases").children.length,0);
  old.click(); await next();
  assert.deepEqual(calls,["P22_1087"]);
  api.resolve = async () => { throw new Problem("not_found"); };
  el("matches").firstElementChild.click(); await next();
  assert.equal(el("selection").hidden,true);
  assert.equal(el("matches").textContent,"");
  assert.equal(el("project").textContent,"");
  assert.match(el("notice").textContent,/tilgangen/);
  assert.deepEqual(calls,["P22_1087"]);
});

test("partial code hits are text, too-short terms stay local and empty hits clear old choices", async () => {
  const {start,api,el} = setup();
  let sent = [];
  api.search = async text => {
    sent.push(text);
    return text === "108" ? {items:[{code:"P22_1087",name:"P22_1087 <svg>"}],hasMore:true} : {items:[]};
  };
  await start();
  typeQuery(el,"1"); await next();
  assert.equal(sent.length,0);
  assert.match(el("notice").textContent,/minst to/);
  typeQuery(el,"108"); await next();
  assert.deepEqual(sent,["108"]);
  assert.equal(el("matches").querySelector("svg"),null);
  assert.match(el("matches").textContent,/<svg>/);
  assert.equal(el("refine").hidden,false);
  typeQuery(el,"missing"); await next();
  assert.equal(el("matches").children.length,0);
  assert.match(el("notice").textContent,/Ingen tilgjengelige/);
});

test("slow recents and search neither replace newer typing nor follow a different item", async () => {
  const {start,api,el,change,mail} = setup("Uten nummer");
  let recent, search;
  api.recent = () => new Promise(done => { recent = done; });
  api.search = () => new Promise(done => { search = done; });
  const first = start(); await next();
  typeQuery(el,"Fjord"); await next();
  recent({items:[project("P22_1087")]}); await first;
  assert.equal(el("suggestions").hidden,true);
  mail.id = "two"; mail.subject = "P24 0150"; change(); await next();
  search({items:[project("P22_1087")]}); await next();
  assert.equal(el("suggestions").hidden,true);
  assert.equal(el("project").textContent,"P24_0150 Nord");
  assert.equal(el("number").value,"P24_0150");
});

test("switch while uploading isolates the old receipt and restores the current message", async () => {
  const {start,api,el,change,mail} = setup();
  let upload, oldId;
  api.put = (id) => new Promise(done => { oldId = id; upload = done; });
  await start();
  el("phases").firstElementChild.click(); await next();
  mail.id="two"; mail.subject="P24_0150"; change();
  assert.equal(el("phases").childElementCount,0);
  assert.equal(el("subject").textContent,"");
  upload(saved(oldId)); await next();
  assert.equal(el("receipt").hidden,true);
  assert.equal(el("project").textContent,"P24_0150 Nord");
  assert.equal(el("outstanding").hidden,false);
  el("operation-list").firstElementChild.click(); await next();
  assert.equal(el("operation").textContent,oldId);
  assert.match(el("saved").textContent,/Forrige/);
  assert.equal(localStorage.length,0);
  el("another").click(); await next();
  assert.equal(el("project").textContent,"P24_0150 Nord");
});

test("ten consecutive items never share a phase, even when the previous button is clicked again", async () => {
  const {start,api,el,change,mail,mailbox} = setup("P25_0000");
  const received = [];
  mailbox.export = async id => btoa(id);
  api.put = async (id,code,phase,bytes) => {
    received.push([code,phase,new TextDecoder().decode(bytes)]);
    return saved(id);
  };
  let old;
  for (let i=0; i<10; i++) {
    const code = "P25_000" + i;
    mail.id = "M-" + i;
    mail.subject = code + " Leveranse";
    if(i === 0) await start(); else { change(); await next(); }
    assert.equal(el("receipt").hidden,true);
    assert.equal(el("operation").textContent,"");
    assert.equal(el("project").textContent,code+" Nord");
    if (old) old.click();
    await next();
    assert.equal(received.length,i);
    old = el("phases").children[i%2];
    old.click(); await next();
    assert.deepEqual(received[i],[code,i%2 ? "design" : "sales",mail.id]);
    assert.equal(received.length,i+1);
  }
});
