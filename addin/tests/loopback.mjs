import { once } from "node:events";
import { mkdtemp, mkdir, realpath, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { createServer } from "node:net";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { spawn } from "node:child_process";
import { setTimeout as delay } from "node:timers/promises";

export const root = resolve(dirname(fileURLToPath(import.meta.url)), "../..");
const binary = join(root, "demo/bin/Release/net10.0/Demo.dll");
const rawFetch = globalThis.fetch;

export async function temporaryRun(run) {
  const temp = await realpath(await mkdtemp(join(tmpdir(), "arkiver-run-")));
  try { return await run(temp); }
  finally { await rm(temp, { recursive:true, force:true }); }
}

// One private process per test. Stop it before copying the database or removing the directory.
export async function withService(base, exercise) {
  const cwd = join(base, "host");
  await mkdir(join(cwd, "wwwroot"), {recursive:true});
  await writeFile(join(cwd, "wwwroot/index.html"), "Loopback HTTP test", {flag:"wx"});
  const probe = createServer();
  probe.listen(0, "127.0.0.1");
  await once(probe, "listening");
  const port = probe.address().port;
  await new Promise(done => probe.close(done));
  const origin = "http://127.0.0.1:" + port;
  const service = spawn("dotnet", [binary, "--port", String(port)], {cwd, stdio:["ignore","ignore","inherit"]});
  const local = (url, options = {}) => {
    const target = new URL(url, origin);
    if (target.origin !== origin) throw new Error("Only the private loopback service is allowed.");
    return rawFetch(target, {...options, redirect:"error", signal:options.signal ?? AbortSignal.timeout(15000)});
  };
  try {
    await once(service, "spawn");
    const until = Date.now() + 45000;
    while (true) {
      if (service.exitCode != null || service.signalCode != null || Date.now() > until)
        throw new Error("Private service failed to start.");
      const response = await local("/health", {signal:AbortSignal.timeout(2000)}).catch(() => null);
      if (response?.ok && (await response.json()).status === "up") break;
      await delay(100);
    }
    return await exercise(local, origin);
  } finally {
    if (service.pid && service.exitCode == null && service.signalCode == null) {
      const done = once(service, "exit");
      service.kill();
      const timer = setTimeout(() => service.kill("SIGKILL"), 10000);
      try { await done; } finally { clearTimeout(timer); }
    }
  }
}
