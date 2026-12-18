#!/usr/bin/env python3
"""Offline audit of the infrastructure code under infra/ (REOS-204). No cloud API, no credentials, no network, nothing applied.

    python3 tools/infra_audit.py [infra-dir]        exit 0 = clean, 1 = findings

The default run is NOT `terraform validate`: it needs no binary. `--validate` additionally runs the real Terraform on a COPY of infra/ in a temporary directory
(`terraform fmt -check`, then per environment `init -backend=false` and `validate`): no backend, no credentials, no state, nothing planned or applied; the only network use
is downloading the two public provider plugins. Without a `terraform`/`tofu` binary, or without a route to the plugin registry, it says so and does not pretend. The audit
does two things Terraform does not:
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

import os
import re
import shutil
import subprocess
import sys
import tempfile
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
    "aws_db_snapshot_copy": "copies a database snapshot, possibly into another region",
    "aws_cloudwatch_log_destination": "a log destination ships log events to another account or region",
    "aws_cloudwatch_log_destination_policy": "a log destination policy lets another account or region receive logs",
    "aws_cloudwatch_log_subscription_filter": "a subscription filter streams logs out of the log group",
    "aws_cloudwatch_metric_stream": "a metric stream sends metrics to a destination that may be elsewhere",
    "aws_config_aggregate_authorization": "lets another account or region aggregate configuration data",
    "aws_config_configuration_aggregator": "aggregates configuration data across regions",
    "aws_securityhub_finding_aggregator": "aggregates findings across regions",
    "aws_guardduty_organization_admin_account": "delegates security data to another account",
}
FORBIDDEN_TEXT = [
    (re.compile(r"\breplicate_source_db\b"), "a read replica is a copy of the data (in this module's design, none exists)"),
    (re.compile(r"\bmulti_region\s*=\s*true\b"), "a multi-region KMS key has replicas elsewhere"),
    (re.compile(r"^\s*replica\s*\{", re.M), "a replica block copies a secret to another region"),
    (re.compile(r"^\s*copy_action\s*\{", re.M), "a backup copy action copies recovery points to another vault, usually in another region"),
    (re.compile(r'scope\s*=\s*"CLOUDFRONT"'), "a CloudFront-scope WAF ACL can only be created in us-east-1"),
    (re.compile(r"^\s*alias\s*=", re.M), "a provider alias is how a second region would enter a stack"),
    (re.compile(r"\bis_multi_region_trail\s*=\s*true\b"), "a multi-region audit trail records and stores events of other regions"),
    (re.compile(r"\binclude_global_service_events\s*=\s*true\b"), "global service events are logged in us-east-1, outside an EU stack"),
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


def audit(root: Path, repo: Path | None = None) -> list[Finding]:
    """`repo` (the repository root) switches on the checks that read outside infra/: docs/RESIDENCY.md, docs/QUESTIONS.md and the source tree."""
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
        # The one exception: ALB access-log delivery cannot write to a KMS bucket (AWS supports SSE-S3 only), so that bucket alone may use AES256.
        if c.labels[1] == "alb_logs" and '"AES256"' in c.body:
            continue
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
    findings += scope_audit(root, blocks, texts, repo)
    return findings


# ---------------------------------------------------------------------------------------------------------------------------- residency scope: logs, backups, support paths, configuration, sub-processors
def num(text: str | None) -> float | None:
    try:
        return float((text or "").strip().strip('"'))
    except ValueError:
        return None


def variable_default(blocks: list[Block], name: str) -> str | None:
    b = next((b for b in blocks if b.kind == "variable" and b.type == name and b.file.startswith("modules")), None)
    return attr(b.body, "default") if b else None


def under(root: str, path: str) -> bool:
    return path == root or path.startswith(root.rstrip("/") + "/")


def scope_audit(root: Path, blocks: list[Block], texts: dict[Path, str], repo: Path | None) -> list[Finding]:
    """The four things the story's goal names (primary data is covered above): logs, backups, support access, and the sub-processor list against the code."""
    f: list[Finding] = []
    res = [b for b in blocks if b.kind == "resource"]
    module_text = "\n".join(t for p, t in texts.items() if "modules" in p.relative_to(root).parts)

    # ---- logs: every log sink is in the region, encrypted, and expires
    groups = [b for b in res if b.type == "aws_cloudwatch_log_group"]
    if not groups:
        f.append(Finding("logs", "modules/region", "no CloudWatch log group: the application's logs would have no regional home"))
    for g in groups:
        days = num(attr(g.body, "retention_in_days") or "")
        var = re.fullmatch(r"var\.(\w+)", attr(g.body, "retention_in_days") or "")
        if var:
            days = num(variable_default(blocks, var.group(1)))
        if not days or days <= 0:
            f.append(Finding("logs", f"{g.file}:{g.name}", "retention_in_days must be a positive number (0 or unset keeps logs, and any personal data in them, forever)"))
        elif days > 400:
            f.append(Finding("logs", f"{g.file}:{g.name}", f"retention of {days:.0f} days is longer than the 400 days the policy allows for logs"))
    for m in re.finditer(r'"awslogs-region"\s*=\s*([^\n]+)', module_text):
        if m.group(1).strip() != "var.aws_region":
            f.append(Finding("logs", "modules/region", f"a container logs to {m.group(1).strip()}, not the stack's own region (var.aws_region)"))
    if "awslogs-region" not in module_text:
        f.append(Finding("logs", "modules/region", "no container log configuration names its region"))
    for b in (b for b in res if b.type == "aws_db_instance"):
        if not re.search(r"enabled_cloudwatch_logs_exports\s*=\s*\[\s*\"", b.body):
            f.append(Finding("logs", f"{b.file}:{b.name}", "the database exports no logs: its logs would stay on the instance and vanish with it, or be missing from the residency scope"))
    lifecycle_for = " ".join(b.body for b in res if b.type == "aws_s3_bucket_lifecycle_configuration")
    for purpose in ("logs", "backups"):
        if f'aws_s3_bucket.this["{purpose}"]' not in lifecycle_for:
            f.append(Finding("retention", "modules/region", f"the {purpose} bucket has no lifecycle rule: versioned objects would be kept forever"))
    if "aws_s3_bucket.alb_logs" not in lifecycle_for:
        f.append(Finding("retention", "modules/region", "the alb_logs bucket has no lifecycle rule: versioned objects would be kept forever"))
    # REOS-204 F4: the edge keeps a request log, in this region, in a bucket only the load balancer log-delivery service may write to
    for lb in (b for b in res if b.type == "aws_lb"):
        m = re.search(r"access_logs\s*\{([^{}]*)\}", lb.body)
        if not m or attr(m.group(1), "enabled") != "true" or "aws_s3_bucket.alb_logs" not in m.group(1):
            f.append(Finding("access-logs", f"{lb.file}:{lb.name}", "the load balancer has no enabled access_logs block writing to the stack's own alb_logs bucket"))
    policies = " ".join(b.body for b in res if b.type == "aws_s3_bucket_policy")
    if "aws_s3_bucket.alb_logs" not in policies or "logdelivery.elasticloadbalancing.amazonaws.com" not in policies:
        f.append(Finding("access-logs", "modules/region", "the alb_logs bucket has no policy granting the load balancer log-delivery service (the logs could not be written)"))
    elif re.search(r'Principal\s*=\s*(?:"\*"|\{\s*AWS\s*=\s*"\*")', policies):
        f.append(Finding("access-logs", "modules/region", "a bucket policy grants access to every principal"))

    # ---- backups: automated, retained for a stated time, in the region only
    days = num(variable_default(blocks, "db_backup_retention_days"))
    if days is None or not 7 <= days <= 35:
        f.append(Finding("backups", "modules/region", f"db_backup_retention_days default must be 7 to 35 (point-in-time restore window), is {days}"))
    for b in (b for b in res if b.type == "aws_db_instance"):
        if not attr(b.body, "backup_window"):
            f.append(Finding("backups", f"{b.file}:{b.name}", "backup_window is not set"))
        if not attr(b.body, "final_snapshot_identifier"):
            f.append(Finding("backups", f"{b.file}:{b.name}", "final_snapshot_identifier is not set although skip_final_snapshot is false"))
        if (attr(b.body, "copy_tags_to_snapshot") or "") == "false":
            f.append(Finding("backups", f"{b.file}:{b.name}", "snapshots would lose their ResidencyZone tag"))
    for b in (b for b in res if b.type == "aws_db_snapshot_copy"):
        f.append(Finding("no-cross-region", f"{b.file}:{b.name}", "a snapshot copy can leave the region"))

    # ---- support tooling: no way in except the load balancer, and the task role cannot act in any other region
    for m in re.finditer(r"\bingress\s*\{([^{}]*)\}", module_text):
        body = m.group(1)
        lo, hi = num(attr(body, "from_port")), num(attr(body, "to_port"))
        if lo is not None and hi is not None and any(lo <= port <= hi for port in (22, 3389)):
            f.append(Finding("support-path", "modules/region", "an ingress rule opens SSH or RDP: support access must go through the region's own session manager, not an open port"))
        if "0.0.0.0/0" in body and not (lo == 443 and hi == 443):
            f.append(Finding("support-path", "modules/region", "an ingress rule open to the internet that is not HTTPS on the load balancer"))
    for t in ("aws_instance", "aws_key_pair", "aws_eip", "aws_ec2_instance_connect_endpoint", "aws_ssm_default_patch_baseline"):
        if any(b.type == t for b in res):
            f.append(Finding("support-path", "modules/region", f"{t}: a support host or key would be a second way in that the residency policy does not cover"))
    if not re.search(r'Effect\s*=\s*"Deny"[^}]*?aws:RequestedRegion', module_text, re.S) or "StringNotEquals" not in module_text:
        f.append(Finding("support-path", "modules/region", "the task role has no explicit Deny for every region but its own (aws:RequestedRegion)"))

    # ---- stack configuration files (what the host reads) and the two stacks against each other
    f += config_findings(root)

    # ---- the sub-processor list against the code, the stack and the open questions
    if repo is not None:
        f += subprocessor_findings(root, repo, blocks)
    return f


def leaves(node, prefix=""):
    if isinstance(node, dict):
        for k, v in node.items():
            yield from leaves(v, f"{prefix}{k}.")
    elif isinstance(node, str):
        yield prefix.rstrip("."), node


def config_findings(root: Path) -> list[Finding]:
    import json
    f: list[Finding] = []
    cfg: dict[str, dict] = {}
    for zone in ZONES:
        p = root / "stack-config" / f"{zone}.json"
        if not p.exists():
            f.append(Finding("stack-config", f"stack-config/{zone}.json", "the stack's host configuration is missing")); continue
        try:
            cfg[zone] = json.loads(p.read_text(encoding="utf-8"))
        except ValueError as e:
            f.append(Finding("stack-config", p.name, f"not valid JSON: {e}")); continue
    for zone, c in cfg.items():
        w = f"stack-config/{zone}.json"
        r = c.get("Residency", {})
        if r.get("Enabled") is not True:
            f.append(Finding("stack-config", w, "Residency:Enabled must be true on a regional stack"))
        for k in ("StackRegion", "DefaultRegion"):
            if r.get(k) != zone:
                f.append(Finding("stack-config", w, f"Residency:{k} is '{r.get(k)}', not '{zone}'"))
        regions = r.get("Regions", {})
        own = regions.get(zone, {})
        for need in ("DataRoot", "BackupRoot", "LogRoot", "SupportRoot"):
            if not own.get(need):
                f.append(Finding("stack-config", w, f"Residency:Regions:{zone}:{need} is missing"))
        for rid, rd in regions.items():
            for prov in str(rd.get("ProviderRegions", "")).split(","):
                if prov and not prov.startswith(f"{rid}-"):
                    f.append(Finding("stack-config", w, f"cloud region {prov} is listed under zone '{rid}'"))
        for key, root_key in (("Db.Path", "DataRoot"), ("DataProtection.KeysDirectory", "DataRoot"), ("Sync.Credentials.Directory", "DataRoot"),
                              ("Attachments.Directory", "DataRoot"), ("Backup.Directory", "BackupRoot"), ("Logging.File", "LogRoot")):
            cur: object = c
            for part in key.split("."):
                cur = cur.get(part) if isinstance(cur, dict) else None
            if not isinstance(cur, str):
                f.append(Finding("stack-config", w, f"{key} is not set")); continue
            if not under(own.get(root_key, "\0"), cur):
                f.append(Finding("stack-config", w, f"{key} = {cur} is not under this region's {root_key} ({own.get(root_key)})"))
        # REOS-222: the endpoints this stack's email and AI providers are set to must be hosts its own region approves (the host refuses to start otherwise; this finds it before deploy)
        allowed = r.get("Endpoints", {}).get(zone, {})
        for key, service, path in (("Notifications:Email:ApiBase", ("Email", "SendGrid"), ("Notifications", "Email", "ApiBase")), ("Ai:Anthropic:BaseUrl", ("Ai", "Anthropic"), ("Ai", "Anthropic", "BaseUrl"))):
            cur = c
            for part in path:
                cur = cur.get(part) if isinstance(cur, dict) else None
            if isinstance(cur, str) and cur:
                host = re.sub(r"^https?://", "", cur).split("/")[0].lower()
                ok = [h.strip().lower() for h in str(allowed.get(service[0], {}).get(service[1], "")).split(",") if h.strip()]
                if host not in ok:
                    f.append(Finding("stack-config", w, f"{key} = {cur}: host {host} is not approved for the {zone} region in Residency:Endpoints:{zone}:{service[0]}:{service[1]}"))
        for key, value in leaves({k: v for k, v in c.items() if k != "Residency"}):
            for other, rd in regions.items():
                if other != zone and any(under(rd.get(x, "\0"), value) for x in ("DataRoot", "BackupRoot", "LogRoot", "SupportRoot")):
                    f.append(Finding("stack-config", w, f"{key} = {value} points into the {other} region's roots"))
    if len(cfg) == 2:
        a, b = cfg["us"].get("Residency", {}), cfg["eu"].get("Residency", {})
        if a.get("Regions") != b.get("Regions"):
            f.append(Finding("stack-config", "stack-config", "the two stacks carry different region tables: a region would be defined differently on each side"))
        if a.get("Endpoints") != b.get("Endpoints"):
            f.append(Finding("stack-config", "stack-config", "the two stacks carry different provider endpoint tables (Residency:Endpoints)"))
        if a.get("Objectives") != b.get("Objectives"):
            f.append(Finding("stack-config", "stack-config", "the two stacks state different recovery objectives"))
    return f


SUBPROCESSOR_HOSTS = {   # a host literal in the source -> the word the sub-processor list must contain
    "graph.microsoft.com": "Microsoft 365", "login.microsoftonline.com": "Microsoft 365", "api.github.com": "GitHub", "slack.com": "Slack",
    "api.atlassian.com": "Jira", "auth.atlassian.com": "Jira", "api.sendgrid.com": "SendGrid", "api.eu.sendgrid.com": "SendGrid", "api.anthropic.com": "AI features",
}
HOST_IGNORED = re.compile(r"(^|\.)(example\.com|example\.org|invalid|localhost|atlassian\.net|docs\.github\.com|ghe\.example\.com)$")


def subprocessor_rows(doc: str) -> tuple[list[list[str]], list[Finding]]:
    f: list[Finding] = []
    m = re.search(r"^## 5\. Sub-processors\s*$(.*?)^## ", doc, re.M | re.S)
    if not m:
        return [], [Finding("subprocessors", "docs/RESIDENCY.md", "section '5. Sub-processors' is missing")]
    rows = []
    for line in m.group(1).splitlines():
        if line.startswith("|") and not re.match(r"^\|\s*-", line) and not line.startswith("| Sub-processor"):
            rows.append([c.strip() for c in line.strip().strip("|").split("|")])
    for r in rows:
        if len(r) != 5 or any(not c for c in r):
            f.append(Finding("subprocessors", "docs/RESIDENCY.md", f"a row needs name, purpose, data, EU stack and notes, all filled: {r[0][:40] if r else '?'}"))
    return [r for r in rows if len(r) == 5], f


def subprocessor_findings(root: Path, repo: Path, blocks: list[Block]) -> list[Finding]:
    f: list[Finding] = []
    docp = repo / "docs" / "RESIDENCY.md"
    if not docp.exists():
        return [Finding("subprocessors", "docs/RESIDENCY.md", "the residency document is missing")]
    doc = docp.read_text(encoding="utf-8")
    rows, bad = subprocessor_rows(doc)
    f += bad
    text = "\n".join(" | ".join(r) for r in rows).lower()
    by_name = {r[0].lower(): r for r in rows}
    aws = next((r for k, r in by_name.items() if k.startswith("amazon web services")), None)
    eu_main = (root / "envs" / "eu" / "main.tf")
    eu_region = re.search(r'variable\s+"aws_region"\s*\{[^}]*default\s*=\s*"([^"]+)"', eu_main.read_text(encoding="utf-8")) if eu_main.exists() else None
    if aws is None:
        f.append(Finding("subprocessors", "docs/RESIDENCY.md", "the hosting provider (Amazon Web Services) is not on the list"))
    elif eu_region and eu_region.group(1) not in aws[3]:
        f.append(Finding("subprocessors", "docs/RESIDENCY.md", f"the hosting row does not name the EU stack's region {eu_region.group(1)} (infra/envs/eu)"))
    cdn_row = next((r for k, r in by_name.items() if "cdn" in k), None)
    mod_enable = re.search(r'enable_cdn\s*=\s*(true|false)', eu_main.read_text(encoding="utf-8")) if eu_main.exists() else None
    if cdn_row is not None and mod_enable and mod_enable.group(1) == "false" and "off" not in cdn_row[3].lower():
        f.append(Finding("subprocessors", "docs/RESIDENCY.md", "the EU stack has the CDN off but the list does not say so"))
    if cdn_row is not None and mod_enable and mod_enable.group(1) == "true" and "off by default" in cdn_row[3].lower():
        f.append(Finding("subprocessors", "docs/RESIDENCY.md", "the EU stack has the CDN on but the list says it is off"))
    # every row that says the EU path is not settled must point at an open question that exists
    q = repo / "docs" / "QUESTIONS.md"
    qtext = q.read_text(encoding="utf-8") if q.exists() else ""
    for r in rows:
        for qid in re.findall(r"\bQ-204[a-z]\b", " ".join(r)):
            if f"### {qid}" not in qtext:
                f.append(Finding("subprocessors", "docs/RESIDENCY.md", f"{r[0]} cites {qid}, which docs/QUESTIONS.md does not contain"))
        if re.search(r"not eu-resident|open\b", r[3] + " " + r[4], re.I) and not re.search(r"\bQ-204[a-z]\b", r[3] + " " + r[4]):
            f.append(Finding("subprocessors", "docs/RESIDENCY.md", f"{r[0]} is marked open or not EU-resident without a question id"))
    # every outbound host the code names belongs to a listed sub-processor (or is a customer-directed connector, which the list names too)
    src = repo / "src"
    hosts: dict[str, str] = {}
    if src.is_dir():
        for p in src.rglob("*.cs"):
            if any(part in ("bin", "obj") for part in p.parts):
                continue
            for h in re.findall(r"https://([A-Za-z0-9.-]+\.[a-z]{2,})", p.read_text(encoding="utf-8", errors="ignore")):
                hosts.setdefault(h.lower(), str(p.relative_to(repo)))
    for h, where in sorted(hosts.items()):
        if HOST_IGNORED.search(h):
            continue
        word = SUBPROCESSOR_HOSTS.get(h)
        if word is None:
            f.append(Finding("subprocessors", where, f"the code calls {h}, which is not mapped to a sub-processor: add it to docs/RESIDENCY.md section 5 and to SUBPROCESSOR_HOSTS"))
        elif word.lower() not in text:
            f.append(Finding("subprocessors", where, f"the code calls {h} but the sub-processor list has no '{word}'"))
    return f


def terraform_binary() -> str | None:
    return shutil.which("terraform") or shutil.which("tofu")


def terraform_validate(root: Path) -> tuple[list[Finding], str]:
    """Real `terraform fmt -check` and `terraform validate` on a temporary copy of `root`. Returns (findings, note); note is non-empty when the check could not run
    (no binary, or the provider plugins could not be downloaded): that is reported, never treated as a pass."""
    exe = terraform_binary()
    if exe is None:
        return [], "terraform/tofu is not installed: validate NOT run"
    findings: list[Finding] = []
    env = {**os.environ, "TF_IN_AUTOMATION": "1", "TF_INPUT": "0", "CHECKPOINT_DISABLE": "1"}
    for k in [k for k in env if k.startswith("AWS_")]:
        del env[k]   # no credentials of any kind reach the run
    with tempfile.TemporaryDirectory(prefix="reos-tf-") as d:
        copy = Path(d) / "infra"
        shutil.copytree(root, copy, ignore=shutil.ignore_patterns(".terraform", "*.tfstate*", "backend.hcl"))
        fmt = subprocess.run([exe, "fmt", "-check", "-recursive", "-diff", "-no-color", str(copy)], capture_output=True, text=True, env=env)
        if fmt.returncode != 0:
            out = (fmt.stdout or fmt.stderr).strip()
            findings.append(Finding("terraform-fmt", "infra", "terraform fmt would change: " + (out.splitlines()[0] if out else "terraform fmt failed")))
        for zone in ZONES:
            env_dir = copy / "envs" / zone
            init = subprocess.run([exe, "init", "-backend=false", "-input=false", "-no-color"], cwd=env_dir, capture_output=True, text=True, env=env)
            if init.returncode != 0:
                if "registry" in init.stderr.lower() or "dial tcp" in init.stderr or "Failed to query available provider packages" in init.stderr:
                    return findings, f"providers could not be downloaded (no route to the registry): validate NOT run for {zone}"
                findings.append(Finding("terraform-init", f"envs/{zone}", init.stderr.strip()[:400]))
                continue
            val = subprocess.run([exe, "validate", "-no-color"], cwd=env_dir, capture_output=True, text=True, env=env)
            if val.returncode != 0:
                findings.append(Finding("terraform-validate", f"envs/{zone}", " ".join((val.stdout + val.stderr).split())[:600]))
    return findings, ""


def main(argv: list[str]) -> int:
    validate = "--validate" in argv
    argv = [a for a in argv if a != "--validate"]
    root = Path(argv[1]) if len(argv) > 1 else Path(__file__).resolve().parent.parent / "infra"
    findings = audit(root, root.parent)
    if validate:
        more, note = terraform_validate(root)
        findings += more
        print(f"terraform validate: {note}" if note else "terraform validate: ran (fmt -check and validate on both environments)")
    for f in findings:
        print(f)
    files = len(list(root.rglob("*.tf")))
    if findings:
        print(f"{len(findings)} finding(s) in {files} file(s)")
        return 1
    print(f"infra audit clean: {files} .tf file(s), zones {', '.join(ZONES)} (offline lint and residency rules)" + ("" if validate else "; terraform validate not requested (--validate)"))
    # the online-migration half of the story: the upgrade scripts are additive and chain in order (docs/BLUE_GREEN.md)
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import upgrade_audit
    return upgrade_audit.main(["upgrade_audit.py"])


if __name__ == "__main__":
    sys.exit(main(sys.argv))
