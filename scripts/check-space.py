"""Exercise actual disk pressure in a disposable, strictly bounded macOS disk image."""
from http.client import HTTPConnection
from pathlib import Path
from tempfile import TemporaryDirectory
import json
import os
import runpy
import shutil
import subprocess
import sys

load = runpy.run_path(str(Path(__file__).with_name("check-load.py")))
test = load["helpers"]
MIB = 1024 * 1024


def pressure(volume, leave):
    # No writes if the mount disappeared or is a normal-sized host volume.
    info = shutil.disk_usage(volume)
    if (not os.path.ismount(volume) or volume.stat().st_dev == volume.parent.stat().st_dev
            or not (16 * MIB <= info.total <= 100 * MIB)):
        raise RuntimeError("Expected the mounted test image only")
    amount = info.free - leave
    if not (0 < amount <= 96 * MIB):
        raise RuntimeError("Unexpected free space")
    item = volume / "test-occupancy.bin"
    with item.open("xb") as stream:
        while amount:
            chunk = min(amount, MIB)
            stream.write(b"x" * chunk)
            amount -= chunk
        stream.flush()
        os.fsync(stream.fileno())
    return item


def check(mount):
    work = mount / "host"
    (work / "wwwroot").mkdir(parents=True)
    (work / "wwwroot/index.html").write_text("local test")
    archive = mount / ".local/demo"
    with test["service"](work) as (port, _):
        send = load["headers"]()
        entry = load["route"]()
        payload = load["mail"]("space")
        occupied = pressure(mount, 9 * MIB)
        try:
            assert test["request"](port, "PUT", entry, payload, send) == (507, {"code": "storage_low"})
            assert test["request"](port, "GET", entry)[0] == 404
            assert not list(archive.rglob("*.part"))
        finally:
            occupied.unlink()
        status, item = test["request"](port, "PUT", entry, payload, send)
        assert status == 200 and item["state"] == "ready"
        large = load["mail"]("full", 6 * MIB)
        interrupted = load["route"]()
        connection = HTTPConnection(test["HOST"], port, timeout=15)
        try:
            connection.putrequest("PUT", interrupted)
            for key, value in send.items():
                connection.putheader(key, value)
            connection.putheader("Content-Length", str(len(large)))
            connection.endheaders()
            connection.send(large[:65536])
            test["wait_for"](lambda: test["request"](port, "GET", interrupted) == (409, {"code":"receiving"}),
                             "not receiving")
            occupied = pressure(mount, MIB)
            try:
                try:
                    connection.send(large[65536:])
                    response = connection.getresponse()
                    assert response.status == 503, response.status
                except (ConnectionResetError, BrokenPipeError):
                    # A server may close a connection before all 6 MiB have arrived.
                    pass
                test["wait_for"](lambda: test["request"](port, "GET", interrupted) == (409, {"code":"failed"}),
                                 "disk-full operation was not rejected")
                assert len(list(archive.rglob("*.eml"))) == 1
            finally:
                occupied.unlink()
        finally:
            connection.close()
    with test["service"](work) as (port, _):
        assert test["request"](port, "GET", entry) == (200, item)
        assert test["request"](port, "GET", interrupted) == (409, {"code":"failed"})
        assert not list(archive.rglob("*.part"))
        assert test["request"](port, "PUT", load["route"](), large, send)[0] == 200
    result = test["audit_copy"](archive)
    assert result["VerifiedFiles"] == 2 and result["FailedUploads"] == 1
    return {"imageMiB":96, "beforeUpload":507, "midTransfer":"failed", "afterRestart":"ready",
            "verifiedFiles":2, "partialFiles":0, "passed":True}


def run():
    with TemporaryDirectory(dir=load["ROOT"] / "demo/bin/Release", prefix="space-") as temp:
        image = Path(temp) / "test.dmg"
        mount = Path(temp) / "mounted"
        mount.mkdir()
        subprocess.run(["hdiutil", "create", "-quiet", "-size", "96m", "-fs", "HFS+", "-volname",
                        "ArkiverSynthetic", "-layout", "NONE", str(image)], check=True, timeout=45)
        subprocess.run(["hdiutil", "attach", "-quiet", "-nobrowse", "-mountpoint", str(mount),
                        str(image)], check=True, timeout=45)
        try:
            return check(mount)
        finally:
            subprocess.run(["hdiutil", "detach", "-quiet", str(mount)], check=True, timeout=45)


if __name__ == "__main__":
    if sys.platform != "darwin" or not __debug__ or len(sys.argv) != 1:
        raise SystemExit("Run on macOS with assertions enabled and no arguments.")
    print(json.dumps(run(), indent=2))
