"""Inspect the three locally generated packages and their matching rehearsal, without running Windows."""
from hashlib import sha256
from html.parser import HTMLParser
from pathlib import Path, PurePosixPath
from xml.etree import ElementTree
from zipfile import ZipFile
import csv
import json
import re
import struct
import sys

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "artifacts"


def digest(data):
    return sha256(data).hexdigest().upper()


def inspect_zip(archive):
    path = Path(archive.filename)
    checksum, name = Path(str(path) + ".sha256").read_text(encoding="ascii").strip().split("  ")
    assert path.name == name and digest(path.read_bytes()) == checksum
    assert archive.testzip() is None
    entries = archive.namelist()
    assert len(entries) == len({f.casefold() for f in entries})
    for item in entries:
        relative = PurePosixPath(item)
        assert not relative.is_absolute() and ".." not in relative.parts and not re.search(r"[:\\]", item)
        assert not re.search(r"(^|/)(Demo\.|\.local/)|\.(pfx|pem|key|local\.json|(?:sqlite3?|db)(?:-wal|-journal|-shm)?)$", item, re.I), item
    print(f"{name} · {len(entries)} entries · SHA-256 and CRC OK · {checksum}")


def windows(archive, program, version):
    base = "win-x64/" + program
    configuration = json.loads(archive.read(base + ".runtimeconfig.json"))["runtimeOptions"]
    included = {f["name"]: f["version"] for f in configuration["includedFrameworks"]}
    assert set(included) == {"Microsoft.AspNetCore.App", "Microsoft.NETCore.App"}
    assert len(set(included.values())) == 1
    dependencies = json.loads(archive.read(base + ".deps.json"))
    target = dependencies["runtimeTarget"]["name"]
    assert target.endswith("/win-x64")
    libraries = dependencies["targets"][target]
    assert f"{program}/{version}" in libraries
    files = {PurePosixPath(name).name for package in libraries.values()
             for group in ("native", "runtime") for name in package.get(group, {})}
    assert files and all(archive.getinfo("win-x64/" + name).file_size > 0 for name in files)
    assert {f for f in archive.namelist() if f.lower().endswith(".exe")} == {
        base + ".exe", "win-x64/createdump.exe"}
    for name in (base + ".exe", "win-x64/createdump.exe", "win-x64/e_sqlite3.dll"):
        binary = archive.read(name)
        assert binary[:2] == b"MZ"
        offset, = struct.unpack_from("<I", binary, 60)
        assert binary[offset:offset + 6] == b"PE\0\0\x64\x86"
    print(f"{program} {version} · PE x64 · .NET {included['Microsoft.NETCore.App']} · {len(files)} dependencies OK")


class Guide(HTMLParser):
    def __init__(self):
        super().__init__()
        self.links = []

    def handle_starttag(self, tag, attrs):
        assert tag not in ("script", "form", "iframe", "object", "embed")
        for name, value in attrs:
            assert not name.startswith("on") and name != "src"
            if name == "href":
                self.links.append(value)


def compare_cases(pilot, cases, report):
    files = set(cases.namelist())
    assert {f[6:] for f in pilot.namelist() if f.startswith("Cases/")} == files
    assert all(cases.read(f) == pilot.read("Cases/" + f) for f in files)
    assert all(PurePosixPath(f).suffix.lower() in (".html", ".json", ".csv", ".eml", ".pdf", ".png", ".txt")
               or f == "SHA256SUMS" for f in files)
    assert json.loads(cases.read("series.json"))["Run"] == report["series"]
    guide = Guide()
    guide.feed(cases.read("Start.html").decode("utf8"))
    assert guide.links and set(guide.links) <= files
    hashed = set()
    for row in cases.read("SHA256SUMS").decode("ascii").splitlines():
        checksum, path = row.split("  ")
        assert path not in hashed and digest(cases.read(path)) == checksum
        hashed.add(path)
    assert hashed == {f for f in files if "/" in f}
    rows = list(csv.DictReader(cases.read("Resultater.csv").decode("utf-8-sig").splitlines(), delimiter=";"))
    assert len(rows) == len(report["cases"]) == 12
    assert len({(r["Klient"], r["Nett"], r["Mappe"]) for r in rows}) == 12
    for row, result in zip(rows, report["cases"]):
        assert row["ID"] == result["id"] and row["Fase"] == result["phase"]
        assert row["Resultat"] == "Ikke testet" and not row["Operasjons-ID"]
        assert len(cases.read(row["ID"] + "/Eksempel.eml")) == result["size"]
        pdf = cases.read(row["ID"] + "/" + row["Testkode"] + ".pdf")
        assert pdf.startswith(b"%PDF-") and row["Testkode"].encode("ascii") in pdf
    print(f"Series {report['series']} · identical kits · {len(hashed)} hashes · {len(guide.links)} links · 12 untouched rows OK")


def verify(stamp):
    prefix = OUTPUT / ("Arkiver-Rehearsal-" + stamp)
    report = json.loads(prefix.with_suffix(".json").read_text(encoding="utf8"))
    html = prefix.with_suffix(".html").read_text(encoding="utf8")
    assert report["scope"] == "synthetic_loopback" and report["passed"] and report["matrixUnchanged"]
    assert report["series"] in html and report["version"] in html
    assert report["filesVerified"] == report["uploaded"] == 12 and report["recoveredReceipts"] == 13
    assert report["moves"] == 2 and report["duplicates"] == 1 and report["damagedCopy"]["hashMismatch"] == 1
    assert not any(report[k] for k in ("realOutlookVerified","entraVerified","clientNetworkVerified","serviceAccountVerified"))
    page = Guide()
    page.feed(html)
    assert not page.links
    with ZipFile(OUTPUT / f"Arkiver-ARE-win-x64-{stamp}.zip") as service, \
            ZipFile(OUTPUT / f"Arkiver-Pilot-win-x64-{stamp}.zip") as pilot, \
            ZipFile(OUTPUT / f"Arkiver-Cases-{stamp}.zip") as cases:
        for archive in (service, pilot, cases):
            inspect_zip(archive)
        windows(service, "Arkiver", report["version"])
        windows(pilot, "Arkiver.Pilot", report["version"])
        for file in ("Arkiver.dll", "MimeKit.Core.dll", "e_sqlite3.dll"):
            assert pilot.read("win-x64/" + file) == service.read("win-x64/" + file)
        assert not any("Cases/" in f or f.endswith(".eml") or "Arkiver.Pilot" in f for f in service.namelist())
        assert not any("wwwroot/" in f or f.endswith("Manage-Arkiver.ps1") for f in pilot.namelist())
        assert b"Fixture local-" not in service.read("win-x64/wwwroot/app.js")
        assert b"--audit-copy" in pilot.read("PILOT_TOOL.md")
        assert not any("Arkiver.Lab" in name for archive in (service, pilot, cases) for name in archive.namelist())
        if tuple(map(int, report["version"].split("."))) >= (0, 8, 0):
            assert b"--validate-settings" in service.read("New-ArkiverConfig.ps1")
        settings = json.loads(service.read("settings.example.json"))
        assert not any(grant.get("MoveProjects") for grant in settings["Grants"])
        manifest = ElementTree.fromstring(service.read("manifest.xml"))
        assert manifest.findtext("{*}Permissions") == "ReadItem"
        assert manifest.findtext(".//{*}SupportsPinning") == "true"
        manifest_version = manifest.findtext("{*}Version")
        assert manifest_version.encode("ascii") in service.read("ClientChecks.ps1")
        print(f"Shared libraries identical · moves off · manifest {manifest_version} · ReadItem · SupportsPinning")
        compare_cases(pilot, cases, report)


if __name__ == "__main__":
    if not __debug__ or len(sys.argv) != 2 or not re.fullmatch(r"\d{8}-\d{6}", sys.argv[1]):
        raise SystemExit("Run with Python assertions enabled and the package timestamp YYYYMMDD-HHMMSS.")
    verify(sys.argv[1])
