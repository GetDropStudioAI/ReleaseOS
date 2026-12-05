#!/usr/bin/env python3
"""REOS-204: the infrastructure audit passes on infra/ and fails on each kind of defect it exists to catch (a check that cannot fail proves nothing).

    python3 tests/tools/test_infra.py
"""
from __future__ import annotations

import shutil
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import infra_audit  # noqa: E402


class InfraAudit(unittest.TestCase):
    def mutated(self, relpath: str, old: str, new: str, append: bool = False) -> list[infra_audit.Finding]:
        with tempfile.TemporaryDirectory() as d:
            copy = Path(d) / "infra"
            shutil.copytree(ROOT / "infra", copy)
            f = copy / relpath
            text = f.read_text(encoding="utf-8")
            if append:
                text += "\n" + new
            else:
                self.assertIn(old, text, f"{relpath} does not contain the text this test mutates")
                text = text.replace(old, new, 1)
            f.write_text(text, encoding="utf-8")
            return infra_audit.audit(copy)

    def rules(self, findings) -> set[str]:
        return {f.rule for f in findings}

    def test_the_checked_in_infrastructure_is_clean(self):
        self.assertEqual([], [str(f) for f in infra_audit.audit(ROOT / "infra")])

    def test_a_us_region_in_the_eu_stack_is_found(self):
        self.assertIn("region-default", self.rules(self.mutated("envs/eu/main.tf", 'default = "eu-central-1"', 'default = "us-east-1"')))
        self.assertIn("region-literal", self.rules(self.mutated("envs/eu/main.tf", 'tags = { ResidencyZone = "eu" }', 'tags = { ResidencyZone = "eu", Mirror = "us-east-1" }')))

    def test_the_eu_state_backend_in_the_us_is_found(self):
        self.assertIn("state-region", self.rules(self.mutated("envs/eu/backend.hcl.example", 'region = "eu-central-1"', 'region = "us-east-1"')))

    def test_a_second_provider_or_an_alias_is_found(self):
        extra = 'provider "aws" {\n  alias  = "dr"\n  region = "var.aws_region"\n}\n'
        self.assertIn("one-provider", self.rules(self.mutated("envs/eu/main.tf", "", extra, append=True)))
        self.assertIn("no-cross-region", self.rules(self.mutated("envs/eu/main.tf", "", extra, append=True)))

    def test_every_cross_region_copy_is_found(self):
        for text in ('resource "aws_s3_bucket_replication_configuration" "x" {\n  bucket = "b"\n}\n',
                     'resource "aws_db_instance_automated_backups_replication" "x" {\n  source_db_instance_arn = "a"\n}\n',
                     'resource "aws_kms_replica_key" "x" {\n  primary_key_arn = "a"\n}\n',
                     'resource "aws_db_instance" "r" {\n  replicate_source_db = "a"\n}\n'):
            self.assertIn("no-cross-region", self.rules(self.mutated("modules/region/main.tf", "", text, append=True)), text)
        self.assertIn("no-cross-region", self.rules(self.mutated("modules/region/main.tf", "multi_region            = false", "multi_region            = true")))
        self.assertIn("no-cross-region", self.rules(self.mutated("modules/region/main.tf", 'scope = "REGIONAL"', 'scope = "CLOUDFRONT"')))

    def test_a_module_that_names_a_region_is_found(self):
        self.assertIn("module-names-region", self.rules(self.mutated("modules/region/main.tf", 'Application   = "releaseos"', 'Application   = "releaseos-eu-west-1"')))

    def test_an_unencrypted_or_single_az_database_is_found(self):
        self.assertIn("database", self.rules(self.mutated("modules/region/main.tf", "multi_az                            = true", "multi_az                            = false")))
        self.assertIn("database", self.rules(self.mutated("modules/region/main.tf", "storage_encrypted                   = true", "storage_encrypted                   = false")))
        self.assertIn("database", self.rules(self.mutated("modules/region/main.tf", "publicly_accessible                 = false", "publicly_accessible                 = true")))

    def test_a_public_or_unencrypted_bucket_is_found(self):
        self.assertIn("bucket", self.rules(self.mutated("modules/region/main.tf", "block_public_acls       = true", "block_public_acls       = false")))
        self.assertIn("bucket", self.rules(self.mutated("modules/region/main.tf", 'sse_algorithm     = "aws:kms"', 'sse_algorithm     = "AES256"')))

    def test_a_missing_zone_guard_is_found(self):
        self.assertIn("zone-guard", self.rules(self.mutated("modules/region/main.tf", "startswith(var.aws_region, local.zone_prefix)", "true")))

    def test_broken_syntax_is_found(self):
        self.assertIn("syntax", self.rules(self.mutated("modules/region/outputs.tf", 'output "residency_zone" {', 'output "residency_zone" {{')))
        self.assertIn("syntax", self.rules(self.mutated("modules/region/outputs.tf", 'value = var.residency_zone', 'value = "var.residency_zone')))


if __name__ == "__main__":
    unittest.main(verbosity=2)
