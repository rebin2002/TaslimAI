#!/usr/bin/env bash
# Offline regression for the workflow plan step's shell/data boundary.
# Extracts and runs only the plan shell block; no GitHub Actions or database runs.
set -Eeuo pipefail
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORKFLOW="$ROOT_DIR/.github/workflows/pg18-parity.yml"
DOC="$ROOT_DIR/docs/PG18_PARITY_LANE.md"
SANDBOX="$(mktemp -d)"
trap 'rm -rf "$SANDBOX"' EXIT
PLAN_SCRIPT="$SANDBOX/plan.sh"

python3 - "$WORKFLOW" "$PLAN_SCRIPT" "$DOC" "$ROOT_DIR/scripts/movie-decision-migration-upgrade.sh" <<'PY'
from pathlib import Path
import sys
workflow_text = Path(sys.argv[1]).read_text()
workflow = workflow_text.splitlines()
doc = Path(sys.argv[3]).read_text()
migration_script = Path(sys.argv[4]).read_text()
step = next(i for i, line in enumerate(workflow)
            if line.strip() == "- name: Decide which legs this run may execute")
run = next(i for i in range(step + 1, len(workflow))
           if workflow[i].strip() == "run: |")
indent = len(workflow[run]) - len(workflow[run].lstrip()) + 2
script = []
for line in workflow[run + 1:]:
    if line.strip() and len(line) - len(line.lstrip()) < indent:
        break
    script.append(line[indent:] if line.strip() else "")
text = "\n".join(script) + "\n"
if "${{" in text:
    raise SystemExit("GitHub expression interpolation is present in the plan shell source")
for contract in (
    'printf -- \'- event: `%s` / ref: `%s`\\n\' "$EVENT" "$REF_NAME"',
    'printf -- \'- reason: %s\\n\' "$REASON"',
    'git check-ref-format --branch "$candidate_branch"',
    'guards-only | billing | autopilot | schema-diff | movie-migration | all',
    '*"[pg18-lane=schema-diff]"*) legs="schema-diff" ;;',
    '*"[pg18-lane=movie-migration]"*) legs="movie-migration" ;;',
):
    if contract not in text:
        raise SystemExit(f"missing workflow-plan safety contract: {contract}")
if '"ci/postgres18-**"' not in workflow_text:
    raise SystemExit("push trigger is not scoped to the lane-prefixed branch namespace")
if ('ci/postgres18-parity-harness-20261113' not in doc
    or '[pg18-lane=schema-diff]' not in doc
    or '[pg18-lane=movie-migration]' not in doc):
    raise SystemExit("lane docs must disclose the current PR-head push marker opt-in path")
if 'pg18-movie-migration:' not in workflow_text or "needs.plan.outputs.legs == 'movie-migration'" not in workflow_text:
    raise SystemExit("the seeded Movie migration rehearsal must be a separately opt-in PG18 job")
if 'POSTGRES_DB: taslim_pg18_movie_service' not in workflow_text or 'MOVIE_UPGRADE_DATABASE: taslim_pg18_movie_upgrade' not in workflow_text:
    raise SystemExit("the Movie migration rehearsal must use its isolated PG18 disposable service and database")
if 'SHOW server_version_num;' not in workflow_text or 'bash scripts/movie-decision-migration-upgrade.sh' not in workflow_text:
    raise SystemExit("the Movie migration rehearsal must attest PG18 and reuse the seeded retention/repeat harness")
if 'MOVIE_UPGRADE_DATABASE:-taslim_movie_upgrade' not in migration_script or 'taslim_movie_upgrade | taslim_pg18_movie_upgrade' not in migration_script:
    raise SystemExit("the shared migration harness must retain its PG15 default and allow only named disposable PG15/PG18 targets")
Path(sys.argv[2]).write_text(text)
PY

pass=0
failures=0
ok() { printf '  ok   %s\n' "$1"; pass=$((pass + 1)); }
fail() { printf '  FAIL %s\n' "$1"; failures=$((failures + 1)); }

sha=0000000000000000000000000000000000000000
marker="$SANDBOX/command-was-executed"
evil="\$(touch $marker) with spaces"
: > "$SANDBOX/output"
: > "$SANDBOX/summary"
if env EVENT=workflow_dispatch MESSAGE= CHOICE= REQUESTED= SHA="$sha" \
  REF_NAME="$evil" REASON="$evil" \
  GITHUB_OUTPUT="$SANDBOX/output" GITHUB_STEP_SUMMARY="$SANDBOX/summary" \
  bash "$PLAN_SCRIPT"; then
  if grep -Fxq "value=guards-only" "$SANDBOX/output" \
    && grep -Fxq "candidate=$sha" "$SANDBOX/output" \
    && grep -Fq -- "$evil" "$SANDBOX/summary" \
    && [[ ! -e "$marker" ]]; then
    ok "blank dispatch choice defaults to guards-only; summary values remain literal"
  else
    fail "summary/output safety contract failed"
  fi
else
  fail "safe guards-only plan invocation was refused"
fi

: > "$SANDBOX/output"
: > "$SANDBOX/summary"
if env EVENT=push MESSAGE='ordinary PR-head update' CHOICE= REQUESTED= SHA="$sha" \
  REF_NAME=ci/postgres18-parity-harness-20261113 REASON='(commit marker)' \
  GITHUB_OUTPUT="$SANDBOX/output" GITHUB_STEP_SUMMARY="$SANDBOX/summary" \
  bash "$PLAN_SCRIPT"; then
  if grep -Fxq "value=guards-only" "$SANDBOX/output"; then
    ok "unmarked push to the actual lane-prefixed PR head stays guards-only"
  else
    fail "unmarked PR-head push did not stay guards-only"
  fi
else
  fail "unmarked push to the lane-prefixed PR head was refused"
fi

: > "$SANDBOX/output"
: > "$SANDBOX/summary"
if env EVENT=push MESSAGE='bounded opt-in [pg18-lane=schema-diff]' CHOICE= REQUESTED= SHA="$sha" \
  REF_NAME=ci/postgres18-parity-harness-20261113 REASON='(commit marker)' \
  GITHUB_OUTPUT="$SANDBOX/output" GITHUB_STEP_SUMMARY="$SANDBOX/summary" \
  bash "$PLAN_SCRIPT"; then
  if grep -Fxq "value=schema-diff" "$SANDBOX/output" \
    && grep -Fq 'ci/postgres18-parity-harness-20261113' "$SANDBOX/summary"; then
    ok "schema-diff marker on the actual PR-head branch selects the database lane"
  else
    fail "actual PR-head marker did not select schema-diff"
  fi
else
  fail "schema-diff marker on the PR-head branch was refused"
fi

: > "$SANDBOX/output"
: > "$SANDBOX/summary"
if env EVENT=workflow_dispatch MESSAGE= CHOICE=movie-migration REQUESTED=integration/batch3-subset-review-20261122 SHA="$sha" \
  REF_NAME=workflow_dispatch REASON=movie-decision-migration \
  GITHUB_OUTPUT="$SANDBOX/output" GITHUB_STEP_SUMMARY="$SANDBOX/summary" \
  bash "$PLAN_SCRIPT"; then
  if grep -Fxq "value=movie-migration" "$SANDBOX/output" \
    && grep -Fxq "candidate=integration/batch3-subset-review-20261122" "$SANDBOX/output"; then
    ok "the seeded Movie migration rehearsal runs only when explicitly selected for an exact candidate ref"
  else
    fail "explicit Movie migration dispatch did not retain its candidate ref"
  fi
else
  fail "explicit Movie migration dispatch was refused"
fi

: > "$SANDBOX/output"
if env EVENT=workflow_dispatch MESSAGE= CHOICE=guards-only REQUESTED="$evil" SHA="$sha" \
  REF_NAME=branch REASON=offline \
  GITHUB_OUTPUT="$SANDBOX/output" GITHUB_STEP_SUMMARY="$SANDBOX/summary" \
  bash "$PLAN_SCRIPT" >/dev/null 2>&1; then
  fail "command-shaped candidate ref was accepted"
elif [[ ! -s "$SANDBOX/output" && ! -e "$marker" ]]; then
  ok "command-shaped candidate ref refused before writing workflow outputs"
else
  fail "invalid candidate ref wrote an output or executed shell text"
fi

: > "$SANDBOX/output"
if env EVENT=workflow_dispatch MESSAGE= CHOICE="$evil" REQUESTED="$sha" SHA="$sha" \
  REF_NAME=branch REASON=offline \
  GITHUB_OUTPUT="$SANDBOX/output" GITHUB_STEP_SUMMARY="$SANDBOX/summary" \
  bash "$PLAN_SCRIPT" >/dev/null 2>&1; then
  fail "command-shaped leg choice was accepted"
elif [[ ! -s "$SANDBOX/output" && ! -e "$marker" ]]; then
  ok "unsupported leg choice refused before writing workflow outputs"
else
  fail "invalid leg choice wrote an output or executed shell text"
fi

printf '\npg18-parity-workflow-plan.test.sh: %s passed, %s failed\n' "$pass" "$failures"
[[ "$failures" -eq 0 ]]
