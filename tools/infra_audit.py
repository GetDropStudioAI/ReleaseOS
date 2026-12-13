#!/usr/bin/env python3
"""Offline audit of the infrastructure code under infra/ (REOS-204). No cloud API, no credentials, no network, nothing applied.

    python3 tools/infra_audit.py [infra-dir]        exit 0 = clean, 1 = findings

This is NOT `terraform validate`: Terraform could not be installed in the build environment (a binary download was refused), so nothing here type-checks
provider schemas. It does two things Terraform does not:
  1. a structural lint: balanced braces, brackets, parentheses and quotes in every .tf file, and every resource / variable / output block well-formed;
  2. the residency and safety audit, as rules over the parsed blocks:
       - each environment (infra/envs/<zone>) has exactly one aws provider, with no alias, whose region is its own zone's;
       - no region literal of another zone appears anywhere in that environment, and the modules name no region at all;
       - nothing that would copy data to another region exists: bucket replication, cross-region backup replication, KMS or secret replicas,
         global tables or datastores, a CloudFront-scope WAF (only creatable in us-east-1), cross-region backup copies;
       - stores are encrypted and private: buckets (public-access block, KMS encryption, versioning), the database (encrypted, Multi-AZ, backups,
         deletion protection, not public), cache, queues, secrets, logs, KMS rotation.
Run `terraform fmt -check` and `terraform validate` with the real binary wherever it is available; this audit is the part that needs no provider plugins.
"""
from __future__ import annotations

import re
import sys
from dataclasses import dataclass
from pathlib import Path

ZONES = ("us", "eu")
REGION_RE = re.compile(r"\b(?:us|eu|ap|sa|ca|me|af|il|mx)-(?:north|south|east|west|central|northeast|southeast|southwest|northwest)-\d\b")
FORBIDDEN_TYPES = {
    "aws_s3_bucket_replication_configuration": "bucket replication copies objects to another bucket, usually in another region",
    "aws_db_instance_automated_backups_replication": "copies automated database backups to another region",
    "aws_kms_replica_key": "a KMS replica key lives in another region",
    "aws_kms_replica_external_key": "a KMS replica key lives in another region",
    "aws_dynamodb_global_table": "a global table has a replica in every listed region",
    "aws_elasticache_global_replication_group": "a global datastore has a member in another region",
    "aws_rds_global_cluster": "a global database has a secondary cluster in another region",
    "aws_ecr_replication_configuration": "copies images to another region",
    "aws_backup_region_settings": "cross-region backup settings",
    "aws_s3_bucket_replication": "bucket replication",
}
FORBIDDEN_TEXT = [
    (re.compile(r"\breplicate_source_db\b"), "a read replica is a copy of the data (in this module's design, none exists)"),
    (re.compile(r"\bmulti_region\s*=\s*true\b"), "a multi-region KMS key has replicas elsewhere"),
    (re.compile(r"^\s*replica\s*\{", re.M), "a replica block copies a secret to another region"),
    (re.compile(r"^\s*copy_action\s*\{", re.M), "a backup copy action copies recovery points to another vault, usually in another region"),
    (re.compile(r'scope\s*=\s*"CLOUDFRONT"'), "a CloudFront-scope WAF ACL can only be created in us-east-1"),
    (re.compile(r"^\s*alias\s*=", re.M), "a provider alias is how a second region would enter a stack"),
]


@dataclass(frozen=True)
class Finding:
    rule: str
    where: str
    message: str

    def __str__(self) -> str:
        return f"FINDING [{self.rule}] {self.where}: {self.message}"


def strip(text: str) -> str:
    """Remove comments (# // /* */) while keeping strings, so brace counting ignores them. Heredocs are not used in this code base."""
    out, i, n = [], 0, len(text)
    while i < n:
        c = text[i]
        if c == '"':
            j = i + 1
            while j < n and text[j] != '"':
                if text[j] == "\\":
                    j += 1
                j += 1
            out.append(text[i : j + 1]); i = j + 1
        elif c == "#" or text.startswith("//", i):
            while i < n and text[i] != "\n":
                i += 1
        elif text.startswith("/*", i):
            j = text.find("*/", i + 2)
            i = n if j < 0 else j + 2
        else:
            out.append(c); i += 1
    return "".join(out)


def balanced(text: str, name: str) -> list[Finding]:
    """Braces, brackets and parentheses balance outside strings (interpolation ${...} inside a string is skipped with the string); a string must close."""
    stack, i, n, f = [], 0, len(text), []
    pairs = {")": "(", "]": "[", "}": "{"}
    line = 1
    while i < n:
        c = text[i]
        if c == "\n":
            line += 1
        if c == '"':
            j = i + 1
            while j < n and text[j] != '"':
                if text[j] == "\\":
                    j += 1
                elif text[j] == "\n":
                    f.append(Finding("syntax", f"{name}:{line}", "a string is not closed on its line")); return f
                j += 1
            if j >= n:
                f.append(Finding("syntax", f"{name}:{line}", "a string is not closed")); return f
            i = j + 1; continue
        if c in "([{":
            stack.append((c, line))
        elif c in ")]}":
            if not stack or stack[-1][0] != pairs[c]:
                f.append(Finding("syntax", f"{name}:{line}", f"unbalanced '{c}'")); return f
            stack.pop()
        i += 1
    if stack:
        f.append(Finding("syntax", f"{name}:{stack[-1][1]}", f"'{stack[-1][0]}' is never closed"))
    return f


BLOCK_HEAD = re.compile(r'^(resource|data|variable|output|provider|module|terraform|locals)\b((?:\s+"[^"]*")*)\s*\{', re.M)


@dataclass
class Block:
    kind: str
    labels: list[str]
    body: str
    file: str

    @property
    def type(self) -> str:
        return self.labels[0] if self.labels else ""

    @property
    def name(self) -> str:
        return ".".join(self.labels)


def blocks_of(text: str, file: str) -> list[Block]:
    result = []
    for m in BLOCK_HEAD.finditer(text):
        start = m.end()
        depth, i, n = 1, start, len(text)
        while i < n and depth:
            c = text[i]
            if c == '"':
                i += 1
                while i < n and text[i] != '"':
                    i += 2 if text[i] == "\\" else 1
            elif c == "{":
                depth += 1
            elif c == "}":
                depth -= 1
            i += 1
        labels = re.findall(r'"([^"]*)"', m.group(2))
        result.append(Block(m.group(1), labels, text[start : i - 1], file))
    return result


def attr(body: str, name: str) -> str | None:
    """Value text of a top-level-ish `name = value` line (first match)."""
    m = re.search(rf"^\s*{re.escape(name)}\s*=\s*(.+?)\s*$", body, re.M)
    return m.group(1) if m else None


def load(root: Path) -> tuple[list[Finding], dict[Path, str], list[Block]]:
    findings, texts, blocks = [], {}, []
    files = sorted(root.rglob("*.tf"))
    if not files:
        findings.append(Finding("files", str(root), "no .tf files found"))
    for f in files:
        raw = f.read_text(encoding="utf-8")
        text = strip(raw)
        texts[f] = text
        findings += balanced(text, str(f.relative_to(root)))
        blocks += blocks_of(text, str(f.relative_to(root)))
    return findings, texts, blocks


def zone_of(path: Path, root: Path) -> str | None:
    parts = path.relative_to(root).parts
    return parts[1] if len(parts) > 2 and parts[0] == "envs" and parts[1] in ZONES else None


def audit(root: Path) -> list[Finding]:
    findings, texts, blocks = load(root)
    if any(f.rule == "files" for f in findings):
        return findings

    # ------------------------------------------------------------------------------------------------------------------------ residency
    for zone in ZONES:
        env = root / "envs" / zone
        if not env.is_dir():
            findings.append(Finding("env-present", f"envs/{zone}", "the environment directory is missing")); continue
        env_blocks = [b for b in blocks if b.file.replace("\\", "/").startswith(f"envs/{zone}/")]
        providers = [b for b in env_blocks if b.kind == "provider"]
        aws = [b for b in providers if b.type == "aws"]
        if len(providers) != 1 or len(aws) != 1:
            findings.append(Finding("one-provider", f"envs/{zone}", f"expected exactly one provider block (aws), found {len(providers)}"))
        elif (attr(aws[0].body, "region") or "") != "var.aws_region":
            findings.append(Finding("provider-region", f"envs/{zone}", "the aws provider's region must be var.aws_region"))
        region_var = next((b for b in env_blocks if b.kind == "variable" and b.type == "aws_region"), None)
        if region_var is None:
            findings.append(Finding("region-variable", f"envs/{zone}", "variable aws_region is missing"))
        else:
            default = (attr(region_var.body, "default") or "").strip('"')
            if not default.startswith(f"{zone}-"):
                findings.append(Finding("region-default", f"envs/{zone}", f"aws_region defaults to '{default}', outside the {zone} zone"))
            if "validation" not in region_var.body or f'startswith(var.aws_region, "{zone}-")' not in region_var.body:
                findings.append(Finding("region-validation", f"envs/{zone}", f"aws_region must carry a validation that it starts with '{zone}-'"))
        mod = next((b for b in env_blocks if b.kind == "module"), None)
        if mod is None or (attr(mod.body, "residency_zone") or "").strip('"') != zone:
            findings.append(Finding("module-zone", f"envs/{zone}", f"the module call must pass residency_zone = \"{zone}\""))
        for f, text in texts.items():
            if f.is_relative_to(env):
                for m in REGION_RE.finditer(text):
                    if not m.group(0).startswith(f"{zone}-"):
                        findings.append(Finding("region-literal", f"{f.relative_to(root)}", f"names {m.group(0)}, outside the {zone} zone"))
        example = env / "backend.hcl.example"
        if example.exists():
            for m in re.finditer(r'^\s*region\s*=\s*"([^"]+)"', example.read_text(encoding="utf-8"), re.M):
                if not m.group(1).startswith(f"{zone}-"):
                    findings.append(Finding("state-region", f"envs/{zone}/backend.hcl.example", f"the state backend is in {m.group(1)}, outside the {zone} zone"))
        else:
            findings.append(Finding("state-region", f"envs/{zone}", "backend.hcl.example is missing: the state region is not stated"))
    for f, text in texts.items():
        if "modules" in f.relative_to(root).parts:
            for m in REGION_RE.finditer(text):
                findings.append(Finding("module-names-region", str(f.relative_to(root)), f"a module must take its region as input; it names {m.group(0)}"))
    mvars = {b.type: b for b in blocks if b.kind == "variable" and b.file.startswith("modules")}
    zone_var = mvars.get("residency_zone")
    if zone_var is None or 'contains(["us", "eu"]' not in zone_var.body:
        findings.append(Finding("zone-variable", "modules/region", "variable residency_zone with a us/eu validation is missing"))
    guard = [b for b in blocks if b.kind == "resource" and b.type == "terraform_data" and "precondition" in b.body and "startswith(var.aws_region" in b.body]
    if not guard:
        findings.append(Finding("zone-guard", "modules/region", "the precondition that the region belongs to the zone is missing"))

    # ------------------------------------------------------------------------------------------------------------------------ nothing copies data out
    for f, text in texts.items():
        rel = str(f.relative_to(root))
        for t, why in FORBIDDEN_TYPES.items():
            if re.search(rf'resource\s+"{t}"', text):
                findings.append(Finding("no-cross-region", rel, f"{t}: {why}"))
        for rx, why in FORBIDDEN_TEXT:
            if rx.search(text):
                findings.append(Finding("no-cross-region", rel, why))

    # ------------------------------------------------------------------------------------------------------------------------ stores are encrypted and private
    res = [b for b in blocks if b.kind == "resource"]
    types = {t: [b for b in res if b.type == t] for t in {b.type for b in res}}
    for b in types.get("aws_s3_bucket", []):
        for companion in ("aws_s3_bucket_public_access_block", "aws_s3_bucket_server_side_encryption_configuration", "aws_s3_bucket_versioning"):
            if not any(f"aws_s3_bucket.{b.labels[1]}" in c.body for c in types.get(companion, [])):
                findings.append(Finding("bucket", f"{b.file}:{b.name}", f"no {companion} for this bucket"))
    for c in types.get("aws_s3_bucket_public_access_block", []):
        for a in ("block_public_acls", "block_public_policy", "ignore_public_acls", "restrict_public_buckets"):
            if attr(c.body, a) != "true":
                findings.append(Finding("bucket", f"{c.file}:{c.name}", f"{a} must be true"))
    for c in types.get("aws_s3_bucket_server_side_encryption_configuration", []):
        if '"aws:kms"' not in c.body:
            findings.append(Finding("bucket", f"{c.file}:{c.name}", "server-side encryption must use aws:kms (the region's own key)"))
    for b in types.get("aws_db_instance", []):
        for a, want in (("storage_encrypted", "true"), ("multi_az", "true"), ("deletion_protection", "true"), ("publicly_accessible", "false"), ("skip_final_snapshot", "false")):
            if attr(b.body, a) != want:
                findings.append(Finding("database", f"{b.file}:{b.name}", f"{a} must be {want}"))
        if not attr(b.body, "kms_key_id") or not attr(b.body, "backup_retention_period"):
            findings.append(Finding("database", f"{b.file}:{b.name}", "kms_key_id and backup_retention_period must be set"))
    for b in types.get("aws_elasticache_replication_group", []):
        for a in ("at_rest_encryption_enabled", "transit_encryption_enabled", "automatic_failover_enabled"):
            if attr(b.body, a) != "true":
                findings.append(Finding("cache", f"{b.file}:{b.name}", f"{a} must be true"))
    for t, a in (("aws_sqs_queue", "kms_master_key_id"), ("aws_secretsmanager_secret", "kms_key_id"), ("aws_cloudwatch_log_group", "kms_key_id")):
        for b in types.get(t, []):
            if not attr(b.body, a):
                findings.append(Finding("encryption", f"{b.file}:{b.name}", f"{a} must be set"))
    for b in types.get("aws_kms_key", []):
        if attr(b.body, "enable_key_rotation") != "true":
            findings.append(Finding("encryption", f"{b.file}:{b.name}", "enable_key_rotation must be true"))
    for t in ("aws_db_instance", "aws_ecs_service", "aws_lb", "aws_wafv2_web_acl", "aws_s3_bucket", "aws_kms_key"):
        if not types.get(t):
            findings.append(Finding("complete", "modules/region", f"no {t}: the stack is incomplete"))
    return findings


def main(argv: list[str]) -> int:
    root = Path(argv[1]) if len(argv) > 1 else Path(__file__).resolve().parent.parent / "infra"
    findings = audit(root)
    for f in findings:
        print(f)
    files = len(list(root.rglob("*.tf")))
    if findings:
        print(f"{len(findings)} finding(s) in {files} file(s)")
        return 1
    print(f"infra audit clean: {files} .tf file(s), zones {', '.join(ZONES)} (offline lint and residency rules; not terraform validate)")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
