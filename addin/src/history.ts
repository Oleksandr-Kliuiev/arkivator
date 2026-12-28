import { Problem, signInStopped, type Client, type HistoryFilter, type HistoryItem, type Phase, type Result } from "./api";

type Hooks = {
  enter(): void;
  leave(): void;
  show(result: Result): void;
  changed(error: unknown): void;
  describe(error: unknown): string;
};

const oslo = new Intl.DateTimeFormat("nb-NO", {
  timeZone: "Europe/Oslo", day: "2-digit", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit"
});

export function archiveHistory(root: Document, api: Client, hooks: Hooks) {
  const get = (id: string) => root.getElementById(id)!;
  const field = (id: string) => get("history-" + id) as HTMLInputElement | HTMLSelectElement;
  const btn = (id: string) => get(id) as HTMLButtonElement;
  const archive = get("archive-view"), history = get("history-view");
  const items = get("history-items"), status = get("history-status"), pages = get("history-pages");
  const form = get("history-form") as HTMLFormElement;
  const retry = btn("history-retry");
  const previous: (string | undefined)[] = [];
  let next: string | null = null;
  let query: HistoryFilter = {};
  let revision = 0, active = false;

  function clearList() {
    revision++;
    pages.hidden = true;
    retry.hidden = true;
    status.textContent = "";
    status.dataset.error = "false";
    items.replaceChildren();
    next = null;
  }

  function select(open: boolean) {
    active = open;
    archive.hidden = open;
    history.hidden = !open;
    btn("archive-tab").setAttribute("aria-pressed", String(!open));
    btn("history-tab").setAttribute("aria-pressed", String(open));
  }

  function reset() {
    previous.length = 0;
    query = {};
    for (const id of ["project", "phase", "date"]) field(id).value = "";
  }

  function close() {
    clearList();
    reset();
    select(false);
  }

  function error(e: unknown) {
    clearList();
    if (e instanceof Problem && ["account_changed", "forbidden"].includes(e.code)) {
      close();
      hooks.changed(e);
      return;
    }
    status.textContent = hooks.describe(e);
    status.dataset.error = "true";
    const login = e instanceof Problem && signInStopped(e.code);
    retry.hidden = false;
    retry.textContent = login ? "Logg inn" : "Oppdater listen";
    retry.onclick = async () => {
      const current = ++revision;
      try {
        if (login) await api.login();
        if (current === revision) await load();
      } catch (e) { if (current === revision) error(e); }
    };
  }

  async function detail(id: string) {
    clearList();
    const current = revision;
    status.textContent = "Kontrollerer filen …";
    try {
      const result = await api.status(id);
      if (current !== revision) return;
      if (result?.id !== id || !["ready", "duplicate"].includes(result.state) ||
          !result.path || !result.phaseName || !result.folderPath) throw new Problem("unavailable");
      history.hidden = true;
      archive.hidden = false;
      hooks.show(result);
    } catch (e) { if (current === revision) error(e); }
  }

  function add(item: HistoryItem, current: number) {
    const button = root.createElement("button");
    button.type = "button";
    const project = root.createElement("strong");
    project.textContent = item.projectName;
    const phase = root.createElement("span");
    phase.className = "history-phase";
    phase.textContent = item.phaseName;
    const file = root.createElement("span");
    file.textContent = item.fileName;
    file.title = item.fileName;
    const at = root.createElement("small");
    at.textContent = oslo.format(new Date(item.archivedAt)) +
      (item.state === "duplicate" ? " · Allerede arkivert" : " · Arkivert");
    button.append(project, phase, file, at);
    button.onclick = () => { if (current === revision) void detail(item.id); };
    items.append(button);
  }

  async function load() {
    clearList();
    const current = revision;
    select(true);
    hooks.enter();
    status.textContent = "Henter arkiveringer …";
    try {
      const result = await api.history(query);
      if (current !== revision) return;
      for (const item of result.items) add(item, current);
      status.textContent = result.items.length ? "Velg en lagring for å kontrollere filen." : "Ingen arkiveringer funnet.";
      next = result.next;
      pages.hidden = !next && !previous.length;
      btn("history-newer").disabled = !previous.length;
      btn("history-older").disabled = !next;
    } catch (e) { if (current === revision) error(e); }
  }

  function phases(list: Phase[]) {
    const select = field("phase") as HTMLSelectElement;
    select.length = 1; // "Alle faser"
    for (const { id, name } of list) {
      const option = root.createElement("option");
      option.value = id;
      option.textContent = name;
      select.append(option);
    }
  }

  form.oninput = () => { clearList(); status.textContent = "Trykk «Vis treff» for å søke."; };
  form.onsubmit = event => {
    event.preventDefault();
    previous.length = 0;
    query = {
      project: field("project").value.trim() || undefined,
      phase: field("phase").value || undefined,
      date: field("date").value || undefined
    };
    void load();
  };
  form.onreset = event => { event.preventDefault(); reset(); void load(); };
  btn("history-newer").onclick = () => {
    if (previous.length) { query = { ...query, before: previous.pop() }; void load(); }
  };
  btn("history-older").onclick = () => {
    if (next) { previous.push(query.before); query = { ...query, before: next }; void load(); }
  };
  btn("history-tab").onclick = () => {
    if (!active || history.hidden) void load();
  };
  btn("archive-tab").onclick = () => { if (active) { close(); hooks.leave(); } };
  return { close, phases, active: () => active, back: load };
}
