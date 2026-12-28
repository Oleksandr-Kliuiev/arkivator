import { readFile } from "node:fs/promises";
import { JSDOM } from "jsdom";
import { build } from "esbuild";

const html = await readFile("src/index.html", "utf8");
const compiled = await build({
  stdin: { contents: 'export * from "./src/api.ts"; export * from "./src/panel.ts"; export * from "./src/pending.ts";', resolveDir: process.cwd() },
  write: false, bundle: true, format: "esm", platform: "node"
});
const { candidates, decode, Problem, mount, Pending, client, uploadTimeout, slowUpload } = await import("data:text/javascript;base64," +
  Buffer.from(compiled.outputFiles[0].contents).toString("base64"));

const project = code => ({ code, name: code + " Nord", phases: [
  { id: "sales", name: "1-Salsfase" }, { id: "design", name: "2-Prosjekteringsfase" }
] });
const owner = "A".repeat(64);
const marker = id => "arkiver.pending.v2." + owner + "." + id;
const saved = id => ({ id, path: "Nord/mail.eml", state: "ready", folderPath: "Nord", phaseName: "1-Salsfase", isNetworkPath: false });
function setup(subject = "SV: P22 1087", storage = "") {
  const dom = new JSDOM(html, { url: "https://ui.invalid/" });
  globalThis.document = dom.window.document;
  Object.defineProperty(globalThis, "localStorage", { value: dom.window.localStorage, configurable: true });
  if (storage) localStorage.setItem(marker(storage), "1");
  const el = id => document.getElementById(id);
  const mail = { id: "one", subject, sender: "Test" };
  const calls = [];
  let handler;
  const mailbox = {
    current: () => mail,
    async export() { calls.push("export"); return "QUJD"; },
    onChange(fn) { handler = fn; }
  };
  const api = {
    async session() { return owner; },
    canMove() { return false; },
    phases() { return [{ id: "sales", name: "1-Salsfase" }, { id: "design", name: "2-Prosjekteringsfase" }]; },
    async resolve(code) { calls.push(code); return project(code); },
    async recent() { return {items:[],hasMore:false}; },
    async search() { return {items:[],hasMore:false}; },
    async put(id, code, phase, data) {
      calls.push([code, phase, ...data]);
      return saved(id);
    },
    async history() { return {items:[],next:null}; },
    async status(id) { return saved(id); },
    async login() {}
  };
  return { el, api, calls, mail, mailbox, change: () => handler(), start: (max = 1024) => mount(mailbox,api,max) };
}

export { candidates, decode, Problem, Pending, client, uploadTimeout, slowUpload, project, owner, marker, saved, setup };
