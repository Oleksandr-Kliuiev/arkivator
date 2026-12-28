import { fingerprint } from "./fingerprint";

export type Project = { code: string; name: string; phases: { id: string; name: string }[] };
export type ProjectList = { items: Pick<Project, "code" | "name">[]; hasMore: boolean };
export type Result = {
  id: string; state: "duplicate" | "ready"; path: string;
  folderPath: string; isNetworkPath: boolean; phaseName: string; canMove?: boolean; skippedUpload?: boolean;
};
export type Phase = Project["phases"][number];
export type MovePreview = {
  operationId: string; project: string; projectName: string; current: Phase; targets: Phase[]; revision: string;
};
export type MoveRequest = { operationId: string; from: string; to: string; revision: string };
export type MoveResult = Omit<MoveRequest, "revision"> & {
  id: string; project: string; state: "pending" | "moved" | "review" | "aborted";
};
export type HistoryFilter = { project?: string; date?: string; phase?: string; before?: string };
export type HistoryItem = {
  id: string; archivedAt: string; state: "ready" | "duplicate";
  project: string; projectName: string; phase: string; phaseName: string; fileName: string;
};
export type HistoryPage = { items: HistoryItem[]; next: string | null };
export type Config = { maxBytes: number; tenantId: string; apiId: string; clientId: string };
export type Item = { id: string; subject: string; sender: string };
export interface Mailbox {
  current(): Item;
  export(id: string): Promise<string>;
  onChange(refresh: () => void): void | Promise<void>;
}

export class Problem extends Error {
  // `detail` is a code from Microsoft that IT can look up. It never names a person.
  constructor(readonly code: string, readonly detail = "") { super(code); }
}
// Every way a sign-in can stop. The panel offers "Logg inn" for all of them.
export const signInStopped = (code: string) => code === "sign_in" || code.startsWith("sign_in_");

export function candidates(subject: string): string[] {
  const pattern = /(?:^|[^\p{L}\p{N}])p([0-9]{2})[ _-]+([0-9]{4})(?![\p{L}\p{N}])/giu;
  return Array.from(new Set(Array.from(subject.matchAll(pattern), match => "P" + match[1] + "_" + match[2])));
}

export function decode(encoded: string, maxBytes: number) {
  const clean = encoded.replace(/[\s]/g, "");
  if (clean.length > 4 * Math.ceil(maxBytes / 3)) throw new Problem("too_large");
  let binary: string;
  try { binary = atob(clean); } catch { throw new Problem("invalid_mail"); }
  if (!binary.length) throw new Problem("invalid_mail");
  if (binary.length > maxBytes) throw new Problem("too_large");
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < bytes.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

// A fixed limit fails every attempt for a large message on a slow line, and each new
// attempt starts from zero. Allow two minutes plus the size at 32 KiB/s: about
// 2.5 minutes for 1 MiB and 15 minutes for the largest message of 25 MiB.
export const uploadTimeout = (bytes: number) => 120000 + Math.ceil(bytes / 32768) * 1000;
// From this size the panel says that the transfer can take minutes.
export const slowUpload = 5 * 1048576;

export type Progress = (sent: number, total: number) => void;

type Reply = { status: number; ok: boolean; json(): Promise<any> };

// fetch cannot tell how much of a request body has left. Only a large message needs that.
function sendWithProgress(url: string, headers: Record<string, string>, body: Uint8Array<ArrayBuffer>,
    limit: number, progress: Progress): Promise<Reply> {
  return new Promise((resolve, reject) => {
    const request = new XMLHttpRequest();
    request.open("PUT", url);
    for (const [name, value] of Object.entries(headers)) request.setRequestHeader(name, value);
    request.timeout = limit;
    request.upload.onprogress = event => progress(event.loaded, body.byteLength);
    request.onload = () => {
      // The service never redirects. An answer from another address is not a receipt.
      if (new URL(request.responseURL, location.href).href !== new URL(url, location.href).href) return reject(new Error("redirected"));
      resolve({ status: request.status, ok: request.status >= 200 && request.status < 300,
        json: async () => JSON.parse(request.responseText) });
    };
    request.onerror = request.ontimeout = request.onabort = () => reject(new Error("interrupted"));
    request.send(body);
  });
}

export interface Client {
  session(): Promise<string>;
  canMove(): boolean;
  phases(): Phase[];
  previewMove(operationId: string): Promise<MovePreview>;
  move(id: string, change: MoveRequest, beforeSend: () => void): Promise<MoveResult>;
  moveStatus(id: string): Promise<MoveResult>;
  resolve(number: string): Promise<Project>;
  search(query: string): Promise<ProjectList>;
  recent(): Promise<ProjectList>;
  history(filter: HistoryFilter): Promise<HistoryPage>;
  put(id: string, project: string, phase: string, mail: Uint8Array<ArrayBuffer>, stillSelected: () => void,
    progress?: Progress): Promise<Result>;
  status(id: string): Promise<Result>;
  login(): Promise<void>;
}

export function client(token: (interactive: boolean) => Promise<string>): Client {
  let owner = "", allowMoves = false, folders: Phase[] = [], justSignedIn = false;
  async function request<T>(url: string, method: string, headers: Record<string,string>, body?: BodyInit,
      beforeSend?: () => void, limit = 15000, progress?: Progress): Promise<T> {
    const authorization = await token(false);
    beforeSend?.();
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), limit);
    try {
      const all = { ...headers, ...(owner ? { "X-Arkiver-Owner": owner } : {}), Authorization: authorization };
      const response: Reply = progress && body instanceof Uint8Array && typeof XMLHttpRequest !== "undefined"
        ? await sendWithProgress(url, all, body as Uint8Array<ArrayBuffer>, limit, progress)
        : await fetch(url, { method, body, signal: controller.signal, cache: "no-store", redirect: "error", headers: all });
      // Refused again right after a completed sign-in: another round would not help.
      if (response.status === 401) throw new Problem(justSignedIn ? "sign_in_rejected" : "sign_in");
      justSignedIn = false;
      if (response.status === 403) {
        const reason = await response.json().catch(() => ({}));
        throw new Problem(reason.code === "account_changed" ? "account_changed" : "forbidden");
      }
      if (response.status === 413) throw new Problem("too_large");
      const payload = await response.json();
      if (!response.ok) throw new Problem(payload.code || "unavailable");
      return payload as T;
    } catch (e) {
      if (e instanceof Problem) throw e;
      throw new Problem("offline");
    } finally { clearTimeout(timer); }
  }
  return {
    async session() {
      const partition = await request<{ owner: string; canMove?: boolean; phases?: Phase[] }>("/api/session", "GET", {});
      owner = partition.owner;
      allowMoves = partition.canMove === true;
      folders = partition.phases ?? [];
      return owner;
    },
    canMove: () => allowMoves,
    phases: () => folders,
    previewMove: operationId => request<MovePreview>("/api/corrections/preview", "POST",
      { "Content-Type": "application/json" }, JSON.stringify({ operationId })),
    move: (id, change, beforeSend) => request<MoveResult>("/api/corrections/" + id, "POST",
      { "Content-Type": "application/json" }, JSON.stringify(change), beforeSend),
    moveStatus: id => request<MoveResult>("/api/corrections/" + id, "GET", {}),
    async login() {
      await token(true);
      justSignedIn = true;
    },
    resolve: number => request<Project>("/api/projects/resolve", "POST",
      { "Content-Type": "application/json" }, JSON.stringify({ number })),
    search: query => request<ProjectList>("/api/projects/search", "POST",
      { "Content-Type": "application/json" }, JSON.stringify({ query })),
    recent: () => request<ProjectList>("/api/projects/recent", "GET", {}),
    history: filter => request<HistoryPage>("/api/archives/history", "POST",
      { "Content-Type": "application/json" }, JSON.stringify(filter)),
    async put(id, project, phase, mail, stillSelected, progress) {
      const url = "/api/archives/" + id;
      const hashes = await fingerprint(mail);
      if (hashes) {
        const result = await request<Result | { id: string; state: "upload" }>(url + "/check", "POST",
          { "Content-Type": "application/json" }, JSON.stringify({ project, phase, ...hashes }), stillSelected);
        if (result?.id !== id) throw new Problem("unavailable");
        if (result.state === "duplicate" || result.state === "ready") return { ...result, skippedUpload: true };
        if (result.state !== "upload") throw new Problem("unavailable");
      }
      return request<Result>(url, "PUT",
        { "Content-Type": "message/rfc822", "X-Project": project, "X-Phase": phase }, mail, stillSelected,
        uploadTimeout(mail.byteLength), mail.byteLength >= slowUpload ? progress : undefined);
    },
    status: id => request<Result>("/api/archives/" + id, "GET", {})
  };
}
