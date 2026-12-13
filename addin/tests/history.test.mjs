import assert from "node:assert/strict";
import { test } from "node:test";
import { setImmediate as next } from "node:timers/promises";
import { saved, setup, Problem } from "./panelFixture.mjs";

function row() {
  return { id:crypto.randomUUID(), state:"ready", project:"P22_1087", projectName:"P22_1087 Nord",
    fileName:"avtale.eml",phase:"design",phaseName:"2-Prosjekteringsfase",archivedAt:"2026-12-12T16:05:00+01:00" };
}

test("history is fetched only on demand, filtered by project, Oslo date and phase, and paged",async () => {
  const {start,api,el,calls} = setup();
  const first = row(), queries = [];
  api.history = async q=>{
    queries.push({...q});
    return q.before ? {items:[{...row(),state:"duplicate"}],next:null} : {items:[first],next:first.id};
  };
  await start();
  assert.deepEqual(queries,[]);
  el("history-tab").click(); await next();
  assert.equal(el("archive-view").hidden,true);
  assert.match(el("history-items").textContent,/avtale\.eml/);
  el("history-project").value=" Nord ";
  el("history-date").value="2026-12-12";
  el("history-phase").value="design";
  el("history-search").click(); await next();
  const filter = {project:"Nord",phase:"design",date:"2026-12-12"};
  assert.deepEqual(queries.at(-1),filter);
  el("history-older").click(); await next();
  assert.deepEqual(queries.at(-1),{...filter,before:first.id});
  assert.match(el("history-items").textContent,/Allerede arkivert/);
  el("history-newer").click(); await next();
  assert.equal(queries.at(-1).before,undefined);
  el("history-reset").click(); await next();
  assert.deepEqual(queries.at(-1),{});
  assert.equal(el("history-project").value,"");
  assert.equal(localStorage.length,0);
  assert.deepEqual(calls,["P22_1087"]);
});

test("history opens only a reverified receipt, copies its own path and goes back",async () => {
  const {start,api,el} = setup();
  const item = row(), checked = [], copies = [];
  Object.defineProperty(document.defaultView.navigator,"clipboard",{value:{writeText:async text=>copies.push(text)}});
  api.history = async ()=>({items:[item],next:null});
  api.status = async id=>{ checked.push(id); return {...saved(id),state:"duplicate",folderPath:"Nord\\1-Salsfase"}; };
  await start(); el("history-tab").click(); await next();
  assert.deepEqual(checked,[]);
  el("history-items").firstElementChild.click(); await next();
  assert.deepEqual(checked,[item.id]);
  assert.equal(el("operation").textContent,item.id);
  assert.equal(el("receipt").hidden,false);
  el("copy-path").click(); el("copy-id").click(); await next();
  assert.deepEqual(copies,["Nord\\1-Salsfase",item.id]);
  el("another").click(); await next();
  assert.equal(el("history-view").hidden,false);
  assert.equal(el("operation").textContent,"");
  el("archive-tab").click(); await next();
  assert.equal(el("history-items").textContent,"");
  assert.equal(el("selection").hidden,false);
});

test("revoked access or changed EML clears old details and exposes no path", async () => {
  for(const reason of ["not_found","review","account_changed"]) {
    const {api,start,el} = setup();
    api.history = async ()=>({items:[row()],next:null});
    api.status = async ()=>{ throw new Problem(reason); };
    await start(); el("history-tab").click(); await next();
    el("history-items").firstElementChild.click(); await next();
    assert.equal(el("history-items").textContent,"");
    assert.equal(el("receipt").hidden,true);
    assert.equal(el("folder-path").textContent,"");
    if(reason==="account_changed") assert.equal(el("views").hidden,true);
    else assert.equal(el("history-retry").hidden,false);
  }
});

test("item changes cancel late history and receipt responses",async () => {
  for(const lookup of ["list","detail"]) {
    const {el,api,start,mail,change} = setup();
    const item = row();
    let done;
    api.history = async ()=>lookup==="list" ? new Promise(resolve=>{done=resolve;}) : {items:[item],next:null};
    api.status = async ()=>new Promise(resolve=>{done=resolve;});
    await start(); el("history-tab").click(); await next();
    if(lookup==="detail") {el("history-items").firstElementChild.click();await next();}
    mail.id="next";mail.subject="P24_0150";change();
    done(lookup==="list" ? {items:[item],next:null}:saved(item.id));await next();
    assert.equal(el("history-view").hidden,true);
    assert.equal(el("history-items").textContent,"");
    assert.equal(el("receipt").hidden,true);
    assert.equal(el("number").value,"P24_0150");
  }
});
