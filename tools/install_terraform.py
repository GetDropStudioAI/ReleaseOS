#!/usr/bin/env python3
"""Install a pinned Terraform for CI, with no third-party action in the chain (REOS-204).

Downloads terraform_<VERSION>_<os>_<arch>.zip from releases.hashicorp.com, refuses it unless its SHA-256 equals the value pinned below (taken from HashiCorp's
published terraform_<VERSION>_SHA256SUMS for this version), unpacks it into --dest, and appends the folder to $GITHUB_PATH when that variable is set.
Never runs terraform init/plan/apply; tools/infra_audit.py only validates a copy of infra/ with no backend and no credentials.

To change the version: download the new SHA256SUMS from releases.hashicorp.com, replace VERSION and PINS together in one reviewed commit.
"""
from __future__ import annotations

import argparse
import hashlib
import io
import os
import platform
import stat
import sys
import urllib.request
import zipfile
from pathlib import Path

VERSION = "1.17.3"
PINS = {
    "darwin_amd64": "f5dc415ff9368b0856f3c97c90191bf4715f9f9cfcbd6e9c9926515cd1f9f2c4",
    "darwin_arm64": "1ec818694f4905a016f34daf131ea6e8a058d1c8fb031eca3b63a19d1f22d184",
    "linux_amd64": "c020da3e2b9e6ab1484119034bfe4233aa2b1669fc10e2455edded020ccd0510",
    "windows_amd64": "21755094fca331f6e29c07f8cb43fbf2827416ed35798eea32fcf6dade10b1b9",
}


def platform_key() -> str:
    system = {"Darwin": "darwin", "Linux": "linux", "Windows": "windows"}.get(platform.system())
    machine = {"x86_64": "amd64", "AMD64": "amd64", "arm64": "arm64", "aarch64": "arm64"}.get(platform.machine())
    if not system or not machine:
        raise SystemExit(f"unsupported platform {platform.system()} {platform.machine()}")
    return f"{system}_{machine}"


def verify(data: bytes, expected: str) -> None:
    got = hashlib.sha256(data).hexdigest()
    if got != expected:
        raise SystemExit(f"SHA-256 mismatch: expected {expected}, got {got}. Refusing to install.")


def install(data: bytes, key: str, dest: Path) -> Path:
    verify(data, PINS[key])
    dest.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        names = [n for n in z.namelist() if n in ("terraform", "terraform.exe")]
        if not names:
            raise SystemExit("the archive holds no terraform binary")
        z.extract(names[0], dest)
    exe = dest / names[0]
    exe.chmod(exe.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
    return exe


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--dest", default=str(Path(os.environ.get("RUNNER_TEMP", ".")) / "terraform-bin"))
    args = ap.parse_args()
    key = platform_key()
    url = f"https://releases.hashicorp.com/terraform/{VERSION}/terraform_{VERSION}_{key}.zip"
    with urllib.request.urlopen(url, timeout=120) as r:   # noqa: S310 (fixed https URL, hash-pinned below)
        data = r.read()
    exe = install(data, key, Path(args.dest))
    print(f"installed terraform {VERSION} ({key}) at {exe}")
    gh = os.environ.get("GITHUB_PATH")
    if gh:
        with open(gh, "a", encoding="utf-8") as f:
            f.write(str(exe.parent) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
