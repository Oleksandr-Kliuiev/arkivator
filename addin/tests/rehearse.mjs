import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import { appendFile, cp, lstat, mkdir, readFile, readdir, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { parseArgs, promisify } from "node:util";
import { temporaryRun, withService, root } from "./loopback.mjs";
import { exercisePanel } from "./rehearsal-panel.mjs";

const run = promisify(execFile);
const pilot = join(root, "pilot/bin/Release/net10.0/Arkiver.Pilot.dll");
const demo = ".local/demo", project = "P22_1087 Fjordtunet";
const options = parseArgs({ options:{
  cases:{type:"string"}, stamp:{type:"string"}, "check-only":{type:"boolean"}
}}).values;
const sha = bytes => createHash("sha256").update(bytes).digest("hex").toUpperCase();
const version = JSON.parse(await readFile(join(root, "addin/package.json"), "utf8")).version;
const stamp = options.stamp ?? new Date().toISOString().replace(/\D/g, "").slice(0, 14);
assert.match(stamp, /^\d{8}-?\d{6}$/);
const output = join(root, "artifacts", "Arkiver-Rehearsal-" + stamp);

async function tool(args, expected = 0) {
  const result = await run("dotnet", [pilot, ...args], {timeout:60000}).catch(e => e);
  assert.equal(result.code ?? 0, expected, result.stderr || result.stdout);
  return JSON.parse(result.stdout);
}

async function loadCases(directory) {
  const metadata = JSON.parse(await readFile(join(directory, "series.json"), "utf8"));
  assert.equal(metadata.Project, "P22_1087");
  assert.match(metadata.Run, /^[A-F0-9]{10}$/);
  const checksums = (await readFile(join(directory, "SHA256SUMS"), "utf8")).split(/\r?\n/);
  const matrix = await readFile(join(directory, "Resultater.csv"), "utf8");
  const rows = matrix.trim().split(/\r?\n/).slice(1);
  assert.equal(rows.length, 12);
  const samples = [];
  for (const [i, row] of rows.entries()) {
    const [id, , , , phase, marker, , , result] = row.split(";");
    const index = String(i+1).padStart(2, "0");
    assert.equal(id, "T" + index);
    assert.equal(marker, "AT" + metadata.Run + "-" + index);
    assert.equal(result, "Ikke testet");
    assert.equal(phase, ["1-Salsfase", "2-Prosjekteringsfase", "3-Prosjektinnkjøp"][i % 3]);
    assert.ok((await lstat(join(directory, id))).isDirectory());
    async function verified(file) {
      const path = join(directory, id, file);
      const stat = await lstat(path);
      assert.ok(stat.isFile() && stat.size > 0 && stat.size <= 26214400);
      const bytes = await readFile(path);
      assert.ok(checksums.includes(sha(bytes) + "  " + id + "/" + file));
      return bytes;
    }
    const subject = (await verified("Emne.txt")).toString("utf8").trim();
    assert.ok(subject.startsWith(marker + " "));
    samples.push({id, subject, phase, bytes:await verified("Eksempel.eml")});
  }
  return {series:metadata.Run, samples, matrix};
}

async function filesMatch(folder, results) {
  const files = (await readdir(folder, {recursive:true})).filter(name => name.endsWith(".eml"));
  assert.equal(files.length, 12);
  for (const {id, sample, fileName, duplicate} of results) {
    if (duplicate) continue;
    assert.ok(fileName.endsWith("_" + id.replaceAll("-", "").slice(0,10) + ".eml"));
    const path = join(sample.phase, fileName);
    assert.ok(files.includes(path));
    assert.ok(sample.bytes.equals(await readFile(join(folder, path))), "Unexpected EML bytes for " + sample.id);
  }
}

async function restoredStatus(local, results) {
  const headers = { Authorization:"Fixture local-only" };
  const session = await local("/api/session", {headers});
  assert.ok(session.ok);
  headers["X-Arkiver-Owner"] = (await session.json()).owner;
  for (const {id, sample, fileName, duplicate} of results) {
    const response = await local("/api/archives/" + id, {headers});
    assert.ok(response.ok);
    const receipt = await response.json();
    assert.equal(receipt.state, duplicate ? "duplicate" : "ready");
    assert.equal(receipt.id, id);
    assert.equal(receipt.phaseName, sample.phase);
    assert.equal(receipt.path, join(project, sample.phase, fileName));
  }
}

async function rehearse(temp) {
  const source = join(temp, "source"), backup = join(temp, "backup"), recovered = join(temp, "recovered");
  const cases = options.cases ? resolve(options.cases) : join(temp, "Cases");
  if (!options.cases) await tool(["--create", cases, "P22_1087"]);
  const {series, samples, matrix} = await loadCases(cases);
  const results = await withService(source, (local, origin) => exercisePanel(local, origin, samples));
  const folder = join(source, demo, "projects", project);
  await filesMatch(folder, results);
  const check = await tool(["--check", cases, folder]);
  assert.equal(check.Verified, 12);
  assert.equal(check.OutlookAndNetworkVerified, false);
  console.log("Panel passed: 12 exact EML files, lost responses recovered by status and reopen, duplicate without PUT, move and return.");

  const database = join(source, demo, "data/arkiver.sqlite");
  const reference = sha(await readFile(database));
  const audit = location => ["--audit-copy", join(location, "projects"), join(location, "data"), reference];
  await cp(join(source, demo), backup, {recursive:true, errorOnExist:true, force:false});
  const good = await tool(audit(backup));
  assert.ok(good.Passed && good.Completed && good.ReferenceMatched);
  assert.deepEqual([good.Originals, good.VerifiedFiles, good.Duplicates, good.Moves, good.IssueCount], [12,12,1,2,0]);

  // Reopen an independent restored tree. Never start the server on the only backup.
  await cp(backup, join(recovered, demo), {recursive:true, errorOnExist:true, force:false});
  await withService(recovered, local => restoredStatus(local, results));
  await filesMatch(join(recovered, demo, "projects", project), results);
  const damaged = join(temp, "damaged");
  await cp(backup, damaged, {recursive:true, errorOnExist:true, force:false});
  await appendFile(join(damaged, "projects", project, samples[0].phase, results[0].fileName), "x");
  const bad = await tool(audit(damaged), 2);
  assert.equal(bad.Passed, false);
  assert.equal(bad.VerifiedFiles, 11);
  assert.equal(bad.IssueCount, 1);
  assert.equal(bad.Counts.hash_mismatch, 1);
  assert.equal(bad.Examples[0].Id, results[0].id);
  assert.equal((await tool(audit(backup))).Passed, true);
  assert.equal(reference, sha(await readFile(database)));
  assert.equal(await readFile(join(cases,"Resultater.csv"), "utf8"), matrix);
  console.log("Restore passed: 13 receipts reopened. Independent damaged copy rejected with code 2. CSV unchanged.");
  return {
    scope:"synthetic_loopback", version, series, checkedUtc:new Date().toISOString(),
    platform:process.platform, arch:process.arch, passed:true, realOutlookVerified:false,
    entraVerified:false, clientNetworkVerified:false, serviceAccountVerified:false, matrixUnchanged:true,
    filesVerified:check.Verified, uploaded:good.Originals, duplicates:good.Duplicates, moves:good.Moves,
    recoveredReceipts:results.length, damagedCopy:{verified:bad.VerifiedFiles, hashMismatch:bad.Counts.hash_mismatch},
    cases:results.filter(r => !r.duplicate).map(({sample,elapsedMs,lost,reopen}) => ({
      id:sample.id, phase:sample.phase, size:sample.bytes.length, elapsedMs, recoveredAfterLostResponse:lost, afterReopen:reopen
    }))
  };
}

const report = await temporaryRun(rehearse);
if (!options["check-only"]) {
  const { renderReport } = await import("./rehearsal-report.mjs");
  const html = renderReport(report);
  await mkdir(join(root,"artifacts"), {recursive:true});
  await writeFile(output + ".json", JSON.stringify(report,null,2) + "\n", {flag:"wx"});
  await writeFile(output + ".html", html, {flag:"wx"});
  console.log(output + ".html");
}
