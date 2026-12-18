# REOS-220: regional stacks, first apply and running cost (what could be built without spending)

Mode: documents, one script and its test. **The story is not done and this file does not say it is**: its acceptance (both regions applied, a restore drill per region on real infrastructure, the residency audit against live configuration) needs an owner-funded account. Nothing was planned against an account, applied or created; no cloud API was called. No schema change.

## Built
| Item | Where |
|---|---|
| First-apply runbook: prerequisites, ordered steps, variables, state backend, approvals, rollback | `docs/RUNBOOK_OPERATIONS.md` section 20 |
| Cost estimate per region, with assumptions and unit prices stated, never a quote | `tools/infra_cost.py` (reads `infra/`), numbers in section below |
| Test for the estimator (moves with the code, fails loudly on unknown sizes and missing resources, CLI exit codes) | `tests/tools/test_infra_cost.py`, added to the CI infra step |
| Owner decision list as "Built to ..., say if wrong" | `docs/QUESTIONS.md` Q-220a to Q-220i |

## Estimate (assumed list prices, one NAT gateway per region, default usage; an ESTIMATE)
US about 559 USD a month, EU about 621 (EU is the US price times an assumed 1.12), both about 1 180 a month or 14 200 a year. The database (Multi-AZ `db.m7g.large`) is about 45 percent, Fargate (three always-on tasks) about 19 percent. Run `python3 tools/infra_cost.py` for the lines. Unit prices were written from memory, not fetched; they will be wrong in places. Excluded: taxes, support plan, discounts, domain and DNS, people.

## Finding
**F13 (new, open): the module has no outbound path.** `infra/modules/region/main.tf` has an internet gateway and six subnets but no route tables, NAT gateway, Elastic IP or VPC endpoint (`grep` finds none), so the Fargate tasks in the private subnets cannot pull the image or reach SQS, KMS or Secrets Manager, and the public subnets have no route to the gateway. `terraform validate` cannot see this. It is not fixed here because this story builds no infrastructure changes and the choice (NAT gateways or VPC endpoints, one or three) costs money: Q-220h. The estimate prices one NAT gateway as "NOT IN CODE YET".

## Verified
`python3 tools/infra_audit.py --validate`, `python3 tests/tools/test_infra.py`, `python3 tests/tools/test_infra_cost.py`, `python3 tests/tools/test_workflows.py` all green on this run, with `terraform validate` actually run (Terraform 1.17.3 via `tools/install_terraform.py`).
