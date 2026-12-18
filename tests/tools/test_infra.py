#!/usr/bin/env python3
"""REOS-204: the infrastructure audit passes on infra/ and fails on each kind of defect it exists to catch (a check that cannot fail proves nothing).

    python3 tests/tools/test_infra.py
"""
from __future__ import annotations

import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import infra_audit  # noqa: E402
import upgrade_audit  # noqa: E402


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

    def mutated_repo(self, relpath: str, old: str, new: str) -> list[infra_audit.Finding]:
        """Like mutated, for rules that read docs/ and src/ too: a temporary repository with copies of infra/ and the two documents and a link to the real source tree."""
        with tempfile.TemporaryDirectory() as d:
            repo = Path(d)
            shutil.copytree(ROOT / "infra", repo / "infra")
            (repo / "docs").mkdir()
            for doc in ("RESIDENCY.md", "QUESTIONS.md"):
                shutil.copy(ROOT / "docs" / doc, repo / "docs" / doc)
            os.symlink(ROOT / "src", repo / "src")
            f = repo / relpath
            text = f.read_text(encoding="utf-8")
            self.assertIn(old, text, f"{relpath} does not contain the text this test mutates")
            f.write_text(text.replace(old, new), encoding="utf-8")   # every occurrence: a vendor named in two cells must vanish from both
            return infra_audit.audit(repo / "infra", repo)

    def test_the_checked_in_infrastructure_is_clean(self):
        self.assertEqual([], [str(f) for f in infra_audit.audit(ROOT / "infra", ROOT)])

    # ------------------------------------------------------------------------------------------------------------------------ logs
    def test_a_log_sink_outside_the_region_or_without_expiry_is_found(self):
        self.assertIn("logs", self.rules(self.mutated("modules/region/main.tf", '"awslogs-region"        = var.aws_region', '"awslogs-region"        = "us-east-1"')))
        self.assertIn("logs", self.rules(self.mutated("modules/region/variables.tf", "default = 90", "default = 0")))
        self.assertIn("logs", self.rules(self.mutated("modules/region/variables.tf", "default = 90", "default = 4000")))
        self.assertIn("logs", self.rules(self.mutated("modules/region/main.tf", 'enabled_cloudwatch_logs_exports     = ["postgresql", "upgrade"]', "")))
        self.assertIn("retention", self.rules(self.mutated("modules/region/main.tf", 'bucket = aws_s3_bucket.this["logs"].id', 'bucket = aws_s3_bucket.this["static"].id')))

    def test_logs_that_leave_the_region_are_found(self):
        for text in ('resource "aws_cloudwatch_log_subscription_filter" "x" {\n  name = "x"\n}\n',
                     'resource "aws_cloudwatch_log_destination" "x" {\n  name = "x"\n}\n',
                     'resource "aws_cloudtrail" "x" {\n  is_multi_region_trail = true\n}\n'):
            self.assertIn("no-cross-region", self.rules(self.mutated("modules/region/main.tf", "", text.replace("\\n", "\n"), append=True)), text)

    # ------------------------------------------------------------------------------------------------------------------------ backups
    def test_backups_without_retention_or_that_copy_out_are_found(self):
        self.assertIn("backups", self.rules(self.mutated("modules/region/variables.tf", "default     = 14", "default     = 1")))
        self.assertIn("backups", self.rules(self.mutated("modules/region/main.tf", 'backup_window                       = "02:00-03:00"', "")))
        self.assertIn("retention", self.rules(self.mutated("modules/region/main.tf", 'bucket = aws_s3_bucket.this["backups"].id', 'bucket = aws_s3_bucket.this["static"].id')))
        self.assertIn("no-cross-region", self.rules(self.mutated("modules/region/main.tf", "", 'resource "aws_db_snapshot_copy" "x" {\n  source_db_snapshot_identifier = "a"\n}\n'.replace("\\n", "\n"), append=True)))

    # ------------------------------------------------------------------------------------------------------------------------ support paths
    def test_a_load_balancer_without_access_logs_in_the_regions_own_bucket_is_found(self):
        main = "modules/region/main.tf"
        f = self.mutated(main, "    enabled = true\n  }\n  tags       = local.tags", "    enabled = false\n  }\n  tags       = local.tags")
        self.assertIn("access-logs", self.rules(f))
        f = self.mutated(main, "logdelivery.elasticloadbalancing.amazonaws.com", "someone.else.example.com")
        self.assertIn("access-logs", self.rules(f))
        f = self.mutated(main, 'bucket = aws_s3_bucket.alb_logs.id\n  rule {\n    id     = "expire-alb-logs"', 'bucket = aws_s3_bucket.this["static"].id\n  rule {\n    id     = "expire-alb-logs"')
        self.assertIn("retention", self.rules(f))
        f = self.mutated(main, "aws_s3_bucket_server_side_encryption_configuration\" \"this\" {\n  for_each = local.buckets\n  bucket   = aws_s3_bucket.this[each.key].id\n  rule {\n    apply_server_side_encryption_by_default {\n      sse_algorithm     = \"aws:kms\"", "aws_s3_bucket_server_side_encryption_configuration\" \"this\" {\n  for_each = local.buckets\n  bucket   = aws_s3_bucket.this[each.key].id\n  rule {\n    apply_server_side_encryption_by_default {\n      sse_algorithm     = \"AES256\"")
        self.assertIn("bucket", self.rules(f), "AES256 is allowed for the alb_logs bucket only")

    @unittest.skipUnless(infra_audit.terraform_binary(), "no terraform/tofu binary on this machine: install one to run the real validate")
    def test_terraform_validate_and_fmt_pass_on_both_environments(self):
        findings, note = infra_audit.terraform_validate(ROOT / "infra")
        if note:
            self.skipTest(note)   # the plugin registry is unreachable: reported as a skip, never as a pass
        self.assertEqual([], [str(x) for x in findings])

    @unittest.skipUnless(infra_audit.terraform_binary(), "no terraform/tofu binary on this machine")
    def test_terraform_validate_finds_a_type_error_the_lint_cannot(self):
        with tempfile.TemporaryDirectory() as d:
            copy = Path(d) / "infra"
            shutil.copytree(ROOT / "infra", copy)
            f = copy / "modules/region/main.tf"
            f.write_text(f.read_text() + '\nresource "aws_sqs_queue" "bad" {\n  nonexistent_argument = 1\n}\n', encoding="utf-8")   # lints clean, fails the provider schema
            findings, note = infra_audit.terraform_validate(copy)
            if note:
                self.skipTest(note)
            self.assertIn("terraform-validate", {x.rule for x in findings})

    def test_a_second_way_in_for_support_is_found(self):
        ssh = 'resource "aws_security_group" "ops" {\n  ingress {\n    from_port   = 22\n    to_port     = 22\n    protocol    = "tcp"\n    cidr_blocks = ["0.0.0.0/0"]\n  }\n}\n'
        self.assertIn("support-path", self.rules(self.mutated("modules/region/main.tf", "", ssh.replace("\\n", "\n"), append=True)))
        self.assertIn("support-path", self.rules(self.mutated("modules/region/main.tf", "", 'resource "aws_instance" "bastion" {\n  ami = "x"\n}\n'.replace("\\n", "\n"), append=True)))
        self.assertIn("support-path", self.rules(self.mutated("modules/region/main.tf", 'StringNotEquals = { "aws:RequestedRegion" = [var.aws_region] }', 'StringNotEquals = { "aws:SourceVpc" = [var.aws_region] }')))

    # ------------------------------------------------------------------------------------------------------------------------ the host configuration of each stack
    def test_a_stack_configuration_that_reaches_the_other_region_is_found(self):
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"Directory": "/mnt/reos/eu/backups"', '"Directory": "/mnt/reos/us/backups"')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"File": "/mnt/reos/eu/logs/releasemgmt-.log"', '"File": "/var/log/releasemgmt-.log"')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"DefaultRegion": "eu"', '"DefaultRegion": "us"')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"ProviderRegions": "eu-central-1,eu-west-1"', '"ProviderRegions": "eu-central-1,us-east-1"')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"RpoSeconds": 1200', '"RpoSeconds": 900')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/us.json", '"SupportRoot": "/mnt/reos/eu/support"', '"SupportRoot": "/mnt/reos/us/support"')))

    # ------------------------------------------------------------------------------------------------------------------------ sub-processor list
    def test_an_email_or_ai_endpoint_outside_the_stacks_region_is_found(self):
        # REOS-222: the EU stack pointing its mail provider at the US host, an AI endpoint no EU entry approves, and two stacks with different endpoint tables
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"ApiBase": "https://api.eu.sendgrid.com"', '"ApiBase": "https://api.sendgrid.com"')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/eu.json", '"Notifications": {', '"Ai": {"Anthropic": {"BaseUrl": "https://api.anthropic.com"}}, "Notifications": {')))
        self.assertIn("stack-config", self.rules(self.mutated("stack-config/us.json", '"SendGrid": "api.sendgrid.com"', '"SendGrid": "mail.example.net"')))

    def test_a_sub_processor_list_that_disagrees_with_the_code_or_the_stack_is_found(self):
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/RESIDENCY.md", "| Jira / ServiceNow / GitHub / Slack / Microsoft 365 |", "| Jira / ServiceNow / Slack / Microsoft 365 |")))
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/RESIDENCY.md", "SendGrid", "Mailgun")))
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/RESIDENCY.md", "`eu-central-1` (Frankfurt)", "`eu-west-3` (Paris)")))
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/RESIDENCY.md", "Off by default in the EU stack (`enable_cdn=false`)", "Used in the EU stack")))
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/RESIDENCY.md", "Open (Q-204e). SMTP to a relay", "Open. SMTP to a relay")))
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/QUESTIONS.md", "### Q-204e:", "### Q-204x:")))
        self.assertIn("subprocessors", self.rules(self.mutated_repo("docs/RESIDENCY.md", "| Amazon Web Services |", "| Hosting |")))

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


class UpgradeScripts(unittest.TestCase):
    """REOS-204: the upgrade scripts are additive and order-safe, which is what makes an online (expand, deploy, contract) migration possible (docs/BLUE_GREEN.md)."""

    @classmethod
    def setUpClass(cls):
        cls.findings, cls.notes = upgrade_audit.audit(ROOT)

    def with_scripts(self, edit):
        """A temporary copy of db/upgrades (and the baseline) that `edit(dir)` may change; returns the audit of the copy."""
        with tempfile.TemporaryDirectory() as d:
            copy = Path(d)
            shutil.copytree(ROOT / "db" / "upgrades", copy / "db" / "upgrades")
            edit(copy / "db" / "upgrades")
            return upgrade_audit.audit(copy)[0]

    def test_the_checked_in_scripts_are_clean_and_the_online_ones_were_judged(self):
        self.assertEqual([], [str(f) for f in self.findings])
        self.assertGreaterEqual(len(self.notes), 8, "scripts 028 and later must each have been applied and compared")

    def test_the_expand_only_verb_and_the_audit_draw_the_online_line_in_the_same_place(self):
        src = (ROOT / "src/ReleaseMgmt.Infrastructure/Persistence/ExpandOnlyMigrator.cs").read_text(encoding="utf-8")
        self.assertIn(f"ExpandOnlyFrom = {upgrade_audit.ONLINE_FROM};", src)

    def test_a_table_rebuild_in_a_new_script_is_found(self):
        def edit(u: Path):
            p = next(u.glob("035_*.sql"))
            p.write_text(p.read_text().replace("COMMIT;", "ALTER TABLE BillingEvents RENAME TO BillingEvents2;\nCOMMIT;", 1))
        self.assertIn("expand-only", {f.rule for f in self.with_scripts(edit)})

    def test_dropping_a_table_a_column_or_an_index_is_found(self):
        for stmt in ("DROP TABLE Notifications;", "DROP INDEX IX_Notifications_User;", "ALTER TABLE Users DROP COLUMN Handle;", "UPDATE Users SET IsActive = 0;", "DELETE FROM Notifications;"):
            def edit(u: Path, stmt=stmt):
                p = next(u.glob("035_*.sql"))
                p.write_text(p.read_text().replace("COMMIT;", stmt + "\nCOMMIT;", 1))
            self.assertTrue(self.with_scripts(edit), stmt)

    def test_a_new_required_column_without_a_default_is_found(self):
        def edit(u: Path):
            p = next(u.glob("035_*.sql"))
            p.write_text(p.read_text().replace("COMMIT;", "ALTER TABLE Users ADD COLUMN Plan TEXT NOT NULL;\nCOMMIT;", 1))
        self.assertTrue({f.rule for f in self.with_scripts(edit)} & {"expand-only", "applies"})

    def test_a_trigger_dropped_and_not_created_again_is_found(self):
        def edit(u: Path):
            p = next(u.glob("035_*.sql"))
            p.write_text(p.read_text().replace("COMMIT;", "DROP TRIGGER trg_Tn_NotificationPreferences_Insert;\nCOMMIT;", 1))
        self.assertIn("expand-only", {f.rule for f in self.with_scripts(edit)})

    def test_scripts_that_do_not_chain_are_found(self):
        def edit(u: Path):
            p = next(u.glob("035_*.sql"))
            p.write_text(p.read_text().replace("20261205050924_Schema,20261205050934_Triggers';   -- CHAIN 1", "20261205050000_Schema,20261205050001_Triggers';   -- CHAIN 1", 1))
        self.assertIn("chain", {f.rule for f in self.with_scripts(edit)})

    def test_a_gap_in_the_numbering_is_found(self):
        self.assertIn("numbering", {f.rule for f in self.with_scripts(lambda u: next(u.glob("033_*.sql")).rename(u / "037_slack.sql"))})

    def test_a_reference_to_a_table_a_later_script_creates_is_found(self):
        def edit(u: Path):
            p = next(u.glob("030_*.sql"))
            p.write_text(p.read_text().replace("COMMIT;", "CREATE INDEX IX_early ON BillingEvents(Id);\nCOMMIT;", 1))
        self.assertIn("refs", {f.rule for f in self.with_scripts(edit)})


if __name__ == "__main__":
    unittest.main(verbosity=2)
