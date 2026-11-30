#!/usr/bin/env bash
set -euo pipefail

# Uses an existing dedicated acceptance account and writes a synthetic report in
# its own workspace. Uses the production Web proxy for signed-in API assertions.
: "${E2E_WEB_URL:?Set the HTTPS URL of the staging or production Web service}"
: "${ACADEMY_E2E_EMAIL:?Set the acceptance account email}"
: "${ACADEMY_E2E_PASSWORD:?Set the acceptance account password}"
export E2E_API_URL="${E2E_API_URL:-$E2E_WEB_URL}"
export ACADEMY_E2E_HOSTED=1
cd "$(dirname "$0")/.."
npm run test:e2e --workspace @taslim/web -- --project=chromium --workers=1 --retries=0 e2e/academic-plan-vertical-slice.spec.ts
