#!/usr/bin/env bash
# The full local regression: the one gate before `main` and `Team` are pushed (never push failing tests).
# Usage: tools/regress.sh [--fast]    --fast skips the Playwright run (for a quick sanity check only; never enough to push).
# Needs dotnet 10 (and dotnet-ef 10.0.x for migrations), node 22, python3 on PATH. Logs: $REGRESS_LOG_DIR (default .regress-logs, git-ignored).
set -u
cd "$(dirname "$0")/.."
L="${REGRESS_LOG_DIR:-.regress-logs}"; mkdir -p "$L"; L="$(cd "$L" && pwd)"
export Pdf__QuestPdfLicense="${Pdf__QuestPdfLicense:-Evaluation}" DOTNET_CLI_TELEMETRY_OPTOUT=1
FAST=0; [ "${1:-}" = "--fast" ] && FAST=1
FAILED=0
step() { n=$1; shift; echo "== $n"; "$@" > "$L/$n.log" 2>&1; rc=$?; echo "$n exit $rc"; [ $rc -ne 0 ] && FAILED=1; return 0; }

# A merge that was committed with conflict markers is the failure this catches first.
if grep -rIl --include='*.cs' --include='*.ts' --include='*.tsx' --include='*.py' --include='*.md' --include='*.sql' --include='*.yml' --include='*.json' \
     -E '^(<<<<<<< |>>>>>>> )' --exclude-dir=node_modules --exclude-dir=bin --exclude-dir=obj --exclude-dir=.git . | grep -q .; then
  echo "== markers: conflict markers are committed in the files above"; grep -rIl -E '^(<<<<<<< |>>>>>>> )' --exclude-dir=node_modules --exclude-dir=bin --exclude-dir=obj --exclude-dir=.git . | head; echo "FAILED"; exit 1
fi

step build dotnet build ReleaseMgmt.sln -c Release --no-incremental
grep -E "Warning\(s\)|Error\(s\)" "$L/build.log"
grep -q " 0 Warning(s)" "$L/build.log" || { echo "build has warnings: the rule is 0"; FAILED=1; }
step dotnettest dotnet test ReleaseMgmt.sln -c Release --no-build
grep -E "Passed!|Failed!" "$L/dotnettest.log"
step schema python3 tests/reference/test_schema.py
step upgrades python3 tests/reference/test_upgrades.py
step seed python3 tests/reference/seed_and_query.py
step start python3 tests/tools/test_start.py
step workflows python3 tests/tools/test_workflows.py
( cd src/ReleaseMgmt.Web && step webinstall npm ci && step webbuild npm run build )
rm -rf src/ReleaseMgmt.Api/logs
if [ $FAST -eq 0 ]; then
  ( cd tests/e2e && { [ -d node_modules ] || npm ci > "$L/e2einstall.log" 2>&1; } && step e2e npx playwright test --trace off; tail -6 "$L/e2e.log" )
fi
[ $FAILED -eq 0 ] && echo "REGRESSION GREEN" || echo "REGRESSION FAILED (see $L)"
echo DONE
exit $FAILED
