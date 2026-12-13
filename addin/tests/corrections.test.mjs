import assert from "node:assert/strict";
import { test } from "node:test";
import { setImmediate as next } from "node:timers/promises";
import { Pending, owner, Problem, saved, setup } from "./panelFixture.mjs";

const project = "P22_1087";
const revision = crypto.randomUUID();
const preview = operationId => ({
  operationId, project, projectName: project + " Nord", revision,
  current: { id: "sales", name: "1-Salsfase" }, targets: [{ id: "design", name: "2-Prosjekteringsfase" }]
});
const moved = (id, operationId) => ({ id, operationId, project, state:"moved", from:"sales", to:"design" });

async function operator() {
  const ui = setup();
  const moves = [];
  ui.api.canMove = () => true;
  ui.api.put = async id => ({ ...saved(id), canMove: true });
  ui.api.previewMove = async operationId => preview(operationId);
  ui.api.move = async (id, change, guard) => {
    guard();
    moves.push({ id, change });
    return moved(id, change.operationId);
  };
  await ui.start();
  return { ...ui, moves };
}
function select(el) {
  el("move-to").value = "design";
  el("move-to").dispatchEvent(new document.defaultView.Event("change"));
}
async function savedReceipt(el) {
  el("phases").firstElementChild.click();
  await next();
  el("move-receipt").click();
  await next();
  select(el);
}

test("report contains only the operation ID and the verified phase and never sends mail", async () => {
  const { start, el, api, calls, change } = setup("P22 1087 Confidential");
  api.put = async id => ({ ...saved(id), state:"duplicate", path:"secret.eml", folderPath:"private" });
  const writes = [];
  Object.defineProperty(document.defaultView.navigator,"clipboard",{value:{writeText: async value => writes.push(value)}});
  await start();
  el("phases").lastElementChild.click();
  await next();
  assert.equal(el("move-receipt").hidden,true);
  assert.equal(el("move-by-id").hidden,true);
  const expected = "Arkiver · Operasjons-ID " + el("operation").textContent + " · Registrert fase 1-Salsfase";
  el("report").click();
  assert.equal(el("report-view").hidden,false);
  assert.equal(el("report-text").textContent,expected);
  assert.deepEqual(writes,[]);
  el("copy-report").click();
  await next();
  assert.deepEqual(writes,[expected]);
  assert.deepEqual(calls,[project,"export"]);
  change();
  assert.equal(el("report-text").textContent,"");
  assert.equal(el("report-view").hidden,true);
});

test("moving requires selecting a different phase and explicit confirmation, double click is harmless", async () => {
  const { el, moves } = await operator();
  el("phases").firstElementChild.click();
  await next();
  const operationId = el("operation").textContent;
  el("move-receipt").click();
  await next();
  assert.equal(el("move-operation").value,operationId);
  assert.equal(el("move-to").value,"");
  assert.equal(el("move-confirm").disabled,true);
  select(el);
  assert.equal(el("move-summary").textContent,"1-Salsfase → 2-Prosjekteringsfase");
  el("move-close").click();
  assert.equal(moves.length,0);
  assert.equal(el("receipt").hidden,false);
  el("move-receipt").click();
  await next();
  select(el);
  el("move-confirm").click();
  el("move-confirm").click();
  await next();
  assert.equal(moves.length,1);
  assert.deepEqual(moves[0].change,{operationId,from:"sales",to:"design",revision});
  assert.match(el("move-status").textContent,/flyttet til 2-Prosjekteringsfase/);
  assert.equal(localStorage.length,0);
  el("move-close").click();
  assert.equal(el("receipt").hidden,true);
  assert.equal(el("path").textContent,"");
});

test("lookup from history accepts an exact ID only and invalidates the old choice on edit", async () => {
  const { el, api, moves } = await operator();
  const ids = [];
  api.previewMove = async id => { ids.push(id); return preview(id); };
  el("history-tab").click();
  await next();
  el("move-by-id").click();
  el("move-operation").value = "bad";
  el("move-preview").click();
  assert.equal(ids.length,0);
  const id = crypto.randomUUID();
  el("move-operation").value = id;
  el("move-preview").click();
  await next();
  assert.deepEqual(ids,[id]);
  select(el);
  assert.equal(el("move-verified").textContent,id);
  assert.equal(el("move-lookup").hidden,true);
  el("move-edit").click();
  assert.equal(el("move-verified").textContent,"");
  assert.equal(el("move-lookup").hidden,false);
  el("move-operation").value = crypto.randomUUID();
  el("move-operation").dispatchEvent(new document.defaultView.Event("input"));
  el("move-confirm").click();
  assert.equal(el("move-selection").hidden,true);
  assert.equal(moves.length,0);
  el("move-close").click();
  assert.equal(el("history-view").hidden,false);
});

test("an operator sees no move button on a receipt outside their assigned projects", async () => {
  const { start, el, api } = setup();
  api.canMove = () => true;
  await start();
  el("phases").firstElementChild.click();
  await next();
  assert.equal(el("move-by-id").hidden,false);
  assert.equal(el("move-receipt").hidden,true);
});

test("a lost reply is tracked per account and checked with GET without repeating a move", async () => {
  const { el, api } = await operator();
  let count = 0, key, operationId;
  api.move = async (id, request) => {
    count++; key = id; operationId = request.operationId; throw new Problem("offline");
  };
  api.moveStatus = async id => { assert.equal(id,key); return moved(id,operationId); };
  await savedReceipt(el);
  el("move-confirm").click();
  await next();
  assert.equal(el("move-check").hidden,false);
  assert.deepEqual(new Pending(owner).ids(),[]);
  assert.deepEqual(new Pending(owner,"move").ids(),[key]);
  assert.deepEqual(new Pending("B".repeat(64),"move").ids(),[]);
  assert.equal(localStorage.length,1);
  assert.equal(localStorage.getItem(localStorage.key(0)),"1");
  el("move-close").click();
  el("history-tab").click();
  await next();
  el("move-pending").firstElementChild.click();
  await next();
  assert.equal(count,1);
  assert.match(el("move-status").textContent,/er bekreftet/);
  assert.equal(localStorage.length,0);
  el("move-close").click();
  assert.equal(el("history-view").hidden,false);
  assert.equal(el("move-pending").childElementCount,0);
});

test("switching items cancels a move waiting for authentication", async () => {
  const { el, api, change } = await operator();
  let release, sent = false;
  api.move = async (id, request, guard) => {
    await new Promise(resolve => { release = resolve; });
    guard(); sent = true;
    return moved(id,request.operationId);
  };
  await savedReceipt(el);
  el("move-confirm").click();
  change();
  release();
  await next();
  assert.equal(sent,false);
  assert.equal(localStorage.length,0);
  assert.equal(el("correction-view").hidden,true);
  assert.equal(el("move-from").textContent,"");
});

for (const code of ["review", "aborted", "stale_move", "acl_mismatch", "account_changed"]) {
  test("never confirms a failed or ambiguous correction: " + code, async () => {
    const { el, api } = await operator();
    api.move = async (id, request) => {
      if (["review","aborted"].includes(code)) return {...moved(id,request.operationId),state:code};
      throw new Problem(code);
    };
    await savedReceipt(el);
    el("move-confirm").click();
    await next();
    assert.equal(localStorage.length,0);
    assert.doesNotMatch(el("move-status").textContent,/er flyttet/);
    assert.equal(el("move-confirm").hidden,true);
    if (code === "account_changed") {
      assert.equal(el("views").hidden,true);
      assert.equal(el("move-receipt").hidden,true);
      assert.equal(el("receipt").hidden,true);
    } else assert.equal(el("move-status").dataset.error,"true");
  });
}
