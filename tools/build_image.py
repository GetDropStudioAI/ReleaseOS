#!/usr/bin/env python3
"""Build the container image (REOS-223) without CI, and optionally smoke-test it. No push, no registry, no credentials.

    python3 tools/build_image.py [--tag releasemgmt:local]            build only
    python3 tools/build_image.py --smoke                              build, start the container, wait for /healthz, run `migrate --expand-only` inside it
Exit 0 ok, 1 failed, 3 docker daemon not available (nothing was built: say so, do not call it a pass).
"""
from __future__ import annotations
import argparse, shutil, subprocess, sys, time, urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def docker_available() -> bool:
    """True only when a daemon answers; the CLI alone proves nothing."""
    if not shutil.which("docker"):
        return False
    return subprocess.run(["docker", "info"], capture_output=True).returncode == 0


def build(tag: str) -> int:
    return subprocess.run(["docker", "build", "-t", tag, str(ROOT)]).returncode


def smoke(tag: str) -> int:
    name = f"releasemgmt-smoke-{int(time.time())}"
    # Development env so the smoke run needs no TLS certificate or allowed-hosts config; nothing secret is passed.
    run = ["docker", "run", "-d", "--name", name, "-p", "127.0.0.1::6080", "-e", "ASPNETCORE_ENVIRONMENT=Development", tag]
    cid = subprocess.run(run, capture_output=True, text=True)
    if cid.returncode != 0:
        print(cid.stderr, file=sys.stderr); return 1
    try:
        port = subprocess.run(["docker", "port", name, "6080/tcp"], capture_output=True, text=True).stdout.split(":")[-1].strip()
        deadline = time.time() + 90
        while time.time() < deadline:
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{port}/healthz", timeout=3) as r:
                    if r.status == 200:
                        print("healthz 200"); break
            except OSError:
                time.sleep(2)
        else:
            print(subprocess.run(["docker", "logs", name], capture_output=True, text=True).stdout[-3000:], file=sys.stderr)
            print("healthz did not answer 200 within 90 s", file=sys.stderr); return 1
        who = subprocess.run(["docker", "exec", name, "id", "-u"], capture_output=True, text=True).stdout.strip()
        if who in ("", "0"):
            print(f"container runs as uid '{who}', expected non-root", file=sys.stderr); return 1
        # a second, throwaway database: the verb must find db/upgrades in the image and report nothing to do (or apply the chain)
        m = subprocess.run(["docker", "run", "--rm", "-e", "Db__Path=/tmp/smoke.db", tag, "migrate", "--expand-only"], capture_output=True, text=True)
        print(m.stdout, m.stderr)
        if m.returncode != 0:
            print(f"migrate --expand-only exited {m.returncode}", file=sys.stderr); return 1
        return 0
    finally:
        subprocess.run(["docker", "rm", "-f", name], capture_output=True)


def main() -> int:
    ap = argparse.ArgumentParser(); ap.add_argument("--tag", default="releasemgmt:local"); ap.add_argument("--smoke", action="store_true")
    a = ap.parse_args()
    if not docker_available():
        print("docker daemon not available: nothing built", file=sys.stderr); return 3
    rc = build(a.tag)
    return rc if rc or not a.smoke else smoke(a.tag)


if __name__ == "__main__":
    sys.exit(main())
