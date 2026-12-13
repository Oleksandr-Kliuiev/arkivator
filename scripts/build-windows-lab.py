"""Build two local Windows test launchers against the libraries of already published releases."""
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZipFile, ZIP_DEFLATED
import json
import os
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "scripts/windows/Arkiver.Lab.csproj"


def build(archive, source, legacy):
    label = "legacy" if legacy else "current"
    original = "Arkiver.Pilot" if legacy else "Arkiver"
    deps = json.loads((source / (original + ".deps.json")).read_bytes())
    target = deps["runtimeTarget"]["name"]
    packages = deps["targets"][target]
    version = next(name.split("/")[1] for name in packages if name.startswith("Arkiver/"))
    if not target.endswith("/win-x64") or (version == "0.7.0") != legacy:
        raise ValueError("Expected published win-x64 trees for the previous pilot (0.7.0) and the current service")
    cache = os.environ.get("NUGET_PACKAGES") or str(Path.home() / ".nuget/packages")
    with TemporaryDirectory() as output:
        command = ["dotnet", "build", str(PROJECT), "-t:Rebuild", "-c", "Release", "-o", output,
                   "-p:Payload=" + str(source), "-p:RestoreSources=" + cache, "-p:Legacy=" + str(legacy).lower(),
                   "-p:RuntimeFrameworkVersion=10.0.16", "-p:DebugType=None"]
        subprocess.run(command, check=True, cwd=ROOT)
        for ext in ("dll", "exe"):
            name = "Arkiver.Lab." + ext
            archive.write(Path(output) / name, label + "/" + name)
    # The test uses the exact application runtime and dependency set, plus a separate entry point.
    name = "Arkiver.Lab/1.0.0"
    deps["libraries"][name] = {"type": "project", "serviceable": False, "sha512": ""}
    packages[name] = {"dependencies": {original: version}, "runtime": {"Arkiver.Lab.dll": {}}}
    archive.writestr(label + "/Arkiver.Lab.deps.json", json.dumps(deps))
    archive.write(source / (original + ".runtimeconfig.json"), label + "/Arkiver.Lab.runtimeconfig.json")


if __name__ == "__main__":
    if len(sys.argv) != 4:
        raise SystemExit("Expected directories of previous pilot and current server, followed by new output ZIP")
    with ZipFile(sys.argv[3], "x", compression=ZIP_DEFLATED) as lab:
        build(lab, Path(sys.argv[1]).resolve(), True)
        build(lab, Path(sys.argv[2]).resolve(), False)
