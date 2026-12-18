#!/usr/bin/env python3
"""REOS-220: the cost estimator reads infra/ and its numbers move when the code moves (a printer that ignores its input proves nothing).

    python3 tests/tools/test_infra_cost.py
"""
from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import infra_cost  # noqa: E402


def total(res, zone):
    return next(r for r in res["regions"] if r["zone"] == zone)["total_usd_month"]


class InfraCost(unittest.TestCase):
    def run_on(self, infra: Path, usage=None, mult=infra_cost.EU_MULTIPLIER):
        return infra_cost.run(infra, infra_cost.ZONES, usage or dict(infra_cost.USAGE), mult)

    def mutated(self, relpath: str, old: str, new: str):
        with tempfile.TemporaryDirectory() as d:
            copy = Path(d) / "infra"
            shutil.copytree(ROOT / "infra", copy)
            f = copy / relpath
            text = f.read_text(encoding="utf-8")
            self.assertIn(old, text, f"{relpath} does not contain the text this test mutates")
            f.write_text(text.replace(old, new, 1), encoding="utf-8")
            return self.run_on(copy)

    def test_inventory_matches_the_code(self):
        inv = infra_cost.inventory(ROOT / "infra", "eu")
        self.assertEqual((inv["db_class"], inv["db_gb"], inv["db_multi_az"]), ("db.m7g.large", 100.0, True))
        self.assertEqual((inv["cache_node"], inv["cache_nodes"]), ("cache.t4g.small", 2))
        self.assertEqual((inv["api_vcpu"], inv["api_gb"], inv["api_active"], inv["api_idle"]), (1.0, 2.0, 2, 1))
        self.assertEqual(inv["n_buckets"], 6)
        self.assertFalse(inv["enable_cdn"])
        self.assertTrue(infra_cost.inventory(ROOT / "infra", "us")["enable_cdn"])

    def test_totals_are_the_sum_of_the_lines_and_both_regions_add_up(self):
        res = self.run_on(ROOT / "infra")
        for r in res["regions"]:
            self.assertAlmostEqual(sum(l["usd_month"] for l in r["lines"]), r["total_usd_month"], delta=0.05)
            self.assertAlmostEqual(r["total_usd_year"], r["total_usd_month"] * 12, delta=0.1)
        self.assertAlmostEqual(res["total_usd_month"], total(res, "us") + total(res, "eu"), delta=0.01)
        self.assertEqual(res["kind"], "ESTIMATE, not a quote")

    def test_the_eu_multiplier_applies_to_eu_only(self):
        a = self.run_on(ROOT / "infra", mult=1.0)
        b = self.run_on(ROOT / "infra", mult=1.5)
        self.assertEqual(total(a, "us"), total(b, "us"))
        self.assertGreater(total(b, "eu"), total(a, "eu"))

    def test_a_bigger_database_costs_more(self):
        base = self.run_on(ROOT / "infra")
        big = self.mutated("modules/region/variables.tf", 'default = "db.m7g.large"', 'default = "db.m7g.xlarge"')
        self.assertGreater(total(big, "us"), total(base, "us") + 200)

    def test_single_az_halves_the_database_lines(self):
        base = self.run_on(ROOT / "infra")
        single = self.mutated("modules/region/main.tf", "multi_az                            = true", "multi_az                            = false")
        self.assertLess(total(single, "eu"), total(base, "eu") - 100)

    def test_cdn_flag_adds_a_line_only_when_on(self):
        us = next(r for r in self.run_on(ROOT / "infra")["regions"] if r["zone"] == "us")
        eu = next(r for r in self.run_on(ROOT / "infra")["regions"] if r["zone"] == "eu")
        self.assertTrue(any("CDN" in l["item"] for l in us["lines"]))
        self.assertFalse(any("CDN" in l["item"] for l in eu["lines"]))

    def test_the_missing_outbound_path_is_labelled_and_priced(self):
        none = dict(infra_cost.USAGE, nat_gateways=0, nat_gb=0)
        three = dict(infra_cost.USAGE, nat_gateways=3)
        a, b = self.run_on(ROOT / "infra", none), self.run_on(ROOT / "infra", three)
        self.assertGreater(total(b, "us"), total(a, "us") + 80)
        self.assertTrue(any(l["item"].startswith("NOT IN CODE YET") for r in b["regions"] for l in r["lines"]))

    def test_an_unpriced_instance_class_fails_loudly_instead_of_guessing(self):
        with self.assertRaises(infra_cost.CostError):
            self.mutated("modules/region/variables.tf", 'default = "db.m7g.large"', 'default = "db.x2iedn.32xlarge"')

    def test_a_missing_resource_fails_loudly(self):
        with self.assertRaises(infra_cost.CostError):
            self.mutated("modules/region/main.tf", 'resource "aws_elasticache_replication_group" "cache"', 'resource "aws_elasticache_replication_group" "renamed"')

    def test_command_line_prints_text_and_json_and_refuses_bad_input(self):
        script = str(ROOT / "tools" / "infra_cost.py")
        txt = subprocess.run([sys.executable, script], capture_output=True, text=True)
        self.assertEqual(txt.returncode, 0, txt.stderr)
        self.assertIn("not a quote", txt.stdout)
        self.assertIn("BOTH REGIONS", txt.stdout)
        js = subprocess.run([sys.executable, script, "--json", "--zone", "eu"], capture_output=True, text=True)
        self.assertEqual([r["zone"] for r in json.loads(js.stdout)["regions"]], ["eu"])
        bad = subprocess.run([sys.executable, script, "--nat-gateways", "-1"], capture_output=True, text=True)
        self.assertEqual(bad.returncode, 2)
        missing = subprocess.run([sys.executable, script, "--infra", "/nonexistent"], capture_output=True, text=True)
        self.assertEqual(missing.returncode, 2)


if __name__ == "__main__":
    unittest.main(verbosity=2)
