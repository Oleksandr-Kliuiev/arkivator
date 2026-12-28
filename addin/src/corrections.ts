import { Problem, signInStopped, type Client, type MovePreview, type MoveResult } from "./api";
import { Pending, uuid } from "./pending";

type Hooks = {
  changed(e: unknown): void;
  describe(e: unknown): string;
  reload(): void;
};
const messages: Record<string, string> = {
  stale_move: "Plasseringen er endret. Kontroller den på nytt før du velger en fase.",
  target_exists: "Det finnes allerede en fil med samme navn i mappen. Ingen fil ble erstattet.",
  acl_mismatch: "Mappene gir ulike filrettigheter. Kontakt IT før flytting.",
  not_found: "Sjekk operasjons-ID, mapper og flytterett for dette prosjektet.",
  forbidden: "Du har ikke flytterett for dette prosjektet.",
  invalid_move: "Kontroller operasjons-ID og fase."
};

export function corrections(root: Document, api: Client, hooks: Hooks) {
  const get = (id: string) => root.getElementById(id)!;
  const btn = (id: string) => get("move-" + id) as HTMLButtonElement;
  const view = get("correction-view"), workspace = get("workspace");
  const lookup = get("move-lookup") as HTMLFormElement;
  const operation = get("move-operation") as HTMLInputElement;
  const target = get("move-to") as HTMLSelectElement;
  const status = get("move-status");
  let pending: Pending | undefined;
  let revision = 0, refresh = false, busy = false;
  let preview: MovePreview | undefined;
  let moveId = "";
  let opener: HTMLElement | null = null;

  function note(text: string, error = false) {
    status.textContent = text;
    status.dataset.error = String(error);
  }

  function renderPending() {
    const list = get("move-pending");
    list.replaceChildren();
    for (const id of pending?.ids() ?? []) {
      const button = root.createElement("button");
      button.type = "button";
      button.textContent = "Kontroller flytting " + id.slice(0, 8);
      button.title = id;
      button.onclick = () => { open(); identify(id); void check(); };
      list.append(button);
    }
  }

  function identify(id: string) {
    moveId = id;
    get("move-id").textContent = id ? "Flytte-ID " + id : "";
    lookup.hidden = !!id;
  }

  function working(value: boolean) {
    busy = value;
    operation.disabled = btn("preview").disabled = btn("check").disabled = value;
    btn("close").disabled = value && !!moveId;
    view.setAttribute("aria-busy", String(value));
  }

  function clearPreview() {
    preview = undefined;
    lookup.hidden = !!moveId;
    get("move-verified").textContent = "";
    get("move-selection").hidden = true;
    btn("confirm").hidden = btn("confirm").disabled = true;
    get("move-summary").textContent = get("move-project").textContent = get("move-from").textContent = "";
    target.replaceChildren();
  }

  function reset() {
    ++revision;
    view.hidden = true;
    workspace.hidden = false;
    working(false);
    clearPreview();
    operation.value = "";
    identify("");
    btn("close").textContent = "Avbryt";
    btn("check").hidden = btn("dismiss").hidden = true;
    refresh = false;
    note("");
    renderPending();
  }

  function open(id = "") {
    if (!pending || !view.hidden) return;
    opener = root.activeElement as HTMLElement | null;
    reset();
    workspace.hidden = true;
    view.hidden = false;
    operation.value = id;
    if (id) {
      get("move-title").focus();
      void inspect();
    } else operation.focus();
  }

  function close() {
    const reload = refresh;
    reset();
    if (reload) hooks.reload();
    else opener?.focus();
  }

  function error(e: unknown, uncertain = false) {
    const code = e instanceof Problem ? e.code : "unavailable";
    if (code === "account_changed") { hooks.changed(e); return; }
    if (uncertain) {
      note("Flyttingen er ikke bekreftet. Kontroller status før du gjør noe mer. Oppgi flytte-ID til IT ved behov.", true);
      btn("check").hidden = btn("dismiss").hidden = false;
      btn("close").textContent = "Lukk";
    } else {
      if (["stale_move", "review", "not_found"].includes(code)) refresh = true;
      note(messages[code] || hooks.describe(e), true);
    }
    status.focus();
  }

  async function inspect() {
    if (busy || view.hidden || !pending || moveId) return;
    clearPreview();
    const id = operation.value.trim().toLowerCase();
    if (!uuid.test(id)) return error(new Problem("invalid_move"));
    const current = ++revision;
    working(true);
    note("Kontrollerer fil og tilgang …");
    try {
      const result = await api.previewMove(id);
      if (current !== revision) return;
      if (result?.operationId !== id || !result.current?.id || !uuid.test(result.revision) ||
          !Array.isArray(result.targets)) throw new Problem("unavailable");
      if (!result.targets.length) return note("Ingen andre faser er tilgjengelige for flytting.", true);
      preview = result;
      lookup.hidden = true;
      get("move-verified").textContent = result.operationId;
      get("move-selection").hidden = false;
      get("move-project").textContent = result.projectName;
      get("move-from").textContent = result.current.name;
      for (const phase of [{id:"", name:"Velg fase …"}, ...result.targets]) {
        const option = root.createElement("option");
        option.value = phase.id;
        option.textContent = phase.name;
        target.append(option);
      }
      btn("confirm").hidden = false;
      note("");
      target.focus();
    } catch (e) { if (current === revision) error(e); }
    finally { if (current === revision) working(false); }
  }

  function result(value: MoveResult, expected?: MovePreview, to?: string) {
    if (value?.id !== moveId || !uuid.test(value.operationId) ||
        (expected && (value.operationId !== expected.operationId || value.project !== expected.project ||
          value.from !== expected.current.id || value.to !== to))) throw new Problem("unavailable");
    const name = expected?.targets.find(p => p.id === to)?.name;
    if (value.state === "moved") note(name ? "E-posten er flyttet til " + name + "." : "Flyttingen er bekreftet.");
    else if (value.state === "aborted") note("Flyttingen ble avbrutt. Filen ligger i den opprinnelige fasen.", true);
    else if (value.state === "review") note("IT må kontrollere begge mappene. Oppgi flytte-ID. Ikke prøv igjen.", true);
    else return error(new Problem("pending"), true);
    pending?.remove(moveId);
    btn("check").hidden = btn("dismiss").hidden = true;
    btn("close").textContent = "Lukk";
    status.focus();
  }

  async function check() {
    if (busy || !moveId || view.hidden) return;
    const current = ++revision;
    refresh = true;
    working(true);
    note("Kontrollerer flyttingen …");
    try {
      const value = await api.moveStatus(moveId);
      if (current === revision) result(value);
    } catch (e) { if (current === revision) error(e, true); }
    finally { if (current === revision) working(false); }
  }

  async function confirm() {
    const selected = preview, to = target.value;
    if (!selected || busy || !pending || view.hidden || moveId || btn("confirm").disabled ||
        selected.operationId !== operation.value.trim().toLowerCase() ||
        !selected.targets.some(p => p.id === to && p.id !== selected.current.id)) return;
    const current = ++revision;
    const id = crypto.randomUUID();
    refresh = true;
    pending.add(id);
    clearPreview();
    identify(id);
    working(true);
    note("Flytter e-posten …");
    try {
      const value = await api.move(id, { operationId: selected.operationId, from: selected.current.id,
        to, revision: selected.revision }, () => {
        if (current !== revision) {
          pending?.remove(id);
          renderPending();
          throw new Problem("changed");
        }
      });
      if (current === revision) result(value, selected, to);
    } catch (e) {
      if (current !== revision) return;
      const rejected = e instanceof Problem && (Object.hasOwn(messages, e.code) ||
        signInStopped(e.code) || ["conflict", "review", "account_changed", "busy", "invalid_request"].includes(e.code));
      if (rejected) { pending?.remove(id); identify(""); }
      error(e, !rejected);
    } finally { if (current === revision) working(false); }
  }

  lookup.onsubmit = event => { event.preventDefault(); void inspect(); };
  btn("edit").onclick = () => {
    clearPreview();
    operation.focus();
    operation.select();
  };
  operation.oninput = () => { clearPreview(); note(""); };
  target.onchange = () => {
    const next = preview?.targets.find(p => p.id === target.value);
    btn("confirm").disabled = !next;
    get("move-summary").textContent = next ? preview!.current.name + " → " + next.name : "";
  };
  btn("receipt").onclick = () => open(get("operation").textContent ?? "");
  btn("by-id").onclick = () => open();
  btn("confirm").onclick = confirm;
  btn("check").onclick = check;
  btn("close").onclick = close;
  btn("dismiss").onclick = () => { if (!busy) { pending?.remove(moveId); close(); } };
  view.onkeydown = e => { if (e.key === "Escape" && !btn("close").disabled) close(); };
  root.defaultView?.addEventListener("storage", renderPending);

  function disable() {
    pending = undefined;
    btn("receipt").hidden = btn("by-id").hidden = true;
    reset();
  }
  return { reset, disable, configure(owner: string) {
    disable();
    if (!api.canMove()) return;
    pending = new Pending(owner, "move");
    btn("by-id").hidden = false;
    renderPending();
  }};
}
