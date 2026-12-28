// The production panel and the real MSAL library in a real browser, against the archive
// service on loopback. Only Outlook is simulated: Office.js and its sign-in bridge.
// No account, tenant or mailbox is involved, and no address outside this computer is used.
import assert from "node:assert/strict";
import { createServer, request } from "node:http";
import { once } from "node:events";
import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { chromium } from "playwright-core";
import { root, temporaryRun, withService } from "./loopback.mjs";

// Optional: --shots <folder> keeps a picture of every state for a look by eye.
const shots = process.argv[2] === "--shots" ? process.argv[3] : null;
const channel = process.env.ARKIVER_BROWSER ?? (process.platform === "win32" ? "msedge" : "chrome");
let browser;
try { browser = await chromium.launch({ channel }); }
catch (e) {
  if (process.env.CI) throw e;
  console.log(`SKIPPED: ${channel} is not installed. The panel was not checked in a real browser.`);
  process.exit(0);
}

// The demo host serves the demo page. Put the production page in front of the same service,
// check the token there and exchange it for the demo host's own credentials.
async function front(service) {
  const files = join(root, "server/wwwroot");
  const seen = { tokens: new Set(), refuse: false, slow: 0, policies: new Set() };
  const server = createServer(async (incoming, outgoing) => {
    const [page, type] = { "/": ["index.html", "text/html"], "/help.html": ["help.html", "text/html"],
      "/app.js": ["app.js", "text/javascript"], "/panel.css": ["panel.css", "text/css"],
      "/spoiled.css": [null, "text/css"], "/icon-32.png": ["icon-32.png", "image/png"], "/icon-64.png": ["icon-64.png", "image/png"] }[incoming.url] ?? [];
    const headers = { ...incoming.headers, host: new URL(service).host };
    if (headers.origin) headers.origin = service;
    if (incoming.url.startsWith("/api/") && incoming.url !== "/api/config") {
      seen.tokens.add(headers.authorization);
      if (seen.refuse) {
        incoming.resume();
        outgoing.writeHead(401).end();
        return;
      }
      headers.authorization = "Fixture local-only";
    }
    const upstream = request(service + (type ? "/" : incoming.url), { method: incoming.method, headers }, async answer => {
      const reply = { ...answer.headers };
      if (type) {
        // Run under the full policy, as with EnforceContentPolicy.
        reply["content-security-policy"] = reply["content-security-policy-report-only"];
        delete reply["content-security-policy-report-only"];
        seen.policies.add(reply["content-security-policy"]);
        const body = page ? await readFile(join(files, page)) : Buffer.from(
          "#sender{color:#aaa!important;font-size:9px!important}#number{border-color:#ddd!important}header a{width:20px!important}");
        reply["content-length"] = body.length;
        reply["content-type"] = type;
        delete reply["transfer-encoding"];
        answer.resume();
        outgoing.writeHead(answer.statusCode, reply).end(body);
      } else {
        outgoing.writeHead(answer.statusCode, reply);
        answer.pipe(outgoing);
      }
    });
    upstream.on("error", () => outgoing.destroy());
    if (seen.slow && incoming.method === "PUT") {
      for await (const chunk of incoming) { upstream.write(chunk); await delay(seen.slow); }
      upstream.end();
    } else incoming.pipe(upstream);
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  return { origin: "http://127.0.0.1:" + server.address().port, seen, stop: () => { server.closeAllConnections(); server.close(); } };
}

// Runs in the page before any script. `plan` holds the answers of the sign-in bridge.
function outlook({ config, plan, mails, background }) {
  const asked = window.asked = [];
  const listeners = [];
  const encode = value => btoa(JSON.stringify(value)).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");
  const now = Math.floor(Date.now() / 1000);
  const person = "secret.person@example.invalid";
  const idToken = [{ alg: "none" }, { tid: config.tenantId, oid: "1e61fdf0-63ce-47af-8502-d83f53daf5a5", sub: "x",
    aud: config.clientId, iss: "https://login.microsoftonline.com/" + config.tenantId + "/v2.0", iat: now, exp: now + 3600,
    preferred_username: person }].map(encode).join(".") + ".x";
  window.nestedAppAuthBridge = {
    addEventListener(_, listener) { listeners.push(listener); },
    removeEventListener() {},
    postMessage(text) {
      const message = JSON.parse(text);
      asked.push(message);
      const step = message.method === "GetInitContext" ? "init" : plan.shift() ?? "token";
      const answer = { messageType: "NestedAppAuthResponse", requestId: message.requestId, success: true };
      if (step === "init") answer.initContext = { sdkName: "test", sdkVersion: "1", capabilities: {} };
      else if (step === "token") Object.assign(answer, {
        token: { access_token: "from-the-bridge", id_token: idToken, expires_in: 3600, scope: message.tokenParams.scope,
          authority: "https://login.microsoftonline.com/" + config.tenantId },
        account: { homeAccountId: "x." + config.tenantId, environment: "login.microsoftonline.com", tenantId: config.tenantId,
          username: person, localAccountId: "x" }
      });
      else Object.assign(answer, { success: false, error: step });
      setTimeout(() => listeners.forEach(listener => listener(JSON.stringify(answer))), 5);
    }
  };
  const handlers = {};
  const mailbox = {
    userProfile: { emailAddress: person },
    addHandlerAsync(type, handler, done) { handlers[type] = handler; done({ status: "succeeded" }); }
  };
  window.show = index => {
    const { subject, body } = mails[index];
    mailbox.item = {
      itemId: "item" + index, subject, from: { displayName: "Kari Nilsen" },
      getAsFileAsync(done) {
        const text = `Message-ID: <browser-${index}@example.invalid>\r\nFrom: Kari <kari@example.invalid>\r\n` +
          `Date: Tue, 24 Nov 2026 07:18:00 +0000\r\nSubject: ${subject}\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n\r\n` +
          "Prove\r\n".repeat(body);
        done({ status: "succeeded", value: btoa(text) });
      }
    };
    handlers.change?.();
  };
  window.setTheme = colour => handlers.theme({ officeTheme: { bodyBackgroundColor: colour } });
  window.show(0);
  window.Office = {
    onReady: async () => {}, AsyncResultStatus: { Succeeded: "succeeded" },
    EventType: { ItemChanged: "change", OfficeThemeChanged: "theme" },
    context: { mailbox, officeTheme: background ? { bodyBackgroundColor: background } : undefined,
      requirements: { isSetSupported: () => true } }
  };
}

const mails = [
  { subject: "SV: P22 1087 Leveranse av limtre", body: 3 }, { subject: "P22_1087 Tegningspakke", body: 900000 },
  { subject: "P22_1087 og P24 0150 Samordning", body: 1 }, { subject: "Uten nummer", body: 1 }
];

// Every visible text against the ground it is drawn on, control edges, sizes and overflow.
function measure() {
  const parse = colour => (colour.match(/[\d.]+/g) ?? []).map(Number);
  const light = ([r, g, b]) => [r, g, b].map(v => (v /= 255) <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4)
    .reduce((sum, v, i) => sum + v * [0.2126, 0.7152, 0.0722][i], 0);
  const ratio = (a, b) => { const [x, y] = [light(a), light(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
  const ground = node => {
    for (let at = node; at; at = at.parentElement) {
      const colour = parse(getComputedStyle(at).backgroundColor);
      if (colour.length === 3 || colour[3] === 1) return colour;
    }
    return [255, 255, 255];
  };
  const faults = [];
  for (const node of document.querySelectorAll("body *")) {
    if (!node.checkVisibility({ visibilityProperty: true }) || node.closest("svg, option") || node.matches(":disabled")) continue;
    const style = getComputedStyle(node);
    const name = node.id || node.className || node.tagName;
    if ([...node.childNodes].some(child => child.nodeType === 3 && child.textContent.trim())) {
      const value = ratio(parse(style.color), ground(node));
      if (value < 4.5) faults.push(`text ${value.toFixed(2)} ${name}`);
      if (parseFloat(style.fontSize) < 12) faults.push(`size ${style.fontSize} ${name}`);
    }
    if (node.matches("input, select") && style.borderTopWidth !== "0px") {
      const value = ratio(parse(style.borderTopColor), ground(node.parentElement));
      if (value < 3) faults.push(`edge ${value.toFixed(2)} ${name}`);
    }
    if (node.matches("button, input, select, a")) {
      const box = node.getBoundingClientRect();
      if (box.width < 24 || box.height < 24) faults.push(`target ${Math.round(box.width)}x${Math.round(box.height)} ${name}`);
    }
  }
  if (document.documentElement.scrollWidth > innerWidth) faults.push(`scrolls sideways ${document.documentElement.scrollWidth}`);
  return faults;
}

async function exercise(_, service) {
  const { origin, seen, stop } = await front(service);
  const config = await (await fetch(service + "/api/config")).json();
  const problems = [];
  async function open(plan, { background, width = 350 } = {}) {
    const context = await browser.newContext({ viewport: { width, height: 720 }, colorScheme: "light", locale: "nb-NO" });
    await context.route(url => url.origin !== origin, route => route.request().url().endsWith("/office.js")
      ? route.fulfill({ contentType: "text/javascript", body: "" }) : (problems.push("outside: " + route.request().url()), route.abort()));
    const page = await context.newPage();
    page.on("pageerror", error => problems.push("page: " + error.message));
    page.on("console", message => { if (/Content Security Policy|Refused to/.test(message.text())) problems.push(message.text()); });
    await page.addInitScript(outlook, { config, plan, mails, background });
    await page.goto(origin + "/");
    return page;
  }
  let pictures = 0;
  async function clean(page, note) {
    assert.deepEqual(await page.evaluate(measure), [], note);
    if (shots) await page.screenshot({ path: join(shots, `${String(++pictures).padStart(2, "0")} ${note}.png`), fullPage: true });
  }
  const text = (page, id) => page.locator("#" + id).innerText();
  const settled = async (page, id) => { await page.locator("#" + id).waitFor(); return page; };

  // First use: the background request needs the employee, then the mail is archived.
  const interaction = { status: "USER_INTERACTION_REQUIRED", code: "interaction_required", description: "AADSTS65001: consent" };
  let page = await settled(await open([interaction]), "signin");
  assert.equal(await text(page, "notice"), "Logg inn med jobbkontoen din for å fortsette.");
  await page.click("#signin");
  await page.locator("#phases button").first().waitFor();
  assert.deepEqual(await page.locator("#phases button").allInnerTexts(), ["1-Salsfase", "2-Prosjekteringsfase", "3-Prosjektinnkjøp"]);
  await clean(page, "phases");
  // The measuring itself must notice a faint text, a faint edge and a small target.
  const spoiled = await page.addStyleTag({ url: origin + "/spoiled.css" });
  assert.deepEqual((await page.evaluate(measure)).map(fault => fault.split(" ")[0]).sort(), ["edge", "size", "target", "text"]);
  await spoiled.evaluate(node => node.remove());
  await page.locator("#phases button").nth(1).click();
  await settled(page, "receipt");
  assert.equal(await text(page, "saved"), "E-posten er arkivert");
  const asked = await page.evaluate(() => window.asked.map(({ method, tokenParams }) => [method, tokenParams?.clientId, tokenParams?.scope]));
  assert.deepEqual(asked.map(a => a[0]), ["GetInitContext", "GetToken", "GetTokenPopup"]);
  for (const [, id, scope] of asked.slice(1)) {
    assert.equal(id, config.clientId);
    assert.ok(scope.split(" ").includes(`api://${config.apiId}/Archive.Write`), scope);
  }
  assert.deepEqual([...seen.tokens], ["Bearer from-the-bridge"]);
  assert.deepEqual(await page.evaluate(() => [Object.keys(localStorage), Object.keys(sessionStorage)].flat()
    .filter(key => /token|bridge|secret/i.test(key + localStorage.getItem(key)))), []);
  console.log("OK: real MSAL signs in through the Outlook bridge, keeps the token in memory, and one mail is archived.");

  // A large message shows how much has left, and ends in the same confirmed receipt.
  seen.slow = 12;
  await page.evaluate(() => window.show(1));
  await page.locator("#phases button").first().click();
  await settled(page, "transfer");
  assert.ok(await page.locator("#transfer-text").evaluate(node => node.getBoundingClientRect().bottom <= innerHeight), "progress is out of view");
  const steps = new Set();
  let looked = false;
  while (await page.locator("#transfer").isVisible()) {
    steps.add(await page.locator("#transfer-bar").evaluate(bar => bar.value));
    if (steps.size === 3 && !looked) { looked = true; await clean(page, "upload"); }
    await delay(25);
  }
  seen.slow = 0;
  assert.equal(await text(page, "saved"), "E-posten er arkivert");
  const values = [...steps];
  assert.ok(values.length >= 3 && values.every((v, i) => !i || v > values[i - 1]), "progress " + values.join(" "));
  console.log(`OK: a 6 MB upload reported ${values.length} rising steps before the receipt.`);

  // The history offers the phases of this service, in both themes and at the narrowest width.
  await Promise.all([["#ffffff", 320], ["#1f1f1f", 320], ["#ffffff", 450], ["#1f1f1f", 450]].map(async ([background, width]) => {
    const pane = await settled(await open([], { background, width }), "phases");
    assert.equal(await pane.evaluate(() => document.documentElement.dataset.theme), background === "#ffffff" ? "light" : "dark");
    const note = `${background === "#ffffff" ? "light" : "dark"} ${width}`;
    await clean(pane, note);
    await pane.locator("#phases button").first().click();
    await settled(pane, "receipt");
    await pane.click("#report");
    await clean(pane, note + " receipt");
    await pane.click("#move-receipt");
    await settled(pane, "move-selection");
    await pane.selectOption("#move-to", { index: 1 });
    await clean(pane, note + " move");
    await pane.click("#move-close");
    await pane.click("#history-tab");
    await pane.locator("#history-items button").first().waitFor();
    assert.deepEqual(await pane.locator("#history-phase option").allInnerTexts(),
      ["Alle faser", "1-Salsfase", "2-Prosjekteringsfase", "3-Prosjektinnkjøp"]);
    await clean(pane, note + " history");
    for (const index of [2, 3]) {
      await pane.click("#archive-tab");
      await pane.evaluate(i => window.show(i), index);
      await pane.locator(index === 2 ? "#choices button" : "#matches button").first().waitFor();
      await clean(pane, note + " mail " + index);
    }
    await pane.context().close();
  }));
  page = await settled(await open([], { background: "#ffffff" }), "phases");
  await page.evaluate(() => window.setTheme("#262626"));
  assert.equal(await page.evaluate(() => document.documentElement.dataset.theme), "dark");
  console.log("OK: light and dark, 320 and 450 px: contrast, control edges, targets, text size and width in seven states.");

  // Each way a sign-in can stop has its own answer, and none names the account.
  const refused = { status: "PERSISTENT_ERROR", code: "invalid_client",
    description: "AADSTS700016: Application was not found in the directory for secret.person@example.invalid" };
  await Promise.all([
    [[interaction, { status: "USER_CANCEL" }], /avbrutt/],
    [[interaction, { status: "NO_NETWORK" }], /Får ikke kontakt med Microsoft/],
    [[interaction, refused], /Microsoft godtok ikke.*Kode: AADSTS700016$/],
    [[interaction, { status: "DISABLED" }], /Microsoft godtok ikke.*Kode: \w+$/]
  ].map(async ([plan, expected]) => {
    const pane = await settled(await open(plan), "signin");
    await pane.click("#signin");
    await pane.waitForFunction(() => !document.getElementById("notice").textContent.startsWith("Logg inn"));
    assert.match(await text(pane, "notice"), expected);
    assert.doesNotMatch(await pane.locator("body").innerText(), /secret|directory/);
    assert.ok(await pane.locator("#signin").isVisible());
    await clean(pane, "sign-in " + expected.source.slice(0, 20).replace(/\W+/g, " "));
    await pane.click("#signin"); // The next attempt succeeds without reloading the panel.
    await settled(pane, "phases");
    await pane.context().close();
  }));
  seen.refuse = true;
  page = await settled(await open([]), "signin");
  await page.click("#signin");
  await page.waitForFunction(() => document.getElementById("notice").textContent.startsWith("Du er logget inn"));
  seen.refuse = false;
  console.log("OK: cancelled, offline, refused by Entra with its code, and refused by the service are told apart.");

  assert.equal(seen.policies.size, 1);
  assert.match([...seen.policies][0], /^default-src 'none'/);
  assert.deepEqual(problems, []);
  console.log("OK: the panel runs under the full content policy and asks for nothing outside the service.");
  stop();
}

try { await temporaryRun(base => withService(base, exercise)); }
finally { await browser.close(); }
