"""Exercise a private demo process over loopback. Requires a Release build, no ARE access."""
from contextlib import closing, contextmanager
from email.message import EmailMessage
from email.parser import BytesParser
import csv
from email.policy import SMTP
from hashlib import sha256
from http.client import HTTPConnection
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4
import json
import os
import shutil
import socket
import sqlite3
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
HOST = "127.0.0.1"
APP = ROOT / "demo/bin/Release/net10.0/Demo.dll"
PROJECT = "P22_1087"
AUTH = {"Authorization": "Fixture local-only"}
SALES = {"Authorization": "Fixture local-sales"}


def sample():
    message = EmailMessage(policy=SMTP)
    message["Date"] = "Tue, 24 Nov 2026 07:18:00 +0000"
    message["From"] = "operator@example.invalid"
    message["To"] = "recipient@example.invalid"
    message["Message-ID"] = f"<{uuid4()}@example.invalid>"
    message["Subject"] = "SV: p22-1087 Prøvemelding"
    message.set_content("Bare testdata https://files.example.invalid/plan")
    message.add_attachment(bytes(range(256)) * 2048, maintype="application",
                           subtype="octet-stream", filename="synthetic.bin")
    return message.as_bytes()


def wait_for(check, description):
    until = time.monotonic() + 40
    while time.monotonic() < until:
        try:
            if check():
                return
        except (ConnectionError, OSError):
            pass
        time.sleep(.12)
    raise AssertionError(description)


def request(port, method, route, body=None, headers=None):
    client = HTTPConnection(HOST, port, timeout=10)
    try:
        client.request(method, route, body, headers=headers if headers is not None else AUTH)
        response = client.getresponse()
        data = response.read()
        return response.status, json.loads(data) if data else {}
    finally:
        client.close()


@contextmanager
def service(work):
    with socket.socket() as sock:
        sock.bind((HOST, 0))
        port = sock.getsockname()[1]
    with (work / "service.log").open("ab") as log:
        process = subprocess.Popen(["dotnet", str(APP), "--port", str(port)], cwd=work,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            def started():
                if process.poll() is not None:
                    raise AssertionError((work / "service.log").read_text()[-1000:])
                return request(port, "GET", "/health")[0] == 200
            wait_for(started, "demo did not start")
            yield port, process
        finally:
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=30)


def upload_headers(phase="design", auth=AUTH):
    return {**auth, "X-Project": PROJECT, "X-Phase": phase, "Content-Type": "message/rfc822"}


def interrupt(port, route, data):
    client = HTTPConnection(HOST, port, timeout=10)
    client.putrequest("PUT", route)
    for name, value in upload_headers().items():
        client.putheader(name, value)
    client.putheader("Content-Length", str(len(data)))
    client.endheaders()
    client.send(data[:512])
    wait_for(lambda: request(port, "GET", route) == (409, {"code": "receiving"}), "missing receiving state")
    return client


def audit_copy(root, problem=None):
    """Inspect only a stopped, isolated process tree. Compare against an independent SHA-256."""
    db = root / "data/arkiver.sqlite"
    reference = sha256(db.read_bytes()).hexdigest()
    before = {p.relative_to(root): (p.stat().st_size, p.stat().st_mtime_ns)
              for p in root.rglob("*") if p.is_file()}
    command = ["dotnet", str(ROOT / "pilot/bin/Release/net10.0/Arkiver.Pilot.dll"),
               "--audit-copy", str(root / "projects"), str(root / "data"), reference]
    result = subprocess.run(command, capture_output=True, timeout=30)
    assert result.returncode == (2 if problem else 0) and not result.stderr, result.stdout
    report = json.loads(result.stdout)
    assert report["ReferenceMatched"] and report["Completed"]
    if problem:
        assert not report["Passed"] and problem in report["Counts"]
    else:
        assert report["Passed"] and report["IssueCount"] == 0
    assert sha256(db.read_bytes()).hexdigest() == reference
    assert before == {p.relative_to(root): (p.stat().st_size, p.stat().st_mtime_ns)
                      for p in root.rglob("*") if p.is_file()}
    return report


def test_rename_recovery(work, root):
    # Only the private test database is modified. Simulate loss of the last ledger
    # write after a successful rename without any fault injection in production code.
    db = root / "data/arkiver.sqlite"
    route = "/api/archives/" + str(uuid4())
    data = sample()
    with closing(sqlite3.connect(db)) as conn:
        conn.executescript("""
            CREATE TRIGGER deny_confirmation BEFORE UPDATE OF state ON operations
            WHEN NEW.state='ready' BEGIN SELECT RAISE(ABORT, 'test only'); END;
        """)
    with service(work) as (port, process):
        assert request(port, "PUT", route, data, upload_headers("purchase")) == (503, {"code": "storage"})
        assert request(port, "GET", route) == (409, {"code": "review"})
        with closing(sqlite3.connect(db)) as conn:
            row = conn.execute("SELECT state, relative FROM operations WHERE id=?", (route.split("/")[-1],)).fetchone()
            assert row[0] == "pending" and (root / "projects" / row[1]).read_bytes() == data
        process.kill()
        process.wait(timeout=20)
    with closing(sqlite3.connect(db)) as conn:
        conn.execute("DROP TRIGGER deny_confirmation")
    audit_copy(root, "unresolved_operation")
    with service(work) as (port, _):
        status, result = request(port, "GET", route)
        assert status == 200 and result["state"] == "ready" and result["path"] == row[1]
        assert request(port, "PUT", route, data, upload_headers("purchase")) == (200, result)
        assert len(list((root / "projects").rglob("*.eml"))) == 2
    print("OK: confirmation write blocked after rename, process kill, restart, hash and replay.")


def test_move_recovery(work, root, route, duplicate, data):
    db = root / "data/arkiver.sqlite"
    move = "/api/corrections/" + str(uuid4())
    operation = route.split("/")[-1]
    headers = {**AUTH, "Content-Type": "application/json"}
    with closing(sqlite3.connect(db)) as conn:
        conn.executescript("""
            CREATE TRIGGER deny_move BEFORE UPDATE OF state ON archive_moves
            WHEN NEW.state='moved' BEGIN SELECT RAISE(ABORT, 'test only'); END;
        """)
    with service(work) as (port, process):
        status, preview = request(port, "POST", "/api/corrections/preview",
                                  json.dumps({"operationId": operation}), headers)
        assert status == 200 and preview["current"]["id"] == "design"
        choice = json.dumps({"operationId": operation, "from": "design", "to": "sales",
                             "revision": preview["revision"]})
        assert request(port, "POST", move, choice, headers) == (503, {"code": "storage"})
        assert request(port, "GET", move)[1]["state"] == "pending"
        assert request(port, "GET", route) == (409, {"code": "review"})
        assert request(port, "GET", duplicate) == (409, {"code": "review"})
        with closing(sqlite3.connect(db)) as conn:
            old, new = conn.execute("SELECT source_path,target_path FROM archive_moves WHERE id=?",
                                    (move.split("/")[-1],)).fetchone()
            assert not (root / "projects" / old).exists()
            assert (root / "projects" / new).read_bytes() == data
        process.kill()
        process.wait(timeout=20)
    with closing(sqlite3.connect(db)) as conn:
        conn.execute("DROP TRIGGER deny_move")
    audit_copy(root, "unresolved_move")
    with service(work) as (port, _):
        status, result = request(port, "GET", move)
        assert status == 200 and result["state"] == "moved"
        assert request(port, "POST", move, choice, headers) == (200, result)
        for receipt in (route, duplicate):
            status, item = request(port, "GET", receipt)
            assert status == 200 and item["path"] == new and item["phaseName"] == "1-Salsfase"
        assert len(list((root / "projects").rglob("*.eml"))) == 2
        assert (root / "projects" / new).read_bytes() == data
        assert b"https://files.example.invalid/plan" in (root / "projects" / new).read_bytes()
    with closing(sqlite3.connect(db)) as conn:
        journal = conn.execute("SELECT phase,outcome FROM audit WHERE operation=? ORDER BY rowid",
                               (operation,)).fetchall()
        assert ("design", "ready") in journal and journal[-2:] == [("design", "move_pending"), ("sales", "moved")]
        assert conn.execute("SELECT COUNT(*) FROM archive_moves WHERE state='moved'").fetchone()[0] == 1
    print("OK: move confirmation blocked after rename, kill, restart, both receipts updated, audit, replay, identical EML.")


def test_diagnostics(work, root):
    app = ROOT / "server/bin/Release/net10.0/Arkiver.dll"
    filename = work / "diagnostic-test.json"
    actor = str(uuid4())
    settings = dict(ProjectRoot=str((root / "projects").resolve()), LedgerDirectory=str((root / "data").resolve()),
                    Origin="https://test.invalid", TenantId=str(uuid4()), ClientId=str(uuid4()),
                    ApiId=str(uuid4()), CertificateThumbprint="0" * 40,
                    Grants=[dict(UserId=actor, Projects=[PROJECT], MoveProjects=[PROJECT])])
    filename.write_text(json.dumps(settings))
    db = root / "data/arkiver.sqlite"
    before = sha256(db.read_bytes()).digest()
    response = subprocess.run(["dotnet", str(app), "--diagnose", str(filename.resolve())], cwd=work,
                              capture_output=True, text=True, timeout=30)
    assert response.returncode == 2 and not response.stderr, response.stderr[:250]
    report = json.loads(response.stdout)
    assert report["NeedsAttention"] and report["CertificateExpiresUtc"] is None
    assert not report["Folders"] and report["Ledger"]["Status"] == "ok"
    assert not report["Ledger"]["PendingMoves"] and not report["Ledger"]["Review"]
    assert all(value not in response.stdout for value in [actor, str(root), ".eml", "operator@", "Fjordtunet"])
    assert sha256(db.read_bytes()).digest() == before
    print("OK: local diagnostic CLI, missing certificate, clean ledger, no paths or account IDs, unchanged SQLite.")


def test_pilot_set(work, kit=None):
    # This runs against a second temporary server. Never use the interactive demo's archive.
    work.mkdir(parents=True)
    (work / "wwwroot").mkdir()
    (work / "wwwroot/index.html").write_text("offline pilot test")
    tool = ["dotnet", str(ROOT / "pilot/bin/Release/net10.0/Arkiver.Pilot.dll")]
    if kit is None:
        kit = work / "cases"
        generated = subprocess.run(tool + ["--create", str(kit), PROJECT], capture_output=True, check=True)
        assert json.loads(generated.stdout)["Cases"] == 12
    with (kit / "Resultater.csv").open(encoding="utf-8-sig", newline="") as log:
        rows = list(csv.DictReader(log, delimiter=";"))
    assert len(rows) == 12 and len({(r["Klient"], r["Nett"], r["Mappe"]) for r in rows}) == 12
    phases = {"1-Salsfase": "sales", "2-Prosjekteringsfase": "design", "3-Prosjektinnkjøp": "purchase"}
    seen = set()
    with service(work) as (port, _):
        for number, row in enumerate(rows, 1):
            assert row["ID"] == f"T{number:02d}" and row["Resultat"] == "Ikke testet"
            folder = kit / row["ID"]
            data = (folder / "Eksempel.eml").read_bytes()
            mail = BytesParser(policy=SMTP).parsebytes(data)
            assert not mail.defects and mail["Message-ID"] not in seen
            seen.add(mail["Message-ID"])
            assert mail["Subject"] == (folder / "Emne.txt").read_text(encoding="utf8")
            assert row["Testkode"] in mail["Subject"]
            for part in mail.walk():
                name = part.get_filename()
                if name is None:
                    continue
                assert name in {row["Testkode"] + ext for ext in [".pdf", ".txt", ".png"]}
                assert part.get_payload(decode=True) == (folder / name).read_bytes()
            status, result = request(port, "PUT", "/api/archives/" + str(uuid4()), data, upload_headers(phases[row["Fase"]]))
            assert status == 200 and result["state"] == "ready" and result["phaseName"] == row["Fase"]
    project = next((work.parent / ".local/demo/projects").glob("P22_1087 *"))
    files = list(project.rglob("*.eml"))
    assert len(files) == 12

    def check(expected):
        reply = subprocess.run(tool + ["--check", str(kit), str(project)], capture_output=True, timeout=30)
        assert reply.returncode == expected and not reply.stderr
        report = json.loads(reply.stdout)
        assert not report["OutlookAndNetworkVerified"] and report["Scope"] == "files_only"
        return report

    before = {file: sha256(file.read_bytes()).digest() for file in files}
    assert check(0)["Verified"] == 12
    assert before == {file: sha256(file.read_bytes()).digest() for file in files}
    files[0].write_bytes(b"tampered")
    result = check(2)
    assert result["Verified"] == 11 and not result["AllFilesVerified"]
    print("OK: all 12 pilot messages parsed independently, archived via loopback HTTP and verified read-only.")
    print("OK: corruption reported, 11 of 12 files verified, exit 2. Outlook and network remain unverified.")


def test(work):
    work.mkdir()
    (work / "wwwroot").mkdir()
    (work / "wwwroot/index.html").write_text("local process test")
    root = work.parent / ".local/demo"
    projects = root / "projects"
    data = sample()
    one, two, three = ["/api/archives/" + str(uuid4()) for _ in range(3)]
    with service(work) as (port, process):
        assert request(port,"GET","/api/session",headers={})[0] == 401
        assert request(port,"PUT",one,data,upload_headers(auth=SALES))[0] == 404
        first = interrupt(port, one, data)
        second = interrupt(port, two, data)
        assert request(port,"GET",one,headers=SALES)[0] == 404
        first.close()
        wait_for(lambda: request(port,"GET",one) == (409,{"code":"failed"}), "disconnected request")
        assert request(port,"GET",two) == (409,{"code":"receiving"})
        process.kill()  # Only the isolated child created above. Leave the interactive demo alone.
        process.wait(timeout=20)
        second.close()
        assert list(projects.rglob("*.part"))
    audit_copy(root, "unfinished_part")
    with service(work) as (port, _):
        for route in [one, two]:
            assert request(port,"GET",route) == (409,{"code":"failed"})
        assert not list(projects.rglob("*.part")) and not list(projects.rglob("*.eml"))
        print("OK: overlapping uploads, disconnect, process kill, restart and partial-file cleanup.")
        folder = next(projects.glob("P22_*/2-Prosjekteringsfase"))
        if os.name == "posix" and os.geteuid() != 0:
            mode = folder.stat().st_mode
            try:
                folder.chmod(0o500)
                denied = "/api/archives/" + str(uuid4())
                assert request(port,"PUT",denied,data,upload_headers()) == (503,{"code":"storage"})
                assert request(port,"GET",denied) == (409,{"code":"failed"})
                assert not list(projects.rglob("*.eml"))
                print("OK: real filesystem write denied, no success or partial file.")
            finally:
                folder.chmod(mode)
        # Discard the HTTP acknowledgement after the server commits the operation.
        client = HTTPConnection(HOST, port, timeout=10)
        client.request("PUT",three,data,headers=upload_headers())
        wait_for(lambda: request(port,"GET",three)[0] == 200,"no verified result")
        client.close()
        status, result = request(port,"GET",three)
        assert status == 200 and result["state"] == "ready"
        assert result["phaseName"] == "2-Prosjekteringsfase"
        assert request(port,"GET",three,headers=SALES)[0] == 404
        assert len(list(projects.rglob("*.eml"))) == 1
    backup = work.parent / "restored"
    shutil.copytree(root, backup / ".local/demo")
    other = backup / "host"
    other.mkdir()
    shutil.copytree(work / "wwwroot",other / "wwwroot")
    with service(other) as (port, _):
        assert request(port,"GET",three) == (status,result)
        code, duplicate = request(port,"PUT","/api/archives/" + str(uuid4()), data,upload_headers("sales"))
        assert code == 200 and duplicate["state"] == "duplicate"
        assert duplicate["folderPath"] == result["folderPath"]
        files = list((backup / ".local/demo/projects").rglob("*.eml"))
        assert len(files) == 1 and sha256(files[0].read_bytes()).digest() == sha256(data).digest()
        print("OK: discarded response, offline backup, restore, original folder, hash and duplicate.")
    test_rename_recovery(other, backup / ".local/demo")
    test_move_recovery(other, backup / ".local/demo", three, "/api/archives/" + duplicate["id"], data)
    checked = audit_copy(backup / ".local/demo")
    assert checked["VerifiedFiles"] == 2 and checked["Duplicates"] == 1 and checked["Moves"] == 1
    print("OK: copy audit blocked three interrupted states and passed after recovery, no changes to the files.")
    test_diagnostics(other, backup / ".local/demo")
    logs = (work / "service.log").read_text() + (other / "service.log").read_text()
    with closing(sqlite3.connect(backup / ".local/demo/data/arkiver.sqlite")) as conn:
        logs += str(conn.execute("SELECT * FROM audit").fetchall())
    for marker in ["Fixture local-", "operator@example.invalid", "Prøvemelding", "synthetic.bin",
                   "Bare testdata", "https://files.example.invalid/plan"]:
        assert marker not in logs
    print("OK: test link preserved and no sample credentials, sender, subject, body or attachment name in audit or logs.")


if __name__ == "__main__":
    if not APP.exists() or not __debug__:
        raise SystemExit("Build demo/Demo.csproj in Release and enable Python assertions first.")
    if len(sys.argv) not in (1, 2):
        raise SystemExit("Optional argument: generated pilot case directory")
    with TemporaryDirectory(dir=ROOT / "demo/bin/Release",prefix="pilot-") as tmp:
        test(Path(tmp) / "host")
        test_pilot_set(Path(tmp) / "synthetic" / "host", Path(sys.argv[1]).resolve() if len(sys.argv) == 2 else None)
