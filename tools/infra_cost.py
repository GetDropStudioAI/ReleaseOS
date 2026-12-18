#!/usr/bin/env python3
"""Offline running-cost ESTIMATE per region, read from the variables and resources in infra/ (REOS-220). Not a quote. No cloud API, no credentials, no network.

    python3 tools/infra_cost.py [--zone us|eu] [--json] [--infra DIR] [--nat-gateways N] [--nat-gb GB] [--eu-multiplier X]
                                [--egress-gb GB] [--s3-gb GB] [--log-gb GB] [--waf-million-requests M] [--alb-lcu N]

What it does: reads the instance class, storage, Multi-AZ flag, cache node type and count, task sizes and counts, the optional CDN flag and the bucket count from the
Terraform under infra/, multiplies by the UNIT PRICES in PRICES below and by 730 hours a month, and prints a monthly line per resource and a total per region.

Every number here is an assumption: the unit prices are public on-demand list prices as the author remembered them (USD, us-east-1 shape), they were NOT fetched from
the provider and will be wrong in places and out of date by the time anyone reads them; the EU zone is priced as the US zone times a flat multiplier (EU_MULTIPLIER),
which is a guess, not the real EU price list; usage-driven lines (traffic, logs, storage growth, WAF requests) use the USAGE defaults below. Taxes, support plan,
reserved or savings-plan discounts, domain and DNS, the state bucket, and people are not included. Check the result with the provider's own pricing calculator
before anyone commits money (docs/RUNBOOK_OPERATIONS.md section 20).

One line is not in the Terraform at all: the module has NO outbound path (no NAT gateway, no VPC endpoints, no route tables), so Fargate tasks in the private subnets
could not pull the image or reach SQS, KMS or Secrets Manager. The estimate prices the cheapest fix (NAT_GATEWAYS, default 1) and labels the line "NOT IN CODE YET".
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

HOURS = 730  # hours in an average month
ZONES = ("us", "eu")
EU_MULTIPLIER = 1.12  # ASSUMPTION: EU regions cost about 10 to 15 percent more than us-east-1 for most of these services. Replace with the real price list.

# ASSUMED on-demand unit prices, USD, us-east-1 shape. Not fetched, not a quote.
PRICES = {
    "rds_instance_hour": {"db.m7g.large": 0.168, "db.m7g.xlarge": 0.336, "db.m7g.2xlarge": 0.672, "db.r7g.large": 0.240, "db.t4g.large": 0.129},  # single-AZ; Multi-AZ doubles
    "rds_gp3_gb_month": 0.115,  # single-AZ; Multi-AZ doubles
    "rds_backup_gb_month": 0.095,  # beyond the free allowance (assumed: free up to the size of the database)
    "cache_node_hour": {"cache.t4g.small": 0.032, "cache.t4g.medium": 0.065, "cache.m7g.large": 0.158},
    "fargate_vcpu_hour": 0.04048,
    "fargate_gb_hour": 0.004445,
    "alb_hour": 0.0225,
    "alb_lcu_hour": 0.008,
    "public_ipv4_hour": 0.005,
    "nat_hour": 0.045,
    "nat_gb": 0.045,
    "kms_key_month": 1.0,
    "kms_million_requests": 3.0,
    "secret_month": 0.40,
    "waf_acl_month": 5.0,
    "waf_rule_month": 1.0,
    "waf_million_requests": 0.60,
    "sqs_million_requests": 0.40,
    "s3_gb_month": 0.023,
    "logs_ingest_gb": 0.50,
    "logs_store_gb_month": 0.03,
    "container_insights_month": 10.0,  # flat guess for the custom metrics of a two-service cluster
    "egress_gb": 0.09,
    "cloudfront_gb": 0.085,
}

# ASSUMED usage per region per month. Override on the command line.
USAGE = {
    "nat_gateways": 1,
    "nat_gb": 100.0,
    "egress_gb": 100.0,  # data out to users through the load balancer
    "s3_gb": 500.0,  # all buckets together (evidence packs, exports, backups, logs, static)
    "log_gb": 20.0,  # application log ingest
    "waf_million_requests": 5.0,
    "alb_lcu": 1.0,  # average load-balancer capacity units
    "kms_million_requests": 1.0,
    "sqs_million_requests": 1.0,
    "cdn_gb": 50.0,
    "db_backup_extra_gb": 0.0,  # backup storage beyond the free allowance
}


class CostError(Exception):
    pass


def read(path: Path) -> str:
    if not path.exists():
        raise CostError(f"{path} does not exist")
    return path.read_text(encoding="utf-8")


def default_of(variables_tf: str, name: str) -> str:
    m = re.search(r'variable\s+"%s"\s*\{(.*?)\n\}' % re.escape(name), variables_tf, re.S)
    if not m:
        raise CostError(f'variable "{name}" not found in the module')
    d = re.search(r"^\s*default\s*=\s*(.+?)\s*$", m.group(1), re.M)
    if not d:
        raise CostError(f'variable "{name}" has no default')
    return d.group(1).strip().strip('"')


def block(main_tf: str, rtype: str, name: str) -> str:
    m = re.search(r'resource\s+"%s"\s+"%s"\s*\{' % (re.escape(rtype), re.escape(name)), main_tf)
    if not m:
        raise CostError(f"resource {rtype}.{name} not found in the module")
    i, depth = m.end(), 1
    while depth and i < len(main_tf):
        depth += {"{": 1, "}": -1}.get(main_tf[i], 0)
        i += 1
    return main_tf[m.end():i]


def field(body: str, name: str) -> str:
    m = re.search(r"^\s*%s\s*=\s*(.+?)\s*$" % re.escape(name), body, re.M)
    if not m:
        raise CostError(f"attribute {name} not found")
    return m.group(1).strip().strip('"')


def inventory(infra: Path, zone: str) -> dict:
    """Sizing facts for one zone, read from the module and the zone's environment."""
    mod = infra / "modules" / "region"
    variables, main = read(mod / "variables.tf"), read(mod / "main.tf")
    env = read(infra / "envs" / zone / "main.tf")
    db = block(main, "aws_db_instance", "primary")
    cache = block(main, "aws_elasticache_replication_group", "cache")
    api_task = block(main, "aws_ecs_task_definition", "api")
    migrate = block(main, "aws_ecs_task_definition", "migrate")
    svc = block(main, "aws_ecs_service", "api")
    cdn = re.search(r"^\s*enable_cdn\s*=\s*(true|false)", env, re.M)
    enable_cdn = (cdn.group(1) if cdn else default_of(variables, "enable_cdn")) == "true"
    buckets = re.search(r"buckets\s*=\s*toset\(\[(.*?)\]\)", main, re.S)
    if not buckets:
        raise CostError("local.buckets not found")
    n_buckets = len(re.findall(r'"[^"]+"', buckets.group(1))) + 1  # plus the ALB log bucket
    count_m = re.search(r"api_desired_count", variables)
    return {
        "zone": zone,
        "db_class": default_of(variables, "db_instance_class"),
        "db_gb": float(default_of(variables, "db_allocated_storage_gb")),
        "db_multi_az": field(db, "multi_az") == "true",
        "cache_node": field(cache, "node_type"),
        "cache_nodes": int(field(cache, "num_cache_clusters")),
        "api_vcpu": int(field(api_task, "cpu")) / 1024,
        "api_gb": int(field(api_task, "memory")) / 1024,
        "api_active": int(default_of(variables, "api_desired_count")) if count_m else 2,
        "api_idle": int(re.search(r"\?\s*var\.api_desired_count\s*:\s*(\d+)", svc).group(1)),
        "migrate_vcpu": int(field(migrate, "cpu")) / 1024,
        "n_buckets": n_buckets,
        "enable_cdn": enable_cdn,
        "azs": int(re.search(r'resource\s+"aws_subnet"\s+"public"\s*\{[^}]*?count\s*=\s*(\d+)', main, re.S).group(1)),
    }


def estimate(inv: dict, usage: dict, multiplier: float) -> dict:
    p = PRICES
    if inv["db_class"] not in p["rds_instance_hour"]:
        raise CostError(f"no assumed price for database class {inv['db_class']}: add it to PRICES (do not guess)")
    if inv["cache_node"] not in p["cache_node_hour"]:
        raise CostError(f"no assumed price for cache node {inv['cache_node']}: add it to PRICES (do not guess)")
    az = 2 if inv["db_multi_az"] else 1
    api_tasks = inv["api_active"] + inv["api_idle"]  # the idle colour keeps its minimum
    lines: list[tuple[str, float, str]] = []

    def add(name: str, usd: float, how: str) -> None:
        lines.append((name, usd * multiplier if inv["zone"] == "eu" else usd, how))

    add("Database instance", p["rds_instance_hour"][inv["db_class"]] * az * HOURS, f"{inv['db_class']} x {az} (Multi-AZ={inv['db_multi_az']}) x {HOURS} h")
    add("Database storage", p["rds_gp3_gb_month"] * az * inv["db_gb"], f"{inv['db_gb']:.0f} GB gp3 x {az}")
    add("Database backups beyond free", p["rds_backup_gb_month"] * usage["db_backup_extra_gb"], f"{usage['db_backup_extra_gb']:.0f} GB assumed beyond the free allowance")
    add("Cache (Valkey)", p["cache_node_hour"][inv["cache_node"]] * inv["cache_nodes"] * HOURS, f"{inv['cache_node']} x {inv['cache_nodes']}")
    add("Containers (Fargate)", (p["fargate_vcpu_hour"] * inv["api_vcpu"] + p["fargate_gb_hour"] * inv["api_gb"]) * api_tasks * HOURS,
        f"{api_tasks} always-on tasks ({inv['api_active']} active colour + {inv['api_idle']} idle) of {inv['api_vcpu']:g} vCPU / {inv['api_gb']:g} GB; migrate task not counted (seconds a month)")
    add("Load balancer", p["alb_hour"] * HOURS + p["alb_lcu_hour"] * usage["alb_lcu"] * HOURS, f"1 ALB + {usage['alb_lcu']:g} average LCU")
    add("Public IPv4 addresses (ALB)", p["public_ipv4_hour"] * inv["azs"] * HOURS, f"{inv['azs']} addresses, one per AZ (assumed)")
    n = usage["nat_gateways"]
    add("NOT IN CODE YET: NAT egress", (p["nat_hour"] + p["public_ipv4_hour"]) * n * HOURS + p["nat_gb"] * usage["nat_gb"], f"{n} NAT gateway(s) + {usage['nat_gb']:g} GB processed; the module has no outbound path")
    add("Data transfer out", p["egress_gb"] * usage["egress_gb"], f"{usage['egress_gb']:g} GB a month to users")
    add("Key service (KMS)", p["kms_key_month"] + p["kms_million_requests"] * usage["kms_million_requests"], f"1 key + {usage['kms_million_requests']:g} M requests")
    add("Secrets Manager", p["secret_month"], "1 secret")
    add("WAF", p["waf_acl_month"] + 2 * p["waf_rule_month"] + p["waf_million_requests"] * usage["waf_million_requests"], f"1 ACL + 2 rules + {usage['waf_million_requests']:g} M requests")
    add("Queue (SQS)", p["sqs_million_requests"] * usage["sqs_million_requests"] * 2, f"{usage['sqs_million_requests']:g} M requests on 2 queues")
    add("Object storage (S3)", p["s3_gb_month"] * usage["s3_gb"], f"{usage['s3_gb']:g} GB over {inv['n_buckets']} buckets; request charges ignored")
    add("Logs (CloudWatch)", p["logs_ingest_gb"] * usage["log_gb"] + p["logs_store_gb_month"] * usage["log_gb"] * 3, f"{usage['log_gb']:g} GB a month, ~3 months kept")
    add("Container Insights", p["container_insights_month"], "flat guess")
    if inv["enable_cdn"]:
        add("CDN (CloudFront, static only)", p["cloudfront_gb"] * usage["cdn_gb"], f"{usage['cdn_gb']:g} GB out")
    total = sum(x[1] for x in lines)
    return {"zone": inv["zone"], "lines": [{"item": a, "usd_month": round(b, 2), "basis": c} for a, b, c in lines], "total_usd_month": round(total, 2), "total_usd_year": round(total * 12, 2)}


def run(infra: Path, zones, usage: dict, multiplier: float) -> dict:
    regions = [estimate(inventory(infra, z), usage, multiplier) for z in zones]
    return {
        "kind": "ESTIMATE, not a quote",
        "currency": "USD",
        "eu_multiplier": multiplier,
        "usage_assumptions": usage,
        "regions": regions,
        "total_usd_month": round(sum(r["total_usd_month"] for r in regions), 2),
        "total_usd_year": round(sum(r["total_usd_year"] for r in regions), 2),
    }


def render(res: dict) -> str:
    out = ["RUNNING COST ESTIMATE (USD per month). An estimate from assumed unit prices, not a quote; see the header of tools/infra_cost.py.", ""]
    for r in res["regions"]:
        out.append(f"== {r['zone'].upper()} region" + (f"  (US price x {res['eu_multiplier']:g}, an assumption)" if r["zone"] == "eu" else ""))
        for l in r["lines"]:
            out.append(f"  {l['item']:<34}{l['usd_month']:>10,.2f}   {l['basis']}")
        out.append(f"  {'TOTAL per month':<34}{r['total_usd_month']:>10,.2f}   ({r['total_usd_year']:,.0f} a year)")
        out.append("")
    out.append(f"BOTH REGIONS: {res['total_usd_month']:,.2f} a month, {res['total_usd_year']:,.0f} a year (estimate; excludes taxes, support plan, discounts, domain and DNS, people)")
    return "\n".join(out)


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--zone", choices=ZONES)
    ap.add_argument("--json", action="store_true")
    ap.add_argument("--infra", type=Path, default=Path(__file__).resolve().parent.parent / "infra")
    ap.add_argument("--eu-multiplier", type=float, default=EU_MULTIPLIER)
    ap.add_argument("--nat-gateways", type=int)
    ap.add_argument("--nat-gb", type=float)
    ap.add_argument("--egress-gb", type=float)
    ap.add_argument("--s3-gb", type=float)
    ap.add_argument("--log-gb", type=float)
    ap.add_argument("--waf-million-requests", type=float)
    ap.add_argument("--alb-lcu", type=float)
    a = ap.parse_args(argv[1:])
    usage = dict(USAGE)
    for k in ("nat_gateways", "nat_gb", "egress_gb", "s3_gb", "log_gb", "waf_million_requests", "alb_lcu"):
        v = getattr(a, k)
        if v is not None:
            if v < 0:
                print(f"{k} must not be negative", file=sys.stderr)
                return 2
            usage[k] = v
    try:
        res = run(a.infra, [a.zone] if a.zone else ZONES, usage, a.eu_multiplier)
    except CostError as e:
        print(f"infra_cost: {e}", file=sys.stderr)
        return 2
    print(json.dumps(res, indent=2) if a.json else render(res))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
