#!/usr/bin/env python3
"""The Terraform installer refuses anything that is not the pinned archive (REOS-204). Offline: no download."""
import hashlib
import io
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
import install_terraform as it  # noqa: E402


def zip_with(name: str, content: bytes) -> bytes:
    b = io.BytesIO()
    with zipfile.ZipFile(b, "w") as z:
        z.writestr(name, content)
    return b.getvalue()


class InstallTerraformTests(unittest.TestCase):
    def test_every_platform_has_a_sha256_pin(self):
        for k, v in it.PINS.items():
            self.assertRegex(v, r"^[0-9a-f]{64}$", k)
        self.assertIn(it.platform_key(), it.PINS)

    def test_a_tampered_archive_is_refused_and_nothing_is_written(self):
        key = it.platform_key()
        with tempfile.TemporaryDirectory() as d:
            with self.assertRaises(SystemExit) as cm:
                it.install(zip_with("terraform", b"not terraform"), key, Path(d) / "bin")
            self.assertIn("mismatch", str(cm.exception))
            self.assertFalse((Path(d) / "bin").exists())

    def test_a_matching_archive_is_unpacked_and_executable(self):
        key = it.platform_key()
        data = zip_with("terraform", b"#!/bin/sh\necho ok\n")
        saved = dict(it.PINS)
        try:
            it.PINS[key] = hashlib.sha256(data).hexdigest()
            with tempfile.TemporaryDirectory() as d:
                exe = it.install(data, key, Path(d) / "bin")
                self.assertTrue(exe.exists())
        finally:
            it.PINS.clear(); it.PINS.update(saved)

    def test_an_archive_without_a_binary_is_refused(self):
        key = it.platform_key()
        data = zip_with("README.txt", b"x")
        saved = dict(it.PINS)
        try:
            it.PINS[key] = hashlib.sha256(data).hexdigest()
            with tempfile.TemporaryDirectory() as d:
                with self.assertRaises(SystemExit):
                    it.install(data, key, Path(d) / "bin")
        finally:
            it.PINS.clear(); it.PINS.update(saved)


if __name__ == "__main__":
    unittest.main()
