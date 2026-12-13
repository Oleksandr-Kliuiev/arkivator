import { test } from "node:test";
import { setImmediate as next } from "node:timers/promises";
import assert from "node:assert/strict";
import { JSDOM } from "jsdom";
import { html, script } from "./office-bundle.mjs";

function launch(supported = true, eventStatus = "ok") {
  const dom = new JSDOM(html,{url:"https://arkiver.example.invalid",runScripts:"outside-only"});
  const {window:w} = dom;
  const calls = [];
  const item = { itemId:"example", subject:"P22 1087", from:{displayName:"Sender"},
    getAsFileAsync(fn) { calls.push("read"); fn({status:"ok",value:"AAEC/w=="}); } };
  const mailbox = { item, userProfile: { emailAddress:"test@example.invalid" },
    addHandlerAsync(event, hook, done) { assert.equal(event,"change"); this.change = hook; done({status:eventStatus}); } };
  w.Office = {
    context:{ mailbox, requirements:{ isSetSupported: (feature,version) => supported &&
      ((feature === "Mailbox" && version === "1.14") || (feature === "NestedAppAuth" && version === "1.1")) } },
    onReady:() => Promise.resolve(), EventType:{ItemChanged:"change"}, AsyncResultStatus:{Succeeded:"ok"}
  };
  w.identity = async config => {
    calls.push(config.auth.clientId);
    return { async acquireTokenSilent(req) {
      calls.push(req.scopes[0]); return {tenantId:"org",accessToken:"fixture"};
    } };
  };
  w.fetch = async (url,options) => {
    const ok = data => ({ok:true,status:200,json:async()=>data});
    calls.push(url);
    if (url === "/api/config") return ok({tenantId:"org",clientId:"client",apiId:"api",maxBytes:50});
    if (options.headers.Authorization !== "Bearer fixture") throw new Error("missing auth");
    if (url === "/api/session") return ok({owner:"A".repeat(64)});
    if (options.headers["X-Arkiver-Owner"] !== "A".repeat(64)) throw new Error("missing account binding");
    if (url === "/api/projects/recent") return ok({items:[],hasMore:false});
    if (url === "/api/projects/search") return ok({items:[{code:"P22_1087",name:"P22_1087 Test"}],hasMore:false});
    if (url === "/api/projects/resolve") return ok({
      name:"P22_1087 Test",code:"P22_1087",phases:[{id:"design",name:"2-Prosjekteringsfase"}]
    });
    if (options.method === "PUT") {
      calls.push([options.headers["X-Phase"],options.headers["Content-Type"],...options.body]);
      return ok({id:url.split("/").pop(),state:"ready",path:"Test/mail.eml",folderPath:"Test",phaseName:"2-Prosjekteringsfase",isNetworkPath:false});
    }
    throw new Error("unexpected endpoint");
  };
  w.eval(script);
  return { calls, w, mailbox, element: id => w.document.getElementById(id) };
}

test("production adapter uses only the open message and a custom API token", async () => {
  const { calls, element, w } = launch();
  await next();
  assert.deepEqual(calls,["/api/config","client","api://api/Archive.Write","/api/session","api://api/Archive.Write","/api/projects/resolve"]);
  element("phases").firstElementChild.click(); await next();
  assert.deepEqual(calls.slice(-1)[0],["design","message/rfc822",0,1,2,255]);
  assert.equal(calls.filter(x => x==="read").length,1);
  assert.equal(element("saved").textContent,"E-posten er arkivert");
  assert.equal(element("samples"),null);
  w.close();
});

test("unsupported Office runtime fails before the first request", async () => {
  const { calls, element, w } = launch(false);
  await next();
  assert.deepEqual(calls,[]);
  assert.match(element("notice").textContent,/støtter ikke/);
  w.close();
});

test("switch in Office callback never posts the previous item", async () => {
  const { calls, mailbox, element, w } = launch();
  await next();
  mailbox.item.getAsFileAsync = fn => {
    mailbox.item = { ...mailbox.item, itemId:"different" };
    fn({status:"ok",value:"AAEC/w=="});
  };
  element("phases").firstElementChild.click(); await next();
  assert.equal(calls.some(x => String(x).startsWith("/api/archives/")),false);
  assert.match(element("notice").textContent,/byttet/);
  w.close();
});

test("a pinned Outlook pane clears a null item and becomes usable on the next selection", async () => {
  const {calls,mailbox,element,w} = launch();
  await next();
  const original = mailbox.item;
  mailbox.item = null;
  mailbox.change(); await next();
  assert.equal(element("details").hidden,true);
  assert.equal(element("reload").hidden,true);
  assert.equal(element("subject").textContent,"");
  assert.equal(element("phases").children.length,0);
  assert.match(element("notice").textContent,/Velg en e-post/);
  mailbox.item = {...original, itemId:"other", subject:"Uten nummer"};
  mailbox.change(); await next();
  assert.equal(element("details").hidden,false);
  assert.equal(element("subject").textContent,"Uten nummer");
  assert.equal(calls.at(-1),"/api/projects/recent");
  element("number").value="Fjord";
  element("find").click(); await next();
  assert.equal(calls.at(-1),"/api/projects/search");
  assert.equal(element("matches").childElementCount,1);
  assert.equal(calls.includes("read"),false);
  w.close();
});

test("a failed Outlook ItemChanged subscription prevents use of stale project buttons", async () => {
  const {calls,element,w} = launch(true,"failed");
  await next();
  assert.equal(element("details").hidden,true);
  assert.equal(element("reload").hidden,false);
  assert.match(element("notice").textContent,/valget i Outlook/);
  assert.equal(calls.includes("/api/projects/resolve"),false);
  assert.equal(calls.includes("read"),false);
  w.close();
});
