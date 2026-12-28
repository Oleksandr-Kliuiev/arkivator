import { candidates, decode, Problem, signInStopped, slowUpload, type Client, type Project, type Mailbox, type Result } from "./api";

import { Pending } from "./pending";
import { receipts } from "./receipt";
import { projectPicker } from "./projectPicker";
import { archiveHistory } from "./history";
import { corrections } from "./corrections";

const errors: Record<string,string> = {
  receiving: "Arkivet mottar e-posten. Vent litt og kontroller status igjen.",
  failed: "Overføringen ble avbrutt før lagring. Du kan starte på nytt.",
  account_changed: "Kontoen er endret. Last inn panelet på nytt.",
  unsupported: "Denne Outlook-versjonen støtter ikke Arkiver. Kontakt IT for hjelp med oppdatering.",
  sign_in: "Logg inn med jobbkontoen din for å fortsette.",
  sign_in_cancelled: "Innloggingen ble avbrutt. Logg inn for å fortsette.",
  sign_in_offline: "Får ikke kontakt med Microsoft-innloggingen. Kontroller nettverket og prøv igjen.",
  sign_in_failed: "Microsoft godtok ikke innloggingen. Prøv igjen, eller kontakt IT.",
  sign_in_rejected: "Du er logget inn, men arkivet godtok ikke innloggingen. Kontakt IT.",
  busy: "Arkivet er opptatt. Vent litt og prøv igjen.",
  forbidden: "Du har ikke tilgang til Arkiver. Kontakt IT.",
  not_found: "Fant ikke en tilgjengelig mappe. Sjekk prosjektnummeret og tilgangen din.",
  ambiguous: "Flere mapper har dette nummeret. Be IT kontrollere mappene.",
  invalid_number: "Skriv et nummer som P22_1087.",
  invalid_filter: "Kontroller prosjektnavn, dato og fase.",
  invalid_search: "Skriv minst to bokstaver eller tall for å søke.",
  no_item: "Velg en e-post i Outlook.",
  item_event: "Kunne ikke følge valget i Outlook. Last inn panelet på nytt.",
  empty: "Prosjektet mangler tilgjengelige undermapper. Kontakt IT.",
  conflict: "Meldingen finnes i en annen versjon. Ingen fil ble erstattet. Kontakt IT.",
  review: "Vi kan ikke bekrefte den arkiverte filen. Be IT kontrollere den før du prøver igjen.",
  too_large: "E-posten er større enn tillatt. Kontakt IT.",
  invalid_mail: "Denne e-posten kan ikke lagres som EML.",
  export: "Outlook kunne ikke hente meldingen. Sjekk om den er beskyttet.",
  changed: "Du har byttet e-post. Kontroller prosjektnummeret på nytt.",
  offline: "Ingen kontakt med arkivet. Kontroller nettverket eller VPN.",
  storage_low: "For lite ledig plass. E-posten ble ikke tatt imot. Kontakt IT før du prøver igjen.",
  storage: "Kunne ikke bekrefte lagring. Kontakt IT for å sjekke lagringsplass og rettigheter.",
  unavailable: "Arkivet svarer ikke. Prøv igjen senere.",
  pending: "Resultatet er usikkert. Kontroller status før du lagrer på nytt.",
  unknown: "Fant ingen bekreftet lagring. Kontroller mappen før et nytt forsøk."
};

export const el = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
const errorCode = (e: unknown) => e instanceof Problem ? e.code : "unavailable";
const describe = (e: unknown) => (errors[errorCode(e)] || errors.unavailable) +
  (e instanceof Problem && e.detail ? " Kode: " + e.detail : "");
function notice(text: string, tone = "info") {
  const box = el("notice");
  box.hidden = !text;
  box.dataset.tone = tone;
  box.textContent = text;
}
export function fatal(e: unknown) {
  notice(describe(e), "error");
  el("details").hidden = true;
  el("reload").hidden = false;
  el("reload").onclick = () => location.reload();
}

export async function mount(mailbox: Mailbox, api: Client, max: number) {
  const input = el<HTMLInputElement>("number");
  const submit = el<HTMLButtonElement>("find");
  const picker = projectPicker(document);
  const recent = el<HTMLButtonElement>("recent");
  const form = el<HTMLFormElement>("lookup");
  let seq = 0, itemId = "", sending = false;
  let view: "resolve" | "search" | "recent" = "resolve";
  const receipt = receipts(document);
  let pending = "", tracking: Pending | undefined;
  const history = archiveHistory(document, api, {
    enter() {
      ++seq;
      clear();
      el("details").hidden = true;
    },
    leave() { void refresh(); },
    show(result) {
      receipt.show(result, true);
      if (result.state === "ready") el("saved").textContent = "Arkivering bekreftet";
      el("another").textContent = "Tilbake til listen";
    },
    changed(e) {
      moves.disable();
      tracking = undefined;
      pending = "";
      el("views").hidden = true;
      clear();
      fatal(e);
    },
    describe
  });
  const moves = corrections(document, api, {
    changed: failed,
    reload: () => void (history.active() ? history.back() : refresh()),
    describe
  });
  function otherOperations() {
    const list = el("operation-list");
    list.replaceChildren();
    const ids = tracking?.ids().filter(id => id !== pending) ?? [];
    el("outstanding").hidden = ids.length === 0 || sending || history.active();
    for (const id of ids) {
      const button = document.createElement("button");
      button.type = "button";
      button.textContent = "Kontroller " + id.slice(0, 8);
      button.title = id;
      button.onclick = () => { if (!sending) { pending = id; void check(); } };
      list.append(button);
    }
  }
  function finish() {
    if (pending) tracking?.remove(pending);
    pending = "";
    otherOperations();
  }
  function clear() {
    picker.clear();
    el("reload").hidden = true;
    el("another").textContent = "Til valgt e-post";
    el("receipt").hidden = true;
    el("signin").hidden = true;
    el("check").hidden = true;
    el("retry").hidden = true;
    el("continue").hidden = true;
    receipt.clear();
    otherOperations();
    notice("");
  }
  function busy(working: boolean) {
    input.disabled = working; submit.disabled = working; recent.disabled = working;
    el<HTMLButtonElement>("history-tab").disabled = working;
    for (const button of document.querySelectorAll<HTMLButtonElement>("#phases button, #choices button, #matches button"))
      button.disabled = working;
    el("details").setAttribute("aria-busy", String(working));
  }
  function failed(e: unknown) {
    const code = errorCode(e);
    if (code === "account_changed") {
      el("views").hidden = true;
      history.close();
      moves.disable();
      tracking = undefined;
      pending = "";
      clear();
      fatal(e);
      return;
    }
    notice(describe(e), code === "receiving" ? "info" : "error");
    el("signin").hidden = !signInStopped(code);
    el("check").hidden = !pending;
    if (pending) receipt.operation(pending);
  }
  function show(result: Result, earlier = false) {
    if (result.id !== pending || !["ready", "duplicate"].includes(result.state) ||
        !result.path || !result.folderPath || !result.phaseName)
      throw new Problem("unavailable");
    clear();
    finish();
    el("details").hidden = true;
    receipt.show(result, earlier);
  }
  async function check() {
    if (!pending || sending) return;
    const current = ++seq;
    clear();
    el("details").hidden = true;
    notice("Kontrollerer lagringen …");
    try {
      const result = await api.status(pending);
      if (current === seq) show(result, true);
    } catch (e) {
      if (current !== seq) return;
      const code = errorCode(e);
      failed(code === "not_found" ? new Problem("unknown") : e);
      if (code === "receiving") el("continue").hidden = false;
      if (["failed", "not_found", "review", "forbidden"].includes(code)) {
        el("retry").textContent = code === "failed" ? "Til valgt e-post" :
          code === "not_found" ? "Jeg har sjekket mappen" : "Gå videre etter kontakt med IT";
        el("retry").hidden = false;
        if (code === "failed") el("check").hidden = true;
      }
    }
  }
  async function save(project: Project, phase: string) {
    if (pending || sending || !tracking || history.active()) return;
    const current = ++seq;
    sending = true;
    otherOperations();
    busy(true);
    notice("Henter e-post med vedlegg …");
    const assertCurrent = () => {
      if (current !== seq || mailbox.current().id !== itemId) throw new Problem("changed");
    };
    try {
      assertCurrent();
      const mail = decode(await mailbox.export(itemId), max);
      assertCurrent();
      const id = crypto.randomUUID();
      pending = id;
      const persisted = tracking.add(id);
      receipt.operation(id);
      // Closing the panel stops the transfer, and a slow line needs minutes for a large message.
      notice(mail.byteLength >= slowUpload
        ? `Lagrer en stor e-post (${Math.round(mail.byteLength / 1048576)} MB). Det kan ta flere minutter på tregt nett. ` +
          (persisted ? "Hold panelet åpent." : "Hold panelet åpent og behold ID-en.")
        : persisted ? "Kontrollerer og lagrer e-posten …" : "Lagrer … Behold ID-en hvis du lukker panelet.");
      const result = await api.put(id, project.code, phase, mail, assertCurrent, transferred);
      // An upload already accepted by the service belongs to the previous
      // item. Leave its marker available instead of replacing the new item.
      if (current !== seq) return;
      show(result, mailbox.current().id !== itemId);
    } catch (e) {
      const code = errorCode(e);
      if (current !== seq && code !== "account_changed") {
        if (code === "changed") finish(); // No request or an explicit miss before PUT.
        return;
      }
      if (pending && ["offline", "storage", "unavailable", "review", "receiving", "failed"].includes(code)) {
        clear();
        el("details").hidden = true;
        failed(code === "offline" ? new Problem("pending") : e);
      } else {
        const attempted = pending;
        if (code !== "account_changed") finish();
        clear();
        failed(e);
        if (attempted && code !== "account_changed") receipt.operation(attempted);
      }
    } finally {
      sending = false;
      el("transfer").hidden = true;
      otherOperations();
      busy(false);
      if (current !== seq && tracking) {
        pending = "";
        await refresh();
      }
    }
  }
  // Outside the live region: a screen reader should not read every step aloud.
  function transferred(sent: number, total: number) {
    const mega = (bytes: number) => (bytes / 1048576).toFixed(1).replace(".", ",");
    const first = el("transfer").hidden;
    el("transfer").hidden = false;
    el<HTMLProgressElement>("transfer-bar").value = total ? Math.min(1, sent / total) : 0;
    el("transfer-text").textContent = sent < total ? `${mega(sent)} av ${mega(total)} MB sendt`
      : "Alt er sendt. Venter på bekreftelse …";
    // A task pane is often lower than the list of phases above.
    if (first) el("transfer").scrollIntoView?.({ block: "nearest" });
  }
  function choose(code: string, current: number) {
    if (current !== seq || sending || pending) return;
    input.value = code;
    void lookup("resolve");
  }
  async function lookup(mode: typeof view): Promise<void> {
    if (sending || pending || !tracking || !itemId) return;
    const current = ++seq;
    view = mode;
    clear();
    const term = input.value.trim();
    if (mode === "search" && (term.match(/[\p{L}\p{N}]/gu)?.length ?? 0) < 2) {
      failed(new Problem("invalid_search"));
      return;
    }
    notice(mode === "recent" ? "Henter sist brukte prosjekter …" : "Finner prosjektet …");
    try {
      if (mode !== "resolve") {
        const isRecent = mode === "recent";
        const result = isRecent ? await api.recent() : await api.search(term);
        if (current !== seq) return;
        if (mailbox.current().id !== itemId) return refresh();
        if (!result.items.length) {
          notice(isRecent ? "Søk etter prosjektnummer eller navn." :
            "Ingen tilgjengelige prosjekter funnet. Prøv et annet navn eller nummer.");
          return;
        }
        notice("");
        picker.list(result, isRecent, code => choose(code, current));
        return;
      }
      const project = await api.resolve(term);
      if (current !== seq) return;
      if (mailbox.current().id !== itemId) return refresh();
      if (project.phases.length === 0) throw new Problem("empty");
      input.value = project.code;
      picker.project(project, phase => {
        if (current === seq) void save(project, phase);
      });
      notice("");
    } catch (e) { if (current === seq) failed(e); }
  }
  async function refresh(): Promise<void> {
    const current = ++seq;
    clear();
    itemId = "";
    input.value = "";
    el("subject").textContent = "";
    el("sender").textContent = "";
    el("details").hidden = true;
    if (sending) {
      notice(pending ? "Fullfører forrige lagring …" : "Bytter e-post …");
      return;
    }
    if (pending) return check();
    try {
      const item = mailbox.current();
      itemId = item.id;
      el("details").hidden = false;
      el("subject").textContent = item.subject || "(Uten emne)";
      el("sender").textContent = item.sender;
      const numbers = candidates(item.subject);
      if (!numbers.length) return lookup("recent");
      if (numbers.length === 1) {
        input.value = numbers[0];
        return lookup("resolve");
      }
      notice("Velg riktig prosjektnummer.");
      picker.codes(numbers, code => choose(code, current));
    } catch (e) {
      if (errorCode(e) === "no_item") notice(errors.no_item);
      else fatal(e);
    }
  }
  form.onsubmit = event => {
    event.preventDefault();
    const term = input.value.trim();
    void lookup(/^p\d{2}[ _-]+\d{4}$/i.test(term) ? "resolve" : "search");
  };
  recent.onclick = () => { input.value = ""; void lookup("recent"); };
  input.oninput = () => { ++seq; clear(); };
  el("check").onclick = check;
  el("retry").onclick = () => { finish(); void refresh(); };
  el("continue").onclick = () => { pending = ""; void refresh(); };
  el("another").onclick = () => { void (history.active() ? history.back() : refresh()); };
  async function enter() {
    try {
      const owner = await api.session();
      const account = new Pending(owner);
      await account.migrate(api);
      tracking = account;
      moves.configure(owner);
      history.phases(api.phases());
      el("views").hidden = false;
      pending = tracking.ids()[0] || "";
      await refresh();
    } catch (e) {
      el("details").hidden = true;
      if (signInStopped(errorCode(e))) failed(e);
      else fatal(e);
    }
  }
  el("signin").onclick = async () => {
    try {
      await api.login();
      if (!tracking) return await enter();
      await (pending ? check() : lookup(view));
    } catch (e) { failed(e); }
  };
  await mailbox.onChange(() => {
    if (!tracking) return;
    moves.reset();
    history.close();
    // Keep the previous operation under "Andre lagringer" when moving on.
    if (!sending) pending = "";
    void refresh();
  });
  document.defaultView?.addEventListener("storage", otherOperations);
  await enter();
}
