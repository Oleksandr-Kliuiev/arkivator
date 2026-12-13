import type { Result } from "./api";

export function receipts(root: Document) {
  const get = (id: string) => root.getElementById(id)!;
  const fallback = get("copy-fallback") as HTMLInputElement;
  let activeId = "", folder = "", revision = 0;
  function resetCopy() {
    revision++;
    get("copy-feedback").textContent = "";
    fallback.value = "";
    fallback.hidden = true;
  }
  async function copy(value: string, success: string) {
    if (!value) return;
    resetCopy();
    const current = revision;
    try {
      await root.defaultView!.navigator.clipboard.writeText(value);
      if (current === revision) get("copy-feedback").textContent = success;
    } catch {
      // Some embedded Outlook hosts disallow writing the system clipboard.
      if (current !== revision) return;
      fallback.hidden = false;
      fallback.value = value;
      fallback.focus();
      fallback.select();
      get("copy-feedback").textContent = "Kopier den markerte teksten med Ctrl+C eller ⌘C.";
    }
  }
  get("copy-path").onclick = () => void copy(folder,"Mappebanen er kopiert.");
  get("copy-id").onclick = () => void copy(activeId,"ID-en er kopiert.");

  get("report").onclick = () => {
    const view = get("report-view");
    view.hidden = !view.hidden;
    get("report").setAttribute("aria-expanded", String(!view.hidden));
    resetCopy();
  };
  get("copy-report").onclick = () => void copy(get("report-text").textContent || "", "Meldingen er kopiert. Send den til IT.");

  function operation(id: string) {
    get("report-view").hidden = true;
    get("report").setAttribute("aria-expanded", "false");
    get("report-text").textContent = "";
    resetCopy();
    activeId = id;
    get("operation").textContent = id;
    get("operation-row").hidden = !id;
  }

  function clear() {
    operation("");
    folder = "";
    get("receipt").hidden = true;
    for (const id of ["path","saved","folder-path","phase-name"]) get(id).textContent = "";
  }

  function show(result: Result, earlier: boolean) {
    operation(result.id);
    get("receipt").hidden = false;
    get("move-receipt").hidden = result.canMove !== true;
    get("saved").textContent = result.state === "duplicate" ? "Allerede arkivert" :
      earlier ? "Forrige lagring bekreftet" : "E-posten er arkivert";
    get("phase-name").textContent = "Ligger i " + result.phaseName;
    get("report-text").textContent = "Arkiver · Operasjons-ID " + result.id + " · Registrert fase " + result.phaseName;
    get("no-upload").hidden = !result.skippedUpload;
    folder = result.folderPath;
    get("folder-label").textContent = result.isNetworkPath ? "Mappebane i nettverket" : "Relativ mappebane fra prosjektroten";
    get("folder-path").textContent = folder;
    get("path").textContent = result.path.split(/[\\/]/).pop() ?? result.path;
    get("another").hidden = !earlier;
  }
  return { clear, operation, show };
}
