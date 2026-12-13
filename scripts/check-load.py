"""Offline concurrency and transfer checks against a private demo process. No live configuration."""
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
from http.client import HTTPConnection
from pathlib import Path
from tempfile import TemporaryDirectory
from time import perf_counter, sleep
from uuid import uuid4
import json
import math
import random
import runpy
import sys

helpers = runpy.run_path(str(Path(__file__).with_name("check-interruption.py")))
ROOT, HOST = helpers["ROOT"], helpers["HOST"]
request, headers, service = helpers["request"], helpers["upload_headers"], helpers["service"]
audit = helpers["audit_copy"]
WORKERS = 8
COUNT = 2000
LIMIT = 25 * 1024 * 1024
PHASES = ("sales", "design", "purchase")


def mail(key, size=0):
    raw = (f"From: Load <load@example.invalid>\r\nTo: Pilot <pilot@example.invalid>\r\n"
           f"Message-ID: <{key}@example.invalid>\r\nSubject: P22 1087 Test {key}\r\n"
           "Date: Tue, 24 Nov 2026 07:18:00 +0000\r\nMIME-Version: 1.0\r\n").encode()
    if not size:
        return raw + b"Content-Type: text/plain\r\n\r\nSynthetic only\r\n"
    raw += (b'Content-Type: application/octet-stream; name="load.bin"\r\n'
            b'Content-Disposition: attachment; filename="load.bin"\r\n'
            b'Content-Transfer-Encoding: base64\r\n\r\n')
    # A valid base64 attachment plus a small amount of legal trailing whitespace.
    count, left = divmod(size - len(raw), 78)
    return raw + (b"A" * 76 + b"\r\n") * count + b" " * left


def route():
    return "/api/archives/" + str(uuid4())


def save(port, index):
    entry = route()
    auth = helpers["SALES"]["Authorization"] if index % 3 == 0 else helpers["AUTH"]["Authorization"]
    payload = mail(index)
    start = perf_counter()
    status, result = request(port, "PUT", entry, payload, headers(PHASES[index % 3], auth={"Authorization": auth}))
    elapsed = 1000 * (perf_counter() - start)
    assert status == 200 and result["state"] == "ready", (status, result.get("code"))
    assert result["id"] == entry.rsplit("/", 1)[1]
    return entry, result["path"], sha256(payload).digest(), elapsed, auth


def concurrent(port, projects):
    with ThreadPoolExecutor(max_workers=WORKERS) as pool:
        start = perf_counter()
        rows = list(pool.map(lambda i: save(port, i), range(COUNT)))
        duration = perf_counter() - start
        assert len({r[1] for r in rows}) == COUNT
        assert all(sha256((projects / path).read_bytes()).digest() == digest for _, path, digest, _, _ in rows)
        # Both accounts can use sales. Neither may read the other's operation by UUID.
        for entry, _, _, _, auth in rows[:15]:
            mine = {"Authorization": auth}
            other = helpers["SALES"] if mine == helpers["AUTH"] else helpers["AUTH"]
            assert request(port, "GET", entry, headers=mine)[0] == 200
            assert request(port, "GET", entry, headers=other)[0] == 404
        shared = mail("concurrent")
        results = list(pool.map(lambda i: request(port, "PUT", route(), shared, headers("sales",
            auth=helpers["SALES"] if i % 2 else helpers["AUTH"])), range(32)))
        assert all(status == 200 for status, _ in results)
        assert sum(item["state"] == "ready" for _, item in results) == 1
        assert sum(item["state"] == "duplicate" for _, item in results) == 31
        assert len({item["path"] for _, item in results}) == 1
    times = sorted(row[3] for row in rows)
    return dict(unique=COUNT, workers=WORKERS, users=2, elapsedSeconds=round(duration, 2),
                perSecond=round(COUNT / duration, 1), p50Ms=round(times[math.ceil(COUNT * .5)-1], 1),
                p95Ms=round(times[math.ceil(COUNT * .95)-1], 1), simultaneousCopies=32, sharedFiles=1)


def transfers(port, projects):
    payload = mail("limit", LIMIT)
    assert len(payload) == LIMIT
    status, result = request(port, "PUT", route(), payload, headers())
    assert status == 200 and result["state"] == "ready", (status, result.get("code"))
    assert (projects / result["path"]).read_bytes() == payload
    # Send the over-limit declaration without forcing a 25 MiB request after a rejection.
    too_big = route()
    http = HTTPConnection(HOST, port, timeout=10)
    try:
        http.request("PUT", too_big, headers={**headers(), "Content-Length": str(LIMIT + 1)})
        reply = http.getresponse()
        assert reply.status == 413 and json.loads(reply.read())["code"] == "too_large"
    finally:
        http.close()
    assert request(port, "GET", too_big)[0] == 404

    # Throttle blocks at the source, holding an actual request open while other work continues.
    slow = mail("slow", 512 * 1024)
    entry = route()
    http = HTTPConnection(HOST, port, timeout=15)
    start = perf_counter()
    jitter = random.Random(42)
    try:
        http.putrequest("PUT", entry)
        for key, value in headers().items():
            http.putheader(key, value)
        http.putheader("Content-Length", str(len(slow)))
        http.endheaders()
        for offset in range(0, len(slow), 16384):
            http.send(slow[offset:offset + 16384])
            sleep(jitter.uniform(.025, .1))
            if offset == 65536:
                assert request(port, "GET", entry) == (409, {"code":"receiving"})
                assert request(port, "GET", "/health")[0] == 200
                assert request(port, "PUT", entry, mail("repeat"), headers())[0] == 409
        reply = http.getresponse()
        assert reply.status == 200
        item = json.loads(reply.read())
    finally:
        http.close()
    assert (projects / item["path"]).read_bytes() == slow
    assert request(port, "GET", entry) == (200, item)
    return dict(acceptedBytes=LIMIT, rejectedDeclaredBytes=LIMIT+1, rejection=413,
                throttledBytes=len(slow), throttledSeconds=round(perf_counter() - start, 2),
                jitterMs=[25,100], inFlightReplayRejected=True)


def run():
    assert helpers["APP"].is_file()
    with TemporaryDirectory(dir=ROOT / "demo/bin/Release", prefix="load-") as tmp:
        work = Path(tmp) / "host"
        (work / "wwwroot").mkdir(parents=True)
        (work / "wwwroot/index.html").write_text("isolated")
        archive = work.parent / ".local/demo"
        projects = archive / "projects"
        with service(work) as (port, _):
            performance = concurrent(port, projects)
            transfer = transfers(port, projects)
        result = audit(archive)
        assert result["VerifiedFiles"] == COUNT + 3 and result["Duplicates"] == 31
        assert not list(projects.rglob("*.part"))
        assert b"load@example.invalid" not in (work / "service.log").read_bytes()
        return dict(scope="synthetic_loopback", throughput=performance, transfer=transfer,
                    filesChecked=result["VerifiedFiles"], duplicateReceipts=result["Duplicates"],
                    issues=result["IssueCount"], passed=True)


if __name__ == "__main__":
    if len(sys.argv) != 1 or not __debug__:
        raise SystemExit("Enable Python assertions and pass no arguments.")
    print(json.dumps(run(), indent=2))
