import { Problem, type Client } from "./api";

const legacy = "arkiver.pending.v1";
export const uuid = /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/i;

// One key per operation, never a read/modify/write of a list shared by two windows.
export class Pending {
  private readonly prefix: string;
  private readonly memory = new Set<string>();
  private readonly storage?: Storage;

  constructor(owner: string, kind: "archive" | "move" = "archive") {
    if (!/^[a-f0-9]{64}$/i.test(owner)) throw new Problem("unavailable");
    this.prefix = (kind === "move" ? "arkiver.move.v1." : "arkiver.pending.v2.") + owner + ".";
    try { this.storage = localStorage; } catch { /* Per-pane fallback. */ }
  }

  add(id: string) {
    if (!uuid.test(id)) throw new Problem("invalid_id");
    try {
      if (this.storage) {
        this.storage.setItem(this.prefix + id, "1");
        return true;
      }
    } catch { /* Storage may be full or blocked. */ }
    this.memory.add(id);
    return false;
  }

  remove(id: string) {
    this.memory.delete(id);
    try { this.storage?.removeItem(this.prefix + id); } catch { /* Recheck on reopen. */ }
  }

  ids() {
    const found = new Set(this.memory);
    try {
      if (this.storage) {
        for (let i = 0; i < this.storage.length; i++) {
          const key = this.storage.key(i);
          if (key?.startsWith(this.prefix)) {
            const id = key.slice(this.prefix.length);
            if (uuid.test(id)) found.add(id);
          }
        }
      }
    } catch { /* In-memory operations are still available. */ }
    return Array.from(found).sort();
  }

  // Version 1 had no account namespace. Do not expose a legacy ID until the API
  // confirms that the authenticated user owns this operation.
  async migrate(api: Client) {
    let id: string | null;
    try { id = this.storage?.getItem(legacy) ?? null; } catch { return; }
    if (!id || !uuid.test(id)) return;
    try { await api.status(id); }
    catch (e) {
      if (!(e instanceof Problem) || !["receiving","failed","review"].includes(e.code)) return;
    }
    if (this.add(id)) {
      try { if (this.storage?.getItem(legacy) === id) this.storage.removeItem(legacy); } catch { /* Keep legacy marker. */ }
    }
  }
}
