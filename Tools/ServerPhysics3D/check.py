"""Build the native deck kernels, exercise the server and optionally check SS14's catalogue."""

import argparse
import json
import os
import platform
import shutil
import subprocess
import sys
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
NATIVE = ROOT / "Robust.Server/Physics3D/Native"
PROBE = ROOT / "Tools/ServerPhysics3D"
MANIFEST = "https://robust-builds.cdn.spacestation14.com/manifest.json"


def check_catalog():
    version = ET.parse(ROOT / "MSBuild/Robust.Engine.Version.props").findtext(".//Version")
    with urllib.request.urlopen(MANIFEST, timeout=30) as resp:
        catalog = json.load(resp)
    release = catalog.get(version)
    if not release or release.get("insecure") is not False:
        raise RuntimeError(f"Check launcher support and upstream security fixes for {version}")
    for rid in ("win-x64", "linux-x64"):
        entry = release["platforms"][rid]
        if not entry.get("sig") or not entry.get("sha256"):
            raise RuntimeError(f"Missing official client metadata for {rid}")
    print(f"Launcher catalogue accepts {version}. This does not verify a hub listing.")


def build():
    if platform.machine().lower() not in ("amd64", "x86_64") or sys.platform not in ("linux", "win32"):
        raise RuntimeError("The native server module currently supports Windows x64 and Linux x64.")
    target = NATIVE / "target"
    for action in ("test", "build"):
        subprocess.run(
            ["cargo", action, "--release", "--offline", "--locked", "--target-dir", target],
            cwd=NATIVE,
            check=True,
        )
    name = "p_deck_sections.dll" if os.name == "nt" else "libp_deck_sections.so"
    return target / "release" / name


def verify(lib):
    subprocess.run(
        ["dotnet", "build", "ServerProbe.csproj", "-c", "Release", "-m:3", "-p:RobustILLink=false", "-v:q"],
        cwd=PROBE,
        check=True,
    )
    dest = PROBE / "bin/Release/net10.0"
    shutil.copy2(lib, dest / lib.name)
    for mode in ("off", "verify", "on"):
        subprocess.run(
            ["dotnet", dest / "Robust.Benchmarks.dll"],
            cwd=ROOT,
            check=True,
            env={**os.environ, "P_DECK_RUST": mode},
        )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--catalog", action="store_true", help="Also check current launcher compatibility metadata."
    )
    parser.add_argument("--catalog-only", action="store_true")
    parser.add_argument(
        "--build-only", action="store_true", help="Run Rust tests and build just the server library."
    )
    args = parser.parse_args()
    if args.catalog or args.catalog_only:
        check_catalog()
    if not args.catalog_only:
        library = build()
        if not args.build_only:
            verify(library)
        print(library)
