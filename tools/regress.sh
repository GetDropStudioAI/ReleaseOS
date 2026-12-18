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
# Resumable: a step that passed on this exact commit (and a clean tree) is not run again, so a container restart halfway through costs one step, not
# the hour. REGRESS_FRESH=1 ignores the record. A dirty tree never records or reuses anything.
KEY="$(git rev-parse HEAD)"; [ -n "$(git status --porcelain --untracked-files=no)" ] && KEY=""
step() {
  n=$1; shift
  if [ -n "$KEY" ] && [ -z "${REGRESS_FRESH:-}" ] && [ "$(cat "$L/$n.ok" 2>/dev/null)" = "$KEY" ]; then echo "== $n (passed earlier on $KEY: skipped)"; return 0; fi
  echo "== $n"; rm -f "$L/$n.ok"; "$@" > "$L/$n.log" 2>&1; rc=$?; echo "$n exit $rc"
  if [ $rc -ne 0 ]; then FAILED=1; elif [ -n "$KEY" ]; then echo "$KEY" > "$L/$n.ok"; fi
  return 0
}

# A merge that was committed with conflict markers is the failure this catches first.
if grep -rIl --include='*.cs' --include='*.ts' --include='*.tsx' --include='*.py' --include='*.md' --include='*.sql' --include='*.yml' --include='*.json' \
     -E '^(<<<<<<< |>>>>>>> )' --exclude-dir=node_modules --exclude-dir=bin --exclude-dir=obj --exclude-dir=.git . | grep -q .; then
  echo "== markers: conflict markers are committed in the files above"; grep -rIl -E '^(<<<<<<< |>>>>>>> )' --exclude-dir=node_modules --exclude-dir=bin --exclude-dir=obj --exclude-dir=.git . | head; echo "FAILED"; exit 1
fi

step build dotnet build ReleaseMgmt.sln -c Release --no-incremental
grep -E "Warning\(s\)|Error\(s\)" "$L/build.log"
grep -q " 0 Warning(s)" "$L/build.log" || { echo "build has warnings: the rule is 0"; FAILED=1; }
for t in Domain DrDrill Infrastructure PostgresSpike; do
  step "test-$t" dotnet test "tests/ReleaseMgmt.$t.Tests" -c Release --no-build
  grep -hE "Passed!|Failed!" "$L/test-$t.log"
done
# The Api tests take about 30 minutes: run them as 8 chunks of whole classes (every test once), each recorded, so a restart costs one chunk.
dotnet test tests/ReleaseMgmt.Api.Tests -c Release --no-build --list-tests > "$L/api-list.txt" 2>&1
python3 tools/test_chunks.py 8 < "$L/api-list.txt" > "$L/api-chunks.txt" 2> "$L/api-chunks.err"; cat "$L/api-chunks.err"
i=0
while IFS= read -r filter; do
  i=$((i+1)); step "test-Api-$i" dotnet test tests/ReleaseMgmt.Api.Tests -c Release --no-build --filter "$filter"
  grep -hE "Passed!|Failed!" "$L/test-Api-$i.log"
done < "$L/api-chunks.txt"
step schema python3 tests/reference/test_schema.py
step upgrades python3 tests/reference/test_upgrades.py
step seed python3 tests/reference/seed_and_query.py
step start python3 tests/tools/test_start.py
step workflows python3 tests/tools/test_workflows.py
step dockerfile python3 tests/tools/test_dockerfile.py   # REOS-223: lint offline; builds the image only when a docker daemon answers
# No ( ... ) subshell around steps: FAILED=1 set inside one is lost and the script would print GREEN over a red step (it did, for the Playwright shards).
pushd src/ReleaseMgmt.Web > /dev/null
step webinstall npm ci
step webbuild npm run build
popd > /dev/null
rm -rf src/ReleaseMgmt.Api/logs
if [ $FAST -eq 0 ]; then
  # The full Playwright suite (about 37 minutes) as 6 shards of the same spec set, each recorded; every spec runs exactly once.
  pushd tests/e2e > /dev/null
  [ -d node_modules ] || npm ci > "$L/e2einstall.log" 2>&1 || FAILED=1
  for k in 1 2 3 4 5 6; do step "e2e-$k" npx playwright test --trace off --shard=$k/6; tail -4 "$L/e2e-$k.log" | grep -E "passed|failed" ; done
  popd > /dev/null
fi
[ $FAILED -eq 0 ] && echo "REGRESSION GREEN" || echo "REGRESSION FAILED (see $L)"
echo DONE
exit $FAILED
