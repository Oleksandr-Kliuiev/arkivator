import assert from "node:assert/strict";
import { webcrypto } from "node:crypto";
import { setTimeout as delay } from "node:timers/promises";
import { JSDOM } from "jsdom";
import { html, script } from "./office-bundle.mjs";

const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
const sales = "1-Salsfase", design = "2-Prosjekteringsfase";

// Replace the Office runtime and token acquisition only. Use the real panel, HTTP client,
// duplicate checks, storage and server. Do not load external scripts from index.html.
function pane(local, origin, first, log, marker, restricted = false) {
  const { window: w } = new JSDOM(html, { url:origin, runScripts:"outside-only" });
  Object.defineProperty(w.crypto, "subtle", { value:webcrypto.subtle });
  Object.assign(w, { TextEncoder, TextDecoder, AbortController });
  const get = id => w.document.getElementById(id);
  let config, owner, fault, loseResponse = false;
  const mailbox = {
    userProfile: { emailAddress:"pilot@example.invalid" },
    addHandlerAsync(event, hook, done) {
      assert.equal(event, "change");
      this.change = hook;
      done({status:"ok"});
    }
  };

  function select(sample) {
    mailbox.item = {
      itemId:sample.id, subject:sample.subject, from:{displayName:"Pilot"},
      getAsFileAsync(callback) {
        log.exports.push(sample.id);
        callback({ status:"ok", value:sample.bytes.toString("base64") });
      }
    };
    mailbox.change?.();
  }
  w.Office = {
    onReady:async () => {}, AsyncResultStatus:{Succeeded:"ok"}, EventType:{ItemChanged:"change"},
    context:{mailbox, requirements:{isSetSupported:(name, version) =>
      ({Mailbox:"1.14", NestedAppAuth:"1.1"})[name] === version}}
  };
  w.identity = async ({auth}) => {
    assert.equal(auth.clientId, config.clientId);
    assert.equal(auth.authority, "https://login.microsoftonline.com/" + config.tenantId);
    return { async acquireTokenSilent(request) {
      assert.equal(request.scopes.join(","), "api://" + config.apiId + "/Archive.Write");
      return { tenantId:config.tenantId, accessToken:"local-test" };
    }};
  };
  w.fetch = async (url, options) => {
    try {
      const headers = new Headers(options.headers);
      if (url !== "/api/config") {
        assert.equal(headers.get("Authorization"), "Bearer local-test");
        if (url !== "/api/session") {
          assert.match(owner, /^[a-f0-9]{64}$/i);
          assert.equal(headers.get("X-Arkiver-Owner"), owner);
        }
        headers.set("Authorization", restricted ? "Fixture local-sales" : "Fixture local-only");
      }
      const body = ArrayBuffer.isView(options.body) ? Buffer.from(options.body) : options.body;
      const response = await local(url, {...options, headers, body});
      log.http.push({url, method:options.method ?? "GET", status:response.status});
      if (url === "/api/config") config = await response.clone().json();
      if (url === "/api/session") owner = (await response.clone().json()).owner;
      if (options.method === "PUT" && loseResponse) {
        loseResponse = false;
        assert.equal(response.ok, true);
        const saved = await response.json();
        assert.equal(saved.state, "ready");
        assert.equal(saved.id, url.split("/").at(-1));
        log.lost = saved.id;
        throw new TypeError("Simulated lost response");
      }
      return response;
    } catch (error) {
      if (error.message !== "Simulated lost response") fault = error;
      throw error;
    }
  };
  async function until(test, stage) {
    const end = Date.now() + 8000;
    while (!test()) {
      if (fault) throw fault;
      if (Date.now() > end) throw new Error("Panel timeout at " + stage + " · " + get("notice").textContent);
      await delay(5);
    }
    if (fault) throw fault;
  }
  const buttons = () => Array.from(get("phases").children);
  async function ready(sample) {
    await until(() => get("subject").textContent === sample.subject && !get("selection").hidden &&
      buttons().length > 0 && !buttons()[0].disabled, sample.id);
    assert.equal(get("project").textContent, "P22_1087 Fjordtunet");
    assert.equal(get("number").value, "P22_1087");
    if (restricted) assert.deepEqual(buttons().map(b => b.textContent.trim()), [sales]);
    else assert.equal(buttons().length, 3);
  }
  async function store(sample, phase, lost = false, reopen = false) {
    const before = log.exports.length, start = log.http.length;
    await ready(sample);
    assert.equal(log.exports.length, before);
    const button = buttons().find(b => b.textContent.trim() === phase);
    assert.ok(button);
    const clicked = performance.now();
    loseResponse = lost;
    button.click();
    if (lost) {
      await until(() => !get("check").hidden, "pending receipt");
      assert.equal(get("receipt").hidden, true);
      assert.equal(get("operation").textContent, log.lost);
      const key = "arkiver.pending.v2." + owner + "." + log.lost;
      assert.equal(w.localStorage.length, 1);
      assert.equal(w.localStorage.getItem(key), "1");
      if (reopen) return {key, sample, phase, lost, clicked, before, start};
      get("check").click();
    }
    return verifyReceipt({sample, phase, lost, clicked, before, start});
  }

  async function verifyReceipt({sample, phase, lost, clicked, before, start}) {
    await until(() => !get("receipt").hidden, "receipt " + sample.id);
    const elapsedMs = Math.round(performance.now() - clicked);
    const id = get("operation").textContent;
    assert.match(id, uuid);
    assert.equal(log.exports.length, before + 1);
    assert.equal(log.exports.at(-1), sample.id);
    assert.equal(w.localStorage.length, 0);
    const duplicate = !get("no-upload").hidden;
    assert.equal(get("saved").textContent, duplicate ? "Allerede arkivert" :
      lost ? "Forrige lagring bekreftet" : "E-posten er arkivert");
    assert.equal(get("phase-name").textContent, "Ligger i " + (duplicate ? sample.phase : phase));
    const url = "/api/archives/" + id;
    const calls = log.http.slice(start).filter(r => r.url.startsWith("/api/archives/"));
    const sequence = ["POST " + url + "/check"];
    if (!duplicate) sequence.push("PUT " + url);
    if (lost) {
      assert.equal(id, log.lost);
      sequence.push("GET " + url);
    }
    assert.deepEqual(calls.map(r => r.method + " " + r.url), sequence);
    return { id, duplicate, elapsedMs, fileName:get("path").textContent };
  }

  async function move(id, from, to, name) {
    assert.equal(get("move-receipt").hidden, false);
    get("move-receipt").click();
    await until(() => !get("move-selection").hidden, "move preview");
    assert.equal(get("move-verified").textContent, id);
    assert.equal(get("move-from").textContent, from);
    const choice = get("move-to");
    assert.equal(get("move-confirm").disabled, true);
    choice.value = to;
    choice.dispatchEvent(new w.Event("change"));
    assert.equal(get("move-summary").textContent, from + " → " + name);
    get("move-confirm").click();
    await until(() => get("move-status").textContent === "E-posten er flyttet til " + name + ".", "move");
    assert.equal(w.localStorage.length, 0);
    get("move-close").click();
  }
  async function roundTrip(id) {
    await move(id, sales, "design", design);
    get("history-tab").click();
    await until(() => get("history-items").children.length > 0, "history");
    const latest = get("history-items").firstElementChild;
    assert.equal(latest.querySelector(".history-phase").textContent, design);
    latest.click();
    await until(() => !get("receipt").hidden, "history receipt");
    assert.equal(get("operation").textContent, id);
    assert.equal(get("phase-name").textContent, "Ligger i " + design);
    await move(id, design, "sales", sales);
    await until(() => get("history-items").children.length > 0, "refreshed history");
    assert.equal(get("history-items").querySelector(".history-phase").textContent, sales);
  }

  if (marker) w.localStorage.setItem(marker, "1");
  select(first);
  w.eval(script);
  return { select, store, verifyReceipt, ready, roundTrip, close:() => w.close(), get };
}

export async function exercisePanel(local, origin, samples) {
  const log = { http:[], exports:[] };
  let main = pane(local, origin, samples[0], log);
  const results = [];
  try {
    for (const [i, sample] of samples.entries()) {
      if (i) main.select(sample);
      const reopen = sample.id === "T07";
      const lost = sample.id === "T04" || reopen;
      let receipt = await main.store(sample, sample.phase, lost, reopen);
      if (reopen) {
        main.close();
        // The same browser storage can be visible after an account switch. The other
        // account must not request this receipt. The owner can recover on a new item.
        const limited = pane(local, origin, samples[1], log, receipt.key, true);
        const offset = log.http.length;
        try {
          await limited.ready(samples[1]);
          assert.equal(limited.get("move-by-id").hidden, true);
          assert.equal(limited.get("receipt").hidden, true);
          assert.equal(log.http.slice(offset).some(call => call.url.includes(log.lost)), false);
        } finally { limited.close(); }
        main = pane(local, origin, samples[i + 1], log, receipt.key);
        receipt = await main.verifyReceipt(receipt);
      }
      assert.equal(receipt.duplicate, false);
      results.push({...receipt, sample, lost, reopen});
    }
    main.select(samples[0]);
    const duplicate = await main.store(samples[0], design);
    assert.equal(duplicate.duplicate, true);
    assert.equal(duplicate.fileName, results[0].fileName);
    await main.roundTrip(duplicate.id);
    results.push({...duplicate, sample:samples[0]});
  } finally { main.close(); }

  assert.equal(new Set(results.map(r => r.id)).size, 13);
  assert.equal(log.http.filter(r => r.method === "PUT").length, 12);
  assert.equal(log.exports.length, 13);
  return results;
}
